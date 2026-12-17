using System.Text.Json;
using System.Text.Json.Nodes;
using Forum.Platform.Storage;
using Microsoft.Data.Sqlite;

namespace Forum.Platform.Tests;

/// <summary>A private data directory under %TEMP% that a test owns; removed on dispose.</summary>
internal sealed class TestDirectory : IDisposable
{
    public TestDirectory(string? name = null)
    {
        Path = System.IO.Path.Join(System.IO.Path.GetTempPath(), "forum-f10-" + (name ?? Guid.NewGuid().ToString("N")[..12]));
    }

    public string Path { get; }

    public string Database => System.IO.Path.Join(Path, ChatDatabase.DatabaseFileName);

    public ChatStoreOptions Options(TimeProvider? time = null) => new() { DataDirectory = Path, Time = time ?? TimeProvider.System };

    public void Dispose()
    {
        // Never ClearAllPools here: it would close other tests' pooled connections (and their WAL files). Each store
        // clears its own pool on dispose.
        for (var attempt = 0; attempt < 5 && Directory.Exists(Path); attempt++)
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
                Thread.Sleep(100);
            }
        }
    }
}

internal static class Sql
{
    /// <summary>Opens a plain connection to a database file for assertions (pooling off, so no handle lingers).</summary>
    public static SqliteConnection Open(string path, bool readOnly = false)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    private static SqliteConnection Create(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    public static string Scalar(string path, string sql)
    {
        using var connection = Open(path);
        return SqliteSetup.Scalar(connection, sql);
    }

    public static void Execute(string path, string sql, bool create = false)
    {
        using var connection = create ? Create(path) : Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}

/// <summary>Writes qualification evidence when FORUM_EVIDENCE_DIR names an absolute directory; otherwise a no-op.</summary>
internal static class Evidence
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static void Write(string name, JsonNode content)
    {
        var directory = Environment.GetEnvironmentVariable("FORUM_EVIDENCE_DIR");
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        if (!System.IO.Path.IsPathFullyQualified(directory))
        {
            throw new InvalidOperationException("FORUM_EVIDENCE_DIR must be absolute.");
        }

        Directory.CreateDirectory(directory);
        File.WriteAllText(System.IO.Path.Join(directory, name), content.ToJsonString(Options).ReplaceLineEndings("\n") + "\n");
    }

    public static double Percentile(IReadOnlyList<double> values, double percentile)
    {
        var sorted = values.Order().ToArray();
        return Math.Round(sorted[Math.Clamp((int)Math.Ceiling(percentile / 100 * sorted.Length) - 1, 0, sorted.Length - 1)], 2);
    }
}

/// <summary>A clock that advances one millisecond per reading, so ordering never depends on timer resolution.</summary>
internal sealed class SteppingTime : TimeProvider
{
    private long _ticks = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Add(ref _ticks, TimeSpan.TicksPerMillisecond), TimeSpan.Zero);
}
