using System.Buffers;

namespace Forum.Worker.Staging;

/// <summary>
/// A validated workspace-relative path: forward-slash separated, no rooted/UNC/device/drive forms, no empty, dot or
/// dot-dot segments, no alternate-stream colon, no trailing dot or space, no reserved DOS device names and only
/// printable characters that Windows accepts in file names.
/// </summary>
internal static class StagedPath
{
    public const int MaxLength = 400;

    private static readonly SearchValues<char> Forbidden = SearchValues.Create("<>:\"|?*\\");

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>Returns null when valid, otherwise a stable reason code.</summary>
    public static string? Reject(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "PATH_EMPTY";
        }

        if (path.Length > MaxLength)
        {
            return "PATH_TOO_LONG";
        }

        if (path[0] == '/' || path.Contains('\\', StringComparison.Ordinal))
        {
            return "PATH_NOT_RELATIVE";
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return "PATH_SEGMENT_INVALID";
            }

            if (segment.Contains(':', StringComparison.Ordinal))
            {
                return "PATH_STREAM_OR_DRIVE";
            }

            if (segment.AsSpan().IndexOfAny(Forbidden) >= 0 || segment.Any(char.IsControl))
            {
                return "PATH_CHARACTER_INVALID";
            }

            if (segment[^1] is '.' or ' ' || segment[0] == ' ')
            {
                return "PATH_TRAILING_DOT_OR_SPACE";
            }

            if (ShortNameAlias(segment))
            {
                return "PATH_SHORT_NAME_ALIAS";
            }

            var stem = segment.Split('.')[0].TrimEnd(' ');
            if (ReservedNames.Contains(stem))
            {
                return "PATH_RESERVED_NAME";
            }
        }

        return null;
    }

    /// <summary>Case-insensitive collisions between any two paths or between a file and a parent directory.</summary>
    public static IReadOnlyList<string> Collisions(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var collisions = new List<string>();
        foreach (var path in paths)
        {
            if (!files.TryAdd(path, path))
            {
                collisions.Add(path);
            }
        }

        foreach (var path in files.Keys)
        {
            var slash = path.LastIndexOf('/');
            while (slash > 0)
            {
                if (files.ContainsKey(path[..slash]))
                {
                    collisions.Add(path);
                    break;
                }

                slash = path.LastIndexOf('/', slash - 1);
            }
        }

        return collisions;
    }

    // An 8.3-style "~<digit>" segment can resolve to a different long name already on disk.
    private static bool ShortNameAlias(string segment)
    {
        for (var i = segment.IndexOf('~', StringComparison.Ordinal); i >= 0 && i < segment.Length - 1; i = segment.IndexOf('~', i + 1))
        {
            if (char.IsAsciiDigit(segment[i + 1]))
            {
                return true;
            }
        }

        return false;
    }

    public static string ToNative(string root, string relative) =>
        Path.Join(root, relative.Replace('/', Path.DirectorySeparatorChar));
}
