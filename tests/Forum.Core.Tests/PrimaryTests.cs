using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Forum.Core.Primary;
using Microsoft.Extensions.AI;

namespace Forum.Core.Tests;

/// <summary>F11 deterministic rules: profile validation, request plans, context budget and structured repair.</summary>
public sealed partial class PrimaryTests
{
    private static readonly JsonElement AnswerSchema = JsonDocument.Parse("""{"type":"object","properties":{"answer":{"type":"integer"}},"required":["answer"]}""").RootElement.Clone();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static PrimaryProfile Profile(string uri = "http://127.0.0.1:11434/", PrimaryTransport transport = PrimaryTransport.OllamaNative) =>
        PrimaryProfile.Create("p", transport, new Uri(uri), "m", 4096, 512);

    public static TheoryData<string, string> Refusals => new()
    {
        { "http://primary.example/", "ENDPOINT_INSECURE" },
        { "http://localhost:11434/", "ENDPOINT_INSECURE" },
        { "http://192.168.1.20:11434/", "ENDPOINT_INSECURE" },
        { "https://user:pw@primary.example/", "ENDPOINT_INVALID" },
        { "https://primary.example/?key=1", "ENDPOINT_INVALID" },
        { "ftp://primary.example/", "ENDPOINT_INVALID" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void InsecureOrCredentialBearingEndpointsAreRefused(string uri, string code) =>
        Assert.Equal(code, Assert.Throws<PrimaryProfileException>(() => FrozenProfile.Freeze(Profile(uri))).Code);

    [Fact]
    public void LoopbackHttpIsAllowedLanHttpIsAnExplicitDecisionAndSecretsNeedTls()
    {
        Assert.Equal(EndpointLocality.Loopback, FrozenProfile.Freeze(Profile("http://127.0.0.1:11434")).Profile.Locality);
        Assert.Equal(EndpointLocality.Loopback, FrozenProfile.Freeze(Profile("http://[::1]:11434/")).Profile.Locality);
        Assert.Equal(EndpointLocality.Lan, FrozenProfile.Freeze(Profile("http://192.168.1.20:11434/") with { AllowLanHttp = true }).Profile.Locality);
        Assert.Equal(EndpointLocality.Remote, FrozenProfile.Freeze(Profile("https://primary.example/")).Profile.Locality);

        var auth = new PrimaryAuth("Authorization", "ref-1", "Bearer");
        Assert.Equal("AUTH_INSECURE", Assert.Throws<PrimaryProfileException>(() => FrozenProfile.Freeze(Profile("http://192.168.1.20:11434/") with { AllowLanHttp = true, Auth = auth })).Code);
        Assert.Equal("AUTH_HEADER_NOT_ALLOWED", Assert.Throws<PrimaryProfileException>(() => FrozenProfile.Freeze(Profile("https://primary.example/") with { Auth = new PrimaryAuth("Cookie", "ref-1") })).Code);
        Assert.Equal("LIMIT_INVALID", Assert.Throws<PrimaryProfileException>(() => FrozenProfile.Freeze(Profile() with { MaxOutputTokens = 4000 })).Code);
        Assert.Equal("TRUST_ROOT_INVALID", Assert.Throws<PrimaryProfileException>(() => FrozenProfile.Freeze(Profile("https://primary.example/") with { TrustRootsPem = ["not a certificate"] })).Code);
    }

    [Fact]
    public void TheFingerprintCoversEveryBehaviorChangingField()
    {
        var baseline = Profile("https://primary.example/");
        var fingerprint = FrozenProfile.Freeze(baseline).Fingerprint;
        Assert.Equal(fingerprint, FrozenProfile.Freeze(baseline with { BaseUri = new Uri("https://primary.example") }).Fingerprint);
        Assert.Equal(fingerprint, FrozenProfile.Freeze(baseline with { BaseUri = new Uri("HTTPS://Primary.Example:443/") }).Fingerprint);
        Assert.NotEqual(fingerprint, FrozenProfile.Freeze(baseline with { Model = "m2" }).Fingerprint);
        Assert.NotEqual(fingerprint, FrozenProfile.Freeze(baseline with { Sampling = new PrimarySampling(Temperature: 0.1) }).Fingerprint);
        Assert.NotEqual(fingerprint, FrozenProfile.Freeze(baseline with { Auth = new PrimaryAuth("X-Api-Key", "r") }).Fingerprint);
        Assert.NotEqual(fingerprint, FrozenProfile.Freeze(baseline with { DisabledCapabilities = [PrimaryCapability.Seed] }).Fingerprint);
    }

    [Fact]
    public void ThePlanNeverChangesTheModelAndShowsEverySettingDecision()
    {
        var frozen = FrozenProfile.Freeze(Profile() with { Sampling = new PrimarySampling(Temperature: 0.4, Seed: 3) });
        Assert.Equal("MODEL_OVERRIDE_REFUSED", Assert.Throws<PrimaryProfileException>(() => PrimaryRequestPlan.Create(frozen, null, new ChatOptions { ModelId = "bigger" })).Code);

        var plan = PrimaryRequestPlan.Create(frozen, null, new ChatOptions { MaxOutputTokens = 100_000 });
        Assert.Equal("m", plan.Options.ModelId);
        Assert.Equal(512, plan.Options.MaxOutputTokens);
        Assert.Equal(0.4f, plan.Options.Temperature);
        Assert.Equal(3, plan.Options.Seed);
        Assert.All(plan.Decisions, d => Assert.Equal("not yet observed", d.Reason));

        var now = DateTimeOffset.UtcNow;
        var failing = new CapabilityReport("k", "d", "m", null, "a", now, now.AddHours(1),
            [new(PrimaryCapability.JsonSchema, CapabilityState.ObservedFailing), new(PrimaryCapability.JsonMode, CapabilityState.ObservedFailing), new(PrimaryCapability.ToolCalls, CapabilityState.ObservedFailing)]);
        var degraded = PrimaryRequestPlan.Create(frozen, failing, new ChatOptions
        {
            ResponseFormat = ChatResponseFormat.ForJsonSchema(AnswerSchema, "a"),
            Tools = [AIFunctionFactory.CreateDeclaration("f", "d", JsonDocument.Parse("""{"type":"object"}""").RootElement)],
        });
        Assert.Null(degraded.Options.ResponseFormat);
        Assert.Null(degraded.Options.Tools);
        Assert.Contains(degraded.Decisions, d => d is { Setting: "response_format", Disposition: SettingDisposition.Dropped });
        Assert.Contains(degraded.Decisions, d => d is { Setting: "tools", Disposition: SettingDisposition.Dropped });
    }

    [Fact]
    public void TheContextBudgetReservesOutputAndOverheadAndNeverTrimsMandatoryInput()
    {
        var profile = Profile();
        var budget = PrimaryContext.InputBudget(profile, 0);
        Assert.Equal(4096 - 512 - 256, budget);

        var system = new ChatMessage(ChatRole.System, "rules");
        var turn = new ChatMessage(ChatRole.User, "question");
        var history = Enumerable.Range(0, 40).Select(i => new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, i + new string('x', 300))).ToList();
        var plan = PrimaryContext.Build(profile, [system], history, turn);
        Assert.Same(system, plan.Messages[0]);
        Assert.Same(turn, plan.Messages[^1]);
        Assert.True(plan.OmittedHistory > 0);
        Assert.Same(history[^1], plan.Messages[^2]);
        Assert.True(plan.EstimatedInputTokens <= plan.InputBudget);

        // Tools and schemas cost budget; calibration only ever shrinks what fits.
        var withTools = PrimaryContext.Build(profile, [system], history, turn, new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(AnswerSchema, "a") }, calibration: 2);
        Assert.True(withTools.IncludedHistory < plan.IncludedHistory);

        var huge = new ChatMessage(ChatRole.System, new string('y', 20_000));
        var refused = Assert.Throws<ContextBudgetException>(() => PrimaryContext.Build(profile, [huge], history, turn));
        Assert.Equal("CONTEXT_MANDATORY_EXCEEDS", refused.Code);
        Assert.True(refused.NeededTokens > refused.AvailableTokens);
        Assert.Equal(1.5, PrimaryContext.Calibrate(1, 100, 150));
        Assert.Equal(4, PrimaryContext.Calibrate(1, 100, 10_000));
    }

    [Fact]
    public async Task AMalformedStructuredAnswerGetsOneRepairThenRemainsAnEditableDraft()
    {
        var frozen = FrozenProfile.Freeze(Profile());
        var bad = new ScriptedClient("""{"answer": "five"}""", """{"answer": 5, } trailing""");
        var outcome = await StructuredReply.RequestAsync(bad, frozen, null, [new ChatMessage(ChatRole.User, "2+3?")], AnswerSchema, "answer", Parse, Token);
        Assert.Null(outcome.Value);
        Assert.Equal("""{"answer": 5, } trailing""", outcome.Draft);
        Assert.Equal(2, outcome.Calls);
        Assert.Equal(2, bad.Calls.Count);
        Assert.NotEmpty(outcome.Diagnostics);
        Assert.Contains("did not match", bad.Calls[1].Messages[^1].Text, StringComparison.Ordinal);
        Assert.Equal(StructuredMode.Schema, outcome.Mode);

        var repaired = new ScriptedClient("not json", """{"answer":5}""");
        var fixedOutcome = await StructuredReply.RequestAsync(repaired, frozen, null, [new ChatMessage(ChatRole.User, "2+3?")], AnswerSchema, "answer", Parse, Token);
        Assert.Equal(5, fixedOutcome.Value!.Answer);
        Assert.Equal(2, fixedOutcome.Calls);

        // Schema mode failing on this endpoint: JSON mode plus the schema stated in the prompt.
        var now = DateTimeOffset.UtcNow;
        var report = new CapabilityReport("k", "d", "m", null, "a", now, now.AddHours(1), [new(PrimaryCapability.JsonSchema, CapabilityState.ObservedFailing)]);
        var json = new ScriptedClient("""{"answer":5}""");
        var jsonOutcome = await StructuredReply.RequestAsync(json, frozen, report, [new ChatMessage(ChatRole.User, "2+3?")], AnswerSchema, "answer", Parse, Token);
        Assert.Equal(StructuredMode.Json, jsonOutcome.Mode);
        Assert.Same(ChatResponseFormat.Json, json.Calls[0].Options!.ResponseFormat);
        Assert.Contains("\"answer\"", json.Calls[0].Messages[^1].Text, StringComparison.Ordinal);

        static StructuredParse<SumAnswer> Parse(string text) =>
            StructuredReply.Strict(text, AnswerContext.Default.SumAnswer, a => a.Answer is < 0 or > 1000 ? ["answer out of range"] : []);
    }

    [Theory]
    [InlineData("v1:chat")]
    [InlineData("https:/x")]
    [InlineData("a//b")]
    [InlineData("../v1/chat")]
    [InlineData("v1/chat?x=1")]
    [InlineData("v1/ch%61t")]
    public void APathThatCouldLeaveTheBaseUriIsRefused(string path)
    {
        var profile = PrimaryProfile.Create("p", PrimaryTransport.OpenAiCompatible, new Uri("https://primary.example/base/"), "m", 4096, 512);
        Assert.Equal("PATH_INVALID", Assert.Throws<PrimaryProfileException>(() => FrozenProfile.Freeze(profile with { ChatPath = path })).Code);
        Assert.Equal("PATH_INVALID", Assert.Throws<PrimaryProfileException>(() => FrozenProfile.Freeze(profile with { ModelsPath = path })).Code);
        Assert.Equal("https://primary.example/base/v1/chat/completions", FrozenProfile.Freeze(profile).Profile.ChatUri.AbsoluteUri);
    }

    [Fact]
    public async Task TheRepairCallIsBudgetedAndSkippedWhenNothingFits()
    {
        // 4096-token window, 512 reserved for output: a 60 000-character invalid answer cannot be echoed whole.
        var frozen = FrozenProfile.Freeze(Profile());
        var big = new ScriptedClient("{\"answer\": \"" + new string('x', 60_000) + "\"}", """{"answer":5}""");
        var outcome = await StructuredReply.RequestAsync(big, frozen, null, [new ChatMessage(ChatRole.User, "2+3?")], AnswerSchema, "answer", Parse, Token);
        Assert.Equal(5, outcome.Value!.Answer);
        var repair = big.Calls[1].Messages;
        Assert.True(PrimaryContext.EnsureFits(frozen.Profile, repair, big.Calls[1].Options) > 0);
        Assert.True(repair[^2].Text.Length < 60_000);

        // Mandatory input that leaves no room for even an empty repair: one call, then the draft.
        var tight = new ScriptedClient("not json");
        var mandatory = new ChatMessage(ChatRole.User, new string('y', 9_700));
        var drafted = await StructuredReply.RequestAsync(tight, frozen, null, [mandatory], AnswerSchema, "answer", Parse, Token);
        Assert.Equal(1, drafted.Calls);
        Assert.Single(tight.Calls);
        Assert.Equal("not json", drafted.Draft);

        // Mandatory input that does not fit at all is refused before any call.
        var none = new ScriptedClient();
        await Assert.ThrowsAsync<ContextBudgetException>(() => StructuredReply.RequestAsync(none, frozen, null, [new ChatMessage(ChatRole.User, new string('z', 20_000))], AnswerSchema, "answer", Parse, Token));
        Assert.Empty(none.Calls);
    }

    private static StructuredParse<SumAnswer> Parse(string text) => StructuredReply.Strict(text, AnswerContext.Default.SumAnswer);

    internal sealed record SumAnswer(int Answer);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true)]
    [JsonSerializable(typeof(SumAnswer))]
    internal sealed partial class AnswerContext : JsonSerializerContext;

    private sealed class ScriptedClient(params string[] answers) : IChatClient
    {
        private int _next;

        public List<(ImmutableArray<ChatMessage> Messages, ChatOptions? Options)> Calls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls.Add(([.. messages], options));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answers[_next++])));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
            {
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
