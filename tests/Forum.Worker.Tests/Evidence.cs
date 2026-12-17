using System.Text.Json;
using System.Text.Json.Nodes;

namespace Forum.Worker.Tests;

/// <summary>Writes qualification evidence when FORUM_EVIDENCE_DIR names an absolute directory; otherwise a no-op.</summary>
internal static class Evidence
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static void Write(string name, JsonNode content)
    {
        var directory = Environment.GetEnvironmentVariable("FORUM_EVIDENCE_DIR");
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        if (!Path.IsPathFullyQualified(directory))
        {
            throw new InvalidOperationException("FORUM_EVIDENCE_DIR must be absolute.");
        }

        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Join(directory, name), content.ToJsonString(Options).ReplaceLineEndings("\n") + "\n");
    }

    /// <summary>Replaces machine-specific paths and the user's name so evidence can be committed.</summary>
    public static string Redact(string text, NativeEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text
            .Replace(environment.Root, "<fixture-root>", StringComparison.OrdinalIgnoreCase)
            .Replace(Path.GetTempPath().TrimEnd('\\'), "<temp>", StringComparison.OrdinalIgnoreCase)
            .Replace(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "<user-profile>", StringComparison.OrdinalIgnoreCase)
            .Replace(Environment.UserName, "<user>", StringComparison.OrdinalIgnoreCase);
    }
}
