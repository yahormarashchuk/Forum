using Forum.Core.Chats;
using Forum.Platform.Storage;

namespace Forum.Platform.Tests;

public sealed class ChatBranchTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EditAndRegenerateCreateSiblingBranchesAndEveryOlderBranchStaysReadable()
    {
        using var directory = new TestDirectory();
        await using var store = ChatDatabase.Open(directory.Options());
        var chat = await store.CreateChatAsync("Branches", Token);

        var first = await store.SendAsync(chat.Id, "send-0001", null, "What is SQLite?", Token);
        await store.CompleteAsync(first.Assistant.Id, "An embedded database.", MessageStatus.Completed, Token);
        var second = await store.SendAsync(chat.Id, "send-0002", first.Assistant.Id, "Does it support WAL?", Token);
        await store.CompleteAsync(second.Assistant.Id, "Yes.", MessageStatus.Completed, Token);

        // Edit the second question: a sibling user message under the same parent, with a new reply.
        var edit = await store.EditAsync(chat.Id, "send-0003", second.User.Id, "Does it support FTS5?", Token);
        Assert.Equal(TurnKind.Edit, edit.Turn.Kind);
        Assert.Equal(second.User.ParentId, edit.User.ParentId);
        Assert.Equal(second.User.Id, edit.User.RevisionOf);
        Assert.Equal(second.User.Depth, edit.User.Depth);
        await store.CompleteAsync(edit.Assistant.Id, "Yes, FTS5.", MessageStatus.Completed, Token);

        // Regenerate the edited reply: a sibling assistant message under the same user message.
        var regenerated = await store.RegenerateAsync(chat.Id, "send-0004", edit.Assistant.Id, Token);
        Assert.Equal(TurnKind.Regenerate, regenerated.Turn.Kind);
        Assert.Equal(edit.User.Id, regenerated.User.Id);
        Assert.Equal(edit.User.Id, regenerated.Assistant.ParentId);
        Assert.Equal(edit.Assistant.Id, regenerated.Assistant.RevisionOf);
        await store.CompleteAsync(regenerated.Assistant.Id, "FTS5 is compiled in.", MessageStatus.Completed, Token);

        var active = await store.GetBranchPageAsync(chat.Id, null, null, 50, Token);
        Assert.Equal(regenerated.Assistant.Id, active.LeafId);
        Assert.Equal(["FTS5 is compiled in.", "Does it support FTS5?", "An embedded database.", "What is SQLite?"], active.Messages.Select(m => m.Content));
        Assert.Null(active.NextCursor);

        // The older branches are intact and readable by their leaves.
        var original = await store.GetBranchPageAsync(chat.Id, second.Assistant.Id, null, 50, Token);
        Assert.Equal(["Yes.", "Does it support WAL?", "An embedded database.", "What is SQLite?"], original.Messages.Select(m => m.Content));
        var firstReply = await store.GetBranchPageAsync(chat.Id, edit.Assistant.Id, null, 50, Token);
        Assert.Equal("Yes, FTS5.", firstReply.Messages[0].Content);

        Assert.Equal([second.User.Id, edit.User.Id], (await store.GetSiblingsAsync(edit.User.Id, Token)).Select(m => m.Id));
        Assert.Equal([edit.Assistant.Id, regenerated.Assistant.Id], (await store.GetSiblingsAsync(regenerated.Assistant.Id, Token)).Select(m => m.Id));

        // Switching to the original question shows its latest continuation; a stale version is refused.
        var current = (await store.GetChatAsync(chat.Id, Token))!;
        var switched = await store.SelectBranchAsync(chat.Id, second.User.Id, current.Version, Token);
        Assert.Equal(second.Assistant.Id, switched.ActiveLeafId);
        var stale = await Assert.ThrowsAsync<ChatStoreException>(() => store.SelectBranchAsync(chat.Id, edit.User.Id, current.Version, Token));
        Assert.Equal("VERSION_CONFLICT", stale.Code);
    }

    [Fact]
    public async Task ADuplicateSendIdIsIdempotentAndAReusedIdWithADifferentRequestIsRefused()
    {
        using var directory = new TestDirectory();
        await using var store = ChatDatabase.Open(directory.Options());
        var chat = await store.CreateChatAsync("Idempotency", Token);

        var sent = await store.SendAsync(chat.Id, "client-op-0001", null, "Hello", Token);
        var retry = await store.SendAsync(chat.Id, "client-op-0001", null, "Hello", Token);
        Assert.False(sent.Duplicate);
        Assert.True(retry.Duplicate);
        Assert.Equal(sent.Turn.Id, retry.Turn.Id);
        Assert.Equal(sent.User.Id, retry.User.Id);
        Assert.Equal(sent.Assistant.Id, retry.Assistant.Id);

        var afterRetry = await store.GetChatAsync(chat.Id, Token);
        Assert.Equal(sent.Assistant.Id, afterRetry!.ActiveLeafId);
        Assert.Equal(1, afterRetry.Version);
        Assert.Single(await store.GetSiblingsAsync(sent.User.Id, Token));

        var conflict = await Assert.ThrowsAsync<ChatStoreException>(() => store.SendAsync(chat.Id, "client-op-0001", null, "Hello, different", Token));
        Assert.Equal("SEND_ID_CONFLICT", conflict.Code);

        // The same ID in another chat is a different operation.
        var other = await store.CreateChatAsync("Other", Token);
        Assert.False((await store.SendAsync(other.Id, "client-op-0001", null, "Hello", Token)).Duplicate);
    }

    [Fact]
    public async Task AFinalMessageIsImmutable()
    {
        using var directory = new TestDirectory();
        await using var store = ChatDatabase.Open(directory.Options());
        var chat = await store.CreateChatAsync("Immutable", Token);
        var turn = await store.SendAsync(chat.Id, "send-imm-01", null, "Question", Token);
        await store.CheckpointAsync(turn.Assistant.Id, "Ans", Token);
        await store.CompleteAsync(turn.Assistant.Id, "Answer", MessageStatus.Completed, Token);

        Assert.Equal("MESSAGE_FINAL", (await Assert.ThrowsAsync<ChatStoreException>(() => store.CheckpointAsync(turn.Assistant.Id, "Rewritten", Token))).Code);
        Assert.Equal("MESSAGE_FINAL", (await Assert.ThrowsAsync<ChatStoreException>(() => store.CompleteAsync(turn.Assistant.Id, "Rewritten", MessageStatus.Completed, Token))).Code);
        Assert.Equal("MESSAGE_FINAL", (await Assert.ThrowsAsync<ChatStoreException>(() => store.CheckpointAsync(turn.User.Id, "Rewritten", Token))).Code);
        Assert.Equal("Answer", (await store.GetBranchPageAsync(chat.Id, null, null, 10, Token)).Messages[0].Content);
    }

    [Fact]
    public async Task InvalidRequestsAreRefusedWithStableCodes()
    {
        using var directory = new TestDirectory();
        await using var store = ChatDatabase.Open(directory.Options());
        var chat = await store.CreateChatAsync("Validation", Token);
        var turn = await store.SendAsync(chat.Id, "send-val-01", null, "Question", Token);

        async Task<string> Code(Func<Task> action) => (await Assert.ThrowsAsync<ChatStoreException>(action)).Code;

        Assert.Equal("SEND_ID_INVALID", await Code(() => store.SendAsync(chat.Id, "short", null, "x", Token)));
        Assert.Equal("SEND_ID_INVALID", await Code(() => store.SendAsync(chat.Id, "has spaces in it", null, "x", Token)));
        Assert.Equal("CONTENT_TOO_LONG", await Code(() => store.SendAsync(chat.Id, "send-val-02", null, new string('x', ChatRules.MaxContentLength + 1), Token)));
        Assert.Equal("PARENT_STREAMING", await Code(() => store.SendAsync(chat.Id, "send-val-03", turn.Assistant.Id, "Next", Token)));
        Assert.Equal("PARENT_INVALID", await Code(() => store.SendAsync(chat.Id, "send-val-04", turn.User.Id, "Next", Token)));
        Assert.Equal("PARENT_INVALID", await Code(() => store.SendAsync(chat.Id, "send-val-05", Guid.NewGuid(), "Next", Token)));
        Assert.Equal("TARGET_STREAMING", await Code(() => store.RegenerateAsync(chat.Id, "send-val-06", turn.Assistant.Id, Token)));
        Assert.Equal("TARGET_INVALID", await Code(() => store.EditAsync(chat.Id, "send-val-07", turn.Assistant.Id, "x", Token)));
        Assert.Equal("STATUS_INVALID", await Code(() => store.CompleteAsync(turn.Assistant.Id, "x", MessageStatus.Partial, Token)));
        Assert.Equal("CHAT_NOT_FOUND", await Code(() => store.SendAsync(Guid.NewGuid(), "send-val-08", null, "x", Token)));
        Assert.Equal("TITLE_INVALID", await Code(() => store.CreateChatAsync("   ", Token)));
        Assert.Equal("LIMIT_INVALID", await Code(() => store.GetBranchPageAsync(chat.Id, null, null, 0, Token)));

        // A message from another chat is neither a parent nor a cursor here.
        var other = await store.CreateChatAsync("Other", Token);
        var foreign = await store.SendAsync(other.Id, "send-val-09", null, "x", Token);
        await store.CompleteAsync(foreign.Assistant.Id, "y", MessageStatus.Completed, Token);
        Assert.Equal("PARENT_INVALID", await Code(() => store.SendAsync(chat.Id, "send-val-10", foreign.Assistant.Id, "x", Token)));
        Assert.Equal("CURSOR_INVALID", await Code(() => store.GetBranchPageAsync(chat.Id, null, foreign.User.Id, 10, Token)));
    }

    [Fact]
    public async Task WritesRunOnTheDedicatedWriterAndChatsPageByRecentActivity()
    {
        using var directory = new TestDirectory();
        await using var store = ChatDatabase.Open(directory.Options(new SteppingTime()));
        Assert.NotEqual(Environment.CurrentManagedThreadId, store.WriterThreadId);
        Assert.NotEqual(-1, store.WriterThreadId);

        var created = new List<Chat>();
        for (var i = 0; i < 7; i++)
        {
            created.Add(await store.CreateChatAsync("Chat " + i, Token));
        }

        // Activity in chat 2 moves it to the front.
        var turn = await store.SendAsync(created[2].Id, "send-list-1", null, "bump", Token);
        await store.CompleteAsync(turn.Assistant.Id, "ok", MessageStatus.Completed, Token);

        var seen = new List<string>();
        ChatCursor? cursor = null;
        do
        {
            var page = await store.ListChatsAsync(cursor, 3, Token);
            seen.AddRange(page.Chats.Select(c => c.Title));
            cursor = page.Next;
        }
        while (cursor is not null);

        Assert.Equal("Chat 2", seen[0]);
        Assert.Equal(7, seen.Distinct().Count());
        Assert.Equal(7, seen.Count);
    }
}
