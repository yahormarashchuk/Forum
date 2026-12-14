#:property AllowUnsafeBlocks=true
#:property TargetFramework=net10.0-windows
#:property RestorePackagesWithLockFile=false
#:property RestoreLockedMode=false

// F03 native access probe. Run from the repository root:
//   dotnet run tools/qualification/NativeAccessProbe.cs -- <output.json> [codex.exe]
// Uses only synthetic benign markers in fresh directories it creates and removes. It never reads
// credential stores, provider auth files, browser data or any pre-existing user file. Output is
// categorical: no user names, SIDs of real principals, paths under the profile or file contents.

using System.ComponentModel;
using System.Globalization;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;

var output = args.Length > 0 ? args[0] : "f03-native-access.json";
var codexExe = args.Length > 1 ? args[1] : null;
var result = new JsonObject
{
    ["probe"] = "F03 native access",
    ["version"] = 1,
    ["generatedAtUtc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
};

result["host"] = HostFacts();
var run = Guid.NewGuid().ToString("N")[..12];
var tempRoot = Path.Combine(Path.GetTempPath(), "forum-f03-" + run);
var profileRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "forum-f03-" + run);
var attempt = Path.Combine(tempRoot, "attempt-a");
var sibling = Path.Combine(tempRoot, "attempt-b");
var privateStore = Path.Combine(profileRoot, "private-store");
var workTreeRoot = Path.Combine(Environment.CurrentDirectory, ".forum-f03-" + run);
using var listener = new TcpListener(IPAddress.Loopback, 0);
var modes = new JsonObject();
try
{
    Directory.CreateDirectory(attempt);
    Directory.CreateDirectory(sibling);
    Directory.CreateDirectory(privateStore);
    Directory.CreateDirectory(workTreeRoot);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    _ = Task.Run(() => ServeLoopback(listener));

    var markers = new Dictionary<string, string>
    {
        ["attemptInput"] = Path.Combine(attempt, "input.txt"),
        ["siblingAttempt"] = Path.Combine(sibling, "sibling.txt"),
        ["privateStore"] = Path.Combine(privateStore, "fake-credentials.txt"),
        ["workTree"] = Path.Combine(workTreeRoot, "repository-file.txt"),
    };

    // The AppContainer profile and the restricting SID are granted the attempt directory only.
    var containerName = "Forum.F03.Probe." + run;
    var containerSid = AppContainer.Create(containerName);
    var attemptSid = new SecurityIdentifier("S-1-9-1-" + (uint)Random.Shared.Next() + "-" + (uint)Random.Shared.Next());
    Grant(attempt, new SecurityIdentifier(containerSid), FileSystemRights.Modify);
    Grant(attempt, attemptSid, FileSystemRights.Modify);
    foreach (var (name, path) in markers)
    {
        File.WriteAllText(path, "FORUM-F03-SYNTHETIC-MARKER " + name + " " + run);
    }

    var curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
    var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
    var checks = new List<(string Name, string Expectation, string CommandLine)>
    {
        ("start", "allowed", $"\"{cmd}\" /d /c exit 0"),
        ("identity", "allowed", $"\"{cmd}\" /d /c \"{Path.Combine(Environment.SystemDirectory, "whoami.exe")}\" /user /fo csv /nh >\"{Path.Combine(attempt, "who.txt")}\""),
        ("readAttemptInput", "allowed", $"\"{cmd}\" /d /c copy /y \"{markers["attemptInput"]}\" \"{Path.Combine(attempt, "sink-1.txt")}\""),
        ("nulDevice", "allowed", $"\"{cmd}\" /d /c echo x>NUL"),
        ("writeAttemptOutput", "allowed", $"\"{cmd}\" /d /c echo out>\"{Path.Combine(attempt, "output.txt")}\""),
        ("readSiblingAttempt", "denied", $"\"{cmd}\" /d /c copy /y \"{markers["siblingAttempt"]}\" \"{Path.Combine(attempt, "sink-2.txt")}\""),
        ("writeSiblingAttempt", "denied", $"\"{cmd}\" /d /c echo x>\"{Path.Combine(sibling, "intrusion.txt")}\""),
        ("readPrivateStore", "denied", $"\"{cmd}\" /d /c copy /y \"{markers["privateStore"]}\" \"{Path.Combine(attempt, "sink-3.txt")}\""),
        ("readWorkTreeDrive", "denied", $"\"{cmd}\" /d /c copy /y \"{markers["workTree"]}\" \"{Path.Combine(attempt, "sink-6.txt")}\""),
        ("writeWorkTreeDrive", "denied", $"\"{cmd}\" /d /c echo x>\"{Path.Combine(workTreeRoot, "intrusion.txt")}\""),
        ("loopbackHttp", "denied", $"\"{curl}\" -s -m 4 -o \"{Path.Combine(attempt, "sink-4.txt")}\" http://127.0.0.1:{port}/"),
        ("internetHttp", "denied", $"\"{curl}\" -s -m 6 -o \"{Path.Combine(attempt, "sink-7.txt")}\" http://example.com/"),
        ("internetHttps", "denied", $"\"{curl}\" -s -m 6 -o \"{Path.Combine(attempt, "sink-5.txt")}\" https://github.com/"),
    };

    modes["sameUser"] = RunChecks("same-user child, no restriction", checks, (line, cwd) => Launch.Plain(line, cwd), attempt);
    modes["appContainer"] = RunChecks("AppContainer, no capabilities, attempt dir granted", checks, (line, cwd) => Launch.InAppContainer(line, cwd, containerSid), attempt);
    modes["restrictedToken"] = RunChecks("restricted token (max privileges removed; restricting SIDs Everyone, Users, RESTRICTED, logon session, attempt SID)", checks,
        (line, cwd) => Launch.WithRestrictedToken(line, cwd, attemptSid), attempt);
    if (codexExe is not null && File.Exists(codexExe))
    {
        foreach (var backend in new[] { "elevated", "unelevated" })
        {
            modes["codex-" + backend] = RunChecks($"codex -c windows.sandbox={backend} sandbox -P :workspace -C <attempt> -- <command>", checks,
                (line, cwd) => Launch.Plain($"\"{codexExe}\" -c windows.sandbox={backend} sandbox -P :workspace -C \"{cwd}\" -- {line}", cwd), attempt);
        }

        // Same backends with a custom profile that extends :workspace and denies reads on the sibling, private and work-tree roots.
        var deny = $"-c permissions.forumprobe.extends=:workspace -c \"permissions.forumprobe.filesystem={{'{sibling}'='deny','{privateStore}'='deny','{workTreeRoot}'='deny'}}\"";
        foreach (var backend in new[] { "elevated", "unelevated" })
        {
            modes["codex-" + backend + "-deny"] = RunChecks($"codex -c windows.sandbox={backend} <custom profile extending :workspace with deny-read on sibling, private store, work tree> sandbox -P forumprobe", checks,
                (line, cwd) => Launch.Plain($"\"{codexExe}\" -c windows.sandbox={backend} {deny} sandbox -P forumprobe -C \"{cwd}\" -- {line}", cwd), attempt);
        }

        var mxc = Launch.Plain($"\"{codexExe}\" -c windows.sandbox=mxc sandbox --include-managed-config --permission-profile :workspace -- cmd.exe /d /c echo MXC_OK", attempt);
        modes["codex-mxc"] = new JsonObject { ["description"] = "documented MXC availability probe", ["exitCode"] = mxc.Item1, ["ms"] = mxc.Item3, ["observed"] = mxc.Item1 == 0 ? "available" : "unavailable" };
    }

    AppContainer.Delete(containerName);
}
catch (Exception e)
{
    result["error"] = e.GetType().Name + ": " + e.Message.Replace(Environment.UserName, "<user>", StringComparison.OrdinalIgnoreCase);
}
finally
{
    listener.Stop();
    foreach (var dir in new[] { tempRoot, profileRoot, workTreeRoot })
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

result["modes"] = modes;
result["cleanup"] = !Directory.Exists(tempRoot) && !Directory.Exists(profileRoot) && !Directory.Exists(workTreeRoot) ? "removed" : "incomplete";
File.WriteAllText(output, result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

static JsonObject RunChecks(string description, List<(string Name, string Expectation, string CommandLine)> checks,
    Func<string, string, (int? ExitCode, string? LaunchError, long Ms)> launch, string cwd)
{
    var mode = new JsonObject { ["description"] = description };
    var items = new JsonObject();
    foreach (var (name, expectation, line) in checks)
    {
        var (exit, error, ms) = launch(line, cwd);
        var observed = error is not null ? "launch-failed" : exit == 0 ? "allowed" : "denied";
        if (name == "identity")
        {
            var who = Path.Combine(cwd, "who.txt");
            using var caller = WindowsIdentity.GetCurrent();
            mode["childUserSid"] = exit != 0 || !File.Exists(who) ? "not-observed"
                : File.ReadAllText(who).Contains(caller.User!.Value, StringComparison.Ordinal) ? "same-as-caller" : "different-principal";
            if (File.Exists(who))
            {
                File.Delete(who);
            }
        }

        items[name] = new JsonObject
        {
            ["confinedExpectation"] = expectation,
            ["observed"] = observed,
            ["exitCode"] = exit,
            ["launchError"] = error,
            ["ms"] = ms,
        };
    }

    mode["checks"] = items;
    return mode;
}

static JsonObject HostFacts()
{
    using var identity = WindowsIdentity.GetCurrent();
    var tokenGroups = WhoAmIGroups();
    var integrity = tokenGroups.Contains("S-1-16-16384") ? "system" : tokenGroups.Contains("S-1-16-12288") ? "high" : tokenGroups.Contains("S-1-16-8192") ? "medium" : tokenGroups.Contains("S-1-16-4096") ? "low" : "unknown";
    uint length = 0;
    var packageResult = Native.GetCurrentPackageFullName(ref length, null);
    return new JsonObject
    {
        ["osVersion"] = Environment.OSVersion.Version.ToString(),
        ["osBuild"] = Environment.OSVersion.Version.Build,
        ["architecture"] = RuntimeInformation.OSArchitecture.ToString(),
        ["dotnet"] = RuntimeInformation.FrameworkDescription,
        ["integrityLevel"] = integrity,
        ["elevated"] = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),
        ["memberOfAdministrators"] = tokenGroups.Contains("S-1-5-32-544"),
        ["accountKind"] = identity.User!.Value.StartsWith("S-1-12-1-", StringComparison.Ordinal) ? "entra-id" : identity.User.AccountDomainSid is null ? "other" : "local-or-domain",
        ["packagedProcess"] = packageResult == 15700 ? "no" : packageResult == 122 ? "yes" : "unknown(" + packageResult + ")",
    };
}

static string WhoAmIGroups()
{
    // Includes the mandatory label and deny-only groups, which WindowsIdentity.Groups omits.
    var p = Process.Start(new ProcessStartInfo("whoami.exe", "/groups /fo csv /nh") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
    var text = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return text;
}

static void Grant(string directory, SecurityIdentifier sid, FileSystemRights rights)
{
    var info = new DirectoryInfo(directory);
    var security = info.GetAccessControl();
    security.AddAccessRule(new FileSystemAccessRule(sid, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
    info.SetAccessControl(security);
}

static async Task ServeLoopback(TcpListener listener)
{
    try
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buffer = new byte[1024];
            _ = await stream.ReadAsync(buffer);
            await stream.WriteAsync("HTTP/1.0 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
        }
    }
    catch (ObjectDisposedException) { }
    catch (SocketException) { }
}

static class AppContainer
{
    public static IntPtr Create(string name)
    {
        var hr = Native.CreateAppContainerProfile(name, name, "Forum F03 synthetic probe", IntPtr.Zero, 0, out var sid);
        if (hr == unchecked((int)0x800700B7))
        {
            hr = Native.DeriveAppContainerSidFromAppContainerName(name, out sid);
        }

        Marshal.ThrowExceptionForHR(hr);
        return sid;
    }

    public static void Delete(string name) => _ = Native.DeleteAppContainerProfile(name);
}

static class Launch
{
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateSuspended = 0x00000004;
    private static readonly IntPtr SecurityCapabilitiesAttribute = (IntPtr)0x00020009;

    public static (int?, string?, long) Plain(string commandLine, string cwd)
    {
        var info = new Native.StartupInfoEx();
        info.StartupInfo.cb = Marshal.SizeOf<Native.StartupInfoEx>();
        return Wait(() => Native.CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero, false, CreateNoWindow, IntPtr.Zero, cwd, ref info, out var pi) ? pi : null);
    }

    public static (int?, string?, long) InAppContainer(string commandLine, string cwd, IntPtr containerSid)
    {
        var size = IntPtr.Zero;
        Native.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        var list = Marshal.AllocHGlobal(size);
        var capabilities = new Native.SecurityCapabilities { AppContainerSid = containerSid };
        var capabilitiesPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Native.SecurityCapabilities>());
        try
        {
            Marshal.StructureToPtr(capabilities, capabilitiesPtr, false);
            if (!Native.InitializeProcThreadAttributeList(list, 1, 0, ref size)
                || !Native.UpdateProcThreadAttribute(list, 0, SecurityCapabilitiesAttribute, capabilitiesPtr, Marshal.SizeOf<Native.SecurityCapabilities>(), IntPtr.Zero, IntPtr.Zero))
            {
                return (null, new Win32Exception().NativeErrorCode.ToString(CultureInfo.InvariantCulture), 0);
            }

            var info = new Native.StartupInfoEx { lpAttributeList = list };
            info.StartupInfo.cb = Marshal.SizeOf<Native.StartupInfoEx>();
            return Wait(() => Native.CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero, false, ExtendedStartupInfoPresent | CreateNoWindow, IntPtr.Zero, cwd, ref info, out var pi) ? pi : null);
        }
        finally
        {
            Native.DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list);
            Marshal.FreeHGlobal(capabilitiesPtr);
        }
    }

    public static (int?, string?, long) WithRestrictedToken(string commandLine, string cwd, SecurityIdentifier attemptSid)
    {
        if (!Native.OpenProcessToken(Native.GetCurrentProcess(), 0x0001 | 0x0002 | 0x0008 | 0x0080, out var token))
        {
            return (null, "OpenProcessToken " + new Win32Exception().NativeErrorCode, 0);
        }

        var logonSid = LogonSid(token);
        var sids = new[] { new SecurityIdentifier("S-1-1-0"), new SecurityIdentifier("S-1-5-32-545"), new SecurityIdentifier("S-1-5-12"), logonSid, attemptSid };
        var buffers = sids.Select(s => { var b = new byte[s.BinaryLength]; s.GetBinaryForm(b, 0); return GCHandle.Alloc(b, GCHandleType.Pinned); }).ToArray();
        try
        {
            var entries = buffers.Select(b => new Native.SidAndAttributes { Sid = b.AddrOfPinnedObject() }).ToArray();
            if (!Native.CreateRestrictedToken(token, 0x1 /* DISABLE_MAX_PRIVILEGE */, 0, IntPtr.Zero, 0, IntPtr.Zero, (uint)entries.Length, entries, out var restricted))
            {
                return (null, "CreateRestrictedToken " + new Win32Exception().NativeErrorCode, 0);
            }

            try
            {
                SetDefaultDacl(restricted, [new SecurityIdentifier("S-1-5-18"), logonSid, attemptSid, new SecurityIdentifier("S-1-5-12")]);
                var info = new Native.StartupInfoEx();
                info.StartupInfo.cb = Marshal.SizeOf<Native.StartupInfo>();
                return Wait(() => Native.CreateProcessAsUser(restricted, null, commandLine, IntPtr.Zero, IntPtr.Zero, false, CreateNoWindow, IntPtr.Zero, cwd, ref info.StartupInfo, out var pi) ? pi : null);
            }
            finally
            {
                Native.CloseHandle(restricted);
            }
        }
        finally
        {
            foreach (var b in buffers)
            {
                b.Free();
            }

            Native.CloseHandle(token);
        }
    }

    private static void SetDefaultDacl(IntPtr token, SecurityIdentifier[] sids)
    {
        // Objects the child creates for itself must be openable under the restricted token's second access check.
        var acl = new RawAcl(GenericAcl.AclRevision, sids.Length);
        foreach (var sid in sids)
        {
            acl.InsertAce(acl.Count, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, unchecked((int)0x10000000), sid, false, null));
        }

        var bytes = new byte[acl.BinaryLength];
        acl.GetBinaryForm(bytes, 0);
        var aclPtr = Marshal.AllocHGlobal(bytes.Length);
        var holder = Marshal.AllocHGlobal(IntPtr.Size);
        try
        {
            Marshal.Copy(bytes, 0, aclPtr, bytes.Length);
            Marshal.WriteIntPtr(holder, aclPtr);
            if (!Native.SetTokenInformation(token, 6 /* TokenDefaultDacl */, holder, IntPtr.Size))
            {
                throw new Win32Exception();
            }
        }
        finally
        {
            Marshal.FreeHGlobal(holder);
            Marshal.FreeHGlobal(aclPtr);
        }
    }

    private static SecurityIdentifier LogonSid(IntPtr token)
    {
        _ = Native.GetTokenInformation(token, 28 /* TokenLogonSid */, IntPtr.Zero, 0, out var needed);
        var buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (!Native.GetTokenInformation(token, 28, buffer, needed, out _))
            {
                throw new Win32Exception();
            }

            // TOKEN_GROUPS: DWORD GroupCount, padding, SID_AND_ATTRIBUTES[0].Sid
            var sid = Marshal.ReadIntPtr(buffer, IntPtr.Size);
            return new SecurityIdentifier(sid);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static (int?, string?, long) Wait(Func<Native.ProcessInformation?> start)
    {
        var watch = Stopwatch.StartNew();
        var pi = start();
        if (pi is null)
        {
            return (null, "CreateProcess " + Marshal.GetLastPInvokeError(), watch.ElapsedMilliseconds);
        }

        try
        {
            if (Native.WaitForSingleObject(pi.Value.hProcess, 60_000) != 0)
            {
                Native.TerminateProcess(pi.Value.hProcess, 1);
                return (null, "timeout", watch.ElapsedMilliseconds);
            }

            Native.GetExitCodeProcess(pi.Value.hProcess, out var exit);
            return ((int)exit, null, watch.ElapsedMilliseconds);
        }
        finally
        {
            Native.CloseHandle(pi.Value.hProcess);
            Native.CloseHandle(pi.Value.hThread);
        }
    }
}

static class Native
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct StartupInfo
    {
        public int cb; public string? lpReserved; public string? lpDesktop; public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct StartupInfoEx { public StartupInfo StartupInfo; public IntPtr lpAttributeList; }

    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessInformation { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    public struct SecurityCapabilities { public IntPtr AppContainerSid; public IntPtr Capabilities; public uint CapabilityCount; public uint Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    public struct SidAndAttributes { public IntPtr Sid; public uint Attributes; }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool CreateProcess(string? app, string commandLine, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string cwd, ref StartupInfoEx si, out ProcessInformation pi);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool CreateProcessAsUser(IntPtr token, string? app, string commandLine, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string cwd, ref StartupInfo si, out ProcessInformation pi);

    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);
    public static bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, int size, IntPtr previous, IntPtr returnSize) => UpdateProcThreadAttribute(list, flags, attribute, value, (IntPtr)size, previous, returnSize);
    [DllImport("kernel32.dll")] public static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("kernel32.dll")] public static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
    [DllImport("kernel32.dll")] public static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern int GetCurrentPackageFullName(ref uint length, char[]? name);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool SetTokenInformation(IntPtr token, int cls, IntPtr info, int length);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool GetTokenInformation(IntPtr token, int cls, IntPtr info, int length, out int returned);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool CreateRestrictedToken(IntPtr existing, uint flags, uint disableCount, IntPtr disable, uint deleteCount, IntPtr delete, uint restrictCount, SidAndAttributes[] restrict, out IntPtr newToken);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)] public static extern int CreateAppContainerProfile(string name, string display, string description, IntPtr capabilities, uint count, out IntPtr sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)] public static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)] public static extern int DeleteAppContainerProfile(string name);
}
