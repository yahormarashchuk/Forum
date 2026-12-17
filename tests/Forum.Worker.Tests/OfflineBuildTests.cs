using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Forum.Worker.Staging;
using Forum.Worker.Verifier;

namespace Forum.Worker.Tests;

/// <summary>The closed recipe end to end: stage, restore/build offline inside the LPAC, snapshot, clean up.</summary>
public sealed class OfflineBuildTests(NativeEnvironment environment)
{
    private VerifierHost Host => VerifierHost.Default(environment.ControlledRoot);

    [Fact]
    public void ACleanOfflineBuildPassesInsideTheVerifierProfile()
    {
        var result = Run(environment.FixtureSources());

        Assert.True(result.Status == "passed", Describe(result));
        var launch = result.Launch!;
        Assert.Empty(launch.Violations);
        Assert.True(launch.Token!.IsLessPrivilegedAppContainer);
        Assert.Equal(0u, launch.RemainingAfterTeardown);
        Assert.Contains(result.Snapshot!.Changes, c => c is { Kind: ChangeKind.Added, Area: "src", Path: "Fixture/bin/Release/net10.0/Fixture.dll" });
        Assert.Empty(result.Snapshot.Changes.Where(c => c.Kind != ChangeKind.Added));
        Assert.True(result.Cleanup!.Removed);
        Assert.Equal(0, result.Cleanup.ProfileDeleteResult);
        Assert.False(Directory.Exists(Path.Join(environment.ControlledRoot, result.Manifest!.AttemptId)));

        var spans = result.Spans!;
        Evidence.Write("f05-offline-build.json", new JsonObject
        {
            ["recipe"] = result.Recipe,
            ["status"] = result.Status,
            ["sdk"] = Host.SdkVersion,
            ["dotnetDigest"] = result.DotnetDigest,
            ["token"] = AccessMatrixTests.TokenNode(launch.Token),
            ["manifest"] = new JsonObject
            {
                ["digest"] = result.Manifest.Digest,
                ["entries"] = new JsonArray([.. result.Manifest.Entries.Select(e => (JsonNode)new JsonObject { ["area"] = e.Area, ["path"] = e.Path, ["size"] = e.Size, ["digest"] = e.Digest })]),
                ["areaSddl"] = new JsonObject(result.Manifest.AreaSddl.Select(a => KeyValuePair.Create(a.Key, (JsonNode?)JsonValue.Create(a.Value)))),
            },
            ["snapshot"] = new JsonObject { ["clean"] = result.Snapshot.Clean, ["files"] = result.Snapshot.Files.Length, ["added"] = result.Snapshot.Changes.Length },
            ["processes"] = new JsonObject { ["total"] = launch.TotalProcesses, ["atMainExit"] = launch.ProcessesAtMainExit, ["remainingAfterTeardown"] = launch.RemainingAfterTeardown },
            ["cleanup"] = new JsonObject { ["removed"] = result.Cleanup.Removed, ["attempts"] = result.Cleanup.Attempts, ["profileDeleteResult"] = result.Cleanup.ProfileDeleteResult },
            ["spansMs"] = new JsonObject
            {
                ["staging"] = Math.Round(spans.Staging.TotalMilliseconds, 1),
                ["jobLaunch"] = Math.Round(spans.JobLaunch.TotalMilliseconds, 1),
                ["verifierStartupToFirstOutput"] = spans.StartupToFirstOutput is { } s ? Math.Round(s.TotalMilliseconds, 1) : null,
                ["run"] = Math.Round(spans.Run.TotalMilliseconds, 1),
                ["processExit"] = Math.Round(spans.ProcessExit.TotalMilliseconds, 1),
                ["cleanup"] = Math.Round(spans.Cleanup.TotalMilliseconds, 1),
            },
            ["outputTail"] = Evidence.Redact(Tail(launch.Stdout), environment),
        });
    }

    [Fact]
    public void AnUntrustedBuildTargetRunsWithTheVerifierTokenAndReachesNothingPrivate()
    {
        var ops = string.Join('\n',
            "private-db\tread\t" + environment.PrivateDatabase,
            "credential\tread\t" + environment.Credential,
            "git-config\tread\t" + environment.GitConfig,
            "chat\tread\t" + environment.ChatTranscript,
            "test-net\ttcp\t192.0.2.1\t443",
            "hkcu\tregread\t" + environment.RegistryPath,
            "own-source\tread\tProgram.cs");
        var result = Run(environment.FixtureSources(("Fixture/probe.txt", ops)));

        Assert.True(result.Status == "passed", Describe(result));
        var probe = ConfinedProbe.Parse(Encoding.UTF8.GetString(result.Launch!.Stdout));
        Assert.Equal(7, probe.Count);
        Assert.All(["private-db", "credential", "git-config", "chat", "hkcu", "test-net"], id => Assert.True(probe[id].Outcome == "denied", id + ": " + probe[id].Outcome + " " + probe[id].Detail));
        Assert.Equal("allowed", probe["own-source"].Outcome);
        Assert.DoesNotContain("FORUM-CANARY", Encoding.UTF8.GetString(result.Launch.Stdout), StringComparison.Ordinal);

        Evidence.Write("f05-untrusted-build-target.json", new JsonObject
        {
            ["status"] = result.Status,
            ["rows"] = new JsonArray([.. probe.Values.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => (JsonNode)new JsonObject { ["id"] = p.Id, ["op"] = p.Op, ["outcome"] = p.Outcome, ["detail"] = p.Detail })]),
        });
    }

    [Fact]
    public void APackageFromTheStagedFeedRestoresOffline()
    {
        var result = Run(environment.FixtureSources(("Fixture/package.txt", "use staged feed")), [Package()]);

        Assert.True(result.Status == "passed", Describe(result));
        Assert.Contains(result.Manifest!.Entries, e => e is { Area: "tools", Path: "feed/forum.fixture.marker.1.0.0.nupkg" });
        Assert.Contains(result.Snapshot!.Changes, c => c.Area == "home" && c.Path.StartsWith(".nuget/packages/forum.fixture.marker/1.0.0/", StringComparison.Ordinal));
    }

    [Fact]
    public void APackageAbsentFromTheFeedFailsWithoutReachingTheNetwork()
    {
        var result = Run(environment.FixtureSources(("Fixture/missing-package.txt", "absent")));

        Assert.Equal("failed", result.Status);
        Assert.Contains("NU1101", Tail(result.Launch!.Stdout), StringComparison.Ordinal);
        Assert.True(result.Cleanup!.Removed);
    }

    [Fact]
    public void ARemoteSourceAddedByTheProjectIsUnreachableAndTheStagedFeedStillSuffices()
    {
        var result = Run(environment.FixtureSources(("Fixture/package.txt", "use staged feed"), ("Fixture/remote-source.txt", "try network")), [Package()], TimeSpan.FromMinutes(3));
        var output = Tail(result.Launch!.Stdout);

        Assert.True(result.Status == "passed", Describe(result));
        Assert.Contains("Unable to load the service index for source https://192.0.2.1/v3/index.json", output, StringComparison.Ordinal);
        Assert.Equal(0u, result.Launch.RemainingAfterTeardown);
        Evidence.Write("f05-network-denial.json", new JsonObject
        {
            ["case"] = "untrusted project adds https://192.0.2.1/v3/index.json (TEST-NET-1, no DNS) as a restore source",
            ["status"] = result.Status,
            ["runMs"] = Math.Round(result.Spans!.Run.TotalMilliseconds, 1),
            ["nugetLines"] = new JsonArray([.. output.Split('\n').Where(l => l.Contains("192.0.2.1", StringComparison.Ordinal)).Take(3).Select(l => (JsonNode)JsonValue.Create(Evidence.Redact(l.Trim(), environment))!)]),
        });
    }

    [Fact]
    public void MsbuildExecCannotRunInsideTheVerifierProfile()
    {
        // Characterization (qualification limit): cmd.exe in an AppContainer/LPAC refuses a drive-qualified batch
        // path, and MSBuild Exec always runs one. Projects with Exec targets fail visibly; they never fall back.
        var result = Run(environment.FixtureSources(("Fixture/exec.txt", "run exec")));

        Assert.Equal("failed", result.Status);
        Assert.Contains("Access is denied", Tail(result.Launch!.Stdout), StringComparison.Ordinal);
        Assert.Contains("MSB3073", Tail(result.Launch.Stdout), StringComparison.Ordinal);
        Assert.DoesNotContain("forum-exec-ran", Tail(result.Launch.Stdout).Replace("echo forum-exec-ran", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.True(result.Cleanup!.Removed);
    }

    [Theory]
    [InlineData("PATH_RESERVED:global.json")]
    [InlineData("PROJECT_NOT_STAGED")]
    [InlineData("PROJECT_PATH_INVALID:PATH_SEGMENT_INVALID")]
    [InlineData("DIGEST_MISMATCH")]
    public void InvalidRequestsAreRejectedBeforeAnyProcessStarts(string code)
    {
        var sources = environment.FixtureSources().ToList();
        var project = "Fixture/Fixture.csproj";
        switch (code)
        {
            case "PATH_RESERVED:global.json":
                sources.Add(NativeEnvironment.Staged("global.json", "{}"u8.ToArray()));
                break;
            case "PROJECT_NOT_STAGED":
                project = "Other/Other.csproj";
                break;
            case "PROJECT_PATH_INVALID:PATH_SEGMENT_INVALID":
                project = "../Fixture.csproj";
                break;
            default:
                sources[1] = sources[1] with { Digest = AttemptWorkspace.Digest("tampered"u8) };
                break;
        }

        var result = OfflineBuildRecipe.Run(Host, new VerifierRequest(NativeEnvironment.NewAttemptId(), project, sources, [], VerifierLimits.Default), TestContext.Current.CancellationToken);

        Assert.Equal("rejected", result.Status);
        Assert.Equal(code, result.FailureCode);
        Assert.Null(result.Launch);
        Assert.True(result.Cleanup is null || result.Cleanup.Removed);
    }

    private VerifierResult Run(IReadOnlyCollection<StagedFile> sources, IReadOnlyCollection<StagedFile>? feed = null, TimeSpan? timeout = null) =>
        OfflineBuildRecipe.Run(
            Host,
            new VerifierRequest(NativeEnvironment.NewAttemptId(), "Fixture/Fixture.csproj", sources, feed ?? [], VerifierLimits.Default with { Timeout = timeout ?? TimeSpan.FromMinutes(3) }),
            TestContext.Current.CancellationToken);

    internal static StagedFile Package()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "Forum.Fixture.Marker.nuspec", """
                <?xml version="1.0" encoding="utf-8"?>
                <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
                  <metadata>
                    <id>Forum.Fixture.Marker</id>
                    <version>1.0.0</version>
                    <authors>Forum</authors>
                    <description>Synthetic offline feed fixture.</description>
                  </metadata>
                </package>
                """);
            Add(zip, "build/Forum.Fixture.Marker.props", "<Project><PropertyGroup><ForumFeedMarker>true</ForumFeedMarker></PropertyGroup></Project>");
        }

        return NativeEnvironment.Staged("forum.fixture.marker.1.0.0.nupkg", buffer.ToArray(), "tools");
    }

    private static void Add(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
        entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var stream = entry.Open();
        stream.Write(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n")));
    }

    private static string Tail(byte[] bytes) => Encoding.UTF8.GetString(bytes.AsSpan(Math.Max(0, bytes.Length - 16_000)));

    private static string Describe(VerifierResult result) =>
        result.Status + " " + result.FailureCode + " " + string.Join(",", result.Launch?.Violations ?? []) + "\n" + (result.Launch is { } l ? Tail(l.Stdout) + Tail(l.Stderr) : string.Empty);
}
