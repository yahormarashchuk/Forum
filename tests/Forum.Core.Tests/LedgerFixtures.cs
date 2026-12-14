using Forum.Core.Ledger;

namespace Forum.Core.Tests;

/// <summary>A synthetic private ledger for the session-renewal vector (task t-74 revision 2).</summary>
internal static class LedgerFixtures
{
    /// <summary>Unique synthetic markers that must never appear in public packet bytes.</summary>
    public const string Canary = "CANARY-7f3c-private-ledger";

    public static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    public static readonly TaskRevisionRef Task = new("t-74", 2);

    public static RequirementRevision Requirement(string id, RequirementPriority priority, RequirementStatus status, int revision = 1) => new()
    {
        Id = new RequirementId(id),
        Revision = revision,
        NormativeText = $"{Canary} {id} normative text from the private conversation.",
        SourceMessage = new MessageRevisionRef(Guid.Parse("00000000-0000-0000-0000-0000000000c1"), Guid.Parse("00000000-0000-0000-0000-0000000000a1"), 3),
        SourceSpan = new TextSpan(10, 40),
        Stakeholder = "owner",
        Priority = priority,
        Rationale = Canary + " rationale",
        Status = status,
        Exposure = ExposureClass.ReviewRequired,
        Verification = VerificationMethod.Test,
        RecordedAt = Now,
    };

    public static (RequirementLedger Ledger, TraceLink[] Links) Accepted()
    {
        var ledger = RequirementLedger.Empty
            .Add(Requirement("R17", RequirementPriority.Critical, RequirementStatus.Accepted))
            .Add(Requirement("R18", RequirementPriority.Critical, RequirementStatus.Accepted));
        TraceLink[] links =
        [
            new(new RequirementRevisionRef(new RequirementId("R17"), 1), Task, "A1"),
            new(new RequirementRevisionRef(new RequirementId("R18"), 1), Task, "A2"),
        ];
        return (ledger, links);
    }
}
