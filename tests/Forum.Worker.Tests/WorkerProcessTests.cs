using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forum.Worker.Native;
using Forum.Worker.Staging;

namespace Forum.Worker.Tests;

/// <summary>The real Forum.Worker executable over the fixed protocol, including parent death and Job nesting.</summary>
public sealed class WorkerProcessTests(NativeEnvironment environment)
{
    private static string WorkerExe => Path.Join(AppContext.BaseDirectory, "Forum.Worker.exe");

    [Fact]
    public void WithoutTheFixedArgumentsTheWorkerDoesNothing()
    {
        using var worker = Start([]);
        worker.StandardInput.Close();
        Assert.True(worker.WaitForExit(TimeSpan.FromSeconds(30)));
        Assert.Equal(2, worker.ExitCode);
        Assert.Equal(string.Empty, worker.StandardOutput.ReadToEnd());
    }

    [Theory]
    [InlineData("{}", "REQUEST_MALFORMED")]
    [InlineData("not json", "REQUEST_MALFORMED")]
    [InlineData("""{"protocol":"forum-worker/0.1","attemptId":"t-x","nonce":"0123456789abcdef","operation":"verify","recipe":"dotnet-build-offline-v1","project":"a.csproj","sources":[null]}""", "REQUEST_MALFORMED")]
    [InlineData("""{"protocol":"forum-worker/0.1","attemptId":"t-x","nonce":"0123456789abcdef","operation":"verify","recipe":"dotnet-build-offline-v1","project":"a.csproj","sources":[],"feed":[null]}""", "REQUEST_MALFORMED")]
    [InlineData("""{"protocol":"forum-worker/0.1","attemptId":"T/../x","nonce":"0123456789abcdef","operation":"verify","recipe":"dotnet-build-offline-v1","project":"a.csproj","sources":[]}""", "ATTEMPT_ID_INVALID")]
    [InlineData("""{"protocol":"forum-worker/0.1","attemptId":"t-x","nonce":"0123456789abcdef","operation":"exec","recipe":"dotnet-build-offline-v1","project":"a.csproj","sources":[]}""", "OPERATION_UNSUPPORTED")]
    [InlineData("""{"protocol":"forum-worker/0.1","attemptId":"t-x","nonce":"0123456789abcdef","operation":"verify","recipe":"cmd","project":"a.csproj","sources":[]}""", "RECIPE_UNSUPPORTED")]
    [InlineData("""{"protocol":"forum-worker/0.1","attemptId":"t-x","nonce":"0123456789abcdef","operation":"verify","recipe":"dotnet-build-offline-v1","project":"a.csproj","sources":[],"executable":"C:\\Windows\\System32\\cmd.exe"}""", "REQUEST_MALFORMED")]
    public void RequestsOutsideTheFixedProtocolAreRejected(string request, string code)
    {
        using var worker = Start(["serve", "--attempt-root", environment.ControlledRoot]);
        worker.StandardInput.WriteLine(request);
        worker.StandardInput.Close();
        Assert.True(worker.WaitForExit(TimeSpan.FromSeconds(30)));
        Assert.Equal(3, worker.ExitCode);
        var error = JsonNode.Parse(worker.StandardOutput.ReadLine()!)!;
        Assert.Equal("error", (string?)error["event"]);
        Assert.Equal(code, (string?)error["code"]);
    }

    [Fact]
    public void AVerifyRequestRunsTheRecipeAndReportsOneResult()
    {
        var id = NativeEnvironment.NewAttemptId();
        using var worker = Start(["serve", "--attempt-root", environment.ControlledRoot]);
        worker.StandardInput.WriteLine(Request(id, environment.FixtureSources()));
        var events = ReadEvents(worker, until: "result", TimeSpan.FromMinutes(3));
        worker.StandardInput.Close();
        Assert.True(worker.WaitForExit(TimeSpan.FromSeconds(30)));

        Assert.Equal(0, worker.ExitCode);
        Assert.Equal(["accepted", "started", "result"], events.Select(e => (string)e["event"]!));
        Assert.Equal([1L, 2L, 3L], events.Select(e => (long)e["sequence"]!));
        Assert.Equal(Hosting.WorkerProtocol.NonceDigest(Nonce(id)), (string?)events[0]["nonceDigest"]);
        var result = events[2];
        Assert.Equal("passed", (string?)result["status"]);
        Assert.Equal(true, (bool?)result["token"]!["isLessPrivilegedAppContainer"]);
        Assert.Equal(0u, (uint)result["processes"]!["remainingAfterTeardown"]!);
        Assert.Equal(true, (bool?)result["cleanup"]!["removed"]);
    }

    [Fact]
    public void KillingOneWorkerTearsDownItsAttemptAndLeavesAnotherTaskRunning()
    {
        var doomedId = NativeEnvironment.NewAttemptId();
        var survivorId = NativeEnvironment.NewAttemptId();
        using var outerJob = SupervisorJob.Create(restrictUi: false);
        using var doomed = Start(["serve", "--attempt-root", environment.ControlledRoot]);
        using var survivor = Start(["serve", "--attempt-root", environment.ControlledRoot]);

        // The survivor runs nested: its Worker sits in a supervisor-style outer Job, its attempt in its own inner Job.
        outerJob.Assign(survivor);
        doomed.StandardInput.WriteLine(Request(doomedId, environment.FixtureSources(("Fixture/hold.txt", "hold"))));
        survivor.StandardInput.WriteLine(Request(survivorId, environment.FixtureSources(("Fixture/hold.txt", "hold"))));
        doomed.StandardInput.Flush();
        survivor.StandardInput.Flush();

        List<int> doomedPids;
        try
        {
            doomedPids = WaitForPids(doomedId);
        }
        catch (TimeoutException e)
        {
            var state = doomed.HasExited ? "exited " + doomed.ExitCode + " " + doomed.StandardOutput.ReadToEnd() : "running";
            throw new TimeoutException(e.Message + " | doomed " + state, e);
        }

        List<int> survivorPids;
        try
        {
            survivorPids = WaitForPids(survivorId);
        }
        catch (TimeoutException e)
        {
            var state = survivor.HasExited ? "exited " + survivor.ExitCode + " " + survivor.StandardOutput.ReadToEnd() : "running";
            throw new TimeoutException(e.Message + " | survivor " + state, e);
        }

        var doomedHandles = doomedPids.Select(Process.GetProcessById).ToList();
        var survivorHandles = survivorPids.Select(Process.GetProcessById).ToList();
        try
        {
            Assert.All(survivorHandles, p => Assert.True(InJob(p, outerJob), p.Id + " escaped the outer Job"));
            var killed = Stopwatch.StartNew();
            doomed.Kill(entireProcessTree: false);
            Assert.True(doomed.WaitForExit(TimeSpan.FromSeconds(10)));
            Assert.All(doomedHandles, p => Assert.True(p.WaitForExit(TimeSpan.FromSeconds(10)), p.Id + " survived its Worker"));
            var doomedTreeGone = killed.Elapsed;
            Assert.All(survivorHandles, p => Assert.False(p.HasExited, p.Id + " of the other task was killed"));

            survivor.StandardInput.WriteLine("cancel");
            survivor.StandardInput.Flush();
            var events = ReadEvents(survivor, until: "result", TimeSpan.FromSeconds(60));
            var result = events[^1];
            Assert.Equal("cancelled", (string?)result["status"]);
            Assert.Equal(0u, (uint)result["processes"]!["remainingAfterTeardown"]!);
            Assert.Equal(true, (bool?)result["cleanup"]!["removed"]);
            Assert.All(survivorHandles, p => Assert.True(p.WaitForExit(TimeSpan.FromSeconds(10))));

            // The killed Worker could not clean up: its workspace and profile stay for host reconciliation.
            var orphan = Path.Join(environment.ControlledRoot, doomedId);
            var orphanLeft = Directory.Exists(orphan);
            Assert.True(orphanLeft);
            Assert.Equal(0, Interop.DeleteAppContainerProfile("forum.attempt." + doomedId));
            Directory.Delete(orphan, true);

            Evidence.Write("f05-teardown.json", new JsonObject
            {
                ["case"] = "two Workers, each holding a confined tree (dotnet build -> inline MSBuild task -> fixture -> 2 children); the survivor runs inside a supervisor-style outer Job; kill one Worker process only (TerminateProcess, not tree kill)",
                ["killedTreeProcesses"] = doomedPids.Count,
                ["killedTreeExitedWithinMs"] = Math.Round(doomedTreeGone.TotalMilliseconds, 1),
                ["otherTaskProcessesAliveAfterKill"] = survivorPids.Count,
                ["otherTaskInsideOuterJob"] = true,
                ["otherTaskCancel"] = new JsonObject
                {
                    ["status"] = (string?)result["status"],
                    ["remainingAfterTeardown"] = (uint)result["processes"]!["remainingAfterTeardown"]!,
                    ["processExitMs"] = (double?)result["spans"]!["processExitMs"],
                    ["cleanupRemoved"] = (bool?)result["cleanup"]!["removed"],
                },
                ["killedWorkerResidue"] = new JsonObject
                {
                    ["workspaceLeft"] = orphanLeft,
                    ["profileLeft"] = true,
                    ["reconciledByHost"] = "DeleteAppContainerProfile + directory removal (test harness stands in for the F09 reconciler)",
                },
            });
        }
        finally
        {
            foreach (var process in doomedHandles.Concat(survivorHandles))
            {
                process.Dispose();
            }

            if (!survivor.HasExited)
            {
                survivor.Kill(true);
            }
        }
    }

    [Fact]
    public void AWorkerInsideAUiRestrictedJobRefusesInsteadOfLaunchingUnnested()
    {
        var id = NativeEnvironment.NewAttemptId();
        using var outerJob = SupervisorJob.Create(restrictUi: true);
        using var worker = Start(["serve", "--attempt-root", environment.ControlledRoot]);
        outerJob.Assign(worker);
        worker.StandardInput.WriteLine(Request(id, environment.FixtureSources()));
        worker.StandardInput.Flush();
        var result = ReadEvents(worker, until: "result", TimeSpan.FromMinutes(1))[^1];
        worker.StandardInput.Close();
        Assert.True(worker.WaitForExit(TimeSpan.FromSeconds(30)));

        Assert.Equal("refused", (string?)result["status"]);
        Assert.Equal(["JOB_NESTING_UNSUPPORTED"], result["violations"]!.AsArray().Select(v => (string)v!));
        Assert.Null(result["exitCode"]);
        Assert.Equal(true, (bool?)result["cleanup"]!["removed"]);
    }

    private List<int> WaitForPids(string attemptId)
    {
        var directory = Path.Join(environment.ControlledRoot, attemptId, "src", "Fixture", "pids");
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromMinutes(2))
        {
            if (Directory.Exists(directory) && Directory.GetFiles(directory, "*.pid") is { Length: >= 3 } files)
            {
                return [.. files.Select(f => int.Parse(Path.GetFileNameWithoutExtension(f), System.Globalization.CultureInfo.InvariantCulture))];
            }

            Thread.Sleep(50);
        }

        var root = Path.Join(environment.ControlledRoot, attemptId);
        var listing = Directory.Exists(root) ? string.Join(",", Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Select(p => p[root.Length..]).Where(p => !p.Contains(@"\obj\", StringComparison.Ordinal) && !p.Contains(@"\home\", StringComparison.Ordinal))) : "no attempt directory";
        throw new TimeoutException("The held tree never started for " + attemptId + ": " + listing);
    }

    private static bool InJob(Process process, SupervisorJob job) => Interop.IsProcessInJob(process.Handle, job.Handle, out var inside) && inside;

    private static Process Start(string[] arguments)
    {
        var start = new ProcessStartInfo(WorkerExe)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        var process = Process.Start(start)!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        return process;
    }

    private static List<JsonNode> ReadEvents(Process worker, string until, TimeSpan timeout)
    {
        var events = new List<JsonNode>();
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < timeout)
        {
            var read = worker.StandardOutput.ReadLineAsync();
            if (!read.Wait(timeout - deadline.Elapsed) || read.Result is not { } line)
            {
                break;
            }

            var node = JsonNode.Parse(line)!;
            events.Add(node);
            if ((string?)node["event"] == until)
            {
                return events;
            }
        }

        throw new TimeoutException("No " + until + " event; got " + string.Join(",", events.Select(e => (string?)e["event"])));
    }

    private static string Nonce(string attemptId) => "nonce-" + attemptId + "-0123456789";

    private static string Request(string attemptId, IReadOnlyList<StagedFile> sources) =>
        JsonSerializer.Serialize(new JsonObject
        {
            ["protocol"] = "forum-worker/0.1",
            ["attemptId"] = attemptId,
            ["nonce"] = Nonce(attemptId),
            ["operation"] = "verify",
            ["recipe"] = "dotnet-build-offline-v1",
            ["project"] = "Fixture/Fixture.csproj",
            ["timeoutSeconds"] = 300,
            ["sources"] = new JsonArray([.. sources.Select(s => (JsonNode)new JsonObject
            {
                ["path"] = s.Path,
                ["digest"] = s.Digest,
                ["content"] = Convert.ToBase64String(s.Content.Span),
            })]),
        });
}

/// <summary>Stands in for the desktop supervisor's own kill-on-close Job around a Worker process.</summary>
internal sealed class SupervisorJob : IDisposable
{
    private SupervisorJob(IntPtr handle) => Handle = handle;

    public IntPtr Handle { get; }

    public static SupervisorJob Create(bool restrictUi)
    {
        var handle = Interop.CreateJobObject(IntPtr.Zero, null);
        Assert.NotEqual(IntPtr.Zero, handle);
        Set(handle, Interop.JobObjectExtendedLimitInformation, new Interop.JobExtendedLimits { Basic = new Interop.JobBasicLimits { LimitFlags = Interop.JobLimitKillOnJobClose } });
        if (restrictUi)
        {
            Set(handle, Interop.JobObjectBasicUiRestrictions, new Interop.JobUiRestrictions { UiRestrictionsClass = Interop.JobUiLimitAll });
        }

        return new SupervisorJob(handle);
    }

    public void Assign(Process process) => Assert.True(Interop.AssignProcessToJobObject(Handle, process.Handle));

    public void Dispose() => Interop.CloseHandle(Handle);

    private static void Set<T>(IntPtr job, int infoClass, T value)
        where T : struct
    {
        var size = Marshal.SizeOf<T>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(value, buffer, false);
            Assert.True(Interop.SetInformationJobObject(job, infoClass, buffer, size));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
