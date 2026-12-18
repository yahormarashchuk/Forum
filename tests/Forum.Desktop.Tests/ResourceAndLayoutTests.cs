using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;

namespace Forum.Desktop.Tests;

/// <summary>Centralized resources, view bounds from the translation matrix, and local-only assets.</summary>
public sealed partial class ResourceAndLayoutTests
{
    // docs/DESIGN.md translation matrix, in logical units at 100%.
    public static TheoryData<string, double> Geometry => new()
    {
        { "Forum.Size.ButtonHeight", 34 },
        { "Forum.Size.ButtonHeightCompact", 28 },
        { "Forum.Size.IconButton", 32 },
        { "Forum.Size.Icon", 14 },
        { "Forum.Space.IconGap", 7 },
        { "Forum.Space.ButtonGap", 8 },
        { "Forum.Size.TopBarHeight", 61 },
        { "Forum.Size.SidebarWidth", 188 },
        { "Forum.Size.InspectorWidth", 249 },
    };

    public static TheoryData<string> Brushes => new()
    {
        "Forum.Brush.Surface", "Forum.Brush.SurfaceSidebar", "Forum.Brush.SurfaceRaised", "Forum.Brush.SurfaceHover",
        "Forum.Brush.SurfaceSelected", "Forum.Brush.Border", "Forum.Brush.Foreground", "Forum.Brush.ForegroundMuted",
        "Forum.Brush.Focus", "Forum.Brush.Error",
    };

    [AvaloniaTheory]
    [MemberData(nameof(Geometry))]
    public void Geometry_tokens_match_the_translation_matrix(string key, double expected)
    {
        Assert.True(Application.Current!.TryGetResource(key, ThemeVariant.Default, out var value), key);
        Assert.Equal(expected, Assert.IsType<double>(value));
    }

    [AvaloniaFact]
    public void Corner_radius_token_matches_the_translation_matrix()
    {
        Assert.True(Application.Current!.TryGetResource("Forum.Radius.Control", ThemeVariant.Default, out var value));
        Assert.Equal(new CornerRadius(8), value);
    }

    [AvaloniaTheory]
    [MemberData(nameof(Brushes))]
    public void Every_semantic_brush_exists_in_light_and_dark(string key)
    {
        Assert.True(Application.Current!.TryGetResource(key, ThemeVariant.Light, out var light), key + " light");
        Assert.True(Application.Current!.TryGetResource(key, ThemeVariant.Dark, out var dark), key + " dark");
        Assert.IsAssignableFrom<ISolidColorBrush>(light);
        Assert.IsAssignableFrom<ISolidColorBrush>(dark);
    }

    [AvaloniaFact]
    public void Shell_regions_take_their_sizes_from_the_tokens()
    {
        var harness = ShellHarness.Open();
        harness.Shell.Inspector.IsOpen = true;
        ShellHarness.Pump();

        Assert.Equal(188, harness.Find<Border>("Sidebar").Bounds.Width);
        Assert.Equal(61, harness.Find<Border>("TopBar").Bounds.Height);
        Assert.Equal(249, harness.Find<Border>("InspectorPanel").Bounds.Width);
        Assert.Equal(34, harness.Find<Button>("NewChatButton").Bounds.Height);

        var content = harness.Find<ContentControl>("ContentRegion").Bounds;
        Assert.Equal(harness.Window.ClientSize.Width - 188 - 249, content.Width, 3);
    }

    [AvaloniaFact]
    public void Closing_the_inspector_returns_its_width_to_the_content_region()
    {
        var harness = ShellHarness.Open();

        Assert.Equal(harness.Window.ClientSize.Width - 188, harness.Find<ContentControl>("ContentRegion").Bounds.Width, 3);
    }

    [Fact]
    public void Views_use_no_literal_colors_or_sizes_outside_the_token_dictionary()
    {
        var offenders = new List<string>();
        foreach (var file in DesktopXaml().Where(f => !f.EndsWith("Tokens.axaml", StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);
            foreach (Match match in LiteralStyleValue().Matches(text))
            {
                offenders.Add($"{Path.GetFileName(file)}: {match.Value}");
            }
        }

        Assert.Empty(offenders);
    }

    [Fact]
    public void Desktop_xaml_references_only_local_assets()
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "https://github.com/avaloniaui",
            "http://schemas.microsoft.com/winfx/2006/xaml",
        };
        var offenders = new List<string>();
        foreach (var file in DesktopXaml())
        {
            foreach (Match match in UriLiteral().Matches(File.ReadAllText(file)))
            {
                var uri = match.Groups["uri"].Value;
                if (!allowed.Contains(uri) && !uri.StartsWith("avares://Forum.Desktop/", StringComparison.Ordinal))
                {
                    offenders.Add($"{Path.GetFileName(file)}: {uri}");
                }
            }
        }

        Assert.Empty(offenders);
    }

    private static List<string> DesktopXaml()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Forum.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var desktop = Path.Combine(directory.FullName, "src", "Forum.Desktop");
        var files = Directory.EnumerateFiles(desktop, "*.axaml", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(s => s is "bin" or "obj"))
            .ToList();
        Assert.NotEmpty(files);
        return files;
    }

    // Color literals (#RGB…) and numeric Width/Height/Margin/Padding/FontSize/Spacing/CornerRadius attributes.
    [GeneratedRegex("""(?:"#[0-9A-Fa-f]{3,8}"|\b(?:Width|Height|MinWidth|MinHeight|MaxWidth|MaxHeight|Margin|Padding|FontSize|Spacing|CornerRadius|BorderThickness)="[0-9][0-9.,\s]*")""")]
    private static partial Regex LiteralStyleValue();

    [GeneratedRegex("""(?<uri>[a-z][a-z0-9+.-]*://[^"\s]*)""", RegexOptions.IgnoreCase)]
    private static partial Regex UriLiteral();
}
