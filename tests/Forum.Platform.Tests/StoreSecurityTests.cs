using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Forum.Core.Chats;
using Forum.Platform.Storage;

namespace Forum.Platform.Tests;

public sealed class StoreSecurityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheLoadedNativeSqliteHasFts5AndTheWalResetFix()
    {
        using var directory = new TestDirectory();
        await using var store = ChatDatabase.Open(directory.Options());
        Assert.True(store.Native.Fts5);
        Assert.True(store.Native.ThreadSafe);
        Assert.True(store.Native.WalResetFixed);
        Assert.Equal("3.54.0", store.Native.Version);

        Evidence.Write("f10-native-sqlite.json", new JsonObject
        {
            ["version"] = store.Native.Version,
            ["sourceId"] = store.Native.SourceId,
            ["fts5"] = store.Native.Fts5,
            ["threadSafe"] = store.Native.ThreadSafe,
            ["walResetFixed"] = store.Native.WalResetFixed,
            ["package"] = "SQLitePCLRaw.lib.e_sqlite3 " + typeof(SQLitePCL.raw).Assembly.GetName().Version,
        });
    }

    [Theory]
    [InlineData("3.51.2", false)]
    [InlineData("3.51.3", true)]
    [InlineData("3.52.0", true)]
    [InlineData("3.54.0", true)]
    [InlineData("3.50.6", false)]
    [InlineData("3.50.7", true)]
    [InlineData("3.44.5", false)]
    [InlineData("3.44.6", true)]
    [InlineData("3.45.0", false)]
    [InlineData("4.0.0", true)]
    [InlineData("garbage", false)]
    public void TheWalResetFixIsRequired(string version, bool fixedVersion) =>
        Assert.Equal(fixedVersion, NativeSqlite.WalResetFixed(version));

    [Fact]
    public async Task TheDatabaseWalShmAndBackupsCarryOnlyTheOwnerAndSystem()
    {
        using var directory = MigrationTests.Fixture();

        // Start from a directory anyone could read; opening tightens it and its existing children.
        var loose = new DirectoryInfo(directory.Path).GetAccessControl();
        loose.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(directory.Path).SetAccessControl(loose);
        Assert.Contains(Identities(directory.Database), s => s == new SecurityIdentifier(WellKnownSidType.WorldSid, null));

        // A child with its own explicit, protected DACL (Everyone:Read) is reset to inherit only the private DACL.
        var explicitAcl = new FileSecurity();
        explicitAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        explicitAcl.AddAccessRule(new FileSystemAccessRule(PrivateDirectory.CurrentUser(), FileSystemRights.FullControl, AccessControlType.Allow));
        explicitAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, AccessControlType.Allow));
        new FileInfo(directory.Database).SetAccessControl(explicitAcl);
        Assert.True(new FileInfo(directory.Database).GetAccessControl().AreAccessRulesProtected);

        await using var store = ChatDatabase.Open(MigrationTests.WithV2(directory.Options()));
        var chat = await store.CreateChatAsync("ACL", Token);
        await store.SendAsync(chat.Id, "acl-send-001", null, "private text", Token);

        var allowed = new[] { PrivateDirectory.CurrentUser(), new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) };
        Assert.False(new FileInfo(directory.Database).GetAccessControl().AreAccessRulesProtected);
        var rootSecurity = new DirectoryInfo(directory.Path).GetAccessControl();
        Assert.True(rootSecurity.AreAccessRulesProtected);
        string[] paths =
        [
            directory.Path,
            directory.Database,
            directory.Database + "-wal",
            directory.Database + "-shm",
            Path.Join(directory.Path, ChatDatabase.BackupDirectoryName),
            store.BackupPath!,
            store.BackupPath + ".manifest.json",
            Path.Join(directory.Path, ChatDatabase.LockFileName),
        ];
        var observed = new JsonObject();
        foreach (var path in paths)
        {
            Assert.True(File.Exists(path) || Directory.Exists(path), path);
            var identities = Identities(path);
            Assert.All(identities, s => Assert.True(allowed.Contains(s), path + " grants " + s.Value));
            observed[Path.GetRelativePath(directory.Path, path).Replace('\\', '/')] = new JsonArray([.. identities.Select(s => (JsonNode)JsonValue.Create(s == allowed[0] ? "OWNER" : s.Value)!)]);
        }

        Evidence.Write("f10-private-acl.json", new JsonObject { ["rootProtected"] = true, ["aces"] = observed });
    }

    [Fact]
    public async Task OneWriterInstancePerDataDirectory()
    {
        using var directory = new TestDirectory();
        await using var store = ChatDatabase.Open(directory.Options());
        Assert.Equal("STORE_IN_USE", Assert.Throws<ChatStoreException>(() => ChatDatabase.Open(directory.Options())).Code);
    }

    [Fact]
    public void NetworkAndRelativeAndLinkedDataDirectoriesAreRefused()
    {
        Assert.Equal("DATA_DIRECTORY_NOT_LOCAL", Assert.Throws<ChatStoreException>(() => ChatDatabase.Open(new ChatStoreOptions { DataDirectory = @"\\server\share\forum" })).Code);
        Assert.Equal("DATA_DIRECTORY_NOT_LOCAL", Assert.Throws<ChatStoreException>(() => ChatDatabase.Open(new ChatStoreOptions { DataDirectory = "relative\\forum" })).Code);

        using var target = new TestDirectory();
        Directory.CreateDirectory(target.Path);
        using var link = new TestDirectory();
        using (var mklink = Process.Start(new ProcessStartInfo(Path.Join(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", "mklink", "/J", link.Path, target.Path]) { UseShellExecute = false, RedirectStandardOutput = true })!)
        {
            mklink.WaitForExit();
            Assert.Equal(0, mklink.ExitCode);
        }

        try
        {
            Assert.Equal("DATA_DIRECTORY_REPARSE_POINT", Assert.Throws<ChatStoreException>(() => ChatDatabase.Open(new ChatStoreOptions { DataDirectory = link.Path })).Code);
        }
        finally
        {
            Directory.Delete(link.Path);
        }
    }

    private static IReadOnlyList<SecurityIdentifier> Identities(string path)
    {
        FileSystemSecurity security = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        return [.. security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Select(r => (SecurityIdentifier)r.IdentityReference).Distinct()];
    }
}
