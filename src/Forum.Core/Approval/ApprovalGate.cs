using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Forum.Core.Ledger;
using Forum.Protocol;

namespace Forum.Core.Approval;

/// <summary>
/// A host-only finding against the private ledger. Deliberately not a protocol <see cref="Diagnostic"/>:
/// it names private requirement IDs and must never be relayed to a Worker or coding agent.
/// </summary>
public sealed record LedgerDiagnostic(string Code, DiagnosticSeverity Severity, RequirementId? Requirement, string? CriterionId, string Message);

/// <summary>The gate's verdict on candidate packet bytes.</summary>
public sealed record GateResult(
    SealedPacket? Packet,
    string? Digest,
    IReadOnlyList<Diagnostic> PacketDiagnostics,
    IReadOnlyList<LedgerDiagnostic> LedgerDiagnostics)
{
    public bool CanApprove => Packet is not null
        && PacketDiagnostics.All(d => d.Severity != DiagnosticSeverity.Error)
        && LedgerDiagnostics.All(d => d.Severity != DiagnosticSeverity.Error);
}

/// <summary>Host-only diagnostic codes raised against the private ledger and approval policy.</summary>
public static class LedgerDiagnosticCodes
{
    public const string RequirementUnresolved = "REQUIREMENT_UNRESOLVED";
    public const string RequirementStale = "DEPENDENCY_STALE";
    public const string RequirementUnknown = "REQUIREMENT_UNKNOWN";
    public const string TraceCriterionMissing = "TRACE_CRITERION_MISSING";
    public const string UntracedCriterion = "UNTRACED_CRITERION";
    public const string PacketExpired = "PACKET_EXPIRED";
    public const string LifetimeExceeded = "APPROVAL_LIFETIME_EXCEEDED";
}

/// <summary>
/// Decides whether exact packet bytes may be approved, issues approvals bound to those bytes and checks
/// whether an approval still holds at dispatch. It reads the private ledger but never changes the packet.
/// The compiler (PacketProjector) owns the trace links offered for approval; the approval stores the approved set
/// and binds its digest, so later checks use only that set.
/// </summary>
public static class ApprovalGate
{
    /// <summary>Longest time between approval and packet expiry.</summary>
    public static readonly TimeSpan MaxApprovalLifetime = TimeSpan.FromDays(7);

    public static GateResult Evaluate(ReadOnlySpan<byte> packetBytes, RequirementLedger ledger, IEnumerable<TraceLink> traceLinks, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(traceLinks);

        var parsed = PacketCodec.Decode(packetBytes);
        if (parsed.Packet is null)
        {
            return new(null, null, parsed.Diagnostics, []);
        }

        var packet = parsed.Packet;
        var findings = new List<LedgerDiagnostic>();
        void Error(string code, RequirementId? id, string? criterion, string message) =>
            findings.Add(new(code, DiagnosticSeverity.Error, id, criterion, message));

        var expiresAt = ExpiryOf(packet);
        if (now >= expiresAt)
        {
            Error(LedgerDiagnosticCodes.PacketExpired, null, null, "The packet has already expired.");
        }
        else if (expiresAt - now > MaxApprovalLifetime)
        {
            Error(LedgerDiagnosticCodes.LifetimeExceeded, null, null, $"The packet expires more than {MaxApprovalLifetime.TotalDays} days after approval.");
        }

        var task = new TaskRevisionRef(packet.TaskId, packet.Revision);
        var criteria = packet.Criteria.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var traced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in traceLinks.Where(l => l.Task == task))
        {
            var id = link.Requirement.Id;
            var label = id + " r" + link.Requirement.Revision.ToString(CultureInfo.InvariantCulture);
            traced.Add(link.CriterionId);
            if (!criteria.Contains(link.CriterionId))
            {
                Error(LedgerDiagnosticCodes.TraceCriterionMissing, id, link.CriterionId, $"Requirement {label} is traced to a criterion the packet does not contain.");
            }

            var requirement = ledger.Find(link.Requirement);
            if (requirement is null)
            {
                Error(LedgerDiagnosticCodes.RequirementUnknown, id, link.CriterionId, $"Traced requirement {label} is not in the ledger.");
                continue;
            }

            if (!ledger.IsCurrent(link.Requirement))
            {
                Error(LedgerDiagnosticCodes.RequirementStale, id, link.CriterionId, $"Requirement {label} has been superseded; recompile against the current revision.");
            }

            if (requirement.Priority == RequirementPriority.Critical && requirement.Status != RequirementStatus.Accepted)
            {
                Error(LedgerDiagnosticCodes.RequirementUnresolved, id, link.CriterionId,
                    $"Critical requirement {label} is {requirement.Status.ToString().ToLowerInvariant()}; its owner must accept it before approval.");
            }
        }

        foreach (var criterion in criteria.Where(c => !traced.Contains(c)).Order(StringComparer.Ordinal))
        {
            Error(LedgerDiagnosticCodes.UntracedCriterion, null, criterion, "Criterion has no requirement trace; every criterion must trace to a current requirement.");
        }

        return new(packet, parsed.Digest, parsed.Diagnostics, findings);
    }

    /// <summary>Records approval of exactly these bytes for this context. Throws if the gate would block it.</summary>
    public static PacketApproval Approve(
        ReadOnlySpan<byte> packetBytes,
        RequirementLedger ledger,
        IEnumerable<TraceLink> traceLinks,
        DispatchContext context,
        string approverId,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(approverId);
        var result = Evaluate(packetBytes, ledger, traceLinks, now);
        if (!result.CanApprove)
        {
            var codes = result.PacketDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code)
                .Concat(result.LedgerDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code));
            throw new InvalidOperationException("Packet cannot be approved: " + string.Join(", ", codes.Distinct()));
        }

        var links = TaskLinks(result.Packet!, traceLinks);
        return new(Bind(result.Packet!, result.Digest!, context, links), approverId, now, links);
    }

    /// <summary>
    /// True only when the bytes, destination and runtime context are exactly those approved, the approval has
    /// not expired, and the ledger still permits approval (no traced requirement superseded or reopened since).
    /// </summary>
    public static bool IsValidFor(
        PacketApproval approval,
        ReadOnlySpan<byte> packetBytes,
        RequirementLedger ledger,
        DispatchContext context,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(context);
        if (now < approval.ApprovedAt || now >= approval.Binding.ExpiresAt || PacketCodec.Digest(packetBytes) != approval.Binding.PacketDigest)
        {
            return false;
        }

        var result = Evaluate(packetBytes, ledger, approval.TraceLinks, approval.ApprovedAt);
        return result.CanApprove && Bind(result.Packet!, result.Digest!, context, TaskLinks(result.Packet!, approval.TraceLinks)) == approval.Binding;
    }

    private static DateTimeOffset ExpiryOf(SealedPacket packet) =>
        DateTimeOffset.ParseExact(packet.ExpiresAt, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private static ApprovalBinding Bind(SealedPacket packet, string digest, DispatchContext context, ImmutableArray<TraceLink> links) =>
        new(digest, packet.TaskId, packet.Revision, packet.Destination.Agent, packet.Destination.Mode,
            context.CliVersion, context.NativeProfileDigest, context.ToolGrantsDigest, context.UsageMode,
            context.VerifierRecipeId, TraceLinksDigest(links), ExpiryOf(packet));

    /// <summary>The links for this packet's task revision, deduplicated in canonical order.</summary>
    private static ImmutableArray<TraceLink> TaskLinks(SealedPacket packet, IEnumerable<TraceLink> links)
    {
        var task = new TaskRevisionRef(packet.TaskId, packet.Revision);
        return [.. links.Where(l => l.Task == task).Distinct()
            .OrderBy(l => l.Requirement.Id.Value, StringComparer.Ordinal).ThenBy(l => l.Requirement.Revision)
            .ThenBy(l => l.CriterionId, StringComparer.Ordinal).ThenBy(l => l.EvidenceId, StringComparer.Ordinal)];
    }

    /// <summary>Digest of a canonical JSON array of the links (injective for any string content).</summary>
    public static string TraceLinksDigest(ImmutableArray<TraceLink> links)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            json.WriteStringValue("forum-trace-links-v1");
            foreach (var l in links)
            {
                json.WriteStartArray();
                json.WriteStringValue(l.Requirement.Id.Value);
                json.WriteNumberValue(l.Requirement.Revision);
                json.WriteStringValue(l.Task.TaskId);
                json.WriteNumberValue(l.Task.Revision);
                json.WriteStringValue(l.CriterionId);
                if (l.EvidenceId is null)
                {
                    json.WriteNullValue();
                }
                else
                {
                    json.WriteStringValue(l.EvidenceId);
                }

                json.WriteEndArray();
            }

            json.WriteEndArray();
        }

        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }
}
