using System.Text.Json;
using System.Xml.Linq;

namespace Forum.Architecture.Tests;

/// <summary>Reads the committed project files and lock files from the repository checkout.</summary>
internal static class RepositoryLayout
{
    private static readonly string[] SourceItemTypes = ["Compile", "None", "Content", "EmbeddedResource", "AdditionalFiles"];

    public static string Root { get; } = FindRoot();

    public static string ProjectDirectory(string project) => Path.Combine(Root, "src", project);

    public static string ProjectFile(string project) => Path.Combine(ProjectDirectory(project), project + ".csproj");

    /// <summary>Every project file in the checkout outside build output, as repository-relative paths.</summary>
    public static IReadOnlyList<string> AllProjectFiles() =>
        [.. Directory.EnumerateFiles(Root, "*.*proj", SearchOption.AllDirectories)
            .Where(p => !p.Split(Path.DirectorySeparatorChar).Any(s => s is "bin" or "obj" or ".git"))
            .Select(p => Path.GetRelativePath(Root, p).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)];

    /// <summary>Project paths listed in Forum.slnx.</summary>
    public static IReadOnlyList<string> SolutionProjects() =>
        [.. XDocument.Load(Path.Combine(Root, "Forum.slnx"))
            .Descendants("Project")
            .Select(e => ((string?)e.Attribute("Path") ?? string.Empty).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)];

    /// <summary>Direct ProjectReference names declared in the project file.</summary>
    public static IReadOnlyList<string> DeclaredProjectReferences(string project) =>
        [.. Items(project, "ProjectReference").Select(i => Path.GetFileNameWithoutExtension(i))];

    /// <summary>Shared frameworks added explicitly or through UseWPF / UseWindowsForms.</summary>
    public static IReadOnlyList<string> DeclaredFrameworks(string project)
    {
        var document = XDocument.Load(ProjectFile(project));
        var frameworks = Items(project, "FrameworkReference").ToList();
        foreach (var flag in new[] { "UseWPF", "UseWindowsForms", "UseMaui" })
        {
            if (document.Descendants(flag).Any(e => e.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)))
            {
                frameworks.Add(flag);
            }
        }

        var sdk = (string?)document.Root?.Attribute("Sdk") ?? string.Empty;
        if (!sdk.Equals("Microsoft.NET.Sdk", StringComparison.OrdinalIgnoreCase))
        {
            frameworks.Add("SDK " + sdk);
        }

        return frameworks;
    }

    /// <summary>Source-like item includes that resolve outside the project's own directory.</summary>
    public static IReadOnlyList<string> ItemsOutsideProject(string project)
    {
        var directory = Path.GetFullPath(ProjectDirectory(project)) + Path.DirectorySeparatorChar;
        return [.. SourceItemTypes
            .SelectMany(type => Items(project, type).Select(include => (type, include)))
            .Where(item => !Path.GetFullPath(Path.Combine(directory, item.include.Replace('\\', Path.DirectorySeparatorChar)))
                .StartsWith(directory, StringComparison.OrdinalIgnoreCase))
            .Select(item => $"{item.type} {item.include}")];
    }

    /// <summary>All project and package entries in the committed lock file, including transitive ones.</summary>
    public static (IReadOnlyList<string> Projects, IReadOnlyList<string> Packages) LockedGraph(string project)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(ProjectDirectory(project), "packages.lock.json")));
        var projects = new List<string>();
        var packages = new List<string>();
        foreach (var framework in document.RootElement.GetProperty("dependencies").EnumerateObject())
        {
            foreach (var entry in framework.Value.EnumerateObject())
            {
                (entry.Value.GetProperty("type").GetString() == "Project" ? projects : packages).Add(entry.Name);
            }
        }

        return (projects, packages);
    }

    private static IEnumerable<string> Items(string project, string itemType) =>
        XDocument.Load(ProjectFile(project))
            .Descendants(itemType)
            .Select(e => (string?)e.Attribute("Include"))
            .OfType<string>();

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Forum.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Forum.slnx not found above " + AppContext.BaseDirectory);
    }
}
