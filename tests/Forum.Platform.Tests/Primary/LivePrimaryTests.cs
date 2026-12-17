using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forum.Core.Chats;
using Forum.Core.Primary;
using Forum.Platform.Primary;
using Forum.Platform.Storage;
using Microsoft.Extensions.AI;
using AiMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Forum.Platform.Tests.Primary;

/// <summary>
/// F11 live qualification against a real keyless local endpoint that serves both protocols (Ollama: native
/// /api/chat and OpenAI-compatible /v1). Skipped unless FORUM_PRIMARY_ENDPOINT is set (for example
/// http://127.0.0.1:11434/); FORUM_PRIMARY_MODEL selects the model and FORUM_EVIDENCE_DIR receives the probe report and
/// latency measurements. Sends only synthetic prompts.
/// </summary>
public sealed class LivePrimaryTests
{
    private const int Turns = 5;
    private const int Cancels = 3;

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task ProbesCompletesAndCancelsAgainstTheLiveEndpoint(PrimaryTransport transport)
    {
        var endpoint = Environment.GetEnvironmentVariable("FORUM_PRIMARY_ENDPOINT");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(endpoint), "Live: set FORUM_PRIMARY_ENDPOINT to a keyless primary endpoint.");
        var token = TestContext.Current.CancellationToken;
        var model = Environment.GetEnvironmentVariable("FORUM_PRIMARY_MODEL") ?? "qwen3:14b";
        // Thinking off: the profile states the reasoning setting it runs with, and probes use the same.
        var profile = FrozenProfile.Freeze(PrimaryProfile.Create("live " + transport, transport, new Uri(endpoint!), model, 8192, 256) with
        {
            Sampling = new PrimarySampling(Effort: ReasoningEffort.None),
            Deadlines = new PrimaryDeadlines(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10)),
        });
        var telemetry = new RecordingTelemetry();

        // Warm the model so load time is not counted as first-token latency.
        using (var warm = PrimaryClients.Create(profile, vault: null))
        {
            await warm.GetResponseAsync([new AiMessage(ChatRole.User, "Reply with: ok")], new ChatOptions { MaxOutputTokens = 8 }, token);
        }

        var report = await new CapabilityProber(TimeProvider.System).ProbeAsync(profile, null, telemetry, token);
        var observed = string.Join(", ", report.Observations.Select(o => o.Capability + "=" + o.State + ":" + o.Detail));
        Assert.True(report.State(PrimaryCapability.TextReply) == CapabilityState.ObservedWorking, observed);
        Assert.Equal(CapabilityState.ObservedWorking, report.State(PrimaryCapability.Streaming));
        Assert.Equal(CapabilityState.ObservedWorking, report.State(PrimaryCapability.StreamTermination));

        using var directory = new TestDirectory();
        await using var store = ChatDatabase.Open(directory.Options());
        await store.SaveProfileAsync(profile.Profile, 0, token);
        await store.SaveCapabilitiesAsync(profile.Profile.Id, profile.Fingerprint, report, token);
        var chat = await store.CreateChatAsync("live synthetic", token);
        var runner = new PrimaryTurnRunner(store, TimeProvider.System);
        using var client = PrimaryClients.Create(profile, vault: null, telemetry, report);
        var plan = PrimaryRequestPlan.Create(profile, report, new ChatOptions { MaxOutputTokens = 64, Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None } });

        var completed = new List<TurnRunOutcome>();
        Guid? parent = null;
        for (var i = 0; i < Turns; i++)
        {
            var turn = await store.SendAsync(chat.Id, "live-turn-" + i, parent, "Name one primary color in one word.", token);
            var outcome = await runner.RunAsync(client, plan, turn, [new AiMessage(ChatRole.User, turn.User.Content)], token);
            Assert.Equal(MessageStatus.Completed, outcome.Status);
            Assert.True(outcome.OutputChars > 0);
            completed.Add(outcome);
            parent = turn.Assistant.Id;
        }

        var cancelLatencies = new List<double>();
        for (var i = 0; i < Cancels; i++)
        {
            var turn = await store.SendAsync(chat.Id, "live-cancel-" + i, parent, "Count from 1 to 300, one number per line.", token);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var longPlan = PrimaryRequestPlan.Create(profile, report, new ChatOptions { MaxOutputTokens = 256, Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None } });
            var run = runner.RunAsync(client, longPlan, turn, [new AiMessage(ChatRole.User, turn.User.Content)], cancel.Token);
            while ((await store.GetBranchPageAsync(chat.Id, turn.Assistant.Id, null, 1, token)).Messages[^1].Content.Length == 0 && !run.IsCompleted)
            {
                await Task.Delay(10, token);
            }

            var started = Stopwatch.GetTimestamp();
            await cancel.CancelAsync();
            var outcome = await run;
            cancelLatencies.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Assert.Equal(MessageStatus.Cancelled, outcome.Status);
            Assert.True(outcome.DeliveryUnknown);
            parent = turn.Assistant.Id;
        }

        var streams = telemetry.Records.Where(r => r.Kind == PrimaryCallKind.Stream && r.Outcome == "COMPLETED").ToList();
        double[] Values(Func<PrimaryCallRecord, double?> pick) => [.. streams.Select(pick).OfType<double>()];
        JsonObject Summary(double[] values) => values.Length == 0
            ? new JsonObject { ["n"] = 0 }
            : new JsonObject { ["n"] = values.Length, ["p50"] = Evidence.Percentile(values, 50), ["p95"] = Evidence.Percentile(values, 95), ["max"] = Math.Round(values.Max(), 2) };

        var name = transport == PrimaryTransport.OpenAiCompatible ? "openai-compatible" : "ollama-native";
        Evidence.Write("f11-live-" + name + ".json", new JsonObject
        {
            ["transport"] = name,
            ["destination"] = profile.Profile.ChatUri.GetLeftPart(UriPartial.Authority),
            ["model"] = model,
            ["serverVersion"] = report.ServerVersion,
            ["adapter"] = report.AdapterVersion,
            ["recordedAt"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["capabilities"] = new JsonObject([.. report.Observations.Select(o => KeyValuePair.Create(o.Capability.ToString(), (JsonNode?)(o.State + (o.Detail is null ? string.Empty : " (" + o.Detail + ")"))))]),
            ["planDecisions"] = new JsonArray([.. plan.Decisions.Select(d => (JsonNode?)(d.Setting + ": " + d.Disposition + " - " + d.Reason))]),
            ["turns"] = new JsonObject
            {
                ["completed"] = completed.Count,
                ["inputTokens"] = new JsonArray([.. completed.Select(c => (JsonNode?)c.InputTokens)]),
                ["outputTokens"] = new JsonArray([.. completed.Select(c => (JsonNode?)c.OutputTokens)]),
            },
            ["latencyMs"] = new JsonObject
            {
                ["connect"] = Summary(Values(r => r.ConnectMs)),
                ["firstByte"] = Summary(Values(r => r.FirstByteMs)),
                ["firstToken"] = Summary(Values(r => r.FirstTokenMs)),
                ["streamDrain"] = Summary(Values(r => r.DrainMs)),
                ["total"] = Summary(Values(r => r.TotalMs)),
                ["cancelToReturn"] = Summary([.. cancelLatencies]),
            },
            ["droppedReasoningChars"] = telemetry.Records.Sum(r => r.DroppedReasoningChars),
        });

        TestContext.Current.TestOutputHelper?.WriteLine(JsonSerializer.Serialize(report.Observations.Select(o => o.Capability + "=" + o.State + ":" + o.Detail)));
    }
}
