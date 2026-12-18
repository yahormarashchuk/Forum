namespace Forum.Desktop.Startup;

/// <summary>
/// Diagnostic launch switches for startup measurement. Ordinary launches pass none.
/// <c>--startup-trace &lt;file&gt;</c> writes the timeline report once the shell is interactive;
/// <c>--exit-when-interactive</c> then closes the app, for scripted launch measurements.
/// Unknown arguments are ignored.
/// </summary>
internal sealed record StartupOptions(string? TracePath, bool ExitWhenInteractive)
{
    public static StartupOptions None { get; } = new(null, false);

    public static StartupOptions Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? trace = null;
        var exit = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--startup-trace" when i + 1 < args.Count && !string.IsNullOrWhiteSpace(args[i + 1]):
                    trace = FullPathOrNull(args[++i]);
                    break;
                case "--exit-when-interactive":
                    exit = true;
                    break;
                default:
                    break;
            }
        }

        return new StartupOptions(trace, exit);
    }

    // A diagnostic switch must never stop the app from starting: an unusable path just disables the trace.
    private static string? FullPathOrNull(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return null;
        }
    }
}
