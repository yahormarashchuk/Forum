using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Forum.Core.Ledger;
using Forum.Protocol;

namespace Forum.Core.Compiler;

public sealed record ProjectionResult(
    SealedPacket? Packet,
    ImmutableArray<byte> Bytes,
    string? Digest,
    ImmutableArray<TraceLink> TraceLinks,
    ImmutableArray<CompilerDiagnostic> Diagnostics,
    ImmutableArray<RequirementRevisionRef> LedgerTextExported)
{
    public bool IsSealed => Packet is not null && !Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// Builds a new SealedPacket from a TaskDraft through an explicit allowlist (docs/TASK-COMPILER.md pass 8 and 11).
/// Paths, operations, recipe, destination, budgets, IDs and expiry come from the grant and host; the draft only
/// requests. The projector owns the task's complete trace-link set, so approval never relies on caller-supplied links.
/// </summary>
public static partial class PacketProjector
{
    /// <summary>Projects a ready compile result. A draft with blocking diagnostics is never projected.</summary>
    public static ProjectionResult Project(CompileResult compiled, CompileRequest request, HostAssignment host)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(host);
        if (!compiled.IsReady)
        {
            throw new ArgumentException("Only a ready compile result can be projected.", nameof(compiled));
        }

        var draft = compiled.Draft!;
        var diagnostics = new List<CompilerDiagnostic>();
        var grant = request.Grant;
        var catalog = request.Catalog;

        // Interfaces resolve to catalog contracts; their source bytes must be exportable.
        var interfaces = new List<InterfaceReference>();
        var inputPaths = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in draft.RequestedInterfaces.Distinct(StringComparer.Ordinal))
        {
            var contract = catalog.FindContract(name);
            if (contract is null)
            {
                diagnostics.Add(Error(CompilerDiagnosticCodes.ContractMissing, "/interfaces", "A requested interface is not in the contract catalog; an editor must add its contract first."));
                continue;
            }

            if (!grant.CanRead(contract.SourcePath) || catalog.FindFile(contract.SourcePath) is null)
            {
                diagnostics.Add(Error(CompilerDiagnosticCodes.ExportDenied, "/interfaces", "A requested interface's source file is not granted for export."));
                continue;
            }

            interfaces.Add(new() { Name = contract.Name, Version = contract.Version, Source = contract.SourcePath });
            inputPaths.Add(contract.SourcePath);
        }

        foreach (var path in draft.RequestedReads.Distinct(StringComparer.Ordinal))
        {
            if (catalog.FindFile(path) is null)
            {
                diagnostics.Add(Error(CompilerDiagnosticCodes.FileUnknown, "/reads", "A requested read is not a catalog file."));
            }
            else if (!grant.CanRead(path))
            {
                // Grant membership precedes ranking: an ungranted file is simply not exported.
                diagnostics.Add(new(CompilerDiagnosticCodes.ExportDenied, DiagnosticSeverity.Warning, "/reads", "A requested read is not granted and was not exported."));
            }
            else
            {
                inputPaths.Add(path);
            }
        }

        var changes = new List<PermittedChange>();
        foreach (var change in draft.RequestedChanges.DistinctBy(c => c.Path, StringComparer.Ordinal))
        {
            if (!grant.CanWrite(change.Path, change.Operation))
            {
                diagnostics.Add(Error(CompilerDiagnosticCodes.WriteDenied, "/changes", "A requested change is not granted for this destination."));
                continue;
            }

            if (change.Operation != ChangeOperation.Create)
            {
                // A modified or deleted file needs its granted preimage in the packet.
                if (!grant.CanRead(change.Path) || catalog.FindFile(change.Path) is null)
                {
                    diagnostics.Add(Error(CompilerDiagnosticCodes.ExportDenied, "/changes", "A modified or deleted file's preimage is not granted for export."));
                    continue;
                }

                inputPaths.Add(change.Path);
            }

            changes.Add(new() { Path = change.Path, Operation = change.Operation });
        }

        var inputFiles = inputPaths.Select(p => catalog.FindFile(p)!).Select(f => new InputFile { Path = f.Path, Size = f.Size, Digest = f.Digest }).ToList();
        var (requirements, ledgerText) = PublicRequirements(draft, request);

        var task = new TaskRevisionRef(host.TaskId, host.Revision);
        var links = ImmutableArray.CreateBuilder<TraceLink>();
        var criteria = new List<AcceptanceCriterion>();
        for (var i = 0; i < draft.Criteria.Length; i++)
        {
            var c = draft.Criteria[i];
            var id = "A" + (i + 1).ToString(CultureInfo.InvariantCulture);
            criteria.Add(new() { Id = id, Given = c.Given, When = c.When, Then = c.Then, Evidence = [.. c.Evidence.Distinct()] });
            links.AddRange(c.Sources.Distinct().Select(s => new TraceLink(s, task, id)));
        }

        var packet = new SealedPacket
        {
            SchemaVersion = ProtocolLimits.SchemaVersion,
            TaskId = host.TaskId,
            Revision = host.Revision,
            Category = draft.Category,
            Objective = draft.Objective,
            AuthorizedPurpose = draft.AuthorizedPurpose,
            Constraints = [.. draft.Constraints],
            Requirements = requirements,
            Interfaces = interfaces,
            DependencyInputs = [],
            InputFiles = inputFiles,
            PermittedChanges = changes,
            Criteria = criteria,
            ExpectedArtifacts = [ArtifactKind.ScopedFileDelta, ArtifactKind.CriterionReport],
            BuildRecipeId = grant.BuildRecipeId,
            Completion = draft.Completion,
            Destination = grant.Destination,
            Budgets = grant.Budgets,
            ExpiresAt = host.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };

        ScanForPrivateMarkers(packet, request, diagnostics);
        foreach (var d in PacketValidator.Validate(packet))
        {
            diagnostics.Add(new(CompilerDiagnosticCodes.PacketInvalid, d.Severity, d.Field, d.Code + ": " + d.Message));
        }

        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            return new(null, [], null, links.ToImmutable(), [.. diagnostics], ledgerText);
        }

        var bytes = PacketCodec.Encode(packet);
        return new(packet, [.. bytes], PacketCodec.Digest(bytes), links.ToImmutable(), [.. diagnostics], ledgerText);
    }

    /// <summary>
    /// Critical obligations are not left to paraphrase where the owner allows restatement: for each accepted, critical,
    /// in-scope requirement whose exposure is Exportable ("may be restated in a public packet once approved") the packet
    /// carries the user-approved ledger text itself (TASK-COMPILER.md pass 2 "preserve exceptions, negation, trust
    /// boundary"). Model statements that only restate such requirements are superseded; other model statements follow in
    /// draft order. ReviewRequired text is only ever paraphrased by the draft and reviewed in the preview; Private text
    /// is never projected.
    /// </summary>
    private static (List<PublicRequirement> Requirements, ImmutableArray<RequirementRevisionRef> LedgerText) PublicRequirements(TaskDraft draft, CompileRequest request)
    {
        var critical = request.Scope.Distinct()
            .Select(request.Ledger.CurrentOf)
            .OfType<RequirementRevision>()
            .Where(r => r is { Priority: RequirementPriority.Critical, Status: RequirementStatus.Accepted, Exposure: ExposureClass.Exportable })
            .OrderBy(r => r.Id.Value, StringComparer.Ordinal)
            .ToList();
        var criticalIds = critical.Select(r => r.Id).ToHashSet();

        var statements = critical.Select(r => (
            Kind: draft.Requirements.FirstOrDefault(d => d.Sources.Any(s => s.Id == r.Id))?.Kind ?? RequirementKind.Functional,
            Statement: r.NormativeText))
            .Concat(draft.Requirements
                .Where(d => d.Sources.IsEmpty || !d.Sources.All(s => criticalIds.Contains(s.Id)))
                .Select(d => (d.Kind, d.Statement)));
        List<PublicRequirement> requirements = [.. statements.Select((r, i) => new PublicRequirement
        {
            Id = "Q" + (i + 1).ToString(CultureInfo.InvariantCulture),
            Kind = r.Kind,
            Statement = r.Statement,
        })];
        return (requirements, [.. critical.Select(r => r.Ref)]);
    }

    /// <summary>
    /// Literal checks for known private material in every public string. A clean scan does not prove that
    /// paraphrased private facts are absent; it only catches copies (docs/TASK-COMPILER.md "Native dispatch binding").
    /// </summary>
    private static void ScanForPrivateMarkers(SealedPacket packet, CompileRequest request, List<CompilerDiagnostic> diagnostics)
    {
        var scope = request.Scope.ToHashSet();
        // Explicit markers count at any length; the length floor only keeps short ledger fragments from matching noise.
        var phrases = request.PrivateMarkers.Where(p => p.Length > 0)
            .Concat(request.Ledger.Current.Select(r => r.Rationale).OfType<string>()
                .Concat(request.Ledger.Current.Where(r => r.Exposure == ExposureClass.Private || !scope.Contains(r.Id)).Select(r => r.NormativeText))
                .Where(p => p.Length >= 8))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var ids = request.Ledger.Current.Select(r => r.Id.Value).ToList();

        foreach (var (field, text) in PublicStrings(packet))
        {
            if (phrases.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase))
                || ids.Any(id => Regex.IsMatch(text, @"(?<![A-Za-z0-9.])" + Regex.Escape(id) + @"(?![A-Za-z0-9]|\.[0-9])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)))
            {
                diagnostics.Add(Error(CompilerDiagnosticCodes.PrivateMarker, field, "Public text contains private ledger material."));
            }
        }
    }

    private static IEnumerable<(string Field, string Text)> PublicStrings(SealedPacket p)
    {
        yield return ("/objective", p.Objective);
        yield return ("/authorizedPurpose", p.AuthorizedPurpose);
        yield return ("/completion", p.Completion);
        for (var i = 0; i < p.Constraints.Count; i++)
        {
            yield return ($"/constraints/{i}", p.Constraints[i]);
        }

        for (var i = 0; i < p.Requirements.Count; i++)
        {
            yield return ($"/requirements/{i}/statement", p.Requirements[i].Statement);
        }

        for (var i = 0; i < p.Criteria.Count; i++)
        {
            yield return ($"/criteria/{i}/given", p.Criteria[i].Given);
            yield return ($"/criteria/{i}/when", p.Criteria[i].When);
            yield return ($"/criteria/{i}/then", p.Criteria[i].Then);
        }
    }

    private static CompilerDiagnostic Error(string code, string field, string message) => new(code, DiagnosticSeverity.Error, field, message);
}

/// <summary>Dispatch preflight: the packet's file manifest must still match the current snapshot byte for byte.</summary>
public static class ExportManifest
{
    public static ImmutableArray<CompilerDiagnostic> Verify(SealedPacket packet, SourceCatalog current)
    {
        ArgumentNullException.ThrowIfNull(packet);
        ArgumentNullException.ThrowIfNull(current);
        var diagnostics = ImmutableArray.CreateBuilder<CompilerDiagnostic>();
        for (var i = 0; i < packet.InputFiles.Count; i++)
        {
            var expected = packet.InputFiles[i];
            var file = current.FindFile(expected.Path);
            if (file is null || file.Size != expected.Size || !string.Equals(file.Digest, expected.Digest, StringComparison.Ordinal))
            {
                diagnostics.Add(new(CompilerDiagnosticCodes.FileChanged, DiagnosticSeverity.Error, $"/inputFiles/{i}", "An approved input file is missing or its bytes changed; recompile and re-approve."));
            }
        }

        return diagnostics.ToImmutable();
    }
}
