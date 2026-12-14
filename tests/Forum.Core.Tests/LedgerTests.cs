using Forum.Core.Ledger;

namespace Forum.Core.Tests;

public sealed class LedgerTests
{
    [Fact]
    public void SupersedingKeepsHistoryAndMakesEarlierRevisionsStale()
    {
        var v1 = LedgerFixtures.Requirement("R1", RequirementPriority.High, RequirementStatus.Proposed);
        var v2 = LedgerFixtures.Requirement("R1", RequirementPriority.High, RequirementStatus.Accepted, revision: 2);
        var before = RequirementLedger.Empty.Add(v1);

        var after = before.Supersede(v2);

        Assert.Equal(1, before.CurrentOf(v1.Id)!.Revision);
        Assert.Equal([v1, v2], after.History(v1.Id));
        Assert.False(after.IsCurrent(v1.Ref));
        Assert.True(after.IsCurrent(v2.Ref));
        Assert.Same(v1, after.Find(v1.Ref));
    }

    [Fact]
    public void RevisionsMustBeContiguousAndIdentitiesUnique()
    {
        var v1 = LedgerFixtures.Requirement("R1", RequirementPriority.High, RequirementStatus.Accepted);
        var ledger = RequirementLedger.Empty.Add(v1);

        Assert.Throws<InvalidOperationException>(() => ledger.Add(v1));
        Assert.Throws<ArgumentException>(() => ledger.Supersede(v1 with { Revision = 3 }));
        Assert.Throws<ArgumentException>(() => RequirementLedger.Empty.Add(v1 with { Revision = 2 }));
        Assert.Throws<InvalidOperationException>(() => ledger.Supersede(LedgerFixtures.Requirement("R2", RequirementPriority.High, RequirementStatus.Accepted, 2)));
    }

    [Fact]
    public void RequirementNeedsTextOwnerAndSourceSpan()
    {
        var valid = LedgerFixtures.Requirement("R1", RequirementPriority.High, RequirementStatus.Accepted);

        Assert.Throws<ArgumentException>(() => RequirementLedger.Empty.Add(valid with { NormativeText = " " }));
        Assert.Throws<ArgumentException>(() => RequirementLedger.Empty.Add(valid with { Stakeholder = "" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => RequirementLedger.Empty.Add(valid with { SourceSpan = new TextSpan(0, 0) }));
        Assert.Throws<ArgumentException>(() => RequirementLedger.Empty.Add(valid with { Id = new RequirementId("R1\n") }));
        Assert.Throws<ArgumentException>(() => RequirementLedger.Empty.Add(valid with { Id = new RequirementId(new string('R', 65)) }));
    }
}
