using Forum.Core.Primary;
using Forum.Platform.Primary;
using Microsoft.Extensions.AI;

namespace Forum.Platform.Tests.Primary;

/// <summary>Capability probes against capable and limited synthetic endpoints, and the visible plan they drive.</summary>
public sealed class ProberTests
{
    private static readonly string[] SyntheticPrompts = [CapabilityProber.TextPrompt, CapabilityProber.JsonPrompt, CapabilityProber.SchemaPrompt, CapabilityProber.ToolPrompt];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task ACapableEndpointIsObservedWorkingForEveryCapability(PrimaryTransport transport)
    {
        await using var server = new SyntheticPrimaryServer(SyntheticModel.Handler(transport));
        var profile = FrozenProfile.Freeze(Kit.Profile(transport, server.BaseUri));
        var report = await new CapabilityProber(TimeProvider.System).ProbeAsync(profile, null, null, Token);

        Assert.All(report.Observations, o => Assert.True(o.State == CapabilityState.ObservedWorking, o.ToString()));
        Assert.Equal(Enum.GetValues<PrimaryCapability>().Length, report.Observations.Length);
        Assert.Equal("listed", report.Observations.Single(o => o.Capability == PrimaryCapability.ModelListing).Detail);
        Assert.Equal(transport == PrimaryTransport.OllamaNative ? "0.0.0-synthetic" : null, report.ServerVersion);
        Assert.Equal(CapabilityReport.KeyFor(profile.Profile, report.ServerVersion, report.AdapterVersion), report.CacheKey);
        Assert.True(report.IsFresh(DateTimeOffset.UtcNow));

        // Only the published synthetic prompts went out, each generation once, never with a different model.
        var generations = server.Requests.Where(r => r.Method == "POST").ToList();
        Assert.Equal(9, generations.Count);
        Assert.All(generations, r =>
        {
            Assert.Equal(Kit.Model, (string?)r.Json["model"]);
            Assert.All(r.Json["messages"]!.AsArray(), m => Assert.Contains((string?)m!["content"], SyntheticPrompts));
        });
        Assert.Equal(CapabilityProber.Describe(profile).Steps.Length, Enum.GetValues<PrimaryCapability>().Length - 3);
    }

    [Fact]
    public async Task ALimitedEndpointIsRecordedHonestlyAndThePlanDropsOrDowngradesVisibly()
    {
        var limits = new SyntheticLimits { RejectSeed = true, RejectSchema = true, IgnoreTools = true, NoStreamUsage = true, NoListing = true };
        await using var server = new SyntheticPrimaryServer(SyntheticModel.Handler(PrimaryTransport.OpenAiCompatible, limits));
        var profile = FrozenProfile.Freeze(Kit.Profile(PrimaryTransport.OpenAiCompatible, server.BaseUri) with
        {
            DisabledCapabilities = [PrimaryCapability.ReasoningEffort],
        });
        var report = await new CapabilityProber(TimeProvider.System).ProbeAsync(profile, null, null, Token);

        Assert.Equal(CapabilityState.ObservedWorking, report.State(PrimaryCapability.TextReply));
        Assert.Equal(CapabilityState.ObservedWorking, report.State(PrimaryCapability.JsonMode));
        Assert.Equal(CapabilityState.ObservedFailing, report.State(PrimaryCapability.Seed));
        Assert.Equal(CapabilityState.ObservedFailing, report.State(PrimaryCapability.JsonSchema));
        Assert.Equal(CapabilityState.ObservedFailing, report.State(PrimaryCapability.ToolCalls));
        Assert.Equal(CapabilityState.ObservedFailing, report.State(PrimaryCapability.StreamUsage));
        Assert.Equal(CapabilityState.ObservedFailing, report.State(PrimaryCapability.ModelListing));
        Assert.Equal(CapabilityState.Disabled, report.State(PrimaryCapability.ReasoningEffort));
        Assert.Equal("HTTP_STATUS_400", report.Observations.Single(o => o.Capability == PrimaryCapability.Seed).Detail);
        Assert.Equal("no_tool_call", report.Observations.Single(o => o.Capability == PrimaryCapability.ToolCalls).Detail);
        Assert.DoesNotContain(server.Requests, r => r.Method == "POST" && r.Json.ContainsKey("reasoning_effort"));

        var plan = PrimaryRequestPlan.Create(profile, report, new ChatOptions
        {
            Seed = 3,
            Temperature = 0.5f,
            ResponseFormat = ChatResponseFormat.ForJsonSchema(System.Text.Json.JsonDocument.Parse("""{"type":"object"}""").RootElement, "x"),
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High },
        });
        Assert.Null(plan.Options.Seed);
        Assert.Null(plan.Options.Reasoning);
        Assert.Equal(0.5f, plan.Options.Temperature);
        Assert.Same(ChatResponseFormat.Json, plan.Options.ResponseFormat);
        Assert.Contains(plan.Decisions, d => d is { Setting: "seed", Disposition: SettingDisposition.Dropped });
        Assert.Contains(plan.Decisions, d => d is { Setting: "reasoning_effort", Disposition: SettingDisposition.Dropped, Reason: "disabled in profile" });
        Assert.Contains(plan.Decisions, d => d is { Setting: "response_format", Disposition: SettingDisposition.Downgraded });
        Assert.Contains(plan.Decisions, d => d is { Setting: "temperature", Disposition: SettingDisposition.Sent, Reason: "observed working" });
        Assert.Equal(Kit.Model, plan.Options.ModelId);

        // Stream usage observed failing: the factory stops asking for it.
        using var client = PrimaryClients.Create(profile, vault: null, capabilities: report);
        await Kit.Drain(client.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token));
        Assert.False(server.Requests.Last().Json.ContainsKey("stream_options"));
    }

    [Fact]
    public async Task ReadsAreRetriedWithBackoffButGenerationsAreNot()
    {
        var listings = 0;
        await using var server = new SyntheticPrimaryServer(request =>
        {
            if (request.Method == "GET" && Interlocked.Increment(ref listings) < 3)
            {
                var busy = SyntheticResponse.Json("""{"error":"busy"}""", 429);
                busy.Headers.Add(("Retry-After", "0"));
                return busy;
            }

            return request.Method == "GET" ? SyntheticModel.Handler(PrimaryTransport.OpenAiCompatible)(request) : SyntheticResponse.Json("""{"error":"overloaded"}""", 503);
        });
        var profile = FrozenProfile.Freeze(Kit.Profile(PrimaryTransport.OpenAiCompatible, server.BaseUri));
        var report = await new CapabilityProber(TimeProvider.System).ProbeAsync(profile, null, null, Token);

        Assert.Equal(CapabilityState.ObservedWorking, report.State(PrimaryCapability.ModelListing));
        Assert.Equal(3, server.Requests.Count(r => r.Method == "GET"));
        Assert.Equal(CapabilityState.ObservedFailing, report.State(PrimaryCapability.TextReply));

        // Nine generation probes, nine requests: none was repeated after its failure.
        Assert.Equal(9, server.Requests.Count(r => r.Method == "POST"));
    }

    [Fact]
    public void ACacheKeyChangesWithDestinationAuthScopeModelServerAndAdapter()
    {
        var baseline = Kit.Profile(PrimaryTransport.OpenAiCompatible, new Uri("https://primary.example/"));
        var key = CapabilityReport.KeyFor(baseline, "1", "a/1");
        Assert.Equal(key, CapabilityReport.KeyFor(baseline with { Name = "renamed" }, "1", "a/1"));
        Assert.NotEqual(key, CapabilityReport.KeyFor(baseline with { BaseUri = new Uri("https://other.example/") }, "1", "a/1"));
        Assert.NotEqual(key, CapabilityReport.KeyFor(baseline with { Model = "other" }, "1", "a/1"));
        Assert.NotEqual(key, CapabilityReport.KeyFor(baseline with { Auth = new PrimaryAuth("Authorization", "ref", "Bearer") }, "1", "a/1"));
        Assert.NotEqual(key, CapabilityReport.KeyFor(baseline, "2", "a/1"));
        Assert.NotEqual(key, CapabilityReport.KeyFor(baseline, "1", "a/2"));
    }

    [Fact]
    public async Task ProbesRunWithTheProfilesOwnReasoningSetting()
    {
        // A thinking model probed with reasoning on can spend the probe budget on hidden text; the profile's choice applies.
        await using var server = new SyntheticPrimaryServer(SyntheticModel.Handler(PrimaryTransport.OllamaNative));
        var profile = FrozenProfile.Freeze(Kit.Profile(PrimaryTransport.OllamaNative, server.BaseUri) with { Sampling = new PrimarySampling(Effort: ReasoningEffort.None) });
        await new CapabilityProber(TimeProvider.System).ProbeAsync(profile, null, null, Token);
        Assert.All(server.Requests.Where(r => r.Method == "POST"), r => Assert.False((bool)r.Json["think"]!));
    }

    [Fact]
    public async Task AnAuthenticationFailureStopsTheProbeInsteadOfSpendingQuota()
    {
        await using var server = new SyntheticPrimaryServer(r => r.Method == "POST" ? SyntheticResponse.Json("{}", 401) : SyntheticModel.Handler(PrimaryTransport.OpenAiCompatible)(r));
        var report = await new CapabilityProber(TimeProvider.System).ProbeAsync(FrozenProfile.Freeze(Kit.Profile(PrimaryTransport.OpenAiCompatible, server.BaseUri)), null, null, Token);
        Assert.Single(server.Requests, r => r.Method == "POST");
        Assert.Equal(CapabilityState.ObservedFailing, report.State(PrimaryCapability.TextReply));
        Assert.Equal(CapabilityState.Unknown, report.State(PrimaryCapability.JsonSchema));
        Assert.Equal("skipped_after_HTTP_STATUS_401", report.Observations.Single(o => o.Capability == PrimaryCapability.Seed).Detail);
        Assert.Equal(Enum.GetValues<PrimaryCapability>().Length, report.Observations.Length);
    }
}
