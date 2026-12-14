namespace Forum.Architecture.Tests;

/// <summary>The approved four-project dependency rule (ADR 001) as data plus a pure evaluator.</summary>
internal static class ArchitectureRules
{
    private static readonly string[] HostStoragePrefixes =
    [
        "Avalonia",
        "Microsoft.EntityFrameworkCore",
        "Microsoft.Data.Sqlite",
        "SQLitePCLRaw",
        "System.Data.SQLite",
        "sqlite-net-pcl",
    ];

    // Provider SDKs belong behind Platform adapters; Core keeps provider-independent rules only.
    private static readonly string[] ProviderSdkPrefixes = ["OpenAI", "Anthropic", "Azure.AI", "OllamaSharp"];

    /// <summary>Production projects and the projects each may reference (directly or transitively).</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> AllowedProjectReferences =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Forum.Core"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            ["Forum.Platform"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Forum.Core" },
            ["Forum.Desktop"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Forum.Core", "Forum.Platform" },
            ["Forum.Worker"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        };

    /// <summary>Package ID prefixes that may not appear anywhere in a project's restore graph.</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> ForbiddenPackagePrefixes =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Forum.Core"] = [.. HostStoragePrefixes, .. ProviderSdkPrefixes],
            ["Forum.Platform"] = ["Avalonia"],
            ["Forum.Desktop"] = [],
            // Worker hosts no chat, UI, web host or database handle.
            ["Forum.Worker"] = [.. HostStoragePrefixes, .. ProviderSdkPrefixes, "Microsoft.Extensions.AI"],
        };

    /// <summary>Projects that may not add any shared framework beyond Microsoft.NETCore.App (WPF, WinForms, ASP.NET Core).</summary>
    public static readonly IReadOnlySet<string> NoExtraFrameworks =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Forum.Core", "Forum.Worker" };

    /// <summary>The one approved source link: public protocol v1, shared by Core and Worker without a fifth project.</summary>
    public const string ProtocolInclude = @"Compile ..\Protocol\**\*.cs";

    public static readonly IReadOnlySet<string> SharedProtocolLinks =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Forum.Core", "Forum.Worker" };

    public static IReadOnlyList<string> Evaluate(
        string project,
        IEnumerable<string> projectReferences,
        IEnumerable<string> packages,
        IEnumerable<string>? frameworks = null)
    {
        if (!AllowedProjectReferences.TryGetValue(project, out var allowed))
        {
            return [$"{project} is not one of the four approved production projects"];
        }

        var violations = new List<string>();
        foreach (var reference in projectReferences.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!allowed.Contains(reference))
            {
                violations.Add($"{project} must not depend on {reference}");
            }
        }

        foreach (var package in packages.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var prefix = ForbiddenPackagePrefixes[project]
                .FirstOrDefault(p => package.Equals(p, StringComparison.OrdinalIgnoreCase)
                    || package.StartsWith(p + ".", StringComparison.OrdinalIgnoreCase));
            if (prefix is not null)
            {
                violations.Add($"{project} must not depend on package {package} ({prefix})");
            }
        }

        if (NoExtraFrameworks.Contains(project))
        {
            foreach (var framework in (frameworks ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                violations.Add($"{project} must not reference shared framework {framework}");
            }
        }

        return violations;
    }
}
