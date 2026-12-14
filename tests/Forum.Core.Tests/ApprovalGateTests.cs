using System.Text;
using Forum.Core.Approval;
using Forum.Core.Ledger;
using Forum.Protocol;

namespace Forum.Core.Tests;

public sealed class ApprovalGateTests
{
    private static readonly DispatchContext Context = new("2.1.323", "sha256:" + new string('b', 64), "subscription", "session-fixture-net10-v1");
    private static readonly byte[] Packet = Vectors.Valid("session-renewal");

    [Fact]
    public void AcceptedCriticalRequirementsAllowApproval()
    {
        var (ledger, links) = LedgerFixtures.Accepted();

        var result = ApprovalGate.Evaluate(Packet, ledger, links);

        Assert.True(result.CanApprove);
        Assert.Empty(result.Diagnostics);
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

        var result = ApprovalGate.Evaluate(Packet, ledger, links);

        Assert.False(result.CanApprove);
        Assert.Contains(result.Diagnostics, d => d.Code == LedgerDiagnosticCodes.RequirementUnresolved);
        Assert.Throws<InvalidOperationException>(() => ApprovalGate.Approve(Packet, ledger, links, Context, "owner", LedgerFixtures.Now));
    }

    [Fact]
    public void UnresolvedNonCriticalRequirementDoesNotBlock()
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        ledger = ledger.Add(LedgerFixtures.Requirement("R30", RequirementPriority.Normal, RequirementStatus.Unresolved));

        var result = ApprovalGate.Evaluate(Packet, ledger, [.. links, new(new RequirementRevisionRef(new RequirementId("R30"), 1), LedgerFixtures.Task, "A1")]);

        Assert.True(result.CanApprove);
    }

    [Fact]
    public void TraceToSupersededRevisionBlocksApproval()
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        ledger = ledger.Supersede(LedgerFixtures.Requirement("R17", RequirementPriority.Critical, RequirementStatus.Accepted, revision: 2));

        var result = ApprovalGate.Evaluate(Packet, ledger, links);

        Assert.False(result.CanApprove);
        Assert.Contains(result.Diagnostics, d => d.Code == LedgerDiagnosticCodes.RequirementStale);
    }

    [Fact]
    public void TraceToMissingCriterionOrUnknownRequirementBlocksApproval()
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        TraceLink[] broken = [.. links, new(new RequirementRevisionRef(new RequirementId("R99"), 1), LedgerFixtures.Task, "A9")];

        var result = ApprovalGate.Evaluate(Packet, ledger, broken);

        Assert.False(result.CanApprove);
        Assert.Contains(result.Diagnostics, d => d.Code == LedgerDiagnosticCodes.TraceCriterionMissing);
        Assert.Contains(result.Diagnostics, d => d.Code == LedgerDiagnosticCodes.RequirementUnknown);
    }

    [Fact]
    public void UntracedCriterionIsAVisibleWarning()
    {
        var (ledger, links) = LedgerFixtures.Accepted();

        var result = ApprovalGate.Evaluate(Packet, ledger, links.Take(1));

        Assert.True(result.CanApprove);
        Assert.Equal(LedgerDiagnosticCodes.UntracedCriterion, Assert.Single(result.Diagnostics).Code);
    }

    [Fact]
    public void LinksForOtherTaskRevisionsAreIgnored()
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        ledger = ledger.Add(LedgerFixtures.Requirement("R40", RequirementPriority.Critical, RequirementStatus.Unresolved));
        var other = new TraceLink(new RequirementRevisionRef(new RequirementId("R40"), 1), LedgerFixtures.Task with { Revision = 1 }, "A1");

        Assert.True(ApprovalGate.Evaluate(Packet, ledger, [.. links, other]).CanApprove);
    }

    [Theory]
    [InlineData("unknown-field")]
    [InlineData("duplicate-field")]
    [InlineData("private-field-conversation")]
    [InlineData("private-field-nested")]
    public void UnknownDuplicateOrPrivateFieldsBlockApproval(string vector)
    {
        var (ledger, links) = LedgerFixtures.Accepted();

        var result = ApprovalGate.Evaluate(Vectors.Invalid(vector), ledger, links);

        Assert.False(result.CanApprove);
        Assert.Null(result.Packet);
    }

    [Fact]
    public void ApprovalIsBoundToExactBytesAndContext()
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        var approval = ApprovalGate.Approve(Packet, ledger, links, Context, "owner", LedgerFixtures.Now);

        Assert.Equal(PacketCodec.Digest(Packet), approval.Binding.PacketDigest);
        Assert.True(ApprovalGate.IsValidFor(approval, Packet, Context, LedgerFixtures.Now));
    }

    [Fact]
    public void ChangingOneSemanticByteChangesTheDigestAndInvalidatesApproval()
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        var approval = ApprovalGate.Approve(Packet, ledger, links, Context, "owner", LedgerFixtures.Now);
        var changed = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Packet).Replace("8 hours", "9 hours", StringComparison.Ordinal));

        Assert.True(PacketCodec.Decode(changed).Succeeded);
        Assert.NotEqual(PacketCodec.Digest(Packet), PacketCodec.Digest(changed));
        Assert.False(ApprovalGate.IsValidFor(approval, changed, Context, LedgerFixtures.Now));
    }

    [Fact]
    public void EverySingleByteFlipInvalidatesApproval()
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        var approval = ApprovalGate.Approve(Packet, ledger, links, Context, "owner", LedgerFixtures.Now);
        for (var i = 0; i < Packet.Length; i++)
        {
            var mutated = (byte[])Packet.Clone();
            mutated[i] ^= 0x01;
            Assert.False(ApprovalGate.IsValidFor(approval, mutated, Context, LedgerFixtures.Now), $"byte {i}");
        }
    }

    [Theory]
    [InlineData("cli")]
    [InlineData("profile")]
    [InlineData("usage")]
    [InlineData("verifier")]
    public void ChangedRuntimeContextInvalidatesApproval(string change)
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        var approval = ApprovalGate.Approve(Packet, ledger, links, Context, "owner", LedgerFixtures.Now);
        var changed = change switch
        {
            "cli" => Context with { CliVersion = "2.1.324" },
            "profile" => Context with { NativeProfileDigest = "sha256:" + new string('c', 64) },
            "usage" => Context with { UsageMode = "api-credit" },
            _ => Context with { VerifierRecipeId = "other-recipe" },
        };

        Assert.False(ApprovalGate.IsValidFor(approval, Packet, changed, LedgerFixtures.Now));
    }

    [Fact]
    public void ApprovalExpiresWithThePacket()
    {
        var (ledger, links) = LedgerFixtures.Accepted();
        var approval = ApprovalGate.Approve(Packet, ledger, links, Context, "owner", LedgerFixtures.Now);

        Assert.True(ApprovalGate.IsValidFor(approval, Packet, Context, new DateTimeOffset(2026, 12, 15, 11, 59, 59, TimeSpan.Zero)));
        Assert.False(ApprovalGate.IsValidFor(approval, Packet, Context, new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero)));
    }
}
