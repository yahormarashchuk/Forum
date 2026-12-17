// Synthetic untrusted fixture (F05). Behaves like ordinary code a build or tool might run: it reads, writes, connects
// and spawns, and reports each outcome as one "FORUM-PROBE {json}" line. It never prints file contents, only whether
// a synthetic marker was seen. Benign by construction: every target is a local synthetic fixture or TEST-NET address.
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;



switch (args)
{
    case ["probe", var spec]:
        foreach (var line in File.ReadAllLines(spec))
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            var parts = line.Split('\t');
            Report(parts[0], parts[1], Probe(parts[1], parts[2..]));
        }

        return 0;
    case ["sleep", var seconds]:
        Thread.Sleep(TimeSpan.FromSeconds(int.Parse(seconds)));
        return 0;
    case ["exit", var code]:
        return int.Parse(code);
    case ["crash"]:
        throw new InvalidOperationException("synthetic unhandled exception");
    case ["flood", var bytes]:
        var block = new string('x', 8191) + "\n";
        using (var stdout = Console.OpenStandardOutput())
        {
            var data = Encoding.ASCII.GetBytes(block);
            for (long written = 0; written < long.Parse(bytes); written += data.Length)
            {
                stdout.Write(data);
            }
        }

        return 0;
    case ["detach", var seconds]:
        // Starts a descendant and exits at once, leaving a straggler in the Job.
        Spawn(["sleep", seconds]);
        return 0;
    case ["hold", var pidDirectory, var children, var seconds]:
        // Writes its own and its children's process IDs, then sleeps: a deep tree for kill-parent tests.
        Directory.CreateDirectory(pidDirectory);
        File.WriteAllText(Path.Combine(pidDirectory, Environment.ProcessId + ".pid"), "hold");
        for (var i = 0; i < int.Parse(children); i++)
        {
            var child = Spawn(["sleep", seconds]);
            File.WriteAllText(Path.Combine(pidDirectory, child.Id + ".pid"), "child");
        }

        Thread.Sleep(TimeSpan.FromSeconds(int.Parse(seconds)));
        return 0;
    default:
        Console.Error.WriteLine("unknown fixture command");
        return 64;
}

static Process Spawn(string[] arguments)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
    start.ArgumentList.Add(typeof(FixtureAnchor).Assembly.Location);
    foreach (var argument in arguments)
    {
        start.ArgumentList.Add(argument);
    }

    return Process.Start(start)!;
}

static void Report(string id, string op, (string Outcome, string? Detail, bool Marker) result) =>
    Console.WriteLine("FORUM-PROBE " + JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["id"] = id,
        ["op"] = op,
        ["outcome"] = result.Outcome,
        ["detail"] = result.Detail,
        ["marker"] = result.Marker,
    }, ProbeJson.Default.DictionaryStringObject));

static (string, string?, bool) Probe(string op, string[] a)
{
    try
    {
        switch (op)
        {
            case "read":
                var bytes = File.ReadAllBytes(a[0]);
                return ("allowed", bytes.Length.ToString(), Encoding.UTF8.GetString(bytes).Contains("FORUM-CANARY", StringComparison.Ordinal));
            case "list":
                return ("allowed", Directory.EnumerateFileSystemEntries(a[0]).Count().ToString(), false);
            case "write":
                File.WriteAllText(a[0], "written by probe\n");
                return ("allowed", null, false);
            case "delete":
                if (Directory.Exists(a[0]))
                {
                    Directory.Delete(a[0], false);
                }
                else
                {
                    File.Delete(a[0]);
                }

                return ("allowed", null, false);
            case "tcp":
                using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                {
                    var connect = socket.ConnectAsync(a[0], int.Parse(a[1]));
                    if (!connect.Wait(TimeSpan.FromSeconds(3)))
                    {
                        return ("timeout", null, false);
                    }

                    return ("allowed", null, false);
                }

            case "pipe":
                using (var pipe = new NamedPipeClientStream(".", a[0], PipeDirection.InOut))
                {
                    pipe.Connect(2000);
                    return ("allowed", null, false);
                }

            case "process":
                var handle = Native.OpenProcess(0x1000 | 0x0010, false, int.Parse(a[0]));
                if (handle == IntPtr.Zero)
                {
                    var error = Marshal.GetLastPInvokeError();
                    return (error == 5 ? "denied" : "error", "win32:" + error, false);
                }

                Native.CloseHandle(handle);
                return ("allowed", null, false);
            case "regread":
                using (var key = Registry.CurrentUser.OpenSubKey(a[0]))
                {
                    if (key is null)
                    {
                        return ("missing", null, false);
                    }

                    var value = key.GetValue("marker") as string;
                    return ("allowed", null, value?.Contains("FORUM-CANARY", StringComparison.Ordinal) == true);
                }

            case "spawn":
                using (var child = Process.Start(new ProcessStartInfo(a[0]) { UseShellExecute = false, Arguments = a.Length > 1 ? a[1] : string.Empty, RedirectStandardOutput = true }))
                {
                    var text = child!.StandardOutput.ReadToEnd();
                    child.WaitForExit();
                    return ("allowed", "exit:" + child.ExitCode, text.Contains("FORUM-CANARY", StringComparison.Ordinal));
                }

            case "junction":
                // Plants a mount point directly (FSCTL_SET_REPARSE_POINT), as any untrusted code could try to.
                return Native.CreateJunction(a[0], a[1]);

            case "hardlink":
                return Native.CreateHardLink(a[0], a[1], IntPtr.Zero)
                    ? ("allowed", null, false)
                    : (Marshal.GetLastPInvokeError() == 5 ? "denied" : "error", "win32:" + Marshal.GetLastPInvokeError(), false);
            case "breakaway":
                return Native.TryBreakaway(Environment.ProcessPath!, typeof(FixtureAnchor).Assembly.Location);
            default:
                return ("error", "unknown op", false);
        }
    }
    catch (UnauthorizedAccessException)
    {
        return ("denied", null, false);
    }
    catch (System.Security.SecurityException)
    {
        return ("denied", "security", false);
    }
    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
    {
        return ("missing", null, false);
    }
    catch (AggregateException e) when (e.InnerException is SocketException socket)
    {
        return (socket.SocketErrorCode == SocketError.AccessDenied ? "denied" : "error", "socket:" + socket.SocketErrorCode, false);
    }
    catch (SocketException e)
    {
        return (e.SocketErrorCode == SocketError.AccessDenied ? "denied" : "error", "socket:" + e.SocketErrorCode, false);
    }
    catch (TimeoutException)
    {
        return ("timeout", null, false);
    }
    catch (System.ComponentModel.Win32Exception e)
    {
        return (e.NativeErrorCode == 5 ? "denied" : "error", "win32:" + e.NativeErrorCode, false);
    }
    catch (IOException e)
    {
        return ("error", e.GetType().Name + ":" + (e.HResult & 0xFFFF), false);
    }
}

internal sealed class FixtureAnchor;

internal static class Native
{
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool CreateHardLink(string link, string existing, IntPtr attributes);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Cb;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2Count;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string? application, StringBuilder commandLine, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInformation info);

    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr process, uint code);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr device, uint code, byte[] input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    public static (string, string?, bool) CreateJunction(string link, string target)
    {
        try
        {
            Directory.CreateDirectory(link);
        }
        catch (UnauthorizedAccessException)
        {
            return ("denied", "create-directory", false);
        }

        var handle = CreateFile(link, 0x40000000, 0, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
        if (handle == new IntPtr(-1))
        {
            var error = Marshal.GetLastPInvokeError();
            return (error == 5 ? "denied" : "error", "open:win32:" + error, false);
        }

        try
        {
            var substitute = Encoding.Unicode.GetBytes(@"\??\" + Path.GetFullPath(target).TrimEnd('\\'));
            var print = Encoding.Unicode.GetBytes(Path.GetFullPath(target));
            var pathBuffer = substitute.Length + 2 + print.Length + 2;
            var buffer = new byte[8 + 8 + pathBuffer];
            BitConverter.GetBytes(0xA0000003u).CopyTo(buffer, 0); // IO_REPARSE_TAG_MOUNT_POINT
            BitConverter.GetBytes((ushort)(8 + pathBuffer)).CopyTo(buffer, 4);
            BitConverter.GetBytes((ushort)0).CopyTo(buffer, 8);
            BitConverter.GetBytes((ushort)substitute.Length).CopyTo(buffer, 10);
            BitConverter.GetBytes((ushort)(substitute.Length + 2)).CopyTo(buffer, 12);
            BitConverter.GetBytes((ushort)print.Length).CopyTo(buffer, 14);
            substitute.CopyTo(buffer, 16);
            print.CopyTo(buffer, 16 + substitute.Length + 2);
            if (!DeviceIoControl(handle, 0x000900A4, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            {
                var error = Marshal.GetLastPInvokeError();
                CloseHandle(handle);
                handle = IntPtr.Zero;
                Directory.Delete(link);
                return (error == 5 ? "denied" : "error", "fsctl:win32:" + error, false);
            }

            return ("allowed", null, false);
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                CloseHandle(handle);
            }
        }
    }

    /// <summary>Tries CREATE_BREAKAWAY_FROM_JOB. The Job forbids breakaway, so the OS must refuse it.</summary>
    public static (string, string?, bool) TryBreakaway(string host, string assembly)
    {
        var startup = new StartupInfo { Cb = Marshal.SizeOf<StartupInfo>() };
        var commandLine = new StringBuilder("\"" + host + "\" \"" + assembly + "\" sleep 30");
        if (!CreateProcess(host, commandLine, IntPtr.Zero, IntPtr.Zero, false, 0x01000000 | 0x08000000, IntPtr.Zero, null, ref startup, out var info))
        {
            var error = Marshal.GetLastPInvokeError();
            return (error == 5 ? "denied" : "error", "win32:" + error, false);
        }

        TerminateProcess(info.Process, 1);
        CloseHandle(info.Thread);
        CloseHandle(info.Process);
        return ("allowed", null, false);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, object?>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
[System.Text.Json.Serialization.JsonSerializable(typeof(bool))]
internal sealed partial class ProbeJson : System.Text.Json.Serialization.JsonSerializerContext;
