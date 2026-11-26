# FluentMonitor

[繁體中文](README.md) ｜ **English**

Real-time performance monitoring that lives in the Windows taskbar. The overlay sits inside the
taskbar itself; click a tile and a five-page detail window opens on native Mica. Every number covers
both the device and the processes behind it — from CPU load down to each process's live network rate.

<p align="center">
  <img src="assets/header.png" alt="FluentMonitor 26.11.1">
</p>

- **Version**: 26.11.1
- **Platform**: Windows 10 1809+ / Windows 11 (x64)
- **Interface languages**: Traditional Chinese, Simplified Chinese, English

## Download and install

The only distribution is the **portable** build: download `FluentMonitor-26.11.1-win-x64.zip`,
extract it anywhere (say `D:\Apps\FluentMonitor`) and run `FluentMonitor.exe`.

- The archive is about **21 MiB**; extracted it is about **22 MiB** in **17 files**.
- This is a **framework-dependent** build: the .NET 8 and Windows App SDK runtimes are not included.
  The machine needs [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (x64)
  and [Windows App Runtime 1.8](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads)
  (run `windowsappruntimeinstall-x64.exe`). Without them the app does not start.
- The app elevates itself at run time (process network data comes from SRUM and disk throughput from
  the performance counters; both need administrator rights). The first launch asks once and records
  the consent in `settings.yaml` next to the executable.
- To remove it, quit the app and delete the folder; it leaves nothing in the registry.

> **Why only 17 files?** The runtimes live in the system: .NET 8 and Windows App SDK come from the two
> runtimes above, so the app folder only holds `FluentMonitor.exe` / `FluentMonitor.dll` (third-party
> assemblies such as LibreHardwareMonitor and WebView2 are already embedded into the dll by Costura),
> `FluentMonitor.pri` and a few bootstrap/loader files. If a target machine cannot install the runtimes,
> publish the self-contained variant instead: `dotnet publish -r win-x64 --self-contained true`
> plus `-p:WindowsAppSDKSelfContained=true` — at the cost of 241 MiB in 399 files.

## Screenshots

<p align="center">
  <img src="docs/images/overlay.png" alt="Taskbar overlay">
</p>

**The taskbar overlay**: each tile is a card where a device's "usage + temperature" share one heading
and sit in two stacked rows, with a single click target per column. Column widths are measured from the
text (label width plus the widest possible value), so going from 9% to 10% never makes the overlay jump.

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

The **detail window** is a real WinUI 3 window: native Mica (the wallpaper colour comes through the
material), rounded corners and a 1 px highlight edge, title-bar buttons, and no scroll viewer anywhere —
content is measured and compressed into the available height, and when even that is not enough the page
splits into sections instead of hiding data behind a scrollbar. When Mica is unavailable the window
falls back to an opaque Fluent surface; translucency or a blurred wallpaper never fakes the material.

<p align="center">
  <img src="docs/images/menu.png" alt="Context menu" width="220">
</p>

**The context menu** is the system MenuFlyout: floating mode, always on top, auto-hide at the edge,
hide in fullscreen, compact mode, language, font size, history, settings, exit. Submenus fly out
normally and the menu dismisses itself when you click another application.

## Usage

- **Left-click a tile** → opens that item's detail window (trend chart plus top processes).
- **Right-click** → the system context menu.
- **Drag the overlay** → move it; Settings → Appearance switches to floating mode (a free-floating
  card that leaves the taskbar).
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
- **.NET 8 Desktop Runtime (x64)** and **Windows App Runtime 1.8** are required: Windows itself ships
  neither (it ships .NET Framework 4.8.1 only; Windows App Runtime is present only if a WinUI 3 app
  installed it, or when a recent Windows build carries it as a CBS component). Missing either one, the
  app fails before it starts.
- The app **always runs elevated**: process network data comes from SRUM and disk throughput from the
  performance counters, and both need administrator rights. Extracting the archive does not.
- Native Mica needs Windows 11 22H2 or newer; older systems and unavailable materials fall back to an
  opaque Fluent surface automatically.
- CPU temperature and fan speed come from the LibreHardwareMonitor sensor pack (loaded on demand
  through PawnIO). Until it loads, temperatures show `--` and everything else keeps working.
- Some data comes from undocumented APIs and may need adjustment after a Windows update.
- Public IP and latency query third-party services; this can be switched off in settings, after which
  the app makes no outbound requests at all.
- Release builds are **not code-signed** at the moment, so SmartScreen reports an unknown publisher.
  That is expected, not a broken file.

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

A .NET SDK (8.0 or newer) is all you need — no Visual Studio MSBuild:

```powershell
dotnet build -c Debug
bin\Debug\net8.0-windows10.0.19041.0\win-x64\FluentMonitor.exe
```

The running app locks its output files, so `dotnet build` fails in the copy step (`MSB3021` /
`MSB3027`) — that is not a compile error. Ask the app to exit first; it polls a sentinel file once a
second and shuts down gracefully:

```powershell
New-Item bin\Debug\net8.0-windows10.0.19041.0\win-x64\shutdown.sentinel -ItemType File -Force
```

A build can also report success without recompiling anything (incremental up-to-date check). Verify by
the `FluentMonitor.dll` timestamp, or by grepping the dll for a string that only exists in the new
code; when in doubt, always add `-t:Rebuild`.

### Packaging

```powershell
dotnet publish FluentMonitor.csproj -c Release -r win-x64 --self-contained false -o dist\publish
```

That produces 17 files (about 22 MiB); zip the whole `dist\publish` folder into
`FluentMonitor-26.11.1-win-x64.zip` (top-level folder `FluentMonitor/`) and it is ready to ship.

`tools/make-icon.py` regenerates `assets/logo.ico` (16–256 px) from `assets/logo.png`.

## Release process

1. Bump `<Version>` (four parts, e.g. `26.11.1.0`) and `<InformationalVersion>`
   (e.g. `26.11.1`) in `FluentMonitor.csproj`.
2. Add a `## v<InformationalVersion>` section at the top of `CHANGELOG.md`.
3. `tools/pack.ps1` produces `dist/FluentMonitor-<version>-x64\` and the zip; `tools/sign.ps1` signs it.

## Credits

- [TrafficMonitor](https://github.com/zhongyang219/TrafficMonitor) — the classic taskbar monitor
- [LiteMonitor](https://github.com/Diorser/LiteMonitor) — column measuring and tile layout follow its lead
- Windows Task Manager — sampling approach and calculation logic
- [iNKORE.UI.WPF.Modern](https://github.com/iNKORE-NET/UI.WPF.Modern) — Fluent controls
- [YamlDotNet](https://github.com/aaubry/YamlDotNet) — `lang/*.yaml` parsing
- [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) — MPL-2.0 sensor pack
- [PawnIO](https://pawnio.eu/) — low-level access for the sensor pack

## License

The project was branched off the original TaskMonitor and renamed FluentMonitor.

Original work Copyright © 2026 双霖 (LineSoft). Changes in this branch Copyright © 2026 BloodMoon912.

Licensed under the [Apache License 2.0](LICENSE); the upstream copyright notice and `LICENSE` are kept
as that license requires.
