using System.Globalization;
using Forum.Core.Ledger;
using Forum.Protocol;

namespace Forum.Core.Approval;

/// <summary>The gate's verdict on candidate packet bytes.</summary>
public sealed record GateResult(SealedPacket? Packet, string? Digest, IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool CanApprove => Packet is not null && Diagnostics.All(d => d.Severity != DiagnosticSeverity.Error);
}

/// <summary>Host-only diagnostic codes raised against the private ledger.</summary>
public static class LedgerDiagnosticCodes
{
    public const string RequirementUnresolved = "REQUIREMENT_UNRESOLVED";
    public const string RequirementStale = "DEPENDENCY_STALE";
    public const string RequirementUnknown = "REQUIREMENT_UNKNOWN";
    public const string TraceCriterionMissing = "TRACE_CRITERION_MISSING";
    public const string UntracedCriterion = "UNTRACED_CRITERION";
}

/// <summary>
/// Decides whether exact packet bytes may be approved, issues approvals bound to those bytes and checks
/// whether an approval still matches at dispatch. It reads the private ledger but never changes the packet.
/// </summary>
public static class ApprovalGate
{
    public static GateResult Evaluate(ReadOnlySpan<byte> packetBytes, RequirementLedger ledger, IEnumerable<TraceLink> traceLinks)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(traceLinks);

        var parsed = PacketCodec.Decode(packetBytes);
        if (parsed.Packet is null)
        {
            return new(null, null, parsed.Diagnostics);
        }

        var packet = parsed.Packet;
        var bag = new DiagnosticBag();
        bag.AddRange(parsed.Diagnostics);
        var task = new TaskRevisionRef(packet.TaskId, packet.Revision);
        var criteria = packet.Criteria.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var traced = new HashSet<string>(StringComparer.Ordinal);

        foreach (var link in traceLinks.Where(l => l.Task == task))
        {
            var label = link.Requirement.Id + " r" + link.Requirement.Revision.ToString(CultureInfo.InvariantCulture);
            traced.Add(link.CriterionId);
            if (!criteria.Contains(link.CriterionId))
            {
                bag.Error(LedgerDiagnosticCodes.TraceCriterionMissing, "/criteria",
                    $"Requirement {label} is traced to criterion {DiagnosticBag.Token(link.CriterionId)}, which the packet does not contain.");
            }

            var requirement = ledger.Find(link.Requirement);
            if (requirement is null)
            {
                bag.Error(LedgerDiagnosticCodes.RequirementUnknown, "/criteria", $"Traced requirement {label} is not in the ledger.");
                continue;
            }

            if (!ledger.IsCurrent(link.Requirement))
            {
                bag.Error(LedgerDiagnosticCodes.RequirementStale, "/criteria", $"Requirement {label} has been superseded; recompile against the current revision.");
            }

            if (requirement.Priority == RequirementPriority.Critical && requirement.Status != RequirementStatus.Accepted)
            {
                bag.Error(LedgerDiagnosticCodes.RequirementUnresolved, "/criteria",
                    $"Critical requirement {label} is {requirement.Status.ToString().ToLowerInvariant()}; its owner must accept it before approval.");
            }
        }

        foreach (var id in criteria.Where(c => !traced.Contains(c)).Order(StringComparer.Ordinal))
        {
            bag.Warning(LedgerDiagnosticCodes.UntracedCriterion, "/criteria", $"Criterion {DiagnosticBag.Token(id)} has no requirement trace.");
        }

        return new(packet, parsed.Digest, bag.Items);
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
        var result = Evaluate(packetBytes, ledger, traceLinks);
        if (!result.CanApprove)
        {
            throw new InvalidOperationException("Packet cannot be approved: " +
                string.Join(", ", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code)));
        }

        return new(Bind(result.Packet!, result.Digest!, context), approverId, now);
    }

    /// <summary>
    /// True only when the bytes, destination and runtime context are exactly those approved and the approval
    /// has not expired. Any byte change changes the digest and fails this check.
    /// </summary>
    public static bool IsValidFor(PacketApproval approval, ReadOnlySpan<byte> packetBytes, DispatchContext context, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(context);
        if (now >= approval.Binding.ExpiresAt || PacketCodec.Digest(packetBytes) != approval.Binding.PacketDigest)
        {
            return false;
        }

        var parsed = PacketCodec.Decode(packetBytes);
        return parsed.Packet is not null && Bind(parsed.Packet, parsed.Digest!, context) == approval.Binding;
    }

    private static ApprovalBinding Bind(SealedPacket packet, string digest, DispatchContext context) =>
        new(digest, packet.TaskId, packet.Revision, packet.Destination.Agent, packet.Destination.Mode,
            context.CliVersion, context.NativeProfileDigest, context.UsageMode, context.VerifierRecipeId,
            DateTimeOffset.ParseExact(packet.ExpiresAt, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal));
}
