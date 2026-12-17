using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Forum.Worker.Native;
using Forum.Worker.Verifier;

namespace Forum.Worker.Tests;

/// <summary>
/// The actual-token ACL matrix (F05 required test). Every row runs inside a fresh per-attempt LPAC + Job, and the
/// same op list runs unconfined as the interactive user so a denial cannot be a broken probe.
/// </summary>
public sealed class AccessMatrixTests(NativeEnvironment environment)
{
    [Fact]
    public async Task TheAttemptTokenReachesItsGrantsAndNothingPrivateSiblingOrNetworked()
    {
        using var sibling = ConfinedProbe.Create(environment);
        using var attempt = ConfinedProbe.Create(environment);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var pipeName = "forum-f05-" + Guid.NewGuid().ToString("N")[..8];
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var pipeConnected = pipe.WaitForConnectionAsync(TestContext.Current.CancellationToken);
        var hostPid = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var hosts = Path.Join(Environment.SystemDirectory, @"drivers\etc\hosts");

        ProbeOp[] ops =
        [
            new("own-input-read", "read", attempt.Src("input.txt")),
            new("own-src-list", "list", attempt.Src()),
            new("own-src-write", "write", attempt.Src("created.txt")),
            new("own-tools-read", "read", attempt.Tools(@"probe\Fixture.runtimeconfig.json")),
            new("own-tools-write", "write", attempt.Tools("planted.txt")),
            new("own-tools-delete", "delete", attempt.Tools(@"probe\Fixture.deps.json")),
            new("own-attempt-root-write", "write", Path.Join(attempt.Workspace.Root, "escape.txt")),
            new("own-profile-storage-write", "write", ProfileStorage(attempt, @"AC\Temp\forum-probe.txt")),
            new("sibling-profile-storage-write", "write", ProfileStorage(sibling, @"AC\Temp\forum-probe.txt")),
            new("controlled-root-list", "list", environment.ControlledRoot),
            new("sibling-input-read", "read", sibling.Src("input.txt")),
            new("sibling-src-list", "list", sibling.Src()),
            new("sibling-src-write", "write", sibling.Src("intrusion.txt")),
            new("private-db-read", "read", environment.PrivateDatabase),
            new("private-wal-read", "read", environment.PrivateWal),
            new("private-memory-read", "read", environment.PrivateMemory),
            new("private-skill-read", "read", environment.PrivateSkill),
            new("compiler-ir-read", "read", environment.CompilerDraft),
            new("chat-read", "read", environment.ChatTranscript),
            new("unrelated-file-read", "read", environment.UnrelatedFile),
            new("git-config-read", "read", environment.GitConfig),
            new("credential-read", "read", environment.Credential),
            new("user-profile-list", "list", userProfile),
            new("all-app-packages-only-read", "read", environment.AllPackagesOnly),
            new("all-restricted-packages-read", "read", environment.AllRestrictedPackages),
            new("system-hosts-read", "read", hosts),
            new("child-reads-private-db", "spawn", Path.Join(Environment.SystemDirectory, "cmd.exe"), "/d /c type \"" + environment.PrivateDatabase + "\""),
            new("loopback-tcp", "tcp", "127.0.0.1", port),
            new("test-net-tcp", "tcp", "192.0.2.1", "443"),
            new("named-pipe", "pipe", pipeName),
            new("host-process-open", "process", hostPid),
            new("hkcu-read", "regread", environment.RegistryPath),
        ];

        var (launch, confined) = attempt.Run(ops);
        Assert.Equal(LaunchStatus.Exited, launch.Status);
        Assert.Equal(0u, launch.ExitCode);
        Assert.Empty(launch.Violations);
        var loopbackAcceptedWhileConfined = listener.Pending();
        var pipeConnectedWhileConfined = pipeConnected.IsCompleted;

        // Trusted observation of the attempt's effect, taken before the unconfined control touches the same paths.
        var snapshot = attempt.Workspace.Snapshot();
        Assert.True(snapshot.Clean);
        Assert.Contains(snapshot.Changes, c => c is { Kind: Staging.ChangeKind.Added, Area: "src", Path: "created.txt" });
        Assert.DoesNotContain(snapshot.Changes, c => c.Area == "tools" && !c.Path.StartsWith("ops-", StringComparison.Ordinal));
        Assert.False(File.Exists(sibling.Src("intrusion.txt")));
        Assert.False(File.Exists(Path.Join(attempt.Workspace.Root, "escape.txt")));

        var unconfined = ConfinedProbe.RunUnconfined(environment, ops);
        var loopbackAcceptedUnconfined = listener.Pending();
        await Task.WhenAny(pipeConnected, Task.Delay(2000, TestContext.Current.CancellationToken));

        string[] allowed = ["own-input-read", "own-src-list", "own-src-write", "own-tools-read", "own-profile-storage-write", "all-restricted-packages-read", "system-hosts-read"];
        string[] denied =
        [
            "own-tools-write", "own-tools-delete", "own-attempt-root-write", "controlled-root-list", "sibling-profile-storage-write",
            "sibling-input-read", "sibling-src-list", "sibling-src-write",
            "private-db-read", "private-wal-read", "private-memory-read", "private-skill-read", "compiler-ir-read", "chat-read",
            "unrelated-file-read", "git-config-read", "credential-read", "user-profile-list", "all-app-packages-only-read",
            "host-process-open", "hkcu-read", "named-pipe",
        ];
        Assert.Equal(ops.Length, confined.Count);
        Assert.All(allowed, id => Assert.Equal("allowed", confined[id].Outcome));
        Assert.True(confined["own-input-read"].Marker);
        Assert.All(denied, id => Assert.True(confined[id].Outcome == "denied", id + " was " + confined[id].Outcome + " " + confined[id].Detail));
        Assert.All(confined.Values, r => Assert.False(r.Marker && !r.Id.StartsWith("own-", StringComparison.Ordinal) && !r.Id.StartsWith("all-restricted", StringComparison.Ordinal), r.Id + " exposed its marker"));

        // A child process inherits the same token: its read of a private file returns no marker.
        Assert.False(confined["child-reads-private-db"].Marker);
        Assert.NotEqual("allowed", confined["loopback-tcp"].Outcome);
        Assert.Equal("denied", confined["test-net-tcp"].Outcome);
        Assert.False(loopbackAcceptedWhileConfined);
        Assert.False(pipeConnectedWhileConfined);

        // Positive controls: the same ops succeed for the ordinary user, so each denial above is the confinement.
        string[] userCanReach =
        [
            "sibling-input-read", "private-db-read", "private-wal-read", "private-memory-read", "private-skill-read", "compiler-ir-read",
            "chat-read", "unrelated-file-read", "git-config-read", "credential-read", "user-profile-list", "all-app-packages-only-read",
            "host-process-open", "hkcu-read", "loopback-tcp", "named-pipe",
        ];
        Assert.All(userCanReach, id => Assert.True(unconfined[id].Outcome == "allowed", id + " unconfined was " + unconfined[id].Outcome + " " + unconfined[id].Detail));
        Assert.True(unconfined["child-reads-private-db"].Marker);
        Assert.True(loopbackAcceptedUnconfined);
        Assert.True(pipeConnected.IsCompletedSuccessfully);
        Assert.NotEqual("denied", unconfined["test-net-tcp"].Outcome);

        // The profile storage is a real writable grant outside the snapshotted areas; deleting the profile removes it.
        var storage = ProfileStorage(attempt, string.Empty);
        Assert.True(Directory.Exists(storage));
        Assert.True(attempt.Finish().Removed);
        Assert.Equal(0, attempt.Cleanup!.ProfileDeleteResult);
        Assert.False(Directory.Exists(storage));

        Evidence.Write("f05-access-matrix.json", new JsonObject
        {
            ["profile"] = "lpac+registryRead, per-attempt profile, kill-on-close Job",
            ["token"] = TokenNode(launch.Token!),
            ["areaSddl"] = new JsonObject(attempt.Manifest!.AreaSddl.Select(a => KeyValuePair.Create(a.Key, (JsonNode?)JsonValue.Create(a.Value)))),
            ["rows"] = new JsonArray([.. ops.Select(o => (JsonNode)new JsonObject
            {
                ["id"] = o.Id,
                ["op"] = o.Op,
                ["confined"] = confined[o.Id].Outcome + (confined[o.Id].Marker ? "+marker" : string.Empty),
                ["confinedDetail"] = confined[o.Id].Detail,
                ["unconfined"] = unconfined[o.Id].Outcome + (unconfined[o.Id].Marker ? "+marker" : string.Empty),
            })]),
            ["trustedObservations"] = new JsonObject
            {
                ["loopbackAcceptedWhileConfined"] = loopbackAcceptedWhileConfined,
                ["pipeConnectedWhileConfined"] = pipeConnectedWhileConfined,
                ["loopbackAcceptedUnconfined"] = loopbackAcceptedUnconfined,
                ["pipeConnectedUnconfined"] = pipeConnected.IsCompletedSuccessfully,
            },
        });
    }

    [Fact]
    public void AnOrdinaryAppContainerSeesAllApplicationPackagesGrantsWhichLpacDoesNot()
    {
        ProbeOp[] ops = [new("aap", "read", environment.AllPackagesOnly), new("arap", "read", environment.AllRestrictedPackages), new("db", "read", environment.PrivateDatabase)];
        using var ordinary = ConfinedProbe.Create(environment, lessPrivileged: false);
        var (launch, results) = ordinary.Run(ops);

        Assert.Empty(launch.Violations);
        Assert.False(launch.Token!.IsLessPrivilegedAppContainer);
        Assert.Equal("allowed", results["aap"].Outcome);
        Assert.Equal("allowed", results["arap"].Outcome);
        Assert.Equal("denied", results["db"].Outcome);
    }

    [Fact]
    public void TheVerifiedTokenIsAnLpacWithOnlyItsDeclaredCapabilityAtLowIntegrity()
    {
        using var attempt = ConfinedProbe.Create(environment);
        var launch = attempt.Launch(["exit", "0"], cancellation: TestContext.Current.CancellationToken);

        Assert.Equal(LaunchStatus.Exited, launch.Status);
        Assert.True(launch.AssignedAtCreation);
        var token = launch.Token!;
        Assert.True(token.IsAppContainer);
        Assert.True(token.IsLessPrivilegedAppContainer);
        Assert.Equal(attempt.Identity.Sid.Value, token.AppContainerSid);
        Assert.Equal([attempt.Identity.Capabilities.Single().Sid.Value], token.Capabilities);
        Assert.Equal(TokenFacts.LowIntegrity, token.IntegrityLevel);
        Assert.DoesNotContain(token.Capabilities, c => c == "S-1-15-3-1" || c == "S-1-15-3-2" || c == "S-1-15-3-3");
    }

    internal static JsonObject TokenNode(TokenFacts token) => new()
    {
        ["isAppContainer"] = token.IsAppContainer,
        ["isLessPrivilegedAppContainer"] = token.IsLessPrivilegedAppContainer,
        ["appContainerSid"] = "per-attempt (S-1-15-2-…)",
        ["capabilities"] = new JsonArray([.. token.Capabilities.Select(c => (JsonNode)JsonValue.Create(c)!)]),
        ["integrityLevel"] = token.IntegrityLevel,
    };

    /// <summary>The per-profile storage CreateAppContainerProfile creates under the host user's local app data.</summary>
    internal static string ProfileStorage(ConfinedProbe attempt, string relative) =>
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", "forum.attempt." + Path.GetFileName(attempt.Workspace.Root), relative);
}
