using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forum.Platform.Primary;
using Microsoft.Extensions.AI;

namespace Forum.Slice.Tests;

/// <summary>Wire-format checks for the keyless Ollama adapter, without a network.</summary>
public sealed class OllamaChatClientTests
{
    private sealed class Stub(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public JsonObject? Sent { get; private set; }

        public Uri? SentTo { get; private set; }

        public string? Authorization { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SentTo = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            Sent = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            return new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private const string Done = """{"model":"qwen3:14b","message":{"role":"assistant","content":"{\"ok\":true}"},"done":true,"done_reason":"stop","prompt_eval_count":1234,"eval_count":56}""";

    [Fact]
    public async Task SendsANonStreamingSchemaRequestAndReadsTokenCounts()
    {
        var stub = new Stub(HttpStatusCode.OK, Done);
        using var http = new HttpClient(stub);
        using var client = new OllamaChatClient(http, new Uri("http://127.0.0.1:11434/"), "qwen3:14b");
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
        Assert.Equal(["system", "user"], sent["messages"]!.AsArray().Select(m => m!["role"]!.GetValue<string>()));

        Assert.Equal("{\"ok\":true}", response.Text);
        Assert.Equal(1234, response.Usage!.InputTokenCount);
        Assert.Equal(56, response.Usage.OutputTokenCount);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
    }

    [Theory]
    [InlineData("http://example.com/")]
    [InlineData("http://192.168.1.20:11434/")]
    [InlineData("ftp://127.0.0.1/")]
    public void RejectsCleartextToNonLoopbackHosts(string endpoint)
    {
        using var http = new HttpClient();
        Assert.Throws<ArgumentException>(() => new OllamaChatClient(http, new Uri(endpoint), "m"));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, Done)]
    [InlineData(HttpStatusCode.OK, """{"model":"m","message":{"role":"assistant","content":"partial"},"done":false}""")]
    public async Task FailuresAndIncompleteAnswersSurfaceAsRequestErrors(HttpStatusCode status, string body)
    {
        using var http = new HttpClient(new Stub(status, body));
        using var client = new OllamaChatClient(http, new Uri("https://primary.example/"), "m");
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetResponseAsync([new(ChatRole.User, "u")], cancellationToken: TestContext.Current.CancellationToken));
    }
}
