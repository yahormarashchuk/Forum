using System.Globalization;
using System.Runtime.InteropServices;

namespace Forum.Worker.Native;

/// <summary>Resource limits applied to every process in one attempt's Job.</summary>
internal sealed record JobLimits(uint ActiveProcesses, ulong JobMemoryBytes)
{
    public static JobLimits Default { get; } = new(64, 4UL << 30);
}

/// <summary>
/// The non-inheritable, kill-on-close Job that owns one attempt's process tree. Breakaway is not permitted, so
/// descendants stay inside. Closing the last handle (including at Worker death) terminates every member.
/// </summary>
internal sealed class AttemptJob : IDisposable
{
    private IntPtr _handle;

    private AttemptJob(IntPtr handle) => _handle = handle;

    public IntPtr Handle => _handle != IntPtr.Zero ? _handle : throw new ObjectDisposedException(nameof(AttemptJob));

    public static AttemptJob Create(JobLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);

        // Null attributes: the handle is not inheritable, so no child can hold the Job open or adjust it.
        var handle = Interop.CreateJobObject(IntPtr.Zero, null);
        if (handle == IntPtr.Zero)
        {
            throw Failure("CreateJobObject");
        }

        var job = new AttemptJob(handle);
        try
        {
            var extended = new Interop.JobExtendedLimits
            {
                Basic = new Interop.JobBasicLimits
                {
                    // No JOB_OBJECT_LIMIT_BREAKAWAY_OK / SILENT_BREAKAWAY_OK: descendants cannot leave the Job.
                    LimitFlags = Interop.JobLimitKillOnJobClose | Interop.JobLimitDieOnUnhandledException
                        | Interop.JobLimitActiveProcess | Interop.JobLimitJobMemory,
                    ActiveProcessLimit = limits.ActiveProcesses,
                },
                JobMemoryLimit = checked((UIntPtr)limits.JobMemoryBytes),
            };
            Set(handle, Interop.JobObjectExtendedLimitInformation, extended);
            Set(handle, Interop.JobObjectBasicUiRestrictions, new Interop.JobUiRestrictions { UiRestrictionsClass = Interop.JobUiLimitAll });
            return job;
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    public void Assign(IntPtr process)
    {
        if (!Interop.AssignProcessToJobObject(Handle, process))
        {
            throw Failure("AssignProcessToJobObject");
        }
    }

    public bool Contains(IntPtr process) =>
        Interop.IsProcessInJob(process, Handle, out var result) ? result : throw Failure("IsProcessInJob");

    public Interop.JobBasicAccounting Accounting()
    {
        var size = Marshal.SizeOf<Interop.JobBasicAccounting>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!Interop.QueryInformationJobObject(Handle, Interop.JobObjectBasicAccountingInformation, buffer, size, out _))
            {
                throw Failure("QueryInformationJobObject");
            }

            return Marshal.PtrToStructure<Interop.JobBasicAccounting>(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Process IDs currently in the Job (bounded to 1024 entries).</summary>
    public IReadOnlyList<int> ProcessIds()
    {
        const int capacity = 1024;
        var size = 8 + (capacity * IntPtr.Size);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!Interop.QueryInformationJobObject(Handle, Interop.JobObjectBasicProcessIdList, buffer, size, out _))
            {
                throw Failure("QueryInformationJobObject");
            }

            var count = Marshal.ReadInt32(buffer, 4);
            var ids = new int[count];
            for (var i = 0; i < count; i++)
            {
                ids[i] = (int)Marshal.ReadIntPtr(buffer, 8 + (i * IntPtr.Size));
            }

            return ids;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Terminate(uint exitCode)
    {
        if (!Interop.TerminateJobObject(Handle, exitCode))
        {
            throw Failure("TerminateJobObject");
        }
    }

    /// <summary>Polls until the Job has no active process or the deadline passes. Returns the remaining count.</summary>
    public uint WaitForEmpty(TimeSpan deadline)
    {
        var until = Environment.TickCount64 + (long)deadline.TotalMilliseconds;
        while (true)
        {
            var active = Accounting().ActiveProcesses;
            if (active == 0 || Environment.TickCount64 >= until)
            {
                return active;
            }

            Thread.Sleep(5);
        }
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            Interop.CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }

    private static void Set<T>(IntPtr job, int infoClass, T value)
        where T : struct
    {
        var size = Marshal.SizeOf<T>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(value, buffer, false);
            if (!Interop.SetInformationJobObject(job, infoClass, buffer, size))
            {
                throw Failure("SetInformationJobObject(" + infoClass.ToString(CultureInfo.InvariantCulture) + ")");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static NativeCallException Failure(string call) => new(call, Marshal.GetLastPInvokeError());
}

/// <summary>A failed Windows call: a fixed call name and its Win32 error, never a path or user data.</summary>
internal sealed class NativeCallException(string call, int error)
    : InvalidOperationException(call + " failed: " + error.ToString(CultureInfo.InvariantCulture))
{
    public const int ErrorNotSupported = 50;

    public string Call { get; } = call;

    public int Error { get; } = error;
}
