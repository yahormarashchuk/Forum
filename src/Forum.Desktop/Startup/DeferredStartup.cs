namespace Forum.Desktop.Startup;

/// <summary>
/// Expensive service initialization (opening the store, endpoint capability probes, native checks) that
/// must not run before the shell is interactive. Implementations run on the thread pool and must
/// marshal any UI update to the dispatcher themselves.
/// </summary>
internal interface IDeferredInitializer
{
    /// <summary>Stable diagnostic name, recorded in outcomes. Never user content.</summary>
    string Name { get; }

    Task InitializeAsync(CancellationToken cancellationToken);
}

internal enum DeferredStatus
{
    Completed,
    Failed,
    Cancelled,
}

/// <summary>The result of one deferred initializer. <c>Error</c> holds only the exception type, never its message.</summary>
internal sealed record DeferredOutcome(string Name, DeferredStatus Status, TimeSpan Duration, string? Error);

/// <summary>
/// Runs <see cref="IDeferredInitializer"/>s once, after the shell reports it is interactive. Start never
/// blocks the caller: the work moves to the thread pool before any initializer code runs. Initializers run
/// one after another so that probes do not compete with each other for disk and network. A failure is
/// recorded and the next initializer still runs. Disposal cancels whatever is still running.
/// </summary>
internal sealed class DeferredStartup : IAsyncDisposable
{
    private readonly IReadOnlyList<IDeferredInitializer> _initializers;
    private readonly StartupTimeline _timeline;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly List<DeferredOutcome> _outcomes = [];
    private readonly Lock _gate = new();
    private Task? _run;
    private bool _disposed;

    public DeferredStartup(IEnumerable<IDeferredInitializer> initializers, StartupTimeline timeline, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(initializers);
        ArgumentNullException.ThrowIfNull(timeline);
        _initializers = [.. initializers];
        _timeline = timeline;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Whether <see cref="Start"/> has been called.</summary>
    public bool Started
    {
        get
        {
            lock (_gate)
            {
                return _run is not null;
            }
        }
    }

    /// <summary>Completes when every initializer has finished; a completed task before <see cref="Start"/> is never returned.</summary>
    public Task Completion
    {
        get
        {
            lock (_gate)
            {
                return _run ?? throw new InvalidOperationException("Deferred startup has not been started.");
            }
        }
    }

    /// <summary>Outcomes recorded so far, in run order.</summary>
    public IReadOnlyList<DeferredOutcome> Outcomes
    {
        get
        {
            lock (_gate)
            {
                return [.. _outcomes];
            }
        }
    }

    /// <summary>Starts the initializers on the thread pool. Idempotent; returns immediately; does nothing after disposal.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_run is not null || _disposed)
            {
                return;
            }

            _timeline.Mark(StartupMarks.DeferredStarted);
            var token = _cancellation.Token;
            _run = Task.Run(() => RunAsync(token), CancellationToken.None);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? run;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            // Under the same lock as Start: once disposed, no run can begin, and a run that began is awaited.
            _disposed = true;
            run = _run;
        }

        try
        {
            await _cancellation.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException)
        {
            // A callback an initializer registered on the token threw; the run is still awaited below.
        }

        if (run is not null)
        {
            await run.ConfigureAwait(false);
        }

        _cancellation.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        foreach (var initializer in _initializers)
        {
            var started = _time.GetTimestamp();
            var name = SafeName(initializer);
            DeferredOutcome outcome;
            if (cancellationToken.IsCancellationRequested)
            {
                outcome = new DeferredOutcome(name, DeferredStatus.Cancelled, TimeSpan.Zero, null);
            }
            else
            {
                try
                {
                    await initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
                    outcome = new DeferredOutcome(name, DeferredStatus.Completed, _time.GetElapsedTime(started), null);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    outcome = new DeferredOutcome(name, DeferredStatus.Cancelled, _time.GetElapsedTime(started), null);
                }
#pragma warning disable CA1031 // One failing initializer is recorded and must not stop the others or crash the shell.
                catch (Exception e)
#pragma warning restore CA1031
                {
                    outcome = new DeferredOutcome(name, DeferredStatus.Failed, _time.GetElapsedTime(started), e.GetType().FullName);
                }
            }

            lock (_gate)
            {
                _outcomes.Add(outcome);
            }
        }

        _timeline.Mark(StartupMarks.DeferredCompleted);
    }

    private static string SafeName(IDeferredInitializer initializer)
    {
        try
        {
            return initializer.Name;
        }
#pragma warning disable CA1031 // A broken diagnostic name must not fault the run.
        catch (Exception)
#pragma warning restore CA1031
        {
            return initializer.GetType().Name;
        }
    }
}
