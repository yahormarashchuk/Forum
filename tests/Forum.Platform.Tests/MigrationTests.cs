using System.Reflection;
using System.Text.Json.Nodes;
using Forum.Core.Chats;
using Forum.Platform.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Forum.Platform.Tests;

public sealed class MigrationTests
{
    /// <summary>The first released schema, with synthetic history, as shipped by this change (upgrade fixture).</summary>
    internal static readonly string SchemaV1Fixture = Path.Join(AppContext.BaseDirectory, "Fixtures", "schema-v1", ChatDatabase.DatabaseFileName);

    internal const string InitialMigration = "20261217142904_InitialChatHistory";

    /// <summary>F11: the primary profile registry and capability cache.</summary>
    internal const string ProfilesMigration = "20261217171403_AddPrimaryProfiles";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AFreshDatabaseAppliesEveryMigrationInWalModeWithoutABackup()
    {
        using var directory = new TestDirectory();
        await using (var store = ChatDatabase.Open(directory.Options()))
        {
            Assert.Equal(StoreMode.ReadWrite, store.Mode);
            Assert.Equal([InitialMigration, ProfilesMigration], store.AppliedMigrations);
            Assert.Null(store.BackupPath);
            Assert.Equal(0, store.RecoveredPartialMessages);
        }

        Assert.Equal("wal", Sql.Scalar(directory.Database, "PRAGMA journal_mode"));
        Assert.Equal("ok", Sql.Scalar(directory.Database, "PRAGMA integrity_check"));
        Assert.False(Directory.Exists(Path.Join(directory.Path, ChatDatabase.BackupDirectoryName)));
    }

    [Fact]
    public async Task TheV1FixtureUpgradesToTheProfileRegistryWithABackupAndItsHistoryIntact()
    {
        // The real released upgrade path: v1 (F10) to the F11 registry.
        using var directory = Fixture();
        await using var store = ChatDatabase.Open(directory.Options());
        Assert.Equal([InitialMigration, ProfilesMigration], store.AppliedMigrations);
        Assert.NotNull(store.BackupPath);
        Assert.Equal("0", Sql.Scalar(store.BackupPath!, "SELECT count(*) FROM sqlite_master WHERE name = 'PrimaryProfiles'"));
        Assert.Equal("1", Sql.Scalar(directory.Database, "SELECT count(*) FROM sqlite_master WHERE name = 'PrimaryProfiles'"));
        await AssertFixtureHistory(store);
        Assert.Empty(await store.ListProfilesAsync(Token));
    }

    [Fact]
    public async Task AnUpgradeBacksUpOnlineAppliesTheNewMigrationAndKeepsHistory()
    {
        using var directory = Fixture();
        var markerDuringUpgrade = false;
        await using (var store = ChatDatabase.Open(WithV2(directory.Options(), afterMigrate: () => markerDuringUpgrade = File.Exists(Path.Join(directory.Path, ChatDatabase.RecoveryMarkerFileName)))))
        {
            Assert.Equal(StoreMode.ReadWrite, store.Mode);
            Assert.Equal([InitialMigration, ProfilesMigration, TestAddsMessageTags.Id], store.AppliedMigrations);
            Assert.NotNull(store.BackupPath);
            await AssertFixtureHistory(store);
            var chat = await store.CreateChatAsync("After upgrade", Token);
            Assert.False((await store.SendAsync(chat.Id, "after-upgrade-1", null, "hello", Token)).Duplicate);

            var manifest = JsonNode.Parse(await File.ReadAllTextAsync(store.BackupPath + ".manifest.json", Token))!;
            Assert.Equal(ChatDatabase.BackupFormat, (string?)manifest["format"]);
            Assert.Equal(InitialMigration, (string?)manifest["schema"]);
            Assert.Equal(ChatDatabase.FileDigest(store.BackupPath!), (string?)manifest["sha256"]);
            Assert.Equal("delete", Sql.Scalar(store.BackupPath!, "PRAGMA journal_mode"));
            Assert.Equal("0", Sql.Scalar(store.BackupPath!, "SELECT count(*) FROM pragma_table_info('Messages') WHERE name = 'Tags'"));
        }

        Assert.Equal("1", Sql.Scalar(directory.Database, "SELECT count(*) FROM pragma_table_info('Messages') WHERE name = 'Tags'"));
        Assert.Equal("ok", Sql.Scalar(directory.Database, "PRAGMA integrity_check"));
        // The marker guarded the unverified window and was cleared once the upgrade checked out.
        Assert.True(markerDuringUpgrade);
        Assert.False(File.Exists(Path.Join(directory.Path, ChatDatabase.RecoveryMarkerFileName)));
    }

    [Fact]
    public void AnUnreadableRecoveryMarkerFailsClosed()
    {
        using var directory = Fixture();
        File.WriteAllText(Path.Join(directory.Path, ChatDatabase.RecoveryMarkerFileName), "{\"reason\":");
        Assert.Equal("RECOVERY_MARKER_INVALID", Assert.Throws<ChatStoreException>(() => ChatDatabase.Open(WithV2(directory.Options()))).Code);
        Assert.Equal(InitialMigration, Sql.Scalar(directory.Database, "SELECT group_concat(MigrationId) FROM __EFMigrationsHistory"));
    }

    [Fact]
    public async Task AFailedUpgradeEntersReadOnlyRecoveryOnTheBackupAndRestoreRollsBack()
    {
        using var directory = Fixture();
        var failing = WithV2(directory.Options(), afterMigrate: () => throw new InvalidOperationException("fault injected after migrate"));
        string backup;
        await using (var store = ChatDatabase.Open(failing))
        {
            Assert.Equal(StoreMode.ReadOnlyRecovery, store.Mode);
            Assert.Equal("UPGRADE_FAILED:InvalidOperationException", store.RecoveryReason);
            backup = store.BackupPath!;
            Assert.Equal(backup, store.DatabasePath);

            // Reads come from the retained backup; writes are refused.
            await AssertFixtureHistory(store);
            Assert.Equal("STORE_READ_ONLY", (await Assert.ThrowsAsync<ChatStoreException>(() => store.CreateChatAsync("x", Token))).Code);
        }

        // The failure is remembered: a later open, even one whose upgrade would now succeed, stays read-only on the
        // backup instead of writing to the database that failed its checks.
        Assert.True(File.Exists(Path.Join(directory.Path, ChatDatabase.RecoveryMarkerFileName)));
        await using (var again = ChatDatabase.Open(WithV2(directory.Options())))
        {
            Assert.Equal(StoreMode.ReadOnlyRecovery, again.Mode);
            Assert.Equal("UPGRADE_FAILED:InvalidOperationException", again.RecoveryReason);
            Assert.Equal(backup, again.DatabasePath);
            await AssertFixtureHistory(again);
        }

        // Recovery reads never modify the backup (read-only open: no checkpoint, no WAL).
        Assert.False(File.Exists(backup + "-wal"));

        // Rollback: the backup replaces the half-upgraded database, byte for byte, and clears the marker.
        ChatDatabase.RestoreBackup(directory.Options(), backup);
        Assert.False(File.Exists(Path.Join(directory.Path, ChatDatabase.RecoveryMarkerFileName)));
        Assert.False(File.Exists(directory.Database + ".restore"));
        Assert.False(File.Exists(directory.Database + "-wal"));
        Assert.Equal(ChatDatabase.FileDigest(backup), ChatDatabase.FileDigest(directory.Database));
        Assert.Equal("0", Sql.Scalar(directory.Database, "SELECT count(*) FROM pragma_table_info('Messages') WHERE name = 'Tags'"));
        Assert.Equal(InitialMigration, Sql.Scalar(directory.Database, "SELECT group_concat(MigrationId) FROM __EFMigrationsHistory"));

        // A tampered backup is refused.
        await File.AppendAllTextAsync(backup, "x", Token);
        Assert.Equal("BACKUP_DIGEST_MISMATCH", Assert.Throws<ChatStoreException>(() => ChatDatabase.RestoreBackup(directory.Options(), backup)).Code);

        // The upgrade then succeeds when nothing fails.
        await using var retried = ChatDatabase.Open(WithV2(directory.Options()));
        Assert.Equal(StoreMode.ReadWrite, retried.Mode);
        await AssertFixtureHistory(retried);
    }

    [Fact]
    public async Task EfDownMigrationsRollTheSchemaBackOnRealSqlite()
    {
        using var directory = Fixture();
        await using (var store = ChatDatabase.Open(WithV2(directory.Options())))
        {
            Assert.Equal(StoreMode.ReadWrite, store.Mode);
        }

        var options = SqliteSetup.Options(Storage.SqliteSetup.ConnectionString(directory.Database, readOnly: false), 16L << 20, queryOnly: false, WithV2(directory.Options()).ConfigureEf);
        await using (var context = new ForumDbContext(options))
        {
            await context.GetService<IMigrator>().MigrateAsync(InitialMigration, Token);
            Assert.Equal([InitialMigration], await context.Database.GetAppliedMigrationsAsync(Token));
        }

        Assert.Equal("0", Sql.Scalar(directory.Database, "SELECT count(*) FROM pragma_table_info('Messages') WHERE name = 'Tags'"));
        Assert.Equal("ok", Sql.Scalar(directory.Database, "PRAGMA integrity_check"));
        await using var reopened = ChatDatabase.Open(directory.Options());
        await AssertFixtureHistory(reopened);
    }

    [Fact]
    public async Task AnInterruptedUpgradeHoldingTheMigrationLockIsNotForced()
    {
        using var directory = Fixture();
        Sql.Execute(directory.Database, "CREATE TABLE IF NOT EXISTS \"__EFMigrationsLock\" (\"Id\" INTEGER NOT NULL CONSTRAINT \"PK___EFMigrationsLock\" PRIMARY KEY, \"Timestamp\" TEXT NOT NULL); INSERT INTO \"__EFMigrationsLock\" VALUES (1, '2026-12-17 10:00:00');");

        await using (var store = ChatDatabase.Open(WithV2(directory.Options())))
        {
            Assert.Equal(StoreMode.ReadOnlyRecovery, store.Mode);
            Assert.Equal("MIGRATION_LOCK_HELD", store.RecoveryReason);
            await AssertFixtureHistory(store);
        }

        Assert.Equal("1", Sql.Scalar(directory.Database, "SELECT count(*) FROM \"__EFMigrationsLock\""));
        Assert.Equal("0", Sql.Scalar(directory.Database, "SELECT count(*) FROM pragma_table_info('Messages') WHERE name = 'Tags'"));
    }

    [Fact]
    public async Task AFirstMigrationInterruptedWhileHoldingTheLockIsNotWaitedOn()
    {
        // EF creates its lock table outside the migration transaction: a kill during the very first migration
        // leaves a lock row and no applied migration. Opening must neither hang nor delete it.
        using var directory = new TestDirectory();
        PrivateDirectory.Ensure(directory.Path);
        Sql.Execute(directory.Database, "CREATE TABLE \"__EFMigrationsLock\" (\"Id\" INTEGER NOT NULL CONSTRAINT \"PK___EFMigrationsLock\" PRIMARY KEY, \"Timestamp\" TEXT NOT NULL); INSERT INTO \"__EFMigrationsLock\" VALUES (1, '2026-12-17 10:00:00');", create: true);
        var open = Task.Run(() => ChatDatabase.Open(directory.Options()), Token);
        Assert.True(await Task.WhenAny(open, Task.Delay(TimeSpan.FromSeconds(30), Token)) == open, "open waited on the stale lock");
        await using var store = await open;
        Assert.Equal(StoreMode.ReadOnlyRecovery, store.Mode);
        Assert.Equal("MIGRATION_LOCK_HELD", store.RecoveryReason);
        Assert.Empty(store.AppliedMigrations);
        Assert.Equal("1", Sql.Scalar(directory.Database, "SELECT count(*) FROM \"__EFMigrationsLock\""));
    }

    [Fact]
    public async Task ADatabaseFromANewerForumIsReadOnly()
    {
        using var directory = Fixture();
        Sql.Execute(directory.Database, "INSERT INTO \"__EFMigrationsHistory\" VALUES ('29991231235959_FromTheFuture', '99.0.0');");

        await using var store = ChatDatabase.Open(directory.Options());
        Assert.Equal(StoreMode.ReadOnlyRecovery, store.Mode);
        Assert.Equal("SCHEMA_NEWER", store.RecoveryReason);
        Assert.Null(store.BackupPath);
        await AssertFixtureHistory(store);
        Assert.Equal("STORE_READ_ONLY", (await Assert.ThrowsAsync<ChatStoreException>(() => store.CreateChatAsync("x", Token))).Code);
    }

    /// <summary>
    /// Regenerates the committed v1 fixture. Runs only when FORUM_F10_WRITE_FIXTURE names the output directory, so
    /// the fixture stays the schema that actually shipped.
    /// </summary>
    [Fact]
    public async Task WriteSchemaV1Fixture()
    {
        var output = Environment.GetEnvironmentVariable("FORUM_F10_WRITE_FIXTURE");
        Assert.SkipWhen(string.IsNullOrEmpty(output), "Set FORUM_F10_WRITE_FIXTURE to regenerate the v1 fixture.");
        using var directory = new TestDirectory();
        await using (var store = ChatDatabase.Open(directory.Options(new SteppingTime())))
        {
            var chat = await store.CreateChatAsync("Fixture chat", Token);
            var first = await store.SendAsync(chat.Id, "fixture-0001", null, "Synthetic question one", Token);
            await store.CompleteAsync(first.Assistant.Id, "Synthetic answer one", MessageStatus.Completed, Token);
            var second = await store.SendAsync(chat.Id, "fixture-0002", first.Assistant.Id, "Synthetic question two", Token);
            await store.CompleteAsync(second.Assistant.Id, "Synthetic answer two", MessageStatus.Completed, Token);
            var edit = await store.EditAsync(chat.Id, "fixture-0003", second.User.Id, "Synthetic question two, revised", Token);
            await store.CompleteAsync(edit.Assistant.Id, "Synthetic answer to the revision", MessageStatus.Cancelled, Token);
            await store.CreateChatAsync("Empty fixture chat", Token);
        }

        Sql.Execute(directory.Database, "PRAGMA journal_mode=DELETE; VACUUM;");
        Directory.CreateDirectory(output!);
        File.Copy(directory.Database, Path.Join(output, ChatDatabase.DatabaseFileName), overwrite: true);
    }

    internal static TestDirectory Fixture()
    {
        var directory = new TestDirectory();
        Directory.CreateDirectory(directory.Path);
        File.Copy(SchemaV1Fixture, directory.Database);
        return directory;
    }

    internal static async Task AssertFixtureHistory(IChatStore store)
    {
        var page = await store.ListChatsAsync(null, 10, Token);
        Assert.Equal(["Empty fixture chat", "Fixture chat"], page.Chats.Select(c => c.Title));
        var chat = page.Chats[1];
        var active = await store.GetBranchPageAsync(chat.Id, null, null, 10, Token);
        Assert.Equal(
            ["Synthetic answer to the revision", "Synthetic question two, revised", "Synthetic answer one", "Synthetic question one"],
            active.Messages.Select(m => m.Content));
        Assert.Equal(MessageStatus.Cancelled, active.Messages[0].Status);
        var revised = active.Messages[1];
        Assert.NotNull(revised.RevisionOf);
        var older = (await store.GetSiblingsAsync(revised.Id, Token))[0];
        Assert.Equal("Synthetic question two", older.Content);
    }

    internal static ChatStoreOptions WithV2(ChatStoreOptions options, Action? afterMigrate = null) => new()
    {
        DataDirectory = options.DataDirectory,
        Time = options.Time,
        ConfigureEf = builder => builder.ReplaceService<IMigrationsAssembly, ExtendedMigrationsAssembly>(),
        AfterMigrate = afterMigrate,
    };
}

/// <summary>A later schema used only to exercise the upgrade path: one nullable column on Messages.</summary>
[DbContext(typeof(ForumDbContext))]
[Migration(Id)]
internal sealed class TestAddsMessageTags : Migration
{
    public const string Id = "29991231000000_TestAddsMessageTags";

    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(name: "Tags", table: "Messages", type: "TEXT", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "Tags", table: "Messages");
}

#pragma warning disable EF1001 // Test-only: extends EF's migrations assembly with one synthetic later migration.
internal sealed class ExtendedMigrationsAssembly(
    Microsoft.EntityFrameworkCore.Infrastructure.ICurrentDbContext currentContext,
    Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptions options,
    IMigrationsIdGenerator idGenerator,
    Microsoft.EntityFrameworkCore.Diagnostics.IDiagnosticsLogger<DbLoggerCategory.Migrations> logger)
    : Microsoft.EntityFrameworkCore.Migrations.Internal.MigrationsAssembly(currentContext, options, idGenerator, logger)
{
    public override IReadOnlyDictionary<string, TypeInfo> Migrations =>
        new SortedList<string, TypeInfo>(base.Migrations.ToDictionary(), StringComparer.Ordinal) { [TestAddsMessageTags.Id] = typeof(TestAddsMessageTags).GetTypeInfo() };
}
#pragma warning restore EF1001
