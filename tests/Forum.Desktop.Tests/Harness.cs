using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forum.Desktop.Shell;
using Forum.Desktop.Startup;

[assembly: AvaloniaTestApplication(typeof(Forum.Desktop.Tests.TestAppBuilder))]

namespace Forum.Desktop.Tests;

/// <summary>Headless Avalonia with the Skia renderer, so frames are really composed and can be captured.</summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>Opens the composed shell headlessly and drives it with keyboard input.</summary>
internal sealed class ShellHarness
{
    private ShellHarness(ShellComposition composition, StartupTimeline timeline)
    {
        Composition = composition;
        Timeline = timeline;
    }

    public ShellComposition Composition { get; }

    public StartupTimeline Timeline { get; }

    public MainWindow Window => Composition.Window;

    public ShellViewModel Shell => Composition.Shell;

    public static ShellHarness Open(IConversationCatalog? catalog = null, IEnumerable<IDeferredInitializer>? deferred = null)
    {
        var timeline = new StartupTimeline(TimeProvider.System, TimeSpan.Zero);
        var composition = ShellComposition.Create(timeline, catalog ?? FakeConversationCatalog.WithSyntheticChats(), deferred);
        var harness = new ShellHarness(composition, timeline);
        composition.Window.Show();
        Pump();
        return harness;
    }

    /// <summary>Runs render ticks and dispatcher jobs so that frames, layout and posted work complete.</summary>
    public static void Pump(int frames = 3)
    {
        for (var i = 0; i < frames; i++)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
    }

    public void Press(Key key, PhysicalKey physical, RawInputModifiers modifiers = RawInputModifiers.None, string? text = null)
    {
        Window.KeyPress(key, modifiers, physical, text);
        Window.KeyRelease(key, modifiers, physical, text);
        Pump(1);
    }

    public void Tab(bool backwards = false) =>
        Press(Key.Tab, PhysicalKey.Tab, backwards ? RawInputModifiers.Shift : RawInputModifiers.None);

    public IInputElement? Focused => Window.FocusManager?.GetFocusedElement();

    /// <summary>The automation id of the focused element, or of its nearest ancestor that has one.</summary>
    public string? FocusedId
    {
        get
        {
            for (var visual = Focused as Visual; visual is not null; visual = visual.GetVisualParent())
            {
                if (visual is Control control && AutomationProperties.GetAutomationId(control) is { Length: > 0 } id)
                {
                    return id;
                }
            }

            return null;
        }
    }

    /// <summary>Presses Tab until the element with <paramref name="automationId"/> has focus. Fails after a full cycle.</summary>
    public void TabTo(string automationId)
    {
        for (var i = 0; i < 64; i++)
        {
            if (FocusedId == automationId)
            {
                return;
            }

            Tab();
        }

        Assert.Fail($"Tab traversal never reached '{automationId}'.");
    }

    /// <summary>Distinct automation ids reached by pressing Tab from the current focus, in order, for one full cycle.</summary>
    public IReadOnlyList<string> TabCycle()
    {
        var seen = new List<string>();
        for (var i = 0; i < 64; i++)
        {
            Tab();
            var id = FocusedId ?? "(none)";
            if (seen.Count > 0 && id == seen[0])
            {
                break;
            }

            if (!seen.Contains(id))
            {
                seen.Add(id);
            }
        }

        return seen;
    }

    public T Find<T>(string name)
        where T : Control =>
        Window.FindControl<T>(name) ?? throw new InvalidOperationException($"No control named {name}.");

    /// <summary>The view currently presented in the content region.</summary>
    public Control? CurrentView =>
        Find<ContentControl>("ContentRegion").GetVisualDescendants().OfType<UserControl>().FirstOrDefault();

    /// <summary>Controls inside the window's visual tree that carry <paramref name="automationId"/>.</summary>
    public IEnumerable<Control> ByAutomationId(string automationId) =>
        Window.GetVisualDescendants().OfType<Control>().Where(c => AutomationProperties.GetAutomationId(c) == automationId);
}
