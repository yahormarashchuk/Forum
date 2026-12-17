using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Forum.Core.Chats;
using Forum.Platform.Storage;

namespace Forum.Platform.Tests;

public sealed class PagingTests
{
    private const int BranchLength = 10_000;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task KeysetPagingWalksA10kMessageBranchUnderConcurrentReadsAndWrites()
    {
        using var directory = new TestDirectory();
        await using var store = ChatDatabase.Open(directory.Options());
        var chat = await store.CreateChatAsync("Ten thousand", Token);
        var ids = Seed(directory.Database, chat.Id, BranchLength);

        // Whole branch, newest first, 100 per page.
        var walk = Stopwatch.StartNew();
        var depths = new List<int>();
        BranchCursor? cursor = null;
        var pages = 0;
        do
        {
            var page = await store.GetBranchPageAsync(chat.Id, null, cursor, 100, Token);
            depths.AddRange(page.Messages.Select(m => m.Depth));
            cursor = page.NextCursor;
            pages++;
        }
        while (cursor is not null);
        walk.Stop();
        Assert.Equal(100, pages);
        Assert.Equal(Enumerable.Range(0, BranchLength).Reverse(), depths);

        // Four readers page from random positions while the writer records turns in another chat.
        var other = await store.CreateChatAsync("Concurrent writer", Token);
        var readLatencies = new ConcurrentBag<double>();
        var commitLatencies = new ConcurrentBag<double>();
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(
            async () =>
            {
                Guid? parent = null;
                for (var i = 0; i < 100; i++)
                {
                    var clock = Stopwatch.StartNew();
                    var turn = await store.SendAsync(other.Id, "bench-send-" + i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture), parent, "question " + i, Token);
                    await store.CompleteAsync(turn.Assistant.Id, "answer " + i, MessageStatus.Completed, Token);
                    commitLatencies.Add(clock.Elapsed.TotalMilliseconds / 2);
                    parent = turn.Assistant.Id;
                }
            },
            Token);
        var readers = Enumerable.Range(0, 4).Select(r => Task.Run(
            async () =>
            {
                var random = new Random(r);
                for (var i = 0; i < 250; i++)
                {
                    var depth = random.Next(50, BranchLength);
                    var clock = Stopwatch.StartNew();
                    var page = await store.GetBranchPageAsync(chat.Id, null, new BranchCursor(chat.Id, ids[^1], ids[depth]), 50, Token);
                    readLatencies.Add(clock.Elapsed.TotalMilliseconds);
                    Assert.Equal(50, page.Messages.Length);
                    Assert.Equal(depth - 1, page.Messages[0].Depth);
                    Assert.Equal(depth - 50, page.Messages[^1].Depth);
                }
            },
            Token)).ToArray();
        await Task.WhenAll([writer, .. readers]);

        var reads = readLatencies.ToList();
        var commits = commitLatencies.ToList();
        Assert.Equal(1000, reads.Count);
        Assert.True(Evidence.Percentile(reads, 95) < 250, "p95 page read " + Evidence.Percentile(reads, 95) + " ms");
        Assert.Equal(200, (await store.GetBranchPageAsync(other.Id, null, null, 500, Token)).Messages.Length);

        Evidence.Write("f10-paging.json", new JsonObject
        {
            ["branchMessages"] = BranchLength,
            ["fullWalk"] = new JsonObject { ["pageSize"] = 100, ["pages"] = pages, ["ms"] = Math.Round(walk.Elapsed.TotalMilliseconds, 1) },
            ["concurrent"] = new JsonObject
            {
                ["readers"] = 4,
                ["pageSize"] = 50,
                ["reads"] = reads.Count,
                ["readP50Ms"] = Evidence.Percentile(reads, 50),
                ["readP95Ms"] = Evidence.Percentile(reads, 95),
                ["readP99Ms"] = Evidence.Percentile(reads, 99),
                ["readMaxMs"] = Math.Round(reads.Max(), 2),
                ["writerTurns"] = 100,
                ["commitP50Ms"] = Evidence.Percentile(commits, 50),
                ["commitP95Ms"] = Evidence.Percentile(commits, 95),
                ["synchronous"] = "FULL",
            },
        });
    }

    [Fact]
    public async Task TheWalStaysBoundedWhileReadersAreActive()
    {
        using var directory = new TestDirectory();
        var options = new ChatStoreOptions { DataDirectory = directory.Path, JournalSizeLimitBytes = 1L << 20, CheckpointEveryCommits = 32 };
        await using var store = ChatDatabase.Open(options);
        var chat = await store.CreateChatAsync("WAL", Token);
        var content = new string('w', 4096);
        var peak = 0L;
        using var stop = new CancellationTokenSource();
        var reader = Task.Run(
            async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    await store.GetBranchPageAsync(chat.Id, null, null, 50, CancellationToken.None);
                }
            },
            Token);

        Guid? parent = null;
        for (var i = 0; i < 400; i++)
        {
            var turn = await store.SendAsync(chat.Id, "wal-send-" + i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture), parent, content, Token);
            await store.CompleteAsync(turn.Assistant.Id, content, MessageStatus.Completed, Token);
            parent = turn.Assistant.Id;
            peak = Math.Max(peak, store.Health().WalBytes);
        }

        await stop.CancelAsync();
        await reader;
        var truncate = await store.CheckpointWalAsync(truncate: true, Token);
        var after = store.Health();

        Assert.True(peak < 8L << 20, "WAL peaked at " + peak + " bytes");
        Assert.Equal(0, after.WalBytes);
        Assert.StartsWith("0:", truncate, StringComparison.Ordinal);
        Evidence.Write("f10-wal-bound.json", new JsonObject
        {
            ["commits"] = 800,
            ["bytesPerMessage"] = 4096,
            ["journalSizeLimitBytes"] = options.JournalSizeLimitBytes,
            ["passiveCheckpointEveryCommits"] = options.CheckpointEveryCommits,
            ["peakWalBytes"] = peak,
            ["walBytesAfterTruncateCheckpoint"] = after.WalBytes,
            ["databaseBytes"] = after.DatabaseBytes,
        });
    }

    /// <summary>Bulk-inserts one alternating user/assistant branch of <paramref name="count"/> messages and makes it active.</summary>
    private static Guid[] Seed(string database, Guid chatId, int count)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        using var connection = Sql.Open(database);
        using var transaction = connection.BeginTransaction();
        for (var i = 0; i < count; i++)
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO \"Messages\" VALUES ($id, $chat, $parent, $ordinal, $ordinal, $role, 2, $turn, NULL, $content, $ordinal, $ordinal)";
            insert.Parameters.AddWithValue("$id", Key(ids[i]));
            insert.Parameters.AddWithValue("$chat", Key(chatId));
            insert.Parameters.AddWithValue("$parent", i == 0 ? DBNull.Value : Key(ids[i - 1]));
            insert.Parameters.AddWithValue("$ordinal", i);
            insert.Parameters.AddWithValue("$role", i % 2 == 0 ? 1 : 2);
            insert.Parameters.AddWithValue("$turn", Key(ids[i - (i % 2)]));
            insert.Parameters.AddWithValue("$content", "synthetic message " + i);
            insert.ExecuteNonQuery();
        }

        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE \"Chats\" SET \"ActiveLeafId\" = $leaf, \"NextOrdinal\" = $next, \"Version\" = 1 WHERE \"Id\" = $chat";
            update.Parameters.AddWithValue("$leaf", Key(ids[^1]));
            update.Parameters.AddWithValue("$next", count);
            update.Parameters.AddWithValue("$chat", Key(chatId));
            update.ExecuteNonQuery();
        }

        transaction.Commit();
        return ids;
    }

    private static string Key(Guid id) => id.ToString("D").ToUpperInvariant();
}
