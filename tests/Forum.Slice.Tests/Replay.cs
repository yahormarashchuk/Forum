using System.Text.Json;
using System.Text.Json.Serialization;
using Forum.Core.Compiler;
using Microsoft.Extensions.AI;

namespace Forum.Slice.Tests;

/// <summary>One recorded real primary exchange. The response is the model's private draft for synthetic input.</summary>
internal sealed record RecordedExchange(
    string Case,
    string PromptVersion,
    string RequestDigest,
    string Endpoint,
    string Model,
    string? ServerVersion,
    int ContextTokens,
    DateTimeOffset RecordedAt,
    long? InputTokens,
    long? OutputTokens,
    long LatencyMs,
    string ResponseText);

internal static class Recordings
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string SourceDirectory([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.Combine(Path.GetDirectoryName(path)!, "Fixtures", "slice");

    public static string FileName(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "slice", name);

    public static RecordedExchange Load(string @case) =>
        JsonSerializer.Deserialize<RecordedExchange>(File.ReadAllText(FileName(@case + ".exchange.json")), Options)
        ?? throw new InvalidDataException("Empty recording " + @case);

    public static void Save(RecordedExchange exchange) =>
        File.WriteAllText(Path.Combine(SourceDirectory(), exchange.Case + ".exchange.json"), JsonSerializer.Serialize(exchange, Options) + "\n");
}

/// <summary>Replays a recorded answer only for the exact request it was recorded for.</summary>
internal sealed class ReplayChatClient(RecordedExchange recording) : IChatClient
{
    public int Calls { get; private set; }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Calls++;
        var digest = PrimaryPrompt.Digest(messages, options);
        if (digest != recording.RequestDigest)
        {
            throw new InvalidOperationException($"Prompt drift for '{recording.Case}': re-record with the live driver (FORUM_PRIMARY_ENDPOINT, FORUM_RECORD_FIXTURES=1).");
        }

        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, recording.ResponseText))
        {
            ModelId = recording.Model,
            Usage = new UsageDetails { InputTokenCount = recording.InputTokens, OutputTokenCount = recording.OutputTokens },
        });
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>Returns a fixed hand-written proposal, for deterministic compiler checks.</summary>
internal sealed class ScriptedChatClient(string responseText) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, responseText)) { ModelId = "scripted" });

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
