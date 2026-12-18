using Avalonia.Controls;
using Avalonia.Input;

namespace Forum.Desktop.Shell;

/// <summary>The shell window. View behavior only; state lives in <see cref="ShellViewModel"/>.</summary>
internal sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        // Choosing the conversation that is already selected (for example from the Tasks view) returns to
        // the Chat route; a selection change already does so through the view model.
        ConversationList.Tapped += OnConversationTapped;
    }

    private void OnConversationTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is ShellViewModel { SelectedConversation: not null } shell)
        {
            shell.Navigate(ShellRoute.Chat);
        }
    }
}
