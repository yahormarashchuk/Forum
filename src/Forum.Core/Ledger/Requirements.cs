namespace Forum.Core.Ledger;

// Private planning records. None of these types is reachable from Forum.Protocol, and the protocol
// serializer has no metadata for them (see ProtocolBoundaryTests).

public enum RequirementPriority
{
    Low,
    Normal,
    High,
    Critical,
}

public enum RequirementStatus
{
    /// <summary>Extracted or proposed, not yet confirmed by the user.</summary>
    Proposed,

    /// <summary>Confirmed by its owner; may be delegated.</summary>
    Accepted,

    /// <summary>Has an open conflict or undetermined value that only its owner can resolve.</summary>
    Unresolved,

    /// <summary>Explicitly deferred by the user; visible but not delegated.</summary>
    Deferred,
}

public enum ExposureClass
{
    /// <summary>May be restated in a public packet once approved.</summary>
    Exportable,

    /// <summary>May be paraphrased as an engineering obligation only after review.</summary>
    ReviewRequired,

    /// <summary>Never exported.</summary>
    Private,
}

public enum VerificationMethod
{
    Test,
    Review,
    Measurement,
    Inspection,
}

/// <summary>A message revision in a private chat. Never leaves the host.</summary>
public sealed record MessageRevisionRef(Guid ChatId, Guid MessageId, int Revision);

/// <summary>A UTF-16 span within the referenced message revision.</summary>
public sealed record TextSpan(int Start, int Length)
{
    public TextSpan Validated() => Start >= 0 && Length > 0 ? this : throw new ArgumentOutOfRangeException(nameof(Length), "Span must be non-empty and start at or after 0.");
}

/// <summary>Stable private requirement identity, e.g. "R17".</summary>
public readonly record struct RequirementId(string Value)
{
    public override string ToString() => Value;
}

/// <summary>Points at one immutable revision of a requirement.</summary>
public readonly record struct RequirementRevisionRef(RequirementId Id, int Revision);

/// <summary>One immutable revision of a normalized, atomic requirement.</summary>
public sealed record RequirementRevision
{
    public required RequirementId Id { get; init; }
    public required int Revision { get; init; }
    public required string NormativeText { get; init; }
    public required MessageRevisionRef SourceMessage { get; init; }
    public required TextSpan SourceSpan { get; init; }
    public required string Stakeholder { get; init; }
    public required RequirementPriority Priority { get; init; }
    public string? Rationale { get; init; }
    public required RequirementStatus Status { get; init; }
    public required ExposureClass Exposure { get; init; }
    public required VerificationMethod Verification { get; init; }
    public required DateTimeOffset RecordedAt { get; init; }

    public RequirementRevisionRef Ref => new(Id, Revision);
}

/// <summary>Identifies one revision of a delegated task by its public task ID.</summary>
public readonly record struct TaskRevisionRef(string TaskId, int Revision);

/// <summary>
/// Private trace from a requirement revision to a task revision's criterion and, once verified, to its evidence.
/// Many tasks may cover one requirement and many requirements may support one criterion.
/// </summary>
public sealed record TraceLink(RequirementRevisionRef Requirement, TaskRevisionRef Task, string CriterionId, string? EvidenceId = null);
