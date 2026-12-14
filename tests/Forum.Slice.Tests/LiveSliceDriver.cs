using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Forum.Core.Compiler;
using Forum.Platform.Primary;
using Microsoft.Extensions.AI;

namespace Forum.Slice.Tests;

/// <summary>
/// F04 test driver against a real keyless self-hosted primary endpoint. Skipped unless FORUM_PRIMARY_ENDPOINT is set
/// (for example http://127.0.0.1:11434/). FORUM_PRIMARY_MODEL selects the model, FORUM_PRIMARY_CONTEXT the context window, FORUM_RECORD_FIXTURES=1 records the
/// replay fixtures CI uses, and FORUM_EVIDENCE_DIR receives packet, preview and journal artifacts.
/// Sends only the synthetic fixture.
/// </summary>
public sealed class LiveSliceDriver
{
    [Theory]
    [InlineData("golden")]
    [InlineData("missing-fact")]
    public async Task CompilesAgainstTheLivePrimaryEndpoint(string @case)
    {
        var endpoint = Environment.GetEnvironmentVariable("FORUM_PRIMARY_ENDPOINT");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(endpoint), "Live driver: set FORUM_PRIMARY_ENDPOINT to a keyless primary endpoint.");
        var model = Environment.GetEnvironmentVariable("FORUM_PRIMARY_MODEL") ?? "qwen3:14b";
        var origin = new Uri(endpoint!);
        var contextTokens = int.Parse(Environment.GetEnvironmentVariable("FORUM_PRIMARY_CONTEXT") ?? "16384", CultureInfo.InvariantCulture);
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(15) };
        using var primary = new OllamaChatClient(origin, model, think: false, contextTokens, TimeSpan.FromMinutes(15));
        var capture = new CapturingChatClient(primary);
        var request = @case == "golden" ? SessionSlice.Request() : SessionSlice.Request(SessionSlice.LedgerWithMissingDeadline());

        var outcome = await SliceRun.ExecuteAsync(capture, request, TestContext.Current.CancellationToken);
        var exchange = outcome.Compile.Exchange ?? throw new InvalidOperationException("No primary exchange: " + string.Join(",", outcome.Compile.Diagnostics.Select(d => d.Code)));
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{@case}: model {exchange.ModelId}, in {exchange.InputTokens} / out {exchange.OutputTokens} tokens, primary {exchange.Latency.TotalMilliseconds:F0} ms, request {exchange.RequestBytes} bytes, ready {outcome.Compile.IsReady}, diagnostics {string.Join(",", outcome.Compile.Diagnostics.Select(d => d.Code))}");

        // Ollama truncates silently: a prompt that filled the window is not valid evidence.
        Assert.True(exchange.InputTokens < contextTokens * 3 / 4, $"Prompt used {exchange.InputTokens} of {contextTokens} context tokens.");

        if (Environment.GetEnvironmentVariable("FORUM_RECORD_FIXTURES") == "1")
        {
            string? version = null;
            try
            {
                version = (await http.GetFromJsonAsync<JsonObject>(new Uri(origin, "api/version"), TestContext.Current.CancellationToken))?["version"]?.GetValue<string>();
            }
            catch (HttpRequestException)
            {
            }

            Recordings.Save(new RecordedExchange(@case, PrimaryPrompt.Version, exchange.RequestDigest, origin.GetLeftPart(UriPartial.Authority), exchange.ModelId ?? model, version, contextTokens,
                DateTimeOffset.UtcNow, exchange.InputTokens, exchange.OutputTokens, (long)exchange.Latency.TotalMilliseconds, capture.LastText ?? string.Empty));
        }

        SliceEvidence.WriteIfRequested("live", @case, outcome);
    }

    private sealed class CapturingChatClient(IChatClient inner) : IChatClient
    {
        public string? LastText { get; private set; }

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = await inner.GetResponseAsync(messages, options, cancellationToken);
            LastText = response.Text;
            return response;
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            inner.GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => inner.GetService(serviceType, serviceKey);

        public void Dispose() => inner.Dispose();
    }
}
