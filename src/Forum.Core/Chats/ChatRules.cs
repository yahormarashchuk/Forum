using System.Security.Cryptography;
using System.Text;

namespace Forum.Core.Chats;

/// <summary>Validation shared by every chat-store implementation. Each failure is a stable code.</summary>
public static class ChatRules
{
    public const int MaxTitleLength = 200;

    /// <summary>Upper bound on one message, in UTF-16 code units.</summary>
    public const int MaxContentLength = 1 << 20;

    public const int MinSendIdLength = 8;

    public const int MaxSendIdLength = 128;

    public const int MaxPageSize = 500;

    public static string Title(string? title)
    {
        var trimmed = title?.Trim() ?? string.Empty;
        return trimmed.Length is 0 or > MaxTitleLength || trimmed.Any(char.IsControl)
            ? throw new ChatStoreException("TITLE_INVALID")
            : trimmed;
    }

    public static string Content(string? content) =>
        content is null ? throw new ChatStoreException("CONTENT_MISSING")
        : content.Length > MaxContentLength ? throw new ChatStoreException("CONTENT_TOO_LONG")
        : content;

    /// <summary>A client-generated operation ID: 8–128 characters of [A-Za-z0-9._:-].</summary>
    public static string SendId(string? sendId) =>
        sendId is { Length: >= MinSendIdLength and <= MaxSendIdLength } && sendId.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-')
            ? sendId
            : throw new ChatStoreException("SEND_ID_INVALID");

    public static int PageSize(int limit) =>
        limit is >= 1 and <= MaxPageSize ? limit : throw new ChatStoreException("LIMIT_INVALID");

    public static MessageStatus FinalStatus(MessageStatus status) =>
        status is MessageStatus.Completed or MessageStatus.Cancelled or MessageStatus.Failed
            ? status
            : throw new ChatStoreException("STATUS_INVALID");

    /// <summary>
    /// Digest of what a send ID asked for, so a retry with the same ID is recognized and a different request under
    /// a reused ID is refused instead of silently answered with the earlier turn.
    /// </summary>
    public static string RequestDigest(TurnKind kind, Guid? target, string? content)
    {
        var text = "forum-turn-request-v1\n" + kind.ToString() + "\n" + (target?.ToString("D") ?? "-") + "\n" + (content ?? string.Empty);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
