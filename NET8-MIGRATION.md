# .NET 8 migration (item 91)

Tide moved from `net6.0-windows` to `net8.0-windows`. The publish stays
framework-dependent single-file, so **users now need the .NET 8 Desktop
Runtime** (x64) instead of the .NET 6 one. Nothing else about the
install layout changes.

## What changed

- `Seastrap/Seastrap.csproj`: TFM `net8.0-windows`,
  `System.Security.Cryptography.ProtectedData` 6.0.0 -> 8.0.0,
  satellite languages `ja;ko`.
- `wpfui/src/Wpf.Ui/Wpf.Ui.csproj` (vendored WPF-UI): TFM
  `net8.0-windows`; `wpfui/src/Packages.props`:
  `System.Drawing.Common` 6.0.0 -> 8.0.0. `LangVersion` stays 10.0.
- `global.json`: SDK 6.0.428 -> 8.0.100 with `rollForward: latestFeature`
  (setup-dotnet installs the latest 8.0 feature band; an exact pin
  would fail on the runner).
- `.github/workflows/ci-debug.yml` / `ci-release.yml`: setup-dotnet
  `6.0.x` -> `8.0.x`, publish/artifact paths `net6.0-windows` ->
  `net8.0-windows`. **Workflow files cannot be pushed through the API;
  they must go through the browser upload like other workflow changes.**
- `Seastrap/Properties/PublishProfiles/Publish-x64.pubxml`: net8 paths.

## Package compatibility (static check, no local build)

| Package | Version | Expected on net8.0-windows |
|---|---|---|
| AvalonEdit | 6.3.0.90 | net6.0-windows lib, consumable from net8 |
| CommunityToolkit.Mvvm | 8.4.2 | net8.0 target available |
| DiscordRichPresence | 1.2.1.24 | netstandard2.0 |
| Markdig | 1.1.3 | netstandard2.0 / net8 |
| Microsoft.Windows.CsWin32 | 0.3.183 | source generator; **main risk** — old generator on the net8 SDK, watch first build |
| securifybv.ShellLink | 0.1.0 | netstandard |
| SharpZipLib | 1.4.2 | netstandard2.0 / net6 |
| SimpleFeedReader | 2.0.4 | netstandard |
| ProtectedData | 8.0.0 | bumped with the TFM |
| XamlAnimatedGif | 2.3.0 | net6.0-windows lib, consumable from net8 |
| System.Drawing.Common (wpfui) | 8.0.0 | bumped with the TFM |
| Microsoft.SourceLink.GitHub (wpfui) | 1.1.1 | build-only; old, watch first build |

No removed-API usage was found by grep (BinaryFormatter, remoting,
Thread.Abort, WebRequest.Create, ServicePointManager). WPF/WinForms
APIs used are unchanged in .NET 8. Behaviour changes to watch on the
first real run: single-file extraction, CsWin32-generated P/Invokes,
and XamlAnimatedGif/AvalonEdit rendering (net6 libs on the net8
runtime are supported, but they are the least-tested combination).

## Rollback

Revert, in any order: both TFMs to `net6.0-windows`, `global.json` to
6.0.428, workflow SDK pins/paths to 6.0.x/net6.0-windows,
ProtectedData and System.Drawing.Common to 6.0.0, publish profile
paths to net6.0-windows. No source code in this batch requires .NET 8
APIs, so rollback is build-config only.
