using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Forum.Core.Primary;
using Forum.Platform.Primary;
using Microsoft.Extensions.AI;

namespace Forum.Platform.Tests.Primary;

internal sealed class RecordingTelemetry : IPrimaryTelemetry
{
    public ConcurrentQueue<PrimaryCallRecord> Records { get; } = new();

    public void Record(PrimaryCallRecord record) => Records.Enqueue(record);
}

/// <summary>Profiles, clients and wire chunks for both transports against a synthetic server.</summary>
internal static class Kit
{
    public const string Model = "synthetic-model";

    public static readonly PrimaryDeadlines Fast = new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20));

    public static PrimaryProfile Profile(PrimaryTransport transport, Uri baseUri, PrimaryDeadlines? deadlines = null) =>
        PrimaryProfile.Create("synthetic " + transport, transport, baseUri, Model, 8192, 1024) with { Deadlines = deadlines ?? Fast };

    public static PrimaryChatClient Client(PrimaryProfile profile, string? secret = null, IPrimaryTelemetry? telemetry = null) =>
        PrimaryClients.Create(FrozenProfile.Freeze(profile), secret, telemetry, streamUsage: true);

    public static PrimaryChatClient Client(PrimaryTransport transport, SyntheticPrimaryServer server, IPrimaryTelemetry? telemetry = null, PrimaryDeadlines? deadlines = null) =>
        Client(Profile(transport, server.BaseUri, deadlines), null, telemetry);

    public static List<ChatMessage> Ask(string text = "synthetic question") => [new ChatMessage(ChatRole.User, text)];

    /// <summary>A complete streamed answer of <paramref name="pieces"/> in the transport's own framing.</summary>
    public static SyntheticResponse Stream(PrimaryTransport transport, IReadOnlyList<string> pieces, bool done = true, bool holdOpen = false) =>
        transport == PrimaryTransport.OpenAiCompatible
            ? SyntheticResponse.Sse([.. pieces.Select(Delta), .. done ? new[] { Finish("stop"), Usage(11, pieces.Count) } : []], done, holdOpen)
            : SyntheticResponse.Ndjson([.. pieces.Select(NdLine), .. done ? new[] { NdDone(11, pieces.Count) } : []], holdOpen);

    public static string Delta(string text) => new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = new JsonObject { ["content"] = text } }) }.ToJsonString();

    public static string Finish(string reason) => new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = new JsonObject(), ["finish_reason"] = reason }) }.ToJsonString();

    public static string Usage(int input, int output) => new JsonObject { ["choices"] = new JsonArray(), ["usage"] = new JsonObject { ["prompt_tokens"] = input, ["completion_tokens"] = output, ["total_tokens"] = input + output } }.ToJsonString();

    public static string NdLine(string text) => new JsonObject { ["model"] = Model, ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text }, ["done"] = false }.ToJsonString();

    public static string NdDone(int input, int output) => new JsonObject { ["model"] = Model, ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = "" }, ["done"] = true, ["done_reason"] = "stop", ["prompt_eval_count"] = input, ["eval_count"] = output }.ToJsonString();

    public static async Task<(string Text, List<ChatResponseUpdate> Updates)> Drain(IAsyncEnumerable<ChatResponseUpdate> stream)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in stream)
        {
            updates.Add(update);
        }

        return (string.Concat(updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text)), updates);
    }

    public static TheoryData<PrimaryTransport> Transports => [PrimaryTransport.OpenAiCompatible, PrimaryTransport.OllamaNative];
}
