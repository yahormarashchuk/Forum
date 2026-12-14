using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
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

    /// <param name="endpoint">Configured endpoint origin: https, or http on a loopback IP literal (not a host name).</param>
    /// <param name="model">Model name served by the endpoint.</param>
    /// <param name="think">Ollama reasoning switch; false keeps reasoning text out of the answer.</param>
    /// <param name="contextTokens">Context window to request (Ollama num_ctx). Ollama silently truncates prompts beyond it.</param>
    /// <param name="timeout">Whole-request timeout; defaults to 10 minutes.</param>
    /// <param name="handler">Test seam. When omitted the client owns a handler that never follows redirects.</param>
    public OllamaChatClient(Uri endpoint, string model, bool? think = false, int? contextTokens = null, TimeSpan? timeout = null, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        if (!endpoint.IsAbsoluteUri || !(endpoint.Scheme == Uri.UriSchemeHttps || (endpoint.Scheme == Uri.UriSchemeHttp && IsLoopbackLiteral(endpoint))))
        {
            throw new ArgumentException("The primary endpoint must be https, or http on a loopback IP address.", nameof(endpoint));
        }

        if (handler is SocketsHttpHandler { AllowAutoRedirect: true } or HttpClientHandler { AllowAutoRedirect: true })
        {
            throw new ArgumentException("The handler must not follow redirects.", nameof(handler));
        }

        // Redirects would re-send the private prompt elsewhere; the owned handler never follows them.
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true) { Timeout = timeout ?? TimeSpan.FromMinutes(10) };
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

        // Every malformed answer surfaces as a request failure, never as an unrelated exception type.
        try
        {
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
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or NotSupportedException)
        {
            throw new HttpRequestException("Primary endpoint returned a malformed response.", e);
        }
    }

    private static bool IsLoopbackLiteral(Uri endpoint) =>
        endpoint.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6
        && IPAddress.TryParse(endpoint.IdnHost, out var address)
        && address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6
        && IPAddress.IsLoopback(address);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        Streaming(messages, options, cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is null && serviceType.IsInstanceOfType(Metadata) ? Metadata : serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose() => _http.Dispose();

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
