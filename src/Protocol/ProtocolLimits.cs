namespace Forum.Protocol;

/// <summary>
/// Count, length, depth and byte bounds for protocol v1. The published JSON Schema
/// (src/Protocol/sealed-packet.v1.schema.json) carries the same values; a parity test keeps them equal.
/// </summary>
public static class ProtocolLimits
{
    public const string SchemaVersion = "1.0";

    /// <summary>One protocol frame (docs/DELEGATION-PROTOCOL.md).</summary>
    public const int MaxPacketBytes = 1024 * 1024;

    /// <summary>Deepest legal nesting: packet object → criteria array → criterion object → evidence array.</summary>
    public const int MaxDepth = 4;

    public const int MaxDiagnostics = 32;
    public const long MaxInputFileBytes = 8L * 1024 * 1024;
    public const long MaxTotalInputBytes = 64L * 1024 * 1024;
    public const long MaxResultBytes = 32L * 1024 * 1024;
    public const int MaxResultFiles = 256;
    public const int MaxDurationSeconds = 24 * 60 * 60;
    public const int MaxRevision = 1_000_000;

    /// <summary>Maximum length in Unicode scalar values, keyed by "Type.jsonProperty".</summary>
    public static IReadOnlyDictionary<string, int> StringLengths { get; } = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["SealedPacket.schemaVersion"] = 8,
        ["SealedPacket.taskId"] = 64,
        ["SealedPacket.objective"] = 500,
        ["SealedPacket.authorizedPurpose"] = 1000,
        ["SealedPacket.constraints[]"] = 500,
        ["SealedPacket.buildRecipeId"] = 64,
        ["SealedPacket.completion"] = 1000,
        ["SealedPacket.expiresAt"] = 20,
        ["PublicRequirement.id"] = 64,
        ["PublicRequirement.statement"] = 1000,
        ["InterfaceReference.name"] = 128,
        ["InterfaceReference.version"] = 32,
        ["InterfaceReference.source"] = 260,
        ["DependencyInput.name"] = 64,
        ["DependencyInput.digest"] = 71,
        ["InputFile.path"] = 260,
        ["InputFile.digest"] = 71,
        ["PermittedChange.path"] = 260,
        ["AcceptanceCriterion.id"] = 64,
        ["AcceptanceCriterion.given"] = 1000,
        ["AcceptanceCriterion.when"] = 1000,
        ["AcceptanceCriterion.then"] = 1000,
    };

    /// <summary>Maximum array length, keyed by "Type.jsonProperty".</summary>
    public static IReadOnlyDictionary<string, int> ArrayCounts { get; } = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["SealedPacket.constraints"] = 32,
        ["SealedPacket.requirements"] = 64,
        ["SealedPacket.interfaces"] = 64,
        ["SealedPacket.dependencyInputs"] = 32,
        ["SealedPacket.inputFiles"] = 256,
        ["SealedPacket.permittedChanges"] = 256,
        ["SealedPacket.criteria"] = 64,
        ["SealedPacket.expectedArtifacts"] = 8,
        ["AcceptanceCriterion.evidence"] = 8,
    };

    /// <summary>Arrays that must contain at least one item.</summary>
    public static IReadOnlySet<string> NonEmptyArrays { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "SealedPacket.permittedChanges",
        "SealedPacket.criteria",
        "SealedPacket.expectedArtifacts",
        "AcceptanceCriterion.evidence",
    };
}
