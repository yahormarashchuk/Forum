using Avalonia;
using Forum.Desktop.Startup;

namespace Forum.Desktop;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var timeline = StartupTimeline.FromProcessStart();
        timeline.Mark(StartupMarks.MainEntered);
        var options = StartupOptions.Parse(args);
        return BuildAvaloniaApp(timeline, options).StartWithClassicDesktopLifetime(args);
    }

    /// <summary>Entry point for the XAML previewer.</summary>
    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(StartupTimeline.FromProcessStart(), StartupOptions.None);

    private static AppBuilder BuildAvaloniaApp(StartupTimeline timeline, StartupOptions options) =>
        AppBuilder.Configure(() => new App(timeline, options))
            .UsePlatformDetect()
            .LogToTrace();
}
