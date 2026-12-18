using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Forum.Desktop.Shell;

/// <summary>
/// Root view model of the shell: workspace navigation, the recent conversation list, the content region's
/// current page, the composer, the model selector and the optional inspector. Pages are created once and
/// kept, so their state survives navigation. Runs on the UI thread; storage calls are awaited, never waited.
/// </summary>
internal sealed class ShellViewModel : ObservableObject
{
    /// <summary>How many recent conversations the left navigation loads.</summary>
    public const int RecentLimit = 50;

    private readonly IConversationCatalog _catalog;
    private readonly Dictionary<ShellRoute, PageViewModel> _pages;
    private readonly Dictionary<ShellRoute, NavItemViewModel> _nav;
    private ShellRoute _route = ShellRoute.Chat;
    private PageViewModel _currentPage;
    private ConversationItemViewModel? _selectedConversation;
    private string? _loadError;

    public ShellViewModel(IConversationCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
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

        NewChatCommand = new AsyncRelayCommand(NewChatAsync);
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

    public ComposerViewModel Composer { get; } = new();

    public ModelSelectorViewModel ModelSelector { get; } = new();

    public InspectorViewModel Inspector { get; } = new();

    public IAsyncRelayCommand NewChatCommand { get; }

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
            if (!SetProperty(ref _selectedConversation, value))
            {
                return;
            }

            Chat.Conversation = value;
            Inspector.Conversation = value;
            if (value is not null)
            {
                Navigate(ShellRoute.Chat);
            }
        }
    }

    /// <summary>Set when the recent list could not be loaded. Holds a fixed message, never exception text.</summary>
    public string? LoadError
    {
        get => _loadError;
        private set => SetProperty(ref _loadError, value);
    }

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
    /// Loads the recent conversation list. Keeps the current selection when it is still listed, otherwise
    /// selects the most recent conversation. A failure leaves the shell usable and sets <see cref="LoadError"/>.
    /// </summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<Core.Chats.Chat> chats;
        try
        {
            chats = await _catalog.ListRecentAsync(RecentLimit, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
#pragma warning disable CA1031 // Storage failures must not take down the shell; the message is fixed and content-free.
        catch (Exception)
#pragma warning restore CA1031
        {
            LoadError = "Recent conversations could not be loaded.";
            return;
        }

        LoadError = null;
        var selectedId = _selectedConversation?.Id;
        Conversations.Clear();
        foreach (var chat in chats)
        {
            Conversations.Add(new ConversationItemViewModel(chat));
        }

        var keep = selectedId is { } id ? Conversations.FirstOrDefault(c => c.Id == id) : null;
        SetSelectionWithoutNavigating(keep ?? Conversations.FirstOrDefault());
    }

    private async Task NewChatAsync()
    {
        Core.Chats.Chat chat;
        try
        {
            chat = await _catalog.CreateAsync("New chat", CancellationToken.None);
        }
#pragma warning disable CA1031 // See LoadAsync.
        catch (Exception)
#pragma warning restore CA1031
        {
            LoadError = "A new conversation could not be created.";
            return;
        }

        var item = new ConversationItemViewModel(chat);
        Conversations.Insert(0, item);
        SelectedConversation = item;
        Navigate(ShellRoute.Chat);
    }

    private void SetSelectionWithoutNavigating(ConversationItemViewModel? value)
    {
        if (SetProperty(ref _selectedConversation, value, nameof(SelectedConversation)))
        {
            Chat.Conversation = value;
            Inspector.Conversation = value;
        }
    }
}
