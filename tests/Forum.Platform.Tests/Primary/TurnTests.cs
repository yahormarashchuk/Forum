using System.Diagnostics;
using Forum.Core.Chats;
using Forum.Core.Primary;
using Forum.Platform.Primary;
using Forum.Platform.Storage;
using AiMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Forum.Platform.Tests.Primary;

/// <summary>
/// The F11 acceptance turns: both profiles complete and cancel a synthetic turn into the real store, and no path
/// re-sends a generation the endpoint may already have run.
/// </summary>
public sealed class TurnTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task BothProfilesCompleteATurnIntoTheStore(PrimaryTransport transport)
    {
        using var directory = new TestDirectory();
        await using var store = ChatDatabase.Open(directory.Options());
        await using var server = new SyntheticPrimaryServer(SyntheticModel.Handler(transport, streamPieces: ["Syn", "thetic ", "reply"], pace: TimeSpan.FromMilliseconds(20)));
        var profile = FrozenProfile.Freeze(Kit.Profile(transport, server.BaseUri));
        var chat = await store.CreateChatAsync("synthetic", Token);
        var turn = await store.SendAsync(chat.Id, "send-0001", null, "synthetic question", Token);
        using var client = PrimaryClients.Create(profile, vault: null);

        var outcome = await new PrimaryTurnRunner(store, TimeProvider.System).RunAsync(client, PrimaryRequestPlan.Create(profile, null), turn, [new AiMessage(Microsoft.Extensions.AI.ChatRole.User, turn.User.Content)], Token);

        Assert.Equal(MessageStatus.Completed, outcome.Status);
        Assert.False(outcome.DeliveryUnknown);
        Assert.Equal(9, outcome.InputTokens);
        Assert.NotNull(outcome.FirstTokenMs);
        var stored = (await store.GetBranchPageAsync(chat.Id, null, null, 10, Token)).Messages.Single(m => m.Id == turn.Assistant.Id);
        Assert.Equal("Synthetic reply", stored.Content);
        Assert.Equal(MessageStatus.Completed, stored.Status);
        Assert.Single(server.Requests);
    }

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task BothProfilesCancelATurnAndCloseTheConnectionPromptly(PrimaryTransport transport)
    {
        using var directory = new TestDirectory();
        await using var store = ChatDatabase.Open(directory.Options());
        await using var server = new SyntheticPrimaryServer(SyntheticModel.Handler(transport, streamPieces: [.. Enumerable.Range(0, 200).Select(i => "t" + i + " ")], pace: TimeSpan.FromMilliseconds(50), holdOpen: true));
        var profile = FrozenProfile.Freeze(Kit.Profile(transport, server.BaseUri));
        var chat = await store.CreateChatAsync("synthetic", Token);
        var turn = await store.SendAsync(chat.Id, "send-0001", null, "synthetic question", Token);
        using var client = PrimaryClients.Create(profile, vault: null);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var runner = new PrimaryTurnRunner(store, TimeProvider.System);

        // Cancel once the first checkpoint shows streamed text.
        var run = runner.RunAsync(client, PrimaryRequestPlan.Create(profile, null), turn, [new AiMessage(Microsoft.Extensions.AI.ChatRole.User, turn.User.Content)], cancel.Token);
        while ((await store.GetBranchPageAsync(chat.Id, null, null, 10, Token)).Messages.Single(m => m.Id == turn.Assistant.Id).Content.Length == 0)
        {
            await Task.Delay(20, Token);
        }

        var cancelledAt = Stopwatch.GetTimestamp();
        await cancel.CancelAsync();
        var outcome = await run;
        var returned = Stopwatch.GetElapsedTime(cancelledAt);
        Assert.True(await server.ClientClosed.WaitAsync(TimeSpan.FromSeconds(5), Token), "the client never closed the stream");
        Assert.True(server.ClientClosedAt.TryPeek(out var closedAt));
        var closed = Stopwatch.GetElapsedTime(cancelledAt, closedAt);

        Assert.Equal(MessageStatus.Cancelled, outcome.Status);
        Assert.True(outcome.DeliveryUnknown);
        var stored = (await store.GetBranchPageAsync(chat.Id, null, null, 10, Token)).Messages.Single(m => m.Id == turn.Assistant.Id);
        Assert.Equal(MessageStatus.Cancelled, stored.Status);
        Assert.StartsWith("t0 ", stored.Content, StringComparison.Ordinal);
        Assert.True(returned < TimeSpan.FromSeconds(1), "cancellation returned after " + returned);
        Assert.True(closed < TimeSpan.FromSeconds(1), "connection closed after " + closed);
        Assert.Single(server.Requests);
        Evidence.Write("f11-synthetic-cancel-" + (transport == PrimaryTransport.OpenAiCompatible ? "openai-compatible" : "ollama-native") + ".json", new System.Text.Json.Nodes.JsonObject
        {
            ["transport"] = transport.ToString(),
            ["cancelToReturnMs"] = Math.Round(returned.TotalMilliseconds, 2),
            ["cancelToSocketClosedMs"] = Math.Round(closed.TotalMilliseconds, 2),
            ["storedStatus"] = stored.Status.ToString(),
            ["storedChars"] = stored.Content.Length,
        });
    }

    [Theory]
    [MemberData(nameof(Kit.Transports), MemberType = typeof(Kit))]
    public async Task AnAmbiguousFailureIsRecordedOnceAndASameIdResendNeverReachesTheEndpoint(PrimaryTransport transport)
    {
        using var directory = new TestDirectory();
        await using var server = new SyntheticPrimaryServer(_ => Kit.Stream(transport, ["half an "], done: false));
        var profile = FrozenProfile.Freeze(Kit.Profile(transport, server.BaseUri));
        Guid chatId;
        Guid assistantId;
        await using (var store = ChatDatabase.Open(directory.Options()))
        {
            var chat = await store.CreateChatAsync("synthetic", Token);
            chatId = chat.Id;
            var turn = await store.SendAsync(chat.Id, "send-0001", null, "synthetic question", Token);
            assistantId = turn.Assistant.Id;
            using var client = PrimaryClients.Create(profile, vault: null);
            var outcome = await new PrimaryTurnRunner(store, TimeProvider.System).RunAsync(client, PrimaryRequestPlan.Create(profile, null), turn, [new AiMessage(Microsoft.Extensions.AI.ChatRole.User, "synthetic question")], Token);

            // The endpoint received the request and may have generated more than arrived: visible, never retried.
            Assert.Equal(MessageStatus.Failed, outcome.Status);
            Assert.Equal(PrimaryErrorCodes.StreamTruncated, outcome.Code);
            Assert.True(outcome.DeliveryUnknown);

            var again = await store.SendAsync(chat.Id, "send-0001", null, "synthetic question", Token);
            Assert.True(again.Duplicate);
            var repeat = await new PrimaryTurnRunner(store, TimeProvider.System).RunAsync(client, PrimaryRequestPlan.Create(profile, null), again, [], Token);
            Assert.Equal("ALREADY_RECORDED", repeat.Code);
            Assert.Equal(MessageStatus.Failed, repeat.Status);
        }

        // A reply interrupted by shutdown is recovered as partial; resending its ID after restart starts nothing.
        await using (var store = ChatDatabase.Open(directory.Options()))
        {
            var interrupted = await store.SendAsync(chatId, "send-0002", assistantId, "follow-up", Token);
            await store.CheckpointAsync(interrupted.Assistant.Id, "checkpointed", Token);
        }

        await using (var store = ChatDatabase.Open(directory.Options()))
        {
            var resent = await store.SendAsync(chatId, "send-0002", assistantId, "follow-up", Token);
            Assert.True(resent.Duplicate);
            Assert.Equal(MessageStatus.Partial, resent.Assistant.Status);
            using var client = PrimaryClients.Create(profile, vault: null);
            var outcome = await new PrimaryTurnRunner(store, TimeProvider.System).RunAsync(client, PrimaryRequestPlan.Create(profile, null), resent, [], Token);
            Assert.Equal("ALREADY_RECORDED", outcome.Code);
        }

        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task AnUnexpectedFailureStillLeavesAFinalStatusAndPropagates()
    {
        using var directory = new TestDirectory();
        await using var store = ChatDatabase.Open(directory.Options());
        var chat = await store.CreateChatAsync("synthetic", Token);
        var turn = await store.SendAsync(chat.Id, "send-0001", null, "synthetic question", Token);
        var profile = FrozenProfile.Freeze(Kit.Profile(PrimaryTransport.OllamaNative, new Uri("http://127.0.0.1:1/")));
        using var client = new FaultingClient();

        await Assert.ThrowsAsync<InvalidOperationException>(() => new PrimaryTurnRunner(store, TimeProvider.System).RunAsync(client, PrimaryRequestPlan.Create(profile, null), turn, [new AiMessage(Microsoft.Extensions.AI.ChatRole.User, "q")], Token));
        var stored = (await store.GetBranchPageAsync(chat.Id, null, null, 10, Token)).Messages.Single(m => m.Id == turn.Assistant.Id);
        Assert.Equal(MessageStatus.Failed, stored.Status);
        Assert.Equal("partial", stored.Content);
    }

    [Fact]
    public async Task ARequestThatDoesNotFitTheContextWindowIsRefusedBeforeSending()
    {
        using var directory = new TestDirectory();
        await using var store = ChatDatabase.Open(directory.Options());
        await using var server = new SyntheticPrimaryServer(SyntheticModel.Handler(PrimaryTransport.OllamaNative));
        var profile = FrozenProfile.Freeze(PrimaryProfile.Create("small", PrimaryTransport.OllamaNative, server.BaseUri, Kit.Model, 1024, 256));
        var chat = await store.CreateChatAsync("synthetic", Token);
        var turn = await store.SendAsync(chat.Id, "send-0001", null, "synthetic question", Token);
        using var client = PrimaryClients.Create(profile, vault: null);

        var outcome = await new PrimaryTurnRunner(store, TimeProvider.System).RunAsync(client, PrimaryRequestPlan.Create(profile, null), turn, [new AiMessage(Microsoft.Extensions.AI.ChatRole.User, new string('x', 6000))], Token);
        Assert.Equal(MessageStatus.Failed, outcome.Status);
        Assert.Equal("CONTEXT_MANDATORY_EXCEEDS", outcome.Code);
        Assert.False(outcome.DeliveryUnknown);
        Assert.Empty(server.Requests);
    }

    private sealed class FaultingClient : Microsoft.Extensions.AI.IChatClient
    {
        public Task<Microsoft.Extensions.AI.ChatResponse> GetResponseAsync(IEnumerable<AiMessage> messages, Microsoft.Extensions.AI.ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<Microsoft.Extensions.AI.ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<AiMessage> messages, Microsoft.Extensions.AI.ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new Microsoft.Extensions.AI.ChatResponseUpdate(Microsoft.Extensions.AI.ChatRole.Assistant, "partial");
            await Task.Yield();
            throw new InvalidOperationException("store or client fault");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
