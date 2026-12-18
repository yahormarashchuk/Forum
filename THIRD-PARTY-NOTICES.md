# Third-party notices

The production projects build on the .NET 10 shared framework (MIT, with the runtime's own [third-party notices](https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT)). Forum has no installer yet; the "Distributed" column says what a build of the desktop app would carry.

| Component | Version | Used by | Distributed | License |
|---|---|---|---|---|
| xunit.v3 and its Microsoft.Testing.Platform dependencies | 3.2.2 | `tests/` only | No | Apache-2.0 / MIT |
| Avalonia, Avalonia.Desktop, Avalonia.Themes.Fluent (with Avalonia.Win32, Skia, HarfBuzz, X11, FreeDesktop, Native and Remote.Protocol) | 12.2.1 | Forum.Desktop | Yes | MIT |
| SkiaSharp and SkiaSharp.NativeAssets.* (native Skia) | 3.119.4 | Forum.Desktop, via Avalonia.Skia | Yes | MIT; native Skia BSD-3-Clause |
| HarfBuzzSharp and HarfBuzzSharp.NativeAssets.* (native HarfBuzz) | 8.3.1.3 | Forum.Desktop, via Avalonia.HarfBuzz | Yes | MIT; native HarfBuzz "Old MIT" |
| Avalonia.Angle.Windows.Natives (ANGLE) | 2.1.27548.20260419 | Forum.Desktop, via Avalonia.Win32 | Yes | BSD-3-Clause (ANGLE Project Authors) |
| MicroCom.Runtime | 0.11.7 | Forum.Desktop, via Avalonia | Yes | MIT |
| Tmds.DBus.Protocol | 0.94.1 | Forum.Desktop, via Avalonia.FreeDesktop (Linux only) | Yes | MIT |
| CommunityToolkit.Mvvm | 8.4.2 | Forum.Desktop | Yes | MIT |
| Avalonia.BuildServices | 12.0.0 | Restored with Avalonia; **all assets excluded** and its `AvaloniaStats` target replaced (`Directory.Build.targets`), so it neither runs nor ships | No | MIT |
| Avalonia.Headless, Avalonia.Headless.XUnit | 12.2.1 | `tests/Forum.Desktop.Tests` only | No | MIT |

Every change that adds a package updates this table, its pin in `Directory.Packages.props` and the committed `packages.lock.json` files. Native components (SQLite, Skia and others) record their exact binary version and notice here before they ship. Candidate versions and evidence are in [docs/TECHNOLOGY.md](docs/TECHNOLOGY.md).
