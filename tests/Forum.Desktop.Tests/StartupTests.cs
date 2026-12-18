using System.Text.Json;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Forum.Core.Chats;
using Forum.Desktop.Shell;
using Forum.Desktop.Startup;
using Forum.Desktop.Views;

namespace Forum.Desktop.Tests;

/// <summary>Acceptance: no background service blocks initial paint; startup instrumentation smoke.</summary>
public sealed class StartupTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [AvaloniaFact]
    public void Startup_marks_reach_interactive_in_order_and_deferred_work_starts_only_after()
    {
        var probe = new RecordingInitializer("probe");
        var harness = ShellHarness.Open(deferred: [probe]);

        Assert.True(probe.Ran.Wait(Patience));
        harness.Composition.Deferred.Completion.Wait(Patience);

        var names = harness.Timeline.Snapshot().Select(m => m.Name).ToList();
        Assert.Equal(
            [StartupMarks.ShellOpened, StartupMarks.FirstFrame, StartupMarks.Interactive, StartupMarks.DeferredStarted, StartupMarks.DeferredCompleted],
            names);
        var times = harness.Timeline.Snapshot().Select(m => m.MillisecondsSinceProcessStart).ToList();
        Assert.Equal(times.Order(), times);
        Assert.Equal([new DeferredOutcome("probe", DeferredStatus.Completed, harness.Composition.Deferred.Outcomes[0].Duration, null)], harness.Composition.Deferred.Outcomes);
    }

    [AvaloniaFact]
    public void A_blocking_initializer_does_not_hold_back_first_paint_or_input()
    {
        using var release = new ManualResetEventSlim();
        var blocking = new BlockingInitializer(release);
        var harness = ShellHarness.Open(deferred: [blocking]);

        Assert.True(blocking.Entered.Wait(Patience), "deferred work did not start");
        Assert.NotNull(harness.Timeline.Elapsed(StartupMarks.Interactive));
        Assert.NotNull(harness.Window.CaptureRenderedFrame());

        // The shell keeps rendering and taking keyboard input while the initializer is stuck.
        harness.Press(Key.D2, PhysicalKey.Digit2, RawInputModifiers.Control, "2");
        Assert.IsType<TasksView>(harness.CurrentView);
        Assert.False(harness.Composition.Deferred.Completion.IsCompleted);

        release.Set();
        Assert.True(harness.Composition.Deferred.Completion.Wait(Patience));
        Assert.Equal(DeferredStatus.Completed, Assert.Single(harness.Composition.Deferred.Outcomes).Status);
    }

    [AvaloniaFact]
    public void A_slow_conversation_catalog_does_not_hold_back_first_paint()
    {
        var catalog = new GatedCatalog();
        var harness = ShellHarness.Open(catalog: catalog);

        Assert.NotNull(harness.Timeline.Elapsed(StartupMarks.Interactive));
        Assert.Empty(harness.Shell.Conversations);
        Assert.Equal("No conversation selected", harness.Shell.Chat.Heading);
        harness.Press(Key.D3, PhysicalKey.Digit3, RawInputModifiers.Control, "3");
        Assert.IsType<SkillsView>(harness.CurrentView);

        catalog.Release();
        ShellHarness.Pump();

        Assert.Equal(3, harness.Shell.Conversations.Count);
        Assert.Same(harness.Shell.Conversations[0], harness.Shell.SelectedConversation);
        Assert.IsType<SkillsView>(harness.CurrentView);
    }

    [AvaloniaFact]
    public void A_failing_conversation_catalog_leaves_the_shell_usable()
    {
        var harness = ShellHarness.Open(catalog: new FailingCatalog());

        Assert.Equal("Recent conversations could not be loaded.", harness.Shell.LoadError);
        harness.Press(Key.D4, PhysicalKey.Digit4, RawInputModifiers.Control, "4");
        Assert.IsType<ContextView>(harness.CurrentView);
    }

    [Fact]
    public void Startup_report_is_versioned_json_holding_only_names_and_timings()
    {
        var timeline = new StartupTimeline(TimeProvider.System, TimeSpan.FromMilliseconds(250));
        timeline.Mark(StartupMarks.MainEntered);
        timeline.Mark(StartupMarks.Interactive);

        using var report = JsonDocument.Parse(timeline.ToJson());

        Assert.Equal(1, report.RootElement.GetProperty("version").GetInt32());
        var marks = report.RootElement.GetProperty("marks").EnumerateArray().ToList();
        Assert.Equal([StartupMarks.MainEntered, StartupMarks.Interactive], marks.Select(m => m.GetProperty("name").GetString()));
        Assert.All(marks, m => Assert.Equal(["name", "millisecondsSinceProcessStart"], m.EnumerateObject().Select(p => p.Name)));
        Assert.True(marks[0].GetProperty("millisecondsSinceProcessStart").GetDouble() >= 250);
    }

    [Fact]
    public void Timeline_measures_from_process_start_and_records_each_mark_once()
    {
        var clock = new ManualClock();
        var timeline = new StartupTimeline(clock, TimeSpan.FromMilliseconds(100));

        clock.Advance(TimeSpan.FromMilliseconds(40));
        Assert.True(timeline.Mark("a"));
        clock.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(timeline.Mark("a"));

        Assert.Equal(TimeSpan.FromMilliseconds(140), timeline.Elapsed("a"));
        Assert.Null(timeline.Elapsed("b"));
        Assert.Single(timeline.Snapshot());
    }

    [Fact]
    public void Startup_options_parse_trace_and_exit_switches_and_ignore_the_rest()
    {
        var options = StartupOptions.Parse(["--unknown", "--startup-trace", "trace.json", "--exit-when-interactive"]);

        Assert.Equal(Path.GetFullPath("trace.json"), options.TracePath);
        Assert.True(options.ExitWhenInteractive);
        Assert.Equal(StartupOptions.None, StartupOptions.Parse([]));
        Assert.Null(StartupOptions.Parse(["--startup-trace"]).TracePath);
    }

    [Fact]
    public async Task Deferred_start_returns_before_synchronously_blocking_work_and_runs_initializers_in_order()
    {
        using var release = new ManualResetEventSlim();
        var blocking = new BlockingInitializer(release);
        var after = new RecordingInitializer("after");
        var timeline = new StartupTimeline(TimeProvider.System, TimeSpan.Zero);
        await using var startup = new DeferredStartup([blocking, after], timeline);

        startup.Start();
        startup.Start();

        Assert.True(blocking.Entered.Wait(Patience, TestContext.Current.CancellationToken));
        Assert.False(after.Ran.IsSet);
        release.Set();
        await startup.Completion.WaitAsync(Patience, TestContext.Current.CancellationToken);
        Assert.Equal(["blocking", "after"], startup.Outcomes.Select(o => o.Name));
    }

    [Fact]
    public async Task A_failing_initializer_is_recorded_by_type_only_and_the_next_one_still_runs()
    {
        var after = new RecordingInitializer("after");
        var timeline = new StartupTimeline(TimeProvider.System, TimeSpan.Zero);
        await using var startup = new DeferredStartup([new FailingInitializer(), after], timeline);

        startup.Start();
        await startup.Completion.WaitAsync(Patience, TestContext.Current.CancellationToken);

        var failed = startup.Outcomes[0];
        Assert.Equal(DeferredStatus.Failed, failed.Status);
        Assert.Equal(typeof(InvalidOperationException).FullName, failed.Error);
        Assert.DoesNotContain("secret", failed.ToString(), StringComparison.Ordinal);
        Assert.Equal(DeferredStatus.Completed, startup.Outcomes[1].Status);
    }

    [Fact]
    public async Task Disposal_cancels_running_initializers()
    {
        var waiting = new CancellableInitializer();
        var timeline = new StartupTimeline(TimeProvider.System, TimeSpan.Zero);
        var startup = new DeferredStartup([waiting, new RecordingInitializer("never")], timeline);
        startup.Start();
        Assert.True(waiting.Entered.Wait(Patience, TestContext.Current.CancellationToken));

        await startup.DisposeAsync().AsTask().WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal([DeferredStatus.Cancelled, DeferredStatus.Cancelled], startup.Outcomes.Select(o => o.Status));
    }

    [Fact]
    public async Task Disposal_before_start_prevents_starting()
    {
        var startup = new DeferredStartup([], new StartupTimeline(TimeProvider.System, TimeSpan.Zero));

        await startup.DisposeAsync();

        startup.Start();
        Assert.False(startup.Started);
    }

    private sealed class RecordingInitializer(string name) : IDeferredInitializer
    {
        public ManualResetEventSlim Ran { get; } = new();

        public string Name => name;

        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            Ran.Set();
            return Task.CompletedTask;
        }
    }

    private sealed class BlockingInitializer(ManualResetEventSlim release) : IDeferredInitializer
    {
        public ManualResetEventSlim Entered { get; } = new();

        public string Name => "blocking";

        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            // Deliberately synchronous: blocks whichever thread calls it.
            Entered.Set();
            release.Wait(Patience, CancellationToken.None);
            return Task.CompletedTask;
        }
    }

    private sealed class FailingInitializer : IDeferredInitializer
    {
        public string Name => "failing";

        public Task InitializeAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("secret endpoint detail");
    }

    private sealed class CancellableInitializer : IDeferredInitializer
    {
        public ManualResetEventSlim Entered { get; } = new();

        public string Name => "cancellable";

        public async Task InitializeAsync(CancellationToken cancellationToken)
        {
            Entered.Set();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    private sealed class GatedCatalog : IConversationCatalog
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly FakeConversationCatalog _inner = FakeConversationCatalog.WithSyntheticChats();

        public void Release() => _gate.SetResult();

        // The snapshot is taken when the read starts, as a store read would; the answer arrives on Release.
        public async Task<IReadOnlyList<Chat>> ListRecentAsync(int limit, CancellationToken cancellationToken)
        {
            var snapshot = await _inner.ListRecentAsync(limit, cancellationToken);
            await _gate.Task.WaitAsync(cancellationToken);
            return snapshot;
        }

        public Task<Chat> CreateAsync(string title, CancellationToken cancellationToken) => _inner.CreateAsync(title, cancellationToken);
    }

    private sealed class FailingCatalog : IConversationCatalog
    {
        public Task<IReadOnlyList<Chat>> ListRecentAsync(int limit, CancellationToken cancellationToken) =>
            Task.FromException<IReadOnlyList<Chat>>(new IOException("disk detail"));

        public Task<Chat> CreateAsync(string title, CancellationToken cancellationToken) =>
            Task.FromException<Chat>(new IOException("disk detail"));
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = 1_000_000;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
