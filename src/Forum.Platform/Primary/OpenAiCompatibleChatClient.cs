using System.Text.Json.Nodes;
using Forum.Core.Primary;
using Microsoft.Extensions.AI;

namespace Forum.Platform.Primary;

/// <summary>
/// OpenAI-compatible Chat Completions adapter (docs/LLM-INTEGRATION.md): explicit base URI and path, role messages,
/// SSE deltas ending in <c>data: [DONE]</c>. Optional response_format, tools, sampling and usage are sent as the
/// caller's plan decides; servers differ, so the capability prober observes each separately.
/// </summary>
public sealed class OpenAiCompatibleChatClient : PrimaryChatClient
{
    private readonly bool _streamUsage;

    /// <param name="profile">A frozen <see cref="PrimaryTransport.OpenAiCompatible"/> profile.</param>
    /// <param name="secret">The value of the profile's auth header, read from the vault; null without auth.</param>
    /// <param name="telemetry">Receives timing and outcome records (no content).</param>
    /// <param name="streamUsage">Ask for a usage chunk at the end of a stream (stream_options.include_usage).</param>
    /// <param name="handler">Test seam; must not follow redirects.</param>
    public OpenAiCompatibleChatClient(FrozenProfile profile, string? secret = null, IPrimaryTelemetry? telemetry = null, bool streamUsage = true, HttpMessageHandler? handler = null)
        : base(Require(profile), secret, telemetry, handler) => _streamUsage = streamUsage;

    public override string AdapterVersion => "openai-compatible/1";

    private protected override string ProviderName => "openai-compatible";

    private protected override string StreamMediaType => "text/event-stream";

    private protected override JsonObject BuildRequest(IReadOnlyList<ChatMessage> messages, ChatOptions? options, bool stream)
    {
        var request = new JsonObject
        {
            ["model"] = Profile.Profile.Model,
            ["messages"] = Messages(messages, options),
            ["stream"] = stream,
        };
        if (stream && _streamUsage)
        {
            request["stream_options"] = new JsonObject { ["include_usage"] = true };
        }

        if (options?.MaxOutputTokens is { } max)
        {
            request["max_tokens"] = max;
        }

        if (options?.Temperature is { } temperature)
        {
            request["temperature"] = temperature;
        }

        if (options?.TopP is { } topP)
        {
            request["top_p"] = topP;
        }

        if (options?.Seed is { } seed)
        {
            request["seed"] = seed;
        }

        if (options?.Reasoning?.Effort is { } effort)
        {
            request["reasoning_effort"] = Effort(effort);
        }

        if (options?.ResponseFormat is ChatResponseFormatJson json)
        {
            request["response_format"] = Schema(json) is { } schema
                ? new JsonObject
                {
                    ["type"] = "json_schema",
                    ["json_schema"] = new JsonObject { ["name"] = json.SchemaName ?? "answer", ["schema"] = schema, ["strict"] = true },
                }
                : new JsonObject { ["type"] = "json_object" };
        }

        if (Tools(options) is { } tools)
        {
            request["tools"] = tools;
            if (options?.ToolMode is { } mode)
            {
                request["tool_choice"] = mode switch
                {
                    RequiredChatToolMode { RequiredFunctionName: { } name } => new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = name } },
                    RequiredChatToolMode => "required",
                    NoneChatToolMode => "none",
                    _ => "auto",
                };
            }
        }

        return request;
    }

    private protected override ChatResponse ParseResponse(JsonObject body, out int droppedReasoning)
    {
        Wire.ThrowIfError(body);
        var choice = Wire.Array(body, "choices") is [JsonObject first, ..] ? first : throw Wire.Malformed();
        var message = Wire.Obj(choice, "message") ?? throw Wire.Malformed();
        droppedReasoning = Wire.Dropped(message, "reasoning_content", "reasoning", "thinking");
        var contents = new List<AIContent>();
        if (Wire.String(message, "content") is { Length: > 0 } raw && ThinkBlockFilter.Strip(raw, out var inline) is var text)
        {
            droppedReasoning += inline;
            if (text.Length > 0)
            {
                contents.Add(new TextContent(text));
            }
        }

        var calls = Wire.Array(message, "tool_calls") ?? [];
        if (calls.Count > MaxToolCalls)
        {
            throw new PrimaryEndpointException("TOOL_CALLS_EXCEEDED", requestSent: true);
        }

        foreach (var node in calls)
        {
            var call = node as JsonObject ?? throw Wire.Malformed();
            var function = Wire.Obj(call, "function") ?? throw Wire.Malformed();
            contents.Add(ToolCall(Wire.String(call, "id") ?? "call_" + contents.Count, Wire.String(function, "name") ?? throw Wire.Malformed(), Wire.String(function, "arguments") ?? "{}"));
        }

        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            ModelId = Wire.String(body, "model") ?? Profile.Profile.Model,
            FinishReason = Finish(Wire.String(choice, "finish_reason")),
        };
        if (Wire.Obj(body, "usage") is { } usage)
        {
            response.Usage = new UsageDetails { InputTokenCount = Wire.Long(usage, "prompt_tokens"), OutputTokenCount = Wire.Long(usage, "completion_tokens"), TotalTokenCount = Wire.Long(usage, "total_tokens") };
        }

        return response;
    }

    private protected override StreamDecoder CreateDecoder() => new SseDecoder(Profile.Profile.Model);

    private protected override IEnumerable<string> ParseModels(JsonObject body) =>
        (Wire.Array(body, "data") ?? throw Wire.Malformed()).Select(m => Wire.String(m as JsonObject ?? throw Wire.Malformed(), "id") ?? throw Wire.Malformed());

    private static FrozenProfile Require(FrozenProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.Profile.Transport == PrimaryTransport.OpenAiCompatible ? profile : throw new ArgumentException("The profile is not OpenAI-compatible.", nameof(profile));
    }

    /// <summary>Server-sent events: data lines joined until a blank line; <c>[DONE]</c> ends the stream.</summary>
    private sealed class SseDecoder(string model) : StreamDecoder
    {
        private readonly System.Text.StringBuilder _data = new();
        private readonly SortedDictionary<int, (string Id, string Name, System.Text.StringBuilder Arguments)> _calls = [];
        private bool _hasData;
        private bool _started;
        private ChatFinishReason? _finish;

        public override void Feed(string line, List<ChatResponseUpdate> output)
        {
            // The event-stream format allows one leading byte order mark.
            if (!_started)
            {
                _started = true;
                line = line.TrimStart('\uFEFF');
            }

            if (line.Length == 0)
            {
                Dispatch(output);
                return;
            }

            if (line[0] == ':')
            {
                return;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? string.Empty : line[(colon + 1)..];
            if (value.StartsWith(' '))
            {
                value = value[1..];
            }

            if (field == "data")
            {
                if (_hasData)
                {
                    _data.Append('\n');
                }

                _data.Append(value);
                _hasData = true;
            }
        }

        public override void End(List<ChatResponseUpdate> output)
        {
            Dispatch(output);
            FlushText(output);
            if (!Done)
            {
                throw Truncated();
            }
        }

        private void Dispatch(List<ChatResponseUpdate> output)
        {
            if (!_hasData)
            {
                return;
            }

            var data = _data.ToString();
            _data.Clear();
            _hasData = false;
            if (Done)
            {
                return;
            }

            if (data.Trim() == "[DONE]")
            {
                // Text held back while deciding on a reasoning block is released before the stream ends.
                FlushText(output);
                Done = true;
                if (_calls.Count > 0)
                {
                    output.Add(new ChatResponseUpdate(ChatRole.Assistant, [.. _calls.Values.Select(c => (AIContent)ToolCall(c.Id, c.Name, c.Arguments.ToString()))]) { FinishReason = _finish ?? ChatFinishReason.ToolCalls, ModelId = model });
                }

                return;
            }

            var chunk = Wire.Object(data);
            Wire.ThrowIfError(chunk);
            if (Wire.Array(chunk, "choices") is [JsonObject choice, ..])
            {
                var delta = Wire.Obj(choice, "delta");
                DroppedReasoning += Wire.Dropped(delta, "reasoning_content", "reasoning", "thinking");
                if (Wire.String(delta, "content") is { Length: > 0 } text)
                {
                    EmitText(text, output);
                }

                foreach (var node in Wire.Array(delta, "tool_calls") ?? [])
                {
                    Accumulate(node as JsonObject ?? throw Wire.Malformed());
                }

                if (Finish(Wire.String(choice, "finish_reason")) is { } finish)
                {
                    // The answer is complete: release any text held while deciding on a reasoning block.
                    FlushText(output);
                    _finish = finish;
                    if (_calls.Count == 0)
                    {
                        output.Add(new ChatResponseUpdate { Role = ChatRole.Assistant, FinishReason = finish, ModelId = model });
                    }
                }
            }

            if (Wire.Obj(chunk, "usage") is { } usage)
            {
                output.Add(new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new UsageDetails { InputTokenCount = Wire.Long(usage, "prompt_tokens"), OutputTokenCount = Wire.Long(usage, "completion_tokens"), TotalTokenCount = Wire.Long(usage, "total_tokens") })]));
            }
        }

        private void Accumulate(JsonObject call)
        {
            var raw = Wire.Long(call, "index") ?? _calls.Count;
            var index = raw is < 0 or > 1000 ? -1 : (int)raw;
            if (!_calls.TryGetValue(index, out var entry))
            {
                if (_calls.Count >= MaxToolCalls || index is < 0 or > 1000)
                {
                    throw new PrimaryEndpointException("TOOL_CALLS_EXCEEDED", requestSent: true);
                }

                entry = (Wire.String(call, "id") ?? "call_" + index, string.Empty, new System.Text.StringBuilder());
            }

            var function = Wire.Obj(call, "function");
            if (Wire.String(function, "name") is { Length: > 0 } name)
            {
                entry.Name = name;
            }

            if (Wire.String(function, "arguments") is { } fragment)
            {
                if (entry.Arguments.Length + fragment.Length > MaxToolArgumentChars + 1)
                {
                    throw new PrimaryEndpointException("TOOL_ARGUMENTS_TOO_LARGE", requestSent: true);
                }

                entry.Arguments.Append(fragment);
            }

            _calls[index] = entry;
        }
    }
}
