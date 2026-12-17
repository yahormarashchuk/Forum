using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Forum.Worker.Native;
using Forum.Worker.Staging;

namespace Forum.Worker.Verifier;

/// <summary>Host-side settings for the verifier. Comes from the trusted launcher, never from a request.</summary>
internal sealed record VerifierHost(string ControlledRoot, string DotnetExecutable, string SdkVersion)
{
    public static VerifierHost Default(string controlledRoot) =>
        new(controlledRoot, Path.Join(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"), "10.0.404");
}

/// <summary>Bounds for one verifier run, chosen by the host.</summary>
internal sealed record VerifierLimits(TimeSpan Timeout, int MaxStdoutBytes, int MaxStderrBytes, JobLimits Job)
{
    public static VerifierLimits Default { get; } = new(TimeSpan.FromMinutes(5), 1 << 20, 1 << 20, JobLimits.Default);
}

internal sealed record VerifierRequest(string AttemptId, string ProjectPath, IReadOnlyCollection<StagedFile> Sources, IReadOnlyCollection<StagedFile> Feed, VerifierLimits Limits);

internal sealed record VerifierSpans(TimeSpan Staging, TimeSpan JobLaunch, TimeSpan? StartupToFirstOutput, TimeSpan Run, TimeSpan ProcessExit, TimeSpan Cleanup);

internal sealed record VerifierResult(
    string Recipe,
    string Status,
    LaunchOutcome? Launch,
    WorkspaceManifest? Manifest,
    WorkspaceSnapshot? Snapshot,
    CleanupResult? Cleanup,
    string? DotnetDigest,
    VerifierSpans? Spans,
    string? FailureCode);

/// <summary>
/// The single closed build recipe: restore and build one staged project offline with a pinned SDK, a generated
/// NuGet configuration whose only source is the staged feed, no build servers or node reuse, inside a fresh LPAC
/// with the <c>registryRead</c> capability only. No argument, executable or path comes from the request.
/// </summary>
internal static class OfflineBuildRecipe
{
    public const string Id = "dotnet-build-offline-v1";

    /// <summary>The only capability: .NET reads time-zone data from HKLM at startup. No network capability.</summary>
    public static readonly ImmutableArray<string> Capabilities = ["registryRead"];

    public const string SourceArea = "src";
    public const string ToolsArea = "tools";
    public const string HomeArea = "home";
    public const string TempArea = "tmp";

    public static readonly ImmutableArray<WorkspaceArea> Areas =
    [
        new(SourceArea, AreaAccess.Modify),
        new(ToolsArea, AreaAccess.ReadExecute),
        new(HomeArea, AreaAccess.Modify),
        new(TempArea, AreaAccess.Modify),
    ];

    /// <summary>Paths the Worker itself writes into the source area; a request may not stage them.</summary>
    public static readonly ImmutableHashSet<string> ReservedSourcePaths =
        ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "global.json");

    public static VerifierResult Run(VerifierHost host, VerifierRequest request, CancellationToken cancellation, Action<RunningAttempt>? observer = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(request);
        var projectReason = StagedPath.Reject(request.ProjectPath)
            ?? (request.ProjectPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ? null : "EXTENSION");
        if (projectReason is not null)
        {
            return Failed("PROJECT_PATH_INVALID:" + projectReason);
        }

        if (!request.Sources.Any(s => string.Equals(s.Path, request.ProjectPath, StringComparison.Ordinal)))
        {
            return Failed("PROJECT_NOT_STAGED");
        }

        if (request.Sources.FirstOrDefault(s => ReservedSourcePaths.Contains(s.Path)) is { } reserved)
        {
            return Failed("PATH_RESERVED:" + reserved.Path);
        }

        if (request.Feed.Any(f => f.Path.Contains('/', StringComparison.Ordinal) || !f.Path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)))
        {
            return Failed("FEED_ENTRY_INVALID");
        }

        var dotnetDigest = VerifyDotnet(host.DotnetExecutable);
        if (dotnetDigest is null)
        {
            return Failed("DOTNET_UNAVAILABLE");
        }

        if (!AttemptWorkspace.IsValidAttemptId(request.AttemptId))
        {
            return Failed("ATTEMPT_ID_INVALID");
        }

        var clock = Stopwatch.StartNew();
        AppContainerIdentity identity;
        try
        {
            identity = AppContainerIdentity.Create(request.AttemptId, lessPrivileged: true, Capabilities);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return Failed("APPCONTAINER_UNAVAILABLE");
        }

        AttemptWorkspace? workspace = null;
        try
        {
            workspace = AttemptWorkspace.Create(host.ControlledRoot, request.AttemptId, identity.Sid, Areas);
            var files = new List<StagedFile>(request.Sources.Select(s => s with { Area = SourceArea }));
            files.AddRange(request.Feed.Select(f => f with { Area = ToolsArea, Path = "feed/" + f.Path }));
            files.AddRange(Generated(host, workspace));
            var manifest = workspace.Stage(files);
            if (request.Feed.Count == 0)
            {
                Directory.CreateDirectory(Path.Join(workspace.AreaPath(ToolsArea), "feed"));
            }

            var staging = clock.Elapsed;
            var spec = Launch(host, workspace, request);
            var launch = ConfinedLauncher.Run(spec, identity, cancellation, observer);

            var snapshot = launch.RemainingAfterTeardown == 0 ? workspace.Snapshot() : null;
            var cleanupClock = Stopwatch.StartNew();
            var cleanup = launch.RemainingAfterTeardown == 0 ? workspace.Cleanup(identity) : workspace.Quarantine(identity, "JOB_NOT_EMPTY");
            var status = launch switch
            {
                { Status: LaunchStatus.Refused } => "refused",
                { RemainingAfterTeardown: > 0 } => "teardown_incomplete",
                { Status: LaunchStatus.Exited, ExitCode: 0 } when snapshot is { Clean: true } && snapshot.Changes.All(c => c.Kind == ChangeKind.Added) => "passed",
                { Status: LaunchStatus.Exited, ExitCode: 0 } => "workspace_violation",
                { Status: LaunchStatus.Exited } => "failed",
                { Status: LaunchStatus.TimedOut } => "timeout",
                { Status: LaunchStatus.Cancelled } => "cancelled",
                _ => "output_limit",
            };
            var spans = new VerifierSpans(staging, launch.Spans.JobLaunch, launch.Spans.StartupToFirstOutput, launch.Spans.Run, launch.Spans.Teardown, cleanupClock.Elapsed);
            return new VerifierResult(Id, status, launch, manifest, snapshot, cleanup, dotnetDigest, spans, null);
        }
        catch (StagingException e)
        {
            var cleanup = workspace?.Cleanup(identity);
            identity.Dispose();
            return Failed(e.Code) with { Cleanup = cleanup };
        }
        catch
        {
            workspace?.Cleanup(identity);
            identity.Dispose();
            throw;
        }
    }

    private static VerifierResult Failed(string code) => new(Id, "rejected", null, null, null, null, null, null, code);

    private static IEnumerable<StagedFile> Generated(VerifierHost host, AttemptWorkspace workspace)
    {
        var globalJson = "{\n  \"sdk\": {\n    \"version\": \"" + host.SdkVersion + "\",\n    \"rollForward\": \"disable\",\n    \"allowPrerelease\": false\n  }\n}\n";
        var feed = Path.Join(workspace.AreaPath(ToolsArea), "feed");
        var nugetConfig = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<configuration>\n  <packageSources>\n    <clear />\n    <add key=\"staged\" value=\""
            + System.Security.SecurityElement.Escape(feed) + "\" />\n  </packageSources>\n  <config>\n    <add key=\"signatureValidationMode\" value=\"accept\" />\n  </config>\n</configuration>\n";
        yield return File(SourceArea, "global.json", globalJson);
        yield return File(ToolsArea, "nuget.config", nugetConfig);
    }

    private static StagedFile File(string area, string path, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return new StagedFile(area, path, bytes, AttemptWorkspace.Digest(bytes));
    }

    private static LaunchSpec Launch(VerifierHost host, AttemptWorkspace workspace, VerifierRequest request)
    {
        var source = workspace.AreaPath(SourceArea);
        var tools = workspace.AreaPath(ToolsArea);
        string[] arguments =
        [
            "build",
            StagedPath.ToNative(source, request.ProjectPath),
            "--configuration", "Release",
            "--configfile", Path.Join(tools, "nuget.config"),
            "--disable-build-servers",
            "-nodeReuse:false",
            "-maxCpuCount:1",
            "-p:UseSharedCompilation=false",
            "-p:RestoreNoHttpCache=true",
            "-clp:NoSummary",
        ];
        return new LaunchSpec(host.DotnetExecutable, [.. arguments], source, Environment(host, workspace),
            request.Limits.Timeout, request.Limits.MaxStdoutBytes, request.Limits.MaxStderrBytes, request.Limits.Job);
    }

    /// <summary>A minimal, nonsecret environment: no user profile, proxy, credential, telemetry or SDK override variables.</summary>
    internal static ImmutableSortedDictionary<string, string> Environment(VerifierHost host, AttemptWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(workspace);
        var home = workspace.AreaPath(HomeArea);
        var temp = workspace.AreaPath(TempArea);
        var system = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows);
        var dotnetRoot = Path.GetDirectoryName(host.DotnetExecutable)!;

        return ImmutableSortedDictionary.CreateRange(StringComparer.OrdinalIgnoreCase, new Dictionary<string, string>
        {
            ["SystemRoot"] = system,
            ["windir"] = system,
            ["SystemDrive"] = Path.GetPathRoot(system)!.TrimEnd('\\'),
            ["ComSpec"] = Path.Join(system, "System32", "cmd.exe"),
            ["PATH"] = dotnetRoot + ";" + Path.Join(system, "System32"),
            ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
            ["TEMP"] = temp,
            ["TMP"] = temp,
            ["USERPROFILE"] = home,
            ["HOMEDRIVE"] = Path.GetPathRoot(home)!.TrimEnd('\\'),
            ["HOMEPATH"] = home[2..],
            ["APPDATA"] = home,
            ["LOCALAPPDATA"] = home,
            ["ProgramData"] = home,
            ["ProgramFiles"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles),
            ["NUMBER_OF_PROCESSORS"] = System.Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture),
            ["PROCESSOR_ARCHITECTURE"] = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "ARM64" : "AMD64",
            ["OS"] = "Windows_NT",
            ["DOTNET_CLI_HOME"] = home,
            ["NUGET_PACKAGES"] = Path.Join(home, ".nuget", "packages"),
            ["NUGET_HTTP_CACHE_PATH"] = Path.Join(home, "http-cache"),
            ["NUGET_PLUGINS_CACHE_PATH"] = Path.Join(home, "plugins-cache"),
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
            ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false",
            ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false",
            ["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "1",
            ["DOTNET_CLI_UI_LANGUAGE"] = "en",
            ["DOTNET_MULTILEVEL_LOOKUP"] = "0",
            ["MSBUILDDISABLENODEREUSE"] = "1",
            ["MSBUILDNOINPROCNODE"] = "0",
            ["UseSharedCompilation"] = "false",
        });
    }

    /// <summary>The host executable must be an absolute, regular, non-link file. Returns its digest for evidence.</summary>
    private static string? VerifyDotnet(string path)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            return null;
        }

        var info = new FileInfo(path);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return null;
        }

        using var stream = info.OpenRead();
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
