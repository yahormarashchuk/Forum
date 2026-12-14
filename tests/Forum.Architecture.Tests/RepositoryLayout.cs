using System.Text.Json;
using System.Xml.Linq;

namespace Forum.Architecture.Tests;

/// <summary>Reads the committed project files and lock files from the repository checkout.</summary>
internal static class RepositoryLayout
{
    public static string Root { get; } = FindRoot();

    public static string ProjectFile(string project) =>
        Path.Combine(Root, "src", project, project + ".csproj");

    public static IReadOnlyList<string> ProductionProjects() =>
        [.. Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .Order(StringComparer.Ordinal)];

    /// <summary>Direct ProjectReference names declared in the project file.</summary>
    public static IReadOnlyList<string> DeclaredProjectReferences(string project) =>
        [.. XDocument.Load(ProjectFile(project))
            .Descendants("ProjectReference")
            .Select(e => Path.GetFileNameWithoutExtension((string?)e.Attribute("Include") ?? string.Empty))];

    /// <summary>All project and package entries in the committed lock file, including transitive ones.</summary>
    public static (IReadOnlyList<string> Projects, IReadOnlyList<string> Packages) LockedGraph(string project)
    {
        var path = Path.Combine(Root, "src", project, "packages.lock.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var projects = new List<string>();
        var packages = new List<string>();
        foreach (var framework in document.RootElement.GetProperty("dependencies").EnumerateObject())
        {
            foreach (var entry in framework.Value.EnumerateObject())
            {
                var type = entry.Value.GetProperty("type").GetString();
                (type == "Project" ? projects : packages).Add(entry.Name);
            }
        }

        return (projects, packages);
    }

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
