using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Forum.Desktop.Shell;

internal enum InspectorSection
{
    /// <summary>Per-chat overrides for the selected conversation.</summary>
    Chat,

    /// <summary>Endpoint and worker health.</summary>
    Health,
}

/// <summary>
/// The optional right inspector. Its open state and section belong to the shell, not to a conversation,
/// so they survive switching chats and routes; only <see cref="Conversation"/> follows the selection.
/// </summary>
internal sealed class InspectorViewModel : ObservableObject
{
    private bool _isOpen;
    private InspectorSection _section = InspectorSection.Chat;
    private ConversationItemViewModel? _conversation;

    public InspectorViewModel()
    {
        ToggleCommand = new RelayCommand(() => IsOpen = !IsOpen);
        ShowChatCommand = new RelayCommand(() => Section = InspectorSection.Chat);
        ShowHealthCommand = new RelayCommand(() => Section = InspectorSection.Health);
    }

    public ICommand ToggleCommand { get; }

    public ICommand ShowChatCommand { get; }

    public ICommand ShowHealthCommand { get; }

    public bool IsOpen
    {
        get => _isOpen;
        set => SetProperty(ref _isOpen, value);
    }

    public InspectorSection Section
    {
        get => _section;
        set
        {
            if (SetProperty(ref _section, value))
            {
                OnPropertyChanged(nameof(IsChatSection));
                OnPropertyChanged(nameof(IsHealthSection));
            }
        }
    }

    public bool IsChatSection => _section == InspectorSection.Chat;

    public bool IsHealthSection => _section == InspectorSection.Health;

    public ConversationItemViewModel? Conversation
    {
        get => _conversation;
        set
        {
            if (SetProperty(ref _conversation, value))
            {
                OnPropertyChanged(nameof(ConversationTitle));
            }
        }
    }

    public string ConversationTitle => _conversation?.Title ?? "No conversation selected";

    /// <summary>Placeholder until deferred endpoint and worker checks report; nothing is probed at startup.</summary>
    public string HealthText { get; } = "Not checked yet.";
}

/// <summary>
/// The bottom composer's slots: draft text, Skills and attachment controls, and a coding-agent selector that
/// is independent of the primary model. Sending, attachments and Skill selection are not wired in yet, so
/// those commands are disabled rather than faked.
/// </summary>
internal sealed class ComposerViewModel : ObservableObject
{
    private string _draft = string.Empty;
    private string? _codingAgent;

    public ComposerViewModel()
    {
        CodingAgents = ["No coding agent"];
        _codingAgent = CodingAgents[0];
        var unavailable = new RelayCommand(static () => { }, static () => false);
        SendCommand = unavailable;
        AddSkillCommand = unavailable;
        AttachCommand = unavailable;
    }

    public string Draft
    {
        get => _draft;
        set => SetProperty(ref _draft, value);
    }

    public ObservableCollection<string> CodingAgents { get; }

    public string? CodingAgent
    {
        get => _codingAgent;
        set => SetProperty(ref _codingAgent, value);
    }

    public ICommand SendCommand { get; }

    public ICommand AddSkillCommand { get; }

    public ICommand AttachCommand { get; }
}

/// <summary>The top-bar primary model selector. Shows the selection only; endpoint identity and capability state are on inspection.</summary>
internal sealed class ModelSelectorViewModel : ObservableObject
{
    public string DisplayName { get; } = "No primary model";
}
