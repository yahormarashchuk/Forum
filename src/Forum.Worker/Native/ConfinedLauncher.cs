using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Forum.Worker.Native;

/// <summary>A fixed launch the Worker itself constructs. Nothing here comes from a model or a packet.</summary>
internal sealed record LaunchSpec(
    string Executable,
    ImmutableArray<string> Arguments,
    string WorkingDirectory,
    ImmutableSortedDictionary<string, string> Environment,
    TimeSpan Timeout,
    int MaxStdoutBytes,
    int MaxStderrBytes,
    JobLimits Limits);

internal enum LaunchStatus
{
    Exited,
    TimedOut,
    Cancelled,
    OutputLimitExceeded,
    Refused,
}

/// <summary>Separately measured phases (PERFORMANCE.md: native worker overhead).</summary>
internal sealed record LaunchSpans(
    TimeSpan JobLaunch,
    TimeSpan? StartupToFirstOutput,
    TimeSpan Run,
    TimeSpan Teardown);

internal sealed record LaunchOutcome(
    LaunchStatus Status,
    uint? ExitCode,
    TokenFacts? Token,
    bool AssignedAtCreation,
    ImmutableArray<string> Violations,
    byte[] Stdout,
    bool StdoutTruncated,
    byte[] Stderr,
    bool StderrTruncated,
    int ProcessId,
    uint ProcessesAtMainExit,
    uint TotalProcesses,
    uint RemainingAfterTeardown,
    LaunchSpans Spans);

/// <summary>A live attempt handed to an observer while it runs (tests, cancellation, evidence).</summary>
internal sealed class RunningAttempt(int processId, AttemptJob job)
{
    public int ProcessId { get; } = processId;

    public IReadOnlyList<int> JobProcessIds() => job.ProcessIds();

    public uint ActiveProcesses() => job.Accounting().ActiveProcesses;
}

/// <summary>
/// Launches one process inside a per-attempt AppContainer and kill-on-close Job. The process is created suspended
/// with the Job attached at creation; Job membership and the actual token are verified before the first instruction
/// runs. Only the three standard-stream pipe ends are inherited. Any confinement mismatch terminates the suspended
/// process: there is no unconfined fallback.
/// </summary>
internal static class ConfinedLauncher
{
    private const uint TerminatedExitCode = 0xF05;

    // Serializes the window in which inheritable child pipe ends exist, so a concurrent launch cannot inherit them.
    private static readonly Lock InheritanceWindow = new();

    // `admission` adds checks over the actual token before resume; tests use it to force a refusal.
    public static LaunchOutcome Run(LaunchSpec spec, AppContainerIdentity identity, CancellationToken cancellation, Action<RunningAttempt>? observer = null, Func<TokenFacts, IEnumerable<string>>? admission = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(identity);
        if (!Path.IsPathFullyQualified(spec.Executable) || !Path.IsPathFullyQualified(spec.WorkingDirectory))
        {
            throw new ArgumentException("Executable and working directory must be absolute.", nameof(spec));
        }

        using var job = AttemptJob.Create(spec.Limits);
        var clock = Stopwatch.StartNew();
        Launched launched;
        try
        {
            launched = Launch(spec, identity, job);
        }
        catch (NativeCallException e) when (e is { Call: "CreateProcess", Error: NativeCallException.ErrorNotSupported })
        {
            // The OS will not nest the attempt Job under the Worker's own Job (for example one with UI limits).
            // Nothing was created; refuse rather than launch outside a Job.
            return new LaunchOutcome(LaunchStatus.Refused, null, null, false, ["JOB_NESTING_UNSUPPORTED"], [], false, [], false,
                0, 0, 0, 0, new LaunchSpans(clock.Elapsed, null, TimeSpan.Zero, TimeSpan.Zero));
        }

        using var process = launched.Process;
        using var thread = launched.Thread;

        var violations = ImmutableArray.CreateBuilder<string>();
        if (!launched.AssignedAtCreation)
        {
            violations.Add("JOB_NOT_ASSIGNED");
        }

        TokenFacts? token = null;
        try
        {
            token = TokenFacts.Read(process.DangerousGetHandle());
            violations.AddRange(token.Violations(identity.Sid.Value, identity.LessPrivileged, identity.Capabilities.Select(c => c.Sid.Value)));
            if (admission is not null)
            {
                violations.AddRange(admission(token));
            }
        }
        catch (InvalidOperationException)
        {
            violations.Add("TOKEN_UNREADABLE");
        }

        if (violations.Count > 0)
        {
            // Never resume a process whose confinement could not be proven. Terminate the process directly as well, in
            // case it is not in the Job.
            Interop.TerminateProcess(process.DangerousGetHandle(), TerminatedExitCode);
            job.Terminate(TerminatedExitCode);
            launched.Stdout.Dispose();
            launched.Stderr.Dispose();
            var left = job.WaitForEmpty(TimeSpan.FromSeconds(5));
            return new LaunchOutcome(LaunchStatus.Refused, null, token, launched.AssignedAtCreation, violations.ToImmutable(), [], false, [], false,
                launched.ProcessId, 0, 0, left, new LaunchSpans(clock.Elapsed, null, TimeSpan.Zero, TimeSpan.Zero));
        }

        using var stop = new ManualResetEvent(false);
        using var stdout = new BoundedPipeReader(launched.Stdout, spec.MaxStdoutBytes, () => stop.Set());
        using var stderr = new BoundedPipeReader(launched.Stderr, spec.MaxStderrBytes, () => stop.Set());
        if (Interop.ResumeThread(thread.DangerousGetHandle()) == uint.MaxValue)
        {
            job.Terminate(TerminatedExitCode);
            throw AttemptJob.Failure("ResumeThread");
        }

        var jobLaunch = clock.Elapsed;
        var resumedAt = clock.Elapsed;
        stdout.Start(clock);
        stderr.Start(clock);
        using var cancelRegistration = cancellation.Register(() => stop.Set());
        observer?.Invoke(new RunningAttempt(launched.ProcessId, job));

        using var processWait = new ProcessWaitHandle(process);
        var signalled = WaitHandle.WaitAny([processWait, stop], spec.Timeout);
        var runEnded = clock.Elapsed;

        // Main process exited or a stop was requested: every remaining Job member is a straggler. Terminate the whole
        // tree, then confirm the Job is empty before any output or workspace is trusted.
        var atMainExit = job.Accounting().ActiveProcesses;
        if (atMainExit > 0)
        {
            job.Terminate(TerminatedExitCode);
        }

        var remaining = job.WaitForEmpty(TimeSpan.FromSeconds(10));
        stdout.Complete(TimeSpan.FromSeconds(5));
        stderr.Complete(TimeSpan.FromSeconds(5));
        var teardown = clock.Elapsed - runEnded;

        // Decided after the readers drain, so output past the bound is never reported as a clean exit.
        var status = signalled switch
        {
            _ when stdout.Overflowed || stderr.Overflowed => LaunchStatus.OutputLimitExceeded,
            0 => LaunchStatus.Exited,
            WaitHandle.WaitTimeout => LaunchStatus.TimedOut,
            _ => LaunchStatus.Cancelled,
        };
        uint? exitCode = Interop.GetExitCodeProcess(process.DangerousGetHandle(), out var code) && code != Interop.StillActive ? code : null;
        var total = job.Accounting().TotalProcesses;

        TimeSpan? firstOutput = (stdout.FirstByteAt, stderr.FirstByteAt) switch
        {
            (null, null) => null,
            ({ } a, null) => a - resumedAt,
            (null, { } b) => b - resumedAt,
            ({ } a, { } b) => (a < b ? a : b) - resumedAt,
        };

        return new LaunchOutcome(status, exitCode, token, launched.AssignedAtCreation, [], stdout.Bytes(), stdout.Overflowed, stderr.Bytes(), stderr.Overflowed,
            launched.ProcessId, atMainExit, total, remaining, new LaunchSpans(jobLaunch, firstOutput, runEnded - resumedAt, teardown));
    }

    /// <summary>Quotes an argument vector by the rules CommandLineToArgvW and the C runtime parse.</summary>
    public static string CommandLine(string executable, IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var builder = new StringBuilder();
        AppendQuoted(builder, executable);
        foreach (var argument in arguments)
        {
            builder.Append(' ');
            AppendQuoted(builder, argument);
        }

        return builder.ToString();
    }

    private static void AppendQuoted(StringBuilder builder, string argument)
    {
        if (argument.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("Arguments cannot contain NUL.", nameof(argument));
        }

        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            builder.Append(argument);
            return;
        }

        builder.Append('"');
        var slashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                slashes++;
                continue;
            }

            builder.Append('\\', c == '"' ? (slashes * 2) + 1 : slashes);
            slashes = 0;
            builder.Append(c);
        }

        builder.Append('\\', slashes * 2);
        builder.Append('"');
    }

    private sealed record Launched(SafeProcessHandle Process, SafeProcessHandle Thread, int ProcessId, bool AssignedAtCreation, SafeFileHandle Stdout, SafeFileHandle Stderr);

    private static Launched Launch(LaunchSpec spec, AppContainerIdentity identity, AttemptJob job)
    {
        var allocations = new List<IntPtr>();
        IntPtr attributeList = IntPtr.Zero;
        var childEnds = new List<IntPtr>();
        SafeFileHandle? stdoutRead = null;
        SafeFileHandle? stderrRead = null;
        try
        {
            lock (InheritanceWindow)
            {
                var (stdinRead, stdinWrite) = Pipe();
                Interop.CloseHandle(stdinWrite); // The child sees an empty, closed stdin.
                childEnds.Add(stdinRead);
                var (outRead, outWrite) = Pipe();
                childEnds.Add(outWrite);
                stdoutRead = new SafeFileHandle(outRead, true);
                ParentOnly(outRead);
                var (errRead, errWrite) = Pipe();
                childEnds.Add(errWrite);
                stderrRead = new SafeFileHandle(errRead, true);
                ParentOnly(errRead);

                var handles = Alloc(allocations, IntPtr.Size * 3);
                Marshal.WriteIntPtr(handles, 0, stdinRead);
                Marshal.WriteIntPtr(handles, IntPtr.Size, outWrite);
                Marshal.WriteIntPtr(handles, IntPtr.Size * 2, errWrite);

                var jobs = Alloc(allocations, IntPtr.Size);
                Marshal.WriteIntPtr(jobs, job.Handle);

                var capabilityCount = identity.Capabilities.Length;
                var capabilityArray = capabilityCount == 0 ? IntPtr.Zero : Alloc(allocations, Marshal.SizeOf<Interop.SidAndAttributes>() * capabilityCount);
                for (var i = 0; i < capabilityCount; i++)
                {
                    Marshal.StructureToPtr(
                        new Interop.SidAndAttributes { Sid = identity.Capabilities[i].Pointer, Attributes = Interop.SeGroupEnabled },
                        capabilityArray + (i * Marshal.SizeOf<Interop.SidAndAttributes>()),
                        false);
                }

                var capabilities = Alloc(allocations, Marshal.SizeOf<Interop.SecurityCapabilities>());
                Marshal.StructureToPtr(
                    new Interop.SecurityCapabilities { AppContainerSid = identity.SidPointer, Capabilities = capabilityArray, CapabilityCount = (uint)capabilityCount },
                    capabilities,
                    false);

                var policy = Alloc(allocations, sizeof(int));
                Marshal.WriteInt32(policy, Interop.AllApplicationPackagesOptOut);

                var attributeCount = identity.LessPrivileged ? 4 : 3;
                var size = IntPtr.Zero;
                Interop.InitializeProcThreadAttributeList(IntPtr.Zero, attributeCount, 0, ref size);
                attributeList = Marshal.AllocHGlobal(size);
                if (!Interop.InitializeProcThreadAttributeList(attributeList, attributeCount, 0, ref size))
                {
                    Marshal.FreeHGlobal(attributeList);
                    attributeList = IntPtr.Zero;
                    throw AttemptJob.Failure("InitializeProcThreadAttributeList");
                }

                Update(attributeList, Interop.ProcThreadAttributeHandleList, handles, IntPtr.Size * 3);
                Update(attributeList, Interop.ProcThreadAttributeJobList, jobs, IntPtr.Size);
                Update(attributeList, Interop.ProcThreadAttributeSecurityCapabilities, capabilities, Marshal.SizeOf<Interop.SecurityCapabilities>());
                if (identity.LessPrivileged)
                {
                    Update(attributeList, Interop.ProcThreadAttributeAllApplicationPackagesPolicy, policy, sizeof(int));
                }

                var startup = new Interop.StartupInfoEx { AttributeList = attributeList };
                startup.StartupInfo.Cb = Marshal.SizeOf<Interop.StartupInfoEx>();
                startup.StartupInfo.Flags = Interop.StartfUseStdHandles;
                startup.StartupInfo.StdInput = stdinRead;
                startup.StartupInfo.StdOutput = outWrite;
                startup.StartupInfo.StdError = errWrite;

                var environment = Marshal.StringToHGlobalUni(EnvironmentBlock(spec.Environment));
                allocations.Add(environment);
                var commandLine = (CommandLine(spec.Executable, spec.Arguments) + '\0').ToCharArray();
                if (!Interop.CreateProcess(
                    spec.Executable,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    true,
                    Interop.CreateSuspended | Interop.CreateUnicodeEnvironment | Interop.ExtendedStartupInfoPresent | Interop.CreateNoWindow,
                    environment,
                    spec.WorkingDirectory,
                    ref startup,
                    out var info))
                {
                    throw AttemptJob.Failure("CreateProcess");
                }

                var process = new SafeProcessHandle(info.Process, true);
                var thread = new SafeProcessHandle(info.Thread, true);
                bool assigned;
                try
                {
                    assigned = job.Contains(info.Process);
                }
                catch (InvalidOperationException)
                {
                    assigned = false;
                }

                // Close the inheritable child ends before leaving the window.
                CloseAll(childEnds);
                return new Launched(process, thread, info.ProcessId, assigned, stdoutRead, stderrRead);
            }
        }
        catch
        {
            stdoutRead?.Dispose();
            stderrRead?.Dispose();
            throw;
        }
        finally
        {
            CloseAll(childEnds);

            if (attributeList != IntPtr.Zero)
            {
                Interop.DeleteProcThreadAttributeList(attributeList);
                Marshal.FreeHGlobal(attributeList);
            }

            foreach (var allocation in allocations)
            {
                Marshal.FreeHGlobal(allocation);
            }
        }
    }

    private static void CloseAll(List<IntPtr> handles)
    {
        foreach (var handle in handles)
        {
            Interop.CloseHandle(handle);
        }

        handles.Clear();
    }

    /// <summary>The parent's ends are never inheritable, so no later process creation in the Worker can capture them.</summary>
    private static void ParentOnly(IntPtr handle)
    {
        if (!Interop.SetHandleInformation(handle, Interop.HandleFlagInherit, 0))
        {
            throw AttemptJob.Failure("SetHandleInformation");
        }
    }

    private static (IntPtr Read, IntPtr Write) Pipe()
    {
        var attributes = new Interop.SecurityAttributes { Length = Marshal.SizeOf<Interop.SecurityAttributes>(), InheritHandle = 1 };
        if (!Interop.CreatePipe(out var read, out var write, ref attributes, 0))
        {
            throw AttemptJob.Failure("CreatePipe");
        }

        return (read, write);
    }

    private static IntPtr Alloc(List<IntPtr> allocations, int size)
    {
        var pointer = Marshal.AllocHGlobal(size);
        allocations.Add(pointer);
        return pointer;
    }

    private static void Update(IntPtr list, IntPtr attribute, IntPtr value, int size)
    {
        if (!Interop.UpdateProcThreadAttribute(list, 0, attribute, value, size, IntPtr.Zero, IntPtr.Zero))
        {
            throw AttemptJob.Failure("UpdateProcThreadAttribute(0x" + ((long)attribute).ToString("X", CultureInfo.InvariantCulture) + ")");
        }
    }

    private static string EnvironmentBlock(ImmutableSortedDictionary<string, string> environment)
    {
        var builder = new StringBuilder();
        foreach (var (name, value) in environment.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (name.Length == 0 || name.Contains('=', StringComparison.Ordinal) || name.Contains('\0', StringComparison.Ordinal) || value.Contains('\0', StringComparison.Ordinal))
            {
                throw new ArgumentException("Invalid environment entry.", nameof(environment));
            }

            builder.Append(name).Append('=').Append(value).Append('\0');
        }

        return builder.Append('\0').ToString();
    }
}

/// <summary>Waits on a process handle without taking ownership of it.</summary>
internal sealed class ProcessWaitHandle : WaitHandle
{
    public ProcessWaitHandle(SafeProcessHandle process)
    {
        ArgumentNullException.ThrowIfNull(process);
        SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false);
    }
}
