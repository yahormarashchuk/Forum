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

/// <summary>
/// Regular expressions for protocol v1 strings, in .NET form. Every pattern ends in \z (never $, which in
/// .NET also matches before a final newline). The schema carries the ECMA-262 form with $ instead of \z.
/// </summary>
public static class ProtocolPatterns
{
    public const string LocalId = @"^[A-Za-z][A-Za-z0-9._-]{0,63}\z";
    public const string Digest = @"^sha256:[0-9a-f]{64}\z";
    public const string ContractName = @"^[A-Za-z_][A-Za-z0-9_.]{0,127}\z";
    public const string Version = @"^[0-9A-Za-z][0-9A-Za-z.+-]{0,31}\z";
    public const string ExpiresAt = @"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z\z";

    /// <summary>One path segment; whole-path rules are in <see cref="PacketValidator.IsSafeRelativePath"/>.</summary>
    public const string PathSegment = @"^[A-Za-z0-9._ -]{1,255}\z";
}
