using System.Reflection;

namespace Forum.Architecture.Tests;

public sealed class ProjectReferenceTests
{
    public static TheoryData<string> Projects => [.. ArchitectureRules.AllowedProjectReferences.Keys.Order(StringComparer.Ordinal)];

    [Fact]
    public void SourceTreeContainsExactlyTheFourApprovedProjects()
    {
        Assert.Equal(
            ["Forum.Core", "Forum.Desktop", "Forum.Platform", "Forum.Worker"],
            RepositoryLayout.ProductionProjects());
    }

    [Theory]
    [MemberData(nameof(Projects))]
    public void DeclaredProjectReferencesFollowTheLayerRule(string project)
    {
        var violations = ArchitectureRules.Evaluate(project, RepositoryLayout.DeclaredProjectReferences(project), []);
        Assert.Empty(violations);
    }

    [Theory]
    [MemberData(nameof(Projects))]
    public void LockedRestoreGraphHasNoForbiddenProjectOrPackage(string project)
    {
        var (projects, packages) = RepositoryLayout.LockedGraph(project);
        var forumProjects = projects.Where(p => p.StartsWith("Forum.", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(ArchitectureRules.Evaluate(project, forumProjects, packages));
    }

    [Theory]
    [MemberData(nameof(Projects))]
    public void CompiledAssemblyReferencesFollowTheLayerRule(string project)
    {
        var references = Assembly.Load(project).GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToList();
        var forum = references.Where(r => r.StartsWith("Forum.", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(ArchitectureRules.Evaluate(project, forum, references));
    }

    [Fact]
    public void WorkerHasNoHostApplicationDependency()
    {
        var (projects, _) = RepositoryLayout.LockedGraph("Forum.Worker");
        Assert.Empty(RepositoryLayout.DeclaredProjectReferences("Forum.Worker"));
        Assert.Empty(projects);
        Assert.DoesNotContain(
            Assembly.Load("Forum.Worker").GetReferencedAssemblies(),
            a => a.Name?.StartsWith("Forum.", StringComparison.OrdinalIgnoreCase) == true);
    }
}
