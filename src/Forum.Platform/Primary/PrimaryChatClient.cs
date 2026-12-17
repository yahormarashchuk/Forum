using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forum.Core.Primary;
using Microsoft.Extensions.AI;

namespace Forum.Platform.Primary;

/// <summary>
/// Base of the primary wire adapters (docs/LLM-INTEGRATION.md "Provider boundary"): an <see cref="IChatClient"/> bound
/// to one frozen profile. The model is the profile's and cannot be overridden per call. Only visible text, tool
/// calls, usage and the finish reason leave the adapter; provider reasoning is dropped at ingress and only counted.
/// </summary>
public abstract class PrimaryChatClient : IChatClient
{
    public const int MaxToolCalls = 16;
    public const int MaxToolArgumentChars = 256 * 1024;
    public const int MaxTools = 64;
    public const int MaxRequestBytes = 32 << 20;
    public const int MaxResponseBytes = 16 << 20;

    private readonly PrimaryConnection _connection;

    private protected PrimaryChatClient(FrozenProfile profile, string? secret, IPrimaryTelemetry? telemetry, HttpMessageHandler? handler)
    {
        ArgumentNullException.ThrowIfNull(profile);
        Profile = profile;
        _connection = new PrimaryConnection(profile.Profile, secret, telemetry, handler);
        Metadata = new ChatClientMetadata(ProviderName, profile.Profile.BaseUri, profile.Profile.Model);
    }

    public FrozenProfile Profile { get; }

    public ChatClientMetadata Metadata { get; }

    /// <summary>Changes whenever request building or parsing changes, so cached capability reports expire.</summary>
    public abstract string AdapterVersion { get; }

    private protected abstract string ProviderName { get; }

    private protected abstract string StreamMediaType { get; }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var body = Serialize(BuildRequest(Checked(messages, options), options, stream: false));
        await using var exchange = await _connection.SendAsync(HttpMethod.Post, Profile.Profile.ChatPath, body, "application/json", PrimaryCallKind.Generate, cancellationToken).ConfigureAwait(false);
        var bytes = await exchange.ReadAllAsync(MaxResponseBytes).ConfigureAwait(false);
        return Parse(exchange, bytes);
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        // Validate and build eagerly so refusals surface at the call, before any enumeration or network use.
        var body = Serialize(BuildRequest(Checked(messages, options), options, stream: true));
        return Stream(body, cancellationToken);
    }

    /// <summary>Model IDs the endpoint lists, or null when the profile has no listing path. Discoverability only.</summary>
    public async Task<ImmutableArray<string>?> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        if (Profile.Profile.ModelsPath is not { } path)
        {
            return null;
        }

        await using var exchange = await _connection.SendAsync(HttpMethod.Get, path, null, "application/json", PrimaryCallKind.ListModels, cancellationToken).ConfigureAwait(false);
        var bytes = await exchange.ReadAllAsync(MaxResponseBytes).ConfigureAwait(false);
        try
        {
            var models = ParseModels(Wire.Object(bytes)).Take(1000).ToImmutableArray();
            exchange.Complete("COMPLETED", 0, 0);
            return models;
        }
        catch (PrimaryEndpointException e)
        {
            exchange.Complete(e.Code, 0, 0);
            throw;
        }
    }

    /// <summary>The server's self-reported version, when the wire family has one.</summary>
    public virtual Task<string?> ServerVersionAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is not null ? null : serviceType.IsInstanceOfType(Metadata) ? Metadata : serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
        _connection.Dispose();
        GC.SuppressFinalize(this);
    }

    private protected abstract JsonObject BuildRequest(IReadOnlyList<ChatMessage> messages, ChatOptions? options, bool stream);

    private protected abstract ChatResponse ParseResponse(JsonObject body, out int droppedReasoning);

    private protected abstract StreamDecoder CreateDecoder();

    private protected abstract IEnumerable<string> ParseModels(JsonObject body);

    private protected Task<PrimaryExchange> GetAsync(string path, PrimaryCallKind kind, CancellationToken cancellationToken) =>
        _connection.SendAsync(HttpMethod.Get, path, null, "application/json", kind, cancellationToken);

    private protected static JsonArray Messages(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        var array = new JsonArray();
        if (options?.Instructions is { Length: > 0 } instructions)
        {
            array.Add(new JsonObject { ["role"] = "system", ["content"] = instructions });
        }

        foreach (var message in messages)
        {
            array.Add(new JsonObject { ["role"] = message.Role.Value, ["content"] = message.Text });
        }

        return array;
    }

    private protected static JsonArray? Tools(ChatOptions? options)
    {
        if (options?.Tools is not { Count: > 0 } tools)
        {
            return null;
        }

        var array = new JsonArray();
        foreach (var tool in tools)
        {
            var declaration = tool as AIFunctionDeclaration ?? throw new PrimaryEndpointException(PrimaryErrorCodes.ContentUnsupported, requestSent: false);
            array.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = declaration.Name,
                    ["description"] = declaration.Description,
                    ["parameters"] = JsonNode.Parse(declaration.JsonSchema.GetRawText()),
                },
            });
        }

        return array;
    }

    private protected static JsonNode? Schema(ChatResponseFormatJson json) => json.Schema is { } schema ? JsonNode.Parse(schema.GetRawText()) : null;

    private protected static string Effort(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.None => "none",
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        _ => "high",
    };

    /// <summary>A tool call from the wire. Unparseable or oversized arguments become a call carrying an exception.</summary>
    private protected static FunctionCallContent ToolCall(string callId, string name, string argumentsJson)
    {
        if (argumentsJson.Length > MaxToolArgumentChars)
        {
            return new FunctionCallContent(callId, name) { Exception = new PrimaryEndpointException("TOOL_ARGUMENTS_TOO_LARGE") };
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson.Length == 0 ? "{}" : argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new FunctionCallContent(callId, name) { Exception = new PrimaryEndpointException("TOOL_ARGUMENTS_INVALID") };
            }

            var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                arguments[property.Name] = property.Value.Clone();
            }

            return new FunctionCallContent(callId, name, arguments);
        }
        catch (JsonException e)
        {
            return new FunctionCallContent(callId, name) { Exception = new PrimaryEndpointException("TOOL_ARGUMENTS_INVALID", e) };
        }
    }

    private protected static ChatFinishReason? Finish(string? reason) => reason switch
    {
        null => null,
        "stop" => ChatFinishReason.Stop,
        "length" => ChatFinishReason.Length,
        "tool_calls" or "function_call" => ChatFinishReason.ToolCalls,
        "content_filter" => ChatFinishReason.ContentFilter,
        _ => new ChatFinishReason(reason),
    };

    private List<ChatMessage> Checked(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (options?.ModelId is { } model && model != Profile.Profile.Model)
        {
            throw new PrimaryEndpointException("MODEL_OVERRIDE_REFUSED", requestSent: false);
        }

        if (options?.Tools is { Count: > MaxTools })
        {
            throw new PrimaryEndpointException(PrimaryErrorCodes.ContentUnsupported, requestSent: false);
        }

        var list = messages.ToList();
        foreach (var message in list)
        {
            if (message.Role != ChatRole.System && message.Role != ChatRole.User && message.Role != ChatRole.Assistant)
            {
                throw new PrimaryEndpointException(PrimaryErrorCodes.ContentUnsupported, requestSent: false);
            }

            if (message.Contents.Any(c => c is not TextContent))
            {
                throw new PrimaryEndpointException(PrimaryErrorCodes.ContentUnsupported, requestSent: false);
            }
        }

        return list;
    }

    private static byte[] Serialize(JsonObject request)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(request.ToJsonString());
        return bytes.Length <= MaxRequestBytes ? bytes : throw new PrimaryEndpointException("REQUEST_TOO_LARGE", requestSent: false);
    }

    private ChatResponse Parse(PrimaryExchange exchange, byte[] bytes)
    {
        try
        {
            var response = ParseResponse(Wire.Object(bytes), out var dropped);
            exchange.Timer.Token();
            exchange.Complete("COMPLETED", response.Text.Length, dropped);
            return response;
        }
        catch (PrimaryEndpointException e)
        {
            exchange.Complete(e.Code, 0, 0);
            throw;
        }
    }

    private async IAsyncEnumerable<ChatResponseUpdate> Stream(byte[] body, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var exchange = await _connection.SendAsync(HttpMethod.Post, Profile.Profile.ChatPath, body, StreamMediaType, PrimaryCallKind.Stream, cancellationToken).ConfigureAwait(false);
        if (exchange.MediaType == "application/json")
        {
            // The server answered without streaming: show the whole reply as one update.
            var response = Parse(exchange, await exchange.ReadAllAsync(MaxResponseBytes).ConfigureAwait(false));
            foreach (var update in response.ToChatResponseUpdates())
            {
                yield return update;
            }

            yield break;
        }

        if (exchange.MediaType != StreamMediaType)
        {
            throw exchange.Fail(PrimaryErrorCodes.MalformedResponse);
        }

        var decoder = CreateDecoder();
        var batch = new List<ChatResponseUpdate>();
        while (!decoder.Done)
        {
            var line = await exchange.ReadLineAsync().ConfigureAwait(false);
            Step(exchange, decoder, line, batch);
            foreach (var update in batch)
            {
                yield return update;
            }

            batch.Clear();
        }

        exchange.Complete("COMPLETED", decoder.OutputChars, decoder.DroppedReasoning);
    }

    private static void Step(PrimaryExchange exchange, StreamDecoder decoder, string? line, List<ChatResponseUpdate> batch)
    {
        try
        {
            if (line is null)
            {
                decoder.End(batch);
            }
            else
            {
                decoder.Feed(line, batch);
            }
        }
        catch (PrimaryEndpointException e)
        {
            exchange.Complete(e.Code, decoder.OutputChars, decoder.DroppedReasoning);
            throw;
        }

        if (batch.Any(u => u.Contents.Any(c => c is TextContent { Text.Length: > 0 })))
        {
            exchange.Timer.Token();
        }
    }
}

/// <summary>Stateful decoder of one response stream.</summary>
internal abstract class StreamDecoder
{
    public bool Done { get; protected set; }

    public int OutputChars { get; protected set; }

    public int DroppedReasoning { get; protected set; }

    /// <summary>Decodes one line (without terminator) into zero or more updates.</summary>
    public abstract void Feed(string line, List<ChatResponseUpdate> output);

    /// <summary>The body ended. Throws STREAM_TRUNCATED unless the stream's own end marker was seen.</summary>
    public abstract void End(List<ChatResponseUpdate> output);

    private readonly ThinkBlockFilter _think = new();

    /// <summary>Emits visible text; a leading inline reasoning block is removed and only counted.</summary>
    protected void EmitText(string text, List<ChatResponseUpdate> output)
    {
        var visible = _think.Push(text);
        DroppedReasoning += _think.TakeDropped();
        if (visible.Length > 0)
        {
            OutputChars += visible.Length;
            output.Add(new ChatResponseUpdate(ChatRole.Assistant, visible));
        }
    }

    /// <summary>Releases text held while deciding whether the reply opens with a reasoning block.</summary>
    protected void FlushText(List<ChatResponseUpdate> output)
    {
        var visible = _think.Flush();
        DroppedReasoning += _think.TakeDropped();
        if (visible.Length > 0)
        {
            OutputChars += visible.Length;
            output.Add(new ChatResponseUpdate(ChatRole.Assistant, visible));
        }
    }

    protected static PrimaryEndpointException Truncated() => new(PrimaryErrorCodes.StreamTruncated, requestSent: true);
}

/// <summary>
/// Removes a reasoning block that a server without a reasoning parser leaves inline at the start of the answer
/// ("&lt;think&gt;…&lt;/think&gt;", as Qwen3 and DeepSeek-R1 emit). Tags may be split across deltas. Text that does not
/// open with the block passes through unchanged; an unterminated block is reasoning to the end and is dropped.
/// </summary>
internal sealed class ThinkBlockFilter
{
    private const string Open = "<think>";
    private const string Close = "</think>";
    private const int MaxLeadingWhitespace = 4096;

    private readonly StringBuilder _pending = new();
    private State _state;
    private int _depth;
    private bool _afterBlock;
    private int _dropped;

    private enum State
    {
        Deciding,
        Inside,
        PassThrough,
    }

    public static string Strip(string text, out int dropped)
    {
        var filter = new ThinkBlockFilter();
        var visible = filter.Push(text) + filter.Flush();
        dropped = filter.TakeDropped();
        return visible;
    }

    public string Push(string text)
    {
        if (_state == State.PassThrough)
        {
            return text;
        }

        _pending.Append(text);
        var visible = new StringBuilder();
        while (true)
        {
            var buffered = _pending.ToString();
            if (_state == State.Deciding)
            {
                // Leading blocks, one after another (interleaved thinking), each optionally preceded by whitespace.
                var trimmed = buffered.TrimStart();
                if (trimmed.StartsWith(Open, StringComparison.Ordinal))
                {
                    _dropped += buffered.Length - trimmed.Length + Open.Length;
                    _pending.Clear().Append(trimmed, Open.Length, trimmed.Length - Open.Length);
                    _state = State.Inside;
                    _depth = 1;
                    continue;
                }

                if (trimmed.Length < Open.Length && Open.StartsWith(trimmed, StringComparison.Ordinal) && buffered.Length <= MaxLeadingWhitespace)
                {
                    return visible.ToString();
                }

                _pending.Clear();
                _state = State.PassThrough;
                return visible.Append(Release(buffered)).ToString();
            }

            // Inside a block: track nesting so an inner close tag does not end it early.
            var open = buffered.IndexOf(Open, StringComparison.Ordinal);
            var close = buffered.IndexOf(Close, StringComparison.Ordinal);
            if (close >= 0 && (open < 0 || close < open))
            {
                _dropped += close + Close.Length;
                _pending.Remove(0, close + Close.Length);
                if (--_depth == 0)
                {
                    _state = State.Deciding;
                    _afterBlock = true;
                }

                continue;
            }

            if (open >= 0)
            {
                _dropped += open + Open.Length;
                _pending.Remove(0, open + Open.Length);
                _depth++;
                continue;
            }

            // Keep only what could still be the start of a tag.
            var keep = Math.Min(buffered.Length, Close.Length - 1);
            _dropped += buffered.Length - keep;
            _pending.Remove(0, buffered.Length - keep);
            return visible.ToString();
        }
    }

    public string Flush()
    {
        var pending = _pending.ToString();
        _pending.Clear();
        var state = _state;
        _state = State.PassThrough;
        if (state == State.Inside)
        {
            _dropped += pending.Length;
            return string.Empty;
        }

        return state == State.Deciding ? Release(pending) : pending;
    }

    public int TakeDropped()
    {
        var dropped = _dropped;
        _dropped = 0;
        return dropped;
    }

    /// <summary>Text after a removed block loses its leading whitespace, which is counted as dropped.</summary>
    private string Release(string text)
    {
        if (!_afterBlock)
        {
            return text;
        }

        var trimmed = text.TrimStart();
        _dropped += text.Length - trimmed.Length;
        return trimmed;
    }
}

/// <summary>Strict reads of wire JSON: a wrong type is a malformed response, never a different exception.</summary>
internal static class Wire
{
    public static JsonObject Object(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions { MaxDepth = 128 }) as JsonObject ?? throw Malformed();
        }
        catch (JsonException e)
        {
            throw Malformed(e);
        }
    }

    public static JsonObject Object(string text)
    {
        try
        {
            return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = 128 }) as JsonObject ?? throw Malformed();
        }
        catch (JsonException e)
        {
            throw Malformed(e);
        }
    }

    public static string? String(JsonObject? owner, string name) => owner?[name] switch
    {
        null => null,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        _ => throw Malformed(),
    };

    public static long? Long(JsonObject? owner, string name) => owner?[name] switch
    {
        null => null,
        JsonValue v when v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<long>(out var n) => n,
        JsonValue v when v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<double>(out var d) && d == Math.Floor(d) && Math.Abs(d) < long.MaxValue => (long)d,
        _ => throw Malformed(),
    };

    public static bool? Bool(JsonObject? owner, string name) => owner?[name] switch
    {
        null => null,
        JsonValue v when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False => v.GetValue<bool>(),
        _ => throw Malformed(),
    };

    public static JsonObject? Obj(JsonObject? owner, string name) => owner?[name] switch
    {
        null => null,
        JsonObject o => o,
        _ => throw Malformed(),
    };

    public static JsonArray? Array(JsonObject? owner, string name) => owner?[name] switch
    {
        null => null,
        JsonArray a => a,
        _ => throw Malformed(),
    };

    public static PrimaryEndpointException Malformed(Exception? inner = null) => new(PrimaryErrorCodes.MalformedResponse, true, inner: inner);

    /// <summary>A provider-side error object: surfaced by code only, its text is never copied.</summary>
    public static void ThrowIfError(JsonObject chunk)
    {
        if (chunk["error"] is not null)
        {
            throw new PrimaryEndpointException(PrimaryErrorCodes.ProviderError, requestSent: true);
        }
    }

    /// <summary>Length of a reasoning-like field that is dropped (string or array/object of strings).</summary>
    public static int Dropped(JsonObject? owner, params string[] names)
    {
        var total = 0;
        foreach (var name in names)
        {
            total += owner?[name] switch
            {
                null => 0,
                JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>().Length,
                JsonNode n => n.ToJsonString().Length,
            };
        }

        return total;
    }
}
