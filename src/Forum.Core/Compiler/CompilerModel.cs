using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Forum.Core.Ledger;
using Forum.Protocol;

namespace Forum.Core.Compiler;

// Private compiler inputs and drafts (docs/TASK-COMPILER.md). Nothing here is a protocol type: a SealedPacket
// is built from these by explicit projection in PacketProjector, never by serializing them.

/// <summary>One regular file at a fixed snapshot. The bytes stay on the private side until projected.</summary>
public sealed record CatalogFile(string Path, ImmutableArray<byte> Bytes, string Description)
{
    public long Size => Bytes.Length;

    public string Digest => PacketCodec.Digest(Bytes.AsSpan());
}

/// <summary>A versioned public contract whose source bytes live in <see cref="SourcePath"/>.</summary>
public sealed record ContractEntry(string Name, string Version, string SourcePath);

/// <summary>The file and contract snapshot a compilation may reference.</summary>
public sealed record SourceCatalog(ImmutableArray<CatalogFile> Files, ImmutableArray<ContractEntry> Contracts)
{
    public CatalogFile? FindFile(string path) => Files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.Ordinal));

    public ContractEntry? FindContract(string name) => Contracts.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));
}

public sealed record WriteGrant(string Path, ChangeOperation Operation);

/// <summary>
/// The user's independent export and tool grant for one destination. The host derives every packet path,
/// operation, recipe and budget from this; the primary model can only request.
/// </summary>
public sealed record ExportGrant(
    Destination Destination,
    ImmutableArray<string> ReadablePaths,
    ImmutableArray<WriteGrant> Writable,
    string BuildRecipeId,
    PacketBudgets Budgets)
{
    public bool CanRead(string path) => ReadablePaths.Contains(path, StringComparer.Ordinal);

    public bool CanWrite(string path, ChangeOperation operation) =>
        Writable.Any(w => string.Equals(w.Path, path, StringComparison.Ordinal) && w.Operation == operation);

    /// <summary>Digest of the grant's canonical text. Bound into approval as the tool-grants digest.</summary>
    public string Digest()
    {
        ArgumentNullException.ThrowIfNull(Destination);
        ArgumentNullException.ThrowIfNull(Budgets);
        var text = new StringBuilder()
            .Append("forum-export-grant-v1\n")
            .Append("destination ").Append(Destination.Agent).Append(' ').Append(Destination.Mode).Append('\n')
            .Append("recipe ").Append(BuildRecipeId).Append('\n')
            .Append("budgets ").Append(Budgets.MaxResultBytes).Append(' ').Append(Budgets.MaxResultFiles).Append(' ').Append(Budgets.MaxDurationSeconds).Append('\n');
        foreach (var path in ReadablePaths.Order(StringComparer.Ordinal))
        {
            text.Append("read ").Append(path).Append('\n');
        }

        foreach (var write in Writable.OrderBy(w => w.Path, StringComparer.Ordinal).ThenBy(w => w.Operation))
        {
            text.Append("write ").Append(write.Operation).Append(' ').Append(write.Path).Append('\n');
        }

        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}

/// <summary>Everything one compilation may use. <see cref="Scope"/> lists the requirements the user selected.</summary>
public sealed record CompileRequest(
    string UserRequest,
    RequirementLedger Ledger,
    ImmutableArray<RequirementId> Scope,
    SourceCatalog Catalog,
    ExportGrant Grant,
    ImmutableArray<string> PrivateMarkers);

/// <summary>Host-only identity and lifetime of the packet revision being sealed.</summary>
public sealed record HostAssignment(string TaskId, int Revision, DateTimeOffset ExpiresAt);

public sealed record PlannedTask(string Title, ImmutableArray<RequirementRevisionRef> Requirements);

/// <summary>Private plan. Never serialized into a packet.</summary>
public sealed record PlanDraft(string Summary, ImmutableArray<PlannedTask> Tasks, ImmutableArray<RequirementRevisionRef> SourceLinks);

public sealed record DraftRequirement(RequirementKind Kind, string Statement, ImmutableArray<RequirementRevisionRef> Sources);

public sealed record DraftCriterion(string Given, string When, string Then, ImmutableArray<EvidenceKind> Evidence, ImmutableArray<RequirementRevisionRef> Sources);

/// <summary>Private typed engineering semantics with <em>requested</em> resources.</summary>
public sealed record TaskDraft(
    TaskCategory Category,
    string Objective,
    string AuthorizedPurpose,
    ImmutableArray<string> Constraints,
    ImmutableArray<DraftRequirement> Requirements,
    ImmutableArray<string> RequestedInterfaces,
    ImmutableArray<string> RequestedReads,
    ImmutableArray<WriteGrant> RequestedChanges,
    ImmutableArray<DraftCriterion> Criteria,
    string Completion);

public sealed record MissingFact(RequirementId? Requirement, string Question);

/// <summary>
/// What was sent to and received from the primary endpoint. Records sizes, digests and token counts, not
/// content: the request is private evidence and stays on the private side.
/// </summary>
public sealed record PrimaryExchange(
    string? ModelId,
    string RequestDigest,
    int RequestBytes,
    string ResponseDigest,
    int ResponseBytes,
    long? InputTokens,
    long? OutputTokens,
    TimeSpan Latency,
    ImmutableArray<RequirementRevisionRef> RequirementsSent,
    ImmutableArray<string> CatalogPathsSent);

public sealed record CompilerDiagnostic(string Code, DiagnosticSeverity Severity, string Field, string Message);

public sealed record CompileResult(
    PlanDraft? Plan,
    TaskDraft? Draft,
    ImmutableArray<MissingFact> MissingFacts,
    ImmutableArray<CompilerDiagnostic> Diagnostics,
    PrimaryExchange? Exchange)
{
    /// <summary>True when a draft exists and nothing blocks projection.</summary>
    public bool IsReady => Draft is not null && !Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>Stable compiler diagnostic codes (docs/TASK-COMPILER.md "Diagnostics and revisions").</summary>
public static class CompilerDiagnosticCodes
{
    public const string PrimaryFailed = "PRIMARY_FAILED";
    public const string ProposalInvalid = "PROPOSAL_INVALID";
    public const string RequirementUnknown = "REQUIREMENT_UNKNOWN";
    public const string OutOfScope = "OUT_OF_SCOPE";
    public const string MissingFact = "MISSING_FACT";
    public const string RequirementUnresolved = "REQUIREMENT_UNRESOLVED";
    public const string ClarificationNeeded = "CLARIFICATION_NEEDED";
    public const string UncoveredRequirement = "UNCOVERED_REQUIREMENT";
    public const string UntracedCriterion = "UNOWNED_CRITERION";
    public const string ExportDenied = "EXPORT_DENIED";
    public const string WriteDenied = "WRITE_DENIED";
    public const string FileUnknown = "FILE_UNKNOWN";
    public const string ContractMissing = "CONTRACT_MISSING";
    public const string PrivateMarker = "PRIVATE_MARKER";
    public const string PacketInvalid = "PACKET_INVALID";
    public const string FileChanged = "FILE_CHANGED";
}
