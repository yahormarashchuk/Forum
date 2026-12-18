using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Forum.Desktop.Shell;
using Forum.Desktop.Startup;

namespace Forum.Desktop;

/// <summary>
/// The Avalonia application and composition root. Composition is cheap and synchronous: it creates view
/// models and fakes only. Anything expensive is an <see cref="IDeferredInitializer"/> that starts once
/// the shell is interactive.
/// </summary>
internal sealed partial class App : Application
{
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(2);

    private readonly StartupTimeline _timeline;
    private readonly StartupOptions _options;

    /// <summary>Used by the headless test platform and the XAML previewer: no window is created.</summary>
    public App()
        : this(StartupTimeline.FromProcessStart(), StartupOptions.None)
    {
    }

    public App(StartupTimeline timeline, StartupOptions options)
    {
        _timeline = timeline;
        _options = options;
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var composition = ShellComposition.Create(_timeline, onInteractive: () => OnInteractive(desktop));
            desktop.MainWindow = composition.Window;
            // Cancel deferred work on exit and give it a bounded time to stop; an initializer that ignores
            // cancellation, or waits on the UI thread, cannot hold the process open.
            desktop.Exit += (_, _) => composition.Deferred.DisposeAsync().AsTask().Wait(ShutdownGrace);
            _timeline.Mark(StartupMarks.AppInitialized);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnInteractive(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_options.TracePath is null && !_options.ExitWhenInteractive)
        {
            return;
        }

        var report = _timeline.ToJson();
        _ = Task.Run(async () =>
        {
            try
            {
                if (_options.TracePath is { } path)
                {
                    await File.WriteAllTextAsync(path, report).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A diagnostic trace that cannot be written must not affect the app.
            }
            finally
            {
                if (_options.ExitWhenInteractive)
                {
                    Dispatcher.UIThread.Post(() => desktop.Shutdown());
                }
            }
        });
    }
}
