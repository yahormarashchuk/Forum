using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Forum.Desktop.Shell;

namespace Forum.Desktop.Tests;

/// <summary>
/// Skia-rendered headless frames of fixed shell states. They prove the shell composes and renders; they are
/// not visual acceptance, which needs the Forma v0.2 reference and physical Windows captures. Set
/// FORUM_CAPTURE_DIR to keep the PNGs (used for the qualification evidence).
/// </summary>
public sealed class CaptureTests
{
    public static TheoryData<string> States => ["chat", "chat-inspector", "tasks", "skills", "context", "settings"];

    [AvaloniaTheory]
    [MemberData(nameof(States))]
    public void Shell_state_renders_a_full_frame(string state)
    {
        var harness = ShellHarness.Open();
        switch (state)
        {
            case "chat-inspector":
                harness.Shell.Inspector.IsOpen = true;
                break;
            case "chat":
                break;
            default:
                harness.Shell.Navigate(Enum.Parse<ShellRoute>(state, ignoreCase: true));
                break;
        }

        ShellHarness.Pump();
        using var frame = harness.Window.CaptureRenderedFrame();

        Assert.NotNull(frame);
        Assert.Equal((int)harness.Window.ClientSize.Width, frame.PixelSize.Width);
        Assert.Equal((int)harness.Window.ClientSize.Height, frame.PixelSize.Height);
        if (Environment.GetEnvironmentVariable("FORUM_CAPTURE_DIR") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            frame.Save(Path.Combine(directory, $"shell-{state}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        }
    }
}
