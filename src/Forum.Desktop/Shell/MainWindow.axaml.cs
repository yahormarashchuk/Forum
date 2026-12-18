using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Forum.Desktop.Shell;

/// <summary>The shell window. View behavior only; state lives in <see cref="ShellViewModel"/>.</summary>
internal sealed partial class MainWindow : Window
{
    /// <summary>Automation id of the composer's input box.</summary>
    public const string ComposerInputId = "composer-input";

    public MainWindow()
    {
        InitializeComponent();

        // Choosing the conversation that is already selected (for example from the Tasks view) returns to
        // the Chat route; a selection change already does so through the view model.
        ConversationList.Tapped += OnConversationTapped;
    }

    /// <summary>Moves keyboard focus to the composer when the Chat view is showing. Returns whether it did.</summary>
    public bool FocusComposer()
    {
        var input = this.GetVisualDescendants()
            .OfType<TextBox>()
            .FirstOrDefault(t => AutomationProperties.GetAutomationId(t) == ComposerInputId);
        return input is not null && input.Focus(NavigationMethod.Tab);
    }

    private void OnConversationTapped(object? sender, TappedEventArgs e)
    {
        // Only a tap on a conversation row counts; blank space and the scroll bar do not.
        var onItem = (e.Source as Avalonia.Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null;
        if (onItem && DataContext is ShellViewModel { SelectedConversation: not null } shell)
        {
            shell.Navigate(ShellRoute.Chat);
        }
    }
}
