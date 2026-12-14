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
        // Linking another project's source would bypass every reference check. An approved shared
        // protocol path (ADR 001, F05) must be added here explicitly through review.
        Assert.Empty(RepositoryLayout.ItemsOutsideProject(project));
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
}
