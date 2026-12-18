using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Forum.Desktop.Shell;

namespace Forum.Desktop.Tests;

/// <summary>Acceptance: inspector state survives chat switching.</summary>
public sealed class InspectorTests
{
    [AvaloniaFact]
    public void Inspector_stays_open_on_its_section_while_switching_chats_and_routes()
    {
        var harness = ShellHarness.Open();
        var panel = harness.Find<Border>("InspectorPanel");
        Assert.False(panel.IsVisible);

        harness.Press(Key.I, PhysicalKey.I, RawInputModifiers.Control, "i");
        harness.Shell.Inspector.ShowHealthCommand.Execute(null);
        ShellHarness.Pump();
        Assert.True(panel.IsVisible);

        // Switch chat with the keyboard.
        harness.TabTo("nav-conversations");
        harness.Press(Key.Down, PhysicalKey.ArrowDown);
        harness.Press(Key.Down, PhysicalKey.ArrowDown);

        Assert.Same(harness.Shell.Conversations[2], harness.Shell.SelectedConversation);
        Assert.True(harness.Shell.Inspector.IsOpen);
        Assert.Equal(InspectorSection.Health, harness.Shell.Inspector.Section);
        Assert.True(panel.IsVisible);
        Assert.True(harness.Find<StackPanel>("InspectorHealthSection").IsVisible);

        // The chat section follows the newly selected conversation.
        harness.Shell.Inspector.ShowChatCommand.Execute(null);
        ShellHarness.Pump();
        Assert.Equal(harness.Shell.Conversations[2].Title, harness.Find<TextBlock>("InspectorConversationTitle").Text);

        // Leaving for another route and coming back keeps it open.
        harness.Press(Key.D2, PhysicalKey.Digit2, RawInputModifiers.Control, "2");
        harness.Press(Key.D1, PhysicalKey.Digit1, RawInputModifiers.Control, "1");
        Assert.True(panel.IsVisible);
        Assert.Equal(InspectorSection.Chat, harness.Shell.Inspector.Section);
    }

    [AvaloniaFact]
    public void Inspector_toggle_is_reachable_and_operable_by_keyboard()
    {
        var harness = ShellHarness.Open();
        harness.TabTo("top-inspector");

        harness.Press(Key.Space, PhysicalKey.Space, text: " ");

        Assert.True(harness.Shell.Inspector.IsOpen);
        harness.TabTo("inspector-health");
        harness.Press(Key.Enter, PhysicalKey.Enter);
        Assert.Equal(InspectorSection.Health, harness.Shell.Inspector.Section);

        harness.Press(Key.I, PhysicalKey.I, RawInputModifiers.Control, "i");
        Assert.False(harness.Shell.Inspector.IsOpen);
        Assert.False(harness.Find<Border>("InspectorPanel").IsVisible);
    }

    [AvaloniaFact]
    public void Reloading_the_recent_list_keeps_the_selected_chat_and_the_inspector()
    {
        var harness = ShellHarness.Open();
        harness.Shell.Inspector.IsOpen = true;
        harness.Shell.SelectedConversation = harness.Shell.Conversations[1];
        var selectedId = harness.Shell.SelectedConversation.Id;

        harness.Shell.LoadAsync().GetAwaiter().GetResult();
        ShellHarness.Pump();

        Assert.Equal(selectedId, harness.Shell.SelectedConversation?.Id);
        Assert.Equal(selectedId, harness.Shell.Inspector.Conversation?.Id);
        Assert.True(harness.Shell.Inspector.IsOpen);
    }
}
