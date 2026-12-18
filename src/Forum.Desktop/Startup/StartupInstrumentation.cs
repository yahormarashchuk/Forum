using Avalonia.Controls;
using Avalonia.Threading;

namespace Forum.Desktop.Startup;

/// <summary>
/// Marks the shell's path to its first interactive frame and only then releases deferred initialization.
/// Opened → first animation-frame callback → a background-priority dispatcher job, which runs only after
/// the frame's layout and render commit and any queued input have been processed.
/// </summary>
internal static class StartupInstrumentation
{
    /// <summary>
    /// Attaches to <paramref name="window"/> before it is shown. <paramref name="onInteractive"/> runs on
    /// the UI thread right after <see cref="StartupMarks.Interactive"/> is recorded and deferred work started.
    /// </summary>
    public static void Attach(Window window, StartupTimeline timeline, DeferredStartup deferred, Action? onInteractive = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentNullException.ThrowIfNull(deferred);

        void OnOpened(object? sender, EventArgs e)
        {
            window.Opened -= OnOpened;
            timeline.Mark(StartupMarks.ShellOpened);
            window.RequestAnimationFrame(_ =>
            {
                timeline.Mark(StartupMarks.FirstFrame);
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        timeline.Mark(StartupMarks.Interactive);
                        deferred.Start();
                        onInteractive?.Invoke();
                    },
                    DispatcherPriority.Background);
            });
        }

        window.Opened += OnOpened;
    }
}
