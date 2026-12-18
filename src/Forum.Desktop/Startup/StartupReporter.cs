namespace Forum.Desktop.Startup;

/// <summary>Writes the startup trace and performs <c>--exit-when-interactive</c> for scripted launch measurements.</summary>
internal static class StartupReporter
{
    /// <summary>
    /// Writes the report to <see cref="StartupOptions.TracePath"/> (if any) off the UI thread, then requests
    /// shutdown when <see cref="StartupOptions.ExitWhenInteractive"/> is set, even if the write failed.
    /// Returns whether the trace was written. Never throws for I/O failures.
    /// </summary>
    public static async Task<bool> ReportAsync(StartupTimeline timeline, StartupOptions options, Action requestShutdown)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(requestShutdown);
        var written = false;
        try
        {
            if (options.TracePath is { } path)
            {
                var report = timeline.ToJson();
                await File.WriteAllTextAsync(path, report).ConfigureAwait(false);
                written = true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A diagnostic trace that cannot be written must not affect the app.
        }
        finally
        {
            if (options.ExitWhenInteractive)
            {
                requestShutdown();
            }
        }

        return written;
    }
}
