using Forum.Desktop.Startup;

namespace Forum.Desktop.Shell;

/// <summary>The composed shell: window, root view model and the deferred initializers that wait for first paint.</summary>
internal sealed record ShellComposition(MainWindow Window, ShellViewModel Shell, DeferredStartup Deferred)
{
    /// <summary>
    /// Composes the shell and wires its startup sequence; the window is not shown. Construction only creates
    /// view models: it opens no file, database or connection. When the window opens, the recent list loads
    /// asynchronously (never awaited by the UI thread) and the instrumentation releases the deferred
    /// initializers once the first frame is interactive. The catalog defaults to the synthetic fake and no
    /// deferred initializers are registered yet: the store-backed catalog and endpoint probes plug in here,
    /// the probes as <see cref="IDeferredInitializer"/>s.
    /// </summary>
    public static ShellComposition Create(
        StartupTimeline timeline,
        IConversationCatalog? catalog = null,
        IEnumerable<IDeferredInitializer>? deferred = null,
        Action? onInteractive = null)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        var shell = new ShellViewModel(catalog ?? FakeConversationCatalog.WithSyntheticChats());
        var window = new MainWindow { DataContext = shell };
        var startup = new DeferredStartup(deferred ?? [], timeline);
        StartupInstrumentation.Attach(window, timeline, startup, onInteractive);
        window.Opened += (_, _) => _ = shell.LoadAsync();
        return new ShellComposition(window, shell, startup);
    }
}
