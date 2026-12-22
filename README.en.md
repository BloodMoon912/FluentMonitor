# FluentMonitor

[繁體中文](README.md) ｜ **English**

Real-time performance monitoring that stays in the Windows taskbar. The overlay is embedded in the
taskbar; clicking an item opens a detail window with device and per-process data.

<p align="center">
  <img src="assets/header.png" alt="FluentMonitor 26.12.22-FixUI">
</p>

- **Version**: 26.12.22-FixUI
- **Platform**: Windows 10 1809+ / Windows 11 (x64)
- **Interface languages**: Traditional Chinese, Simplified Chinese, English

## Download

Portable build: download `FluentMonitor-26.12.22-FixUI-win-x64.zip`, extract it anywhere (say
`D:\Apps\FluentMonitor`) and run `FluentMonitor.exe`.

- Archive about 21 MiB; extracted about 22 MiB in 17 files.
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

The detail window has five pages, each with a trend chart and the top processes. It uses the system
Mica material (Windows 11) and has no scroll viewer.

<p align="center">
  <img src="docs/images/menu.png" alt="Context menu" width="220">
</p>

Context menu: floating mode, always on top, auto-hide at the edge, hide in fullscreen, compact mode,
language, font size, history, settings, exit.

## Usage

- **Left-click a tile** opens that item's detail window (trend chart plus top processes).
- **Right-click** opens the menu.
- **Drag the overlay** to move it; Settings → Appearance switches to floating mode.
- **Global hotkeys**: `Ctrl+Alt+Shift+S` opens settings, `Ctrl+Alt+Shift+F` toggles floating mode.
- One instance only; a second launch forwards its request to the running instance
  (`--show-settings` / `--quit` / `--reset-floating`).

## Features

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
- **Other**: dark / light theme, three languages, four font sizes, sampling interval, merge identical
  programs, end process, start with Windows.

## Requirements and limitations

- Windows 10 1809+ or Windows 11, x64.
- Requires .NET 8 Desktop Runtime (x64) and Windows App Runtime 1.8; neither ships with Windows, and
  the app does not start when one is missing.
- Runs elevated (process network data comes from SRUM, disk throughput from the performance counters).
- Mica needs Windows 11 22H2 or newer; otherwise an opaque Fluent surface is used.
- CPU temperature and fan speed come from the LibreHardwareMonitor sensor pack (loaded on demand
  through PawnIO); until it loads, temperatures show `--` and everything else keeps working.
- Some data comes from undocumented APIs and may need adjustment after a Windows update.
- Public IP and latency query third-party services; this can be switched off in settings, after which
  the app makes no outbound requests.
- Release builds are not code-signed, so SmartScreen reports an unknown publisher.

## Project layout

```
src/
  App.xaml(.cs)          entry point: elevation gate, single-instance mutex, context menu, settings write-back
  AppSettings.cs         model of settings.yaml
  Logger.cs              logging (logs/FluentMonitor-<date>.log, 7-day retention)
  VersionInfo.cs         user-facing version string (reads AssemblyInformationalVersion)
  StartupTask.cs         start with Windows (Run key)
  Localization/          Loc (id → string), lang/*.yaml loading, XAML and visual-tree translation
  Sampling/              SystemSampler and the per-metric samplers; Sensors/ is the on-demand sensor pack
  History/               per-minute aggregation and CSV persistence
  Interop/               P/Invoke (windows, DWM, SRUM, NVML, disk performance counters) and crash tracing
  UI/                    TaskbarOverlayManager / TaskbarWindow (the overlay),
                         SystemUi/ (WinUI 3 detail and settings windows, MicaSurface, context menu)
lang/                    zh-CN.yaml, zh-TW.yaml, en.yaml (all three must share one key set)
docs/                    gotchas / architecture / fluent-style / settings-plumbing / scroll-stack
tools/                   pack.ps1, sign.ps1, make-icon.py, new-dev-cert.ps1, provision-local.ps1,
                         check-loc-coverage.ps1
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
dotnet publish FluentMonitor.csproj -c Release -r win-x64 --self-contained false -o dist\publish
```

This produces 17 files (about 22 MiB). Zip `dist\publish` (top-level folder `FluentMonitor/`) to ship.
`tools/make-icon.py` regenerates `assets/logo.ico` (16–256 px) from `assets/logo.png`.

## Release process

1. Bump `<Version>` (four parts, e.g. `26.11.1.0`) and `<InformationalVersion>` (e.g. `26.11.1`) in
   `FluentMonitor.csproj`.
2. Add a `## v<InformationalVersion>` section at the top of `CHANGELOG.md`.
3. `tools/pack.ps1` produces `dist/FluentMonitor-<version>-x64\` and the zip; `tools/sign.ps1` signs it.

## Credits

- [TrafficMonitor](https://github.com/zhongyang219/TrafficMonitor)
- [LiteMonitor](https://github.com/Diorser/LiteMonitor)
- Windows Task Manager (sampling and calculation)
- [iNKORE.UI.WPF.Modern](https://github.com/iNKORE-NET/UI.WPF.Modern)
- [YamlDotNet](https://github.com/aaubry/YamlDotNet)
- [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL-2.0)
- [PawnIO](https://pawnio.eu/)

## License

The project was branched off the original TaskMonitor and renamed FluentMonitor.

Original work Copyright © 2026 双霖 (LineSoft). Changes in this branch Copyright © 2026 BloodMoon912.

Licensed under the [Apache License 2.0](LICENSE).
