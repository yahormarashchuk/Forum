using System.Reflection;

namespace Forum.Architecture.Tests;

public sealed class ProjectReferenceTests
{
    private static readonly string[] ExpectedProjectFiles =
    [
        "src/Forum.Core/Forum.Core.csproj",
        "src/Forum.Desktop/Forum.Desktop.csproj",
        "src/Forum.Platform/Forum.Platform.csproj",
        "src/Forum.Worker/Forum.Worker.csproj",
        "tests/Forum.Architecture.Tests/Forum.Architecture.Tests.csproj",
        "tests/Forum.Core.Tests/Forum.Core.Tests.csproj",
        "tests/Forum.Desktop.Tests/Forum.Desktop.Tests.csproj",
        "tests/Forum.Platform.Tests/Forum.Platform.Tests.csproj",
        "tests/Forum.Slice.Tests/Forum.Slice.Tests.csproj",
        "tests/Forum.Worker.Tests/Forum.Worker.Tests.csproj",
    ];

    public static TheoryData<string> Projects => [.. ArchitectureRules.AllowedProjectReferences.Keys.Order(StringComparer.Ordinal)];

    [Fact]
    public void CheckoutContainsOnlyTheApprovedProductionProjects()
    {
        var production = RepositoryLayout.AllProjectFiles().Where(p => !p.StartsWith("tests/", StringComparison.Ordinal));
        Assert.Equal(ExpectedProjectFiles.Where(p => p.StartsWith("src/", StringComparison.Ordinal)), production);
    }

    [Fact]
    public void SolutionListsEveryProjectInTheCheckout()
    {
        Assert.Equal(RepositoryLayout.AllProjectFiles(), RepositoryLayout.SolutionProjects());
        Assert.Equal(ExpectedProjectFiles, RepositoryLayout.SolutionProjects());
    }

    [Theory]
    [MemberData(nameof(Projects))]
    public void DeclaredReferencesFollowTheLayerRule(string project)
    {
        var violations = ArchitectureRules.Evaluate(
            project,
            RepositoryLayout.DeclaredProjectReferences(project),
            [],
            RepositoryLayout.DeclaredFrameworks(project));
        Assert.Empty(violations);
    }

    [Theory]
    [MemberData(nameof(Projects))]
    public void LockedRestoreGraphHasNoForbiddenProjectOrPackage(string project)
    {
        // Every project entry counts, whatever its name, so a new shared project cannot slip in unnamed.
        var (projects, packages) = RepositoryLayout.LockedGraph(project);
        Assert.Empty(ArchitectureRules.Evaluate(project, projects, packages));
    }

    [Theory]
    [MemberData(nameof(Projects))]
    public void CompiledAssemblyReferencesFollowTheLayerRule(string project)
    {
        var references = Assembly.Load(project).GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToList();
        var forum = references.Where(r => r.StartsWith("Forum.", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(ArchitectureRules.Evaluate(project, forum, references));
    }

    [Theory]
    [MemberData(nameof(Projects))]
    public void ProjectsCompileOnlyTheirOwnSources(string project)
    {
        // Linking another project's source would bypass every reference check. The only approved shared
        // source is the public protocol (ADR 001), linked by Core and Worker with exactly this include.
        var outside = RepositoryLayout.ItemsOutsideProject(project);
        var allowed = ArchitectureRules.SharedProtocolLinks.Contains(project) ? [ArchitectureRules.ProtocolInclude] : Array.Empty<string>();
        Assert.Equal(allowed, outside);
    }

    [Fact]
    public void WorkerSerializesOnlyThroughSourceGeneratedProtocolMetadata()
    {
        var config = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Forum.Worker.runtimeconfig.json"));
        Assert.Contains("\"System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault\": false", config, StringComparison.Ordinal);
    }

    [Fact]
    public void WorkerHasNoHostApplicationDependency()
    {
        var (projects, _) = RepositoryLayout.LockedGraph("Forum.Worker");
        Assert.Empty(RepositoryLayout.DeclaredProjectReferences("Forum.Worker"));
        Assert.Empty(RepositoryLayout.DeclaredFrameworks("Forum.Worker"));
        Assert.Empty(projects);
        Assert.DoesNotContain(
            Assembly.Load("Forum.Worker").GetReferencedAssemblies(),
            a => a.Name?.StartsWith("Forum.", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Fact]
    public void AvaloniaBuildTelemetryIsExcludedWhereverAvaloniaIsRestored()
    {
        // Avalonia brings Avalonia.BuildServices, whose buildTransitive target sends usage data during every
        // build. Each project that restores it must exclude all of its assets, so builds make no such call.
        var checkedProjects = 0;
        foreach (var relative in RepositoryLayout.AllProjectFiles())
        {
            var projectFile = Path.Combine(RepositoryLayout.Root, relative);
            var lockFile = Path.Combine(Path.GetDirectoryName(projectFile)!, "packages.lock.json");
            if (!File.Exists(lockFile) || !File.ReadAllText(lockFile).Contains("\"Avalonia.BuildServices\"", StringComparison.Ordinal))
            {
                continue;
            }

            checkedProjects++;
            var exclusion = System.Xml.Linq.XDocument.Load(projectFile)
                .Descendants("PackageReference")
                .SingleOrDefault(e => (string?)e.Attribute("Include") == "Avalonia.BuildServices");
            Assert.True(exclusion is not null, relative + " restores Avalonia.BuildServices without excluding it");
            Assert.Equal("all", (string?)exclusion.Attribute("ExcludeAssets"));
            Assert.Equal("all", (string?)exclusion.Attribute("PrivateAssets"));
        }

        Assert.True(checkedProjects >= 3, "expected Forum.Desktop, its tests and these tests to restore Avalonia");
    }

    [Fact]
    public void AvaloniaBuildTelemetryTargetIsReplacedForEveryProject()
    {
        // Directory.Build.targets is imported after package targets, so an empty AvaloniaStats target there
        // wins even for a project that restores Avalonia without the direct exclusion.
        var targets = System.Xml.Linq.XDocument.Load(Path.Combine(RepositoryLayout.Root, "Directory.Build.targets"));
        var stats = Assert.Single(targets.Descendants("Target"), t => (string?)t.Attribute("Name") == "AvaloniaStats");
        Assert.Empty(stats.Elements());
        Assert.Null(stats.Attribute("DependsOnTargets"));
    }
}
