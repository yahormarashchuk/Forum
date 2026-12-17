using System.Collections.Concurrent;

namespace Forum.Platform.Storage;

/// <summary>
/// The single writer for one database: a dedicated background thread that runs queued units of work in order.
/// SQLite's ADO.NET async methods run synchronously, so this keeps every write off the UI thread and serialized.
/// </summary>
internal sealed class DatabaseWorker : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new(new ConcurrentQueue<Action>());
    private readonly Thread _thread;

    public DatabaseWorker(string name)
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = name };
        _thread.Start();
    }

    public int ManagedThreadId => _thread.ManagedThreadId;

    public Task<T> Run<T>(Func<T> work, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Execute()
        {
            // A unit that has not started may be cancelled; once started it runs to its (short) commit.
            if (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetCanceled(cancellationToken);
                return;
            }

            try
            {
                completion.TrySetResult(work());
            }
#pragma warning disable CA1031 // Every failure is handed to the caller's task, never swallowed.
            catch (Exception e)
#pragma warning restore CA1031
            {
                completion.TrySetException(e);
            }
        }

        try
        {
            _queue.Add(Execute, CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            throw new ObjectDisposedException(nameof(DatabaseWorker));
        }

        return completion.Task;
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        if (Environment.CurrentManagedThreadId != _thread.ManagedThreadId)
        {
            _thread.Join();
        }

        _queue.Dispose();
    }

    private void Loop()
    {
        foreach (var unit in _queue.GetConsumingEnumerable())
        {
            unit();
        }
    }
}
