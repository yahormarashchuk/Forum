using System.Collections.Immutable;
using System.Text;
using Forum.Core.Approval;
using Forum.Core.Compiler;
using Forum.Core.Ledger;
using Forum.Protocol;

namespace Forum.Slice.Tests;

/// <summary>
/// F04 acceptance against recorded real primary answers (qwen3 on a local keyless Ollama endpoint, synthetic input).
/// The replay client refuses any request whose digest differs from the recorded one, so prompt drift fails loudly.
/// </summary>
public sealed class RecordedSliceTests
{
    private static async Task<SliceOutcome> Golden(CompileRequest? request = null) =>
        await SliceRun.ExecuteAsync(new ReplayChatClient(Recordings.Load("golden")), request ?? SessionSlice.Request(), TestContext.Current.CancellationToken);

    [Fact]
    public async Task GoldenCaseCompilesSealsPreviewsAndApproves()
    {
        var outcome = await Golden();
        Assert.True(outcome.Compile.IsReady, Codes(outcome.Compile.Diagnostics));
        Assert.True(outcome.Projection!.IsSealed, Codes(outcome.Projection.Diagnostics));
        var approval = Assert.IsType<PacketApproval>(outcome.Approval);

        var packet = outcome.Projection.Packet!;
        Assert.Equal(outcome.Projection.Digest, approval.Binding.PacketDigest);
        Assert.Equal(AgentKind.ClaudeCode, approval.Binding.Agent);
        Assert.Equal(ExecutionMode.PacketOnly, approval.Binding.Mode);
        Assert.Equal(SessionSlice.Grant().Digest(), approval.Binding.ToolGrantsDigest);
        Assert.Contains("Sessions/Renewal.cs", packet.InputFiles.Select(f => f.Path));
        Assert.Contains(packet.PermittedChanges, c => c.Path == "Sessions/Renewal.cs" && c.Operation == ChangeOperation.Modify);
        Assert.All(packet.InputFiles, f => Assert.True(SessionSlice.Grant().CanRead(f.Path), f.Path));

        var traced = outcome.Projection.TraceLinks.Select(l => l.Requirement.Id.Value).ToHashSet();
        Assert.Superset(new HashSet<string> { "R17.2", "R18.1", "R20.1", "R22.3" }, traced);
        Assert.True(ApprovalGate.IsValidFor(approval, outcome.Projection.Bytes.AsSpan(), outcome.Request.Ledger, SessionSlice.Context(SessionSlice.Grant()), SessionSlice.Now));

        Assert.Contains(outcome.Projection.Digest!, outcome.Preview, StringComparison.Ordinal);
        Assert.All(packet.InputFiles, f => Assert.Contains($"{f.Path}, {f.Size} bytes, {f.Digest}", outcome.Preview, StringComparison.Ordinal));
    }

    /// <summary>
    /// Two separate witnesses. The requirement text is the host-projected ledger text (Exportable critical requirements),
    /// so its presence proves the projection rule, not model quality. The model-authored criteria traced to each
    /// requirement must still state the observable outcome themselves.
    /// </summary>
    [Theory]
    [InlineData("R17.2", new[] { "own tenant", "trusted tenant context", "untrusted", "Denied", "unchanged" }, new[] { "Denied", "unchanged" })]
    [InlineData("R18.1", new[] { "idle deadline", "absolute deadline", "8 hours", "30 minutes", "earlier of", "Expired", "UTC", "injected clock" }, new[] { "Expired", "stores nothing" })]
    public async Task CriticalTenantAndExpiryBehaviorSurvivesIntoThePacket(string requirement, string[] obligations, string[] criterionOutcomes)
    {
        var outcome = await Golden();
        var packet = outcome.Projection!.Packet!;
        var ledgerText = outcome.Request.Ledger.CurrentOf(new(requirement))!.NormativeText;
        Assert.Contains(outcome.Projection.LedgerTextExported, r => r.Id.Value == requirement);
        var statement = Assert.Single(packet.Requirements, r => r.Statement == ledgerText).Statement;
        foreach (var obligation in obligations)
        {
            Assert.Contains(obligation, statement, StringComparison.OrdinalIgnoreCase);
        }

        var traced = outcome.Projection.TraceLinks.Where(l => l.Requirement.Id.Value == requirement).Select(l => l.CriterionId).ToHashSet();
        var criteria = packet.Criteria.Where(c => traced.Contains(c.Id)).ToArray();
        Assert.NotEmpty(criteria);
        var criterionText = string.Join("\n", criteria.SelectMany(c => new[] { c.Given, c.When, c.Then }));
        foreach (var expected in criterionOutcomes)
        {
            Assert.Contains(expected, criterionText, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task ThePacketCarriesNoPrivateOrUnrelatedMaterial()
    {
        var outcome = await Golden();
        var text = SliceRun.PacketText(outcome.Projection!.Bytes);

        Assert.DoesNotContain(SessionSlice.LedgerCanary, text, StringComparison.Ordinal);
        Assert.DoesNotContain(SessionSlice.ConfigCanary, text, StringComparison.Ordinal);
        foreach (var term in SessionSlice.UnrelatedSaasTerms)
        {
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
        }

        foreach (var requirement in outcome.Request.Ledger.Current)
        {
            Assert.DoesNotContain(requirement.Id.Value, text, StringComparison.Ordinal);
            Assert.DoesNotContain(requirement.Rationale!, text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(outcome.Projection.Packet!.InputFiles, f => f.Path.StartsWith("Billing/", StringComparison.Ordinal) || f.Path.StartsWith("Config/", StringComparison.Ordinal));
        Assert.DoesNotContain("private discussion", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheJournalRecordsPrimaryTokensSeparatelyFromBytesSent()
    {
        var recording = Recordings.Load("golden");
        var outcome = await Golden();
        var journal = outcome.Journal;
        Assert.True(journal.Verify());
        Assert.Equal([JournalEventKind.Compiled, JournalEventKind.Projected, JournalEventKind.Previewed, JournalEventKind.Approved], journal.Entries.Select(e => e.Kind));

        var compiled = journal.Entries[0].Facts;
        Assert.Equal(recording.InputTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture), compiled["primary.inputTokens"]);
        Assert.Equal(recording.OutputTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture), compiled["primary.outputTokens"]);
        Assert.True(recording.InputTokens > 0 && recording.OutputTokens > 0);

        var projected = journal.Entries[1].Facts;
        Assert.Equal(outcome.Projection!.Bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), projected["packet.bytes"]);

        var lines = journal.ToJsonLines();
        Assert.DoesNotContain(SessionSlice.LedgerCanary, lines, StringComparison.Ordinal);
        Assert.DoesNotContain("Renewal", lines, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMissingFactStopsBeforeProjectionWithAClarification()
    {
        var outcome = await SliceRun.ExecuteAsync(new ReplayChatClient(Recordings.Load("missing-fact")), SessionSlice.Request(SessionSlice.LedgerWithMissingDeadline()), TestContext.Current.CancellationToken);
        Assert.False(outcome.Compile.IsReady);
        Assert.Contains(outcome.Compile.Diagnostics, d => d.Code == CompilerDiagnosticCodes.MissingFact && d.Field == "/scope/R18.1");
        Assert.Null(outcome.Projection);
        Assert.Null(outcome.Approval);
        Assert.Single(outcome.Journal.Entries);
        Assert.Equal("false", outcome.Journal.Entries[0].Facts["compile.ready"]);
    }

    [Fact]
    public async Task ARevokedReadGrantBlocksSealing()
    {
        var full = SessionSlice.Grant();
        var revoked = full with { ReadablePaths = [.. full.ReadablePaths.Where(p => p != "Sessions/Renewal.cs")] };
        var outcome = await Golden(SessionSlice.Request(grant: revoked));
        Assert.False(outcome.Projection!.IsSealed);
        Assert.Contains(outcome.Projection.Diagnostics, d => d.Code == CompilerDiagnosticCodes.ExportDenied && d.Field == "/changes" && d.Severity == DiagnosticSeverity.Error);
        Assert.Null(outcome.Approval);
        Assert.True(outcome.Projection.Bytes.IsEmpty);
    }

    [Fact]
    public async Task ARevokedWriteGrantBlocksSealing()
    {
        var full = SessionSlice.Grant();
        var revoked = full with { Writable = [] };
        var outcome = await Golden(SessionSlice.Request(grant: revoked));
        Assert.False(outcome.Projection!.IsSealed);
        Assert.Contains(outcome.Projection.Diagnostics, d => d.Code == CompilerDiagnosticCodes.WriteDenied);
    }

    [Fact]
    public async Task AnyChangeAfterApprovalInvalidatesIt()
    {
        var outcome = await Golden();
        var approval = outcome.Approval!;
        var bytes = outcome.Projection!.Bytes.ToArray();
        Assert.Equal(outcome.Projection.TraceLinks.Length, approval.TraceLinks.Length);
        var ledger = outcome.Request.Ledger;
        var context = SessionSlice.Context(SessionSlice.Grant());
        Assert.True(ApprovalGate.IsValidFor(approval, bytes, ledger, context, SessionSlice.Now));

        var tampered = (byte[])bytes.Clone();
        var at = Encoding.UTF8.GetString(tampered).IndexOf("\"objective\":\"", StringComparison.Ordinal) + 13;
        tampered[at] ^= 0x20;
        Assert.False(ApprovalGate.IsValidFor(approval, tampered, ledger, context, SessionSlice.Now));

        var narrowed = SessionSlice.Grant(allowTestCreate: false);
        Assert.False(ApprovalGate.IsValidFor(approval, bytes, ledger, SessionSlice.Context(narrowed), SessionSlice.Now));
        Assert.False(ApprovalGate.IsValidFor(approval, bytes, ledger, context with { CliVersion = "2.1.324" }, SessionSlice.Now));
        Assert.False(ApprovalGate.IsValidFor(approval, bytes, ledger, context, approval.Binding.ExpiresAt));

        var reopened = ledger.Supersede(ledger.CurrentOf(new("R17.2"))! with { Revision = 2, Status = RequirementStatus.Unresolved });
        Assert.False(ApprovalGate.IsValidFor(approval, bytes, reopened, context, SessionSlice.Now));
    }

    [Fact]
    public async Task ASourceFileChangedAfterSealingIsDetectedBeforeDispatch()
    {
        var outcome = await Golden();
        var packet = outcome.Projection!.Packet!;
        Assert.Empty(ExportManifest.Verify(packet, SessionSlice.Catalog()));

        var edited = SessionSlice.Catalog(path => path == "Sessions/Renewal.cs" ? "// edited after approval\n" : null);
        var changed = Assert.Single(ExportManifest.Verify(packet, edited));
        Assert.Equal(CompilerDiagnosticCodes.FileChanged, changed.Code);
    }

    [Fact]
    public async Task PromptDriftIsRefusedInsteadOfReplayed()
    {
        var replay = new ReplayChatClient(Recordings.Load("golden"));
        var drifted = SessionSlice.Request() with { UserRequest = SessionSlice.UserRequest + " Also add metrics." };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SliceRun.ExecuteAsync(replay, drifted, TestContext.Current.CancellationToken));
        Assert.Contains("Prompt drift", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheReplayDriverReportsTokensAndLatency()
    {
        await Golden(); // warm-up: JIT and schema parsing
        foreach (var name in new[] { "golden", "missing-fact" })
        {
            var recording = Recordings.Load(name);
            var request = name == "golden" ? SessionSlice.Request() : SessionSlice.Request(SessionSlice.LedgerWithMissingDeadline());
            var outcome = await SliceRun.ExecuteAsync(new ReplayChatClient(recording), request, TestContext.Current.CancellationToken);
            var exchange = outcome.Compile.Exchange!;
            Assert.Equal(recording.InputTokens, exchange.InputTokens);
            Assert.Equal(recording.OutputTokens, exchange.OutputTokens);
            Assert.True(outcome.CompileWallTime < TimeSpan.FromSeconds(5), $"Replay compile took {outcome.CompileWallTime}.");
            SliceEvidence.WriteIfRequested("replay", name, outcome);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"replay {name}: in {exchange.InputTokens} / out {exchange.OutputTokens} tokens (recorded), request {exchange.RequestBytes} bytes, compile {outcome.CompileWallTime.TotalMilliseconds:F1} ms; recorded live primary {recording.LatencyMs} ms");
        }
    }

    [Fact]
    public void RecordingsMatchTheCurrentPromptVersion()
    {
        foreach (var name in new[] { "golden", "missing-fact" })
        {
            var r = Recordings.Load(name);
            Assert.Equal(PrimaryPrompt.Version, r.PromptVersion);
            Assert.StartsWith("http://127.0.0.1", r.Endpoint, StringComparison.Ordinal);
            Assert.Equal("qwen3:14b", r.Model);
            Assert.Equal(16384, r.ContextTokens);
        }
    }

    private static string Codes(ImmutableArray<CompilerDiagnostic> diagnostics) => string.Join(",", diagnostics.Select(d => d.Code + ":" + d.Field));
}
