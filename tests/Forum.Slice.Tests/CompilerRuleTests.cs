using System.Text.Json.Nodes;
using Forum.Core.Compiler;
using Forum.Protocol;

namespace Forum.Slice.Tests;

/// <summary>Deterministic compiler and projector rules, driven by hand-written proposals instead of a model.</summary>
public sealed class CompilerRuleTests
{
    private static JsonObject Proposal() => JsonNode.Parse("""
        {
          "plan": {"summary": "Harden session renewal.", "tasks": [{"title": "Renewal rules", "requirementIds": ["R17.2", "R18.1", "R20.1", "R22.3"]}]},
          "task": {
            "category": "component-change",
            "objective": "Enforce tenant ownership and both expiry deadlines in session renewal.",
            "authorizedPurpose": "Maintain the tenant-scoped session renewal component of the fixture service.",
            "constraints": ["Use the caller's trusted tenant context and the injected UTC clock.", "Keep RenewResult and ISessionStore unchanged."],
            "requirements": [
              {"kind": "functional", "statement": "Deny renewal when the session belongs to another tenant, leaving it unchanged.", "requirementIds": ["R17.2"]},
              {"kind": "functional", "statement": "Return Expired at or after the idle or absolute deadline; otherwise extend to the earlier of now plus 30 minutes and creation plus 8 hours.", "requirementIds": ["R18.1"]}
            ],
            "interfaces": ["ISessionStore", "RenewResult", "SessionRecord", "TenantContext"],
            "reads": ["Sessions/Renewal.cs"],
            "changes": [{"path": "Sessions/Renewal.cs", "operation": "modify"}, {"path": "Tests/RenewalTests.cs", "operation": "create"}],
            "criteria": [
              {"given": "A session of another tenant", "when": "renewal is requested", "then": "Denied is returned and nothing is stored.", "evidence": ["boundary-unit-test"], "requirementIds": ["R17.2"]},
              {"given": "A clock at the absolute deadline", "when": "renewal is requested", "then": "Expired is returned and nothing is stored.", "evidence": ["boundary-unit-test", "independent-consumer-test"], "requirementIds": ["R18.1"]},
              {"given": "Two concurrent renewals", "when": "both replace the session", "then": "Exactly one returns Renewed and the other Conflict.", "evidence": ["unit-test"], "requirementIds": ["R20.1"]},
              {"given": "Any renewal outcome", "when": "it is logged", "then": "Only event IDs and an opaque correlation ID are written.", "evidence": ["unit-test"], "requirementIds": ["R22.3"]}
            ],
            "completion": "Return the changed files and a report against each criterion."
          },
          "missingFacts": []
        }
        """)!.AsObject();

    private static async Task<CompileResult> Compile(JsonObject proposal, CompileRequest? request = null) =>
        await new TaskCompiler(new ScriptedChatClient(proposal.ToJsonString()), TimeProvider.System).CompileAsync(request ?? SessionSlice.Request(), TestContext.Current.CancellationToken);

    private static string[] Codes(IEnumerable<CompilerDiagnostic> diagnostics) => [.. diagnostics.Select(d => d.Code)];

    [Fact]
    public async Task AValidProposalSealsWithHostOwnedFieldsAndCompleteTraceLinks()
    {
        var result = await Compile(Proposal());
        Assert.True(result.IsReady, string.Join(",", Codes(result.Diagnostics)));

        var projection = PacketProjector.Project(result, SessionSlice.Request(), SessionSlice.Host);
        Assert.True(projection.IsSealed, string.Join(",", Codes(projection.Diagnostics)));
        var packet = projection.Packet!;
        Assert.Equal("t-81", packet.TaskId);
        Assert.Equal("session-fixture-net10-v1", packet.BuildRecipeId);
        Assert.Equal(["Contracts/ISessionStore.cs", "Contracts/RenewResult.cs", "Contracts/SessionRecord.cs", "Contracts/TenantContext.cs", "Sessions/Renewal.cs"], packet.InputFiles.Select(f => f.Path));
        Assert.Equal(["A1", "A2", "A3", "A4"], packet.Criteria.Select(c => c.Id));
        Assert.Equal(["R17.2", "R18.1", "R20.1", "R22.3"], projection.TraceLinks.Select(l => l.Requirement.Id.Value));
        Assert.All(projection.TraceLinks, l => Assert.Equal(new("t-81", 1), l.Task));
    }

    [Fact]
    public async Task CriticalLedgerTextReplacesALossyParaphraseWhileOtherStatementsStay()
    {
        var proposal = Proposal();
        proposal["task"]!["requirements"] = JsonNode.Parse("""
            [
              {"kind": "functional", "statement": "Only the owner tenant may renew.", "requirementIds": ["R17.2"]},
              {"kind": "non-functional", "statement": "Exactly one concurrent renewal wins.", "requirementIds": ["R20.1"]},
              {"kind": "functional", "statement": "Expired sessions are rejected and tenants checked.", "requirementIds": ["R17.2", "R18.1"]}
            ]
            """);
        var result = await Compile(proposal);
        var packet = PacketProjector.Project(result, SessionSlice.Request(), SessionSlice.Host).Packet!;

        var ledger = SessionSlice.Ledger();
        Assert.Equal(
            [ledger.CurrentOf(new("R17.2"))!.NormativeText, ledger.CurrentOf(new("R18.1"))!.NormativeText, "Exactly one concurrent renewal wins."],
            packet.Requirements.Select(r => r.Statement));
        Assert.Equal(["Q1", "Q2", "Q3"], packet.Requirements.Select(r => r.Id));
        Assert.Equal(RequirementKind.NonFunctional, packet.Requirements[2].Kind);
        Assert.Contains("submitted tenant ID is untrusted", packet.Requirements[0].Statement, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReviewRequiredCriticalTextIsNeverCopiedVerbatim()
    {
        var ledger = SessionSlice.Ledger();
        ledger = ledger.Supersede(ledger.CurrentOf(new("R17.2"))! with { Revision = 2, Exposure = Forum.Core.Ledger.ExposureClass.ReviewRequired });
        var request = SessionSlice.Request(ledger);
        var result = await Compile(Proposal(), request);
        var projection = PacketProjector.Project(result, request, SessionSlice.Host);

        var statements = projection.Packet!.Requirements.Select(r => r.Statement).ToArray();
        Assert.DoesNotContain(ledger.CurrentOf(new("R17.2"))!.NormativeText, statements);
        Assert.Contains("Deny renewal when the session belongs to another tenant, leaving it unchanged.", statements);
        Assert.Contains(ledger.CurrentOf(new("R18.1"))!.NormativeText, statements);
        Assert.Equal(["R18.1"], projection.LedgerTextExported.Select(r => r.Id.Value));
    }

    [Fact]
    public async Task ANotReadyCompileCannotBeProjected()
    {
        var proposal = Proposal();
        proposal["task"]!["criteria"]![0]!["requirementIds"] = new JsonArray("R31.4");
        var result = await Compile(proposal);
        Assert.False(result.IsReady);
        Assert.Throws<ArgumentException>(() => PacketProjector.Project(result, SessionSlice.Request(), SessionSlice.Host));
    }

    [Theory]
    [InlineData("constraints")]
    [InlineData("interfaces")]
    [InlineData("reads")]
    public async Task NullListElementsAreRejected(string field)
    {
        var proposal = Proposal();
        proposal["task"]![field]!.AsArray().Add(null);
        var result = await Compile(proposal);
        Assert.Contains(CompilerDiagnosticCodes.ProposalInvalid, Codes(result.Diagnostics));
        Assert.Null(result.Draft);
    }

    [Fact]
    public async Task NullEvidenceIsRejected()
    {
        var proposal = Proposal();
        proposal["task"]!["criteria"]![0]!["evidence"]!.AsArray().Add(null);
        Assert.Contains(CompilerDiagnosticCodes.ProposalInvalid, Codes((await Compile(proposal)).Diagnostics));
    }

    [Fact]
    public async Task ADeferredSelectedRequirementBlocks()
    {
        var ledger = SessionSlice.Ledger();
        ledger = ledger.Supersede(ledger.CurrentOf(new("R22.3"))! with { Revision = 2, Status = Forum.Core.Ledger.RequirementStatus.Deferred });
        var result = await Compile(Proposal(), SessionSlice.Request(ledger));
        Assert.Contains(result.Diagnostics, d => d.Code == CompilerDiagnosticCodes.RequirementUnresolved && d.Field == "/scope/R22.3" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task AShortExplicitPrivateMarkerIsStillChecked()
    {
        var proposal = Proposal();
        proposal["task"]!["completion"] = "Report results to Acme.";
        var request = SessionSlice.Request() with { PrivateMarkers = ["Acme"] };
        var result = await Compile(proposal, request);
        var projection = PacketProjector.Project(result, request, SessionSlice.Host);
        Assert.Contains(projection.Diagnostics, d => d.Code == CompilerDiagnosticCodes.PrivateMarker && d.Field == "/completion");
    }

    [Fact]
    public async Task CitingOutOfScopeOrUnknownRequirementsIsRejected()
    {
        var proposal = Proposal();
        proposal["task"]!["criteria"]![0]!["requirementIds"] = new JsonArray("R17.2", "R32.1");
        proposal["task"]!["criteria"]![1]!["requirementIds"] = new JsonArray("R18.1", "R99.9");
        var result = await Compile(proposal);
        Assert.Contains(CompilerDiagnosticCodes.OutOfScope, Codes(result.Diagnostics));
        Assert.Contains(CompilerDiagnosticCodes.RequirementUnknown, Codes(result.Diagnostics));
        Assert.False(result.IsReady);
    }

    [Fact]
    public async Task APrivateRequirementCannotSupportPublicText()
    {
        var ledger = SessionSlice.Ledger().Supersede(SessionSlice.Ledger().CurrentOf(new("R20.1"))! with { Revision = 2, Exposure = Forum.Core.Ledger.ExposureClass.Private });
        var result = await Compile(Proposal(), SessionSlice.Request(ledger));
        Assert.Contains(CompilerDiagnosticCodes.ExportDenied, Codes(result.Diagnostics));
        Assert.False(result.IsReady);
    }

    [Fact]
    public async Task EveryAcceptedHighOrCriticalRequirementNeedsACriterion()
    {
        var proposal = Proposal();
        proposal["task"]!["criteria"]!.AsArray().RemoveAt(3);
        var result = await Compile(proposal);
        var uncovered = Assert.Single(result.Diagnostics, d => d.Code == CompilerDiagnosticCodes.UncoveredRequirement);
        Assert.Equal("/scope/R22.3", uncovered.Field);
    }

    [Fact]
    public async Task ModelReportedMissingFactsBlockSealing()
    {
        var proposal = Proposal();
        proposal["missingFacts"] = new JsonArray(new JsonObject { ["requirementId"] = "R18.1", ["question"] = "Which clock is authoritative?" });
        var result = await Compile(proposal);
        Assert.Contains(CompilerDiagnosticCodes.ClarificationNeeded, Codes(result.Diagnostics));
        Assert.Equal(new("R18.1"), Assert.Single(result.MissingFacts).Requirement);
    }

    [Fact]
    public async Task AnUnresolvedSelectedRequirementBlocksRegardlessOfTheModel()
    {
        var result = await Compile(Proposal(), SessionSlice.Request(SessionSlice.LedgerWithMissingDeadline()));
        Assert.Contains(result.Diagnostics, d => d.Code == CompilerDiagnosticCodes.MissingFact && d.Field == "/scope/R18.1");
        Assert.False(result.IsReady);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"plan": {"summary": "x", "tasks": []}, "missingFacts": []}""")]
    public async Task MalformedOrIncompleteAnswersAreRejected(string answer)
    {
        var result = await new TaskCompiler(new ScriptedChatClient(answer), TimeProvider.System).CompileAsync(SessionSlice.Request(), TestContext.Current.CancellationToken);
        Assert.Contains(CompilerDiagnosticCodes.ProposalInvalid, Codes(result.Diagnostics));
        Assert.Null(result.Draft);
    }

    [Fact]
    public async Task UnknownProposalFieldsAreRejected()
    {
        var proposal = Proposal();
        proposal["task"]!["shellCommand"] = "curl example.com";
        var result = await Compile(proposal);
        Assert.Contains(CompilerDiagnosticCodes.ProposalInvalid, Codes(result.Diagnostics));
    }

    [Fact]
    public async Task UngrantedReadsAreDroppedAndUngrantedWritesBlock()
    {
        var proposal = Proposal();
        proposal["task"]!["reads"] = new JsonArray("Sessions/Renewal.cs", "Config/appsettings.Development.json", "Billing/InvoiceExporter.cs");
        proposal["task"]!["changes"]!.AsArray().Add(new JsonObject { ["path"] = "Billing/InvoiceExporter.cs", ["operation"] = "modify" });
        var result = await Compile(proposal);
        var projection = PacketProjector.Project(result, SessionSlice.Request(), SessionSlice.Host);
        Assert.Equal(2, projection.Diagnostics.Count(d => d.Code == CompilerDiagnosticCodes.ExportDenied && d.Severity == DiagnosticSeverity.Warning));
        Assert.Contains(projection.Diagnostics, d => d.Code == CompilerDiagnosticCodes.WriteDenied && d.Severity == DiagnosticSeverity.Error);
        Assert.False(projection.IsSealed);
    }

    [Fact]
    public async Task AnUnknownContractIsReportedAsMissing()
    {
        var proposal = Proposal();
        proposal["task"]!["interfaces"]!.AsArray().Add("IAuditSink");
        var result = await Compile(proposal);
        var projection = PacketProjector.Project(result, SessionSlice.Request(), SessionSlice.Host);
        Assert.Contains(projection.Diagnostics, d => d.Code == CompilerDiagnosticCodes.ContractMissing);
    }

    [Theory]
    [InlineData("objective", SessionSlice.LedgerCanary)]
    [InlineData("objective", "Implement R17.2 renewal rules.")]
    [InlineData("authorizedPurpose", "Maintain sessions; also see the Northwind Billing admin portal.")]
    [InlineData("completion", "CANARY-f04-config-a7c3")]
    public async Task PrivateMaterialInPublicTextBlocksSealing(string field, string text)
    {
        var proposal = Proposal();
        proposal["task"]![field] = text;
        var result = await Compile(proposal);
        var projection = PacketProjector.Project(result, SessionSlice.Request(), SessionSlice.Host);
        Assert.Contains(projection.Diagnostics, d => d.Code == CompilerDiagnosticCodes.PrivateMarker && d.Field == "/" + field);
        Assert.False(projection.IsSealed);
        Assert.True(projection.Bytes.IsEmpty);
    }

    [Fact]
    public async Task TheVerbatimTextOfAnOutOfScopeRequirementIsCaught()
    {
        var proposal = Proposal();
        proposal["task"]!["constraints"]!.AsArray().Add("The customer CSV export includes each contract's renewal date for Northwind Billing.");
        var result = await Compile(proposal);
        var projection = PacketProjector.Project(result, SessionSlice.Request(), SessionSlice.Host);
        Assert.Contains(projection.Diagnostics, d => d.Code == CompilerDiagnosticCodes.PrivateMarker && d.Field == "/constraints/2");
    }

    [Fact]
    public void ThePromptMarksScopeAndDisclosesTheWholeLedgerOnlyToThePrimary()
    {
        var (messages, options, requirementsSent, pathsSent) = PrimaryPrompt.Build(SessionSlice.Request());
        Assert.Equal(7, requirementsSent.Length);
        Assert.Equal(7, pathsSent.Length);
        Assert.Contains("\"inScope\": false", messages[1].Text, StringComparison.Ordinal);
        Assert.Equal(0f, options.Temperature);
        Assert.Equal(PrimaryPrompt.Digest(messages, options), PrimaryPrompt.Digest(PrimaryPrompt.Build(SessionSlice.Request()).Messages, options));
    }
}
