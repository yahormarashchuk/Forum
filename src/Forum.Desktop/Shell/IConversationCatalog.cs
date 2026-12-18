using Forum.Core.Chats;

namespace Forum.Desktop.Shell;

/// <summary>
/// What the shell's left navigation needs from conversation storage: the most recent chats and a way to
/// start one. The shapes mirror <see cref="IChatStore.ListChatsAsync"/> and <see cref="IChatStore.CreateChatAsync"/>
/// so that the store-backed implementation is a thin adapter. Implementations must not block the calling
/// (UI) thread.
/// </summary>
internal interface IConversationCatalog
{
    Task<IReadOnlyList<Chat>> ListRecentAsync(int limit, CancellationToken cancellationToken);

    Task<Chat> CreateAsync(string title, CancellationToken cancellationToken);
}

/// <summary>
/// In-memory catalog holding synthetic conversations. The shell uses it until the store-backed catalog is
/// wired in; tests use it as the deterministic fixture. It never touches disk or network.
/// </summary>
internal sealed class FakeConversationCatalog : IConversationCatalog
{
    private readonly List<Chat> _chats;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();

    public FakeConversationCatalog(IEnumerable<Chat> chats, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(chats);
        _chats = [.. chats];
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Three synthetic conversations with frozen timestamps.</summary>
    public static FakeConversationCatalog WithSyntheticChats(TimeProvider? time = null)
    {
        var at = new DateTimeOffset(2026, 1, 15, 9, 0, 0, TimeSpan.Zero);
        return new FakeConversationCatalog(
            [
                Synthetic(1, "Plan the parser refactor", at.AddMinutes(30)),
                Synthetic(2, "Draft release checklist", at.AddMinutes(20)),
                Synthetic(3, "Compare cache strategies", at.AddMinutes(10)),
            ],
            time);
    }

    public Task<IReadOnlyList<Chat>> ListRecentAsync(int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<Chat> page = [.. _chats.OrderByDescending(c => c.UpdatedAt).ThenByDescending(c => c.Id).Take(limit)];
            return Task.FromResult(page);
        }
    }

    public Task<Chat> CreateAsync(string title, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        cancellationToken.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        var chat = new Chat(Guid.CreateVersion7(now), title, null, 0, now, now);
        lock (_gate)
        {
            _chats.Add(chat);
        }

        return Task.FromResult(chat);
    }

    private static Chat Synthetic(int n, string title, DateTimeOffset at) =>
        new(new Guid(n, 0, 0, [0, 0, 0, 0, 0, 0, 0, 8]), title, null, 0, at, at);
}
