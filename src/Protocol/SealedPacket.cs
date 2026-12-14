using System.Text.Json.Serialization;

namespace Forum.Protocol;

// Public protocol v1. This source is compiled into both Forum.Core and Forum.Worker (ADR 001) and must
// reference nothing outside the BCL and this folder. Every field is host-owned or user-approved; see
// docs/TASK-COMPILER.md "Public fields and authority". Private ledger, conversation and Skill data have
// no representation here by construction.

/// <summary>An immutable, approved assignment for one named destination (SealedPacket v1).</summary>
public sealed record SealedPacket
{
    public required string SchemaVersion { get; init; }
    public required string TaskId { get; init; }
    public required int Revision { get; init; }
    public required TaskCategory Category { get; init; }
    public required string Objective { get; init; }
    public required string AuthorizedPurpose { get; init; }
    public required IReadOnlyList<string> Constraints { get; init; }
    public required IReadOnlyList<PublicRequirement> Requirements { get; init; }
    public required IReadOnlyList<InterfaceReference> Interfaces { get; init; }
    public required IReadOnlyList<DependencyInput> DependencyInputs { get; init; }
    public required IReadOnlyList<InputFile> InputFiles { get; init; }
    public required IReadOnlyList<PermittedChange> PermittedChanges { get; init; }
    public required IReadOnlyList<AcceptanceCriterion> Criteria { get; init; }
    public required IReadOnlyList<ArtifactKind> ExpectedArtifacts { get; init; }
    public required string BuildRecipeId { get; init; }
    public required string Completion { get; init; }
    public required Destination Destination { get; init; }
    public required PacketBudgets Budgets { get; init; }
    public required string ExpiresAt { get; init; }
}

/// <summary>A typed obligation with a task-local ID. Private ledger citations are never carried.</summary>
public sealed record PublicRequirement
{
    public required string Id { get; init; }
    public required RequirementKind Kind { get; init; }
    public required string Statement { get; init; }
}

/// <summary>An approved contract the assignment must honor, whose source bytes are among the input files.</summary>
public sealed record InterfaceReference
{
    public required string Name { get; init; }
    public required string Version { get; init; }
    public required string Source { get; init; }
}

/// <summary>An approved prerequisite artifact identified by digest.</summary>
public sealed record DependencyInput
{
    public required string Name { get; init; }
    public required string Digest { get; init; }
}

/// <summary>One staged regular file: relative path, exact size and SHA-256 digest.</summary>
public sealed record InputFile
{
    public required string Path { get; init; }
    public required long Size { get; init; }
    public required string Digest { get; init; }
}

/// <summary>A relative output path and the single operation permitted on it.</summary>
public sealed record PermittedChange
{
    public required string Path { get; init; }
    public required ChangeOperation Operation { get; init; }
}

/// <summary>An observable acceptance criterion. The verifier, not the agent, owns its verdict.</summary>
public sealed record AcceptanceCriterion
{
    public required string Id { get; init; }
    public required string Given { get; init; }
    public required string When { get; init; }
    public required string Then { get; init; }
    public required IReadOnlyList<EvidenceKind> Evidence { get; init; }
}

/// <summary>The one coding client and execution mode this packet was approved for.</summary>
public sealed record Destination
{
    public required AgentKind Agent { get; init; }
    public required ExecutionMode Mode { get; init; }
}

/// <summary>Host-assigned bounds for the attempt's returned result.</summary>
public sealed record PacketBudgets
{
    public required long MaxResultBytes { get; init; }
    public required int MaxResultFiles { get; init; }
    public required int MaxDurationSeconds { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<TaskCategory>))]
public enum TaskCategory
{
    [JsonStringEnumMemberName("component-change")] ComponentChange,
    [JsonStringEnumMemberName("new-component")] NewComponent,
    [JsonStringEnumMemberName("test-change")] TestChange,
    [JsonStringEnumMemberName("documentation")] Documentation,
}

[JsonConverter(typeof(JsonStringEnumConverter<RequirementKind>))]
public enum RequirementKind
{
    [JsonStringEnumMemberName("functional")] Functional,
    [JsonStringEnumMemberName("non-functional")] NonFunctional,
}

[JsonConverter(typeof(JsonStringEnumConverter<ChangeOperation>))]
public enum ChangeOperation
{
    [JsonStringEnumMemberName("create")] Create,
    [JsonStringEnumMemberName("modify")] Modify,
    [JsonStringEnumMemberName("delete")] Delete,
}

[JsonConverter(typeof(JsonStringEnumConverter<EvidenceKind>))]
public enum EvidenceKind
{
    [JsonStringEnumMemberName("boundary-unit-test")] BoundaryUnitTest,
    [JsonStringEnumMemberName("unit-test")] UnitTest,
    [JsonStringEnumMemberName("independent-consumer-test")] IndependentConsumerTest,
    [JsonStringEnumMemberName("integration-test")] IntegrationTest,
    [JsonStringEnumMemberName("measurement")] Measurement,
    [JsonStringEnumMemberName("review")] Review,
}

[JsonConverter(typeof(JsonStringEnumConverter<ArtifactKind>))]
public enum ArtifactKind
{
    [JsonStringEnumMemberName("scoped-file-delta")] ScopedFileDelta,
    [JsonStringEnumMemberName("criterion-report")] CriterionReport,
    [JsonStringEnumMemberName("integration-note")] IntegrationNote,
}

[JsonConverter(typeof(JsonStringEnumConverter<AgentKind>))]
public enum AgentKind
{
    [JsonStringEnumMemberName("claude-code")] ClaudeCode,
    [JsonStringEnumMemberName("codex")] Codex,
}

[JsonConverter(typeof(JsonStringEnumConverter<ExecutionMode>))]
public enum ExecutionMode
{
    [JsonStringEnumMemberName("confined-tools")] ConfinedTools,
    [JsonStringEnumMemberName("packet-only")] PacketOnly,
}
