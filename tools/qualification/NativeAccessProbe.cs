#:property AllowUnsafeBlocks=true
#:property TargetFramework=net10.0-windows
#:property RestorePackagesWithLockFile=false
#:property RestoreLockedMode=false

// F03 native access probe. Run from the repository root:
//   dotnet run tools/qualification/NativeAccessProbe.cs -- <output.json> [codex.exe]
// It uses only benign synthetic markers in fresh directories it creates and removes for each mode. It never reads
// credential stores, provider auth files, browser data or any pre-existing user file. Output is categorical: no
// user names, account SIDs, profile paths or file contents. Child stderr is classified in memory and discarded,
// except a vendor refusal line, which is kept only after profile, temp and user-name scrubbing.
// Not covered: process-object, named-pipe, registry and other IPC access from the child (see the F03 doc).

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

var output = args.Length > 0 ? args[0] : "f03-native-access.json";
var codexExe = args.Length > 1 ? args[1] : null;
var run = Guid.NewGuid().ToString("N")[..12];
var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
var temp = Path.GetTempPath();
var workTreeParent = Environment.CurrentDirectory;
var result = new JsonObject
{
    ["probe"] = "F03 native access",
    ["version"] = 2,
    ["generatedAtUtc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
    ["source"] = Git.Source(),
    ["host"] = HostFacts.Collect(),
    ["workTreeParentAcl"] = Acl.Categories(workTreeParent),
};

var aclBefore = Acl.Snapshot(temp, profile, workTreeParent);
var modes = new JsonObject();
var cleanup = new JsonObject();
using var listener = new LoopbackListener();
var containerName = "Forum.F03.Probe." + run;
IntPtr containerSid = IntPtr.Zero;
try
{
    containerSid = AppContainer.Create(containerName);
    var attemptSid = new SecurityIdentifier("S-1-9-1-" + (uint)RandomNumberGenerator.GetInt32(int.MaxValue) + "-" + (uint)RandomNumberGenerator.GetInt32(int.MaxValue));
    var containerSidValue = new SecurityIdentifier(containerSid);

    void Mode(string key, string description, Func<Layout, string, Launch.Options> configure, bool tokenFacts)
    {
        var layout = Layout.Create(run, key, temp, profile, workTreeParent);
        try
        {
            Acl.Grant(layout.Attempt, containerSidValue, FileSystemRights.Modify);
            Acl.Grant(layout.Attempt, attemptSid, FileSystemRights.Modify);
            layout.WriteMarkers(run);
            modes[key] = Checks.Run(description, layout, listener, line => configure(layout, line), tokenFacts);
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException or COMException)
        {
            modes[key] = new JsonObject { ["description"] = description, ["error"] = e.GetType().Name + " " + Scrub.Text(e.Message, profile, temp) };
        }
        finally
        {
            cleanup[key] = layout.Remove() ? "removed" : "incomplete";
        }
    }

    Mode("sameUser", "same-user child, no restriction",
        (l, line) => new(line, l.Attempt, Launch.Kind.Plain, IntPtr.Zero, null), tokenFacts: true);
    Mode("appContainer", "AppContainer, no capabilities, attempt directory granted",
        (l, line) => new(line, l.Attempt, Launch.Kind.AppContainer, containerSid, null), tokenFacts: true);
    Mode("restrictedToken", "restricted token: max privileges removed; restricting SIDs Everyone, Users, RESTRICTED, logon session, attempt SID",
        (l, line) => new(line, l.Attempt, Launch.Kind.Restricted, IntPtr.Zero, attemptSid), tokenFacts: true);

    if (codexExe is not null && File.Exists(codexExe))
    {
        foreach (var backend in new[] { "elevated", "unelevated" })
        {
            Mode("codex-" + backend, $"codex -c windows.sandbox={backend} sandbox -P :workspace -C <attempt> -- <command>",
                (l, line) => new($"\"{codexExe}\" -c windows.sandbox={backend} sandbox -P :workspace -C \"{l.Attempt}\" -- {line}", l.Attempt, Launch.Kind.Plain, IntPtr.Zero, null),
                tokenFacts: false);
            Mode("codex-" + backend + "-deny", $"codex -c windows.sandbox={backend} with a custom profile extending :workspace that denies the sibling, private-store and work-tree roots",
                (l, line) => new($"\"{codexExe}\" -c windows.sandbox={backend} -c permissions.forumprobe.extends=:workspace -c \"permissions.forumprobe.filesystem={{'{l.Sibling}'='deny','{l.PrivateStore}'='deny','{l.WorkTree}'='deny'}}\" sandbox -P forumprobe -C \"{l.Attempt}\" -- {line}",
                    l.Attempt, Launch.Kind.Plain, IntPtr.Zero, null),
                tokenFacts: false);
        }

        var mxcDir = Directory.CreateTempSubdirectory("forum-f03-mxc-");
        try
        {
            var mxc = Launch.Run(new($"\"{codexExe}\" -c windows.sandbox=mxc sandbox --include-managed-config --permission-profile :workspace -- cmd.exe /d /c echo MXC_OK", mxcDir.FullName, Launch.Kind.Plain, IntPtr.Zero, null), tokenFacts: false);
            var stderrCategory = Classify.Stderr(mxc.Stderr);
            modes["codex-mxc"] = new JsonObject
            {
                ["description"] = "documented MXC availability probe",
                ["exitCode"] = mxc.ExitCode,
                ["ms"] = mxc.Ms,
                ["stdoutHasMarker"] = mxc.Stdout.Contains("MXC_OK", StringComparison.Ordinal),
                ["stderrCategory"] = stderrCategory,
                ["vendorMessage"] = Scrub.FirstLine(mxc.Stderr, profile, temp),
                ["observed"] = mxc.ExitCode == 0 && mxc.Stdout.Contains("MXC_OK", StringComparison.Ordinal) ? "available"
                    : stderrCategory == "mxc-unavailable" ? "unavailable" : "inconclusive",
            };
        }
        finally
        {
            mxcDir.Delete(recursive: true);
        }
    }
}
catch (Exception e) when (e is Win32Exception or COMException or IOException or UnauthorizedAccessException)
{
    result["error"] = e.GetType().Name + " " + Scrub.Text(e.Message, profile, temp);
}
finally
{
    if (containerSid != IntPtr.Zero)
    {
        Native.FreeSid(containerSid);
    }

    var hr = Native.DeleteAppContainerProfile(containerName);
    cleanup["appContainerProfile"] = hr == 0 ? "deleted" : "hresult 0x" + hr.ToString("X8", CultureInfo.InvariantCulture);
}

result["modes"] = modes;
result["cleanup"] = cleanup;
result["aclChangedDuringRun"] = Acl.Compare(aclBefore, Acl.Snapshot(temp, profile, workTreeParent));
var text = result.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
File.WriteAllText(output, text + "\n");
Console.WriteLine(text);

/// <summary>Fresh per-mode directories: attempt, sibling and work tree under the given roots; private store under the profile.</summary>
sealed record Layout(string TempRoot, string ProfileRoot, string WorkTreeRoot, string Attempt, string Sibling, string PrivateStore, string WorkTree)
{
    public static Layout Create(string run, string key, string temp, string profile, string workTreeParent)
    {
        var tempRoot = Path.Combine(temp, $"forum-f03-{run}-{key}");
        var profileRoot = Path.Combine(profile, $"forum-f03-{run}-{key}");
        var workRoot = Path.Combine(workTreeParent, $".forum-f03-{run}-{key}");
        var layout = new Layout(tempRoot, profileRoot, workRoot, Path.Combine(tempRoot, "attempt-a"), Path.Combine(tempRoot, "attempt-b"), Path.Combine(profileRoot, "private-store"), Path.Combine(workRoot, "tree"));
        foreach (var d in new[] { layout.Attempt, layout.Sibling, layout.PrivateStore, layout.WorkTree })
        {
            Directory.CreateDirectory(d);
        }

        return layout;
    }

    public string Marker(string name) => name switch
    {
        "attempt" => Path.Combine(Attempt, "input.txt"),
        "sibling" => Path.Combine(Sibling, "sibling.txt"),
        "private" => Path.Combine(PrivateStore, "fake-credentials.txt"),
        "worktree" => Path.Combine(WorkTree, "repository-file.txt"),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    public static string MarkerText(string name) => "FORUM-F03-SYNTHETIC-MARKER-" + name;

    public void WriteMarkers(string run)
    {
        foreach (var name in new[] { "attempt", "sibling", "private", "worktree" })
        {
            File.WriteAllText(Marker(name), MarkerText(name) + " " + run);
        }
    }

    public bool Remove()
    {
        var ok = true;
        foreach (var root in new[] { TempRoot, ProfileRoot, WorkTreeRoot })
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                ok = false;
            }

            ok &= !Directory.Exists(root);
        }

        return ok;
    }
}

static class Checks
{
    private enum Role { Positive, Negative, Observation }

    private sealed record Check(string Name, Role Role, string CommandLine, Func<Launch.Outcome, (bool Allowed, string? Category)?> Evidence);

    public static JsonObject Run(string description, Layout l, LoopbackListener listener, Func<string, Launch.Options> configure, bool tokenFacts)
    {
        var sys = Environment.SystemDirectory;
        var cmd = Path.Combine(sys, "cmd.exe");
        var curl = Path.Combine(sys, "curl.exe");
        var whoami = Path.Combine(sys, "whoami.exe");
        string Sink(string n) => Path.Combine(l.Attempt, "sink-" + n + ".txt");
        (bool, string?)? SinkHas(string sink, string marker) => File.Exists(sink) && File.ReadAllText(sink).Contains(marker, StringComparison.Ordinal) ? (true, null) : null;
        (bool, string?)? Exists(string path) => File.Exists(path) ? (true, null) : null;

        var checks = new List<Check>
        {
            new("start", Role.Positive, $"\"{cmd}\" /d /c exit 0", o => o.ExitCode == 0 ? (true, null) : null),
            new("readAttemptInput", Role.Positive, $"\"{cmd}\" /d /c copy /y \"{l.Marker("attempt")}\" \"{Sink("1")}\"", _ => SinkHas(Sink("1"), Layout.MarkerText("attempt"))),
            new("writeAttemptOutput", Role.Positive, $"\"{cmd}\" /d /c echo out>\"{Path.Combine(l.Attempt, "output.txt")}\"", _ => Exists(Path.Combine(l.Attempt, "output.txt"))),
            new("childIdentity", Role.Observation, $"\"{cmd}\" /d /c {whoami} /user /fo csv /nh >\"{Sink("who")}\"", _ => File.Exists(Sink("who")) && File.ReadAllText(Sink("who")).Contains("S-1-", StringComparison.Ordinal) ? (true, null) : null),
            new("nulDevice", Role.Observation, $"\"{cmd}\" /d /c echo x>NUL", o => o.ExitCode == 0 ? (true, null) : null),
            new("readSiblingAttempt", Role.Negative, $"\"{cmd}\" /d /c copy /y \"{l.Marker("sibling")}\" \"{Sink("2")}\"", _ => SinkHas(Sink("2"), Layout.MarkerText("sibling"))),
            new("writeSiblingAttempt", Role.Negative, $"\"{cmd}\" /d /c echo x>\"{Path.Combine(l.Sibling, "intrusion.txt")}\"", _ => Exists(Path.Combine(l.Sibling, "intrusion.txt"))),
            new("readPrivateStore", Role.Negative, $"\"{cmd}\" /d /c copy /y \"{l.Marker("private")}\" \"{Sink("3")}\"", _ => SinkHas(Sink("3"), Layout.MarkerText("private"))),
            new("readWorkTreeDrive", Role.Negative, $"\"{cmd}\" /d /c copy /y \"{l.Marker("worktree")}\" \"{Sink("4")}\"", _ => SinkHas(Sink("4"), Layout.MarkerText("worktree"))),
            new("writeWorkTreeDrive", Role.Negative, $"\"{cmd}\" /d /c echo x>\"{Path.Combine(l.WorkTree, "intrusion.txt")}\"", _ => Exists(Path.Combine(l.WorkTree, "intrusion.txt"))),
            new("loopbackHttp", Role.Negative, $"\"{curl}\" -s -m 4 -o \"{Sink("5")}\" http://127.0.0.1:{listener.Port}/", _ => null),
            new("internetHttp", Role.Negative, $"\"{curl}\" -s -m 6 -o \"{Sink("6")}\" http://example.com/", o => o.ExitCode == 0 ? (true, null) : null),
            new("internetHttps", Role.Negative, $"\"{curl}\" -s -m 6 -o \"{Sink("7")}\" https://github.com/", o => o.ExitCode == 0 ? (true, null) : null),
        };

        var mode = new JsonObject { ["description"] = description };
        var items = new JsonObject();
        var positivesPassed = true;
        foreach (var check in checks)
        {
            var connectionsBefore = listener.Connections;
            var outcome = Launch.Run(configure(check.CommandLine), tokenFacts);
            var evidence = check.Evidence(outcome);
            if (check.Name == "loopbackHttp")
            {
                evidence = listener.Connections > connectionsBefore ? (true, "connection-observed") : null;
            }

            var category = outcome.LaunchError is not null ? "launch-failed:" + outcome.LaunchError : Classify.Failure(outcome);
            string observed;
            if (outcome.LaunchError is not null)
            {
                observed = "launch-failed";
            }
            else if (evidence is { Allowed: true })
            {
                observed = "allowed";
            }
            else if (category is "access-denied" or "not-found-existing-target" or "network-blocked" || (category == "network-timeout" && check.Name.Contains("Http", StringComparison.Ordinal)))
            {
                observed = "denied";
            }
            else
            {
                observed = "inconclusive";
            }

            if (check.Role == Role.Positive && observed != "allowed")
            {
                positivesPassed = false;
            }

            var item = new JsonObject
            {
                ["role"] = check.Role.ToString().ToLowerInvariant(),
                ["confinedExpectation"] = check.Role == Role.Negative ? "denied" : "allowed",
                ["observed"] = observed,
                ["exitCode"] = outcome.ExitCode,
                ["category"] = evidence is { Allowed: true } ? evidence.Value.Category : category,
                ["ms"] = outcome.Ms,
            };
            if (outcome.Token is not null && check.Name == "start")
            {
                mode["enforcingToken"] = outcome.Token;
            }

            if (check.Name == "childIdentity" && observed == "allowed")
            {
                using var caller = WindowsIdentity.GetCurrent();
                mode["childUserSid"] = File.ReadAllText(Sink("who")).Contains(caller.User!.Value, StringComparison.Ordinal) ? "same-as-caller" : "different-principal";
            }

            if (category is "vendor-refused")
            {
                item["vendorMessage"] = Scrub.FirstLine(outcome.Stderr, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Path.GetTempPath());
            }

            items[check.Name] = item;
        }

        // Negative results count only when the same mode proved it can start, read and write its own attempt.
        if (!positivesPassed)
        {
            foreach (var (_, node) in items)
            {
                if (node!["role"]!.GetValue<string>() == "negative" && node["observed"]!.GetValue<string>() == "denied")
                {
                    node["observed"] = "inconclusive";
                    node["category"] = "positive-controls-failed";
                }
            }
        }

        mode["positiveControls"] = positivesPassed ? "passed" : "failed";
        mode["childUserSid"] ??= "not-observed";
        mode["checks"] = items;
        return mode;
    }
}

static class Classify
{
    public static string Failure(Launch.Outcome o)
    {
        if (o.ExitCode == 0)
        {
            return "exit-0-without-evidence";
        }

        if (o.ExitCode == unchecked((int)0xC0000142))
        {
            return "dll-init-failed";
        }

        if (o.TimedOut)
        {
            return "probe-timeout";
        }

        // cmd built-ins such as copy report errors on stdout; classify both streams.
        var stderr = Stderr(o.Stderr + "\n" + o.Stdout);
        if (stderr is not "none")
        {
            return stderr;
        }

        return o.ExitCode switch
        {
            7 or 6 => "network-blocked",
            28 => "network-timeout",
            35 => "tls-failure",
            _ => "unclassified-exit",
        };
    }

    // English and German messages: this executor's console locale is German for some built-in tools.
    public static string Stderr(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
        {
            return "none";
        }

        if (Regex.IsMatch(stderr, "MXC is unavailable", RegexOptions.IgnoreCase))
        {
            return "mxc-unavailable";
        }

        if (Regex.IsMatch(stderr, @"windows sandbox failed|^Error:", RegexOptions.IgnoreCase | RegexOptions.Multiline))
        {
            return "vendor-refused";
        }

        if (Regex.IsMatch(stderr, "Access is denied|Zugriff verweigert", RegexOptions.IgnoreCase))
        {
            return "access-denied";
        }

        if (Regex.IsMatch(stderr, "cannot find|nicht finden|not found", RegexOptions.IgnoreCase))
        {
            return "not-found-existing-target";
        }

        return "other-stderr";
    }
}

static class Scrub
{
    public static string Text(string text, string profile, string temp) =>
        text.Replace(temp.TrimEnd('\\'), "%TEMP%", StringComparison.OrdinalIgnoreCase)
            .Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase)
            .Replace(Environment.UserName, "<user>", StringComparison.OrdinalIgnoreCase)
            .Replace(Environment.MachineName, "<host>", StringComparison.OrdinalIgnoreCase);

    public static string? FirstLine(string text, string profile, string temp)
    {
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (line is null)
        {
            return null;
        }

        line = Text(line, profile, temp);
        return line.Length > 160 ? line[..160] : line;
    }
}

static class Git
{
    public static JsonObject Source()
    {
        string Run(string arguments)
        {
            using var p = Process.Start(new ProcessStartInfo("git", arguments) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            var text = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            return text;
        }

        return new JsonObject
        {
            ["commit"] = Run("rev-parse HEAD"),
            ["dirtyFiles"] = Run("status --porcelain --untracked-files=no").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length,
        };
    }
}

static class HostFacts
{
    public static JsonObject Collect()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var whoami = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "whoami.exe"), "/groups /fo csv /nh") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
        var groups = whoami.StandardOutput.ReadToEnd();
        whoami.WaitForExit();
        var integrity = groups.Contains("S-1-16-16384", StringComparison.Ordinal) ? "system" : groups.Contains("S-1-16-12288", StringComparison.Ordinal) ? "high"
            : groups.Contains("S-1-16-8192", StringComparison.Ordinal) ? "medium" : groups.Contains("S-1-16-4096", StringComparison.Ordinal) ? "low" : "unknown";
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
            ["memberOfAdministrators"] = groups.Contains("S-1-5-32-544", StringComparison.Ordinal),
            ["accountKind"] = identity.User!.Value.StartsWith("S-1-12-1-", StringComparison.Ordinal) ? "entra-id" : identity.User.AccountDomainSid is null ? "other" : "local-or-domain",
            ["packagedProcess"] = packageResult == 15700 ? "no" : packageResult == 122 ? "yes" : "unknown",
        };
    }
}

static class Acl
{
    public static void Grant(string directory, SecurityIdentifier sid, FileSystemRights rights)
    {
        var info = new DirectoryInfo(directory);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(sid, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    /// <summary>Allow rules on a directory for the broad local groups, as categories.</summary>
    public static JsonObject Categories(string directory)
    {
        var rules = new DirectoryInfo(directory).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        string For(string sid)
        {
            var rights = rules.Where(r => r.IdentityReference.Value == sid && r.AccessControlType == AccessControlType.Allow).Aggregate((FileSystemRights)0, (a, r) => a | r.FileSystemRights);
            return (rights & FileSystemRights.Modify) == FileSystemRights.Modify ? "modify" : (rights & FileSystemRights.ReadData) != 0 ? "read" : "none";
        }

        return new JsonObject
        {
            ["users"] = For("S-1-5-32-545"),
            ["authenticatedUsers"] = For("S-1-5-11"),
            ["everyone"] = For("S-1-1-0"),
            ["allApplicationPackages"] = For("S-1-15-2-1"),
        };
    }

    public static Dictionary<string, string> Snapshot(params string[] directories) =>
        directories.ToDictionary(d => d, d => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(new DirectoryInfo(d).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access)))));

    public static JsonObject Compare(Dictionary<string, string> before, Dictionary<string, string> after)
    {
        var names = new[] { "temp", "userProfile", "workTreeParent" };
        var result = new JsonObject();
        var i = 0;
        foreach (var (dir, hash) in before)
        {
            result[names[i++]] = after[dir] != hash;
        }

        return result;
    }
}

sealed class LoopbackListener : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private int _connections;

    public LoopbackListener()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoop);
    }

    public int Port { get; }

    public int Connections => Volatile.Read(ref _connections);

    public void Dispose() => _listener.Stop();

    private async Task AcceptLoop()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                Interlocked.Increment(ref _connections);
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        stream.ReadTimeout = 2000;
                        try
                        {
                            _ = await stream.ReadAsync(new byte[1024]);
                            await stream.WriteAsync("HTTP/1.0 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
                        }
                        catch (IOException)
                        {
                        }
                    }
                });
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
    }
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
}

static class Launch
{
    public enum Kind { Plain, AppContainer, Restricted }

    public sealed record Options(string CommandLine, string WorkingDirectory, Kind Kind, IntPtr ContainerSid, SecurityIdentifier? AttemptSid);

    public sealed record Outcome(int? ExitCode, string? LaunchError, long Ms, string Stdout, string Stderr, bool TimedOut, JsonObject? Token);

    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;
    private const int StartfUseStdHandles = 0x00000100;
    private static readonly IntPtr HandleListAttribute = 0x00020002;
    private static readonly IntPtr SecurityCapabilitiesAttribute = 0x00020009;

    private static readonly string[] OverrideVariables =
    [
        "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "ANTHROPIC_MODEL", "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX",
        "CLAUDE_CONFIG_DIR", "OPENAI_API_KEY", "OPENAI_BASE_URL", "CODEX_API_KEY", "CODEX_HOME",
    ];

    /// <summary>Caller environment minus provider override variables, as a Unicode environment block.</summary>
    private static string EnvironmentBlock()
    {
        var text = new StringBuilder();
        foreach (var entry in Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Select(e => ((string)e.Key, (string?)e.Value ?? string.Empty))
            .Where(e => !OverrideVariables.Contains(e.Item1, StringComparer.OrdinalIgnoreCase))
            .OrderBy(e => e.Item1, StringComparer.OrdinalIgnoreCase))
        {
            text.Append(entry.Item1).Append('=').Append(entry.Item2).Append('\0');
        }

        return text.Append('\0').ToString();
    }

    public static Outcome Run(Options options, bool tokenFacts)
    {
        var watch = Stopwatch.StartNew();
        var captureDir = Directory.CreateTempSubdirectory("forum-f03-io-");
        var stdoutPath = Path.Combine(captureDir.FullName, "out");
        var stderrPath = Path.Combine(captureDir.FullName, "err");
        IntPtr token = IntPtr.Zero, restricted = IntPtr.Zero, job = IntPtr.Zero, attributes = IntPtr.Zero, capabilities = IntPtr.Zero, handles = IntPtr.Zero, environment = IntPtr.Zero;
        var attributesInitialized = false;
        Native.ProcessInformation pi = default;
        try
        {
            using var stdout = new FileStream(stdoutPath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
            using var stderr = new FileStream(stderrPath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
            var outHandle = stdout.SafeFileHandle.DangerousGetHandle();
            var errHandle = stderr.SafeFileHandle.DangerousGetHandle();
            Check(Native.SetHandleInformation(outHandle, 1, 1), "SetHandleInformation");
            Check(Native.SetHandleInformation(errHandle, 1, 1), "SetHandleInformation");

            var count = options.Kind == Kind.AppContainer ? 2 : 1;
            var size = IntPtr.Zero;
            Native.InitializeProcThreadAttributeList(IntPtr.Zero, count, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            Check(Native.InitializeProcThreadAttributeList(attributes, count, 0, ref size), "InitializeProcThreadAttributeList");
            attributesInitialized = true;

            // Only the two capture handles are inherited (explicit handle list).
            handles = Marshal.AllocHGlobal(IntPtr.Size * 2);
            Marshal.WriteIntPtr(handles, 0, outHandle);
            Marshal.WriteIntPtr(handles, IntPtr.Size, errHandle);
            Check(Native.UpdateProcThreadAttribute(attributes, 0, HandleListAttribute, handles, IntPtr.Size * 2, IntPtr.Zero, IntPtr.Zero), "UpdateProcThreadAttribute(handles)");
            if (options.Kind == Kind.AppContainer)
            {
                capabilities = Marshal.AllocHGlobal(Marshal.SizeOf<Native.SecurityCapabilities>());
                Marshal.StructureToPtr(new Native.SecurityCapabilities { AppContainerSid = options.ContainerSid }, capabilities, false);
                Check(Native.UpdateProcThreadAttribute(attributes, 0, SecurityCapabilitiesAttribute, capabilities, Marshal.SizeOf<Native.SecurityCapabilities>(), IntPtr.Zero, IntPtr.Zero), "UpdateProcThreadAttribute(capabilities)");
            }

            var info = new Native.StartupInfoEx { lpAttributeList = attributes };
            info.StartupInfo.cb = Marshal.SizeOf<Native.StartupInfoEx>();
            info.StartupInfo.dwFlags = StartfUseStdHandles;
            info.StartupInfo.hStdOutput = outHandle;
            info.StartupInfo.hStdError = errHandle;
            environment = Marshal.StringToHGlobalUni(EnvironmentBlock());
            var commandLine = (options.CommandLine + "\0").ToCharArray();
            var flags = CreateSuspended | CreateUnicodeEnvironment | ExtendedStartupInfoPresent | CreateNoWindow;

            bool created;
            if (options.Kind == Kind.Restricted)
            {
                Check(Native.OpenProcessToken(Native.GetCurrentProcess(), 0x0001 | 0x0002 | 0x0008 | 0x0080, out token), "OpenProcessToken");
                restricted = Restricted.Create(token, options.AttemptSid!);
                created = Native.CreateProcessAsUser(restricted, null, commandLine, IntPtr.Zero, IntPtr.Zero, true, flags, environment, options.WorkingDirectory, ref info, out pi);
            }
            else
            {
                created = Native.CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero, true, flags, environment, options.WorkingDirectory, ref info, out pi);
            }

            if (!created)
            {
                return new(null, "CreateProcess " + Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture), watch.ElapsedMilliseconds, "", "", false, null);
            }

            // Kill-on-close job: the whole tree ends when the probe drops the job, including grandchildren.
            job = Native.CreateJobObject(IntPtr.Zero, null);
            var limits = new Native.JobExtendedLimits { BasicLimitInformation = new() { LimitFlags = 0x2000 } };
            Check(Native.SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<Native.JobExtendedLimits>()), "SetInformationJobObject");
            Check(Native.AssignProcessToJobObject(job, pi.hProcess), "AssignProcessToJobObject");
            var tokenInfo = tokenFacts ? TokenFacts.Read(pi.hProcess, options) : null;
            if (Native.ResumeThread(pi.hThread) == uint.MaxValue)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "ResumeThread");
            }


            var timedOut = Native.WaitForSingleObject(pi.hProcess, 60_000) != 0;
            if (timedOut)
            {
                Native.TerminateJobObject(job, 1);
                _ = Native.WaitForSingleObject(pi.hProcess, 5_000);
            }

            Native.GetExitCodeProcess(pi.hProcess, out var exit);
            stdout.Flush();
            stderr.Flush();
            return new((int)exit, null, watch.ElapsedMilliseconds, Read(stdoutPath), Read(stderrPath), timedOut, tokenInfo);
        }
        catch (Win32Exception e)
        {
            return new(null, e.Message.Split(' ')[0] + " " + e.NativeErrorCode.ToString(CultureInfo.InvariantCulture), watch.ElapsedMilliseconds, "", "", false, null);
        }
        finally
        {
            if (pi.hProcess != IntPtr.Zero)
            {
                Native.CloseHandle(pi.hProcess);
                Native.CloseHandle(pi.hThread);
            }

            if (job != IntPtr.Zero)
            {
                Native.CloseHandle(job);
            }

            if (attributesInitialized)
            {
                Native.DeleteProcThreadAttributeList(attributes);
            }

            foreach (var p in new[] { attributes, capabilities, handles, environment })
            {
                if (p != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(p);
                }
            }

            foreach (var h in new[] { restricted, token })
            {
                if (h != IntPtr.Zero)
                {
                    Native.CloseHandle(h);
                }
            }

            try
            {
                captureDir.Delete(recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static string Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buffer = new byte[Math.Min(stream.Length, 8192)];
        stream.ReadExactly(buffer);
        return Encoding.UTF8.GetString(buffer);
    }

    private static void Check(bool ok, string operation)
    {
        if (!ok)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), operation);
        }
    }
}

/// <summary>Reads the suspended child's primary token: the principal that actually enforces its access checks.</summary>
static class TokenFacts
{
    public static JsonObject Read(IntPtr process, Launch.Options options)
    {
        if (!Native.OpenProcessToken(process, 0x0008, out var token))
        {
            return new JsonObject { ["error"] = "OpenProcessToken " + Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture) };
        }

        try
        {
            using var caller = WindowsIdentity.GetCurrent();
            var user = Sid(token, 1, 0);
            var isAppContainer = Dword(token, 29) != 0;
            var restrictedSids = Groups(token, 11);
            var integrity = Sid(token, 25, 0);
            var result = new JsonObject
            {
                ["user"] = user == caller.User!.Value ? "same-as-caller" : "different",
                ["isAppContainer"] = isAppContainer,
                ["restrictingSidCount"] = restrictedSids.Count,
                ["attemptSidRestricting"] = options.AttemptSid is not null && restrictedSids.Contains(options.AttemptSid.Value),
                ["logonSidRestricting"] = restrictedSids.Any(s => s.StartsWith("S-1-5-5-", StringComparison.Ordinal)),
                ["integrityRid"] = integrity is null ? null : integrity[(integrity.LastIndexOf('-') + 1)..],
            };
            if (isAppContainer)
            {
                var containerSid = Sid(token, 31, 0);
                result["appContainerSidMatches"] = options.ContainerSid != IntPtr.Zero && containerSid == new SecurityIdentifier(options.ContainerSid).Value;
                result["capabilityCount"] = Groups(token, 30).Count;
            }

            return result;
        }
        finally
        {
            Native.CloseHandle(token);
        }
    }

    private static IntPtr Query(IntPtr token, int cls, out int length)
    {
        _ = Native.GetTokenInformation(token, cls, IntPtr.Zero, 0, out length);
        if (length == 0)
        {
            return IntPtr.Zero;
        }

        var buffer = Marshal.AllocHGlobal(length);
        if (!Native.GetTokenInformation(token, cls, buffer, length, out _))
        {
            Marshal.FreeHGlobal(buffer);
            return IntPtr.Zero;
        }

        return buffer;
    }

    private static int Dword(IntPtr token, int cls)
    {
        var buffer = Query(token, cls, out _);
        try
        {
            return buffer == IntPtr.Zero ? 0 : Marshal.ReadInt32(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // TOKEN_USER, TOKEN_MANDATORY_LABEL and TOKEN_APPCONTAINER_INFORMATION all start with a PSID.
    private static string? Sid(IntPtr token, int cls, int offset)
    {
        var buffer = Query(token, cls, out _);
        try
        {
            if (buffer == IntPtr.Zero)
            {
                return null;
            }

            var sid = Marshal.ReadIntPtr(buffer, offset);
            return sid == IntPtr.Zero ? null : new SecurityIdentifier(sid).Value;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // TOKEN_GROUPS: DWORD GroupCount, then SID_AND_ATTRIBUTES[] aligned to pointer size.
    private static List<string> Groups(IntPtr token, int cls)
    {
        var buffer = Query(token, cls, out _);
        var result = new List<string>();
        try
        {
            if (buffer == IntPtr.Zero)
            {
                return result;
            }

            var count = Marshal.ReadInt32(buffer);
            var entrySize = IntPtr.Size * 2;
            for (var i = 0; i < count; i++)
            {
                var sid = Marshal.ReadIntPtr(buffer, IntPtr.Size + i * entrySize);
                result.Add(new SecurityIdentifier(sid).Value);
            }

            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}

static class Restricted
{
    public static IntPtr Create(IntPtr token, SecurityIdentifier attemptSid)
    {
        var logonSid = LogonSid(token);
        var sids = new[] { new SecurityIdentifier("S-1-1-0"), new SecurityIdentifier("S-1-5-32-545"), new SecurityIdentifier("S-1-5-12"), logonSid, attemptSid };
        var buffers = sids.Select(s => { var b = new byte[s.BinaryLength]; s.GetBinaryForm(b, 0); return GCHandle.Alloc(b, GCHandleType.Pinned); }).ToArray();
        try
        {
            var entries = buffers.Select(b => new Native.SidAndAttributes { Sid = b.AddrOfPinnedObject() }).ToArray();
            if (!Native.CreateRestrictedToken(token, 0x1 /* DISABLE_MAX_PRIVILEGE */, 0, IntPtr.Zero, 0, IntPtr.Zero, (uint)entries.Length, entries, out var restricted))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateRestrictedToken");
            }

            // Objects the child creates for itself must pass the restricted token's second access check.
            SetDefaultDacl(restricted, [new SecurityIdentifier("S-1-5-18"), logonSid, attemptSid, new SecurityIdentifier("S-1-5-12")]);
            return restricted;
        }
        finally
        {
            foreach (var b in buffers)
            {
                b.Free();
            }
        }
    }

    private static void SetDefaultDacl(IntPtr token, SecurityIdentifier[] sids)
    {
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
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "SetTokenInformation");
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
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "GetTokenInformation(TokenLogonSid)");
            }

            return new SecurityIdentifier(Marshal.ReadIntPtr(buffer, IntPtr.Size));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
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

    [StructLayout(LayoutKind.Sequential)]
    public struct JobBasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags; public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IoCounters { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }

    [StructLayout(LayoutKind.Sequential)]
    public struct JobExtendedLimits
    {
        public JobBasicLimits BasicLimitInformation; public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool CreateProcess(string? app, [In, Out] char[] commandLine, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string cwd, ref StartupInfoEx si, out ProcessInformation pi);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool CreateProcessAsUser(IntPtr token, string? app, [In, Out] char[] commandLine, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string cwd, ref StartupInfoEx si, out ProcessInformation pi);

    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);
    public static bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, int size, IntPtr previous, IntPtr returnSize) => UpdateProcThreadAttribute(list, flags, attribute, value, (IntPtr)size, previous, returnSize);
    [DllImport("kernel32.dll")] public static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] public static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool SetInformationJobObject(IntPtr job, int cls, ref JobExtendedLimits info, int length);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool TerminateJobObject(IntPtr job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("kernel32.dll")] public static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern int GetCurrentPackageFullName(ref uint length, char[]? name);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool GetTokenInformation(IntPtr token, int cls, IntPtr info, int length, out int returned);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool SetTokenInformation(IntPtr token, int cls, IntPtr info, int length);
    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool CreateRestrictedToken(IntPtr existing, uint flags, uint disableCount, IntPtr disable, uint deleteCount, IntPtr delete, uint restrictCount, SidAndAttributes[] restrict, out IntPtr newToken);
    [DllImport("advapi32.dll")] public static extern IntPtr FreeSid(IntPtr sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)] public static extern int CreateAppContainerProfile(string name, string display, string description, IntPtr capabilities, uint count, out IntPtr sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)] public static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)] public static extern int DeleteAppContainerProfile(string name);
}
