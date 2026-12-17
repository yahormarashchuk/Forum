using System.Collections.Immutable;
using Forum.Core.Chats;
using Forum.Core.Primary;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Forum.Platform.Storage;

/// <summary>Sizes the database worker watches (WAL growth and free space).</summary>
public sealed record StoreHealth(long DatabaseBytes, long WalBytes, long FreeBytes);

/// <summary>
/// <see cref="IChatStore"/> over the private SQLite database. Writes run one at a time on a dedicated worker
/// thread, each in its own short transaction with a fresh context; reads run on the thread pool with their own
/// connections (WAL readers do not block the writer). Open it with <see cref="ChatDatabase.Open"/>.
/// </summary>
public sealed partial class SqliteChatStore : IChatStore, IPrimaryProfileStore
{
    private readonly ChatStoreOptions _options;
    private readonly DatabaseWorker? _worker;
    private readonly DbContextOptions<ForumDbContext>? _write;
    private readonly DbContextOptions<ForumDbContext> _read;
    private readonly string _connectionString;
    private readonly FileStream _instanceLock;
    private long _commits;
    private int _disposed;
    private int _activeReads;

    internal SqliteChatStore(
        ChatStoreOptions options,
        string directory,
        string databasePath,
        FileStream instanceLock,
        NativeSqliteFacts native,
        StoreMode mode,
        string? recoveryReason,
        string? backupPath,
        ImmutableArray<string> appliedMigrations)
    {
        _options = options;
        _instanceLock = instanceLock;
        DataDirectory = directory;
        DatabasePath = databasePath;
        Native = native;
        Mode = mode;
        RecoveryReason = recoveryReason;
        BackupPath = backupPath;
        AppliedMigrations = appliedMigrations;
        // Recovery reads open the file with SQLITE_OPEN_READONLY: no checkpoint, no WAL cleanup, never a new file.
        _connectionString = SqliteSetup.ConnectionString(databasePath, readOnly: mode == StoreMode.ReadOnlyRecovery);
        _read = SqliteSetup.Options(_connectionString, options.JournalSizeLimitBytes, queryOnly: true, options.ConfigureEf);
        if (mode == StoreMode.ReadWrite)
        {
            _write = SqliteSetup.Options(_connectionString, options.JournalSizeLimitBytes, queryOnly: false, options.ConfigureEf);
            _worker = new DatabaseWorker("forum-db-writer");
        }
    }

    public string DataDirectory { get; }

    /// <summary>The file reads are served from: the live database, or a backup in read-only recovery.</summary>
    public string DatabasePath { get; }

    public NativeSqliteFacts Native { get; }

    public StoreMode Mode { get; }

    public string? RecoveryReason { get; }

    /// <summary>The backup taken before this open's upgrade, or the backup serving recovery reads.</summary>
    public string? BackupPath { get; }

    public ImmutableArray<string> AppliedMigrations { get; }

    /// <summary>Assistant messages found streaming at open (a crash or kill mid-turn) and marked partial.</summary>
    public int RecoveredPartialMessages { get; private set; }

    /// <summary>The writer thread, for tests that prove writes never run on the caller's thread.</summary>
    internal int WriterThreadId => _worker?.ManagedThreadId ?? -1;

    public Task<Chat> CreateChatAsync(string title, CancellationToken cancellationToken = default)
    {
        var name = ChatRules.Title(title);
        return Write(
            (context, now) =>
            {
                var row = new ChatRow { Id = Guid.CreateVersion7(DateTimeOffset.FromUnixTimeMilliseconds(now)), Title = name, CreatedAt = now, UpdatedAt = now };
                context.Chats.Add(row);
                return ToChat(row);
            },
            cancellationToken);
    }

    public Task<Chat?> GetChatAsync(Guid chatId, CancellationToken cancellationToken = default) =>
        Read(context => context.Chats.AsNoTracking().SingleOrDefault(c => c.Id == chatId) is { } row ? ToChat(row) : null, cancellationToken);

    public Task<ChatPage> ListChatsAsync(ChatCursor? after, int limit, CancellationToken cancellationToken = default)
    {
        var size = ChatRules.PageSize(limit);
        return Read(
            context =>
            {
                var rows = after is { } cursor
                    ? context.Chats.FromSqlInterpolated($"""
                        SELECT * FROM "Chats"
                        WHERE "UpdatedAt" < {cursor.UpdatedAt.ToUnixTimeMilliseconds()} OR ("UpdatedAt" = {cursor.UpdatedAt.ToUnixTimeMilliseconds()} AND "Id" < {Key(cursor.Id)})
                        ORDER BY "UpdatedAt" DESC, "Id" DESC LIMIT {size + 1}
                        """).AsNoTracking().ToList()
                    : context.Chats.FromSqlInterpolated($"""SELECT * FROM "Chats" ORDER BY "UpdatedAt" DESC, "Id" DESC LIMIT {size + 1}""").AsNoTracking().ToList();

                // One extra row tells whether another page exists, so an exactly full last page has no cursor.
                var chats = rows.Take(size).Select(ToChat).ToImmutableArray();
                ChatCursor? next = rows.Count > size ? new ChatCursor(chats[^1].UpdatedAt, chats[^1].Id) : null;
                return new ChatPage(chats, next);
            },
            cancellationToken);
    }

    public Task<TurnResult> SendAsync(Guid chatId, string sendId, Guid? parentId, string content, CancellationToken cancellationToken = default)
    {
        var id = ChatRules.SendId(sendId);
        var text = ChatRules.Content(content);
        var digest = ChatRules.RequestDigest(TurnKind.Send, parentId, text);
        return Write(
            (context, now) =>
            {
                var chat = TrackedChat(context, chatId);
                if (Existing(context, chatId, id, digest) is { } duplicate)
                {
                    return duplicate;
                }

                MessageRow? parent = null;
                if (parentId is { } requested)
                {
                    parent = context.Messages.Find(requested);
                    if (parent is null || parent.ChatId != chatId || parent.Role != MessageRole.Assistant)
                    {
                        throw new ChatStoreException("PARENT_INVALID");
                    }

                    if (parent.Status == MessageStatus.Streaming)
                    {
                        throw new ChatStoreException("PARENT_STREAMING");
                    }
                }

                return NewTurn(context, chat, now, TurnKind.Send, id, digest, parent?.Id, parent is null ? 0 : parent.Depth + 1, null, text, null, null);
            },
            cancellationToken);
    }

    public Task<TurnResult> EditAsync(Guid chatId, string sendId, Guid userMessageId, string content, CancellationToken cancellationToken = default)
    {
        var id = ChatRules.SendId(sendId);
        var text = ChatRules.Content(content);
        var digest = ChatRules.RequestDigest(TurnKind.Edit, userMessageId, text);
        return Write(
            (context, now) =>
            {
                var chat = TrackedChat(context, chatId);
                if (Existing(context, chatId, id, digest) is { } duplicate)
                {
                    return duplicate;
                }

                var target = context.Messages.Find(userMessageId);
                if (target is null || target.ChatId != chatId || target.Role != MessageRole.User)
                {
                    throw new ChatStoreException("TARGET_INVALID");
                }

                return NewTurn(context, chat, now, TurnKind.Edit, id, digest, target.ParentId, target.Depth, target.Id, text, null, null);
            },
            cancellationToken);
    }

    public Task<TurnResult> RegenerateAsync(Guid chatId, string sendId, Guid assistantMessageId, CancellationToken cancellationToken = default)
    {
        var id = ChatRules.SendId(sendId);
        var digest = ChatRules.RequestDigest(TurnKind.Regenerate, assistantMessageId, null);
        return Write(
            (context, now) =>
            {
                var chat = TrackedChat(context, chatId);
                if (Existing(context, chatId, id, digest) is { } duplicate)
                {
                    return duplicate;
                }

                var target = context.Messages.Find(assistantMessageId);
                if (target is null || target.ChatId != chatId || target.Role != MessageRole.Assistant || target.ParentId is null)
                {
                    throw new ChatStoreException("TARGET_INVALID");
                }

                if (target.Status == MessageStatus.Streaming)
                {
                    throw new ChatStoreException("TARGET_STREAMING");
                }

                var user = context.Messages.Find(target.ParentId.Value)!;
                return NewTurn(context, chat, now, TurnKind.Regenerate, id, digest, user.ParentId, user.Depth, null, null, user, target.Id);
            },
            cancellationToken);
    }

    public Task<ChatMessage> CheckpointAsync(Guid messageId, string content, CancellationToken cancellationToken = default)
    {
        var text = ChatRules.Content(content);
        return Write(
            (context, now) =>
            {
                var message = Streaming(context, messageId);
                message.Content = text;
                message.UpdatedAt = now;
                return ToMessage(message);
            },
            cancellationToken);
    }

    public Task<ChatMessage> CompleteAsync(Guid messageId, string content, MessageStatus status, CancellationToken cancellationToken = default)
    {
        var text = ChatRules.Content(content);
        var final = ChatRules.FinalStatus(status);
        return Write(
            (context, now) =>
            {
                var message = Streaming(context, messageId);
                message.Content = text;
                message.Status = final;
                message.UpdatedAt = now;
                TrackedChat(context, message.ChatId).UpdatedAt = now;
                return ToMessage(message);
            },
            cancellationToken);
    }

    public Task<Chat> SelectBranchAsync(Guid chatId, Guid messageId, long expectedVersion, CancellationToken cancellationToken = default) =>
        Write(
            (context, now) =>
            {
                var chat = TrackedChat(context, chatId);
                if (chat.Version != expectedVersion)
                {
                    throw new ChatStoreException("VERSION_CONFLICT");
                }

                var message = context.Messages.AsNoTracking().SingleOrDefault(m => m.Id == messageId);
                if (message is null || message.ChatId != chatId)
                {
                    throw new ChatStoreException("MESSAGE_NOT_FOUND");
                }

                chat.ActiveLeafId = LatestLeaf(context, messageId);
                chat.Version++;
                chat.UpdatedAt = now;
                return ToChat(chat);
            },
            cancellationToken);

    public Task<BranchPage> GetBranchPageAsync(Guid chatId, Guid? leafId, BranchCursor? before, int limit, CancellationToken cancellationToken = default)
    {
        var size = ChatRules.PageSize(limit);
        return Read(
            context =>
            {
                var chat = context.Chats.AsNoTracking().SingleOrDefault(c => c.Id == chatId) ?? throw new ChatStoreException("CHAT_NOT_FOUND");
                if (before is { } continuation && (continuation.ChatId != chatId || (leafId is { } explicitLeaf && explicitLeaf != continuation.LeafId)))
                {
                    throw new ChatStoreException("CURSOR_INVALID");
                }

                if ((before?.LeafId ?? leafId ?? chat.ActiveLeafId) is not { } leaf)
                {
                    return new BranchPage(Guid.Empty, [], null);
                }

                if (context.Messages.AsNoTracking().SingleOrDefault(m => m.Id == leaf) is not { } leafRow || leafRow.ChatId != chatId)
                {
                    throw new ChatStoreException("MESSAGE_NOT_FOUND");
                }

                Guid? start = leaf;
                if (before is { } cursor)
                {
                    var above = context.Messages.AsNoTracking().SingleOrDefault(m => m.Id == cursor.MessageId);
                    if (above is null || above.ChatId != chatId || above.Depth > leafRow.Depth || AncestorAt(context, leaf, leafRow.Depth - above.Depth) != above.Id)
                    {
                        throw new ChatStoreException("CURSOR_INVALID");
                    }

                    start = above.ParentId;
                }

                if (start is null)
                {
                    return new BranchPage(leaf, [], null);
                }

                var rows = Path(context, chatId, start.Value, size);
                BranchCursor? next = rows.Count == size && rows[^1].ParentId is not null ? new BranchCursor(chatId, leaf, rows[^1].Id) : null;
                return new BranchPage(leaf, [.. rows.Select(ToMessage)], next);
            },
            cancellationToken);
    }

    public Task<ImmutableArray<ChatMessage>> GetSiblingsAsync(Guid messageId, CancellationToken cancellationToken = default) =>
        Read(
            context =>
            {
                var message = context.Messages.AsNoTracking().SingleOrDefault(m => m.Id == messageId) ?? throw new ChatStoreException("MESSAGE_NOT_FOUND");
                return context.Messages.AsNoTracking()
                    .Where(m => m.ChatId == message.ChatId && m.ParentId == message.ParentId && m.Role == message.Role)
                    .OrderBy(m => m.Ordinal)
                    .AsEnumerable()
                    .Select(ToMessage)
                    .ToImmutableArray();
            },
            cancellationToken);

    /// <summary>Runs a WAL checkpoint on the writer (TRUNCATE resets the WAL file to zero bytes when no reader holds it).</summary>
    public Task<string> CheckpointWalAsync(bool truncate, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _worker is null
            ? Task.FromResult("read-only")
            : _worker.Run(() => Checkpoint(truncate), cancellationToken);
    }

    public StoreHealth Health() =>
        new(ChatDatabase.Length(DatabasePath), ChatDatabase.Length(DatabasePath + "-wal"), new DriveInfo(System.IO.Path.GetPathRoot(DatabasePath)!).AvailableFreeSpace);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_worker is not null)
        {
            try
            {
                await _worker.Run(() => Checkpoint(truncate: true), CancellationToken.None).ConfigureAwait(false);
            }
            catch (SqliteException)
            {
                // A busy checkpoint at shutdown is not an error; the WAL is replayed on the next open.
            }

            _worker.Dispose();
        }

        // Reads already admitted finish on their own connections before the pool and the lock are released. A read
        // registers before it checks for disposal, so none is admitted after this point.
        for (var waited = 0; Volatile.Read(ref _activeReads) != 0 && waited < 3000; waited++)
        {
            await Task.Delay(10).ConfigureAwait(false);
        }

        ChatDatabase.Release(_connectionString);
        _instanceLock.Dispose();
    }

    internal void RecoverInterruptedTurns() =>
        RecoveredPartialMessages = Write(
            (context, now) => context.Messages
                .Where(m => m.Status == MessageStatus.Streaming)
                .ExecuteUpdate(setters => setters.SetProperty(m => m.Status, MessageStatus.Partial).SetProperty(m => m.UpdatedAt, now)),
            CancellationToken.None).GetAwaiter().GetResult();

    private static ChatRow TrackedChat(ForumDbContext context, Guid chatId) =>
        context.Chats.Find(chatId) ?? throw new ChatStoreException("CHAT_NOT_FOUND");

    private static MessageRow Streaming(ForumDbContext context, Guid messageId)
    {
        var message = context.Messages.Find(messageId) ?? throw new ChatStoreException("MESSAGE_NOT_FOUND");
        return message.Status == MessageStatus.Streaming ? message : throw new ChatStoreException("MESSAGE_FINAL");
    }

    private static TurnResult? Existing(ForumDbContext context, Guid chatId, string sendId, string digest)
    {
        var turn = context.Turns.AsNoTracking().SingleOrDefault(t => t.ChatId == chatId && t.SendId == sendId);
        if (turn is null)
        {
            return null;
        }

        if (turn.RequestDigest != digest)
        {
            throw new ChatStoreException("SEND_ID_CONFLICT");
        }

        var user = context.Messages.AsNoTracking().Single(m => m.Id == turn.UserMessageId);
        var assistant = context.Messages.AsNoTracking().Single(m => m.Id == turn.AssistantMessageId);
        return new TurnResult(ToTurn(turn), ToMessage(user), ToMessage(assistant), Duplicate: true);
    }

    private static TurnResult NewTurn(
        ForumDbContext context,
        ChatRow chat,
        long now,
        TurnKind kind,
        string sendId,
        string digest,
        Guid? userParentId,
        int userDepth,
        Guid? userRevisionOf,
        string? userContent,
        MessageRow? existingUser,
        Guid? assistantRevisionOf)
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
        var turnId = Guid.CreateVersion7(at);
        var user = existingUser;
        if (user is null)
        {
            user = new MessageRow
            {
                Id = Guid.CreateVersion7(at),
                ChatId = chat.Id,
                ParentId = userParentId,
                Ordinal = chat.NextOrdinal++,
                Depth = userDepth,
                Role = MessageRole.User,
                Status = MessageStatus.Completed,
                TurnId = turnId,
                RevisionOf = userRevisionOf,
                Content = userContent!,
                CreatedAt = now,
                UpdatedAt = now,
            };
            context.Messages.Add(user);
        }

        var assistant = new MessageRow
        {
            Id = Guid.CreateVersion7(at),
            ChatId = chat.Id,
            ParentId = user.Id,
            Ordinal = chat.NextOrdinal++,
            Depth = user.Depth + 1,
            Role = MessageRole.Assistant,
            Status = MessageStatus.Streaming,
            TurnId = turnId,
            RevisionOf = assistantRevisionOf,
            Content = string.Empty,
            CreatedAt = now,
            UpdatedAt = now,
        };
        context.Messages.Add(assistant);
        var turn = new TurnRow
        {
            Id = turnId,
            ChatId = chat.Id,
            SendId = sendId,
            Kind = kind,
            UserMessageId = user.Id,
            AssistantMessageId = assistant.Id,
            RequestDigest = digest,
            CreatedAt = now,
        };
        context.Turns.Add(turn);
        chat.ActiveLeafId = assistant.Id;
        chat.Version++;
        chat.UpdatedAt = now;
        return new TurnResult(ToTurn(turn), ToMessage(user), ToMessage(assistant), Duplicate: false);
    }

    /// <summary>
    /// Keyset page along one branch: from <paramref name="start"/> up through parents, at most
    /// <paramref name="limit"/> rows, each step an indexed primary-key lookup.
    /// </summary>
    private static List<MessageRow> Path(ForumDbContext context, Guid chatId, Guid start, int limit) =>
        context.Messages.FromSqlInterpolated($"""
            WITH RECURSIVE path("Id", "Step") AS (
                SELECT {Key(start)}, 0
                UNION ALL
                SELECT m."ParentId", path."Step" + 1 FROM path JOIN "Messages" AS m ON m."Id" = path."Id"
                WHERE m."ParentId" IS NOT NULL AND path."Step" + 1 < {limit}
            )
            SELECT m.* FROM path JOIN "Messages" AS m ON m."Id" = path."Id"
            WHERE m."ChatId" = {Key(chatId)}
            ORDER BY path."Step"
            """).AsNoTracking().ToList();

    /// <summary>Follows the most recent child from <paramref name="start"/> down to a leaf.</summary>
    private static Guid LatestLeaf(ForumDbContext context, Guid start)
    {
        var leaf = context.Database.SqlQuery<string>($"""
            WITH RECURSIVE down("Id", "Step") AS (
                SELECT {Key(start)}, 0
                UNION ALL
                SELECT (SELECT c."Id" FROM "Messages" AS c WHERE c."ParentId" = down."Id" ORDER BY c."Ordinal" DESC LIMIT 1), down."Step" + 1
                FROM down
                WHERE EXISTS (SELECT 1 FROM "Messages" AS c WHERE c."ParentId" = down."Id")
            )
            SELECT "Id" AS "Value" FROM down ORDER BY "Step" DESC LIMIT 1
            """).AsEnumerable().Single();
        return Guid.Parse(leaf);
    }

    /// <summary>The ancestor <paramref name="steps"/> levels above <paramref name="start"/> (a primary-key walk).</summary>
    private static Guid? AncestorAt(ForumDbContext context, Guid start, int steps)
    {
        var id = context.Database.SqlQuery<string>($"""
            WITH RECURSIVE up("Id", "Step") AS (
                SELECT {Key(start)}, 0
                UNION ALL
                SELECT m."ParentId", up."Step" + 1 FROM up JOIN "Messages" AS m ON m."Id" = up."Id"
                WHERE m."ParentId" IS NOT NULL AND up."Step" < {steps}
            )
            SELECT "Id" AS "Value" FROM up WHERE "Step" = {steps}
            """).AsEnumerable().SingleOrDefault();
        return id is null ? null : Guid.Parse(id);
    }

    /// <summary>EF Core stores a Guid as upper-case TEXT; raw SQL must compare in the same form.</summary>
    private static string Key(Guid id) => id.ToString("D").ToUpperInvariant();

    private string Checkpoint(bool truncate)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        SqliteSetup.Pragmas(connection, _options.JournalSizeLimitBytes, queryOnly: false);

        // busy:log:checkpointed (frames). busy=1 means a reader kept the checkpoint from completing.
        return SqliteSetup.Rows(connection, truncate ? "PRAGMA wal_checkpoint(TRUNCATE)" : "PRAGMA wal_checkpoint(PASSIVE)").Single().Replace('|', ':');
    }

    private Task<T> Write<T>(Func<ForumDbContext, long, T> unit, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_worker is null)
        {
            throw new ChatStoreException("STORE_READ_ONLY");
        }

        return _worker.Run(
            () =>
            {
                T result;
                using (var context = new ForumDbContext(_write!))
                {
                    using var transaction = context.Database.BeginTransaction();
                    result = unit(context, _options.Time.GetUtcNow().ToUnixTimeMilliseconds());
                    context.SaveChanges();
                    transaction.Commit();
                }

                if (++_commits % _options.CheckpointEveryCommits == 0)
                {
                    try
                    {
                        Checkpoint(truncate: false);
                    }
                    catch (SqliteException)
                    {
                        // The write is committed; a busy or failed passive checkpoint is retried at the next interval.
                    }
                }

                return result;
            },
            cancellationToken);
    }

    private Task<T> Read<T>(Func<ForumDbContext, T> unit, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _activeReads);
        if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Decrement(ref _activeReads);
            throw new ObjectDisposedException(nameof(SqliteChatStore));
        }

        return Task.Run(
            () =>
            {
                try
                {
                    using var context = new ForumDbContext(_read);
                    return unit(context);
                }
                finally
                {
                    Interlocked.Decrement(ref _activeReads);
                }
            },
            CancellationToken.None).WaitAsync(cancellationToken);
    }

    private static Chat ToChat(ChatRow row) =>
        new(row.Id, row.Title, row.ActiveLeafId, row.Version, DateTimeOffset.FromUnixTimeMilliseconds(row.CreatedAt), DateTimeOffset.FromUnixTimeMilliseconds(row.UpdatedAt));

    private static ChatMessage ToMessage(MessageRow row) =>
        new(row.Id, row.ChatId, row.ParentId, row.Ordinal, row.Depth, row.Role, row.Status, row.TurnId, row.RevisionOf, row.Content, DateTimeOffset.FromUnixTimeMilliseconds(row.CreatedAt), DateTimeOffset.FromUnixTimeMilliseconds(row.UpdatedAt));

    private static ChatTurn ToTurn(TurnRow row) =>
        new(row.Id, row.ChatId, row.SendId, row.Kind, row.UserMessageId, row.AssistantMessageId, DateTimeOffset.FromUnixTimeMilliseconds(row.CreatedAt));
}
