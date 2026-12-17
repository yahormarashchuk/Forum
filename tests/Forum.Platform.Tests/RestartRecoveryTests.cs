using System.Diagnostics;
using System.Text.Json.Nodes;
using Forum.Core.Chats;
using Forum.Platform.Storage;

namespace Forum.Platform.Tests;

public sealed class RestartRecoveryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AWriterKilledMidTurnRestartsOnItsActiveBranchWithThePartialTurnAndNoUncommittedRows()
    {
        using var directory = new TestDirectory();
        var start = new ProcessStartInfo(Path.Join(AppContext.BaseDirectory, "Forum.Platform.Tests.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment[CrashChild.ScenarioVariable] = "kill-mid-turn";
        start.Environment[CrashChild.DirectoryVariable] = directory.Path;
        using (var child = Process.Start(start)!)
        {
            var output = child.StandardOutput.ReadToEndAsync(Token);
            var error = child.StandardError.ReadToEndAsync(Token);
            Assert.True(child.WaitForExit(TimeSpan.FromMinutes(2)), "child did not exit");
            Assert.True(File.Exists(Path.Join(directory.Path, CrashChild.FactsFile)), "child never reached the kill point: " + await output + await error);
            Assert.NotEqual(0, child.ExitCode);
        }

        var facts = JsonNode.Parse(await File.ReadAllTextAsync(Path.Join(directory.Path, CrashChild.FactsFile), Token))!;
        var chatId = Guid.Parse((string)facts["chatId"]!);
        var secondAssistant = Guid.Parse((string)facts["secondAssistant"]!);
        var walAtKill = (long)facts["walBytesAtKill"]!;
        Assert.True(File.Exists(directory.Database + "-wal"), "the kill left no WAL to recover");

        var clock = Stopwatch.StartNew();
        await using var store = ChatDatabase.Open(directory.Options());
        var openMs = clock.Elapsed.TotalMilliseconds;

        // The streaming reply is recovered as partial with its last checkpoint; the branch is the active one.
        Assert.Equal(StoreMode.ReadWrite, store.Mode);
        Assert.Equal(1, store.RecoveredPartialMessages);
        var chat = (await store.GetChatAsync(chatId, Token))!;
        Assert.Equal(secondAssistant, chat.ActiveLeafId);
        var page = await store.GetBranchPageAsync(chatId, null, null, 10, Token);
        Assert.Equal(["Second answer, checkpointed part", "Second question", "First answer", "First question"], page.Messages.Select(m => m.Content));
        Assert.Equal([MessageStatus.Partial, MessageStatus.Completed, MessageStatus.Completed, MessageStatus.Completed], page.Messages.Select(m => m.Status));

        // The uncommitted write is gone and the file is consistent.
        Assert.Null(await store.GetChatAsync(Guid.Parse("00000000-0000-0000-0000-00000000DEAD"), Token));
        Assert.Equal("ok", Sql.Scalar(directory.Database, "PRAGMA integrity_check"));
        Assert.Equal("0", Sql.Scalar(directory.Database, "SELECT count(*) FROM \"Messages\" WHERE \"Status\" = 1"));

        // A client retrying the interrupted send gets the recorded turn, not a second one; the partial reply can
        // then be regenerated beside itself.
        var retry = await store.SendAsync(chatId, "crash-send-0002", Guid.Parse((string)facts["firstAssistant"]!), "Second question", Token);
        Assert.True(retry.Duplicate);
        Assert.Equal(secondAssistant, retry.Assistant.Id);
        Assert.Equal(MessageStatus.Partial, retry.Assistant.Status);
        var regenerated = await store.RegenerateAsync(chatId, "crash-send-0003", secondAssistant, Token);
        Assert.Equal(secondAssistant, regenerated.Assistant.RevisionOf);

        Evidence.Write("f10-restart-recovery.json", new JsonObject
        {
            ["case"] = "writer process killed (TerminateProcess) after a checkpointed streaming reply and during an uncommitted " + CrashChild.UncommittedMessages + "-row write",
            ["walBytesAtKill"] = walAtKill,
            ["reopenMs"] = Math.Round(openMs, 1),
            ["recoveredPartialMessages"] = store.RecoveredPartialMessages,
            ["activeBranch"] = new JsonArray([.. page.Messages.Select(m => (JsonNode)JsonValue.Create(m.Role + ":" + m.Status)!)]),
            ["uncommittedRowsVisible"] = 0,
            ["integrityCheck"] = "ok",
            ["duplicateSendReturnedRecordedTurn"] = retry.Duplicate,
        });
    }
}
