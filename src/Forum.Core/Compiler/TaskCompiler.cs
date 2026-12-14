using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Forum.Core.Ledger;
using Forum.Protocol;
using Microsoft.Extensions.AI;

namespace Forum.Core.Compiler;

/// <summary>
/// Staged compiler for one component (F04 slice): one primary call drafts a private PlanDraft and TaskDraft,
/// then deterministic C# checks ledger citations, scope, status, exposure and criterion coverage.
/// A model may propose; it cannot grant an exception or resolve an open requirement.
/// </summary>
public sealed class TaskCompiler(IChatClient primary, TimeProvider time)
{
    private readonly IChatClient _primary = primary ?? throw new ArgumentNullException(nameof(primary));
    private readonly TimeProvider _time = time ?? throw new ArgumentNullException(nameof(time));

    public async Task<CompileResult> CompileAsync(CompileRequest request, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(request);
        var diagnostics = new List<CompilerDiagnostic>();
        CheckScope(request, diagnostics);

        var (messages, options, requirementsSent, pathsSent) = PrimaryPrompt.Build(request);
        var requestDigest = PrimaryPrompt.Digest(messages, options);
        var requestBytes = messages.Sum(m => Encoding.UTF8.GetByteCount(m.Text));
        var started = _time.GetTimestamp();
        ChatResponse response;
        try
        {
            response = await _primary.GetResponseAsync(messages, options, cancellation).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            return Failed(CompilerDiagnosticCodes.PrimaryFailed, "The primary endpoint request failed: " + e.GetType().Name + ".");
        }
        catch (TaskCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return Failed(CompilerDiagnosticCodes.PrimaryFailed, "The primary endpoint timed out.");
        }

        var latency = _time.GetElapsedTime(started);
        var text = response.Text ?? string.Empty;
        var exchange = new PrimaryExchange(
            response.ModelId,
            requestDigest,
            requestBytes,
            "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))),
            Encoding.UTF8.GetByteCount(text),
            response.Usage?.InputTokenCount,
            response.Usage?.OutputTokenCount,
            latency,
            requirementsSent,
            pathsSent);

        Proposal? proposal;
        try
        {
            proposal = JsonSerializer.Deserialize(text, CompilerJsonContext.Default.Proposal);
        }
        catch (JsonException)
        {
            proposal = null;
        }

        if (proposal is null || HasNullElements(proposal))
        {
            diagnostics.Add(Error(CompilerDiagnosticCodes.ProposalInvalid, "/", "The primary answer is not a proposal matching the generation schema."));
            return new(null, null, [], [.. diagnostics], exchange);
        }

        var map = new Mapper(request, diagnostics);
        var plan = map.Plan(proposal.Plan);
        var draft = map.Draft(proposal.Task);
        var missing = map.MissingFacts(proposal.MissingFacts);
        if (draft is not null)
        {
            CheckCoverage(request, draft, diagnostics);
        }

        return new(plan, draft, missing, [.. diagnostics], exchange);

        CompileResult Failed(string code, string message) =>
            new(null, null, [], [.. diagnostics, Error(code, "/", message)], null);
    }

    /// <summary>Nullable annotations do not cover generic element types, so null list elements are rejected here.</summary>
    private static bool HasNullElements(Proposal p) =>
        p.Plan.Tasks.Any(t => t is null || t.RequirementIds.Any(id => id is null))
        || p.MissingFacts.Any(f => f is null)
        || p.Task.Constraints.Any(c => c is null)
        || p.Task.Interfaces.Any(i => i is null)
        || p.Task.Reads.Any(r => r is null)
        || p.Task.Requirements.Any(r => r is null || r.RequirementIds.Any(id => id is null))
        || p.Task.Changes.Any(c => c is null)
        || p.Task.Criteria.Any(c => c is null || c.Evidence.Any(e => e is null) || c.RequirementIds.Any(id => id is null));

    private static void CheckScope(CompileRequest request, List<CompilerDiagnostic> diagnostics)
    {
        foreach (var id in request.Scope)
        {
            var current = request.Ledger.CurrentOf(id);
            if (current is null)
            {
                diagnostics.Add(Error(CompilerDiagnosticCodes.RequirementUnknown, "/scope/" + id, "A selected requirement is not in the ledger."));
            }
            else if (current.Status == RequirementStatus.Unresolved)
            {
                diagnostics.Add(Error(CompilerDiagnosticCodes.MissingFact, "/scope/" + id, "A selected requirement is unresolved; its owner must decide the missing value before the task can be sealed."));
            }
            else if (current.Status == RequirementStatus.Deferred)
            {
                diagnostics.Add(Error(CompilerDiagnosticCodes.RequirementUnresolved, "/scope/" + id, "A selected requirement is deferred by its owner; it stays visible but is not delegated."));
            }
            else if (current.Status == RequirementStatus.Proposed)
            {
                diagnostics.Add(current.Priority >= RequirementPriority.High
                    ? Error(CompilerDiagnosticCodes.RequirementUnresolved, "/scope/" + id, "A selected high or critical requirement is still proposed; its owner must accept it.")
                    : new(CompilerDiagnosticCodes.RequirementUnresolved, DiagnosticSeverity.Warning, "/scope/" + id, "A selected requirement is still proposed; it is drafted but remains visibly unresolved."));
            }
        }
    }

    private static void CheckCoverage(CompileRequest request, TaskDraft draft, List<CompilerDiagnostic> diagnostics)
    {
        var covered = draft.Criteria.SelectMany(c => c.Sources).Select(s => s.Id).ToHashSet();
        foreach (var id in request.Scope)
        {
            var current = request.Ledger.CurrentOf(id);
            if (current is { Status: RequirementStatus.Accepted, Priority: >= RequirementPriority.High } && !covered.Contains(id))
            {
                diagnostics.Add(Error(CompilerDiagnosticCodes.UncoveredRequirement, "/scope/" + id, "An accepted high or critical requirement has no acceptance criterion."));
            }
        }
    }

    private static CompilerDiagnostic Error(string code, string field, string message) => new(code, DiagnosticSeverity.Error, field, message);

    private sealed class Mapper(CompileRequest request, List<CompilerDiagnostic> diagnostics)
    {
        private readonly HashSet<RequirementId> _scope = [.. request.Scope];

        public PlanDraft Plan(PlanProposal plan)
        {
            var tasks = plan.Tasks.Select((t, i) => new PlannedTask(t.Title, Cite(t.RequirementIds, $"/plan/tasks/{i}", requireExportable: false))).ToImmutableArray();
            var links = tasks.SelectMany(t => t.Requirements).Distinct().ToImmutableArray();
            return new(plan.Summary, tasks, links);
        }

        public TaskDraft? Draft(TaskProposal task)
        {
            var category = Parse(task.Category, "/task/category", TaskCategories);
            var requirements = task.Requirements.Select((r, i) =>
                new DraftRequirement(Parse(r.Kind, $"/task/requirements/{i}/kind", RequirementKinds), r.Statement, Cite(r.RequirementIds, $"/task/requirements/{i}", requireExportable: true)))
                .ToImmutableArray();
            var changes = task.Changes.Select((c, i) => new WriteGrant(c.Path, Parse(c.Operation, $"/task/changes/{i}/operation", Operations))).ToImmutableArray();
            var criteria = task.Criteria.Select((c, i) =>
            {
                var field = $"/task/criteria/{i}";
                var sources = Cite(c.RequirementIds, field, requireExportable: true);
                if (sources.IsEmpty)
                {
                    diagnostics.Add(Error(CompilerDiagnosticCodes.UntracedCriterion, field, "Each criterion must trace to at least one in-scope requirement."));
                }

                return new DraftCriterion(c.Given, c.When, c.Then, [.. c.Evidence.Select((e, j) => Parse(e, $"{field}/evidence/{j}", EvidenceKinds))], sources);
            }).ToImmutableArray();

            return new(category, task.Objective, task.AuthorizedPurpose, [.. task.Constraints], requirements, [.. task.Interfaces], [.. task.Reads], changes, criteria, task.Completion);
        }

        public ImmutableArray<MissingFact> MissingFacts(IReadOnlyList<MissingFactProposal> facts)
        {
            var result = facts.Select(f =>
            {
                var id = new RequirementId(f.RequirementId);
                return new MissingFact(request.Ledger.CurrentOf(id) is null ? null : id, f.Question);
            }).ToImmutableArray();
            if (!result.IsEmpty)
            {
                diagnostics.Add(new(CompilerDiagnosticCodes.ClarificationNeeded, DiagnosticSeverity.Error, "/missingFacts",
                    "The primary reported missing facts; the owner must answer them before the task can be sealed."));
            }

            return result;
        }

        private ImmutableArray<RequirementRevisionRef> Cite(IReadOnlyList<string> ids, string field, bool requireExportable)
        {
            var result = ImmutableArray.CreateBuilder<RequirementRevisionRef>();
            foreach (var raw in ids.Distinct(StringComparer.Ordinal))
            {
                var id = new RequirementId(raw);
                var current = request.Ledger.CurrentOf(id);
                if (current is null)
                {
                    diagnostics.Add(Error(CompilerDiagnosticCodes.RequirementUnknown, field, "A cited requirement is not in the ledger."));
                    continue;
                }

                if (!_scope.Contains(id))
                {
                    diagnostics.Add(Error(CompilerDiagnosticCodes.OutOfScope, field, "A cited requirement is outside the selected scope."));
                    continue;
                }

                if (requireExportable && current.Exposure == ExposureClass.Private)
                {
                    diagnostics.Add(Error(CompilerDiagnosticCodes.ExportDenied, field, "A private requirement cannot support public task text."));
                    continue;
                }

                result.Add(current.Ref);
            }

            return result.ToImmutable();
        }

        private T Parse<T>(string value, string field, IReadOnlyDictionary<string, T> names)
            where T : struct
        {
            if (names.TryGetValue(value, out var parsed))
            {
                return parsed;
            }

            diagnostics.Add(Error(CompilerDiagnosticCodes.ProposalInvalid, field, "Unsupported enumeration value."));
            return default;
        }
    }

    private static readonly Dictionary<string, TaskCategory> TaskCategories = new(StringComparer.Ordinal)
    {
        ["component-change"] = TaskCategory.ComponentChange,
        ["new-component"] = TaskCategory.NewComponent,
        ["test-change"] = TaskCategory.TestChange,
        ["documentation"] = TaskCategory.Documentation,
    };

    private static readonly Dictionary<string, RequirementKind> RequirementKinds = new(StringComparer.Ordinal)
    {
        ["functional"] = RequirementKind.Functional,
        ["non-functional"] = RequirementKind.NonFunctional,
    };

    private static readonly Dictionary<string, ChangeOperation> Operations = new(StringComparer.Ordinal)
    {
        ["create"] = ChangeOperation.Create,
        ["modify"] = ChangeOperation.Modify,
        ["delete"] = ChangeOperation.Delete,
    };

    private static readonly Dictionary<string, EvidenceKind> EvidenceKinds = new(StringComparer.Ordinal)
    {
        ["boundary-unit-test"] = EvidenceKind.BoundaryUnitTest,
        ["unit-test"] = EvidenceKind.UnitTest,
        ["independent-consumer-test"] = EvidenceKind.IndependentConsumerTest,
        ["integration-test"] = EvidenceKind.IntegrationTest,
        ["measurement"] = EvidenceKind.Measurement,
        ["review"] = EvidenceKind.Review,
    };
}

// Model-facing proposal. Private to the compiler and parsed strictly; never part of the protocol.
internal sealed record Proposal(PlanProposal Plan, TaskProposal Task, IReadOnlyList<MissingFactProposal> MissingFacts);

internal sealed record PlanProposal(string Summary, IReadOnlyList<PlannedTaskProposal> Tasks);

internal sealed record PlannedTaskProposal(string Title, IReadOnlyList<string> RequirementIds);

internal sealed record TaskProposal(
    string Category,
    string Objective,
    string AuthorizedPurpose,
    IReadOnlyList<string> Constraints,
    IReadOnlyList<RequirementProposal> Requirements,
    IReadOnlyList<string> Interfaces,
    IReadOnlyList<string> Reads,
    IReadOnlyList<ChangeProposal> Changes,
    IReadOnlyList<CriterionProposal> Criteria,
    string Completion);

internal sealed record RequirementProposal(string Kind, string Statement, IReadOnlyList<string> RequirementIds);

internal sealed record ChangeProposal(string Path, string Operation);

internal sealed record CriterionProposal(string Given, string When, string Then, IReadOnlyList<string> Evidence, IReadOnlyList<string> RequirementIds);

internal sealed record MissingFactProposal(string RequirementId, string Question);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    AllowDuplicateProperties = false,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(Proposal))]
internal sealed partial class CompilerJsonContext : JsonSerializerContext;
