---
vault-doctor: skip
---

# Design Guidelines

UI, theme, and UX conventions for the WPF surface. If you're building a new window, tab, or dialog, start here.

## Windows in the app

| Window | Location | Purpose |
|---|---|---|
| `TrayIconSetup` | `UI/TrayIconSetup.cs` | H.NotifyIcon configuration, right-click menu, left-click → Dashboard |
| `DashboardWindow` | `UI/DashboardWindow.xaml` | Main activity hub: Notifications, Wishlist, Downloads, Search, Upcoming, PreDB, Player, Spread, Browse, World Monitor, Discord, Streems, IRC |
| `SettingsWindow` | `UI/SettingsWindow.xaml` | Modal settings (Servers, Performance, Downloads, Notifications, Spread, Diagnostics) |
| `ServerEditDialog` | `UI/ServerEditDialog.xaml` | Modal per-server config (Basic, Proxy, TLS, Cache, Pool, Notifications, Speed, Search, IRC, Spread) |
| `WizardWindow` | `UI/WizardWindow.xaml.cs` | 5-step first-run wizard (Welcome → Connection → TLS → Mount → Confirm) |
| `ExtractorWindow` | `UI/ExtractorWindow.xaml` | Standalone archive extractor with watch folders and folder cleanup |
| `GlftpdInstallerWindow` | `UI/GlftpdInstallerWindow.xaml` | SSH remote glftpd installer |
| `MetadataSearchDialog` | `UI/MetadataSearchDialog.xaml` | Modal OMDB / TVMaze search for adding wishlist items |
| `CleanupWindow` | `UI/CleanupWindow.xaml` | Orphaned archive cleanup assistant |

The tray icon is the only always-present element. All other windows are launched from it or from the Dashboard.

## Themes

Three themes ship: `UI/Themes/LightTheme.xaml` (the default), `DarkTheme.xaml` and `CyberpunkTheme.xaml`. `ThemeManager.ApplyTheme("Light" | "Dark" | "Cyberpunk" | "System")` swaps the merged dictionary at runtime; an empty or unknown name falls back to Light. `System` reads `HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize\AppsUseLightTheme` and maps to Dark or Light.

Light and Dark are **palettes only**: they supply brushes, fonts and corner radii, and every control style comes from `App.xaml`. Cyberpunk also replaces control templates. A render test asserts that Light leaves the `App.xaml` styles untouched, so a change to how Light *looks* belongs in `App.xaml` (and then applies to Dark too), not in `LightTheme.xaml`.

Every themed value is a `DynamicResource`. **This is non-negotiable** — `StaticResource` would resolve at load time and the runtime theme swap wouldn't propagate:

```xml
<Border Background="{DynamicResource SurfaceBrush}"
        BorderBrush="{DynamicResource BorderBrush}">
```

### Palette

All three theme files define the same keys. A key defined in only one is a missing resource the moment the user switches themes; `StreamMatrixRenderTests` checks the list.

| Brush | Dark | Light | Use |
|---|---|---|---|
| `BackgroundBrush` | `#111111` | `#F3F4F7` | Main window background |
| `SurfaceBrush` | `#1C1C1C` | `#FFFFFF` | Cards, panels, dialog surfaces |
| `SurfaceLightBrush` | `#282828` | `#EEF0F4` | Hover, meter tracks |
| `Background1Brush` | `#171717` | `#F8F9FB` | Panel headers, grid headers, alternating rows |
| `BorderBrush` / `LineBrush` | `#414141` | `#D5D9E0` / `#E3E6EB` | Input edges / panel hairlines |
| `ForegroundBrush` | `#E8E8E8` | `#16181D` | Primary text |
| `ForegroundDimBrush` | `#A3A3A3` | `#596070` | Secondary text |
| `AccentBrush` | `#E53935` | `#D32F2F` | Brand red: primary action, selection, navigation marker |
| `AccentDimBrush` | `#4E1A1A` | `#FCE1E2` | Selected-row background |
| `LiveBrush` | `#64B5F6` | `#1565D8` | Work in flight: transfers, races, live rates and meters |
| `GoodBrush` / `WarnBrush` / `BadBrush` | | | Done / queued or paused / failed |

**Colour carries one meaning each.** Red is the brand and selection colour and the failure colour; it is never used for "busy". Anything in flight uses `LiveBrush`, so a downloading row cannot be mistaken for a failed one.

## Controls and styles

`App.xaml` is the global style sheet: implicit styles for the WPF primitives the app uses, the named `PrimaryButton` / `SecondaryButton` family, the sidebar tab styles, panels (`HudPanelStyle` + `HudPanelHeaderStyle`), stat cards and tags.

**Use the existing styles.** If your new button doesn't feel right with `PrimaryButton`, the answer is usually `SecondaryButton`, not a new style. If you genuinely need a third shape, add it to `App.xaml` so it's available app-wide.

Corners come from resources so Cyberpunk can stay square: `InputCornerRadius` (inputs, rows, toolbars), `TagCornerRadius` (chips), `LampCornerRadius` (indicator lamps). Don't hard-code `CornerRadius="0"`.

### Indicator lamps

`ui:IndicatorLamp` (`UI/IndicatorLamp.cs`) is the status light used in the status strip, stat cards, server rows and race cards. Set `State` (`Off`, `Ok`, `Live`, `Warn`, `Bad`); give it content to label it.

```xml
<ui:IndicatorLamp Content="DOWNLOADS"
                  State="{Binding ActiveDownloadCount, Converter={StaticResource Lamp}, ConverterParameter=Live}"/>
```

`LampStateConverter` maps existing values onto states — a count (`ConverterParameter` names the lit state), `servers` (multi-binding: connected, configured), `irc`, `problems`, `sitetag`, `status`. The mappings are plain functions in `LampStates` with unit tests; add a mapping there rather than a new converter. A lamp never carries meaning by hue alone: it sets its own automation help text, and should sit next to a label, a tooltip or the value it describes.

### Motion

- `Live` and `Warn` lamps breathe; a progress bar with `ui:Fx.IsLive="True"` gets a moving highlight; indeterminate bars pulse.
- Buttons, sidebar items and tabs fade or slide their hover and selection states in (≈100–200 ms).
- Switching dashboard tabs fades the new screen in (`Fx.FadeIn`).

Continuous animations are capped at 30 fps and are gated on `Fx.MotionEnabled`, which follows the Windows "animation effects" setting — use `Fx.IsLive` or an `IndicatorLamp` rather than starting a `RepeatBehavior="Forever"` storyboard directly, so that setting keeps being honoured. Don't put a `DropShadowEffect` on a panel that contains text: it rasterises the whole subtree and the text loses ClearType. The lamp halo is a masked shape for that reason.

## Commands (MVVM)

Commands use `RelayCommand` / `RelayCommand<T>` defined in `UI/TrayViewModel.cs`. Example:

```csharp
public ICommand DownloadCommand => new RelayCommand<DownloadItem>(item =>
{
    _downloads.Enqueue(item);
});
```

Parameterless commands use `RelayCommand(Action)` or `RelayCommand(Func<Task>)`. `CanExecute` is wired up via `CommandManager.RequerySuggested` so it refreshes automatically on focus/selection changes.

Do **not**:
- Create a new ICommand implementation
- Call back into a view from a view model (use events, or bind a property the view can observe)
- Hold a `Window` reference in a view model (inject a callback instead, the way `SpreadViewModel.SetOpenSettingsAction` does)

## Tabs and lazy init

`DashboardWindow` has 12+ tabs. Some of them are expensive to initialize — the Player tab spins up LibVLC, the Spread tab starts a 2-second refresh timer, the WebView2 tabs go through serialized initialization. **Do not instantiate tab content in the constructor.** Follow the pattern:

```csharp
private void TabControl_SelectionChanged(object? sender, SelectionChangedEventArgs e)
{
    if (TabControl.SelectedItem == PlayerTab && !_playerInitialized)
    {
        InitializePlayer();
        _playerInitialized = true;
    }
}
```

The Spread tab goes further and uses `Activate()` / `Deactivate()` to start and stop its 2-second refresh timer when the tab becomes visible / hidden. Match that pattern for anything with a periodic background task.

## WebView2 tabs

`UI/WebViewHost.cs` is a `ContentControl` wrapper around `WebView2` with several guarantees:

- **Serialized initialization.** A static `SemaphoreSlim` ensures `EnsureCoreWebView2Async` is never called concurrently. Nested `WebViewHost` instances queue up. Do not bypass this — WebView2 deadlocks if two instances initialize at the same time
- **User data dir** pinned to `%AppData%\GlDrive\WebView2`
- **DPI counter-scaling.** WPF + WebView2 double-scale on high-DPI displays; `WebViewHost` reads `CompositionTarget.TransformToDevice` and sets `ZoomFactor = 1 / dpiScale`
- **Security posture.** DevTools off, context menus off, status bar off, browser message channels off
- **Fallback UI** when the WebView2 runtime isn't installed: instructional text + "Copy to Clipboard" + "Run Installer"
- **`allowCrossOrigin` parameter.** Default is off. OAuth flows (Discord, Streems) need to pass `true`

Add new embedded-web tabs by instantiating `WebViewHost` and calling `InitializeAsync(url, allowCrossOrigin)`. Don't drop raw `WebView2` controls into XAML.

## Drag and drop

The Dashboard supports drag-and-drop from Notifications and Search grids onto the Downloads grid. The pattern:

- Drag source records the mouse-down point, starts a `DoDragDrop` only when the threshold is exceeded (`SystemParameters.MinimumHorizontalDragDistance`)
- `DashboardDragItem` is the data carried on the clipboard (union of `NotificationItemVm` and `SearchResultVm`)
- The drop target's `PreviewDragOver` sets `DragDropEffects.Copy` if the data format matches
- The drop handler dispatches to the corresponding command (`DownloadNotificationCommand` or `DownloadSearchResultCommand`)

If you're adding a new drag source or target, mirror the existing code in `DashboardWindow.xaml.cs` rather than inventing a new data format.

## Notifications and toasts

The tray balloon notifications flow from several places:

- `TrayViewModel.ShowNotification(title, message)` → invokes `ShowNotificationRequested` → `TrayIconSetup` calls `taskbarIcon.ShowNotification(...)`
- Download completion, IRC connect/disconnect, race complete, update available, BNC rate limit detected, and new release detection all funnel through this same path
- Sound: if `config.Downloads.PlaySoundOnComplete` is true, `SystemSounds.Asterisk.Play()` is invoked from `TrayViewModel` on download completion. No custom sound files

Write-rate-wise, `TrayViewModel` throttles status text updates to 1 Hz so a flood of download progress events doesn't beat up the UI thread.

## Keyboard conventions

- **Dashboard Downloads tab:** `Delete` = cancel, `R` = retry
- **Dashboard Notifications and Search tabs:** `Enter` = download
- **Dashboard IRC tab input:** `Tab` = nick-completion (cycles), `Enter` = send, `Ctrl+Enter` = newline
- **Dashboard Player tab:** `Space` = play/pause, `F`/`F11` = fullscreen, `Esc` = exit fullscreen, arrow keys = seek/volume

These are enforced in `DashboardWindow.xaml.cs` via `PreviewKeyDown` handlers. Add new shortcuts there, not in the view models.

## First-run wizard

`WizardWindow` is built entirely in C# (no XAML) because it runs before theme resources are loaded in certain code paths. Five steps, each with its own panel: Welcome, Connection, TLS, Mount, Confirm. The `DemoMode` flag skips TLS testing so `--screenshots` can render the wizard without a real server.

When extending the wizard, keep the no-XAML constraint in mind — use `StackPanel`s built in code-behind and match the existing brush references (`Application.Current.Resources["SurfaceBrush"]`, etc.).

## Custom icon

The tray icon is rendered on the fly by `CyberpunkIconGenerator.Generate(MountState)`. Cyan when connected, yellow when connecting, orange when reconnecting, red when errored, gray when unmounted. It's a 256×256 PNG drawn with `System.Drawing` — if you change the look, keep it square, keep it alpha-transparent, and keep the color semantics because users read them.

## Copy rules

- **Terse.** The app is dense; don't pad UI labels with explanation
- **Use scene/site terminology.** Users know what "pre", "nuke", "race", "SFV", "FXP", "BNC", "SITE INVITE" mean. Don't soften it
- **Log messages are the verbose surface.** The Settings → Diagnostics log level toggle exists specifically so users can turn the firehose on and off
- **Error toasts are short and actionable.** "BNC rate limit detected on X" is better than "The server at X returned status 421, which may indicate a temporary rate limit. Please wait before reconnecting."

## See also

- [system-architecture.md](system-architecture.md) — where each view model hooks into the runtime
- [code-standards.md](code-standards.md) — MVVM and locking conventions
- [codebase-summary.md](codebase-summary.md) — UI file inventory
