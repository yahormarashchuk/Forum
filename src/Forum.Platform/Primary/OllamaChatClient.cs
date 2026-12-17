using System.Text.Json.Nodes;
using Forum.Core.Primary;
using Microsoft.Extensions.AI;

namespace Forum.Platform.Primary;

/// <summary>
/// Ollama native adapter (docs/LLM-INTEGRATION.md "Ollama native"): /api/chat with a stream of JSON objects ending in
/// <c>"done": true</c>, optional counters and <c>format</c> for structured values. Options map natively (num_ctx,
/// num_predict, think). The model's thinking text is dropped at ingress.
/// </summary>
public sealed class OllamaChatClient : PrimaryChatClient
{
    private readonly bool _sendContext;
    private readonly bool? _legacyThink;

    /// <param name="profile">A frozen <see cref="PrimaryTransport.OllamaNative"/> profile.</param>
    /// <param name="secret">The value of the profile's auth header, read from the vault; null without auth.</param>
    /// <param name="telemetry">Receives timing and outcome records (no content).</param>
    /// <param name="handler">Test seam; must not follow redirects.</param>
    public OllamaChatClient(FrozenProfile profile, string? secret = null, IPrimaryTelemetry? telemetry = null, HttpMessageHandler? handler = null)
        : base(Require(profile), secret, telemetry, handler)
    {
        _sendContext = true;
        _legacyThink = false;
    }

    /// <summary>The F04 keyless form: https, or http on a loopback IP literal.</summary>
    /// <param name="endpoint">Configured endpoint origin.</param>
    /// <param name="model">Model name served by the endpoint.</param>
    /// <param name="think">Ollama reasoning switch; false keeps reasoning out of the answer, null omits it.</param>
    /// <param name="contextTokens">Context window to request (num_ctx); omitted when null.</param>
    /// <param name="timeout">Whole-request timeout; defaults to 10 minutes.</param>
    /// <param name="handler">Test seam; must not follow redirects.</param>
    public OllamaChatClient(Uri endpoint, string model, bool? think = false, int? contextTokens = null, TimeSpan? timeout = null, HttpMessageHandler? handler = null)
        : base(Legacy(endpoint, model, contextTokens, timeout), null, null, handler)
    {
        _sendContext = contextTokens is not null;
        _legacyThink = think;
    }

    public override string AdapterVersion => "ollama-native/1";

    private protected override string ProviderName => "ollama";

    private protected override string StreamMediaType => "application/x-ndjson";

    public override async Task<string?> ServerVersionAsync(CancellationToken cancellationToken = default)
    {
        await using var exchange = await GetAsync("api/version", PrimaryCallKind.ServerVersion, cancellationToken).ConfigureAwait(false);
        var body = Wire.Object(await exchange.ReadAllAsync(64 * 1024).ConfigureAwait(false));
        exchange.Complete("COMPLETED", 0, 0);
        return Wire.String(body, "version") is { Length: > 0 and <= 64 } version ? version : null;
    }

    private protected override JsonObject BuildRequest(IReadOnlyList<ChatMessage> messages, ChatOptions? options, bool stream)
    {
        var request = new JsonObject
        {
            ["model"] = Profile.Profile.Model,
            ["messages"] = Messages(messages, options),
            ["stream"] = stream,
        };

        if (options?.Reasoning?.Effort is { } effort)
        {
            request["think"] = effort == ReasoningEffort.None ? false : Effort(effort);
        }
        else if (_legacyThink is { } think)
        {
            request["think"] = think;
        }

        if (options?.ResponseFormat is ChatResponseFormatJson json)
        {
            request["format"] = Schema(json) ?? "json";
        }

        if (Tools(options) is { } tools)
        {
            request["tools"] = tools;
        }

        var native = new JsonObject();
        if (options?.Temperature is { } temperature)
        {
            native["temperature"] = temperature;
        }

        if (options?.TopP is { } topP)
        {
            native["top_p"] = topP;
        }

        if (options?.Seed is { } seed)
        {
            native["seed"] = seed;
        }

        if (_sendContext)
        {
            // Ollama silently truncates prompts beyond its default window; always ask for the configured one.
            native["num_ctx"] = Profile.Profile.ContextTokens;
        }

        if (options?.MaxOutputTokens is { } max)
        {
            native["num_predict"] = max;
        }

        if (native.Count > 0)
        {
            request["options"] = native;
        }

        return request;
    }

    private protected override ChatResponse ParseResponse(JsonObject body, out int droppedReasoning)
    {
        Wire.ThrowIfError(body);
        var message = Wire.Obj(body, "message") ?? throw Wire.Malformed();
        if (Wire.Bool(body, "done") != true)
        {
            throw new PrimaryEndpointException(PrimaryErrorCodes.StreamTruncated, requestSent: true);
        }

        droppedReasoning = Wire.Dropped(message, "thinking");
        var contents = new List<AIContent>();
        if (Wire.String(message, "content") is { Length: > 0 } raw)
        {
            var text = ThinkBlockFilter.Strip(raw, out var inline);
            droppedReasoning += inline;
            if (text.Length > 0)
            {
                contents.Add(new TextContent(text));
            }
        }
        else if (message["content"] is null)
        {
            throw Wire.Malformed();
        }

        contents.AddRange(ToolCalls(message, 0));
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            ModelId = Wire.String(body, "model") ?? Profile.Profile.Model,
            FinishReason = contents.Any(c => c is FunctionCallContent) ? ChatFinishReason.ToolCalls : Finish(Wire.String(body, "done_reason") ?? "stop"),
            Usage = Usage(body),
        };
    }

    private protected override StreamDecoder CreateDecoder() => new NdjsonDecoder(Profile.Profile.Model);

    private protected override IEnumerable<string> ParseModels(JsonObject body) =>
        (Wire.Array(body, "models") ?? throw Wire.Malformed()).Select(m => Wire.String(m as JsonObject ?? throw Wire.Malformed(), "name") ?? throw Wire.Malformed());

    private static UsageDetails Usage(JsonObject body) => new() { InputTokenCount = Wire.Long(body, "prompt_eval_count"), OutputTokenCount = Wire.Long(body, "eval_count") };

    private static List<FunctionCallContent> ToolCalls(JsonObject message, int already)
    {
        var calls = Wire.Array(message, "tool_calls") ?? [];
        if (already + calls.Count > MaxToolCalls)
        {
            throw new PrimaryEndpointException("TOOL_CALLS_EXCEEDED", requestSent: true);
        }

        var result = new List<FunctionCallContent>();
        foreach (var node in calls)
        {
            var call = node as JsonObject ?? throw Wire.Malformed();
            var function = Wire.Obj(call, "function") ?? throw Wire.Malformed();
            var arguments = function["arguments"] switch
            {
                null => "{}",
                JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String => v.GetValue<string>(),
                JsonNode n => n.ToJsonString(),
            };
            result.Add(ToolCall(Wire.String(call, "id") ?? "call_" + (already + result.Count), Wire.String(function, "name") ?? throw Wire.Malformed(), arguments));
        }

        return result;
    }

    private static FrozenProfile Require(FrozenProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.Profile.Transport == PrimaryTransport.OllamaNative ? profile : throw new ArgumentException("The profile is not Ollama native.", nameof(profile));
    }

    private static FrozenProfile Legacy(Uri endpoint, string model, int? contextTokens, TimeSpan? timeout)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        if (contextTokens is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(contextTokens));
        }

        var total = timeout ?? TimeSpan.FromMinutes(10);
        try
        {
            var context = Math.Max(contextTokens ?? 4096, PrimaryProfileRules.MinContextTokens);
            return FrozenProfile.Freeze(PrimaryProfile.Create("legacy", PrimaryTransport.OllamaNative, endpoint, model, context, context / 2) with
            {
                Deadlines = new PrimaryDeadlines(total < TimeSpan.FromSeconds(10) ? total : TimeSpan.FromSeconds(10), total, total, total),
            });
        }
        catch (PrimaryProfileException e)
        {
            throw new ArgumentException("The primary endpoint must be https, or http on a loopback IP address (" + e.Code + ").", nameof(endpoint), e);
        }
    }

    /// <summary>One JSON object per line; <c>"done": true</c> ends the stream with the counters.</summary>
    private sealed class NdjsonDecoder(string model) : StreamDecoder
    {
        private int _calls;

        public override void Feed(string line, List<ChatResponseUpdate> output)
        {
            if (Done || string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            var chunk = Wire.Object(line);
            Wire.ThrowIfError(chunk);
            var message = Wire.Obj(chunk, "message");
            DroppedReasoning += Wire.Dropped(message, "thinking");
            if (Wire.String(message, "content") is { Length: > 0 } text)
            {
                EmitText(text, output);
            }

            if (message is not null)
            {
                var calls = ToolCalls(message, _calls);
                _calls += calls.Count;
                if (calls.Count > 0)
                {
                    output.Add(new ChatResponseUpdate(ChatRole.Assistant, [.. calls]) { ModelId = model });
                }
            }

            if (Wire.Bool(chunk, "done") == true)
            {
                // Text held back while deciding on a reasoning block is released before the stream ends.
                FlushText(output);
                Done = true;
                output.Add(new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(Usage(chunk))])
                {
                    FinishReason = _calls > 0 ? ChatFinishReason.ToolCalls : Finish(Wire.String(chunk, "done_reason") ?? "stop"),
                    ModelId = Wire.String(chunk, "model") ?? model,
                });
            }
        }

        public override void End(List<ChatResponseUpdate> output)
        {
            FlushText(output);
            if (!Done)
            {
                throw Truncated();
            }
        }
    }
}
