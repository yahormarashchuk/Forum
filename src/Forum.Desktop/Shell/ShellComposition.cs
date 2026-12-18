using Forum.Desktop.Startup;

namespace Forum.Desktop.Shell;

/// <summary>The composed shell: window, root view model, deferred initializers and resources to release on exit.</summary>
internal sealed class ShellComposition
{
    private readonly List<IAsyncDisposable> _resources = [];
    private readonly Lock _gate = new();
    private bool _shutDown;

    private ShellComposition(MainWindow window, ShellViewModel shell, DeferredStartup deferred)
    {
        Window = window;
        Shell = shell;
        Deferred = deferred;
    }

    public MainWindow Window { get; }

    public ShellViewModel Shell { get; }

    public DeferredStartup Deferred { get; }

    /// <summary>
    /// Composes the shell and wires its startup sequence; the window is not shown. Construction only creates
    /// view models: it opens no file, database or connection.
    /// </summary>
    /// <param name="timeline">Startup marks.</param>
    /// <param name="catalog">
    /// A catalog that is cheap to use right away (the synthetic fake by default). Pass <see langword="null"/>
    /// together with <paramref name="attachCatalogLater"/> when the catalog comes from storage opened by a
    /// deferred initializer; that initializer then hands it over with <see cref="ShellViewModel.AttachCatalog"/>
    /// on the UI thread and registers the store with <see cref="Own"/>.
    /// </param>
    /// <param name="deferred">Expensive initialization (store opening, capability probes), released at interactive.</param>
    /// <param name="onInteractive">Runs on the UI thread once, right after the interactive mark.</param>
    /// <param name="attachCatalogLater">When true and no catalog is given, the shell starts without one.</param>
    public static ShellComposition Create(
        StartupTimeline timeline,
        IConversationCatalog? catalog = null,
        IEnumerable<IDeferredInitializer>? deferred = null,
        Action? onInteractive = null,
        bool attachCatalogLater = false)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        var shell = new ShellViewModel(catalog ?? (attachCatalogLater ? null : FakeConversationCatalog.WithSyntheticChats()));
        var window = new MainWindow { DataContext = shell };
        var composition = new ShellComposition(window, shell, new DeferredStartup(deferred ?? [], timeline));
        StartupInstrumentation.Attach(
            window,
            timeline,
            composition.Deferred,
            () =>
            {
                // Give the composer focus only if the user has not already put it somewhere else.
                if (window.FocusManager?.GetFocusedElement() is null)
                {
                    window.FocusComposer();
                }

                onInteractive?.Invoke();
            });

        // Never awaited by the UI thread; a no-op until a catalog is attached.
        window.Opened += (_, _) => _ = shell.LoadAsync();
        return composition;
    }

    /// <summary>
    /// Registers a resource (such as an opened store) to dispose on shutdown, after deferred work stops.
    /// Thread-safe. A resource registered after shutdown began (an initializer that outlived the grace
    /// period) is disposed right away instead of being leaked.
    /// </summary>
    public void Own(IAsyncDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        lock (_gate)
        {
            if (!_shutDown)
            {
                _resources.Add(resource);
                return;
            }
        }

        _ = DisposeQuietlyAsync(resource);
    }

    /// <summary>
    /// Cancels deferred work, then disposes owned resources in reverse registration order. A failing
    /// disposal does not stop the others. Bounded by <paramref name="grace"/>: returns false when shutdown did
    /// not finish in time (for example an initializer that ignores cancellation), so exit is never held open.
    /// </summary>
    public bool Shutdown(TimeSpan grace)
    {
        var shutdown = Task.Run(ShutdownAsync);
        return shutdown.Wait(grace); // Every disposal is isolated, so the task itself never faults.
    }

    private async Task ShutdownAsync()
    {
        // Deferred work stops first, so no initializer still uses a resource being disposed. An initializer
        // that finishes cooperatively during this wait may still Own its resource; it joins the ordered list.
        await DisposeQuietlyAsync(Deferred).ConfigureAwait(false);
        IAsyncDisposable[] resources;
        lock (_gate)
        {
            _shutDown = true;
            resources = [.. _resources];
            _resources.Clear();
        }

        for (var i = resources.Length - 1; i >= 0; i--)
        {
            await DisposeQuietlyAsync(resources[i]).ConfigureAwait(false);
        }
    }

    private static async Task DisposeQuietlyAsync(IAsyncDisposable resource)
    {
        try
        {
            await resource.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // One failing disposal must not prevent releasing the rest at exit.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
