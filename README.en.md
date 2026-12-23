# FluentMonitor

[繁體中文](README.md) ｜ **English**

Real-time performance monitoring that stays in the Windows taskbar. The overlay is embedded in the
taskbar; clicking an item opens a detail window with device and per-process data.

<p align="center">
  <img src="assets/header.png" alt="FluentMonitor 26.12.25">
</p>

- **Version**: 26.12.25
- **Platform**: Windows 10 1809+ / Windows 11 (x64)
- **Interface languages**: Traditional Chinese, Simplified Chinese, English

## Download

Portable build: download `FluentMonitor-26.12.25-x64.zip`, extract it anywhere (say
`D:\Apps\FluentMonitor`) and run `FluentMonitor.exe`.

- Archive about 21 MiB; extracted about 22 MiB.
- Requires [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (x64) and
  [Windows App Runtime 1.8](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads).
- Runs elevated; the first launch asks once and records the consent in `settings.yaml` next to the
  executable.
- To remove it, quit the app and delete the folder.

## Screenshots

<p align="center">
  <img src="docs/images/overlay.png" alt="Taskbar overlay">
</p>

The taskbar overlay shows CPU, GPU, memory, disk and network; clicking a column opens its detail window.

<table>
  <tr>
    <td align="center"><img src="docs/images/detail-cpu.png" alt="CPU details" width="250"><br><b>CPU</b></td>
    <td align="center"><img src="docs/images/detail-memory.png" alt="Memory details" width="250"><br><b>Memory</b></td>
    <td align="center"><img src="docs/images/detail-disk.png" alt="Disk details" width="250"><br><b>Disk</b></td>
  </tr>
  <tr>
    <td align="center"><img src="docs/images/detail-gpu.png" alt="GPU details" width="250"><br><b>GPU</b></td>
    <td align="center"><img src="docs/images/detail-network.png" alt="Network details" width="250"><br><b>Network</b></td>
    <td align="center"><img src="docs/images/settings.png" alt="Settings" width="250"><br><b>Settings</b></td>
  </tr>
</table>

The detail window has five pages, each with a trend chart and the top processes, without scroll
viewers. Detail and media flyouts use the Windows 11 Start Menu Desktop Acrylic backdrop
(`DesktopAcrylicKind.Base`) with section cards (the media flyout supports scrolling when its synced
lyrics or playlist drawer is expanded), while the Settings window uses system Mica.

<p align="center">
  <img src="docs/images/menu.png" alt="Context menu" width="220">
</p>

Context menu: floating mode (reveals a "Floating options" submenu: always on top, auto-hide at the
edge, hide in fullscreen), compact mode, icon labels, show media bar, show lyrics bar, desktop audio
visualizer, taskbar separators (add/remove items shown when enabled), history, settings, update
available (shown when a new release is detected), exit.

## Usage

- **Left-click a tile** opens that item's detail window (trend chart plus top processes); clicking the
  taskbar media area opens the standalone Mini Player flyout.
- **Right-click** opens the menu.
- **Drag the overlay** to move it; Settings → Appearance switches to floating mode.
- **Global hotkeys**: `Ctrl+Alt+Shift+S` opens settings, `Ctrl+Alt+Shift+F` toggles floating mode.
- One instance only; a second launch forwards its request to the running instance
  (`--show-settings` / `--quit` / `--reset-floating`).

## Features

### System Performance Monitoring
- **CPU**: usage, current clock, process/thread/handle counts, uptime, package power, core voltage,
  fan speed, temperature, and per-process CPU usage.
- **Memory**: in use (compressed), available, committed / limit, cached, paged and non-paged pool,
  plus per-process memory.
- **Disk**: collected per physical disk — name, kind (SSD / HDD / NVMe), usage, read and write speed,
  average response time, temperature, used / total capacity, and per-process throughput.
- **GPU**: collected per GPU — usage, temperature, power, fan speed, load type, dedicated and shared
  memory, plus each process's GPU usage and load type.
- **Network**: collected per adapter — live up/down rate, connection type, link speed, local and public
  IPv4/IPv6, local and public latency, plus per-process network rate.
- **History**: aggregated once per minute (average / peak / low) with 1 h / 6 h / 24 h / 7 d views;
  detail rows go to `history\yyyy-MM-dd.csv` and are kept for 30 days.

### Taskbar Media & Synced Lyrics
- **Dual-source automatic switching**: connects to the bundled MusicBee bridge plugin over a Named Pipe
  (one-click install/update, high-res cover art, and live Now Playing queue) and falls back seamlessly
  to Windows SMTC.
- **Zero-jitter fixed-width lyrics bar**: reads local `.lrc` files and embedded FLAC/MP3 lyrics first
  with LRCLIB online fallback and disk caching; supports bilingual two-line display, `Loop` / `Bounce`
  marquee scrolling, and a low-power idle kaomoji animation when no lyrics are available or paused.
- **Standalone Mini Player flyout**: Windows 11 Start Menu Desktop Acrylic surface with album art,
  seekable progress bar, playback controls, source switcher, pinned dragging, and collapsible synced
  lyrics / MusicBee playlist drawers.
- **Flexible ordering & native spacing**: 6 free orderings for monitor/media/lyrics blocks, plus native
  "Right of Start" taskbar spacing on Windows 11 via the official XAML Diagnostics TAP.

### Desktop Audio Visualizer (Off by default, zero resident overhead)
- **Desktop `WorkerW` overlay**: renders behind desktop icons via `WS_EX_NOREDIRECTIONBITMAP` + D3D11 +
  Direct2D + DirectComposition `Present(0, 0)`, fully click-through, Wallpaper Engine compatible, with
  2-hit fullscreen debounce auto-hide, 60 ms standalone overlay restart, D3D11 WARP-first rendering,
  and idle glow-target release.
- **Per-app audio filtering**: All, Whitelist, Blacklist, and Follow Media Player modes; uses native
  Windows 11 `VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK` process-tree isolation (with automatic session
  meter gate fallback on older builds) and direct BASS PCM capture via the MusicBee plugin when using
  WASAPI Exclusive / ASIO (with spectrum fallback).
- **13 visual styles & 9 color modes**: includes classic bars, mountain, mirror, wave, breathe, dots,
  peak caps, segmented LED, smooth area, reflection, radial ring, capsule, and oscilloscope; supports
  vertical gradients, rainbow, live album-art color extraction, and optional Direct2D Gaussian neon glow.
- **Dual-layer AGC & smooth fade-out**: 2048-point Radix-2 FFT (32 logarithmic bands), Soft-Knee `tanh`
  compression, and Spectral Flux transient boost with Off/Gentle/Dynamic/Punchy modes and smooth silence
  fade-out.

### Taskbar Tweaks (Unified Windows 11 TAP v7, off by default)
- **Taskbar Clock Customization**: zero Windhawk and zero PDB downloads; drives all-monitor Windows 11
  taskbar clocks with pure-local date/time/seconds/weekday/week-number/multi-timezone format tokens,
  tooltip Append/Replace, and independent top/bottom line typography, color, alignment, spacing, and
  line height — with full instant restoration when disabled or disconnected.
- **Taskbar Icon Separators**: pins narrow separator shortcuts in-process via `IPinManagerInterop3` with
  configurable width, rotation, brightness, opacity, custom `.ico` support, automatic 90° rotation on
  vertical taskbars, hidden hover chrome/tooltips, and strict `.FMSEP8F3.` ownership verification so
  other user pins are never touched.

### Other
- Dark / light theme, icon labels (replacing CPU/RAM/GPU/Disk text labels with compact icons to trim
  monitor width by ~35%), three languages (Traditional Chinese, Simplified Chinese, English), four font
  sizes, custom sampling interval, merge identical programs, end process, start with Windows, and
  in-app auto-updates via GitHub Releases with mandatory `.zip.sha256` verification.

## Requirements and limitations

- Windows 10 1809+ or Windows 11, x64 (Right-of-Start spacing, Taskbar Clock, Icon Separators, and
  Process Loopback require Windows 11).
- Requires .NET 8 Desktop Runtime (x64) and Windows App Runtime 1.8; neither ships with Windows, and
  the app does not start when one is missing.
- Runs elevated (process network data comes from SRUM, disk throughput from the performance counters).
- Mica and Desktop Acrylic need Windows 11 22H2 or newer; otherwise an opaque Fluent surface is used.
- CPU temperature and fan speed come from the LibreHardwareMonitor sensor pack (loaded on demand
  through PawnIO); until it loads, temperatures show `--` and everything else keeps working.
- Some data comes from undocumented APIs and may need adjustment after a Windows update.
- Public IP/latency, online lyrics (LRCLIB), and update checks can each be disabled in Settings.
- Release builds are not code-signed, so SmartScreen reports an unknown publisher.

## Project layout

```
src/
  App.xaml(.cs)          entry point: elevation gate, single-instance mutex, context menu, settings write-back
  AppSettings.cs         model of settings.yaml
  Logger.cs              logging (logs/FluentMonitor-<date>.log, 7-day retention)
  VersionInfo.cs         user-facing version string (reads AssemblyInformationalVersion)
  StartupTask.cs         start with Windows (Task Scheduler)
  Localization/          Loc (id → string), lang/*.yaml loading, XAML and visual-tree translation
  Sampling/              SystemSampler and the per-metric samplers; Sensors/ is the on-demand sensor pack
  History/               per-minute aggregation and CSV persistence
  Update/                GitHub Releases in-app auto-updater with SHA-256 verification
  Media/                 MusicBee Named Pipe bridge, SMTC, local & LRCLIB lyrics engine
  AudioViz/              Desktop Audio Visualizer (WASAPI Process Loopback, FFT/AGC, WorkerW D2D/DComp)
  TaskbarTweaks/         Taskbar clock formatter/controller, taskbar icon separator builder/controller
  Interop/               P/Invoke (windows, DWM, SRUM, NVML, disk perf counters, WASAPI) and crash tracing
  UI/                    TaskbarOverlayManager / TaskbarWindow / MediaTaskbarWindow / TaskbarSpacerClient,
                         SystemUi/ (WinUI 3 detail/media/settings windows, Mica/AcrylicSurface, context menu)
  Bench/                 memory benchmark tooling
lang/                    zh-CN.yaml, zh-TW.yaml, en.yaml (all three must share one key set)
docs/                    gotchas / architecture / fluent-style / settings-plumbing / scroll-stack / memory-measurement / release
tools/                   pack.ps1, sign.ps1, TaskbarTap/ (Win11 XAML TAP v7 C++ DLL),
                         MusicBeeBridge/ (MusicBee plugin), make-icon.py, etc.
assets/                  logo and README images
```

## Building

A .NET SDK (8.0 or newer) is all you need:

```powershell
dotnet build -c Debug
bin\Debug\net8.0-windows10.0.19041.0\win-x64\FluentMonitor.exe
```

The running app locks its output files, so quit it before building (the app checks `shutdown.sentinel`
once a second):

```powershell
New-Item bin\Debug\net8.0-windows10.0.19041.0\win-x64\shutdown.sentinel -ItemType File -Force
```

If a build reports success but the `FluentMonitor.dll` timestamp does not change, the incremental check
skipped compilation — use `-t:Rebuild`.

### Packaging

```powershell
pwsh -File tools\pack.ps1
```

`tools/pack.ps1` automatically builds the native `FluentMonitor.TaskbarTap.dll`, publishes a Release
build, and outputs `dist/FluentMonitor-<version>-x64.zip` along with its `.sha256` checksum.
`tools/make-icon.py` regenerates `assets/logo.ico` (16–256 px) from `assets/logo.png`.

## Release process

1. Bump `<Version>` (four parts, e.g. `26.12.25.0`) and `<InformationalVersion>` (e.g. `26.12.25`) in
   `FluentMonitor.csproj`.
2. Add a `## v<InformationalVersion>` section at the top of `CHANGELOG.md`.
3. Push tag `v<InformationalVersion>`; GitHub Actions packages and publishes the Release automatically.

## Credits & Acknowledgements

Special thanks to the following open-source projects, community mods, and services that inspired and
informed FluentMonitor's architecture, visual design, and new features:

### Core Monitoring & UI Foundations
- [Original TaskMonitor](https://github.com/linesoft2/TaskMonitor) (双霖 / LineSoft) — upstream project
- [TrafficMonitor](https://github.com/zhongyang219/TrafficMonitor) — taskbar monitoring interaction reference
- [LiteMonitor](https://github.com/Diorser/LiteMonitor) — compact monitoring UI & sensor reference
- Windows Task Manager — sampling and calculation methodology
- [iNKORE.UI.WPF.Modern](https://github.com/iNKORE-NET/UI.WPF.Modern) — modern Fluent controls for WPF
- [YamlDotNet](https://github.com/aaubry/YamlDotNet) — `settings.yaml` and localization serialization
- [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL-2.0) — on-demand hardware sensor pack
- [PawnIO](https://pawnio.eu/) — hardware sensor kernel driver access

### Media & Lyrics, Audio Visualizer, and Taskbar Tweaks References
- [Taskbar-Fluent-Media-Player](https://github.com/Salyts/Taskbar-Fluent-Media-Player) (Salyts, MIT) — taskbar media & synced lyrics bar, standalone Mini Player flyout, and Fluent 2 visual language reference
- **Desktop Audio Visualizer** (Salyts, [Windhawk Mods](https://github.com/ramensoftware/windhawk-mods)) — base visualizer styles, album-art saturation color extraction, and `WorkerW` / Wallpaper Engine compatibility reference
- [TranslucentTB](https://github.com/TranslucentTB/TranslucentTB) (`ExplorerTAP`) — Windows 11 XAML Diagnostics TAP injection, threading model, and lifecycle reference
- [Taskbar Clock Customization](https://github.com/ramensoftware/windhawk-mods/blob/main/mods/taskbar-clock-customization.wh.cpp) (m417z, [Windhawk Mods](https://github.com/ramensoftware/windhawk-mods)) — taskbar clock format tokens, multi-timezone, and typography customization reference
- **Taskbar Icon Separators** (Meteoni, [Windhawk Mods](https://github.com/ramensoftware/windhawk-mods)) — pinned separator shortcut and narrow button styling reference
- **Windows 11 Taskbar Styler / Taskbar Margin** ([Windhawk Mods](https://github.com/ramensoftware/windhawk-mods)) — Windows 11 taskbar XAML visual tree and spacing reference
- [LRCLIB](https://lrclib.net/) — online synced lyrics API
- [MusicBee](https://getmusicbee.com/) — MusicBee Plugin API (`MusicBeeInterface`)

## License

The project was branched off the original TaskMonitor and renamed FluentMonitor.

Original work Copyright © 2026 双霖 (LineSoft). Changes in this branch Copyright © 2026 BloodMoon912.

Licensed under the [Apache License 2.0](LICENSE).
