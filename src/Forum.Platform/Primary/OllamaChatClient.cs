using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Forum.Platform.Primary;

/// <summary>
/// Minimal keyless adapter for the Ollama native chat API (docs/LLM-INTEGRATION.md "Ollama native"), used by the
/// F04 slice. Non-streaming only; F11 owns streaming, capability probing and the profile registry.
/// The endpoint comes from configuration, never from a model. Plain HTTP is accepted only for loopback.
/// </summary>
public sealed class OllamaChatClient : IChatClient
{
    private readonly HttpClient _http;
    private readonly Uri _chat;
    private readonly string _model;
    private readonly bool? _think;
    private readonly int? _contextTokens;

    /// <param name="http">Caller-owned client; configure it without automatic redirects.</param>
    /// <param name="endpoint">Configured endpoint origin.</param>
    /// <param name="model">Model name served by the endpoint.</param>
    /// <param name="think">Ollama reasoning switch; false keeps reasoning text out of the answer.</param>
    /// <param name="contextTokens">Context window to request (Ollama num_ctx). Ollama silently truncates prompts beyond it.</param>
    public OllamaChatClient(HttpClient http, Uri endpoint, string model, bool? think = false, int? contextTokens = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        if (!endpoint.IsAbsoluteUri || !(endpoint.Scheme == Uri.UriSchemeHttps || (endpoint.Scheme == Uri.UriSchemeHttp && endpoint.IsLoopback)))
        {
            throw new ArgumentException("The primary endpoint must be https, or http on a loopback address.", nameof(endpoint));
        }

        _http = http;
        _chat = new Uri(endpoint, "api/chat");
        _model = model;
        _think = think;
        _contextTokens = contextTokens is null or > 0 ? contextTokens : throw new ArgumentOutOfRangeException(nameof(contextTokens));
        Metadata = new ChatClientMetadata("ollama", endpoint, model);
    }

    public ChatClientMetadata Metadata { get; }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var body = new JsonObject
        {
            ["model"] = options?.ModelId ?? _model,
            ["messages"] = new JsonArray([.. messages.Select(m => (JsonNode)new JsonObject { ["role"] = m.Role.Value, ["content"] = m.Text })]),
            ["stream"] = false,
        };
        if (_think is not null)
        {
            body["think"] = _think.Value;
        }

        if (options?.ResponseFormat is ChatResponseFormatJson json)
        {
            body["format"] = json.Schema is { } schema ? JsonNode.Parse(schema.GetRawText()) : "json";
        }

        var sampling = new JsonObject();
        if (options?.Temperature is { } temperature)
        {
            sampling["temperature"] = temperature;
        }

        if (options?.Seed is { } seed)
        {
            sampling["seed"] = seed;
        }

        if (_contextTokens is { } context)
        {
            sampling["num_ctx"] = context;
        }

        if (sampling.Count > 0)
        {
            body["options"] = sampling;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _chat) { Content = JsonContent.Create(body) };
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new HttpRequestException($"Primary endpoint returned {(int)response.StatusCode}.", null, response.StatusCode);
        }

        var reply = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken).ConfigureAwait(false)
            ?? throw new HttpRequestException("Primary endpoint returned an empty body.");
        if (reply["done"]?.GetValue<bool>() != true || reply["message"]?["content"] is not JsonValue content)
        {
            throw new HttpRequestException("Primary endpoint returned an incomplete response.");
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, content.GetValue<string>()))
        {
            ModelId = reply["model"]?.GetValue<string>() ?? _model,
            FinishReason = reply["done_reason"]?.GetValue<string>() == "length" ? ChatFinishReason.Length : ChatFinishReason.Stop,
            Usage = new UsageDetails
            {
                InputTokenCount = reply["prompt_eval_count"]?.GetValue<long>(),
                OutputTokenCount = reply["eval_count"]?.GetValue<long>(),
            },
        };
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        Streaming(messages, options, cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is null && serviceType.IsInstanceOfType(Metadata) ? Metadata : serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
        // The HttpClient is owned by the caller.
    }

    private async IAsyncEnumerable<ChatResponseUpdate> Streaming(IEnumerable<ChatMessage> messages, ChatOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The slice needs one validated object, not deltas: surface the whole answer as a single update.
        var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        foreach (var update in response.ToChatResponseUpdates())
        {
            yield return update;
        }
    }
}
