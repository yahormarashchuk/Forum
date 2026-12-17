using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forum.Platform.Primary;
using Microsoft.Extensions.AI;

namespace Forum.Slice.Tests;

/// <summary>Wire-format and safety checks for the keyless Ollama adapter, without a network.</summary>
public sealed class OllamaChatClientTests
{
    private sealed class Stub(HttpStatusCode status, string body, string? location = null) : HttpMessageHandler
    {
        public JsonObject? Sent { get; private set; }

        public Uri? SentTo { get; private set; }

        public string? Authorization { get; private set; }

        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            SentTo = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            Sent = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (location is not null)
            {
                response.Headers.Location = new Uri(location);
            }

            return response;
        }
    }

    private const string Done = """{"model":"qwen3:14b","message":{"role":"assistant","content":"{\"ok\":true}"},"done":true,"done_reason":"stop","prompt_eval_count":1234,"eval_count":56}""";

    private static OllamaChatClient Client(HttpMessageHandler handler, string endpoint = "http://127.0.0.1:11434/", int? context = null) =>
        new(new Uri(endpoint), "qwen3:14b", think: false, contextTokens: context, handler: handler);

    [Fact]
    public async Task SendsANonStreamingSchemaRequestAndReadsTokenCounts()
    {
        var stub = new Stub(HttpStatusCode.OK, Done);
        using var client = Client(stub, context: 16384);
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{"ok":{"type":"boolean"}},"required":["ok"]}""");
        var options = new ChatOptions { Temperature = 0, Seed = 7, ResponseFormat = ChatResponseFormat.ForJsonSchema(schema.RootElement.Clone(), "x") };

        var response = await client.GetResponseAsync([new(ChatRole.System, "s"), new(ChatRole.User, "u")], options, TestContext.Current.CancellationToken);

        Assert.Equal(new Uri("http://127.0.0.1:11434/api/chat"), stub.SentTo);
        Assert.Null(stub.Authorization);
        var sent = stub.Sent!;
        Assert.False(sent["stream"]!.GetValue<bool>());
        Assert.False(sent["think"]!.GetValue<bool>());
        Assert.Equal("object", sent["format"]!["type"]!.GetValue<string>());
        Assert.Equal(0, sent["options"]!["temperature"]!.GetValue<double>());
        Assert.Equal(7, sent["options"]!["seed"]!.GetValue<int>());
        Assert.Equal(16384, sent["options"]!["num_ctx"]!.GetValue<int>());
        Assert.Equal(["system", "user"], sent["messages"]!.AsArray().Select(m => m!["role"]!.GetValue<string>()));

        Assert.Equal("{\"ok\":true}", response.Text);
        Assert.Equal(1234, response.Usage!.InputTokenCount);
        Assert.Equal(56, response.Usage.OutputTokenCount);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
    }

    [Theory]
    [InlineData("http://example.com/")]
    [InlineData("http://192.168.1.20:11434/")]
    [InlineData("http://localhost:11434/")]
    [InlineData("ftp://127.0.0.1/")]
    public void RejectsCleartextToAnythingButALoopbackIpLiteral(string endpoint) =>
        Assert.Throws<ArgumentException>(() => new OllamaChatClient(new Uri(endpoint), "m"));

    [Fact]
    public void AcceptsIpv6LoopbackAndHttps()
    {
        using var v6 = new OllamaChatClient(new Uri("http://[::1]:11434/"), "m");
        using var tls = new OllamaChatClient(new Uri("https://primary.example/"), "m");
    }

    [Fact]
    public void RejectsAHandlerThatFollowsRedirects()
    {
        using var handler = new SocketsHttpHandler();
        Assert.Throws<ArgumentException>(() => Client(handler));
    }

    [Fact]
    public async Task ARedirectIsNotFollowedAndFails()
    {
        var stub = new Stub(HttpStatusCode.TemporaryRedirect, "", "http://example.com/api/chat");
        using var client = Client(stub);
        var refused = await Assert.ThrowsAsync<Forum.Core.Primary.PrimaryEndpointException>(() => client.GetResponseAsync([new(ChatRole.User, "u")], cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("REDIRECT_REFUSED", refused.Code);
        Assert.Equal(1, stub.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, Done)]
    [InlineData(HttpStatusCode.OK, """{"model":"m","message":{"role":"assistant","content":"partial"},"done":false}""")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, """{"model":"m","message":{"role":"assistant","content":7},"done":true}""")]
    [InlineData(HttpStatusCode.OK, """{"model":"m","message":{"role":"assistant","content":"x"},"done":"yes"}""")]
    [InlineData(HttpStatusCode.OK, """{"model":"m","message":{"role":"assistant","content":"x"},"done":true,"prompt_eval_count":"many"}""")]
    public async Task FailuresAndMalformedAnswersSurfaceAsRequestErrors(HttpStatusCode status, string body)
    {
        using var client = Client(new Stub(status, body), "https://primary.example/");
        // A coded subtype of HttpRequestException, so transport-level callers (the F04 compiler) still catch it.
        var failure = await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.GetResponseAsync([new(ChatRole.User, "u")], cancellationToken: TestContext.Current.CancellationToken));
        Assert.IsType<Forum.Core.Primary.PrimaryEndpointException>(failure);
    }
}
