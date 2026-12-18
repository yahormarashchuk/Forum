using System.Diagnostics;
using System.Text.Json;

namespace Forum.Desktop.Startup;

/// <summary>Names of the startup marks, in the order a healthy launch records them.</summary>
internal static class StartupMarks
{
    /// <summary><c>Main</c> was entered.</summary>
    public const string MainEntered = "main-entered";

    /// <summary>Avalonia finished framework initialization and the composition root ran.</summary>
    public const string AppInitialized = "app-initialized";

    /// <summary>The shell window raised <c>Opened</c>.</summary>
    public const string ShellOpened = "shell-opened";

    /// <summary>
    /// The first animation-frame callback for the shell window ran on the UI thread: the start of the first
    /// render tick, before that frame's layout and commit.
    /// </summary>
    public const string FirstFrame = "first-frame";

    /// <summary>
    /// After the first frame's layout and render commit, the UI thread drained everything above background
    /// priority (including queued input): the shell and its composer accept input. Render-thread presentation
    /// of that frame is asynchronous and not included.
    /// </summary>
    public const string Interactive = "interactive";

    /// <summary>No frame arrived within the fallback period after Opened (for example a minimized start); deferred work was released anyway.</summary>
    public const string InteractiveFallback = "interactive-fallback";

    /// <summary>Deferred service initialization (store opening, adapter probes) began, after <see cref="Interactive"/>.</summary>
    public const string DeferredStarted = "deferred-started";

    /// <summary>Every deferred initializer finished, failed or was cancelled.</summary>
    public const string DeferredCompleted = "deferred-completed";
}

/// <summary>One named point of the launch, measured from process start.</summary>
internal sealed record StartupMark(string Name, double MillisecondsSinceProcessStart);

/// <summary>
/// Records the first occurrence of each startup mark on a monotonic clock. The origin is the OS process
/// start, so the report covers runtime load and JIT before <c>Main</c> as well as Forum's own work.
/// Thread-safe; recording is a lock and a timestamp, so it never delays the UI thread measurably.
/// </summary>
internal sealed class StartupTimeline
{
    private readonly TimeProvider _time;
    private readonly long _originTimestamp;
    private readonly List<StartupMark> _marks = [];
    private readonly Lock _gate = new();

    /// <param name="time">Monotonic clock.</param>
    /// <param name="elapsedBeforeCreation">Time that had already passed since process start when this timeline was created.</param>
    public StartupTimeline(TimeProvider time, TimeSpan elapsedBeforeCreation)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfLessThan(elapsedBeforeCreation, TimeSpan.Zero);
        _time = time;
        _originTimestamp = time.GetTimestamp() - (long)(elapsedBeforeCreation.TotalSeconds * time.TimestampFrequency);
    }

    /// <summary>Creates a timeline whose origin is this process's start time, as reported by the OS.</summary>
    public static StartupTimeline FromProcessStart()
    {
        TimeSpan elapsed;
        try
        {
            using var process = Process.GetCurrentProcess();
            elapsed = DateTime.Now - process.StartTime;
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            elapsed = TimeSpan.Zero;
        }

        // Clock adjustments between process start and now could make this negative or absurd; clamp it.
        if (elapsed < TimeSpan.Zero || elapsed > TimeSpan.FromMinutes(5))
        {
            elapsed = TimeSpan.Zero;
        }

        return new StartupTimeline(TimeProvider.System, elapsed);
    }

    /// <summary>Records <paramref name="name"/> unless it was already recorded. Returns whether it was new.</summary>
    public bool Mark(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var elapsed = _time.GetElapsedTime(_originTimestamp);
        lock (_gate)
        {
            if (_marks.Exists(m => m.Name == name))
            {
                return false;
            }

            _marks.Add(new StartupMark(name, Math.Round(elapsed.TotalMilliseconds, 3)));
            return true;
        }
    }

    /// <summary>Time from process start to <paramref name="name"/>, or null when it has not been recorded.</summary>
    public TimeSpan? Elapsed(string name)
    {
        lock (_gate)
        {
            var mark = _marks.Find(m => m.Name == name);
            return mark is null ? null : TimeSpan.FromMilliseconds(mark.MillisecondsSinceProcessStart);
        }
    }

    /// <summary>The marks recorded so far, in recording order.</summary>
    public IReadOnlyList<StartupMark> Snapshot()
    {
        lock (_gate)
        {
            return [.. _marks];
        }
    }

    /// <summary>A JSON report holding only mark names and timings: no paths, content or identity.</summary>
    public string ToJson()
    {
        var report = new StartupReport(1, Snapshot());
        return JsonSerializer.Serialize(report, StartupJsonContext.Default.StartupReport);
    }
}

/// <summary>Serialized form of a startup timeline.</summary>
internal sealed record StartupReport(int Version, IReadOnlyList<StartupMark> Marks);
