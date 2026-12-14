using System.Collections.Immutable;
using Forum.Core.Ledger;
using Forum.Protocol;

namespace Forum.Core.Approval;

/// <summary>
/// Everything a dispatch approval is bound to. Any difference — one packet byte, the destination, CLI
/// version, native profile, tool grants, usage mode, verifier recipe, trace-link set or expiry — makes an
/// existing approval invalid. Kept host-side only; never part of the packet.
/// </summary>
public sealed record ApprovalBinding(
    string PacketDigest,
    string TaskId,
    int Revision,
    AgentKind Agent,
    ExecutionMode Mode,
    string CliVersion,
    string NativeProfileDigest,
    string ToolGrantsDigest,
    string UsageMode,
    string VerifierRecipeId,
    string TraceLinksDigest,
    DateTimeOffset ExpiresAt);

/// <summary>
/// A durable, private record that a named user approved one exact binding. It keeps the approved trace links
/// itself, so dispatch checks never depend on links supplied later by a caller.
/// </summary>
public sealed record PacketApproval(ApprovalBinding Binding, string ApproverId, DateTimeOffset ApprovedAt, ImmutableArray<TraceLink> TraceLinks);

/// <summary>The runtime facts known at approval or dispatch time, other than the packet itself.</summary>
public sealed record DispatchContext(
    string CliVersion,
    string NativeProfileDigest,
    string ToolGrantsDigest,
    string UsageMode,
    string VerifierRecipeId);
