using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forum.Core.Chats;
using Forum.Platform.Storage;

namespace Forum.Platform.Tests;

/// <summary>
/// When the test executable starts with FORUM_F10_CHILD set, it plays a writer that is killed mid-turn instead of
/// running tests: it records two turns (the second still streaming, with one checkpoint), opens a large
/// uncommitted write on a second connection and then terminates itself (TerminateProcess, no cleanup).
/// </summary>
internal static class CrashChild
{
    public const string ScenarioVariable = "FORUM_F10_CHILD";

    public const string DirectoryVariable = "FORUM_F10_DIR";

    public const string FactsFile = "child-facts.json";

    public const int UncommittedMessages = 3000;

    [ModuleInitializer]
    internal static void Run()
    {
        if (Environment.GetEnvironmentVariable(ScenarioVariable) != "kill-mid-turn")
        {
            return;
        }

        var directory = Environment.GetEnvironmentVariable(DirectoryVariable)!;
        var store = ChatDatabase.Open(new ChatStoreOptions { DataDirectory = directory });
        var chat = store.CreateChatAsync("Crash recovery").GetAwaiter().GetResult();
        var first = store.SendAsync(chat.Id, "crash-send-0001", null, "First question").GetAwaiter().GetResult();
        store.CompleteAsync(first.Assistant.Id, "First answer", MessageStatus.Completed).GetAwaiter().GetResult();
        var second = store.SendAsync(chat.Id, "crash-send-0002", first.Assistant.Id, "Second question").GetAwaiter().GetResult();
        store.CheckpointAsync(second.Assistant.Id, "Second answer, checkpointed part").GetAwaiter().GetResult();

        // A large write that never commits: enough pages to spill from the page cache into the WAL.
        var connection = Sql.Open(Path.Join(directory, ChatDatabase.DatabaseFileName));
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "BEGIN IMMEDIATE; INSERT INTO \"Chats\" VALUES ('00000000-0000-0000-0000-00000000DEAD', 'Uncommitted', NULL, 0, 0, 0, 0);";
            command.ExecuteNonQuery();
        }

        var filler = new string('u', 4096);
        for (var i = 0; i < UncommittedMessages; i++)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO \"Messages\" VALUES ($id, '00000000-0000-0000-0000-00000000DEAD', NULL, $ordinal, 0, 1, 2, $id, NULL, $content, 0, 0)";
            insert.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D").ToUpperInvariant());
            insert.Parameters.AddWithValue("$ordinal", i);
            insert.Parameters.AddWithValue("$content", filler);
            insert.ExecuteNonQuery();
        }

        var facts = new JsonObject
        {
            ["chatId"] = chat.Id.ToString("D"),
            ["firstAssistant"] = first.Assistant.Id.ToString("D"),
            ["secondUser"] = second.User.Id.ToString("D"),
            ["secondAssistant"] = second.Assistant.Id.ToString("D"),
            ["walBytesAtKill"] = ChatDatabase.Length(Path.Join(directory, ChatDatabase.DatabaseFileName + "-wal")),
        };
        File.WriteAllText(Path.Join(directory, FactsFile), facts.ToJsonString(JsonSerializerOptions.Default));
        Process.GetCurrentProcess().Kill();
    }
}
