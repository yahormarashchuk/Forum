using System.Text;
using Forum.Core.Approval;
using Forum.Core.Ledger;
using Forum.Protocol;

namespace Forum.Core.Tests;

public sealed class ApprovalGateTests
{
    private static readonly DispatchContext Context = new(
        "2.1.323", "sha256:" + new string('b', 64), "sha256:" + new string('d', 64), "subscription", "session-fixture-net10-v1");

    private static readonly byte[] Packet = Vectors.Valid("session-renewal");
    private static readonly DateTimeOffset Now = LedgerFixtures.Now;

    private static GateResult Evaluate(byte[] packet, RequirementLedger ledger, IEnumerable<TraceLink> links) =>
        ApprovalGate.Evaluate(packet, ledger, links, Now);

    private static PacketApproval ApproveReference()
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        return ApprovalGate.Approve(Packet, ledger, links, Context, "owner", Now);
    }

    private static bool Valid(PacketApproval approval, byte[] packet, DispatchContext context, DateTimeOffset at)
    {
        var (ledger, _) = LedgerFixtures.Accepted();
        return ApprovalGate.IsValidFor(approval, packet, ledger, context, at);
    }

    [Fact]
    public void AcceptedCriticalRequirementsAllowApproval()
    {
        var (ledger, links) = LedgerFixtures.Accepted();

        var result = Evaluate(Packet, ledger, links);

        Assert.True(result.CanApprove);
        Assert.Empty(result.PacketDiagnostics);
        Assert.Empty(result.LedgerDiagnostics);
        Assert.Equal(PacketCodec.Digest(Packet), result.Digest);
    }

    [Theory]
    [InlineData(RequirementStatus.Unresolved)]
    [InlineData(RequirementStatus.Proposed)]
    [InlineData(RequirementStatus.Deferred)]
    public void UnresolvedCriticalRequirementBlocksApproval(RequirementStatus status)
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        ledger = ledger.Supersede(LedgerFixtures.Requirement("R18", RequirementPriority.Critical, status, revision: 2));
        links[1] = links[1] with { Requirement = new RequirementRevisionRef(new RequirementId("R18"), 2) };

        var result = Evaluate(Packet, ledger, links);

        Assert.False(result.CanApprove);
        Assert.Contains(result.LedgerDiagnostics, d => d.Code == LedgerDiagnosticCodes.RequirementUnresolved && d.Requirement == new RequirementId("R18"));
        Assert.Throws<InvalidOperationException>(() => ApprovalGate.Approve(Packet, ledger, links, Context, "owner", Now));
    }

    [Fact]
    public void UnresolvedNonCriticalRequirementDoesNotBlock()
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        ledger = ledger.Add(LedgerFixtures.Requirement("R30", RequirementPriority.Normal, RequirementStatus.Unresolved));

        var result = Evaluate(Packet, ledger, [.. links, new(new RequirementRevisionRef(new RequirementId("R30"), 1), LedgerFixtures.Task, "A1")]);

        Assert.True(result.CanApprove);
    }

    [Fact]
    public void TraceToSupersededRevisionBlocksApproval()
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        ledger = ledger.Supersede(LedgerFixtures.Requirement("R17", RequirementPriority.Critical, RequirementStatus.Accepted, revision: 2));

        var result = Evaluate(Packet, ledger, links);

        Assert.False(result.CanApprove);
        Assert.Contains(result.LedgerDiagnostics, d => d.Code == LedgerDiagnosticCodes.RequirementStale);
    }

    [Fact]
    public void TraceToMissingCriterionOrUnknownRequirementBlocksApproval()
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        TraceLink[] broken = [.. links, new(new RequirementRevisionRef(new RequirementId("R99"), 1), LedgerFixtures.Task, "A9")];

        var result = Evaluate(Packet, ledger, broken);

        Assert.False(result.CanApprove);
        Assert.Contains(result.LedgerDiagnostics, d => d.Code == LedgerDiagnosticCodes.TraceCriterionMissing);
        Assert.Contains(result.LedgerDiagnostics, d => d.Code == LedgerDiagnosticCodes.RequirementUnknown);
    }

    [Fact]
    public void AnUntracedCriterionBlocksApproval()
    {
        var (ledger, links) = LedgerFixtures.Accepted();

        var result = Evaluate(Packet, ledger, links.Take(1));

        Assert.False(result.CanApprove);
        Assert.Equal(LedgerDiagnosticCodes.UntracedCriterion, Assert.Single(result.LedgerDiagnostics).Code);
    }

    [Fact]
    public void LinksForOtherTaskRevisionsAreIgnored()
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        ledger = ledger.Add(LedgerFixtures.Requirement("R40", RequirementPriority.Critical, RequirementStatus.Unresolved));
        var other = new TraceLink(new RequirementRevisionRef(new RequirementId("R40"), 1), LedgerFixtures.Task with { Revision = 1 }, "A1");

        Assert.True(Evaluate(Packet, ledger, [.. links, other]).CanApprove);
    }

    [Theory]
    [InlineData("unknown-field")]
    [InlineData("duplicate-field")]
    [InlineData("private-field-conversation")]
    [InlineData("private-field-nested")]
    public void UnknownDuplicateOrPrivateFieldsBlockApproval(string vector)
    {
        var (ledger, links) = LedgerFixtures.Accepted();

        var result = Evaluate(Vectors.Invalid(vector), ledger, links);

        Assert.False(result.CanApprove);
        Assert.Null(result.Packet);
    }

    [Fact]
    public void ExpiredOrOverlongPacketCannotBeApproved()
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        var expiresAt = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

        Assert.Contains(ApprovalGate.Evaluate(Packet, ledger, links, expiresAt).LedgerDiagnostics, d => d.Code == LedgerDiagnosticCodes.PacketExpired);
        Assert.Contains(ApprovalGate.Evaluate(Packet, ledger, links, expiresAt - TimeSpan.FromDays(8)).LedgerDiagnostics, d => d.Code == LedgerDiagnosticCodes.LifetimeExceeded);
        Assert.True(ApprovalGate.Evaluate(Packet, ledger, links, expiresAt - TimeSpan.FromDays(7)).CanApprove);
    }

    [Fact]
    public void ApprovalIsBoundToExactBytesAndContext()
    {
        var approval = ApproveReference();

        Assert.Equal(PacketCodec.Digest(Packet), approval.Binding.PacketDigest);
        Assert.True(Valid(approval, Packet, Context, Now));
    }

    [Fact]
    public void ChangingOneSemanticByteChangesTheDigestAndInvalidatesApproval()
    {
        var approval = ApproveReference();
        var changed = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Packet).Replace("8 hours", "9 hours", StringComparison.Ordinal));

        Assert.True(PacketCodec.Decode(changed).Succeeded);
        Assert.NotEqual(PacketCodec.Digest(Packet), PacketCodec.Digest(changed));
        Assert.False(Valid(approval, changed, Context, Now));
    }

    [Fact]
    public void EverySingleByteFlipInvalidatesApproval()
    {
        var approval = ApproveReference();
        for (var i = 0; i < Packet.Length; i++)
        {
            var mutated = (byte[])Packet.Clone();
            mutated[i] ^= 0x01;
            Assert.False(Valid(approval, mutated, Context, Now), $"byte {i}");
        }
    }

    [Theory]
    [InlineData("cli")]
    [InlineData("profile")]
    [InlineData("tools")]
    [InlineData("usage")]
    [InlineData("verifier")]
    public void ChangedRuntimeContextInvalidatesApproval(string change)
    {
        var approval = ApproveReference();
        var changed = change switch
        {
            "cli" => Context with { CliVersion = "2.1.324" },
            "profile" => Context with { NativeProfileDigest = "sha256:" + new string('c', 64) },
            "tools" => Context with { ToolGrantsDigest = "sha256:" + new string('e', 64) },
            "usage" => Context with { UsageMode = "api-credit" },
            _ => Context with { VerifierRecipeId = "other-recipe" },
        };

        Assert.False(Valid(approval, Packet, changed, Now));
    }

    [Fact]
    public void ApprovalHoldsOnlyBetweenApprovalAndExpiry()
    {
        var approval = ApproveReference();

        Assert.False(Valid(approval, Packet, Context, Now - TimeSpan.FromSeconds(1)));
        Assert.True(Valid(approval, Packet, Context, new DateTimeOffset(2026, 12, 15, 11, 59, 59, TimeSpan.Zero)));
        Assert.False(Valid(approval, Packet, Context, new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void SupersedingOrReopeningATracedRequirementAfterApprovalInvalidatesIt()
    {
        var approval = ApproveReference();
        var (ledger, links) = LedgerFixtures.Accepted();
        var reopened = ledger.Supersede(LedgerFixtures.Requirement("R17", RequirementPriority.Critical, RequirementStatus.Unresolved, revision: 2));

        Assert.True(ApprovalGate.IsValidFor(approval, Packet, ledger, Context, Now));
        Assert.False(ApprovalGate.IsValidFor(approval, Packet, reopened, Context, Now));
    }

    [Fact]
    public void TheApprovalKeepsItsOwnTraceLinksAndDetectsEdits()
    {
        var approval = ApproveReference();
        var (ledger, links) = LedgerFixtures.Accepted();
        Assert.Equal(links.Length, approval.TraceLinks.Length);
        Assert.Equal(ApprovalGate.TraceLinksDigest(approval.TraceLinks), approval.Binding.TraceLinksDigest);

        Assert.False(ApprovalGate.IsValidFor(approval with { TraceLinks = [] }, Packet, ledger, Context, Now));
        Assert.False(ApprovalGate.IsValidFor(approval with { TraceLinks = [.. approval.TraceLinks.Skip(1)] }, Packet, ledger, Context, Now));
    }
}
