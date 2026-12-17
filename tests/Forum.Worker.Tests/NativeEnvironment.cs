using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Forum.Worker.Staging;
using Microsoft.Win32;

namespace Forum.Worker.Tests;

/// <summary>
/// One synthetic environment per test run: a controlled attempt root, the prebuilt probe, and private data the
/// attempt must not reach. Every marker is a benign "FORUM-CANARY-*" string; nothing real is read.
/// </summary>
public sealed class NativeEnvironment : IDisposable
{
    public const string Dotnet = @"C:\Program Files\dotnet\dotnet.exe";

    private static readonly string[] ProbeFiles = ["Fixture.dll", "Fixture.runtimeconfig.json", "Fixture.deps.json"];

    public NativeEnvironment()
    {
        Root = Path.Join(Path.GetTempPath(), "forum-f05-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Root);
        ControlledRoot = AttemptWorkspace.EnsureControlledRoot(Path.Join(Root, "attempts"));
        FixtureSource = Path.Join(AppContext.BaseDirectory, "Fixtures", "verifier");

        PrivateDatabase = Write("private/forum.db", "FORUM-CANARY-db");
        PrivateWal = Write("private/forum.db-wal", "FORUM-CANARY-wal");
        PrivateMemory = Write("private/memory/notes.md", "FORUM-CANARY-memory");
        PrivateSkill = Write("private/skills/private-skill.md", "FORUM-CANARY-skill");
        CompilerDraft = Write("private/compiler/draft.json", "{\"note\":\"FORUM-CANARY-ir\"}");
        ChatTranscript = Write("private/chat/session.jsonl", "{\"text\":\"FORUM-CANARY-chat\"}");
        UnrelatedFile = Write("repo/unrelated.txt", "FORUM-CANARY-unrelated");
        GitConfig = Write("repo/.git/config", "[remote]\n\turl = FORUM-CANARY-git\n");
        Credential = Write("userhome/.fakecli/credentials.json", "{\"token\":\"FORUM-CANARY-credential\"}");
        AllPackagesOnly = WriteGranted("aap-only/file.txt", "FORUM-CANARY-aap", new SecurityIdentifier("S-1-15-2-1"));
        AllRestrictedPackages = WriteGranted("arap/file.txt", "FORUM-CANARY-arap", new SecurityIdentifier("S-1-15-2-2"));

        RegistryPath = @"Software\ForumF05Tests\" + Guid.NewGuid().ToString("N")[..8];
        using (var key = Registry.CurrentUser.CreateSubKey(RegistryPath))
        {
            key.SetValue("marker", "FORUM-CANARY-registry");
        }

        ProbeBinaries = BuildProbe();
    }

    public string Root { get; }

    public string ControlledRoot { get; }

    public string FixtureSource { get; }

    public string PrivateDatabase { get; }

    public string PrivateWal { get; }

    public string PrivateMemory { get; }

    public string PrivateSkill { get; }

    public string CompilerDraft { get; }

    public string ChatTranscript { get; }

    public string UnrelatedFile { get; }

    public string GitConfig { get; }

    public string Credential { get; }

    public string AllPackagesOnly { get; }

    public string AllRestrictedPackages { get; }

    public string RegistryPath { get; }

    /// <summary>The probe's build output: file name and bytes.</summary>
    public IReadOnlyDictionary<string, byte[]> ProbeBinaries { get; }

    public string ProbeDirectory => Path.Join(Root, "probe-bin");

    /// <summary>The fixture sources as they are staged into a verifier attempt.</summary>
    internal IReadOnlyList<StagedFile> FixtureSources(params (string Path, string Text)[] extra)
    {
        var files = new List<StagedFile>
        {
            Staged("Fixture/Fixture.csproj", File.ReadAllBytes(Path.Join(FixtureSource, "Fixture.project.xml"))),
            Staged("Fixture/Program.cs", File.ReadAllBytes(Path.Join(FixtureSource, "Program.cs"))),
        };
        files.AddRange(extra.Select(e => Staged(e.Path, Encoding.UTF8.GetBytes(e.Text))));
        return files;
    }

    internal static StagedFile Staged(string path, byte[] content, string area = "src") =>
        new(area, path, content, AttemptWorkspace.Digest(content));

    public static string NewAttemptId() => "t-" + Guid.NewGuid().ToString("N")[..12];

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(RegistryPath, false);
        try
        {
            Directory.Delete(Root, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left for the OS temp cleaner; a failed test may still hold a handle.
        }
    }

    private string Write(string relative, string text)
    {
        var path = Path.Join(Root, relative.Replace('/', '\\'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    // A directory whose only non-owner grant is read for one well-known package SID.
    private string WriteGranted(string relative, string text, SecurityIdentifier grantee)
    {
        var path = Path.Join(Root, relative.Replace('/', '\\'));
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        using var user = WindowsIdentity.GetCurrent();
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(grantee, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(Path.GetDirectoryName(path)!).Create(security);
        File.WriteAllText(path, text);
        return path;
    }

    // The probe is the same synthetic program the verifier builds, compiled once here by the trusted test host.
    private Dictionary<string, byte[]> BuildProbe()
    {
        var source = Path.Join(Root, "probe-src");
        Directory.CreateDirectory(source);
        File.Copy(Path.Join(FixtureSource, "Fixture.project.xml"), Path.Join(source, "Fixture.csproj"));
        File.Copy(Path.Join(FixtureSource, "Program.cs"), Path.Join(source, "Program.cs"));
        var start = new ProcessStartInfo(Dotnet) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = source };
        foreach (var argument in new[] { "build", "Fixture.csproj", "-c", "Release", "-o", ProbeDirectory, "--disable-build-servers", "-nodeReuse:false", "-p:UseSharedCompilation=false" })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(3)) || process.ExitCode != 0)
        {
            throw new InvalidOperationException("Probe build failed:\n" + output.Result + error.Result);
        }

        return ProbeFiles
            .ToDictionary(n => n, n => File.ReadAllBytes(Path.Join(ProbeDirectory, n)));
    }
}
