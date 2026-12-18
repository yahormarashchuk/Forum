using Avalonia.Controls;
using Avalonia.Threading;

namespace Forum.Desktop.Startup;

/// <summary>
/// Marks the shell's path to its first interactive frame and only then releases deferred initialization.
/// Opened → first animation-frame callback (start of the first render tick, before that frame's layout and
/// commit) → a background-priority dispatcher job, which runs only after the UI thread has done that frame's
/// layout and render commit and handled any queued input. Presentation on the render thread is asynchronous
/// and not part of the measurement.
/// </summary>
internal static class StartupInstrumentation
{
    /// <summary>How long to wait for a first frame before releasing deferred work anyway (for example a window started minimized).</summary>
    public static readonly TimeSpan DefaultFrameFallback = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Attaches to <paramref name="window"/> before it is shown. <paramref name="onInteractive"/> runs once on
    /// the UI thread right after <see cref="StartupMarks.Interactive"/> is recorded and deferred work started.
    /// If no frame arrives within <paramref name="frameFallback"/> of Opened, <see cref="StartupMarks.InteractiveFallback"/>
    /// is recorded instead and deferred work starts all the same, so storage and probes never wait forever.
    /// <paramref name="requestFrame"/> replaces <see cref="TopLevel.RequestAnimationFrame"/> in tests.
    /// </summary>
    public static void Attach(
        Window window,
        StartupTimeline timeline,
        DeferredStartup deferred,
        Action? onInteractive = null,
        TimeSpan? frameFallback = null,
        Action<Window, Action<TimeSpan>>? requestFrame = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentNullException.ThrowIfNull(deferred);
        var released = false;
        IDisposable? fallback = null;

        void Release(string mark)
        {
            if (released)
            {
                return;
            }

            released = true;
            fallback?.Dispose();
            timeline.Mark(mark);
            deferred.Start();
            onInteractive?.Invoke();
        }

        void OnOpened(object? sender, EventArgs e)
        {
            window.Opened -= OnOpened;
            timeline.Mark(StartupMarks.ShellOpened);
            // A thread-pool timer that posts to the UI thread: it does not depend on the dispatcher's own timers.
            fallback = TimeProvider.System.CreateTimer(
                _ => Dispatcher.UIThread.Post(() => Release(StartupMarks.InteractiveFallback)),
                null,
                frameFallback ?? DefaultFrameFallback,
                Timeout.InfiniteTimeSpan);
            (requestFrame ?? RequestAnimationFrame)(window, _ =>
            {
                timeline.Mark(StartupMarks.FirstFrame);
                Dispatcher.UIThread.Post(() => Release(StartupMarks.Interactive), DispatcherPriority.Background);
            });
        }

        window.Opened += OnOpened;
    }

    private static void RequestAnimationFrame(Window window, Action<TimeSpan> callback) => window.RequestAnimationFrame(callback);
}
