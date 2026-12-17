using System.Collections.Immutable;

namespace Forum.Core.Chats;

/// <summary>
/// Durable chat history (port). Implementations run every operation off the calling (UI) thread, serialize writes
/// through one writer and keep each write a short transaction.
/// </summary>
public interface IChatStore : IAsyncDisposable
{
    Task<Chat> CreateChatAsync(string title, CancellationToken cancellationToken = default);

    Task<Chat?> GetChatAsync(Guid chatId, CancellationToken cancellationToken = default);

    /// <summary>Chats by most recent activity, keyset-paged.</summary>
    Task<ChatPage> ListChatsAsync(ChatCursor? after, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a user message under <paramref name="parentId"/> (an assistant message, or null for a root) and a
    /// streaming assistant placeholder, and makes the placeholder the active leaf. Idempotent per send ID.
    /// </summary>
    Task<TurnResult> SendAsync(Guid chatId, string sendId, Guid? parentId, string content, CancellationToken cancellationToken = default);

    /// <summary>Records a revised user message beside <paramref name="userMessageId"/> and a new reply. Idempotent per send ID.</summary>
    Task<TurnResult> EditAsync(Guid chatId, string sendId, Guid userMessageId, string content, CancellationToken cancellationToken = default);

    /// <summary>Records a new streaming reply beside <paramref name="assistantMessageId"/>. Idempotent per send ID.</summary>
    Task<TurnResult> RegenerateAsync(Guid chatId, string sendId, Guid assistantMessageId, CancellationToken cancellationToken = default);

    /// <summary>Replaces the text of a streaming message (a periodic checkpoint of coalesced chunks).</summary>
    Task<ChatMessage> CheckpointAsync(Guid messageId, string content, CancellationToken cancellationToken = default);

    /// <summary>Commits the final text and status of a streaming message atomically; it is immutable afterwards.</summary>
    Task<ChatMessage> CompleteAsync(Guid messageId, string content, MessageStatus status, CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes the most recent leaf under <paramref name="messageId"/> the active branch, if the chat is still at
    /// <paramref name="expectedVersion"/>.
    /// </summary>
    Task<Chat> SelectBranchAsync(Guid chatId, Guid messageId, long expectedVersion, CancellationToken cancellationToken = default);

    /// <summary>
    /// One page of a branch, newest first: the branch ending at <paramref name="leafId"/> (the active leaf when
    /// null), or the continuation <paramref name="before"/> from an earlier page of the same branch.
    /// </summary>
    Task<BranchPage> GetBranchPageAsync(Guid chatId, Guid? leafId, BranchCursor? before, int limit, CancellationToken cancellationToken = default);

    /// <summary>The message and its revisions at the same position (same parent and role), oldest first.</summary>
    Task<ImmutableArray<ChatMessage>> GetSiblingsAsync(Guid messageId, CancellationToken cancellationToken = default);
}
