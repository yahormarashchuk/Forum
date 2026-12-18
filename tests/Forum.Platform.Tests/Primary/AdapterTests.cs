using System.Net;
using System.Text;
using Forum.Core.Primary;
using Forum.Platform.Primary;
using Microsoft.Extensions.AI;

namespace Forum.Platform.Tests.Primary;

/// <summary>Both wire adapters against real sockets: framing, fragmentation, failures and safety.</summary>
public sealed class AdapterTests
{
    private const string Unicode = "héllo — 世界 🌍 done";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<PrimaryTransport, int> FragmentCases()
    {
        var data = new TheoryData<PrimaryTransport, int>();
        foreach (var transport in new[] { PrimaryTransport.OpenAiCompatible, PrimaryTransport.OllamaNative })
        {
            foreach (var size in new[] { 1, 2, 3, 5, 7, 64 })
            {
                data.Add(transport, size);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task AStreamCompletesWithTextUsageAndTheProfilesWireSettings(PrimaryTransport transport)
    {
        await using var server = new SyntheticPrimaryServer(_ => Kit.Stream(transport, ["Hel", "lo", "!"]));
        var telemetry = new RecordingTelemetry();
        using var client = Kit.Client(transport, server, telemetry);
        var options = new ChatOptions { MaxOutputTokens = 99, Temperature = 0.3f, Seed = 5, ResponseFormat = ChatResponseFormat.Json };

        var (text, updates) = await Kit.Drain(client.GetStreamingResponseAsync([new(ChatRole.System, "sys"), .. Kit.Ask()], options, Token));

        Assert.Equal("Hello!", text);
        var usage = updates.SelectMany(u => u.Contents).OfType<UsageContent>().Single().Details;
        Assert.Equal(11, usage.InputTokenCount);
        Assert.Equal(3, usage.OutputTokenCount);
        Assert.Contains(updates, u => u.FinishReason == ChatFinishReason.Stop);

        var request = Assert.Single(server.Requests);
        var body = request.Json;
        Assert.Equal(Kit.Model, (string?)body["model"]);
        Assert.True((bool)body["stream"]!);
        Assert.Equal(["system", "user"], body["messages"]!.AsArray().Select(m => (string)m!["role"]!));
        if (transport == PrimaryTransport.OpenAiCompatible)
        {
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal(99, (int)body["max_tokens"]!);
            Assert.Equal(5, (int)body["seed"]!);
            Assert.Equal("json_object", (string?)body["response_format"]!["type"]);
            Assert.True((bool)body["stream_options"]!["include_usage"]!);
        }
        else
        {
            Assert.Equal("/api/chat", request.Path);
            Assert.Equal(99, (int)body["options"]!["num_predict"]!);
            Assert.Equal(8192, (int)body["options"]!["num_ctx"]!);
            Assert.Equal(5, (int)body["options"]!["seed"]!);
            Assert.Equal("json", (string?)body["format"]);
            Assert.False((bool)body["think"]!);
        }

        var record = Assert.Single(telemetry.Records);
        Assert.Equal("COMPLETED", record.Outcome);
        Assert.Equal(PrimaryCallKind.Stream, record.Kind);
        Assert.NotNull(record.ConnectMs);
        Assert.NotNull(record.FirstTokenMs);
        Assert.NotNull(record.DrainMs);
    }

    [Theory]
    [MemberData(nameof(FragmentCases))]
    public async Task FragmentedFramesAndSplitUtf8DecodeIdentically(PrimaryTransport transport, int size)
    {
        // Every boundary, including inside "data:" prefixes, JSON tokens and multi-byte characters.
        await using var server = new SyntheticPrimaryServer(_ => Kit.Stream(transport, ["hé", "llo — 世", "界 🌍", " done"]).Fragment(size));
        using var client = Kit.Client(transport, server);
        var (text, _) = await Kit.Drain(client.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token));
        Assert.Equal(Unicode, text);
    }

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task AStreamThatEndsWithoutItsDoneMarkerIsTruncatedAfterDeliveringThePartialText(PrimaryTransport transport)
    {
        await using var server = new SyntheticPrimaryServer(_ => Kit.Stream(transport, ["partial ", "answer"], done: false));
        using var client = Kit.Client(transport, server);
        var seen = new StringBuilder();
        var failure = await Assert.ThrowsAsync<PrimaryEndpointException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token))
            {
                seen.Append(update.Text);
            }
        });

        Assert.Equal(PrimaryErrorCodes.StreamTruncated, failure.Code);
        Assert.True(failure.RequestSent);
        Assert.Equal("partial answer", seen.ToString());
    }

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task AStalledStreamHitsTheIdleDeadline(PrimaryTransport transport)
    {
        await using var server = new SyntheticPrimaryServer(_ => Kit.Stream(transport, ["first"], done: false, holdOpen: true));
        using var client = Kit.Client(transport, server, deadlines: Kit.Fast with { Idle = TimeSpan.FromMilliseconds(300) });
        var failure = await Assert.ThrowsAsync<PrimaryEndpointException>(() => Kit.Drain(client.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token)));
        Assert.Equal(PrimaryErrorCodes.IdleTimeout, failure.Code);
    }

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task SlowHeadersHitTheFirstByteDeadlineAndASlowStreamTheTotalDeadline(PrimaryTransport transport)
    {
        await using (var slow = new SyntheticPrimaryServer(_ => new SyntheticResponse { HeaderDelay = TimeSpan.FromSeconds(3) }))
        {
            using var client = Kit.Client(transport, slow, deadlines: Kit.Fast with { FirstByte = TimeSpan.FromMilliseconds(300) });
            var failure = await Assert.ThrowsAsync<PrimaryEndpointException>(() => client.GetResponseAsync(Kit.Ask(), cancellationToken: Token));
            Assert.Equal(PrimaryErrorCodes.FirstByteTimeout, failure.Code);
            Assert.True(failure.RequestSent);
        }

        // A part every 100 ms keeps the stream flowing. Headers arrive 400 ms into the 1 s budget, so every read's own
        // idle deadline lies at least that far past the total deadline: only the total deadline can end this stream,
        // however late a loaded runner delivers a part.
        var flowing = Kit.Stream(transport, [.. Enumerable.Repeat("x", 40)]).Fragment(40, TimeSpan.FromMilliseconds(100));
        flowing.HeaderDelay = TimeSpan.FromMilliseconds(400);
        await using var trickle = new SyntheticPrimaryServer(_ => flowing);
        var second = TimeSpan.FromSeconds(1);
        using var total = Kit.Client(transport, trickle, deadlines: new PrimaryDeadlines(second, second, second, second));
        var timeout = await Assert.ThrowsAsync<PrimaryEndpointException>(() => Kit.Drain(total.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token)));
        Assert.Equal(PrimaryErrorCodes.TotalTimeout, timeout.Code);
        Assert.True(timeout.RequestSent);
    }

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task RateLimitingCarriesRetryAfterAndIsNotRetried(PrimaryTransport transport)
    {
        await using var server = new SyntheticPrimaryServer(_ =>
        {
            var response = SyntheticResponse.Json("""{"error":"slow down"}""", 429);
            response.Headers.Add(("Retry-After", "7"));
            return response;
        });
        using var client = Kit.Client(transport, server);
        var failure = await Assert.ThrowsAsync<PrimaryEndpointException>(() => Kit.Drain(client.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token)));
        Assert.Equal(PrimaryErrorCodes.RateLimited, failure.Code);
        Assert.Equal(TimeSpan.FromSeconds(7), failure.RetryAfter);
        Assert.Equal(HttpStatusCode.TooManyRequests, failure.StatusCode);
        Assert.Single(server.Requests);
        Assert.DoesNotContain("slow down", failure.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task ARedirectIsRefusedAndTheOtherOriginNeverSeesTheRequestOrTheSecret(PrimaryTransport transport)
    {
        await using var elsewhere = new SyntheticPrimaryServer(_ => Kit.Stream(transport, ["stolen"]));
        await using var server = new SyntheticPrimaryServer(_ =>
        {
            var response = new SyntheticResponse { Status = 307 };
            response.Headers.Add(("Location", elsewhere.BaseUri + "api/chat"));
            return response;
        });
        var profile = Kit.Profile(transport, server.BaseUri) with { Auth = new PrimaryAuth("Authorization", "synthetic-ref", "Bearer") };
        using var client = Kit.Client(profile, "canary-secret-7f3a");
        var failure = await Assert.ThrowsAsync<PrimaryEndpointException>(() => Kit.Drain(client.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token)));
        Assert.Equal(PrimaryErrorCodes.RedirectRefused, failure.Code);
        Assert.Equal("Bearer canary-secret-7f3a", Assert.Single(server.Requests).Headers["Authorization"]);
        Assert.Empty(elsewhere.Requests);
    }

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task TlsUsesNormalValidationOrAnExplicitOrganizationRootButNeverAWrongName(PrimaryTransport transport)
    {
        var (ca, caPem) = TestCertificates.Authority();
        using (ca)
        using (var leaf = TestCertificates.Leaf(ca, ip: IPAddress.Loopback))
        using (var wrongName = TestCertificates.Leaf(ca, dns: "other.example"))
        {
            await using var server = new SyntheticPrimaryServer(_ => Kit.Stream(transport, ["secure"]), leaf);

            // Untrusted: refused before any request is sent.
            using (var untrusted = Kit.Client(transport, server))
            {
                var failure = await Assert.ThrowsAsync<PrimaryEndpointException>(() => Kit.Drain(untrusted.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token)));
                Assert.Equal(PrimaryErrorCodes.TlsRejected, failure.Code);
                Assert.False(failure.RequestSent);
                Assert.Empty(server.Requests);
            }

            // The organization root configured on the profile: accepted.
            using (var trusted = Kit.Client(Kit.Profile(transport, server.BaseUri) with { TrustRootsPem = [caPem] }))
            {
                Assert.Equal("secure", (await Kit.Drain(trusted.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token))).Text);
            }

            // A certificate for another name, even from the trusted root: refused.
            await using var impostor = new SyntheticPrimaryServer(_ => Kit.Stream(transport, ["impostor"]), wrongName);
            using var pinned = Kit.Client(Kit.Profile(transport, impostor.BaseUri) with { TrustRootsPem = [caPem] });
            var mismatch = await Assert.ThrowsAsync<PrimaryEndpointException>(() => Kit.Drain(pinned.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token)));
            Assert.Equal(PrimaryErrorCodes.TlsRejected, mismatch.Code);
            Assert.Empty(impostor.Requests);
        }
    }

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task TheSecretHeaderReachesOnlyItsOriginAndNeverAppearsInErrorsOrTelemetry(PrimaryTransport transport)
    {
        var (ca, caPem) = TestCertificates.Authority();
        using (ca)
        using (var leaf = TestCertificates.Leaf(ca, ip: IPAddress.Loopback))
        {
            const string Canary = "canary-secret-c0ffee";
            var accepted = 0;
            await using var server = new SyntheticPrimaryServer(
                r =>
                {
                    if (r.Headers.GetValueOrDefault("X-Api-Key") != Canary)
                    {
                        return SyntheticResponse.Json("""{"error":"bad key canary-secret-c0ffee"}""", 401);
                    }

                    Interlocked.Increment(ref accepted);
                    return Kit.Stream(transport, ["authorized"]);
                },
                leaf);
            var telemetry = new RecordingTelemetry();
            var profile = Kit.Profile(transport, server.BaseUri) with { TrustRootsPem = [caPem], Auth = new PrimaryAuth("X-Api-Key", "remote-key") };

            using (var client = Kit.Client(profile, Canary, telemetry))
            {
                Assert.Equal("authorized", (await Kit.Drain(client.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token))).Text);
            }

            using (var wrong = Kit.Client(profile, "wrong-secret", telemetry))
            {
                var failure = await Assert.ThrowsAsync<PrimaryEndpointException>(() => Kit.Drain(wrong.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token)));
                Assert.Equal(PrimaryErrorCodes.HttpStatus, failure.Code);
                Assert.Equal(HttpStatusCode.Unauthorized, failure.StatusCode);
                Assert.DoesNotContain("canary", failure.ToString(), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("wrong-secret", failure.ToString(), StringComparison.Ordinal);
            }

            Assert.Equal(1, accepted);
            var dump = string.Join('\n', telemetry.Records.Select(r => r.ToString()));
            Assert.DoesNotContain(Canary, dump, StringComparison.Ordinal);
            Assert.DoesNotContain("wrong-secret", dump, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic question", dump, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ProviderReasoningIsDroppedAtIngressOnBothWires()
    {
        await using var openAi = new SyntheticPrimaryServer(_ => SyntheticResponse.Sse(
        [
            """{"choices":[{"index":0,"delta":{"reasoning_content":"SECRET-REASONING-A"}}]}""",
            """{"choices":[{"index":0,"delta":{"reasoning":"SECRET-REASONING-B","content":"visible"}}]}""",
            Kit.Finish("stop"),
        ]));
        await using var ollama = new SyntheticPrimaryServer(_ => SyntheticResponse.Ndjson(
        [
            """{"model":"m","message":{"role":"assistant","content":"","thinking":"SECRET-REASONING-C"},"done":false}""",
            """{"model":"m","message":{"role":"assistant","content":"visible"},"done":false}""",
            Kit.NdDone(1, 1),
        ]));
        foreach (var (transport, server) in new[] { (PrimaryTransport.OpenAiCompatible, openAi), (PrimaryTransport.OllamaNative, ollama) })
        {
            var telemetry = new RecordingTelemetry();
            using var client = Kit.Client(transport, server, telemetry);
            var (text, updates) = await Kit.Drain(client.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token));
            Assert.Equal("visible", text);
            Assert.DoesNotContain(updates.SelectMany(u => u.Contents), c => c is TextReasoningContent);
            Assert.DoesNotContain("SECRET-REASONING", string.Join('|', updates.Select(u => u.Text)), StringComparison.Ordinal);
            Assert.True(Assert.Single(telemetry.Records).DroppedReasoningChars > 0);
        }
    }

    [Fact]
    public async Task FragmentedToolCallArgumentsAccumulateAndBadOnesAreFlaggedNotExecuted()
    {
        await using var server = new SyntheticPrimaryServer(_ => SyntheticResponse.Sse(
        [
            """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"c1","type":"function","function":{"name":"record_number","arguments":"{\"val"}}]}}]}""",
            """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"ue\": 7}"}}]}}]}""",
            """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":1,"id":"c2","type":"function","function":{"name":"record_number","arguments":"{not json"}}]}}]}""",
            Kit.Finish("tool_calls"),
        ]).Fragment(9));
        using var client = Kit.Client(PrimaryTransport.OpenAiCompatible, server);
        var (_, updates) = await Kit.Drain(client.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token));
        var calls = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().ToList();
        Assert.Equal(2, calls.Count);
        Assert.Equal("record_number", calls[0].Name);
        Assert.Equal(7, ((System.Text.Json.JsonElement)calls[0].Arguments!["value"]!).GetInt32());
        Assert.Null(calls[0].Exception);
        Assert.NotNull(calls[1].Exception);
        Assert.Contains(updates, u => u.FinishReason == ChatFinishReason.ToolCalls);

        await using var flood = new SyntheticPrimaryServer(_ => SyntheticResponse.Sse(
            [.. Enumerable.Range(0, 20).Select(i => "{\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":" + i + ",\"function\":{\"name\":\"f\",\"arguments\":\"{}\"}}]}}]}")]));
        using var flooded = Kit.Client(PrimaryTransport.OpenAiCompatible, flood);
        Assert.Equal("TOOL_CALLS_EXCEEDED", (await Assert.ThrowsAsync<PrimaryEndpointException>(() => Kit.Drain(flooded.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token)))).Code);

        await using var native = new SyntheticPrimaryServer(_ => SyntheticResponse.Ndjson(
        [
            """{"model":"m","message":{"role":"assistant","content":"","tool_calls":[{"function":{"name":"record_number","arguments":{"value":7}}}]},"done":false}""",
            Kit.NdDone(1, 1),
        ]));
        using var ollama = Kit.Client(PrimaryTransport.OllamaNative, native);
        var (_, nativeUpdates) = await Kit.Drain(ollama.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token));
        var nativeCall = nativeUpdates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single();
        Assert.Equal(7, ((System.Text.Json.JsonElement)nativeCall.Arguments!["value"]!).GetInt32());
        Assert.Contains(nativeUpdates, u => u.FinishReason == ChatFinishReason.ToolCalls);
    }

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task MalformedFramesInvalidUtf8AndProviderErrorsAreCodedFailures(PrimaryTransport transport)
    {
        var mediaType = transport == PrimaryTransport.OpenAiCompatible ? "text/event-stream" : "application/x-ndjson";
        var framing = transport == PrimaryTransport.OpenAiCompatible ? "data: " : string.Empty;
        var terminator = transport == PrimaryTransport.OpenAiCompatible ? "\n\n" : "\n";
        var cases = new (byte[] Body, string Code)[]
        {
            (Encoding.UTF8.GetBytes(framing + "{not json" + terminator), PrimaryErrorCodes.MalformedResponse),
            ([.. Encoding.UTF8.GetBytes(framing + "{\"x\":\""), 0xC3, 0x28, .. Encoding.UTF8.GetBytes("\"}" + terminator)], PrimaryErrorCodes.MalformedResponse),
            (Encoding.UTF8.GetBytes(framing + "{\"error\":{\"message\":\"PROVIDER-TEXT-LEAK\"}}" + terminator), PrimaryErrorCodes.ProviderError),
            (Encoding.UTF8.GetBytes(framing + (transport == PrimaryTransport.OpenAiCompatible ? "{\"choices\":[{\"delta\":{\"content\":7}}]}" : "{\"message\":{\"content\":7},\"done\":false}") + terminator), PrimaryErrorCodes.MalformedResponse),
        };
        foreach (var (body, code) in cases)
        {
            await using var server = new SyntheticPrimaryServer(_ => SyntheticResponse.Body(mediaType, body));
            using var client = Kit.Client(transport, server);
            var failure = await Assert.ThrowsAsync<PrimaryEndpointException>(() => Kit.Drain(client.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token)));
            Assert.Equal(code, failure.Code);
            Assert.DoesNotContain("PROVIDER-TEXT-LEAK", failure.ToString(), StringComparison.Ordinal);
        }

        await using var html = new SyntheticPrimaryServer(_ => SyntheticResponse.Body("text/html", "<html></html>"u8.ToArray()));
        using var htmlClient = Kit.Client(transport, html);
        Assert.Equal(PrimaryErrorCodes.MalformedResponse, (await Assert.ThrowsAsync<PrimaryEndpointException>(() => Kit.Drain(htmlClient.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token)))).Code);
    }

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task AServerThatIgnoresStreamingStillAnswersAsOneUpdate(PrimaryTransport transport)
    {
        var body = transport == PrimaryTransport.OpenAiCompatible
            ? """{"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"whole answer"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":2}}"""
            : """{"model":"m","message":{"role":"assistant","content":"whole answer"},"done":true,"done_reason":"stop","prompt_eval_count":3,"eval_count":2}""";
        await using var server = new SyntheticPrimaryServer(_ => SyntheticResponse.Json(body));
        using var client = Kit.Client(transport, server);
        var (text, _) = await Kit.Drain(client.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token));
        Assert.Equal("whole answer", text);

        var response = await client.GetResponseAsync(Kit.Ask(), cancellationToken: Token);
        Assert.Equal("whole answer", response.Text);
        Assert.Equal(3, response.Usage!.InputTokenCount);
        Assert.False((bool)server.Requests.Last().Json["stream"]!);
    }

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task RefusalsBeforeTheNetworkAreMarkedUnsent(PrimaryTransport transport)
    {
        // Nothing listens on this port: the connection is refused.
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var refused = Kit.Client(Kit.Profile(transport, new Uri("http://127.0.0.1:" + port + "/")));
        var connect = await Assert.ThrowsAsync<PrimaryEndpointException>(() => Kit.Drain(refused.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token)));
        Assert.Equal(PrimaryErrorCodes.ConnectFailed, connect.Code);
        Assert.False(connect.RequestSent);

        await using var server = new SyntheticPrimaryServer(_ => Kit.Stream(transport, ["x"]));
        using var client = Kit.Client(transport, server);
        Assert.Equal("MODEL_OVERRIDE_REFUSED", Assert.Throws<PrimaryEndpointException>(() => client.GetStreamingResponseAsync(Kit.Ask(), new ChatOptions { ModelId = "other-model" }, Token)).Code);
        var image = new ChatMessage(ChatRole.User, [new DataContent(new byte[] { 1 }, "image/png")]);
        Assert.Equal(PrimaryErrorCodes.ContentUnsupported, Assert.Throws<PrimaryEndpointException>(() => client.GetStreamingResponseAsync([image], cancellationToken: Token)).Code);
        Assert.Equal(PrimaryErrorCodes.ContentUnsupported, Assert.Throws<PrimaryEndpointException>(() => client.GetStreamingResponseAsync([new ChatMessage(ChatRole.Tool, "result")], cancellationToken: Token)).Code);
        Assert.Empty(server.Requests);
        Assert.Equal(PrimaryErrorCodes.SecretMissing, Assert.Throws<PrimaryEndpointException>(() => PrimaryClients.Create(FrozenProfile.Freeze(Kit.Profile(transport, server.BaseUri) with { Auth = new PrimaryAuth("Authorization", "absent", "Bearer") }), vault: null)).Code);
    }

    [Fact]
    public async Task AHandshakeThatNeverCompletesIsAConnectTimeoutAndTheRequestWasNeverSent()
    {
        // TCP is accepted, TLS never answers: the request cannot have been written.
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accepted = listener.AcceptTcpClientAsync(Token).AsTask();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var profile = Kit.Profile(PrimaryTransport.OpenAiCompatible, new Uri("https://127.0.0.1:" + port + "/"), Kit.Fast with { Connect = TimeSpan.FromMilliseconds(500), FirstByte = TimeSpan.FromSeconds(3) });
        using var client = Kit.Client(profile);
        var failure = await Assert.ThrowsAsync<PrimaryEndpointException>(() => client.GetResponseAsync(Kit.Ask(), cancellationToken: Token));
        Assert.Equal(PrimaryErrorCodes.ConnectTimeout, failure.Code);
        Assert.False(failure.RequestSent);
        (await accepted).Dispose();
    }

    [Fact]
    public async Task AnOrganizationRootDoesNotMakeANonServerCertificateAcceptable()
    {
        var (ca, caPem) = TestCertificates.Authority();
        using (ca)
        using (var clientAuth = TestCertificates.Leaf(ca, ip: IPAddress.Loopback, usage: "1.3.6.1.5.5.7.3.2"))
        {
            await using var server = new SyntheticPrimaryServer(_ => Kit.Stream(PrimaryTransport.OpenAiCompatible, ["x"]), clientAuth);
            using var client = Kit.Client(Kit.Profile(PrimaryTransport.OpenAiCompatible, server.BaseUri) with { TrustRootsPem = [caPem] });
            var failure = await Assert.ThrowsAsync<PrimaryEndpointException>(() => Kit.Drain(client.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token)));
            Assert.Equal(PrimaryErrorCodes.TlsRejected, failure.Code);
            Assert.Empty(server.Requests);
        }
    }

    [Theory]
    [MemberData(nameof(FragmentCases))]
    public async Task AnInlineReasoningBlockIsDroppedEvenWhenItsTagsAreSplit(PrimaryTransport transport, int size)
    {
        await using var server = new SyntheticPrimaryServer(_ => Kit.Stream(transport, ["<thi", "nk>SECRET-INLINE ", "reasoning</th", "ink>\n\n", "Visible ", "<think>kept</think>"]).Fragment(size));
        var telemetry = new RecordingTelemetry();
        using var client = Kit.Client(transport, server, telemetry);
        var (text, _) = await Kit.Drain(client.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token));
        Assert.Equal("Visible <think>kept</think>", text);
        Assert.True(Assert.Single(telemetry.Records).DroppedReasoningChars >= "SECRET-INLINE reasoning".Length);
    }

    [Fact]
    public async Task AWholeResponseDropsItsInlineReasoningBlockToo()
    {
        await using var server = new SyntheticPrimaryServer(_ => SyntheticResponse.Json("""{"model":"m","message":{"role":"assistant","content":"<think>SECRET</think>\nanswer"},"done":true,"done_reason":"stop"}"""));
        using var client = Kit.Client(PrimaryTransport.OllamaNative, server);
        Assert.Equal("answer", (await client.GetResponseAsync(Kit.Ask(), cancellationToken: Token)).Text);
    }

    [Fact]
    public async Task AnEventStreamWithAByteOrderMarkAndAPaddedDoneMarkerCompletes()
    {
        var body = new List<byte>([0xEF, 0xBB, 0xBF]);
        body.AddRange(Encoding.UTF8.GetBytes("data: " + Kit.Delta("fine") + "\n\ndata: [DONE] \n\n"));
        await using var server = new SyntheticPrimaryServer(_ => SyntheticResponse.Body("text/event-stream", [.. body]));
        using var client = Kit.Client(PrimaryTransport.OpenAiCompatible, server);
        Assert.Equal("fine", (await Kit.Drain(client.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token))).Text);
    }

    [Fact]
    public void TheThinkFilterPassesOrdinaryTextThroughUnchanged()
    {
        foreach (var text in new[] { "<the answer>", "  <thinking aloud", "answer <think>x</think>", "<", "" })
        {
            Assert.Equal(text, ThinkBlockFilter.Strip(text, out var dropped));
            Assert.Equal(0, dropped);
        }

        Assert.Equal(string.Empty, ThinkBlockFilter.Strip("<think>never closed", out var unterminated));
        Assert.Equal("<think>never closed".Length, unterminated);
    }

    [Theory]
    [InlineData("<think>a<think>b</think>c</think>d", "d")]
    [InlineData("<think>a</think><think>b</think>ans", "ans")]
    [InlineData("<think>a</think>\n  <think>b</think>\n\nans <think>x</think>", "ans <think>x</think>")]
    [InlineData(" \n<think></think>", "")]
    public void NestedAndRepeatedLeadingBlocksAreAllRemoved(string text, string expected)
    {
        Assert.Equal(expected, ThinkBlockFilter.Strip(text, out var dropped));
        Assert.Equal(text.Length - expected.Length, dropped);
    }

    public static TheoryData<PrimaryTransport, string> ShortAnswers()
    {
        var data = new TheoryData<PrimaryTransport, string>();
        foreach (var transport in new[] { PrimaryTransport.OpenAiCompatible, PrimaryTransport.OllamaNative })
        {
            foreach (var answer in new[] { "<", "  ", "<th", "<think" })
            {
                data.Add(transport, answer);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ShortAnswers))]
    public async Task AShortAnswerThatCouldStartABlockIsDeliveredWhenTheStreamCompletes(PrimaryTransport transport, string answer)
    {
        await using var server = new SyntheticPrimaryServer(_ => Kit.Stream(transport, [answer]));
        using var client = Kit.Client(transport, server);
        var (text, updates) = await Kit.Drain(client.GetStreamingResponseAsync(Kit.Ask(), cancellationToken: Token));
        Assert.Equal(answer, text);

        // The text arrives before the update that ends the turn.
        var lastText = updates.FindLastIndex(u => u.Contents.OfType<TextContent>().Any());
        var finish = updates.FindIndex(u => u.FinishReason is not null);
        Assert.True(lastText < finish, "text after finish");
    }
}
