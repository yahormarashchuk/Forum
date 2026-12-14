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
    ];

    /// <summary>Production projects and the Forum projects each may reference (directly or transitively).</summary>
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
            // Core owns product rules; UI and storage stay in Desktop/Platform.
            ["Forum.Core"] = HostStoragePrefixes,
            ["Forum.Platform"] = ["Avalonia"],
            ["Forum.Desktop"] = [],
            // Worker hosts no chat, UI or database handle.
            ["Forum.Worker"] = [.. HostStoragePrefixes, "Microsoft.Extensions.AI"],
        };

    public static IReadOnlyList<string> Evaluate(string project, IEnumerable<string> forumReferences, IEnumerable<string> packages)
    {
        if (!AllowedProjectReferences.TryGetValue(project, out var allowed))
        {
            return [$"{project} is not one of the four approved production projects"];
        }

        var violations = new List<string>();
        foreach (var reference in forumReferences.Distinct(StringComparer.OrdinalIgnoreCase))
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

        return violations;
    }
}
