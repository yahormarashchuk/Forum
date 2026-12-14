namespace Forum.Architecture.Tests;

/// <summary>Proves the rule evaluator detects violations, so a green reference suite is not vacuous.</summary>
public sealed class ArchitectureRulesTests
{
    [Theory]
    [InlineData("Forum.Worker", "Forum.Core")]
    [InlineData("Forum.Worker", "Forum.Platform")]
    [InlineData("Forum.Worker", "Forum.Desktop")]
    [InlineData("Forum.Core", "Forum.Platform")]
    [InlineData("Forum.Core", "Forum.Desktop")]
    [InlineData("Forum.Platform", "Forum.Desktop")]
    [InlineData("Forum.Desktop", "Forum.Worker")]
    public void ForbiddenProjectEdgeIsReported(string project, string reference)
    {
        var violation = Assert.Single(ArchitectureRules.Evaluate(project, [reference], []));
        Assert.Contains(reference, violation, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Forum.Worker", "Microsoft.Data.Sqlite.Core")]
    [InlineData("Forum.Worker", "Avalonia.Desktop")]
    [InlineData("Forum.Worker", "Microsoft.Extensions.AI")]
    [InlineData("Forum.Core", "Microsoft.EntityFrameworkCore.Sqlite")]
    [InlineData("Forum.Core", "SQLitePCLRaw.bundle_e_sqlite3")]
    [InlineData("Forum.Platform", "Avalonia")]
    [InlineData("Forum.Worker", "System.Data.SQLite")]
    [InlineData("Forum.Worker", "OpenAI")]
    [InlineData("Forum.Core", "Anthropic.SDK")]
    public void ForbiddenPackageIsReported(string project, string package)
    {
        Assert.Single(ArchitectureRules.Evaluate(project, [], [package]));
    }

    [Fact]
    public void PermittedEdgesAndUnrelatedPackagesPass()
    {
        Assert.Empty(ArchitectureRules.Evaluate("Forum.Desktop", ["Forum.Core", "Forum.Platform"], ["Avalonia.Desktop"]));
        Assert.Empty(ArchitectureRules.Evaluate("Forum.Platform", ["Forum.Core"], ["Microsoft.Data.Sqlite.Core"]));
        Assert.Empty(ArchitectureRules.Evaluate("Forum.Worker", [], ["System.Text.Json", "AvaloniaLookalike"]));
    }

    [Theory]
    [InlineData("Forum.Worker", "Microsoft.AspNetCore.App")]
    [InlineData("Forum.Worker", "UseWPF")]
    [InlineData("Forum.Core", "UseWindowsForms")]
    public void ExtraSharedFrameworkIsReported(string project, string framework)
    {
        Assert.Single(ArchitectureRules.Evaluate(project, [], [], [framework]));
    }

    [Fact]
    public void UnnamedSharedProjectIsReported()
    {
        Assert.Single(ArchitectureRules.Evaluate("Forum.Desktop", ["Forum.Core", "protocol"], []));
    }

    [Fact]
    public void UnknownProductionProjectIsReported()
    {
        Assert.Single(ArchitectureRules.Evaluate("Forum.Shared", [], []));
    }
}
