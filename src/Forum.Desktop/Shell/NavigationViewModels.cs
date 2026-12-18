using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Forum.Core.Chats;

namespace Forum.Desktop.Shell;

/// <summary>The shell's named views. Every route is reachable by Tab traversal and by its shortcut.</summary>
internal enum ShellRoute
{
    Chat,
    Tasks,
    Skills,
    Context,
    Settings,
}

/// <summary>One left-navigation destination.</summary>
internal sealed class NavItemViewModel : ObservableObject
{
    private bool _isActive;

    public NavItemViewModel(ShellRoute route, string label, string gesture, Action<ShellRoute> navigate)
    {
        ArgumentNullException.ThrowIfNull(navigate);
        Route = route;
        Label = label;
        Gesture = gesture;
        ActivateCommand = new RelayCommand(() => navigate(route));
    }

    public ShellRoute Route { get; }

    public string Label { get; }

    /// <summary>Keyboard shortcut shown in the tooltip, e.g. <c>Ctrl+2</c>.</summary>
    public string Gesture { get; }

    /// <summary>Stable automation identifier, e.g. <c>nav-tasks</c>.</summary>
    public string AutomationId => "nav-" + Route.ToString().ToLowerInvariant();

    public string ToolTip => $"{Label} ({Gesture})";

    public ICommand ActivateCommand { get; }

    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }
}

/// <summary>A conversation in the recent list. Immutable apart from what the store reports.</summary>
internal sealed class ConversationItemViewModel(Chat chat) : ObservableObject
{
    public Guid Id { get; } = chat.Id;

    public string Title { get; } = chat.Title;

    public DateTimeOffset UpdatedAt { get; } = chat.UpdatedAt;
}

/// <summary>Base of the views the shell's content region can show.</summary>
internal abstract class PageViewModel(ShellRoute route, string title) : ObservableObject
{
    public ShellRoute Route { get; } = route;

    public string Title { get; } = title;
}

/// <summary>
/// The central conversation region and its composer. Messages, streaming and sending belong to the chat
/// interaction feature; this page only carries the selected conversation and the composer slots.
/// </summary>
internal sealed class ChatPageViewModel(ComposerViewModel composer) : PageViewModel(ShellRoute.Chat, "Chat")
{
    private ConversationItemViewModel? _conversation;

    public ComposerViewModel Composer { get; } = composer;

    public ConversationItemViewModel? Conversation
    {
        get => _conversation;
        set
        {
            if (SetProperty(ref _conversation, value))
            {
                OnPropertyChanged(nameof(Heading));
                OnPropertyChanged(nameof(HasConversation));
            }
        }
    }

    public bool HasConversation => _conversation is not null;

    public string Heading => _conversation?.Title ?? "No conversation selected";
}

/// <summary>Durable task status and evidence. Fake content until the scheduler feature supplies it.</summary>
internal sealed class TasksPageViewModel() : PageViewModel(ShellRoute.Tasks, "Tasks")
{
    public string EmptyText { get; } = "No tasks yet.";
}

/// <summary>Skill editing, versions and selection. Fake content until the Skills feature supplies it.</summary>
internal sealed class SkillsPageViewModel() : PageViewModel(ShellRoute.Skills, "Skills")
{
    public string EmptyText { get; } = "No Skills yet.";
}

/// <summary>Indexed roots, source references and grants. Fake content until the context feature supplies it.</summary>
internal sealed class ContextPageViewModel() : PageViewModel(ShellRoute.Context, "Context")
{
    public string EmptyText { get; } = "No indexed folders yet.";
}

/// <summary>Primary endpoint and coding-agent settings. Fake content until those settings are wired in.</summary>
internal sealed class SettingsPageViewModel() : PageViewModel(ShellRoute.Settings, "Settings")
{
    public string EmptyText { get; } = "Settings are not available yet.";
}
