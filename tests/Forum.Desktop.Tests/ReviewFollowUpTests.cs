using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Forum.Core.Chats;
using Forum.Desktop.Shell;
using Forum.Desktop.Startup;
using Forum.Desktop.Views;

namespace Forum.Desktop.Tests;

/// <summary>Seams for the store-backed shell, per-chat drafts, shutdown and the launch switches.</summary>
public sealed class ReviewFollowUpTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [AvaloniaFact]
    public void Composer_has_focus_once_the_shell_is_interactive()
    {
        var harness = ShellHarness.Open();

        Assert.NotNull(harness.Timeline.Elapsed(StartupMarks.Interactive));
        Assert.Equal(MainWindow.ComposerInputId, harness.FocusedId);
    }

    [AvaloniaFact]
    public void A_catalog_attached_by_a_deferred_initializer_loads_the_list_and_enables_new_chat()
    {
        var timeline = new StartupTimeline(TimeProvider.System, TimeSpan.Zero);
        ShellComposition? composition = null;
        var store = new TrackingResource("store");
        var opener = new DelegateInitializer("open-store", cancellationToken =>
        {
            // Runs on the thread pool after interactive, as opening a real store would.
            composition!.Own(store);
            Dispatcher.UIThread.Post(() => { _ = composition.Shell.AttachCatalog(FakeConversationCatalog.WithSyntheticChats()); });
            return Task.CompletedTask;
        });
        composition = ShellComposition.Create(timeline, deferred: [opener], attachCatalogLater: true);
        Assert.False(composition.Shell.HasCatalog);
        Assert.False(composition.Shell.NewChatCommand.CanExecute(null));

        composition.Window.Show();
        ShellHarness.Pump();
        Assert.True(composition.Deferred.Completion.Wait(Patience));
        ShellHarness.Pump();

        Assert.Equal(3, composition.Shell.Conversations.Count);
        Assert.True(composition.Shell.NewChatCommand.CanExecute(null));
        Assert.Throws<InvalidOperationException>(() => { _ = composition.Shell.AttachCatalog(FakeConversationCatalog.WithSyntheticChats()); });
        Assert.True(composition.Shutdown(Patience));
        Assert.True(store.Disposed);
    }

    [AvaloniaFact]
    public void A_chat_created_while_the_list_is_loading_survives_the_older_snapshot()
    {
        var catalog = new SnapshotCatalog();
        var harness = ShellHarness.Open(catalog: catalog);
        Assert.Empty(harness.Shell.Conversations);

        harness.Press(Key.N, PhysicalKey.N, RawInputModifiers.Control, "n");
        var created = Assert.Single(harness.Shell.Conversations);
        catalog.Release();
        ShellHarness.Pump();

        Assert.Equal(4, harness.Shell.Conversations.Count);
        Assert.Equal(created.Id, harness.Shell.Conversations[0].Id);
        Assert.Equal(created.Id, harness.Shell.SelectedConversation?.Id);
        Assert.Equal("New chat", harness.Shell.Chat.Heading);
        Assert.Same(harness.Shell.SelectedConversation, harness.Find<ListBox>("ConversationList").SelectedItem);
    }

    [AvaloniaFact]
    public void The_list_highlights_the_selection_after_every_reload()
    {
        var harness = ShellHarness.Open();
        var list = harness.Find<ListBox>("ConversationList");
        harness.Shell.SelectedConversation = harness.Shell.Conversations[2];

        harness.Shell.LoadAsync().GetAwaiter().GetResult();
        ShellHarness.Pump();

        Assert.Equal(harness.Shell.Conversations[2].Id, harness.Shell.SelectedConversation?.Id);
        Assert.Same(harness.Shell.SelectedConversation, list.SelectedItem);
    }

    [AvaloniaFact]
    public void Early_text_is_appended_to_a_draft_the_conversation_already_had()
    {
        var catalog = new SwitchableCatalog();
        var harness = ShellHarness.Open(catalog: catalog);
        var first = harness.Shell.SelectedConversation!;
        harness.Shell.Composer.Draft = "x";

        catalog.Empty = true;
        harness.Shell.LoadAsync().GetAwaiter().GetResult();
        Assert.Null(harness.Shell.SelectedConversation);
        harness.Shell.Composer.Draft = "y";
        catalog.Empty = false;
        harness.Shell.LoadAsync().GetAwaiter().GetResult();

        Assert.Equal(first.Id, harness.Shell.SelectedConversation?.Id);
        Assert.Equal("x" + Environment.NewLine + "y", harness.Shell.Composer.Draft);
    }

    [AvaloniaFact]
    public void Text_typed_before_the_catalog_arrives_stays_with_the_first_conversation()
    {
        var composition = ShellComposition.Create(new StartupTimeline(TimeProvider.System, TimeSpan.Zero), attachCatalogLater: true);
        composition.Window.Show();
        ShellHarness.Pump();
        Assert.Equal(MainWindow.ComposerInputId, (composition.Window.FocusManager?.GetFocusedElement() as Control)?.GetValue(Avalonia.Automation.AutomationProperties.AutomationIdProperty));
        composition.Window.KeyTextInput("typed early");
        ShellHarness.Pump();

        composition.Shell.AttachCatalog(FakeConversationCatalog.WithSyntheticChats()).GetAwaiter().GetResult();
        ShellHarness.Pump();

        Assert.NotNull(composition.Shell.SelectedConversation);
        Assert.Equal("typed early", composition.Shell.Composer.Draft);
        composition.Shell.SelectedConversation = composition.Shell.Conversations[1];
        composition.Shell.SelectedConversation = composition.Shell.Conversations[0];
        Assert.Equal("typed early", composition.Shell.Composer.Draft);
    }

    [AvaloniaFact]
    public void A_reload_while_typing_leaves_the_composer_untouched()
    {
        var harness = ShellHarness.Open();
        harness.Window.KeyTextInput("half a sentence");
        ShellHarness.Pump();
        var changes = new List<string>();
        harness.Shell.Composer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ComposerViewModel.Draft))
            {
                changes.Add(harness.Shell.Composer.Draft);
            }
        };

        harness.Shell.LoadAsync().GetAwaiter().GetResult();
        ShellHarness.Pump();

        Assert.Empty(changes);
        Assert.Equal("half a sentence", harness.Shell.Composer.Draft);
    }

    [AvaloniaFact]
    public void Only_the_newest_of_overlapping_loads_is_applied()
    {
        var catalog = new SequencedCatalog();
        var shell = new ShellViewModel(catalog);

        var first = shell.LoadAsync();
        var second = shell.LoadAsync();
        catalog.Answer(1, ["newer"]);
        Dispatcher.UIThread.RunJobs();
        catalog.Answer(0, ["older"]);
        Dispatcher.UIThread.RunJobs();

        Assert.True(first.IsCompleted && second.IsCompleted);
        Assert.Equal(["newer"], shell.Conversations.Select(c => c.Title));
    }

    [AvaloniaFact]
    public void Each_conversation_keeps_its_own_draft()
    {
        var harness = ShellHarness.Open();
        var (a, b) = (harness.Shell.Conversations[0], harness.Shell.Conversations[1]);
        harness.Window.KeyTextInput("draft for A");
        ShellHarness.Pump();
        Assert.Equal("draft for A", harness.Shell.Composer.Draft);

        harness.Shell.SelectedConversation = b;
        Assert.Equal(string.Empty, harness.Shell.Composer.Draft);
        harness.Shell.Composer.Draft = "draft for B";

        harness.Shell.SelectedConversation = a;
        Assert.Equal("draft for A", harness.Shell.Composer.Draft);
        harness.Shell.LoadAsync().GetAwaiter().GetResult();
        Assert.Equal("draft for A", harness.Shell.Composer.Draft);
        harness.Shell.SelectedConversation = harness.Shell.Conversations[1];
        Assert.Equal("draft for B", harness.Shell.Composer.Draft);
    }

    [AvaloniaFact]
    public void A_failed_new_chat_is_reported_and_a_later_success_clears_it()
    {
        var catalog = new FlakyCreateCatalog();
        var harness = ShellHarness.Open(catalog: catalog);

        harness.Press(Key.N, PhysicalKey.N, RawInputModifiers.Control, "n");
        Assert.Equal("A new conversation could not be created.", harness.Shell.ErrorText);
        Assert.Null(harness.Shell.LoadError);

        catalog.Fail = false;
        harness.Press(Key.N, PhysicalKey.N, RawInputModifiers.Control, "n");
        Assert.Null(harness.Shell.ErrorText);
        Assert.Equal(4, harness.Shell.Conversations.Count);
    }

    [AvaloniaFact]
    public void Tapping_blank_list_space_does_not_leave_the_current_view()
    {
        var harness = ShellHarness.Open();
        harness.Press(Key.D2, PhysicalKey.Digit2, RawInputModifiers.Control, "2");
        var list = harness.Find<ListBox>("ConversationList");
        var origin = list.TranslatePoint(new Point(0, 0), harness.Window)!.Value;

        var blank = origin + new Point(20, list.Bounds.Height - 4);
        harness.Window.MouseDown(blank, MouseButton.Left);
        harness.Window.MouseUp(blank, MouseButton.Left);
        ShellHarness.Pump();
        Assert.IsType<TasksView>(harness.CurrentView);

        var firstRow = origin + new Point(20, 12);
        harness.Window.MouseDown(firstRow, MouseButton.Left);
        harness.Window.MouseUp(firstRow, MouseButton.Left);
        ShellHarness.Pump();
        Assert.IsType<ChatView>(harness.CurrentView);
    }

    [AvaloniaFact]
    public void Deferred_work_is_released_when_no_frame_arrives()
    {
        var timeline = new StartupTimeline(TimeProvider.System, TimeSpan.Zero);
        var deferred = new DeferredStartup([], timeline);
        var window = new Window();
        var interactive = 0;
        Action<TimeSpan>? frame = null;
        StartupInstrumentation.Attach(window, timeline, deferred, () => interactive++, TimeSpan.FromMilliseconds(30), (_, callback) => frame = callback);

        window.Show(); // The frame request is captured and withheld, as when a window never renders.
        var deadline = DateTime.UtcNow + Patience;
        while (!deferred.Started && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.True(deferred.Started);
        Assert.Equal(1, interactive);
        var marks = timeline.Snapshot().Select(m => m.Name).ToList();
        Assert.Contains(StartupMarks.InteractiveFallback, marks);
        Assert.DoesNotContain(StartupMarks.FirstFrame, marks);

        // A frame that arrives late cannot release a second time.
        Assert.NotNull(frame);
        frame(TimeSpan.Zero);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, interactive);
        Assert.Null(timeline.Elapsed(StartupMarks.Interactive));
        window.Close();
    }

    [AvaloniaFact]
    public async Task Shutdown_disposes_owned_resources_in_reverse_order_and_isolates_failures()
    {
        var order = new List<string>();
        var composition = CreateDetached([]);
        composition.Own(new TrackingResource("first", order));
        composition.Own(new TrackingResource("failing", order, fail: true));
        composition.Own(new TrackingResource("last", order));

        Assert.True(await Task.Run(() => composition.Shutdown(Patience), TestContext.Current.CancellationToken));

        Assert.Equal(["last", "failing", "first"], order);
    }

    [AvaloniaFact]
    public async Task A_failing_cancellation_callback_does_not_skip_resource_disposal()
    {
        var registered = new ManualResetEventSlim();
        var throwsOnCancel = new DelegateInitializer("throws-on-cancel", async cancellationToken =>
        {
            cancellationToken.Register(() => throw new InvalidOperationException("callback failed"));
            registered.Set();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        });
        var store = new TrackingResource("store");
        var composition = CreateDetached([throwsOnCancel]);
        composition.Own(store);
        composition.Deferred.Start();
        Assert.True(registered.Wait(Patience, TestContext.Current.CancellationToken));

        Assert.True(await Task.Run(() => composition.Shutdown(Patience), TestContext.Current.CancellationToken));

        Assert.True(store.Disposed);
        registered.Dispose();
    }

    [AvaloniaFact]
    public async Task A_resource_owned_while_deferred_work_stops_is_disposed_in_order_before_shutdown_returns()
    {
        var order = new List<string>();
        var entered = new ManualResetEventSlim();
        ShellComposition? composition = null;
        var cooperative = new DelegateInitializer("opens-store-late", async cancellationToken =>
        {
            entered.Set();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                await Task.Delay(50, CancellationToken.None); // Finishing its work during the cancellation window.
                composition!.Own(new TrackingResource("late-store", order, delay: TimeSpan.FromMilliseconds(50)));
                throw;
            }
        });
        composition = CreateDetached([cooperative]);
        composition.Own(new TrackingResource("early", order));
        composition.Deferred.Start();
        Assert.True(entered.Wait(Patience, TestContext.Current.CancellationToken));

        Assert.True(await Task.Run(() => composition.Shutdown(Patience), TestContext.Current.CancellationToken));

        Assert.Equal(["late-store", "early"], order);
        entered.Dispose();
    }

    [AvaloniaFact]
    public async Task A_resource_owned_after_shutdown_is_disposed_at_once()
    {
        var composition = CreateDetached([]);
        Assert.True(await Task.Run(() => composition.Shutdown(Patience), TestContext.Current.CancellationToken));
        var late = new TrackingResource("late");

        composition.Own(late);

        Assert.True(late.Disposed);
    }

    [AvaloniaFact]
    public async Task Shutdown_gives_up_after_the_grace_period_when_an_initializer_ignores_cancellation()
    {
        using var release = new ManualResetEventSlim();
        var stubborn = new DelegateInitializer("stubborn", _ =>
        {
            release.Wait(Patience, CancellationToken.None);
            return Task.CompletedTask;
        });
        var composition = CreateDetached([stubborn]);
        composition.Deferred.Start();

        var finished = await Task.Run(() => composition.Shutdown(TimeSpan.FromMilliseconds(100)), TestContext.Current.CancellationToken);

        Assert.False(finished);
        release.Set();
    }

    [Fact]
    public async Task Reporter_writes_the_trace_then_requests_shutdown()
    {
        var path = Path.Combine(Path.GetTempPath(), "forum-f08-" + Guid.NewGuid().ToString("n") + ".json");
        var timeline = new StartupTimeline(TimeProvider.System, TimeSpan.Zero);
        timeline.Mark(StartupMarks.Interactive);
        var shutdowns = 0;
        try
        {
            Assert.True(await StartupReporter.ReportAsync(timeline, new StartupOptions(path, true), () => shutdowns++));
            Assert.Contains(StartupMarks.Interactive, await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken), StringComparison.Ordinal);
            Assert.Equal(1, shutdowns);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Reporter_still_exits_when_the_trace_cannot_be_written_and_stays_quiet_without_the_switch()
    {
        var unwritable = Path.Combine(Path.GetTempPath(), "forum-f08-missing-" + Guid.NewGuid().ToString("n"), "trace.json");
        var timeline = new StartupTimeline(TimeProvider.System, TimeSpan.Zero);
        var shutdowns = 0;

        Assert.False(await StartupReporter.ReportAsync(timeline, new StartupOptions(unwritable, true), () => shutdowns++));
        Assert.Equal(1, shutdowns);
        Assert.False(await StartupReporter.ReportAsync(timeline, new StartupOptions(null, false), () => shutdowns++));
        Assert.Equal(1, shutdowns);
    }

    [Fact]
    public void An_unusable_trace_path_disables_the_trace_instead_of_failing_startup()
    {
        Assert.Null(StartupOptions.Parse(["--startup-trace", "bad\0path"]).TracePath);
    }

    [Fact]
    public async Task An_initializer_with_a_throwing_name_is_still_recorded()
    {
        var startup = new DeferredStartup([new ThrowingNameInitializer()], new StartupTimeline(TimeProvider.System, TimeSpan.Zero));
        startup.Start();
        await startup.Completion.WaitAsync(Patience, TestContext.Current.CancellationToken);

        var outcome = Assert.Single(startup.Outcomes);
        Assert.Equal(nameof(ThrowingNameInitializer), outcome.Name);
        Assert.Equal(DeferredStatus.Completed, outcome.Status);
        await startup.DisposeAsync();
    }

    // A composition whose window is never shown; Shutdown itself does not need the UI thread.
    private static ShellComposition CreateDetached(IEnumerable<IDeferredInitializer> deferred) =>
        ShellComposition.Create(new StartupTimeline(TimeProvider.System, TimeSpan.Zero), deferred: deferred);

    private sealed class TrackingResource(string name, List<string>? order = null, bool fail = false, TimeSpan delay = default) : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public async ValueTask DisposeAsync()
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay);
            }

            lock (order ?? [])
            {
                order?.Add(name);
            }

            Disposed = true;
            if (fail)
            {
                throw new IOException("dispose failed");
            }
        }
    }

    private sealed class SwitchableCatalog : IConversationCatalog
    {
        private readonly FakeConversationCatalog _inner = FakeConversationCatalog.WithSyntheticChats();

        public bool Empty { get; set; }

        public Task<IReadOnlyList<Chat>> ListRecentAsync(int limit, CancellationToken cancellationToken) =>
            Empty ? Task.FromResult<IReadOnlyList<Chat>>([]) : _inner.ListRecentAsync(limit, cancellationToken);

        public Task<Chat> CreateAsync(string title, CancellationToken cancellationToken) => _inner.CreateAsync(title, cancellationToken);
    }

    private sealed class DelegateInitializer(string name, Func<CancellationToken, Task> run) : IDeferredInitializer
    {
        public string Name => name;

        public Task InitializeAsync(CancellationToken cancellationToken) => run(cancellationToken);
    }

    private sealed class ThrowingNameInitializer : IDeferredInitializer
    {
        public string Name => throw new InvalidOperationException("no name");

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>Snapshot taken when the read starts; answered on <see cref="Release"/>.</summary>
    private sealed class SnapshotCatalog : IConversationCatalog
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly FakeConversationCatalog _inner = FakeConversationCatalog.WithSyntheticChats();

        public void Release() => _gate.SetResult();

        public async Task<IReadOnlyList<Chat>> ListRecentAsync(int limit, CancellationToken cancellationToken)
        {
            var snapshot = await _inner.ListRecentAsync(limit, cancellationToken);
            await _gate.Task.WaitAsync(cancellationToken);
            return snapshot;
        }

        public Task<Chat> CreateAsync(string title, CancellationToken cancellationToken) => _inner.CreateAsync(title, cancellationToken);
    }

    /// <summary>Each list call waits for its own answer.</summary>
    private sealed class SequencedCatalog : IConversationCatalog
    {
        private readonly List<TaskCompletionSource<IReadOnlyList<Chat>>> _calls = [];

        public void Answer(int call, string[] titles)
        {
            var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            _calls[call].SetResult([.. titles.Select(t => new Chat(Guid.NewGuid(), t, null, 0, at, at))]);
        }

        public Task<IReadOnlyList<Chat>> ListRecentAsync(int limit, CancellationToken cancellationToken)
        {
            var call = new TaskCompletionSource<IReadOnlyList<Chat>>();
            _calls.Add(call);
            return call.Task;
        }

        public Task<Chat> CreateAsync(string title, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FlakyCreateCatalog : IConversationCatalog
    {
        private readonly FakeConversationCatalog _inner = FakeConversationCatalog.WithSyntheticChats();

        public bool Fail { get; set; } = true;

        public Task<IReadOnlyList<Chat>> ListRecentAsync(int limit, CancellationToken cancellationToken) =>
            _inner.ListRecentAsync(limit, cancellationToken);

        public Task<Chat> CreateAsync(string title, CancellationToken cancellationToken) =>
            Fail ? Task.FromException<Chat>(new IOException("disk detail")) : _inner.CreateAsync(title, cancellationToken);
    }
}
