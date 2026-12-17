using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forum.Core.Chats;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Forum.Platform.Storage;

public enum StoreMode
{
    ReadWrite,

    /// <summary>Writes are refused; reads are served from a backup or the unchanged database (see RecoveryReason).</summary>
    ReadOnlyRecovery,
}

public sealed class ChatStoreOptions
{
    public required string DataDirectory { get; init; }

    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Free space required beyond twice the database and WAL size before an upgrade backup.</summary>
    public long MinimumFreeBytes { get; init; } = 256L << 20;

    /// <summary>The WAL is truncated to this size after each checkpoint reset.</summary>
    public long JournalSizeLimitBytes { get; init; } = 16L << 20;

    /// <summary>A passive checkpoint runs on the database worker after this many commits.</summary>
    public int CheckpointEveryCommits { get; init; } = 256;

    /// <summary>Test seam: replace EF services (for example a migrations assembly with an extra migration).</summary>
    internal Action<DbContextOptionsBuilder>? ConfigureEf { get; init; }

    /// <summary>Test seam: runs after migrations apply and before post-upgrade verification.</summary>
    internal Action? AfterMigrate { get; init; }
}

/// <summary>
/// Opens the private chat database: single instance per data directory, verified native SQLite, WAL, versioned
/// EF migrations behind an online backup, post-upgrade verification, read-only recovery on failure, and recovery
/// of turns interrupted by a crash.
/// </summary>
public static class ChatDatabase
{
    public const string DatabaseFileName = "forum.db";

    public const string BackupDirectoryName = "backups";

    public const string LockFileName = "instance.lock";

    public const string BackupFormat = "forum-backup-v1";

    /// <summary>
    /// Written when an upgrade fails after changing the database. While present, every open is read-only recovery
    /// on the recorded backup until <see cref="RestoreBackup"/> succeeds.
    /// </summary>
    public const string RecoveryMarkerFileName = "recovery.json";

    public static Task<SqliteChatStore> OpenAsync(ChatStoreOptions options, CancellationToken cancellationToken = default) =>
        Task.Run(() => Open(options), cancellationToken);

    public static SqliteChatStore Open(ChatStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var directory = PrivateDirectory.Ensure(options.DataDirectory);
        var instanceLock = AcquireLock(directory);
        try
        {
            return OpenLocked(options, directory, instanceLock);
        }
        catch
        {
            instanceLock.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Replaces the database with a verified backup (the rollback path). The store must be closed; the next
    /// <see cref="Open"/> applies migrations again.
    /// </summary>
    public static void RestoreBackup(ChatStoreOptions options, string backupPath)
    {
        ArgumentNullException.ThrowIfNull(options);
        var directory = PrivateDirectory.Ensure(options.DataDirectory);
        using var instanceLock = AcquireLock(directory);
        var manifest = JsonNode.Parse(File.ReadAllText(backupPath + ".manifest.json"))!;
        var expected = (string?)manifest["sha256"];
        if ((string?)manifest["format"] != BackupFormat || expected != FileDigest(backupPath))
        {
            throw new ChatStoreException("BACKUP_DIGEST_MISMATCH");
        }

        // Stage a verified, flushed copy beside the database first; the live files are touched only once it exists.
        var database = Path.Join(directory, DatabaseFileName);
        var marker = Path.Join(directory, RecoveryMarkerFileName);
        var staged = database + ".restore";
        using (var source = File.OpenRead(backupPath))
        using (var target = new FileStream(staged, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            source.CopyTo(target);
            target.Flush(flushToDisk: true);
        }

        if (FileDigest(staged) != expected)
        {
            File.Delete(staged);
            throw new ChatStoreException("RESTORE_COPY_MISMATCH");
        }

        // The old WAL belongs to the old file and must never be replayed onto the restored one: remove it before
        // the swap. The marker is written first, so a crash in between opens as recovery on this backup and the
        // restore can simply rerun.
        WriteMarker(marker, "RESTORE_INTERRUPTED", backupPath, options.Time);
        File.Delete(database + "-wal");
        File.Delete(database + "-shm");
        File.Move(staged, database, overwrite: true);
        File.Delete(marker);
    }

    /// <summary>Writes the recovery marker atomically: a flushed temporary file moved over the old one.</summary>
    private static void WriteMarker(string marker, string reason, string backup, TimeProvider time)
    {
        var record = new JsonObject { ["reason"] = reason, ["backup"] = backup, ["at"] = time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture) };
        var temporary = marker + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(record.ToJsonString()));
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, marker, overwrite: true);
    }

    internal static string FileDigest(string path)
    {
        using var stream = File.OpenRead(path);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static SqliteChatStore OpenLocked(ChatStoreOptions options, string directory, FileStream instanceLock)
    {
        var database = Path.Join(directory, DatabaseFileName);
        var existed = File.Exists(database);
        var connectionString = SqliteSetup.ConnectionString(database, readOnly: false);
        NativeSqliteFacts native;
        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            SqliteSetup.Pragmas(connection, options.JournalSizeLimitBytes, queryOnly: false);
            native = NativeSqlite.Verify(connection);
            if (SqliteSetup.Scalar(connection, "PRAGMA journal_mode=WAL") != "wal")
            {
                throw new ChatStoreException("WAL_UNAVAILABLE");
            }
        }

        var marker = Path.Join(directory, RecoveryMarkerFileName);
        if (File.Exists(marker))
        {
            // An earlier upgrade or restore failed or was interrupted after changing this database. Stay read-only on
            // its backup until a restore completes.
            JsonNode recorded;
            try
            {
                recorded = JsonNode.Parse(File.ReadAllText(marker))!;
            }
            catch (System.Text.Json.JsonException e)
            {
                throw new ChatStoreException("RECOVERY_MARKER_INVALID", e);
            }

            if ((string?)recorded["backup"] is not { } markedBackup || (string?)recorded["reason"] is not { } markedReason)
            {
                throw new ChatStoreException("RECOVERY_MARKER_INVALID");
            }

            return Recovery(options, directory, markedBackup, instanceLock, native, markedReason, markedBackup, []);
        }

        var efOptions = SqliteSetup.Options(connectionString, options.JournalSizeLimitBytes, queryOnly: false, options.ConfigureEf);
        ImmutableArray<string> known;
        ImmutableArray<string> applied;
        using (var context = new ForumDbContext(efOptions))
        {
            known = [.. context.Database.GetMigrations()];
            applied = existed ? [.. context.Database.GetAppliedMigrations()] : [];
        }

        if (applied.Except(known).Any())
        {
            // A newer Forum wrote this schema: read what we can, write nothing.
            return Recovery(options, directory, database, instanceLock, native, "SCHEMA_NEWER", null, applied);
        }

        var pending = known.Except(applied).ToImmutableArray();
        string? backup = null;
        if (pending.Length > 0)
        {
            if (existed && MigrationLockHeld(connectionString, options.JournalSizeLimitBytes))
            {
                // An earlier migration run (even the first) was interrupted while holding EF's migration lock, which
                // EF creates outside the migration transaction. Never delete the lock blindly and never wait on it;
                // the owner decides after inspecting the backup and the database.
                return Recovery(options, directory, database, instanceLock, native, "MIGRATION_LOCK_HELD", null, applied);
            }

            if (applied.Length > 0)
            {
                EnsureFreeSpace(directory, database, options.MinimumFreeBytes);
                backup = Backup(connectionString, directory, applied[^1], native, options.Time, options.JournalSizeLimitBytes);
            }

            try
            {
                // Until verification passes, a kill leaves this marker: the next open is recovery on the backup,
                // never read-write on a database whose upgrade was not checked.
                if (backup is not null)
                {
                    WriteMarker(marker, "UPGRADE_INTERRUPTED", backup, options.Time);
                }

                using (var context = new ForumDbContext(efOptions))
                {
                    context.Database.Migrate();
                }

                options.AfterMigrate?.Invoke();
                VerifyAfterUpgrade(efOptions, connectionString, options.JournalSizeLimitBytes);
                File.Delete(marker);
            }
            catch (Exception e) when (backup is not null && e is not OutOfMemoryException)
            {
                Release(connectionString);
                var reason = "UPGRADE_FAILED:" + e.GetType().Name;
                WriteMarker(marker, reason, backup, options.Time);
                return Recovery(options, directory, backup, instanceLock, native, reason, backup, applied);
            }

            applied = known;
        }

        var store = new SqliteChatStore(options, directory, database, instanceLock, native, StoreMode.ReadWrite, null, backup, applied);
        try
        {
            store.RecoverInterruptedTurns();
        }
        catch
        {
            // Stops the writer thread and clears the pool; the caller's catch releases the lock.
            store.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }

        return store;
    }

    private static SqliteChatStore Recovery(ChatStoreOptions options, string directory, string readPath, FileStream instanceLock, NativeSqliteFacts native, string reason, string? backup, ImmutableArray<string> applied)
    {
        Release(SqliteSetup.ConnectionString(Path.Join(directory, DatabaseFileName), readOnly: false));
        return new SqliteChatStore(options, directory, readPath, instanceLock, native, StoreMode.ReadOnlyRecovery, reason, backup, applied);
    }

    internal static void Release(string connectionString)
    {
        using var connection = new SqliteConnection(connectionString);
        SqliteConnection.ClearPool(connection);
    }

    private static FileStream AcquireLock(string directory)
    {
        try
        {
            return new FileStream(Path.Join(directory, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
        }
        catch (IOException e)
        {
            throw new ChatStoreException("STORE_IN_USE", e);
        }
    }

    private static bool MigrationLockHeld(string connectionString, long journalSizeLimit)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        SqliteSetup.Pragmas(connection, journalSizeLimit, queryOnly: true);
        return SqliteSetup.Scalar(connection, "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsLock'") == "1"
            && SqliteSetup.Scalar(connection, "SELECT count(*) FROM \"__EFMigrationsLock\"") != "0";
    }

    private static void EnsureFreeSpace(string directory, string database, long minimumFreeBytes)
    {
        var used = Length(database) + Length(database + "-wal");
        var free = new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace;
        if (free < (2 * used) + minimumFreeBytes)
        {
            throw new ChatStoreException("DISK_SPACE_LOW");
        }
    }

    internal static long Length(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    /// <summary>
    /// SQLite online backup of the running database (a plain copy can lose WAL content), converted to a single
    /// self-contained file, integrity-checked and described by a manifest with its digest.
    /// </summary>
    private static string Backup(string connectionString, string directory, string schema, NativeSqliteFacts native, TimeProvider time, long journalSizeLimit)
    {
        var backups = Path.Join(directory, BackupDirectoryName);
        Directory.CreateDirectory(backups);
        var now = time.GetUtcNow();
        var path = Path.Join(backups, "forum-" + now.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8] + "-" + schema + ".db");
        var targetString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        using (var source = new SqliteConnection(connectionString))
        using (var target = new SqliteConnection(targetString))
        {
            source.Open();
            SqliteSetup.Pragmas(source, journalSizeLimit, queryOnly: true);
            target.Open();
            source.BackupDatabase(target);
            SqliteSetup.Scalar(target, "PRAGMA journal_mode=DELETE");
            if (SqliteSetup.Scalar(target, "PRAGMA integrity_check") != "ok")
            {
                throw new ChatStoreException("BACKUP_INTEGRITY_FAILED");
            }
        }

        var manifest = new JsonObject
        {
            ["format"] = BackupFormat,
            ["database"] = DatabaseFileName,
            ["schema"] = schema,
            ["createdAt"] = now.ToString("O", CultureInfo.InvariantCulture),
            ["size"] = new FileInfo(path).Length,
            ["sha256"] = FileDigest(path),
            ["sqlite"] = native.Version,

            // No content-addressed blobs exist yet (F10); later schemas add reachable blob digests here.
            ["blobs"] = new JsonArray(),
        };
        File.WriteAllText(path + ".manifest.json", manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }

    /// <summary>Integrity and foreign-key checks, then a read of prior history through the new model.</summary>
    private static void VerifyAfterUpgrade(Microsoft.EntityFrameworkCore.DbContextOptions<ForumDbContext> efOptions, string connectionString, long journalSizeLimit)
    {
        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            SqliteSetup.Pragmas(connection, journalSizeLimit, queryOnly: true);
            if (SqliteSetup.Scalar(connection, "PRAGMA integrity_check") != "ok")
            {
                throw new ChatStoreException("UPGRADE_INTEGRITY_FAILED");
            }

            if (!SqliteSetup.Rows(connection, "PRAGMA foreign_key_check").IsEmpty)
            {
                throw new ChatStoreException("UPGRADE_FOREIGN_KEYS_FAILED");
            }
        }

        using var context = new ForumDbContext(efOptions);
        _ = context.Chats.AsNoTracking().OrderByDescending(c => c.UpdatedAt).Take(10).ToList();
        _ = context.Messages.AsNoTracking().OrderByDescending(m => m.Ordinal).Take(10).ToList();
    }
}
