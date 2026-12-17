using System.Text.Json.Nodes;
using Forum.Core.Primary;

namespace Forum.Platform.Tests.Primary;

/// <summary>Which features a synthetic endpoint lacks. Unsupported request fields get HTTP 400.</summary>
internal sealed record SyntheticLimits
{
    public bool RejectSeed { get; init; }

    public bool RejectSchema { get; init; }

    public bool IgnoreTools { get; init; }

    public bool NoStreamUsage { get; init; }

    public bool NoListing { get; init; }

    public static SyntheticLimits None { get; } = new();
}

/// <summary>
/// A deterministic fake model behind either wire protocol: answers "ok", a JSON object in JSON mode, {"answer":5}
/// under a schema, and a record_number(7) tool call when tools are offered. Streams are paced so cancellation can
/// land between tokens.
/// </summary>
internal static class SyntheticModel
{
    public static Func<SyntheticRequest, SyntheticResponse> Handler(PrimaryTransport transport, SyntheticLimits? limits = null, string[]? streamPieces = null, TimeSpan pace = default, bool holdOpen = false)
    {
        limits ??= SyntheticLimits.None;
        return request =>
        {
            var openAi = transport == PrimaryTransport.OpenAiCompatible;
            switch (request.Method, request.Path)
            {
                case ("GET", "/api/version") when !openAi:
                    return SyntheticResponse.Json("""{"version":"0.0.0-synthetic"}""");
                case ("GET", "/v1/models") when openAi && !limits.NoListing:
                    return SyntheticResponse.Json("""{"object":"list","data":[{"id":"synthetic-model","object":"model"}]}""");
                case ("GET", "/api/tags") when !openAi && !limits.NoListing:
                    return SyntheticResponse.Json("""{"models":[{"name":"synthetic-model"}]}""");
                case ("POST", "/v1/chat/completions") when openAi:
                case ("POST", "/api/chat") when !openAi:
                    break;
                default:
                    return SyntheticResponse.Json("""{"error":"not found"}""", 404);
            }

            var body = request.Json;
            var schema = openAi ? (string?)body["response_format"]?["type"] == "json_schema" : body["format"] is JsonObject;
            var json = openAi ? (string?)body["response_format"]?["type"] == "json_object" : body["format"] is JsonValue format && (string?)format == "json";
            var seed = openAi ? body.ContainsKey("seed") : body["options"]?["seed"] is not null;
            if ((limits.RejectSeed && seed) || (limits.RejectSchema && schema))
            {
                return SyntheticResponse.Json("""{"error":{"message":"unsupported parameter"}}""", 400);
            }

            var tools = body["tools"] is JsonArray { Count: > 0 } && !limits.IgnoreTools;
            var text = schema ? """{"answer":5}""" : json ? """{"ok":true}""" : "ok";
            if (!(bool)body["stream"]!)
            {
                return SyntheticResponse.Json(openAi ? OpenAiWhole(text, tools) : OllamaWhole(text, tools));
            }

            var pieces = streamPieces ?? (tools ? [] : [text]);
            SyntheticResponse response;
            if (openAi)
            {
                var events = pieces.Select(Kit.Delta).ToList();
                if (tools)
                {
                    events.Add("""{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"record_number","arguments":"{\"value\":7}"}}]}}]}""");
                }

                events.Add(Kit.Finish(tools ? "tool_calls" : "stop"));
                if (!limits.NoStreamUsage && (bool?)body["stream_options"]?["include_usage"] == true)
                {
                    events.Add(Kit.Usage(9, pieces.Length));
                }

                response = SyntheticResponse.Sse(events, done: !holdOpen, holdOpen: holdOpen);
            }
            else
            {
                var lines = pieces.Select(Kit.NdLine).ToList();
                if (tools)
                {
                    lines.Add("""{"model":"synthetic-model","message":{"role":"assistant","content":"","tool_calls":[{"function":{"name":"record_number","arguments":{"value":7}}}]},"done":false}""");
                }

                if (!holdOpen)
                {
                    lines.Add(Kit.NdDone(9, pieces.Length));
                }

                response = SyntheticResponse.Ndjson(lines, holdOpen);
            }

            if (pace > TimeSpan.Zero)
            {
                // One part per frame, each after the pace.
                var all = response.Parts.SelectMany(p => p.Bytes).ToArray();
                response.Parts.Clear();
                var start = 0;
                for (var i = 0; i < all.Length; i++)
                {
                    var end = openAi ? i >= 1 && all[i] == '\n' && all[i - 1] == '\n' : all[i] == '\n';
                    if (end)
                    {
                        response.Parts.Add((all[start..(i + 1)], response.Parts.Count == 0 ? TimeSpan.Zero : pace));
                        start = i + 1;
                    }
                }
            }

            return response;
        };
    }

    private static string OpenAiWhole(string text, bool tools)
    {
        var message = new JsonObject { ["role"] = "assistant", ["content"] = tools ? null : text };
        if (tools)
        {
            message["tool_calls"] = JsonNode.Parse("""[{"id":"call_1","type":"function","function":{"name":"record_number","arguments":"{\"value\":7}"}}]""");
        }

        return new JsonObject
        {
            ["model"] = Kit.Model,
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = message, ["finish_reason"] = tools ? "tool_calls" : "stop" }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 9, ["completion_tokens"] = 1 },
        }.ToJsonString();
    }

    private static string OllamaWhole(string text, bool tools)
    {
        var message = new JsonObject { ["role"] = "assistant", ["content"] = tools ? string.Empty : text };
        if (tools)
        {
            message["tool_calls"] = JsonNode.Parse("""[{"function":{"name":"record_number","arguments":{"value":7}}}]""");
        }

        return new JsonObject { ["model"] = Kit.Model, ["message"] = message, ["done"] = true, ["done_reason"] = "stop", ["prompt_eval_count"] = 9, ["eval_count"] = 1 }.ToJsonString();
    }
}
