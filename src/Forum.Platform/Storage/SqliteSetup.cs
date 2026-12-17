using System.Collections.Immutable;
using System.Data.Common;
using System.Globalization;
using Forum.Core.Chats;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Forum.Platform.Storage;

/// <summary>Connection strings and per-connection pragmas for the private database.</summary>
internal static class SqliteSetup
{
    public static string ConnectionString(string path, bool readOnly) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            ForeignKeys = true,

            // Bounded busy wait, in seconds.
            DefaultTimeout = 5,
        }.ToString();

    public static DbContextOptions<ForumDbContext> Options(string connectionString, long journalSizeLimit, bool queryOnly, Action<DbContextOptionsBuilder>? configure)
    {
        var builder = new DbContextOptionsBuilder<ForumDbContext>()
            .UseSqlite(connectionString)
            .AddInterceptors(new PragmaInterceptor(journalSizeLimit, queryOnly))
            .EnableThreadSafetyChecks();
        configure?.Invoke(builder);
        return builder.Options;
    }

    public static void Pragmas(DbConnection connection, long journalSizeLimit, bool queryOnly)
    {
        using var command = connection.CreateCommand();

        // FULL durability for critical commits (measured in the F10 evidence); a bounded WAL; no schema-defined
        // functions or virtual tables may run with elevated trust. query_only is set on every open because pooled
        // connections are shared between the writer and readers.
        command.CommandText = string.Create(
            CultureInfo.InvariantCulture,
            $"PRAGMA synchronous=FULL; PRAGMA journal_size_limit={journalSizeLimit}; PRAGMA busy_timeout=5000; PRAGMA trusted_schema=OFF; PRAGMA foreign_keys=ON; PRAGMA query_only={(queryOnly ? 1 : 0)};");
        command.ExecuteNonQuery();
    }

    public static string Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    public static ImmutableArray<string> Rows(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = ImmutableArray.CreateBuilder<string>();
        while (reader.Read())
        {
            rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
        }

        return rows.ToImmutable();
    }

    private sealed class PragmaInterceptor(long journalSizeLimit, bool queryOnly) : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => Pragmas(connection, journalSizeLimit, queryOnly);

        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Pragmas(connection, journalSizeLimit, queryOnly);
            return Task.CompletedTask;
        }
    }
}

/// <summary>What the loaded native SQLite reports about itself.</summary>
public sealed record NativeSqliteFacts(string Version, string SourceId, bool Fts5, bool ThreadSafe, bool WalResetFixed);

/// <summary>
/// Refuses a native SQLite that lacks FTS5 or serialized threading, or that predates the WAL-reset fix (3.51.3, with
/// backports 3.50.7 and 3.44.6; https://sqlite.org/wal.html#the_wal_reset_bug).
/// </summary>
internal static class NativeSqlite
{
    public static NativeSqliteFacts Verify(SqliteConnection connection)
    {
        var version = SqliteSetup.Scalar(connection, "SELECT sqlite_version()");
        var source = SqliteSetup.Scalar(connection, "SELECT sqlite_source_id()");
        var options = SqliteSetup.Rows(connection, "PRAGMA compile_options");
        var threadSafe = options.Contains("THREADSAFE=1");
        bool fts5;
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE VIRTUAL TABLE temp.forum_fts_probe USING fts5(x); INSERT INTO temp.forum_fts_probe VALUES ('forum probe'); SELECT count(*) FROM temp.forum_fts_probe WHERE forum_fts_probe MATCH 'probe'; DROP TABLE temp.forum_fts_probe;";
            fts5 = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
        }
        catch (SqliteException)
        {
            fts5 = false;
        }

        var facts = new NativeSqliteFacts(version, source, fts5, threadSafe, WalResetFixed(version));
        var refusal = facts switch
        {
            { WalResetFixed: false } => "WAL_RESET_UNPATCHED",
            { Fts5: false } => "FTS5_MISSING",
            { ThreadSafe: false } => "THREADSAFE_MISSING",
            _ => null,
        };
        return refusal is null ? facts : throw new ChatStoreException("SQLITE_NATIVE_UNSUPPORTED:" + refusal);
    }

    public static bool WalResetFixed(string version)
    {
        var parts = version.Split('.');
        if (parts.Length < 3 || !int.TryParse(parts[0], CultureInfo.InvariantCulture, out var major) || !int.TryParse(parts[1], CultureInfo.InvariantCulture, out var minor) || !int.TryParse(parts[2], CultureInfo.InvariantCulture, out var patch))
        {
            return false;
        }

        return (major, minor) switch
        {
            ( > 3, _) => true,
            (3, > 51) => true,
            (3, 51) => patch >= 3,
            (3, 50) => patch >= 7,
            (3, 44) => patch >= 6,
            _ => false,
        };
    }
}
