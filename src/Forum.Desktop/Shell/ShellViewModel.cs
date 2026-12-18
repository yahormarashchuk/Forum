using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Forum.Desktop.Shell;

/// <summary>
/// Root view model of the shell: workspace navigation, the recent conversation list, the content region's
/// current page, the composer, the model selector and the optional inspector. Pages are created once and
/// kept, so their state survives navigation. Runs on the UI thread; storage calls are awaited, never waited.
/// </summary>
/// <remarks>
/// The conversation catalog may arrive after the shell is shown: a store opened by a deferred initializer
/// hands its catalog to <see cref="AttachCatalog"/>, which loads the recent list. Until then the list is
/// empty and New chat is disabled.
/// </remarks>
internal sealed class ShellViewModel : ObservableObject
{
    /// <summary>How many recent conversations the left navigation shows.</summary>
    public const int RecentLimit = 50;

    private readonly Dictionary<ShellRoute, PageViewModel> _pages;
    private readonly Dictionary<ShellRoute, NavItemViewModel> _nav;
    private readonly Dictionary<Guid, string> _drafts = [];
    private readonly List<ConversationItemViewModel> _createdDuringLoad = [];
    private readonly AsyncRelayCommand _newChat;
    private IConversationCatalog? _catalog;
    private ShellRoute _route = ShellRoute.Chat;
    private PageViewModel _currentPage;
    private ConversationItemViewModel? _selectedConversation;
    private string? _loadError;
    private string? _actionError;
    private int _loadGeneration;
    private bool _loading;
    private bool _applyingLoad;

    public ShellViewModel(IConversationCatalog? catalog = null)
    {
        _catalog = catalog;

        Chat = new ChatPageViewModel(Composer);
        _pages = new Dictionary<ShellRoute, PageViewModel>
        {
            [ShellRoute.Chat] = Chat,
            [ShellRoute.Tasks] = new TasksPageViewModel(),
            [ShellRoute.Skills] = new SkillsPageViewModel(),
            [ShellRoute.Context] = new ContextPageViewModel(),
            [ShellRoute.Settings] = new SettingsPageViewModel(),
        };
        _currentPage = Chat;

        ChatNav = new NavItemViewModel(ShellRoute.Chat, "Chat", "Ctrl+1", Navigate) { IsActive = true };
        TasksNav = new NavItemViewModel(ShellRoute.Tasks, "Tasks", "Ctrl+2", Navigate);
        SkillsNav = new NavItemViewModel(ShellRoute.Skills, "Skills", "Ctrl+3", Navigate);
        ContextNav = new NavItemViewModel(ShellRoute.Context, "Context", "Ctrl+4", Navigate);
        SettingsNav = new NavItemViewModel(ShellRoute.Settings, "Settings", "Ctrl+,", Navigate);
        _nav = new[] { ChatNav, TasksNav, SkillsNav, ContextNav, SettingsNav }.ToDictionary(n => n.Route);
        Workspace = [TasksNav, SkillsNav, ContextNav];

        _newChat = new AsyncRelayCommand(NewChatAsync, () => _catalog is not null);
    }

    public ObservableCollection<ConversationItemViewModel> Conversations { get; } = [];

    /// <summary>Workspace destinations listed under the conversations: Tasks, Skills and Context.</summary>
    public IReadOnlyList<NavItemViewModel> Workspace { get; }

    public NavItemViewModel ChatNav { get; }

    public NavItemViewModel TasksNav { get; }

    public NavItemViewModel SkillsNav { get; }

    public NavItemViewModel ContextNav { get; }

    public NavItemViewModel SettingsNav { get; }

    public ChatPageViewModel Chat { get; }

    /// <summary>The composer. Its draft belongs to the selected conversation and is swapped on selection.</summary>
    public ComposerViewModel Composer { get; } = new();

    public ModelSelectorViewModel ModelSelector { get; } = new();

    public InspectorViewModel Inspector { get; } = new();

    /// <summary>Creates a conversation. Disabled until a catalog is attached.</summary>
    public IAsyncRelayCommand NewChatCommand => _newChat;

    public bool HasCatalog => _catalog is not null;

    public ShellRoute Route => _route;

    public PageViewModel CurrentPage
    {
        get => _currentPage;
        private set => SetProperty(ref _currentPage, value);
    }

    /// <summary>The active conversation. Selecting one shows the Chat route; the inspector stays as it is.</summary>
    public ConversationItemViewModel? SelectedConversation
    {
        get => _selectedConversation;
        set
        {
            // While a reload rebuilds the list, the ListBox pushes null back through its two-way binding when
            // the items are cleared. Ignore it: the reload restores the selection itself, and swapping the
            // draft out and back would reset the composer's caret and undo state under the user's typing.
            if (_applyingLoad && value is null)
            {
                return;
            }

            if (Select(value) && value is not null)
            {
                Navigate(ShellRoute.Chat);
            }
        }
    }

    /// <summary>Set when the recent list could not be loaded. Holds a fixed message, never exception text.</summary>
    public string? LoadError
    {
        get => _loadError;
        private set
        {
            if (SetProperty(ref _loadError, value))
            {
                OnPropertyChanged(nameof(ErrorText));
            }
        }
    }

    /// <summary>Set when the last user action (such as New chat) failed; cleared by the next success.</summary>
    public string? ActionError
    {
        get => _actionError;
        private set
        {
            if (SetProperty(ref _actionError, value))
            {
                OnPropertyChanged(nameof(ErrorText));
            }
        }
    }

    /// <summary>What the navigation shows under Recent: the action error first, then the load error.</summary>
    public string? ErrorText => _actionError ?? _loadError;

    /// <summary>Returns the page instance for <paramref name="route"/>; the same instance on every call.</summary>
    public PageViewModel Page(ShellRoute route) => _pages[route];

    public void Navigate(ShellRoute route)
    {
        if (_route == route)
        {
            return;
        }

        _nav[_route].IsActive = false;
        _route = route;
        _nav[route].IsActive = true;
        CurrentPage = _pages[route];
        OnPropertyChanged(nameof(Route));
    }

    /// <summary>
    /// Supplies the conversation catalog once it is available (for example after a deferred initializer opened
    /// the store) and loads the recent list. Call on the UI thread. A second catalog is refused.
    /// </summary>
    public Task AttachCatalog(IConversationCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (_catalog is not null)
        {
            throw new InvalidOperationException("A conversation catalog is already attached.");
        }

        _catalog = catalog;
        OnPropertyChanged(nameof(HasCatalog));
        _newChat.NotifyCanExecuteChanged();
        return LoadAsync();
    }

    /// <summary>
    /// Loads the recent conversation list. Keeps the current selection when it is still listed, otherwise
    /// selects the most recent conversation. Only the newest of overlapping loads is applied, and a chat created
    /// while a load was in flight is kept even when the load's snapshot predates it. A failure leaves the shell
    /// usable and sets <see cref="LoadError"/>. Does nothing before a catalog is attached. A newer load that is
    /// cancelled also discards older in-flight results; the list then stays as it was until the next load.
    /// </summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (_catalog is not { } catalog)
        {
            return;
        }

        var generation = ++_loadGeneration;
        if (!_loading)
        {
            _createdDuringLoad.Clear();
        }

        _loading = true;
        IReadOnlyList<Core.Chats.Chat> chats;
        try
        {
            chats = await catalog.ListRecentAsync(RecentLimit, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            FinishLoad(generation);
            return;
        }
#pragma warning disable CA1031 // Storage failures must not take down the shell; the message is fixed and content-free.
        catch (Exception)
#pragma warning restore CA1031
        {
            if (generation == _loadGeneration)
            {
                LoadError = "Recent conversations could not be loaded.";
            }

            FinishLoad(generation);
            return;
        }

        if (generation != _loadGeneration)
        {
            return; // A newer load owns the list.
        }

        LoadError = null;
        var selectedId = _selectedConversation?.Id;
        var listed = chats.Select(c => c.Id).ToHashSet();
        var items = _createdDuringLoad.Where(c => !listed.Contains(c.Id))
            .Concat(chats.Select(c => new ConversationItemViewModel(c)))
            .Take(RecentLimit)
            .ToList();
        FinishLoad(generation);

        _applyingLoad = true;
        try
        {
            Conversations.Clear();
            foreach (var item in items)
            {
                Conversations.Add(item);
            }
        }
        finally
        {
            _applyingLoad = false;
        }

        var keep = selectedId is { } id ? Conversations.FirstOrDefault(c => c.Id == id) : null;
        Select(keep ?? Conversations.FirstOrDefault());

        ResyncListSelection();
    }

    /// <summary>
    /// The list dropped its selection when it was cleared, and that null was ignored. When the same item is
    /// kept, re-announcing it is not enough (the binding skips an unchanged value), so announce null and then
    /// the selection. The guard ignores any null the list echoes; drafts and pages are not touched.
    /// </summary>
    private void ResyncListSelection()
    {
        var selected = _selectedConversation;
        _applyingLoad = true;
        try
        {
            _selectedConversation = null;
            OnPropertyChanged(nameof(SelectedConversation));
            _selectedConversation = selected;
            OnPropertyChanged(nameof(SelectedConversation));
        }
        finally
        {
            _applyingLoad = false;
        }
    }

    private void FinishLoad(int generation)
    {
        if (generation == _loadGeneration)
        {
            _loading = false;
            _createdDuringLoad.Clear();
        }
    }

    private async Task NewChatAsync()
    {
        if (_catalog is not { } catalog)
        {
            return;
        }

        Core.Chats.Chat chat;
        try
        {
            chat = await catalog.CreateAsync("New chat", CancellationToken.None);
        }
#pragma warning disable CA1031 // See LoadAsync.
        catch (Exception)
#pragma warning restore CA1031
        {
            ActionError = "A new conversation could not be created.";
            return;
        }

        ActionError = null;
        var item = new ConversationItemViewModel(chat);
        if (_loading && _createdDuringLoad.Count < RecentLimit)
        {
            _createdDuringLoad.Add(item);
        }

        Conversations.Insert(0, item);
        while (Conversations.Count > RecentLimit)
        {
            Conversations.RemoveAt(Conversations.Count - 1);
        }

        SelectedConversation = item;
        Navigate(ShellRoute.Chat);
    }

    /// <summary>Changes the selection without changing route; stashes the outgoing draft and restores the incoming one.</summary>
    private bool Select(ConversationItemViewModel? value)
    {
        var previous = _selectedConversation;
        if (ReferenceEquals(previous, value) || (previous is not null && value is not null && previous.Id == value.Id && !Conversations.Contains(previous)))
        {
            // Same object, or a reload replaced the item for the same conversation: keep the draft, adopt the new item.
            if (!ReferenceEquals(previous, value))
            {
                SetProperty(ref _selectedConversation, value, nameof(SelectedConversation));
                Chat.Conversation = value;
                Inspector.Conversation = value;
            }

            return false;
        }

        if (previous is not null)
        {
            if (Composer.Draft.Length > 0)
            {
                _drafts[previous.Id] = Composer.Draft;
            }
            else
            {
                _drafts.Remove(previous.Id);
            }
        }

        SetProperty(ref _selectedConversation, value, nameof(SelectedConversation));
        if (previous is null && value is not null && Composer.Draft.Length > 0)
        {
            // Nothing was selected before: text typed while the list was still loading (or empty) stays in
            // the composer and now belongs to the incoming conversation, after any draft it already had.
            if (_drafts.Remove(value.Id, out var earlier))
            {
                Composer.Draft = earlier + Environment.NewLine + Composer.Draft;
            }
        }
        else if (value is not null && _drafts.TryGetValue(value.Id, out var draft))
        {
            Composer.Draft = draft;
        }
        else
        {
            Composer.Draft = string.Empty;
        }
        Chat.Conversation = value;
        Inspector.Conversation = value;
        return true;
    }
}
