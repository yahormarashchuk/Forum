using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace Forum.Worker.Native;

/// <summary>
/// Drains one child output pipe into a fixed-size buffer. Exceeding the bound stops intake and raises the overflow
/// callback so the supervisor terminates the attempt; the retained prefix is kept as bounded evidence.
/// </summary>
internal sealed class BoundedPipeReader : IDisposable
{
    private readonly FileStream _stream;
    private readonly int _limit;
    private readonly Action _onOverflow;
    private readonly MemoryStream _buffer = new();
    private readonly Lock _gate = new();
    private Thread? _thread;
    private Stopwatch? _clock;

    public BoundedPipeReader(SafeFileHandle readEnd, int limit, Action onOverflow)
    {
        ArgumentNullException.ThrowIfNull(readEnd);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        _stream = new FileStream(readEnd, FileAccess.Read, 1, false);
        _limit = limit;
        _onOverflow = onOverflow;
    }

    public bool Overflowed { get; private set; }

    public TimeSpan? FirstByteAt { get; private set; }

    public void Start(Stopwatch clock)
    {
        _clock = clock;
        _thread = new Thread(Pump) { IsBackground = true, Name = "forum-pipe" };
        _thread.Start();
    }

    /// <summary>Waits for end of stream (all writers closed). Returns false if the pump is still blocked.</summary>
    public bool Complete(TimeSpan deadline) => _thread is null || _thread.Join(deadline);

    public byte[] Bytes()
    {
        lock (_gate)
        {
            return _buffer.ToArray();
        }
    }

    public void Dispose()
    {
        _stream.Dispose();
        _buffer.Dispose();
    }

    private void Pump()
    {
        var chunk = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var read = _stream.Read(chunk, 0, chunk.Length);
                if (read == 0)
                {
                    return;
                }

                lock (_gate)
                {
                    FirstByteAt ??= _clock?.Elapsed;
                    var room = _limit - (int)_buffer.Length;
                    _buffer.Write(chunk, 0, Math.Min(room, read));
                    if (read > room)
                    {
                        Overflowed = true;
                    }
                }

                if (Overflowed)
                {
                    _onOverflow();
                    return;
                }
            }
        }
        catch (IOException)
        {
            // Broken pipe: every writer has gone.
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
