using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Forum.Desktop.Shell;
using Forum.Desktop.Views;

namespace Forum.Desktop.Tests;

/// <summary>Acceptance: keyboard navigation reaches every named view.</summary>
public sealed class NavigationTests
{
    public static TheoryData<string, string, Type> NavButtons => new()
    {
        { "nav-tasks", "Tasks", typeof(TasksView) },
        { "nav-skills", "Skills", typeof(SkillsView) },
        { "nav-context", "Context", typeof(ContextView) },
        { "nav-settings", "Settings", typeof(SettingsView) },
    };

    public static TheoryData<Key, PhysicalKey, string?, string, Type> Shortcuts => new()
    {
        { Key.D2, PhysicalKey.Digit2, "2", "Tasks", typeof(TasksView) },
        { Key.D3, PhysicalKey.Digit3, "3", "Skills", typeof(SkillsView) },
        { Key.D4, PhysicalKey.Digit4, "4", "Context", typeof(ContextView) },
        { Key.OemComma, PhysicalKey.Comma, ",", "Settings", typeof(SettingsView) },
    };

    [AvaloniaFact]
    public void Tab_cycle_reaches_every_navigation_target_and_the_composer()
    {
        var harness = ShellHarness.Open();

        var cycle = harness.TabCycle();

        string[] required =
        [
            "nav-new-chat", "nav-conversations", "nav-tasks", "nav-skills", "nav-context", "nav-settings",
            "top-model", "top-inspector", "composer-input", "composer-coding-agent",
        ];
        Assert.All(required, id => Assert.Contains(id, cycle));

        // Tab order is reading order: left navigation, top bar, then the conversation's composer.
        Assert.Equal(required[..9], cycle.Where(required[..9].Contains));
    }

    [AvaloniaFact]
    public void Shift_tab_walks_the_same_targets_backwards()
    {
        var harness = ShellHarness.Open();
        harness.TabTo("top-model");

        harness.Tab(backwards: true);

        Assert.Equal("nav-settings", harness.FocusedId);
    }

    [AvaloniaTheory]
    [MemberData(nameof(NavButtons))]
    public void Enter_on_a_navigation_button_shows_its_view(string automationId, string route, Type view)
    {
        var harness = ShellHarness.Open();
        harness.TabTo(automationId);

        harness.Press(Key.Enter, PhysicalKey.Enter);

        Assert.Equal(Enum.Parse<ShellRoute>(route), harness.Shell.Route);
        Assert.IsType(view, harness.CurrentView);
        Assert.Equal(automationId, harness.FocusedId);
    }

    [AvaloniaTheory]
    [MemberData(nameof(Shortcuts))]
    public void Shortcut_shows_its_view_from_anywhere(Key key, PhysicalKey physical, string? text, string route, Type view)
    {
        var harness = ShellHarness.Open();
        harness.TabTo("composer-input");

        harness.Press(key, physical, RawInputModifiers.Control, text);

        Assert.Equal(Enum.Parse<ShellRoute>(route), harness.Shell.Route);
        Assert.IsType(view, harness.CurrentView);
        Assert.Equal(string.Empty, harness.Shell.Composer.Draft);
    }

    [AvaloniaFact]
    public void Enter_on_the_conversation_list_returns_to_the_chat_view()
    {
        var harness = ShellHarness.Open();
        harness.Press(Key.D2, PhysicalKey.Digit2, RawInputModifiers.Control, "2");
        Assert.IsType<TasksView>(harness.CurrentView);
        harness.TabTo("nav-conversations");

        harness.Press(Key.Enter, PhysicalKey.Enter);

        Assert.Equal(ShellRoute.Chat, harness.Shell.Route);
        Assert.IsType<ChatView>(harness.CurrentView);
    }

    [AvaloniaFact]
    public void Arrow_keys_in_the_conversation_list_switch_chats()
    {
        var harness = ShellHarness.Open();
        harness.TabTo("nav-conversations");
        var first = harness.Shell.SelectedConversation;

        harness.Press(Key.Down, PhysicalKey.ArrowDown);

        Assert.NotNull(first);
        Assert.Equal(harness.Shell.Conversations[1], harness.Shell.SelectedConversation);
        Assert.Equal(harness.Shell.Conversations[1].Title, harness.Shell.Chat.Heading);
        Assert.IsType<ChatView>(harness.CurrentView);
    }

    [AvaloniaFact]
    public void Ctrl_1_returns_to_the_chat_view()
    {
        var harness = ShellHarness.Open();
        harness.Press(Key.D3, PhysicalKey.Digit3, RawInputModifiers.Control, "3");

        harness.Press(Key.D1, PhysicalKey.Digit1, RawInputModifiers.Control, "1");

        Assert.Equal(ShellRoute.Chat, harness.Shell.Route);
        Assert.IsType<ChatView>(harness.CurrentView);
    }

    [AvaloniaFact]
    public void New_chat_by_keyboard_adds_and_selects_a_conversation()
    {
        var harness = ShellHarness.Open();
        harness.Press(Key.D2, PhysicalKey.Digit2, RawInputModifiers.Control, "2");
        var before = harness.Shell.Conversations.Count;

        harness.Press(Key.N, PhysicalKey.N, RawInputModifiers.Control, "n");

        Assert.Equal(before + 1, harness.Shell.Conversations.Count);
        Assert.Same(harness.Shell.Conversations[0], harness.Shell.SelectedConversation);
        Assert.Equal("New chat", harness.Shell.Chat.Heading);
        Assert.IsType<ChatView>(harness.CurrentView);
    }

    [AvaloniaFact]
    public void Pages_keep_their_instances_across_navigation()
    {
        var harness = ShellHarness.Open();
        var tasks = harness.Shell.Page(ShellRoute.Tasks);

        harness.Shell.Navigate(ShellRoute.Tasks);
        harness.Shell.Navigate(ShellRoute.Chat);
        harness.Shell.Navigate(ShellRoute.Tasks);

        Assert.Same(tasks, harness.Shell.CurrentPage);
        Assert.Single(new[] { harness.Shell.ChatNav, harness.Shell.TasksNav, harness.Shell.SkillsNav, harness.Shell.ContextNav, harness.Shell.SettingsNav }, n => n.IsActive);
        Assert.True(harness.Shell.TasksNav.IsActive);
    }

    [AvaloniaFact]
    public void Every_interactive_shell_control_has_an_accessible_name()
    {
        var harness = ShellHarness.Open();
        harness.Shell.Inspector.IsOpen = true;
        ShellHarness.Pump();

        var unnamed = harness.Window.GetVisualDescendantsOfType<Avalonia.Controls.Primitives.TemplatedControl>()
            .Where(c => c is Avalonia.Controls.Button or Avalonia.Controls.Primitives.ToggleButton or Avalonia.Controls.TextBox or Avalonia.Controls.ComboBox or Avalonia.Controls.ListBox)
            .Where(c => c.IsEffectivelyVisible && string.IsNullOrEmpty(Avalonia.Automation.AutomationProperties.GetName(c)))
            .Select(c => c.GetType().Name + " " + c.Name)
            .ToList();

        Assert.Empty(unnamed);
    }
}

internal static class VisualQueries
{
    public static IEnumerable<T> GetVisualDescendantsOfType<T>(this Avalonia.Visual root) =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root).OfType<T>();
}
