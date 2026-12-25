# Architecture — the part that spans files

Loaded on demand from [`AGENTS.md`](../AGENTS.md). The rules an agent must not break stay in
AGENTS.md's gotcha index; this file carries the unwinding behind them, plus the startup,
packaging and layout facts that would otherwise sit in the map. When this file and the code
disagree, the code wins — fix this file.

## One process: UI + sampling + N overlay threads

- **SamplingController** — a dedicated STA thread owns the only `SystemSampler` and the latest
  snapshot. It never belongs to an overlay HWND, so display changes and Explorer restarts do not
  re-register SRUM or reset sampling history. It is retired only after a sampling failure or on exit.
- **TaskbarOverlayManager** — reconciles the selected displays into one `TaskbarWindow` + STA
  thread + native HWND per target. `TaskbarDisplayCatalog` maps stable monitor interface IDs to
  the current `Shell_TrayWnd` / `Shell_SecondaryTrayWnd`; display events plus a low-frequency rescan
  cover hotplug, primary changes and shell changes. A selected secondary never silently falls back
  to primary; only an entirely unusable selection gets the temporary primary fallback.
- **Taskbar overlay** — each target has a native Win32 window rendered with DirectN and embedded
  into ITS taskbar via `SetParent`. `Start(target)` re-resolves the display's current taskbar on
  every rebuild. 3 visual groups → **5 hit slots** (0=CPU 1=内存 2=磁盘 3=GPU 4=网络); `WndProc`
  does the 2D hit-test (left-click toggles a popup, right-click the menu). Slot geometry is
  DYNAMIC (`ComputeLayout` from the sampling mask + `ItemOrder`): the visible metrics pack into
  the two-row grid in the user's order (设置 → 外观 → 项目顺序; the default remains CPU/内存/磁盘/GPU/网络).
  A hidden metric leaves no hole (空缺补齐; an odd count's last row may stay empty). 网络 and
  任务栏显示 两者's GPU usage+temperature are each ONE two-row block; a horizontal block starts
  at a cell's top, so an alignment hole may precede it, and a vertical column break never splits it.
  Empty groups free their width and the window shrinks (`ResizeForLayout`; slot IDs stay stable).
  Both forms, every orientation, hit-testing and popup anchors consume this same geometry.
  **Two taskbar families**, detected per
  `Start()` run (TrafficMonitor's `CheckWindows11Taskbar`: Win11 version AND the XAML
  `DesktopWindowContentBridge` child — anything else, Windows 10 or an ExplorerPatcher-restored
  classic taskbar on Win11, is "classical"):
  - **Win11**: parent = `Shell_TrayWnd`; placement left of the tray (default) or the left side —
    far-left corner / snapped left of Start, honored only while the taskbar is centre-aligned
    (comments at `CalcPosition`), TrafficMonitor's Win11 path including the 160px Widgets reserve.
  - **Classical (Win10)**: parent = `ReBarWindow32` (`WorkerW` fallback); no free anchor — the
    `MSTaskSwWClass` band is SHRUNK/SHIFTED to carve out the slot (`ClassicalReposition`),
    re-checked on a 100ms timer, and RESTORED on exit (`RestoreMinWindow`; invariants: gotchas
    §1). 靠左显示 picks the band's Start-side end vs tray-side end; `overlaySnapToStart` is
    Win11-only (the settings page hides it there).
  - **Orientation is orthogonal to the family**: a **side-docked (vertical) taskbar** — the
    classical one since Win10, and on Win11 26H2 the native 设置 → 任务栏位置 左侧/右侧 — transposes
    EITHER family's overlay into a COLUMN GRID (`ComputeVerticalLayout` / `DrawVertical` /
    `HitTestSlot`); the probe is the taskbar rect's aspect, never `classical` (getting that wrong
    is the "覆盖层盖满整条任务栏、任务栏点不动" incident — gotchas §44). The bar's THICKNESS picks the
    form: one ~48-DIP column below `STRIP_TWO_LINE_MIN_W` becomes padded label-over-value blocks
    (44 DIP per row; the padding is what keeps a label with its own value — gotchas §44), a
    70–139-DIP bar keeps one one-line column, and 26H2's WIDENED vertical bar (320px @200% =
    160 DIP) flows the packed rows into two or more 70/84-DIP columns (the row flow is
    `ComputeVerticalLayout`; arithmetic, rounding and the 2026-10-17 incident: gotchas §44).
    紧凑模式 (设置 → 外观, `CompactLayout`) tightens every form's pitch from the horizontal
    cells to these row heights — one `compact` argument threaded through every
    `ComputeLayout`/`ComputeTargetSize` call, values and their text-fit floors documented at
    the constants block in `TaskbarWindow` (plumbing: settings-plumbing §10). The
    Win11 family anchors along the taskbar's axis (`CalcPositionVertical`: tray end by default,
    the top corner / above Start when 靠左显示) since it has no band to shrink. `DetailWindow`
    anchors its popup to the taskbar's screen edge (`GetTaskbarEdge`), and an orientation flip
    re-docks live at runtime (`ReconfigureOrientation`).
  - Lifetime: `Start()` waits for the target taskbar (cancellable). ANY return makes the manager's
    per-target loop re-resolve and re-enter after 2s; deselected/superseded entries cannot revive
    themselves (gotchas §2). Exit stops and joins every overlay before stopping the sampler.
  - **悬浮模式 (设置 → 外观)**: ONE window class instance, layout, drawing and shared snapshot,
    but NOT reparented — a top-level, draggable, topmost-by-default desktop widget whose body is
    its OWN drawn card (the detail popup's tint, no blur: the accent material could only be
    shaped by the DWM frame that carries the drop shadow), and the taskbar keeps no copy. The
    form is creation-time state, so flipping the switch rebuilds the window (fast restart);
    `GetTaskbarEdge` gives the detached widget its own popup side. Derivation, probe measurements
    and the six verification-found rules: gotchas §36; the shell's mechanism (frame off + rounded
    window region) lives at `WindowBackdropInterop`.
- **WPF UI thread** — on-demand `DetailWindow`s (one transient + any pinned), the right-click
  `ContextMenu`, and `SettingsWindow` (at most one, re-activated). Startup **pre-warms the WPF
  stack** with one throwaway `DetailWindow.Prewarm()` — the overlay is native, so the first popup
  would otherwise eat the whole cold-start tax (rationale in App.xaml.cs). The right-click menu
  host stays **lazily created** at first right-click — creating it at startup regressed the menu.

## Cross-thread contract

`App` owns the controller and manager; UI callbacks hop through `Dispatcher.BeginInvoke`:

- Overlay→UI: `Action<TaskbarWindow,int> ToggleCallback` (the CLICKED source + slot),
  `RightClickRequested`, floating position/drag callbacks, and `AnchorRemoved`. The source is
  captured per entry; stale entries are ignored.
- Sampling→overlays/UI: controller publishes one `SnapshotChanged`. The manager calls
  `PublishSnapshot` for every overlay (each applies it on its own HWND thread over
  `WM_APP_SNAPSHOT`), while App refreshes the detail/settings views exactly once.
- UI→manager: visual/layout settings are broadcast to every overlay; sampler settings go to the
  controller once. Floating settings go only to the single floating entry. Pin click masks are
  broadcast, while select/deselect and popup placement use the clicked source.
- Per-window native state remains in `RenderState` (`GWLP_USERDATA`). Guarded foreign-window
  calls have per-calling-thread channels; CrashTrace steps/message rings are also per native
  thread. `SetParent` remains inline on the owning overlay thread (gotchas §43).

## Single source of truth (push, not poll)

`SamplingController` owns the **only** `SystemSampler` (1s default, configurable 0.5/1/2s).
`SystemSnapshot` is published by reference with `SampleIntervalMs` stamped on it; detail windows
read the controller, never run their own sampling timer. A metric switched off skips its samplers,
hides every overlay's corresponding slot and primes baselines when re-enabled. Initial overlays
render a safe empty snapshot if the first sample has not arrived; they never sample on their own.

Sampling and every overlay have independent `LastTickTickCount` heartbeats. App's watchdog checks
each expected thread, excluding cancelled entries and those legitimately waiting for a taskbar.
`SystemSampler.Timed` still names slow sampler steps; `CrashTrace` and native stacks identify the
specific stalled thread. SRUM unregistration belongs to sampler retirement, never HWND teardown.

## DetailWindow = shell + per-metric view

Each window gets a `SamplingController` for data/Wi-Fi and an optional `TaskbarWindow` anchor for
placement and selection. Prewarm has no anchor. Removing a display closes its transient flyout;
a pinned window remains live on controller data but detaches the dead anchor and disables pinning.

A borderless WinUI `Window` with `AcrylicSurface` (`DesktopAcrylicController`, `DesktopAcrylicKind.Base`; gotchas §53.3/§54/§76) hosting one Start Menu–style metric page (Cpu/Ram/Disk/Gpu/Net) built by `DetailKit`/`DetailPages*.cs` with rounded translucent section cards, a 44 DIP Start Menu footer bar (Pin / Task Manager / Settings / pinned Close), and a 1 px neutral rounded frame overlay. Parked and reused across opens (material detached while hidden, gotchas §20/§71/§72). Closes on focus loss. Placed **12 DIP next to the
taskbar's screen edge** (`PositionNearTaskbar`: above a bottom taskbar, below a top one, beside a
side-docked one, centred on the column via `ColumnCenter`/`ColumnCenterY`) with direction-aware slide motion — anchored off the
OVERLAY's rect, not the taskbar's, so the overlay's reserved-band bottom-alignment (`TaskbarBand`;
gotchas §2) automatically keeps the popup hugging the VISIBLE taskbar when a taskbar-height mod
inflates `Shell_TrayWnd`.

## Pinned-mode invariants

Implementation in `DetailWindowUi` / `DetailWindowHost` / `MediaFlyoutHost`, comments at the sites:

- The pin toggle lives permanently in the 44 DIP Start Menu footer bar (no cross-page re-parenting, §66; no extra 32 DIP top band growth). Pinning illuminates the pin button in accent, reveals the footer's ✕ button, and enables native caption-drag (`BeginDragMove`) from non-interactive header/footer areas; unpinning returns the window to its taskbar-anchored position.
- While pinned, that column is **press-disabled on every overlay** (re-enabled on unpin AND close)
  and deselected on the anchor; unpin re-selects it. `Window_Closing` requests a column-aware
  deselect so a newer selection is never wiped. There is still at most one pinned window per column
  globally, not one per display.

## Startup: elevation gate → single-instance guard → first-run guide

**The app always runs elevated, self-managed** (manifest `asInvoker`): `App.RunElevationGate`
(src/App.xaml.cs) runs at the top of `OnStartup`, BEFORE the single-instance mutex — an exiting
unelevated launcher must never hold the mutex, or the elevated child takes itself for a second
instance. Unelevated + consented → `runas` self-relaunch; never asked → `ConsentDialog` (允许
persists `elevationConsent: true`); 不允许/UAC-cancel exits — the process never runs degraded
(SRUM per-process net needs admin). Consent persists to **`settings.yaml` in the exe directory**
(`AppSettings`, YamlDotNet — the single store for ALL settings; the file + `.tmp`/`.bad` siblings
are runtime artifacts). The manifest declares PerMonitorV2 and `App`'s static constructor
enables WPF's per-window DPI scaling before any window exists (the release ships no `.config`),
so `SettingsWindow` and every `DetailWindow` follow their own monitor.
Each native overlay STA also explicitly opts into PerMonitorV2 for its `TaskbarWindow.Start`
lifetime, keeping D2D text, monitor rects and physical-pixel coordinates correct on mixed-DPI
displays. Exercising the consent dialog needs an unelevated launch (`explorer.exe
"...FluentMonitor.exe"`); the UAC prompt lives on the secure desktop and cannot be automated.

**Single-instance:** a named `Global\` mutex right after the gate
(`Global\FluentMonitor.exe__<guid>`, un-owned, existence test only; `Global\` so the guard holds
across sessions — reachable only elevated, so `SeCreateGlobalPrivilege` is in hand). The matching
auto-reset event is created BEFORE the mutex, closing the startup race: any second process that can
see the mutex can signal the running instance without losing the notification. The second process
then exits; the first shows one `AlreadyRunningDialog` (repeat signals re-activate it) listing each
overlay's live display, placement and screen coordinates. Floating locations resolve their display
from the home point, so an edge-hidden widget is not attributed to its neighbour; hidden/rebuilding
states are labelled rather than guessed. A consented second launch still UAC-prompts first —
inherent to the design.

**First-run guide:** after the mutex/sentinel guard and BEFORE `StartTaskbar`,
`StartupGuideWindow` (iNKORE modern window + Mica) lets a new user choose 悬浮窗 or 任务栏窗口,
then the taskbar's 最左端 / 开始按钮旁 / 靠近系统托盘 anchor. The cards' diagrams are XAML
vector shapes and follow the app theme; 开始按钮旁 is disabled when `SupportsSnapToStart` finds
no compatible Win11 taskbar. Completing writes the existing `floatingMode` / `overlayOnLeft` /
`overlaySnapToStart` keys before the first overlay is created; skipping keeps the defaults, and
both paths write `startupGuideCompleted: true`. `AppSettings.IsNewInstall` is runtime-only and
true when no/empty settings file existed at load. A fresh unelevated consent writes
`startupGuideCompleted: false` so the elevated relaunch still shows the guide; an existing
(legacy) config with no such key never gets a surprise guide after an upgrade.

**The sentinel** is the default way to stop a running instance: this agent shell may be unelevated
while the app is elevated, and then `taskkill` fails with Access denied (UIPI) — file I/O is not
gated that way, which is exactly why the hook exists (mechanism: `ConsumeShutdownSentinel`,
TaskbarWindow.cs). Relaunching from an **unelevated** shell pops a UAC prompt on the secure
desktop — that one step is the user's; an elevated shell inherits elevation and skips it.

## Packages & the single-exe build

`iNKORE.UI.WPF` + `iNKORE.UI.WPF.Modern` (control theming, merged in App.xaml), `DirectN` (overlay
rendering), `FluentWpfCore` (popup acrylic + `SmoothScrollViewer`), `YamlDotNet`, framework
`System.Drawing` (icon fallback only). Build-only: `Fody` + `Costura.Fody` — the build emits ONE
exe (~6.1 MB), all managed DLLs woven in as compressed resources. **Costura, not ILRepack,
deliberately** — ILRepack merges assemblies and would break the cross-assembly `pack://` URIs
(rationale in FluentMonitor.csproj comments and the FodyWeavers.xml header).

## Project layout (layered, under src/)

All source lives under `src/`, grouped **by layer**; everything else (csproj, slnx, bin/, obj/,
FodyWeavers.xml) stays at the repo root. `assets/` holds the artwork: the logo trio — `logo.ico`
(the exe icon, referenced from the csproj), `logo.svg`/`logo.png` (source artwork; the Settings
关于 page inlines logo.svg as XAML shapes, no raster is embedded) — plus README artwork:
`header.png` (the README banner). All files share the single `FluentMonitor` namespace — folders are
physical only, so XAML `x:Class`/`xmlns:local` never reference a folder.

```
docs/            gotchas.md · architecture.md · settings-plumbing.md · scroll-stack.md
src/
  App.xaml(.cs)    entry: elevation gate → mutex → first-run guide → controller/manager; prewarm; menu host; idle GC
  Logger.cs        file log — logs/FluentMonitor-yyyy-MM-dd.log next to the exe (gotchas §5)
  AppSettings.cs   settings.yaml store — every key documented per-property in the file
  VersionInfo.cs   版本号读取口（读 SDK 按 csproj `<Version>` 生成的 AssemblyInformationalVersion）
  StartupTask.cs   开机自启动 logon task (schtasks /XML) — the task itself is the state (gotchas §21)
  Sampling/        per-metric samplers + SystemSampler facade + SamplingController (unique owner) + ServiceHostMap
  Interop/         P/Invoke boundary per native API (each file's header says what it covers)
  Media/           MediaController (single source of truth for media + lyrics) · MediaModels ·
                   MusicBeePipeClient (Named Pipe incremental cache) · SmtcMediaProvider (multi-session) ·
                   LocalLyricsReader (.lrc / FLAC / MP3) · LyricsEngine (bilingual + disk cache + LRCLIB) ·
                   MusicBeePluginInstaller (one-click Plugins\ copy)
  AudioViz/        AudioVisualizerController (zero-resident coordinator, off by default) · AudioVizModels ·
                   AudioCaptureEngine (MTA event-driven WASAPI device/Win11 Process Loopback +
                   exclusive-mode on-demand MusicBee fallback + Win10 Session gate fallback) ·
                   AudioSpectrumAnalyzer (2048-pt frame-aligned SIMD FFT, 32 log bands, dual-layer AGC +
                   Soft-Knee headroom + Spectral Flux + waveform) ·
                   AlbumColorExtractor (MusicBee/SMTC dominant+secondary palette) ·
                   DesktopAudioVisualizerWindow (STA WorkerW desktop overlay, Hardware D3D11/D2D1/DComp
                   Present(0,0), Lively-style rect occlusion pause + lock-screen pause + zero-wake silence) ·
                   AudioVizRenderer (13 styles, 9 color modes, 1/2-res SPEED/HARD D2D neon glow)
  TaskbarTweaks/   TaskbarClockModels · TaskbarClockFormatter (pure-local Win32 GetTimeFormatEx/GetDateFormatEx +
                   multi-timezone tokens) · TaskbarClockController (zero-resident when off; aligned 1s/1min timer) ·
                   TaskbarSeparatorModels · TaskbarSeparatorIconBuilder (4-frame DIB .ico + custom .ico + rotation/brightness/alpha) ·
                   TaskbarSeparatorController (IShellLinkW + PKEY_AppUserModel_ID + IPinManagerInterop3 via TAP v7)
  UI/
    TaskbarWindow.cs        one overlay + WndProc + per-HWND RenderState (no sampler ownership)
    TaskbarOverlayManager.cs selected-display entries, rebuild, settings broadcast, exit joins
    TaskbarDisplayCatalog.cs monitor IDs ↔ current taskbar HWNDs
    MediaTaskbarWindow.cs   independent lightweight D2D/DirectWrite/DirectComposition HWND per role (Media vs Lyrics;
                            Media supports hover-reveal controls at 0 FPS idle; Lyrics runs 30 FPS marquee)
    TaskbarLayoutCoordinator.cs single spatial-layout & anti-collision engine for primary horizontal taskbar
                            (LeftEdge / LeftOfStart / LeftOfTray, Start/TrayNotifyWnd probing, lyrics shrink-to-avoid)
    DetailWindow.xaml(.cs)  (retired) — the flyout is now UI/SystemUi/DetailWindowUi.cs
    ConsentDialog           first-run UAC-consent prompt (iNKORE modern window, unelevated)
    AlreadyRunningDialog    二次启动通知（iNKORE modern window — 各覆盖层的实时位置）
    StartupGuideWindow      first-run display-mode/placement cards with vector diagrams (iNKORE + Mica)
    Common/                 formatters · ProcessListTip · ProcessIconCache (the shared per-exe icon cache) · ChartTipHost/ChartPalette (the shared chart hover tip + colors) · PivotNavButtonFix · FollowTagPanel · the scroll stack
    Details/                (retired) — the five IDetailViews became pages in UI/SystemUi/DetailPages*.cs
    Charts/                 hand-drawn DrawingContext charts
    Settings/               (retired) — the WPF settings window was replaced by the WinUI 3 one in UI/SystemUi/
    SystemUi/               the WinUI 3 surfaces (Windows App SDK 1.8): FluentStyle.cs (THE style layer —
                            every colour, radius, metric, control template and motion curve, copied from
                            Salyts/Taskbar-Fluent-Media-Player; see docs/fluent-style.md), WinUi.cs (one
                            Application + IXamlMetadataProvider + WindowsXamlManager + XamlControlsResources
                             + FluentStyle.Preflight), SystemMenu.cs (the MenuEntry model + glyph map +
                             Run), MenuHost.cs (the 1×1 WPF HwndSource + DesktopWindowXamlSource the
                             menu's MenuFlyout is shown in — the island is only an anchor, the flyout is
                             deliberately unconstrained so the 語言／字體大小 submenus can leave it; the same
                             host also serves DetailFlyoutHost under another class name),
                            WinUiWindow.cs (a real WinUI Window with MicaSurface for Settings), AcrylicSurface.cs
                            (DesktopAcrylicKind.Base backdrop for Start Menu–style flyouts), DetailWindowHost.cs
                            (shared WinUI flyout host with AcrylicSurface, 4-edge slide motion & pinned drag),
                            SettingsUi.cs (the whole settings page built in C#), DetailWindowUi.cs + DetailKit.cs +
                            DetailPages.cs + DetailPages2.cs + DetailInteractions.cs (the Start Menu–style detail
                            flyout shell, section cards, 44 DIP footer, five metric pages, process icon/tooltip/kill),
                            MediaFlyoutHost.cs (Start Menu–style media/lyrics/playlist flyout), SettingsModel.cs
                            (the one DTO App fills), DwmMaterial.cs (DWM backdrop/frame helpers)
```

**App.xaml under `src/`** needs the explicit `<Page Remove>` + `<ApplicationDefinition Include>`
pair in the csproj — it must stay, or the build loses `Main`.

**Adding a metric:** new `XxxSampler` (Sampling/) + a page in `src/UI/SystemUi/DetailPages*.cs`,
wired into `SystemSampler.Sample` / the flyout's page table (`DetailWindowUi`) — plus a `Mask*` bit + settings.yaml key + a
采样 card for its sampling switch (SettingsExpander only if the metric has sub-settings — CPU/内存
are plain cards), and one row in [`settings-plumbing.md`](settings-plumbing.md).
