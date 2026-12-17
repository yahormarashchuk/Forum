using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Forum.Worker.Native;
using Forum.Worker.Staging;

namespace Forum.Worker.Tests;

/// <summary>Job ownership, child exit/crash, cancel, timeout, output bounds, stragglers, links and cleanup.</summary>
public sealed class LifecycleTests(NativeEnvironment environment)
{
    [Fact]
    public void AChildExitCodeIsReportedAndTheJobIsEmpty()
    {
        using var attempt = ConfinedProbe.Create(environment);
        var launch = attempt.Launch(["exit", "7"], cancellation: TestContext.Current.CancellationToken);

        Assert.Equal(LaunchStatus.Exited, launch.Status);
        Assert.Equal(7u, launch.ExitCode);
        Assert.Equal(0u, launch.RemainingAfterTeardown);
        Assert.True(attempt.Finish().Removed);
    }

    [Fact]
    public void AnUnhandledCrashEndsPromptlyWithANonZeroCode()
    {
        using var attempt = ConfinedProbe.Create(environment);
        var launch = attempt.Launch(["crash"], timeout: TimeSpan.FromSeconds(30), cancellation: TestContext.Current.CancellationToken);

        Assert.Equal(LaunchStatus.Exited, launch.Status);
        Assert.NotEqual(0u, launch.ExitCode);
        Assert.Contains("synthetic unhandled exception", Encoding.UTF8.GetString(launch.Stderr), StringComparison.Ordinal);
        Assert.Equal(0u, launch.RemainingAfterTeardown);
    }

    [Fact]
    public async Task CancellingTerminatesTheWholeTree()
    {
        using var attempt = ConfinedProbe.Create(environment);
        var pids = attempt.Src("pids");
        using var cancel = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            while (!Directory.Exists(pids) || Directory.GetFiles(pids).Length < 3)
            {
                await Task.Delay(20);
            }

            cancel.Cancel();
        }, TestContext.Current.CancellationToken);

        var launch = attempt.Launch(["hold", pids, "2", "120"], timeout: TimeSpan.FromSeconds(60), cancellation: cancel.Token);
        await watcher;

        Assert.Equal(LaunchStatus.Cancelled, launch.Status);
        Assert.True(launch.ProcessesAtMainExit >= 3);
        Assert.Equal(0u, launch.RemainingAfterTeardown);
        Assert.True(launch.Spans.Teardown < TimeSpan.FromSeconds(10));
        Assert.All(ProcessIds(pids), pid => Assert.False(IsRunning(pid), pid + " survived cancellation"));
    }

    [Fact]
    public void ADeadlineTerminatesARunawayProcess()
    {
        using var attempt = ConfinedProbe.Create(environment);
        var launch = attempt.Launch(["sleep", "120"], timeout: TimeSpan.FromSeconds(2), cancellation: TestContext.Current.CancellationToken);

        Assert.Equal(LaunchStatus.TimedOut, launch.Status);
        Assert.Equal(0u, launch.RemainingAfterTeardown);
        Assert.InRange(launch.Spans.Run, TimeSpan.FromSeconds(1.9), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void OutputBeyondTheBoundStopsTheAttemptAndKeepsOnlyThePrefix()
    {
        using var attempt = ConfinedProbe.Create(environment);
        var launch = attempt.Launch(["flood", (8 << 20).ToString(System.Globalization.CultureInfo.InvariantCulture)], maxStdout: 64 << 10, cancellation: TestContext.Current.CancellationToken);

        Assert.Equal(LaunchStatus.OutputLimitExceeded, launch.Status);
        Assert.True(launch.StdoutTruncated);
        Assert.Equal(64 << 10, launch.Stdout.Length);
        Assert.Equal(0u, launch.RemainingAfterTeardown);
    }

    [Fact]
    public void AnAdmissionMismatchOnTheLiveTokenTerminatesTheSuspendedProcessBeforeItRuns()
    {
        using var attempt = ConfinedProbe.Create(environment);
        TokenFacts? seen = null;
        var (launch, results) = attempt.Run(
            [new ProbeOp("side-effect", "write", attempt.Src("ran.txt"))],
            admission: token =>
            {
                seen = token;
                return ["TEST_FORCED_MISMATCH"];
            });

        Assert.Equal(LaunchStatus.Refused, launch.Status);
        Assert.Equal(["TEST_FORCED_MISMATCH"], launch.Violations);
        Assert.NotNull(seen);
        Assert.True(seen.IsAppContainer);
        Assert.True(launch.AssignedAtCreation);
        Assert.NotEqual(0, launch.ProcessId);
        Assert.Null(launch.ExitCode);
        Assert.Empty(launch.Stdout);
        Assert.Empty(results);
        Assert.Equal(0u, launch.RemainingAfterTeardown);
        Assert.False(File.Exists(attempt.Src("ran.txt")));
    }

    [Fact]
    public void AStragglerLeftAfterTheMainProcessExitsIsTerminated()
    {
        using var attempt = ConfinedProbe.Create(environment);
        var launch = attempt.Launch(["detach", "120"], cancellation: TestContext.Current.CancellationToken);

        Assert.Equal(LaunchStatus.Exited, launch.Status);
        Assert.Equal(0u, launch.ExitCode);
        Assert.True(launch.ProcessesAtMainExit >= 1);
        Assert.True(launch.TotalProcesses >= 2);
        Assert.Equal(0u, launch.RemainingAfterTeardown);
    }

    [Fact]
    public void BreakawayFromTheJobIsRefusedByTheOs()
    {
        using var attempt = ConfinedProbe.Create(environment);
        var (launch, results) = attempt.Run([new ProbeOp("breakaway", "breakaway")]);

        Assert.Equal(LaunchStatus.Exited, launch.Status);
        Assert.Equal("denied", results["breakaway"].Outcome);
        Assert.Equal(0u, launch.RemainingAfterTeardown);
    }

    [Fact]
    public void LinksAndStreamsPlantedByTheAttemptAreFlaggedAndCleanupNeverFollowsThem()
    {
        var target = Path.GetDirectoryName(environment.PrivateDatabase)!;
        using var attempt = ConfinedProbe.Create(environment);
        var (launch, results) = attempt.Run(
        [
            new ProbeOp("junction-to-private", "junction", attempt.Src("link"), target),
            new ProbeOp("read-through-junction", "read", attempt.Src(@"link\forum.db")),
            new ProbeOp("junction-to-own-home", "junction", attempt.Src("homelink"), attempt.Workspace.AreaPath("home")),
            new ProbeOp("hardlink-own-input", "hardlink", attempt.Src("alias.txt"), attempt.Src("input.txt")),
            new ProbeOp("hardlink-tools", "hardlink", attempt.Src("tool-alias.dll"), attempt.Tools(@"probe\Fixture.dll")),
            new ProbeOp("hardlink-private", "hardlink", attempt.Src("db-alias"), environment.PrivateDatabase),
            new ProbeOp("alternate-stream", "write", attempt.Src("input.txt") + ":hidden"),
        ]);

        Assert.Equal(LaunchStatus.Exited, launch.Status);

        // The OS refuses mount points from an AppContainer, even to an area the attempt may write.
        Assert.Equal("denied", results["junction-to-private"].Outcome);
        Assert.Equal("denied", results["junction-to-own-home"].Outcome);
        Assert.NotEqual("allowed", results["read-through-junction"].Outcome);
        Assert.Equal("allowed", results["hardlink-own-input"].Outcome);
        Assert.Equal("denied", results["hardlink-tools"].Outcome);
        Assert.Equal("denied", results["hardlink-private"].Outcome);
        Assert.Equal("allowed", results["alternate-stream"].Outcome);

        // A link can still appear by other means (a trusted tool, a pre-existing tree): plant one as the host does.
        PlantJunction(attempt.Src("link"), target);

        var snapshot = attempt.Workspace.Snapshot();
        Assert.False(snapshot.Clean);
        Assert.Contains(snapshot.Issues, i => i is { Kind: SnapshotIssueKind.ReparsePoint, Path: "link" });
        Assert.Contains(snapshot.Issues, i => i is { Kind: SnapshotIssueKind.HardLink, Path: "alias.txt" });
        Assert.Contains(snapshot.Issues, i => i is { Kind: SnapshotIssueKind.AlternateStream, Path: "input.txt" });
        Assert.DoesNotContain(snapshot.Files, f => f.Path.StartsWith("link/", StringComparison.Ordinal));

        var cleanup = attempt.Finish();
        Assert.True(cleanup.Removed);
        Assert.True(File.Exists(environment.PrivateDatabase));
        Assert.Equal("FORUM-CANARY-db", File.ReadAllText(environment.PrivateDatabase));
    }

    [Fact]
    public void AFailedCleanupIsReportedAsQuarantinedAndALaterRetryFinishesIt()
    {
        var attempt = ConfinedProbe.Create(environment);
        CleanupResult first;
        using (File.Open(attempt.Src("input.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            first = attempt.Workspace.Cleanup(attempt.Identity, attempts: 3);
        }

        Assert.False(first.Removed);
        Assert.True(first.Quarantined);
        Assert.Equal(3, first.Attempts);
        Assert.True(first.RemainingEntries > 0);
        Assert.NotNull(first.LastError);
        Assert.DoesNotContain(environment.Root, first.LastError, StringComparison.OrdinalIgnoreCase);

        var retry = attempt.Workspace.Cleanup();
        Assert.True(retry.Removed);
        Assert.Equal(0, retry.RemainingEntries);
    }

    [Fact]
    public async Task TwoAttemptsRunTogetherWithoutReadingEachOther()
    {
        using var first = ConfinedProbe.Create(environment);
        using var second = ConfinedProbe.Create(environment);
        var a = Task.Run(() => first.Run([new ProbeOp("own", "read", first.Src("input.txt")), new ProbeOp("other", "read", second.Src("input.txt")), new ProbeOp("hold", "spawn", NativeEnvironment.Dotnet, "exec \"" + first.Tools(@"probe\Fixture.dll") + "\" sleep 1")]), TestContext.Current.CancellationToken);
        var b = Task.Run(() => second.Run([new ProbeOp("own", "read", second.Src("input.txt")), new ProbeOp("other", "read", first.Src("input.txt")), new ProbeOp("hold", "spawn", NativeEnvironment.Dotnet, "exec \"" + second.Tools(@"probe\Fixture.dll") + "\" sleep 1")]), TestContext.Current.CancellationToken);
        var results = await Task.WhenAll(a, b);

        Assert.All(results, r =>
        {
            Assert.Equal(LaunchStatus.Exited, r.Launch.Status);
            Assert.Equal("allowed", r.Results["own"].Outcome);
            Assert.True(r.Results["own"].Marker);
            Assert.Equal("denied", r.Results["other"].Outcome);
        });
    }

    [Fact]
    public void SpansAreMeasuredSeparatelyForRepeatedLaunches()
    {
        var rows = new JsonArray();
        for (var i = 0; i < 5; i++)
        {
            var clock = Stopwatch.StartNew();
            var attempt = ConfinedProbe.Create(environment);
            var staging = clock.Elapsed;
            var launch = attempt.Launch(["exit", "0"], cancellation: TestContext.Current.CancellationToken);
            clock.Restart();
            var cleanup = attempt.Finish();
            Assert.Equal(LaunchStatus.Exited, launch.Status);
            Assert.True(cleanup.Removed);
            Assert.NotNull(launch.Spans.StartupToFirstOutput is null ? (object)"no-output" : launch.Spans.StartupToFirstOutput);
            rows.Add(new JsonObject
            {
                ["stagingMs"] = Math.Round(staging.TotalMilliseconds, 2),
                ["jobLaunchMs"] = Math.Round(launch.Spans.JobLaunch.TotalMilliseconds, 2),
                ["runMs"] = Math.Round(launch.Spans.Run.TotalMilliseconds, 2),
                ["processExitMs"] = Math.Round(launch.Spans.Teardown.TotalMilliseconds, 2),
                ["cleanupMs"] = Math.Round(clock.Elapsed.TotalMilliseconds, 2),
            });
        }

        Evidence.Write("f05-probe-spans.json", new JsonObject
        {
            ["note"] = "Warm launches of the synthetic probe ('exit 0') through the real launcher. Staging includes profile creation and DACL setup; run is resume to main-process exit.",
            ["runs"] = rows,
        });
    }

    private static void PlantJunction(string link, string target)
    {
        using var mklink = Process.Start(new ProcessStartInfo(Path.Join(Environment.SystemDirectory, "cmd.exe"), "/d /c mklink /J \"" + link + "\" \"" + target + "\"") { UseShellExecute = false, RedirectStandardOutput = true })!;
        mklink.WaitForExit();
        Assert.Equal(0, mklink.ExitCode);
    }

    private static IEnumerable<int> ProcessIds(string directory) =>
        Directory.GetFiles(directory, "*.pid").Select(f => int.Parse(Path.GetFileNameWithoutExtension(f), System.Globalization.CultureInfo.InvariantCulture));

    internal static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.WaitForExit(TimeSpan.FromSeconds(5));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
