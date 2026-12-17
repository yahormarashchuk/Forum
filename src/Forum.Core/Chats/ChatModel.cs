using System.Collections.Immutable;

namespace Forum.Core.Chats;

// Private chat history (docs/DATA-MODEL.md, Chat/Message/Turn). None of these types is reachable from
// Forum.Protocol; a SealedPacket never carries chat content.

public enum MessageRole
{
    User = 1,
    Assistant = 2,
}

/// <summary>
/// A message is mutable only while <see cref="Streaming"/>; every other status is final and the content is then
/// immutable. <see cref="Partial"/> is a turn interrupted by a crash or shutdown, keeping its last checkpoint.
/// </summary>
public enum MessageStatus
{
    Streaming = 1,
    Completed = 2,
    Partial = 3,
    Cancelled = 4,
    Failed = 5,
}

public enum TurnKind
{
    /// <summary>A new user message under a parent (or as a root) plus its assistant reply.</summary>
    Send = 1,

    /// <summary>A revised user message beside the edited one; the older branch stays readable.</summary>
    Edit = 2,

    /// <summary>A new assistant reply beside an earlier one, under the same user message.</summary>
    Regenerate = 3,
}

public sealed record Chat(Guid Id, string Title, Guid? ActiveLeafId, long Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>
/// One immutable node of the chat tree. <see cref="Ordinal"/> is the chat-local creation order; <see cref="RevisionOf"/>
/// names the sibling this message revises (edit or regenerate).
/// </summary>
public sealed record ChatMessage(
    Guid Id,
    Guid ChatId,
    Guid? ParentId,
    long Ordinal,
    int Depth,
    MessageRole Role,
    MessageStatus Status,
    Guid TurnId,
    Guid? RevisionOf,
    string Content,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public bool IsFinal => Status != MessageStatus.Streaming;
}

/// <summary>One user operation. <see cref="SendId"/> is unique per chat and makes the operation idempotent.</summary>
public sealed record ChatTurn(Guid Id, Guid ChatId, string SendId, TurnKind Kind, Guid UserMessageId, Guid AssistantMessageId, DateTimeOffset CreatedAt);

/// <summary>The outcome of one turn. <c>Duplicate</c>: the send ID was already recorded with the same request, so nothing new was written.</summary>
public sealed record TurnResult(ChatTurn Turn, ChatMessage User, ChatMessage Assistant, bool Duplicate);

/// <summary>
/// Opaque continuation of one branch: the next page starts above <see cref="MessageId"/> on the branch ending at
/// <see cref="LeafId"/>. Carrying the leaf keeps a page from splicing in another branch's ancestors.
/// </summary>
public readonly record struct BranchCursor(Guid ChatId, Guid LeafId, Guid MessageId);

/// <summary>Messages along one branch, newest first. <see cref="NextCursor"/> is null at the root.</summary>
public sealed record BranchPage(Guid LeafId, ImmutableArray<ChatMessage> Messages, BranchCursor? NextCursor);

public readonly record struct ChatCursor(DateTimeOffset UpdatedAt, Guid Id);

public sealed record ChatPage(ImmutableArray<Chat> Chats, ChatCursor? Next);

/// <summary>A refused chat-store operation with a stable code; never carries message content.</summary>
public sealed class ChatStoreException : Exception
{
    public ChatStoreException()
        : this("CHAT_STORE_ERROR")
    {
    }

    public ChatStoreException(string code)
        : base(code) => Code = code;

    public ChatStoreException(string code, Exception innerException)
        : base(code, innerException) => Code = code;

    public string Code { get; }
}
