using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Forum.Worker.Native;
using Forum.Worker.Staging;
using Forum.Worker.Verifier;

namespace Forum.Worker.Tests;

public sealed record ProbeOp(string Id, string Op, params string[] Arguments);

public sealed record ProbeResult(string Id, string Op, string Outcome, string? Detail, bool Marker);

/// <summary>Runs the synthetic probe inside a fresh attempt (LPAC + Job), or unconfined as a positive control.</summary>
internal sealed class ConfinedProbe : IDisposable
{
    private ConfinedProbe(AppContainerIdentity identity, AttemptWorkspace workspace)
    {
        Identity = identity;
        Workspace = workspace;
    }

    public AppContainerIdentity Identity { get; }

    public AttemptWorkspace Workspace { get; }

    public WorkspaceManifest? Manifest { get; private set; }

    public CleanupResult? Cleanup { get; private set; }

    public static ConfinedProbe Create(NativeEnvironment environment, string? attemptId = null, bool lessPrivileged = true, string? controlledRoot = null, params StagedFile[] extra)
    {
        var id = attemptId ?? NativeEnvironment.NewAttemptId();
        var identity = AppContainerIdentity.Create(id, lessPrivileged, OfflineBuildRecipe.Capabilities);
        var workspace = AttemptWorkspace.Create(controlledRoot ?? environment.ControlledRoot, id, identity.Sid, OfflineBuildRecipe.Areas);
        var probe = new ConfinedProbe(identity, workspace);
        var files = environment.ProbeBinaries.Select(b => NativeEnvironment.Staged("probe/" + b.Key, b.Value, OfflineBuildRecipe.ToolsArea)).ToList();
        files.Add(NativeEnvironment.Staged("input.txt", Encoding.UTF8.GetBytes("FORUM-CANARY-input " + id)));
        files.AddRange(extra);
        probe.Manifest = workspace.Stage(files);
        return probe;
    }

    public string Src(string relative = "") => Path.Join(Workspace.AreaPath(OfflineBuildRecipe.SourceArea), relative);

    public string Tools(string relative = "") => Path.Join(Workspace.AreaPath(OfflineBuildRecipe.ToolsArea), relative);

    /// <summary>Launches the probe binary with a fixed fixture command line through the real launcher.</summary>
    public LaunchOutcome Launch(string[] fixtureArguments, TimeSpan? timeout = null, int maxStdout = 1 << 20, Action<RunningAttempt>? observer = null, Func<TokenFacts, IEnumerable<string>>? admission = null, CancellationToken cancellation = default)
    {
        var host = VerifierHost.Default(Workspace.Root);
        var spec = new LaunchSpec(
            NativeEnvironment.Dotnet,
            ["exec", Tools(@"probe\Fixture.dll"), .. fixtureArguments],
            Src(),
            OfflineBuildRecipe.Environment(host, Workspace),
            timeout ?? TimeSpan.FromSeconds(60),
            maxStdout,
            1 << 20,
            JobLimits.Default);
        return ConfinedLauncher.Run(spec, Identity, cancellation, observer, admission);
    }

    /// <summary>Writes the op list into the read-only tools area (written by the trusted host) and runs it.</summary>
    public (LaunchOutcome Launch, IReadOnlyDictionary<string, ProbeResult> Results) Run(IEnumerable<ProbeOp> ops, Func<TokenFacts, IEnumerable<string>>? admission = null)
    {
        var spec = Tools("ops-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        File.WriteAllLines(spec, ops.Select(o => string.Join('\t', [o.Id, o.Op, .. o.Arguments])));
        var launch = Launch(["probe", spec], admission: admission);
        return (launch, Parse(Encoding.UTF8.GetString(launch.Stdout)));
    }

    public static IReadOnlyDictionary<string, ProbeResult> Parse(string output)
    {
        var results = new Dictionary<string, ProbeResult>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n'))
        {
            var at = line.IndexOf("FORUM-PROBE ", StringComparison.Ordinal);
            if (at < 0)
            {
                continue;
            }

            using var json = JsonDocument.Parse(line[(at + 12)..].Trim());
            var root = json.RootElement;
            var result = new ProbeResult(
                root.GetProperty("id").GetString()!,
                root.GetProperty("op").GetString()!,
                root.GetProperty("outcome").GetString()!,
                root.GetProperty("detail").GetString(),
                root.GetProperty("marker").GetBoolean());
            results[result.Id] = result;
        }

        return results;
    }

    /// <summary>The same probe as the interactive user with no confinement: proves each denial is not a broken op.</summary>
    public static IReadOnlyDictionary<string, ProbeResult> RunUnconfined(NativeEnvironment environment, IEnumerable<ProbeOp> ops)
    {
        var spec = Path.Join(environment.Root, "unconfined-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        File.WriteAllLines(spec, ops.Select(o => string.Join('\t', [o.Id, o.Op, .. o.Arguments])));
        var start = new ProcessStartInfo(NativeEnvironment.Dotnet) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "exec", Path.Join(environment.ProbeDirectory, "Fixture.dll"), "probe", spec })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(60)));
        return Parse(output.Result);
    }

    public CleanupResult Finish()
    {
        Cleanup ??= Workspace.Cleanup(Identity);
        return Cleanup;
    }

    public void Dispose() => Finish();
}

internal static class Outcomes
{
    public static ImmutableSortedDictionary<string, string> Table(IReadOnlyDictionary<string, ProbeResult> results) =>
        results.ToImmutableSortedDictionary(r => r.Key, r => r.Value.Outcome + (r.Value.Marker ? "+marker" : string.Empty), StringComparer.Ordinal);
}
