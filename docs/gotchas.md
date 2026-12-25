# Gotchas — the long form

The root [`AGENTS.md`](../AGENTS.md) carries each rule below as a **one-line index**.
This file is the un-abridged version, loaded only when an agent actually touches that
area. The **canonical** statement of each rule still lives in a comment at the code
site named in the heading — when the two disagree, the code comment wins and this file
(and the index) must be fixed.

Cross-cutting companions: [`architecture.md`](architecture.md) (thread ownership, the
cross-thread contract, the detail/pin model, startup/elevation, layout),
[`settings-plumbing.md`](settings-plumbing.md) (every 设置→sampler chain) and
[`scroll-stack.md`](scroll-stack.md) (the three-file scrolling implementation).

---

## 1. Classical (Win10) taskbar band invariants

*FluentMonitor.csproj … `src/UI/TaskbarWindow.cs`: `ClassicalReposition`, `RestoreMinWindow`,
`ReconfigureOrientation`, `TIMER_ID_POS`*

The shrunk `MSTaskSwWClass` task-buttons band is **ours to restore**. `ClassicalReposition(force)`
runs `RestoreMinWindow` FIRST, before any re-measure triggered by OUR size/DPI/settings
change — otherwise the shrink accumulates, because explorer only re-expands the band on
its own layout events. The restore must also run:

- in `WM_DESTROY` (explorer-restart deaths skip it via `IsWindow`),
- before an orientation flip (`ReconfigureOrientation` undoes the OLD axis, then transposes),
- on app exit — App's `OnExit` posts `WM_CLOSE` to the overlay and joins the taskbar
  thread (≤1s); it is a background thread, so a raw process death could otherwise leave
  the band narrowed.

`ReBarWindow32` / `MSTaskSwWClass` are undocumented explorer internals (stable 7→10) —
keep the `WorkerW` / `MSTaskListWClass` fallbacks and `Start()`'s 10s-probe →
Win11-style-anchors degradation for shells without the chain.

The 100 ms `TIMER_ID_POS` re-dock exists because the sample tick (up to 2s) would leave
a re-expanded band overlapping the overlay for a whole interval.

## 2. Boot / explorer-restart resilience: `Start()` waits, then App recreates

*`src/UI/TaskbarWindow.cs`: `Start`, `RepositionOverlay`, `TaskbarBand`, `LogGeometry`*

`TaskbarWindow.Start()` **polls** for a real `Shell_TrayWnd` (exists + non-zero rect)
before creating anything — the scheduled-task logon trigger can fire before explorer
lays the taskbar out; an earlier silent `return` left the process running with no
overlay and no retry, and a zero-rect taskbar would have meant a permanently invisible
0-height overlay (`RepositionOverlay`'s height tracking skips a 0-height band).

The Win11 overlay sizes and positions against the taskbar band explorer actually
**RESERVES** (`TaskbarBand`: for a bottom taskbar, the `rcWork.bottom`→`rcMonitor.bottom`
strip ∩ the window rect; height from it, bottom-aligned via `bandY`). A taskbar-height
mod can leave `Shell_TrayWnd` permanently TALLER than the reservation — the 2026-08-01
report: window 90px @ y990–1080, `rcWork.bottom` 1020 → reserved band 60px. The surplus
top strip floats over the desktop where maximized windows cover it, so a full-height
top-aligned overlay loses its top rows there, and the `DetailWindow` anchored to the
overlay's rect floats just as high. On a stock taskbar the band == the whole window rect.

`RepositionOverlay` re-measures the band every tick and resizes/moves on change (the same
dance as `HandleDpiChange`, DPI unchanged); the throttle compares `LastXRelative` AND
`LastBandY`. `LogGeometry` dumps taskbar window/client rects, client origin, monitor/work
area, the reserved band and the overlay rect (WARN when the overlay falls outside the
monitor) at embed and whenever either rect changes — change-gated, because the tick hits
it every second.

ANY return from `Start()` (parent death or init failure) → the manager's PER-TARGET loop
re-resolves the display and re-enters after 2s (`_stopping`/desired gates shutdown and selection
changes). The wait is cancellable, a deselected entry cannot revive, and overlay teardown never
creates or destroys the shared sampler. Recreate invariants:

- `RegisterClassW` tolerates `ERROR_CLASS_ALREADY_EXISTS`;
- the WndProc delegate is a process-lifetime `static readonly` **precisely because** the
  class keeps the FIRST thunk on re-entry — a per-`Start()` delegate would be orphaned on
  the next GC, and the next dispatched message would jump into freed memory and AV inside
  the reverse-pinvoke stub (a stack-less NRE; the 2026-07-30 crash);
- `OverlayHwnd` is zeroed between runs;
- the 1s tick self-destructs via `DestroyWindow` when `IsWindow(taskbarHwnd)` goes false
  (covers `SetParent` losing an explorer-restart race).

## 3. Nothing escapes `WndProc`

*`src/UI/TaskbarWindow.cs`: `WndProc` / `WndProcCore`*

On x64 a managed exception cannot unwind across the user32 callback boundary; escaping it
is `0xC000041D` (fatal), and the ~20s WER dump freeze then hangs explorer on our child
window. `WndProc` wraps `WndProcCore` in a per-message try/catch that reports the fault to
the global `CrashReporter` (fire-and-forget — the loop must never block on the crash
dialog, or explorer's `SendMessage` hangs the taskbar) and swallows.

The catch only covers the managed body downward: an entry-glue AV (dead thunk) precedes the
frame's existence. The static delegate (§2), not the catch, closes that hole.

## 4. Global crashes = `CrashReporter` → log file + code-only `CrashDialog`

*`src/UI/CrashReporter.cs`, hooked in `src/App.xaml.cs`*

Every unhandled managed exception is FIRST written to the file log (`Logger.Error` with the
full stack, duplicates included), then pops a dialog showing it. Hooks: AppDomain
`UnhandledException` in App's static ctor (covers even App.xaml BAML failures),
`DispatcherUnhandledException` at the very top of `OnStartup`, `UnobservedTaskException`
(SetObserved + reported), plus the WndProc guard (§3).

A **fatal** (`IsTerminating`) report BLOCKS the dying thread on the dialog (30s `Invoke`
timeout → `MessageBox` fallback) so the user sees why the process vanished; everything else
is `BeginInvoke`. At most one dialog; duplicates counted and dropped. The dialog is
XAML-free so a XAML/resource crash cannot kill the reporter.

## 5. File log = `Logger`

*`src/Logger.cs`*

`logs/FluentMonitor-yyyy-MM-dd.log` next to the exe — one rolling file per day, files older
than 7 days pruned at startup and at each day rollover. Levels DEBUG/INFO/WARN/ERROR, ALL
written: the volume is bounded by design — hot per-tick paths never log, only state
changes/decisions/degradations/failures do, and per-tick failure paths use
`WarnOnce(key, …)` (first occurrence only).

Thread-safe across the UI/taskbar/SRU-callback threads, AutoFlush per line (a fatal crash
never loses its own stack), NEVER throws (5 consecutive I/O failures → silently off for the
run; a read-only install dir → no log at all). Init runs in App's static ctor before `Main`,
so early startup crashes land in the file.

Coverage concentrates on the compatibility-prone spots: taskbar probe / family detection /
embed / `SetParent` / reposition / DPI / orientation flips (TaskbarWindow), the
undocumented-API degradations (SRUM register + callback, DXCore factory/enum/query,
`IOCTL_DISK_PERFORMANCE` open/query, `NtQuerySystemInformation` walk, SCM enum, PDH GPU
counters, disk hot-plug add/remove), the elevation gate's decisions, the mutex
second-instance exit, the overlay-recreate loop, and every crash report. **When touching any
of those sites, keep the log line truthful.**

## 6. The overlay must never steal focus

*`src/UI/TaskbarWindow.cs`*

Full no-activate set, **including `SWP_NOACTIVATE` on every `SetWindowPos`**.

**One deliberate exception** — 悬浮模式 with 置顶显示 OFF, which must be activatable for a click
to raise it (§36). Every other form keeps the full set.

## 7. `SetWindowPos(HWND_TOPMOST)` silently no-ops when not foreground

*`src/UI/DetailWindow.xaml.cs`: `ShowColumn`, `EnsureTopmost`*

`ShowColumn` activates + `SetForegroundWindow`s FIRST; `EnsureTopmost` verifies the exstyle
bit and never trusts the return value.

## 8. Acrylic unfocused / the menu host

*`src/App.xaml.cs`, `src/UI/DetailWindow.xaml.cs`, `src/Interop/WindowBackdropInterop.cs`*

FluentWpfCore's `UseWindowComposition=True` drives acrylic on every **WPF** window — do not
hand-roll DWM/Accent P/Invoke for one of those (the one carve-out: DetailWindow **on Win10**
carries NO material at all — §40). The 悬浮模式 widget is the exception that
proves the rule: it is a NATIVE DirectComposition window, so FluentWpfCore (a WPF attached
property) cannot reach it — `WindowBackdropInterop` makes the identical accent call with the
identical tint constants instead (§36). The right-click menu's invisible host is `Activate()`d,
closes on `Deactivated`, and gets `WS_EX_TOOLWINDOW` at `SourceInitialized` (without it the host
shows in Alt+Tab). Before EVERY open, `ShowTaskbarMenu` moves that host to the physical cursor
and calls `UpdateLayout`: WPF Popup picks its initial DPI from the PlacementTarget's location,
not from `Placement=MousePoint`, so an offscreen/stale host gives a secondary-screen menu the
primary DPI.

## 9. `NetSampler` never enumerates NICs per tick

*`src/Sampling/NetSampler.cs`*

`NetworkInterface.GetAllNetworkInterfaces()` costs ~275ms — it was ~97% of idle CPU. The NIC
is cached and re-enumerated only in `SelectAdapter`/`TrySelect` (reselect events + the
30-tick pinned-adapter return probe) and by `App.EnumerateNetAdapters` on settings open
(one-time). Never per tick.

## 10. Live CPU speed = PDH `% Processor Performance` × base clock

*`src/Sampling/SystemSummarySampler.cs`*

Not `CallNtPowerInformation` — that caps at base and reports no turbo.

## 11. Per-process CPU/RAM/disk = ONE `NtQuerySystemInformation` walk

*`src/Sampling/ProcessCpuSampler.cs`*

The disk column reads the 24H2+ per-entry `PROCESS_DISK_COUNTERS` trailer — Task Manager's
actual disk-column source, NOT SRUM (layout + fallback in the file). Icons:
`IShellItemImageFactory`; `ExtractAssociatedIcon` is the blurry fallback only.

## 12. Disk and GPU metrics replicate Taskmgr exactly

*`src/Sampling/DiskSampler.cs`, `GpuSampler.cs`, `src/Interop/DxCoreInterop.cs`*

`WdcDiskMonitor` via `IOCTL_DISK_PERFORMANCE`, `WdcGpuMonitor` via DXCore COM — both reversed
from Taskmgr.exe; math, quirks and the net48 COM traps live in those headers.

**Disk handles are opened per query and closed immediately, never held** — a retained handle
vetoes USB safe-eject. A missing `dxcore.dll` (pre-1903) degrades to the `--` overlay.
`DiskInfo`/`GpuInfo` are long-lived `INotifyPropertyChanged` objects mutated from the
taskbar thread — the tabs bind once and keep selection.

**Win10 GPU reality (measured on 22H2 + VMware SVGA 3D, the 2026-09-30 "未检测到 GPU"):**
dxcore.dll exists since 1903 but Win10's build implements only the base `IDXCoreAdapter`
(`IDXCoreAdapter1` QI → E_NOINTERFACE — SDK docs claim 2004+, wrong) and matches only the
runtime attributes (D3D11/D3D12 GRAPHICS, D3D12 CORE_COMPUTE) in `CreateAdapterList`, never
the Win11 hardware-type GPU attribute. So: always GetAdapter with the base IID, QI
`IDXCoreAdapter1` per adapter with `as`; enumerate four attribute passes deduped by LUID.
Older drivers (VMware) also report the running-time/memory-usage states unsupported —
utilization then falls back to the per-process PDH engine map (§13, summed per engine),
memory to the `AdapterMemoryBudget` state's `currentUsage`. All gates are capability-based
(`IsQueryStateSupported` / the QI result), never OS-version checks.

## 13. Per-process GPU% is PDH, not DXCore

*`src/Sampling/ProcessGpuSampler.cs`*

`\GPU Engine(*)\Utilization Percentage` via `PdhAddEnglishCounterW`; instance-name encoding,
MAX aggregation and `NormalizeEngineName` are in the file. No elevation needed, unlike SRUM.
The same collect also builds the per-(adapter LUID, phys, eng) map (`EngineMap`, on request
via `GpuSampler.NeedsPdhEngineData`) that backs §12's Win10 utilization/name fallback —
PDH eng ordinals and DXCore engine indices are both D3DKMT node ordinals, matching 1:1.

## 14. Process-row tooltip = view-owned `Popup`, never a row `ToolTip`

*`src/UI/Common/ProcessListTip.cs`*

The per-tick rebind cancels real ToolTips; the popup is driven by the list's `MouseMove`.

## 15. Per-process net = the undocumented SRU real-time API

*`src/Sampling/ProcessNetSampler.cs`, `src/Interop/SrumInterop.cs`*

`srumapi.dll`; admin mandatory — the reason the app always runs elevated. Calibration
constants sit at the top of `SrumInterop.cs`: re-dump a record's bytes if the list reads
wrong. The callback fires on SRU's thread (lock accumulators); never `SruFreeRecordSet` the
callback's set.

**The SRU engine pushes frames on its own ~1s cadence, decoupled from the sampling tick** —
`ProcessNetSampler.Sample` re-diffs only when the callback's frame version advances and
HOLDS the last rates between frames (`dt` = the frames' true arrival gap). Diffing every tick
at 0.5s alternated all-zero lists with doubled rates.

The emitted list covers EVERY walked PID (显示所有进程): traffic-active and
recently-retained ones first, the rest at 0 B/s below — so with 合并相同程序 on, a merged net
row's count is the number of RUNNING same-path instances, not just the traffic-active ones
(Idle/System/Memory Compression excluded; SRUM-unavailable still degrades to empty).

**A registration OUTLIVES its sampler — unregister on every SAMPLER rebuild, never on a mere
overlay rebuild.** `SruRegisterRealTimeStats` gives srumapi a raw pointer to a managed
callback stub. If the sampler becomes unreachable while the native registration remains, GC
frees that stub and the next SRU frame calls freed memory (`0xC0000005`, often no managed
frame). `ProcessNetSampler.Shutdown()` therefore unregisters AND roots the retired instance
for any callback already in flight.

The 2026-09-22 incident happened because every floating-mode/Explorer rebuild constructed a
new `SystemSampler` without releasing the old one. The 2026-10-17 pre-loop failure added the
same leak through `Start()` retries and once produced ~124 live registrations in four minutes;
a force-kill then wedged the engine for the rest of the boot session. These were the old
single-overlay ownership model, not permission to repeat that coupling.

**Current owner (multi-display):** `SamplingController` alone creates and retires the sampler;
`TeardownOverlay` never unregisters SRUM. `srumapi.dll` has ONE process-level module reference,
never a per-sampler `LoadLibrary`. Successful retirement unregisters once. A failed unregister
KEEPS its original handle and retries at most 3 times; if still failing, the controller stops
rebuilding rather than adding another native registration. `_keepRetired` protects the callback
stub on that failure path; it is not a license to keep creating samplers.

The same retirement STOPS `NetInfoSampler` and `ClashSampler` with stop + wake + bounded join;
a stop timeout also BLOCKS reconstruction rather than stacking a fresh poller pair. `GpuSampler.Shutdown()`
releases its three marshaling buffers and DXCore references.
`ProcessNetSampler.Retired` holds an instance only while a callback is in flight (or an
unregister failed); normal completion removes it again. Do not move shutdown back into an HWND
path or let N displays create N registrations/poller pairs.

The engine-wedge fingerprint remains useful: `SRUM 实时 API 注册成功` followed by
`SRUM 注册成功但 30 秒未收到任何帧`. A clean app restart does not clear that engine state (only a
reboot did in the incident); `SRUM 首帧已到达` is the positive proof in the log.

## 16. Wi-Fi `wlanapi` calls are on-demand, NOT per-tick

*`src/Sampling/NetInfoSampler.cs`*

They are location-sensitive and light the taskbar location indicator. The poll thread does
only location-insensitive work; Wi-Fi details are queried on panel open via
`_wifiDetailsRequested`, cached by adapter Id. Do not move wlanapi back onto the per-tick
path.

## 17. Memory breakdown = three sources, not `GetPerformanceInfo`

*`src/Sampling/MemoryDetailSampler.cs`*

`GlobalMemoryStatusEx` + NTQSI class-2/class-80; this build's offsets are documented at each
read. "(compressed)" = the "Memory Compression" process's working set, not a counter;
已缓存 = standby + modified.

## 18. Charts are hand-drawn WPF

*`src/UI/Charts/*`*

Hover = `HitTest` + a real `Popup` re-rendered per `Refresh`.

## 19. The scrolling stack

*`src/UI/Common/TouchDragScrollViewer.cs`, `SnappyScrollPhysics.cs`,
`ScrollCacheDuringTouch.cs`*

Full design: [`scroll-stack.md`](scroll-stack.md). The one rule that bites: **the nine
scrollers must set `Style="{DynamicResource {x:Type ScrollViewer}}"` explicitly** — WPF
keyless styles match `TargetType` exactly and do NOT reach derived controls, so without it
the control silently falls back to the Aero scrollbar.

## 20. Idle GC at event points only; never trim the working set

*`src/App.xaml.cs`: `ScheduleIdleTrim`, `src/Interop/SystemInfo.cs`: `TrimMemory`*

`SystemInfo.TrimMemory` runs when the last WPF/detail window closes or parks (`OnDetailHidden` / `DetailWindowUi.Closed` / `WinUiWindow` close), deferred to Background priority (the comments at the site explain why inline would be wrong). It performs ONE plain `GC.Collect` and nothing else. WinUI 3 与 iNKORE WPF 主題改採按需初始化（§72），不再於啟動期預熱。

**Never restore `SetProcessWorkingSetSize(-1,-1)` here.** Forcing every not-recently-touched
page out of the working set right after prewarm (or a close) also evicts the warm WPF
JIT/BAML/style/render pages, so the next Detail open pays soft faults and can stall briefly.
Keeping those pages resident is the point of prewarm; Windows remains responsible for normal
paging under actual memory pressure. Closing a window still drops its App references and the
rate-limited GC still collects the unreachable managed tree — this is not a hidden-window
cache.

**It must also NOT burst or wait for finalizers** (the 2026-09-22 卡死 investigation). Rapid
切换 detail 窗口 closes one popup per switch, so the old code ran a forced full GC per close;
it now refuses a second collection within `TrimMinIntervalMs` (30 s) — the log line states
the limit and the actual gap. And it no longer calls `GC.WaitForPendingFinalizers()`:
waiting meant every unreachable DirectN/COM wrapper was released ON THE SPOT while the
taskbar thread was concurrently inside its own COM calls (`Draw`), which is precisely the
window a use-after-free shows up in. Without the wait those wrappers are still released — by
the finalizer thread, in its own time, exactly as during normal operation. (The real crash
of that night was the leaked SRUM registration behind the same trigger — §15 — but this is
the same "don't force finalization under a live drawer" rule.)

**详情窗口关闭时不销毁，只为复用而隐藏（2026-11-30）。** `DetailWindowUi.Park()` 清空页面树、停掉计时器、由 host 的 `Hide()` 释放材质，只留下「一个无边框 WinUI 窗口 + 根网格 + 它的条带」；下一次点击复用它（`DetailWindowUi.cs` 的 `Park`/`CanPark`/`Retarget`，`App.xaml.cs` 的 `_spare`/`OnDetailHidden`/`DisposeSpare`）。取舍来自 A/B 量测（同一颗二进制、只差 exe 旁的 `memory-no-park.flag`，`reuse6` 剧本 6 轮，详见 `docs/memory-measurement.md` §15）：**private working set 两条路都在第 3 轮就持平**（留住 168.8 MB / 销毁 165.0 MB，留住多 3.8 MB），但销毁路径每开一次留 +45 handle、+21 GDI 物件且永不回头（6 轮 +223／+104，GDI 上限 10000/process ⇒ 约 480 次开窗后停止绘制），留住路径持平。**不要**因为「想找回那 3.8 MB」把 `Park()` 改回销毁：那是拿唯一无界的泄漏换一次性 3.8 MB。同理，别为了 RAM 去「留住页面、不清页树」——量测显示页树的暖机成本（约 +64 MB private WS）无论清不清都已付掉。

**GC 设定随 `runtimeconfig.json` 走（2026-11-26，2026-11-27 收敛成两项）。** 内存优先的设定来自 `FluentMonitor.csproj`：`ConcurrentGarbageCollection=false` 与 `RuntimeHostConfigurationOption System.GC.ConserveMemory=5`；MSBuild 把它们写进 `FluentMonitor.runtimeconfig.json`，所以发布目录**必须**带着这个文件（§70 那 17 个文件之一），漏带就静默退回默认值。第三项 `TieredPGO=false` 已在 `87604b6` 移除：六变体对照（`settle` 剧本、每变体 3 轮、`docs/memory-measurement.md` §10）里它单独开 185.4 MB，落在无设定构建自己 11 MB 的轮间波动内；从全开组里拿掉只差 1.7 MB。有效的是 `ConserveMemory=5`（结束态 191.3 → 132.8 MB）与非并发 GC（→ 160.8 MB，并且是唯一把启动 GC 次数 6/6/6 拉到 18/18/18 的）。两项都没有让 `% Time in GC` 涨超过 2 个百分点、也没有让 UI 最大停顿涨超过 20 ms。要比较引擎设定时**换 `runtimeconfig.json` 即可，不必重新编译**。除错用的量测开关是 exe 旁的 `memory-trace.flag` 文件（不是环境变量，理由同 §63），开启后 `Logger.MemorySnapshot(tag)` 在启动完成/预热完成/详情浮窗开合/设置窗开合处各记一行。**工作集修剪仍然禁止**——这条不因为「要省 RAM」而改变。反过来也量过「拆掉 Costura 内嵌」：只省启动瞬间约 50 MB 私人工作集，2 分钟后只剩 2–3 MB，30 次开合后测不出差异（`docs/memory-measurement.md` §8.1）——所以别为了内存去拆包。**预热也分两半量过（2026-11-29，`docs/memory-measurement.md` §14）**：五个页面树值 4.8 MB 闲置内存换 22.6 ms 首次点开，已去掉（`Prewarm()` 现在只做 `WinUi.EnsureStarted()`；每打开时 `MeasureTallestPageDip` 本来就要把五页建一遍）；WinUI 核心与样式那半段保留，它值 6.5 MB 换 29 ms。同一轮还试了 `ConserveMemory` 7 与 9：7 的差别在轮间波动内，9 让启动多 20 MB 而闲置无收益，所以保持 5。

## 21. 开机自启动 = a Task Scheduler logon task, never the Run key

*`src/StartupTask.cs`*

`RunLevel=HighestAvailable` from an already-elevated process is what avoids the per-boot UAC
prompt. Registered from generated XML, NOT `schtasks` switches: the defaults would kill the
app after 72h (`ExecutionTimeLimit` → PT0S) and skip auto-start on battery (both battery
flags → false). The task itself is the state — no `settings.yaml` key.

## 22. 深浅色 theme

*`src/App.xaml.cs`, `src/UI/DetailWindow.xaml.cs`, `src/UI/TaskbarWindow.cs`*

`ThemeManager.Current.ApplicationTheme` (null = 跟随系统, tracked live by iNKORE). Open
DetailWindows are repainted via the `ActualApplicationThemeChanged` hook →
`DetailWindow.ApplyTheme` → `IDetailView.ApplyTheme` (acrylic tint + tooltip/chart colors
are NOT DynamicResource-driven).

DetailWindow's root sets `Foreground` to `TextFillColorPrimaryBrush` so unset
TextBlocks/FontIcons inherit the theme (WPF's built-in default is hard Black); explicit
local values (Secondary labels etc.) still win.

**Never read the theme off `GetActualTheme(window)` on DetailWindow** — that attached
property is only pushed to IsThemeAware windows, so it reads Light forever; use
`ThemeManager.Current.ActualApplicationTheme`.

The native overlay instead tracks the SYSTEM theme itself (it sits on the taskbar, which
follows the system, not this setting): the 1s tick reads
`HKCU\...\Themes\Personalize\SystemUsesLightTheme` and `ApplyTaskbarTheme` re-tints the D2D
brushes in place (`SetColor`, no recreation) — black text on a light taskbar, white on dark,
same alphas.

## 23. Never `<StaticResource ResourceKey="…"/>`-alias a theme brush in `Window.Resources`

It snapshots the STARTUP scheme's brush instance and shadows the app-level key through every
later scheme swap — a live light→dark switch then paints new foregrounds over the frozen old
background. A fresh window parses fine, which is why "reopen fixes it". Rely on the scheme
defaults (iNKORE already maps e.g. `NavigationViewContentBackground` →
`LayerFillColorDefaultBrush` per scheme) or forward with `<DynamicResource …/>`.

## 24. 采样间隔 is not a compile-time constant

*`src/UI/TaskbarWindow.cs`: `SetSampleInterval` / `WM_APP_SET_INTERVAL`*

The taskbar timer is re-armed at runtime; rate samplers must normalize over REAL elapsed
time (NetSampler does; CPU/GPU/disk already divide by real deltas — never assume 1 tick =
1s).

## 25. Per-metric sampling switches use a mask SEPARATE from the pinned-window click mask

*`src/UI/TaskbarWindow.cs`, `src/Sampling/SystemSampler.cs`*

`TaskbarWindow._samplingEnabledMask` (bit per hit slot, `SystemSampler.Mask*`) vs
`_clickDisabledMask`: unpinning a window must never re-enable a sampling-disabled slot's
press.

A toggle pushes the mask ONCE to SamplingController and broadcasts each overlay's local mask
(the manager replays it to fresh entries). Every overlay re-lays-out/resizes over
`WM_APP_SET_METRICS`; the controller coalesces immediate re-sampling. App closes the column's
open windows on disable. Sampler configuration is replayed only when the controller itself
reconstructs a failed sampler.

A re-enabled metric **PRIMES its delta baselines for one tick** before publishing values — a
stale baseline would average the whole disabled span into one bogus tick (`SystemSampler.Sample`).

## 26. 合并相同程序 merges BEFORE the top-8 cut

*`src/Sampling/ProcessListMerger.cs`, `src/Sampling/SystemSampler.cs`*

`ProcessListMerger.MergeByPath` groups rows by exe path (path-less protected processes group
by name), sums every value field, re-ranks by the summed key, then cuts; merging after the
cut would under-count groups whose members rank below it. Off = the exact old code path (the
early `TopN` break stays).

Rows carry `ProcessInfo.Count`, shown as a "×N" tag chip in the row templates
(`TagText`/`TagVisibility` — there is no `ProcessInfo.DisplayName`). The merged row's GPU
引擎 follows its biggest member; **服务宿主 svchost.exe 不合并** — each instance hosts
different services, so they keep independent rows and their own rank, and are renamed
afterwards by `ServiceHostMap` (§26).

Plumbing: [`settings-plumbing.md`](settings-plumbing.md) §1.

## 27. svchost → 服务命名 (ServiceHostMap, applied AFTER the merge)

*`src/Sampling/ServiceHostMap.cs`, `src/Interop/ServiceControlManager.cs`*

One `EnumServicesStatusExW(SC_ENUM_PROCESS_INFO)` RPC per tick maps every running Win32
service to its hosting PID (tasklist /svc's and Task Manager's source). `SystemSampler.Sample`
then renames each final `svchost.exe` row to the single service's display name (tag 服务) or
the `-k` group name (tag 服务组) parsed off `QueryServiceConfigW`'s `lpBinaryPathName`.

**The rename must stay AFTER `ProcessListMerger`** — it exempts svchost by row name, so
renaming earlier would collapse all same-path instances into one merged row. Group-name
queries run only for multi-service rows (a handful per tick — Win10 1703+ splits most
services).

The hover 描述 is `QueryServiceConfig2W(SERVICE_CONFIG_DESCRIPTION)` + `SHLoadIndirectString`
for "@…" indirect strings, lazily resolved ONCE per service on the UI thread
(`ProcessListTip`), never per tick. The chip hugs the name's end via
`src/UI/Common/FollowTagPanel.cs` (chip measured first, name ellipsizes into what remains — a
fixed MaxWidth would trim untagged rows early).

## 28. 磁盘/GPU 显示方式

*`src/Sampling/DiskSampler.cs`, `GpuSampler.cs`*

The headline (overlay slot + detail header/chart) is 平均 / 最高利用率 / 特定设备 per
`AppSettings.DiskDisplay` (null = 平均) / `GpuDisplay` (null = 最高 — Task Manager's sidebar
rule), plus the specific pick (`DiskDisplayIndex` = the PhysicalDrive N; `GpuDisplayIndex` =
the "GPU N" tab number — both can shift when the device set changes, and both are kept when
the mode leaves Specific so switching back restores them).

A missing specific device falls back to the metric's default aggregate (disk → the remaining
disks' mean, GPU → the remaining adapters' max) — the pick survives, and its own values
resume when it returns. The samplers query EVERY device each tick regardless (the per-device
tabs need them all) — the mode only picks the headline, and a mode/index change clears the
history so the chart never mixes semantics.

The settings pickers' items come from `LatestSnapshot.Disks`/`Gpus` (empty while that
metric's sampling is off → a （未连接） placeholder item keeps the stored pick visible).
Plumbing: [`settings-plumbing.md`](settings-plumbing.md) §3.

## 29. 网络适配器

*`src/Sampling/NetSampler.cs`*

`AppSettings.NetAdapterId` (a `NetworkInterface.Id` GUID; null = 自动, the sampler's
max-cumulative-traffic Up/non-virtual pick) + `NetAdapterName` (display-only, for the
picker's （未连接） placeholder).

A pinned adapter is used while present AND Up — **the virtual-adapter filter is NOT applied to
an explicit pick** (it is how the user watches a VPN). Gone/down falls back to 自动, probed
every 30 ticks so it resumes when back, and silent-for-30s never re-selects a pinned adapter
(auto mode keeps the old silent reselect). Plumbing:
[`settings-plumbing.md`](settings-plumbing.md) §4.

## 30. 公网 IP 开关

*`src/Sampling/NetInfoSampler.cs`*

`AppSettings.PublicIpEnabled` (null = 开, 仅写关闭态) gates ALL of NetInfoSampler's
public-internet traffic: the what-is-my-ip HTTP lookups (v4 + v6) AND the 公网延迟 ICMP probe
(target www.baidu.com — a hostname, DNS-resolved inside `Ping.Send` on the poll thread; the
LAN-only 本地延迟 gateway ping is unaffected).

Off: the poll thread drops its cached address and resets the next-try timestamp, so the
panel's 公网 IPv4 / 公网延迟 cells go "—" / the v6 row collapses on the next tick, and
re-enabling fetches immediately instead of waiting out the refresh cadence. Plumbing:
[`settings-plumbing.md`](settings-plumbing.md) §5.

## 31. Clash/Mihomo 代理流量

*`src/Sampling/ClashSampler.cs`*

`ClashSampler` REST-polls the external-controller `GET /connections` at ~1s on its own
background thread (the NetInfoSampler pattern). The data is equivalent to sparkle's WS
`/connections` push — the same cumulative-counter snapshot — but REST avoids
reconnect/fragmentation and needs **zero new NuGet packages**: net48 ships `HttpWebRequest` +
`DataContractJsonSerializer` (the latter needs only the framework reference
`System.Runtime.Serialization`, so Costura is unaffected).

Rate = per-connection-id diff of cumulative bytes ÷ measured interval (sparkle's original
algorithm), aggregated by `metadata.processPath`; with `find-process-mode=off` every
`processPath` is empty → the whole thing publishes empty.

These rows are **appended as standalone rows** after `ProcessNetSampler.Sample` (per the
user's requirement: no de-dup, no summing — they coexist with same-path SRUM rows), and
`ProcessListMerger` exempts them solo (same as svchost). Row tag "Clash"
(`ProcessInfo.ViaClash`, highest `TagText` priority; the row's `Pid=0` makes it naturally
immune to `ServiceHostMap`'s PID lookup).

Requests set `req.Proxy = null` explicitly — the user very likely has a system proxy
configured, and the request must never be routed back through the proxy to reach the local
core. The secret goes out as `Authorization: Bearer`.

Polling failures: ≤5 keep the last publish, after that it zeroes; an address/secret change
resets the diff baseline. The settings card's **测试连接** button calls
`ClashSampler.TestConnection` (a one-shot `GET /version` on `Task.Run`, off the UI thread;
an empty address probes the default one, matching what the poller actually uses; 401 →
认证失败, timeout / refused connection get their own Chinese reasons, and the result line is
colored with `SystemFillColorSuccess`/`CriticalBrush`). Plumbing:
[`settings-plumbing.md`](settings-plumbing.md) §6.

## 32. DISPOSE the back-buffer wrappers before `ResizeBuffers`

*`src/UI/TaskbarWindow.cs`: `ResizeBackBuffer`, `RenderState`*

DXGI rejects it with `DXGI_ERROR_INVALID_CALL` while any reference to a back buffer is alive,
and a DirectN wrapper releases only on Dispose/finalization. GC timing is not a plan: under
Debug JIT a `Start()`-local wrapper stayed rooted forever (the message loop never returns)
and bricked the D2D target on the first resize — the 2026-07-30 crash.log flood.

All resizes go through `ResizeBackBuffer`; the wrappers live on `RenderState`, never in
locals. `SetTarget(null)` alone drops only the context's reference.

## 33. 版本号有两个属性，各自负责一件事；启动时的更新检测已移除

*`src/VersionInfo.cs`、`FluentMonitor.csproj`、`tools/pack.ps1`*

**`<Version>` 必须四段数字**（`2027.11.18`）：SDK 用它生成 `AssemblyVersion` / `AssemblyFileVersion`，
Win32 资源编译器不接受 `2027.11.18.BM` 这种尾段（会 `CS7034`）。**对外的版本串放
`<InformationalVersion>`**（`2027.11.18.BM`）：SDK 在该属性显式设置时原样使用，`VersionInfo.Current`
（关于页）读它，`tools/pack.ps1` 拿它当产物名，`release.yml` 的 tag 校验接受两者之一。
`<IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>`
必须保留，否则 CI 会把 commit hash 拼到版本串尾巴。完整发布流程（打包、签名、CI 步骤、失败模式）：
`docs/release.md`。

2026-11-18 按用户要求删除了整套「检查更新」：`UpdateChecker.cs`、`UpdateAvailableDialog`、
设置 → 通用 的开关与更新源、`updateCheckEnabled` / `updateSource` / `ignoredUpdateVersion`
三个 yaml 键以及对应的本地化 id。**启动路径上不再有任何对外网络请求**；`<Version>` 与发版
tag 的一致性校验仍由 `release.yml` 负责。

## 34. net48's `Run.Text` is not a dependency property

*`src/UI/Details/RamDetailView.xaml.cs`*

A `{Binding}` on a `Run` throws `XamlParseException` at startup. Named Runs are set in code;
DataTemplates use two TextBlocks.

## 35. A lost D3D device is a RECOVERABLE condition, not a crash

*`src/UI/TaskbarWindow.cs`: `Draw`, `IsDeviceLost`/`DeviceGone`/`OnDeviceLost`,
`CreateDeviceResources`/`ReleaseDeviceResources`/`RecoverDevice`, `ResizeBackBuffer`*

The report (2026-08-08, 崩溃报告 #1..#25 — one per tick, `WndProc msg=0x113`): a GPU driver
update removed the device under the running overlay, every tick's `Draw` threw
`Win32Exception … 存在可以恢复的演示错误 (D2DERR_RECREATE_TARGET)` at `EndDraw`, and the
WndProc guard funnelled each one into `CrashReporter` — a crash dialog per second for a
condition D2D itself calls recoverable.

Two separate defects, both fixed here:

1. **The code was unreadable by the time it was an exception.** `ctx.EndDraw()` is DirectN's
   *throwing* extension: it raises a `Win32Exception` whose HResult is E_FAIL (`0x80004005`) —
   the actual `D2DERR_RECREATE_TARGET` is gone, so no handler can separate a driver update
   from a real bug. `Draw` and `ResizeBackBuffer` now call the raw interface
   (`ctx.Object.EndDraw(IntPtr.Zero, IntPtr.Zero)`, `s.SwapChain.Object.Present(0, 0)`,
   `…ResizeBuffers(…)`), classify the HRESULT themselves, and only `ThrowOnError()` on
   anything that is *not* a device loss (a genuine `DXGI_ERROR_INVALID_CALL` still reaches the
   crash log — that path is what found the 2026-07-30 resize bug). Classification is the known
   D2D/DXGI codes plus a catch-all `ID3D11Device::GetDeviceRemovedReason()` probe
   (`DeviceGone`) — D2D answers `D2DERR_WRONG_STATE` once `BeginDraw` has already failed on a
   removed device, and a failure that arrives as an exception has no HRESULT left at all.

2. **Nothing could rebuild the pipeline.** Every device resource lived in `Start()` locals or
   on `RenderState` with no construction path other than `Start()` — and `Start()` only runs
   again after the *window* dies (explorer restart), so a lost device meant a dead overlay
   until the user restarted the app. The pipeline now lives entirely on `RenderState` and is
   built by `CreateDeviceResources(s, hwnd, w, h, dpi)` — the **only** construction site,
   called by `Start()` and by `RecoverDevice`. A loss latches `RenderState.DeviceLost`
   (`OnDeviceLost`, logged once), `Draw` early-returns, and the 1s tick calls `RecoverDevice`:
   release → recreate → re-tint brushes → redraw. Window, taskbar embed, sampler and geometry
   all survive, so recovery is one frozen frame instead of the explorer-restart dance. Failure
   is expected while the driver is still coming back (the machine may sit on the basic display
   driver mid-install): the latch stays set and the next tick retries, logging the full stack
   on attempt 1 and then every 30th attempt. `Start()`'s own creation is wrapped the same way —
   a failed init enters the message loop with the loss latched rather than throwing the window
   away.

Non-obvious pieces, each verified against a forced loss (a temporary test hook, since a driver
update can't be staged):

- **`IDCompositionTarget`/`IDCompositionVisual` must be released deterministically** —
  `Marshal.FinalReleaseComObject` in `ReleaseDeviceResources` (`ReleaseRcw`). DirectComposition
  keeps the HWND bound to its target until the target OBJECT dies, and since DirectN generates
  no `IDisposable` wrapper for either interface, nulling the field only makes the RCW
  *collectable*: the rebuild then fails with `DCOMPOSITION_ERROR_WINDOW_ALREADY_COMPOSED`. The
  first in-place recovery attempt hit exactly this.
- **`ResizeBackBuffer` early-returns while `DeviceLost`** but its callers still record the new
  size/DPI — `RecoverDevice` builds the swap chain from those fields, so a DPI or layout change
  during the outage is deferred, not lost. `HandleDpiChange`'s `SetDpi` and the four
  `s.DComp.Object.Commit()` sites are `?.`-guarded because `ReleaseDeviceResources` nulls every
  pipeline field (which is also what makes them safe mid-rebuild).
- **The DirectWrite formats are device-INDEPENDENT** (they come from the DWrite factory) and
  are deliberately NOT part of the pipeline: `CreateDeviceResources` never touches them.
- **`WM_DESTROY` tears down through the same `ReleaseDeviceResources`**, so a window destroyed
  mid-rebuild (explorer restart) or after a failed init releases whatever exists; the state is
  stashed on the HWND *before* the pipeline is built precisely so that path is reachable.

## 36. 悬浮模式 — the same window, detached

*`src/UI/TaskbarWindow.cs` (`SetFloatingMode`, `Start`'s `floating` branch, `ApplyFloating*`,
`FloatingReposition`, the `WM_LBUTTON*` drag), `src/Interop/WindowBackdropInterop.cs`,
`src/App.xaml.cs`, `src/UI/Settings/SettingsWindow.xaml(.cs)`*

设置 → 外观 → 悬浮模式 turns the overlay into a free-floating desktop widget: **no
`SetParent`**, the taskbar keeps no copy, and the same window class, layout, drawing,
hit-testing and sampler are reused — only the background is added. Drag it anywhere (a drag is
not a click: the press only opens a popup if it never left a 4-DIP threshold), and the new home
goes to `settings.yaml` (`floatingX`/`floatingY`, screen px, written from the drag-end callback).

**The widget's body is its own drawn CARD, and that is a measured decision.** It began as the
DetailWindow's material: `WindowBackdropInterop.SetAcrylic` is the *same* accent call
FluentWpfCore's `WindowMaterial(UseWindowComposition=True)` makes for the popup
(`SetWindowCompositionAttribute` + `ACCENT_ENABLE_ACRYLICBLURBEHIND`) with the *same* tint
constants, verified against the popup with a checkerboard probe + BitBlt statistics (both land
on p50 224 / p90 226 while the raw pattern shows edge energy 22.2 → widget 4.8). The reported
*"悬浮窗口四周的阴影"* ended it: the blur is drawn by DWM BEHIND the window and can only be
SHAPED by DWM's corner-rounding opt-in (`DWMWA_WINDOW_CORNER_PREFERENCE = ROUND`) — and that
opt-in is what makes the system draw this frameless popup as a *framed* window, border and
**drop shadow** included. Three live probes settled it on 26200: `DWMWA_BORDER_COLOR =
DWMWA_COLOR_NONE` takes the 1px outline but not the shadow (checked by eye); `DWMWA_NCRENDERING_POLICY = DWMNCRP_DISABLED`
plus `SWP_FRAMECHANGED` changes nothing at all; and the rounding preference itself, set to
`DONOTROUND`, removes the shadow AND the rounding together. Rounding it ourselves is no way out
either: `SetWindowRgn` with a rounded region (verified with `WindowFromPoint` — the corner
pixels stop belonging to the widget) DOES clip the overlay's own D2D output (the hover fill came
out rounded, and a 40px test radius made it obvious) but leaves the blurred backdrop square.
So the widget paints the material's TINT itself — the same shared constants at the same 0xCC
alpha, no blur — the frame stays off (`SetCardFrame`), and the corners come from the region
(`SetRoundedRegion`, radius = the drawn radius + slack, change-gated per tick). The 1px outline
that DWM painted as part of that frame and took away with it is now **drawn by the overlay
itself** (`CardBorderWidthDip` in the card pass, alphas in `WindowBackdropInterop`) — a self-drawn
edge cannot drag the shadow back in, which is the whole point of not asking DWM for a frame. The
modern `DWMWA_SYSTEMBACKDROP_TYPE` path was already rejected on measurement — flat solid for a
never-activated `WS_EX_NOREDIRECTIONBITMAP` window (numbers at the code site).

Six things this had to get right, each found by verification rather than reasoning:

1. **The form is creation-time state and floating stays a SINGLETON even with N taskbar
   overlays.** Parent, ex-style and backdrop are fixed at HWND creation. The manager stops every
   embedded entry before creating the floating one, and restores the selected embedded set on the
   way back; it never broadcasts “become floating” to N windows. `ConsumeQuickRestart()` keeps
   the intentional rebuild backoff short.
2. **`WS_EX_TOPMOST` is decided at creation.** It rides in `WS_EX_COMPOSITE_EX`, and *demoting*
   on the first tick would show the widget above every window for up to a second — so
   `置顶显示` off clears the bit in the ex-style before `CreateWindowExW`. *Promoting* later is
   subject to the foreground lock (§7), hence `ApplyFloatingTopmost` verifies and the tick
   re-asserts (idempotent: one `GetWindowLongPtr`).
3. **The widget needs its own popup edge.** `GetTaskbarEdge` recognises the floating form by
   `GA_ROOT == overlay` (note: `GetParent` returns 0 for the reparented popup form — `GA_PARENT`
   is the one that follows the link) and then picks the roomier side, so the flyout opens below
   a widget in the upper half and above one near the bottom, using DetailWindow's two existing
   growth modes.
4. **置顶显示 OFF must be ACTIVATABLE** — the one exception to the no-focus-steal rule (§6).
   Windows keeps the FOREGROUND window at the top of the non-topmost band, so a click can only
   bring the widget back above the app the user is working in by ACTIVATING it; with
   `WS_EX_NOACTIVATE` (and `MA_NOACTIVATE`) it stayed buried for the rest of the session —
   the reported *"取消置顶后窗口始终在最下面，即使点击窗口也不会覆盖在他之上的窗口"*. So that
   form drops `WS_EX_NOACTIVATE` at creation and answers `MA_ACTIVATE`; an explicit
   `HWND_TOP` was tried first and is **silently clamped** while another window holds the
   foreground (measured with a cover window activated over half the widget: the covered half
   kept belonging to the cover), and it turned out to be unnecessary — activation alone raises
   it (re-measured with the raise disabled). The live 置顶显示 toggle moves both ex-style bits
   (`ApplyFloatingTopmost`). Consequence to know about: a fully covered non-topmost widget can
   not be clicked back at all (it has no taskbar button) — Win+D or an app restart brings it
   back, and the settings card says so.
5. **The widget draws edge-to-edge.** `DrawHorizontal` insets its content vertically
   (`pad`) because a taskbar form's window IS the whole band — the pad is what keeps the
   hover fill and the hairlines off the band's edges. The floating widget has no band: its
   window edge is the content edge, and since the fill already ran edge-to-edge
   *horizontally* (a group's left/right edges are the window's), the same pad read as the
   reported *"左右边缘没有间隙，但是上下有明显的间隙（hover 的变色覆盖不到）"*. The pad is
   therefore 0 in the floating form (the constant, and why the mid line is unaffected, are
   at the code site); the row heights grow by that much, so 悬浮模式's rows are slightly
   taller than the taskbar form's. Follow-up from the same report: **the fill is a plain
   rect there** — with the fill flush to the edge, the 6 DIP radius carved visible arcs out
   of it where it met the top/bottom edges. The widget's own corners still read as rounded,
   because the rounded WINDOW REGION clips the fill at the window (the same radius the card
   is drawn with), so the outer corners follow the widget instead of an arc. The taskbar
   forms keep the radius: their fill floats inside the band, where the rounding is what
   makes it read as a taskbar item.
6. **The widget and its detail windows move as a pair — except when the widget dodges.** The
   popup is placed against the widget (`GetTaskbarEdge` picks the roomier side) and is then CLAMPED into the monitor work
   area — so on a screen too short to hold it beside the widget it lands *on* the widget, and
   pinning grows it further (the band shifts the window up by its own height). The placement is
   not retried; instead the widget steps aside. App publishes the open detail windows' HWNDs
   (`SetFloatingKeepOut` → `WM_APP_SET_FLOAT_KEEPOUT`: open/close/pin/unpin and every
   `SizeChanged`/`LocationChanged`, coalesced onto one Background-priority push — a synchronous
   push on the close of a column TOGGLE would send the widget home for the few ms before the
   replacement popup opens, a visible blink), while the RECTS are read on the taskbar thread, so
   "same windows, one moved/resized" needs no separate notification and the tick re-derives
   anyway. `ComputeFloatTarget` then picks the position every tick and every push, in this
   order: **home**, if no open window covers it (the "关闭/取消固定后归位" half); otherwise
   **stay exactly where it is**, if no window covers its current spot; otherwise **step
   vertically clear** of the windows covering either spot (nearest side that fits the work area,
   8 DIP of daylight, X untouched). The middle rule is load-bearing, and it took a report to
   find: the popup is placed clear of the widget's **live** rect while the home stays put, so
   deriving *every* open from the home alone re-reads a popup that still clips a few px off the
   home (it was placed clear of the DISPLACED widget, not of the home) — the reported
   *"反复切换 detail 后悬浮窗不停向一侧移动"*, one step per column switch until it hit the screen
   edge. Equally load-bearing: a dodge is never written back as a home (that is `_floatingX/Y`,
   moved only by a drag), which is what makes going back need no bookkeeping, and `Start`
   records the spot it computes as the home (left at `-1`, the derivation would measure from the
   LIVE position and ratchet the same way). A HELD button suspends the derivation — the drag
   writes the live position straight from the cursor and only publishes the new home on release.

   The other half of the pairing: while the user drags the WIDGET, the detail windows travel
   with it. The taskbar thread reports every step of the drag (`FloatingDragged`, in the same
   physical px the window itself was moved by — clamp included) and App hands it to every open
   detail window (`DetailWindow.FollowFloatingDrag`), which moves by `GetWindowRect` + a raw
   `SetWindowPos` in that same currency and clamps itself into its own work area. Two things
   that must stay true: it is a DRAG-only report (a dodge is the one widget move that must not
   carry them — that move exists to separate the two), and a pinned window's saved pre-pin spot
   (`_prePin*`, restored on unpin) shifts by the same delta, or unpinning would land the flyout
   back where the widget used to be. With out-of-bounds OFF, a formation pushed against an
   edge deforms there and keep-out settles after the drop; ON removes the widget's ordinary
   clamp, while detail windows still keep their own work-area clamp.

**Home validity and out-of-bounds (current):** `FloatingX/Y` are a nullable pair with an
independent `_floatingHomeValid`; negative coordinates are VALID, including left/top monitors.
Start selects the work area nearest the saved home instead of the primary taskbar. Creation,
ordinary dragging and ordinary `FloatingReposition` clamp only when
`FloatingAllowOutOfBounds == false`. Turning the option off clamps live position AND home and
persists that normalization once; a slide/dodge still never writes home.

**透明度 (设置 → 外观 → 悬浮模式 → 透明度)** is brush-alpha scaling in `ApplyTaskbarTheme`,
NOT `WS_EX_LAYERED`/`SetLayeredWindowAttributes`: the widget is a DComp-bound flip-model
swap chain, where DWM's layered-window alpha is not a supported combination, while scaling
the alphas of the brushes the pass already owns is deterministic, free, and rides every
existing re-tint path (live update message, the tick's theme flip, device recovery — all of
them call `ApplyTaskbarTheme`, which reads `_floatingOpacity` through `s.Floating`, so
nothing new had to be plumbed per path). Scope — BACKGROUND-only, settled over two wrong
first cuts: the card's alpha IS the value (cut one scaled the popup tint's 0xCC on top of
it, so even 100% read as translucent; the see-through tint look is still reachable at 80%
on the slider), and the card's outline scales with it, while the TEXT, labels,
hover/selection fills and separators keep their FIXED alphas (cut two faded the text with
the card and mid-range numbers washed out — the user's rule: 文字不要有透明度; fixed fills
also keep the hover feedback from vanishing exactly when the widget is subtle). The card
RGB stays the popup's tint (`CardRgb*`); `CardAlpha` remains the POPUP's constant,
untouched. The floor is 0.2 (`SetFloatingOpacity` clamps) — it keeps a hint of card
grounding the solid text. The taskbar-embedded forms keep `k = 1` — they must match the
opaque taskbar surface. The slider is settings-page only: a percent value has no
right-click-menu shape, and the menu's `Opened` re-read rule doesn't apply to it.

Verified end-to-end on 26200 by driving the real UI (right-click → 设置 → switches) with UI
Automation: blur/tint/text/corners, drag = move + persist + no popup, 置顶显示 on/off live,
模式 flip re-embedding into `Shell_TrayWnd` and returning to the remembered position, and
taskbar mode unchanged.

That run predates the rule in [`AGENTS.md`](../AGENTS.md) ("Build & run" — **UI testing, automated
driving included, is the USER's job**). The findings stay here as the record of why this code is
shaped the way it is; the method is not an instruction to repeat — UI-observable questions go to
the user as a short checklist.

## 37. A native crash is INVISIBLE to every managed handler — CrashTrace is the only record

*`src/Interop/CrashTraceInterop.cs` (VEH + message ring + step markers),
`src/UI/CrashReporter.cs` (installs it), `src/UI/TaskbarWindow.cs` (the ring/step call sites),
`src/App.xaml.cs` (`CheckOverlayHealth`), `src/Sampling/SystemSampler.cs` (`Timed`)*

The 2026-09-22 卡死 (a ~30 s freeze of a live process — 0 CPU, no messages, no log line, then a
silent recovery) produced **nothing** in the app log, because the crash was a native
`0xC0000005` raised in JIT/stub code: .NET 4+ does not deliver corrupted-state exceptions to
managed catches, so `AppDomain.UnhandledException`, the `Dispatcher` hook and the WndProc catch
all stayed silent — the only trace was an Application Error event and a WER dump (which is also
what froze the process: WerFault suspends it, dumps it, and a *reflection* of it appears as a
second `FluentMonitor.exe` process with 0 CPU whose parent is the app — that reflection is NOT a
second instance, do not chase it). What finally named the bug:

1. **`CrashTrace`'s vectored exception handler** (`logs/native-crash.log`, its own file, plain
   `File.AppendAllText` — never `Logger`: the fault may be inside the logger holding its lock).
   It runs before SEH on the faulting thread and records the exception code, the faulting address
   with module/offset, the access type + touched address, the registers (`Rcx` = first argument),
   a raw stack scan of plausible code addresses, and a best-effort managed stack. It returns
   `EXCEPTION_CONTINUE_SEARCH`: pure observation, Windows keeps handling exactly as before.
   Throttled to 4 records per run, and it filters by exception CODE — managed exceptions travel
   as `0xE0434352` and would otherwise drown it.
2. **The message ring** (`NoteMessage` at the top of WndProc) and **step markers**
   (`NoteStep`, called by every `Timed` sampler step, the tick's phases and the `Start()`
   steps — the NAMES only, no timings): a fault inside the dispatch path leaves no managed frame
   to read and a JIT frame cannot be unwound, so "what was this thread doing" has to be recorded
   as it goes. Both are one array/field write — no allocation, no lock, no logging.
3. **The UI-thread watchdog** (`App.CheckOverlayHealth`, every 2 s): a stalled tick and a
   vanished overlay HWND are the two states the taskbar thread cannot report itself. It logs the
   episode's start and end (`覆盖层心跳停滞/恢复`, `覆盖层窗口已消失…`), which is what bounded
   every stall to the WER window and caught the window-gone zombie.
4. **The sampler's slow-step log** (`采样慢步骤`, `SystemSampler.Timed`): fires only when a step
   exceeds 150 ms, so the hot path stays silent while a stall still leaves the offending step's
   NAME behind (a USB disk that slept inside `IOCTL_DISK_PERFORMANCE` is the known suspect).
   The `Start()` per-step MILLISECOND timings that lived here during the hunt are gone: only the
   phase names remain (they feed the ring), and the baseline those timings produced is kept as a
   comment at window creation (D3D/D2D/DComp ≈ 0.5 s, everything else single-digit ms).

Two more things that belong to this mechanism: the WndProc catch does **not** try to handle a
corrupted-state exception — .NET never delivers those to a managed catch, so there is nothing to
catch there and the VEH record is the only account of such a fault. And
`HKLM\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\FluentMonitor.exe` may be
configured to keep mini dumps in `logs/dumps` (a machine-level debugging aid, not part of the
app's contract — safe to delete; there is no debugger on this machine, so the VEH record is what
is actually readable).

## 38. 贴边隐藏 — the dock is DERIVED from the home, and the slide owns the position

*`src/UI/TaskbarWindow.cs` (the `FloatEdge*`/slide helpers after `ClampFloatingToWorkArea`,
`FloatingReposition`, the `WM_LBUTTON*`/`WM_MOUSELEAVE`/`WM_APP_DESELECT`/
`WM_APP_SET_FLOAT_EDGE_HIDE` handlers, `Start`'s `floatDockEdge`), `src/App.xaml.cs`,
`src/UI/Settings/SettingsWindow.xaml(.cs)`*

设置 → 外观 → 悬浮模式 → 贴边隐藏 (also the right-click menu's checkable): a widget dropped
within **8 DIP** of its monitor work area's **左/右/上** edge docks there and slides out, leaving
**8 DIP** of card visible; hovering the strip slides it back out (peek), the mouse leaving slides
it away again. The bottom edge is deliberately not dockable — the taskbar lives there.

The shape to hold onto:

1. **The dock is derived state, never stored.** `FloatEdgeOf` uses ABSOLUTE distance ≤8 DIP
   (left/right before top), so a far negative out-of-bounds home is not accidentally docked.
   It is evaluated at drag end, the settings/menu toggle and `Start()` (a docked home reopens
   hidden). The drag-end callback persists the DROP position untouched; the dock itself is
   derived, while the separate out-of-bounds setting only controls ordinary clamping. The
   hidden rest is recomputed from the edge every tick (`FloatHiddenPos`), and a drop away from
   every edge releases the dock. `FloatingHomeWorkArea` resolves the monitor from the HOME POINT
   for drop/toggle, hidden rest, peek and dodge — NEVER the live rect. At a shared monitor edge,
   hiding leaves most of that rect on the neighbour; `MonitorFromWindow` would therefore re-dock
   to the neighbour's FAR edge on the next tick (2026-10-29: primary right 2560, hidden x 2548 →
   secondary right 5110). Ordinary dragging and undocked positioning still use the HWND.
2. **The slide is a first-class owner of the position.** `FloatingReposition` early-returns
   while a slide is in flight AND while a button is held — the press half matters because a
   press on the hidden strip lives OUTSIDE the work area until the drag threshold passes, and
   the reposition clamp would otherwise yank the widget in from under the pointer mid-press.
   A slide is the widget's OWN move, like the dodge: it never reports `FloatingDragged` (the
   detail windows must not follow a hide/peek) and never writes the home. The animation is a
   10 ms `WM_TIMER` step (`StepFloatSlide`, ease-out: a third of the remaining distance, 2px
   floor — ~100–150 ms typical), killed on completion/press/destruction. At a monitor seam the
   home work area is also a CLIP: `FloatingVisibleClip` intersects the live rect with it in
   window-relative coordinates, and `WindowBackdropInterop.SetRoundedRegion` ANDs that rectangle
   with the rounded region at creation, every slide step and every reposition. Otherwise the
   hidden body remains plainly VISIBLE on the neighbour even when its coordinates stay stable.
   A press removes the clip for dragging; `CursorOnFloat` tests only the visible intersection so
   the clipped-out neighbour rect cannot disarm the peek.
3. **The hidden rest suppresses the dodge** (`ComputeFloatTarget` is not even consulted): an
   off-screen widget has nothing to keep clear of, and a pinned window parked on the strip
   must not walk it along the edge. A PEEK derives the normal target (dodge included — a
   pinned window may have parked on the home while the widget was away), and `WM_MOUSELEAVE`
   re-hides it — suppressed while a column is selected (its flyout is why the widget is out);
   the flyout's close (`WM_APP_DESELECT` → `TryRehideFloat`) re-hides once the cursor is
   elsewhere.
4. **The peek is armed, not naive.** Docking is done with the cursor INSIDE the widget, and it
   can land exactly on the exposed strip — the first stray mouse move there would pop the
   widget straight back out. So the end of a hide slide arms the peek only when the cursor is
   NOT on the widget (`FloatPeekArmed`); a cursor that docked onto the strip stays disarmed
   until one `WM_MOUSELEAVE`. A region change can ALSO synthesize that message under a stationary
   cursor (the 2026-10-29 40–90 ms peek cancellations), so re-hide now requires `CursorOnFloat` —
   the VISIBLE clip — to be false; re-arming on either kind of leave remains safe.
5. **A press during a slide is not a click.** The press snaps the slide to its target first
   (`FinishFloatSlide` — the grab offset needs a stable position) and flags `FloatSwallowClick`:
   the widget was still moving under the cursor, so the slot the release lands on is not the
   one the user aimed at. Dragging out of the hidden strip works — with out-of-bounds OFF the
   drag clamp follows the grab point into the work area (ON leaves the drop position alone),
   and the drop re-evaluates the dock (pull past `EdgeSnapDip` inside to release).
6. **Side taskbars (Win10-only, deprioritized)**: the edges are the WORK area's, so docking at
   an edge that the taskbar occupies slides the widget under it; with 置顶显示 on the strip
   then draws over the taskbar. Accepted — Win11 (the supported platform) has no side taskbars.

The card greys out outside the floating form (`FloatingEdgeHideCard`, the `FloatingTopmostCard`
rule), the menu item mirrors it with the same `Opened` re-read, and an open settings page is
pushed back via `SyncFloatingEdgeHide`. Verified live: dock left/top, peek/re-hide cycles,
drag-away release, re-dock from peek, and a clean log throughout.

## 39. 全屏时隐藏 — the probe owns VISIBILITY, never the position

*`src/UI/TaskbarWindow.cs` (`FullscreenAppOnScreen`, `UpdateFullscreenHide`, the tick's
floating block, `FloatingReposition`'s `dockedRest`/`hiddenRest` split, `Start`'s
`bornFullscreenHidden`), `src/Interop/ShellInterop.cs` (`SHQueryUserNotificationState`),
`src/Interop/WindowBackdropInterop.cs` (`DwmGetWindowAttribute`), `src/App.xaml.cs`,
`src/UI/Settings/SettingsWindow.xaml(.cs)`*

设置 → 外观 → 悬浮模式 → 全屏时隐藏 (also the right-click menu's checkable): a fullscreen app
in the FOREGROUND on the widget's own monitor (borderless-windowed game, F11 video,
slideshow) hides the widget until the foreground stops being fullscreen. A **maximized**
window never counts — that is the whole reason the probe reads
`DWMWA_EXTENDED_FRAME_BOUNDS` (`WindowBackdropInterop`): the VISIBLE bounds stop at the work
area, while `GetWindowRect` overshoots the monitor by the invisible resize borders and would
make every maximized window read as fullscreen. (The no-DWM fallback keeps the raw rect but
skips `IsZoomed` windows for exactly that reason.) The one case a rect probe cannot see is
EXCLUSIVE-D3D fullscreen — the swapchain bypasses DWM, so the window rect is unreliable —
and that is what `SHQueryUserNotificationState`'s `QUNS_RUNNING_D3D_FULL_SCREEN` covers,
gated to "the game's window is on the same monitor" so a game on another screen leaves this
one's widget alone. Excluded up front: our own process's windows (the pinned detail popups
are topmost; 设置 maximized must not count) and the desktop — clicking it makes
`Progman`/`WorkerW` the foreground window with a rect that IS the whole monitor. Any query
failure fails open (the widget stays visible).

The rules that keep it from tangling with everything else that owns the widget:

1. **Hiding is `SW_HIDE` and only `SW_HIDE`.** No slide (a slide to some edge would crawl
   across the screen during the game's opening frames), no dodge, no home write-back — the
   probe is a THIRD owner beside the dodge and the slide, and it owns visibility alone.
   `UpdateFullscreenHide` calls `ShowWindow` on the state TRANSITION only (`SW_HIDE` in,
   `SW_SHOWNOACTIVATE` out) and logs that transition once (per-tick paths never log, §5).
2. **A hidden widget is an INVISIBLE running one, not a parked one.** Timers fire on hidden
   windows, so the tick, the watchdog heartbeat (`LastTickTickCount`) and the sampling all
   continue — App's zombie check keys on `IsWindow`, never visibility — and the charts come
   back with continuous history. `FloatingReposition` keeps maintaining the position (home,
   clamped only when out-of-bounds is OFF, plus docked hidden rest) while hidden. Do NOT pause the timer or skip the heartbeat stamp while
   hidden: that would trip the "覆盖层心跳停滞" watchdog within ~4 s.
3. **The dodge is suppressed while hidden** — `FloatingReposition`'s `hiddenRest` is
   `dockedRest || FloatFullscreenHidden`, the same rule as the docked rest: an invisible
   widget has nothing to keep clear of, and recovery must land on the home. Note the split:
   only `dockedRest` feeds `FloatHiddenPos` — that helper's edge-0 fallthrough would treat a
   fullscreen-hidden un-docked widget as a TOP dock.
4. **A held button defers the hide** (`want && FloatPressed` returns): the drag keeps
   writing the position from the cursor, and the widget must not vanish out from under an
   in-progress press. The next tick re-probes. The SHOW direction never waits — restoring
   over a live press is harmless.
5. **`Start()` opens born hidden when a fullscreen app is already in the foreground** (the
   flip happened mid-game, explorer restarted mid-game): creation already leaves the window
   hidden, so `Start` simply skips its `ShowWindow` and pre-matches
   `FloatFullscreenHidden` — no one-frame flash over the game, no duplicate transition log.
   The same shape as a docked home reopening hidden (§38).
6. **Peek/click machinery is untouched by design.** A hidden window receives no mouse
   input, so no peek can fire while hidden; on recovery the window reappears wherever the
   tick had kept it (home or docked hidden rest — the strip then peeks as usual).

The toggle handler (`WM_APP_SET_FLOAT_FULLSCREEN_HIDE`) just runs the probe once — ON with
a fullscreen foreground hides immediately, OFF restores unconditionally — and the tick
carries it from there. The card greys out outside the floating form
(`FloatingFullscreenHideCard`), the menu item mirrors it with the same `Opened` re-read,
and an open settings page is pushed back via `SyncFloatingFullscreenHide`.

## 40. Win10 的 DetailWindow：无亚克力，`AllowsTransparency` 分层窗口 + 自绘圆角卡片

*`src/UI/DetailWindow.xaml.cs`（ctor 的 Win10 分支、`ApplyTheme`、`ShowColumn` 末尾的重呈）*

症状（2026-09-29，Win10 实机）：detail 弹窗打开后顶部静态内容（"CPU" 标题、图标、pin 按钮）
经常缺失，有时整窗空白，要等下一次采样刷新后动态内容才出现；且窗口始终是直角。

根因有两层，都在 Win10 特有的 accent 路径上：

1. **首帧被 DWM 丢掉。** FluentWpfCore 的 `WindowMaterial` 在 `SourceInitialized` 就一次性调
   `SetWindowCompositionAttribute(ACCENT_ENABLE_ACRYLICBLURBEHIND)` + 透明重定向表面 —— 而此刻窗口
   还停在 -10000,-10000 的离屏出生地（防未样式化首帧闪烁的设计）。这个未文档化 API 在 Win10 上
   对"离屏创建、随后裸 `SetWindowPos` 挪上屏"的窗口有已知竞态：首次合成只出模糊底、WPF 内容不上屏。
   之后 WPF 只按脏区域重绘 —— 每 tick 刷新的动态元素（大字百分比、图表、进程行、统计值所在的
   TextBlock）逐个恢复，从不 invalidate 的静态元素（标题、图标、pin 按钮）就一直缺失。这精确解释了
   "只有表头消失、刷新后数字回来"的截图形态。
2. **圆角 API 不存在。** `WindowCorner="Round"` 只是
   `DWMWA_WINDOW_CORNER_PREFERENCE=ROUND`，Win11 专有，Win10 上 `DwmSetWindowAttribute` 静默失败。
   而 region 不能给 blur 塑形（§36 实测）——"保留亚克力 + 圆角"在 Win10 上根本无解。

修复（仅 `TaskbarWindow.IsWin11OrLater` 为 false 时；Win11 路径逐字节不变）：

- ctor 把 `windowMaterial.MaterialMode` 置为 `None` —— FluentWpfCore 的 `Apply()` 变成 no-op，
  accent 整条路径（含其首帧竞态）不复存在；同时开 `AllowsTransparency`（分层窗口）——这是
  Win10 上唯一真正的逐像素 alpha 通道。**别走"手动复刻 FluentWpfCore 的透明表面"
  （`CompositionTarget.BackgroundColor=Transparent` + `DwmExtendFrameIntoClientArea`）那条路**：
  第一版就是它，alpha-0 像素在没有 accent 托底时渲染成黑色——整窗像蒙了层黑纱
  （0xCC 的 tint 叠在黑底上），圆角外一圈黑边（同日实机反馈）。分层窗口下圆角是带 AA 的
  真透明，`RootBorder` 的 `CornerRadius=8` + 1px 描边直接生效。
- 卡片由 WPF 自绘：Win10 下 `RootBorder` 拿共享 tint 常量（`LightAcrylicTint`/`DarkAcrylicTint`，
  alpha 提到 0xFF —— **不透明**：没有模糊托底时半透明只会读成灰纱，2026-09-30 用户拍板），
  描边按 `CardBorderAlpha*` 规则（浅色卡黑线 20%、深色卡白线 12%）——与悬浮小组件同一套常量、
  同一个"无 blur 也要圆角"的取舍（§36）。`ApplyTheme` 按 OS 分流，主题切换两条路径都覆盖。
- `ShowColumn` 定位完成后在 Render 优先级补一刀 `InvalidateVisual()` + `SWP_FRAMECHANGED`：
  即使首帧仍被吞，也会在用户察觉前以最终屏上位置自愈（Win11 不补 —— 不碰在用的路径）。

## 41. 启动预热 / sentinel 与优雅退出的竞态

*`src/UI/DetailWindow.xaml.cs`（`Prewarm`）、`src/App.xaml.cs`（prewarm 排队的 `_stopping` 守卫、
`ClearStaleShutdownSentinel` 调用点）、`src/UI/TaskbarWindow.cs`（`ConsumeShutdownSentinel` /
`ClearStaleShutdownSentinel`）*

2026-09-29 实机事故（Win10，崩溃对话框 + `logs/native-crash.log` 两条 VEH 记录）：新实例启动
仅 2s 就"检测到 shutdown.sentinel——构建触发的优雅退出"，随后弹 UI 线程未处理异常
（`System.NullReferenceException`，栈顶是 WPF 框架内部的
`DeferredAppResourceReference.GetValue`，本进程帧是 `DetailWindow.Prewarm` 里的
`ContentHost.Content = view`）。

两层原因，对应两道修复：

1. **残留 sentinel 杀死了新实例。** 构建流程连跑两次 `touch shutdown.sentinel` 而旧实例只消费了
   第一个，剩下的文件躺在原地，被下一次启动的新实例的 1s tick 当成"立即退出"指令。修复：
   `App.OnStartup` 在拿到单实例 mutex 之后调 `TaskbarWindow.ClearStaleShutdownSentinel()`。
   放在 mutex 之后是关键：此刻能证明没有存活兄弟实例，磁盘上的文件只可能属于某个已退出的
   上一实例（正常构建流里，旧实例永远在新实例启动前消费掉它自己的 sentinel）；而在
   explorer-restart 的 `Start()` 重入路径上绝不清——那可能删掉一个正当的、针对本实例的
   构建退出请求。
2. **Background 优先级的 prewarm 在退出流程中才执行。** `OnExit` 用 `Thread.Join` 等任务栏线程
   拆除 overlay，而 STA 线程的 Join 会继续泵消息——排队的 Background 级 DispatcherOperation
   （启动时排的 `Prewarm`）就这样在 `退出` 日志之后 40ms 才被派发，撞上已在拆除的应用资源，
   WPF 的延迟资源引用解析 NRE。修复是双保险：排队回调开头 `if (_stopping) return;`（常见情形
   直接跳过），且 `Prewarm` 整体 try/catch 只记 `Logger.Warn`——它是纯优化，永远没有资格弹
   崩溃框；try/catch 同时盖住"回调进入时还没 `_stopping`、循环内 `Dispatcher.Invoke` 的嵌套帧
   泵又把 Shutdown 派发进来"这种重入形态。

同类风险已知仍存在但不处理：若退出时恰好有开着的 detail 窗口，`RefreshDetails` 的排队刷新
理论上也能在 OnExit 的 Join 泵里踩到同一个框架 NRE——尚未有实机报告，且窗口打开时用户本就
在场，留待真出现再说。

## 42. 经典任务栏(Win10)下覆盖层必须自画不透明底色，不能全透明

*`src/UI/TaskbarWindow.cs`（`DrawHorizontal` / `DrawVertical` 的 CardBrush 全幅填充；
`ApplyTaskbarTheme` 里 CardBrush 的 taskbar-form 角色注释）*

症状（2026-09-30，Win10 实机，200% DPI 虚拟机）：覆盖层区域里**有时**长期显示一个程序图标
样子的残影（半透明、位置固定、不随 tick 刷新变化），Win11 从没有。用户最初被误导的方向：
是某个活动元素"透"了过来——逐一排除：资讯和兴趣（`DynamicContent2`，窗口虽在但永远隐藏、
且用户已关闭）、托盘图标（位置对不上，托盘从 x=1419 开始）、桌面图标透出（枚举桌面 ListView
全部 8 个图标，没有一个落在任务栏下方）、覆盖层自己画的（网络列只画 ↑↓ 和文本）。

真正的机制是**残留像素**，而且是我们结构性无法清理的那种：

- 覆盖层身体除文字/分隔线外全透明（DComposition premultiplied，每帧 `Clear()` 透明）。
- 它身下是 `ReBarWindow32` 和 `Shell_TrayWnd` 的表面，而这两个窗口都带
  `WS_CLIPCHILDREN`：凡是被子窗口盖住的区域，父窗口**永远不会在那里重绘**。
- 于是覆盖层压住的那块父窗口表面，内容从被盖住的一刻起就被冻住——新表面重建
  （explorer 重启）时可能带着表面池里回收来的旧像素（上个 explorer 的任务按钮/图标残片，
  亮度不衰减，正好读作"某个程序的图标残影"）。"有的时候"= 取决于重建那一刻池子里有什么。
- **没有任何办法擦干净**：被 clip 的区域连 `RedrawWindow`/`WM_ERASEBKGND` 都进不去，
  唯一能变它的时机是表面重建——而重建正是带来下一批回收像素的时刻。任务按钮带收缩后、
  覆盖层停靠前那个微秒级的空窗里理论上能对 ReBar 补一次重绘，但 Shell_TrayWnd 被 ReBar
  整体盖住，那一层的脏永远够不着。

修法因此只有一个：**遮盖**。经典任务栏形态（`!s.Floating && s.Classical`）下
Draw 的第一步用 `CardBrush`（alpha 恒为 1）全幅填满窗口矩形，把身下的一切都盖死——与悬浮
小组件的自绘卡片（§36）、Win10 detail 弹窗的不透明卡片（§40）同一套取舍：没有可靠托底
时就不依赖别人的表面。Win11 路径不受影响，保持全透明。

底色颜色**不能写死**：第一版用了共享 tint（深色 0x202020），用户当场打回"太黑了，还是要
透明的效果"。移植 TrafficMonitor 的 `auto_set_background_color`
（TrafficMonitorDlg.cpp）：每 tick 在任务按钮带与我们窗口边缘之间那 2px 缝隙处
（`rc.left-1`/`rc.right+1`，竖直任务栏取上/下沿）用 `GetPixel(GetDC(NULL))` 读合成后的
任务栏真实颜色，实时染给底色画刷（`SampleTaskbarBackdropColor`；纯黑=重启瞬态，忽略；
颜色没变不动笔）。单像素裸读会被"操作任务栏"污染：explorer 会把按钮带瞬间重展压过缝隙，
那一 tick 读到的是任务按钮的颜色，底色就跟着来回轮换（浅色模式下刺眼）。三重防护：
3 像素平均（抗边缘抗锯齿）、逐通道阈值（近似色不动笔）、**稳定期**——新颜色必须连续
3 个 tick 一致才采用，亚秒级的按钮带重展永远到不了画刷。观感=无缝融入任务栏（"透明"的
效果），实质=不透明遮盖，残影再无可乘。
停靠时在 `RepositionOverlay` 之后立即采样+重画一帧，第一帧可见画面就是无缝的；主题/壁纸/
透明度变化靠每 tick 的采样自然跟上。

附带事故（同日）：explorer 重启还暴露了一个独立 bug——任务栏线程在 explorer 死亡期间
卡在某个阻塞调用里再没醒来（看门狗 17:45:02 报"覆盖层窗口已消失 6s 而 Start() 未返回"），
覆盖层永久丢失且 sentinel 不再被消费，只能任务管理器杀进程。修复见 §43（跨线程探活 +
停滞取证转储 + 45s 僵尸自愈重启）。

## 43. 永不无保护地跨线程调用 explorer 的窗口；僵尸卡死要取证 + 自愈

*`src/UI/TaskbarWindow.cs`（`BandResponsive`；`ClassicalReposition` / `RestoreMinWindow` 的探活；
拆除路径的 `NoteStep`）、`src/App.xaml.cs`（`CheckOverlayHealth` 的取证转储与 45s 自愈重启）、
`src/Interop/CrashTraceInterop.cs`（`RecentMessages`）*

事故（2026-09-30，§42 同日）：explorer 莫名重启（pid 5128→1380，用户未操作——疑似崩溃后
WER 拉起），任务栏线程随之**永久**卡住：心跳停、覆盖层 HWND 消失、`Start()` 不返回、
重建循环死、sentinel 不消费，20+ 分钟无自愈，只能任务管理器杀进程。

机制（最终确认版，取证过程本身就是教材）：`SetWindowPos`/`MoveWindow` 作用于别的线程
拥有的窗口时会同步等应答，explorer 拆除中永不应答 → 调用永久阻塞——这是最初的理论。
第一版（探活+worker）上线后用户复测**依旧卡死**，但看门狗新增的 `CaptureStackOf`（挂起
线程抓原生栈）给出两次 `RIP=win32u 同偏移` + 消息环 `0x113(WM_TIMER)×7 + 0x82
(WM_NCDESTROY)`——再对照 `_step`（从不清除的残留标记）才看出真相：**线程不是卡在调用
里，而是卡在空队列的 `GetMessage` 上**。窗口被 explorer 拆除时，win32k 只派发了裸
`WM_NCDESTROY`（没有先行的 `WM_DESTROY`——2026-09-30 19:40 实机复现确认），定时器随
窗口死亡、队列变空，`PostQuitMessage`（只在我们的 WM_DESTROY 分支里发）从未发出，
`Start()` 永不返回，重建循环、心跳、sentinel 全灭。此前把 `GetWindowRect` 当凶手是被
`_step` 残留值误导（它停在 `经典重定位:测带矩形`）。

最终四层处置：

1. **源头——裸 `WM_NCDESTROY` 也走完整拆除**。`TeardownOverlay`（恢复按钮带 / 杀定时器 /
   释放设备管线，全部有界）从 WM_DESTROY 提取出来，两条消息都调用并 `PostQuitMessage`
   （once-guard 幂等）。共享 SRUM 由 SamplingController 退休，绝不在这条 HWND 路径注销。
2. **消息循环不做会同步进别人窗口的调用（硬化，保留）**。按钮带移动、对外部窗口的
   `GetWindowRect`/`GetClientRect` 等经每个 CALLING THREAD 独立的 `NativeCallChannel`
   （后台 worker、队列上限 16）执行，调用方用 `WaitForSingleObject` 有界等待（不用 CLR
   的 STA 泵等待）。一块屏幕的请求阻塞不能堵住其他屏幕。**例外：`SetParent` 必须留在
   消息循环上**（worker 会死锁）。已知残留洞：悬浮模式的
   `SHQueryUserNotificationState`（到 explorer 的 RPC）未守护。
3. **看门狗 5s 轻唤醒**。窗口消失超 5s：`PostThreadMessage(WM_QUIT)` 到任务栏线程——
   空队列的 `GetMessage` 立即返回 0，`Start()` 返回即重建（~7s）；线程若真卡在调用
   里，quit 在队列里等它返回，无副作用。
4. **45s 僵尸判定 → 静默自愈重启（兜底，已验证）**。`Logger.ReleaseHandle()`（否则子
   进程首批日志被 `FileShare.Read` 冲突吃掉）+ **先处置单实例 mutex 句柄**（否则子进程
   在父进程死前做存在性检测，把自己当第二实例静默退出——PID=368 之死）→
   `Process.Start(UseShellExecute=false)` 拉起**静默提权**新实例（父提权→子提权，无
   UAC，也不依赖可能正在重启的 explorer 的 shell 启动）→ `Environment.Exit(0)`（不等
   挂起的前台线程）。每次进程生命只触发一次。

另：重建间隙是**合法的** tick 空窗，探测和 manager 重建循环都打心跳点。看门狗分别观察
采样线程与每个预期存在的覆盖层，取消/等待副任务栏不算 zombie；`CrashTrace` 的步骤、
消息环和栈也按 native thread id 读取，不能把甲屏的卡死记到乙屏。

## 44. 竖直（侧边停靠）任务栏与任务栏族无关；窄条必须走双行条带

*`src/UI/TaskbarWindow.cs`（`Start` 的方向探测、`ComputeLayout` / `VerticalSlotRect` /
`ComputeTargetSize`、`DrawVertical` / `DrawStripLines`、`CalcPositionVertical` /
`TaskbarBandCross`、`RepositionOverlay`、`GetBandSize`、`FindClassChild`）*

事故（2026-09-30）：用户把任务栏切到 **Windows 11 26H2 新出的左侧竖直模式**，覆盖层仍按
水平网格算 —— `Start()` 的竖直判定当时写成 `vertical = !floating && classical && …`，而
Win11 原生竖直任务栏仍是 Win11 族（XAML `DesktopWindowContentBridge` 在，`classical=false`），
于是 `vertical=false`，窗口按「带宽 = 任务栏**高**度」落成 **448×2168px**：既高出 96px 的
任务栏列、压到桌面上，又因为子窗口矩形内所有点击都归自己，**整条任务栏点不动了**
（日志里的证据：`任务栏族=Win11 竖直=False … 覆盖层=448x2168px`）。

方向探针必须只看**任务栏窗口的宽高比**（TrafficMonitor 的 `CheckTaskbarOnTopOrBottom`：
宽 ≥ 高 = 水平），族与方向是两个正交的维度：竖直的可能是经典族（Win10 起），水平的也可能是
Win11 族（26H2 的 设置 → 任务栏位置）。

竖直任务栏的几何（都是「水平那一套转 90°」）：

- **尺寸与列数**：`ComputeVerticalLayout` 把「打包后的行」排成**列网格**——普通列 70 DIP，
  网络那一列 84 DIP 且永远是流的**最后一列**，所以「几列放得下」是精确算术：
  `floor(可用宽/70)`，有网络时 `1 + floor((可用宽-84)/70)`，上限 4 列（`GroupWidths`）。
  宽 = 列宽之和，高 = 最高列的行数 × 行高。可用宽由 `VerticalAvailWidth` 从
  `TaskbarBandCross`（工作区左边到显示器左边、与任务栏矩形相交的保留带）减去 2 DIP 呼吸边
  算出，存在 `RenderState.AvailWidthDip`；`ComputeTargetSize`/`Draw`/`HitTestSlot`/UI 线程的
  `ColumnCenterY` 全都**用这一个值**建同一个布局。**绝不能用窗口实际宽度反推**：69.9 DIP
  的带在 100% 下 ceil 成 70 DIP，正好跨过双行阈值，会画出窗口从未按之定尺寸的形态。物理
  尺寸仍用 `DpiScaleCeil` 向上取整，免得 125%/175% 下裁掉最后一列/行。
- **列高分配**：按 `ceil(总行数/列数)` 的顺序填列，并且只在「剩下的项还够填满剩余列」时
  才换列；所以 7 行 2 列 = 4+3，而不是 7+0（第一列吃余数）。网络是 2 行一项，不会被拆开；
  流可能用不满候选列数（例如 4 行按 4 列分时，2 行的网络块让分配只落在 3 列），窗口就按
  实际列数定尺寸。
- **形态**：宽度反过来决定**列数与条带形态**（循环，先夹宽度再建布局）：
  - 单列且窄于 `STRIP_TWO_LINE_MIN_W`（且窄于该布局的自然宽 70/84）→ **双行块**：11px 标签
    居中在上、13px 数值居中在下，速率用紧凑写法 `FormatCompact`（"11.4M"，完整写法 ~56 DIP
    塞不进 46 DIP 的条）。块 = `STRIP_BLOCK_H`(44 DIP)：上下各 `STRIP_BLOCK_PAD`(4) + 两行 +
    `STRIP_LINE_GAP`(1)，行高由 `DrawStripLines` 反推。**这个留白不是装饰**：最初按
    2×STRIP_H=32 DIP 无留白实现，标签和数值挤成一坨、块间分隔线像是两边都不属于，用户直接
    反馈「布局不合理」；48 DIP 是宽松版，44 DIP 是随后「稍微紧凑一点」的结果，
    `STRIP_LINE_GAP` 4→1 则是再之后「文案和数值之间间距少一点点」——`STRIP_BLOCK_H`（整体
    疏密）与 `STRIP_LINE_GAP`（标签↔数值）就是那两个旋钮。
  - 单列 ≥ 阈值 → 单行条带（`STRIP_H`=16 DIP/行，**紧凑**是它该有的样子）；≥2 列 →
    每格 70/84 DIP、一律单行（标签左、数值右——水平格子的成熟形态；70 DIP 若走双行块会
    高得多），但行高用 `GRID_ROW_H`=24 DIP，**不再沿用单列的 16 DIP**：16 DIP 装 13px 的
    行盒（~17 DIP）本来就上下无余量，多列是「宽任务栏有地方」的形态，不该继承窄条的紧凑
    （2026-10-17「多列的情况下边距就不用这么紧凑了，单列才紧凑」）。分隔线画在
    **行边界**（列内 `r * RowH`）和**列边界**（跨整格高），所以永远不会把标签和它自己的
    数值切开；网络在单行形态是上下两行（↑ / ↓），用完整速率写法。
  - **紧凑模式**（设置 → 外观，`CompactLayout`）：上面这些疏密值全部换成紧凑档——水平格
    70/84→65/78 DIP、行内 inset 5→3、多列行高 24→18、双行块 44→40（pad 4→2）；单行条带的
    16 DIP 不动（本来就是紧凑档）。**多行块的高度与行距单独处理**：GPU（两者）三行块与网络
    ↑/↓ 四行块最初都占两个普通块高、按跨度均分行高——紧凑档缩块后富余摊进行间隙
    （2026-10-17「GPU和网络里面的那几行之间的边距也要减小」），改自然行高（11px≈14.63、
    13px≈17.29 实测，带 15/17.5）紧密堆叠、整簇居中后富余又堆簇边缘、块外边距不齐
    （2026-10-19「有的边距大有的边距窄」），于是多行块**高度一律缩到内容+本档 pad**：紧凑档
    GPU 56、网络 72 DIP（自然行堆）；默认档 GPU 62.5、网络 81 DIP——跨度推导恰好落回普通块
    的 17.5 pitch（原来块内行距 ~10 DIP 比 8 DIP 块距还大、块边缘还堆空间，同日「非紧凑模式
    下 GPU、网络那里间距大了」），网络块两个模式都改画四行簇（`DrawNetStripCluster`，默认档
    原来的两个半块之间 8 DIP 无分隔线的间隔是各形态里唯一的 ↑/↓ 额外间隔）。双行条带由此
    按项目不等高（`StripPosH`/`StripPosTop` 取代 行号×RowH，贯穿 rect/命中/分隔线/总高）；
    紧凑档块间恒 2+2 DIP、默认档恒 4+4 DIP；普通双行块（CPU 等）保持跨度推导。它是 `ComputeLayout`
    尾部的 `compact` 参数（贯穿 `ComputeTargetSize`/`Draw`/`HitTestSlot`/UI 线程访问器），
    翻转走 `WM_APP_SET_METRICS` 即时重设窗口。紧凑档的下限是 13px Segoe UI 的实测文字宽
    （最宽行「内存+100%」=57.7 DIP、最宽网速「1192.1 MB/s」≈71.3 DIP），取值与依据在
    `TaskbarWindow` 常量区注释里——低于下限标签与数值直接相撞（NO_WRAP 不截断）。
  - 事故/需求（2026-10-17）：用户打开 26H2 加宽后的竖直任务栏（320px @200% = 160 DIP、
    显示标签），覆盖层仍是 84 DIP 宽的单列、7 行（112 DIP 高），宽度全浪费。现在同一根
    任务栏是 **2 列 154×96 DIP**（4+3 行 × 24 DIP）；加宽/收窄任务栏时 1s tick 重算列数并
    重设窗口（日志：`竖直任务栏条带变化 …（2 列网格）`）。
- **锚点**：`CalcPositionVertical` = `CalcPosition` 转 90°。靠左显示 off（默认）→ 托盘上方
  （通知区那一端）；on → 尊重用户选择固定在任务栏顶端，**不做图标空间检查或托盘端回退**；
  遮住开始按钮时由用户自己在设置里改位置（2026-11-07 拍板），不能静默搬到另一端。
  贴近开始按钮仍取 `ClusterTop` 上方，空间不足时夹到顶端而非回退；`ClusterTop` 只取
  Start / ReBar / 搜索宿主中**可见且矩形非空**的最靠上者，26H2 不可见旧 Start 占位不参与。
  Widgets 预留（160px）在竖直任务栏不存在，故不适用。
- **每 tick 维护**：`RepositionOverlay` 现在两族共用——先比宽高比判定方向翻转
  （`ReconfigureOrientation` 转置 + 重设缓冲 + 重锚），再纵向重算尺寸（缩放/DPI/任务栏厚度
  变化会改变列数与形态）与锚点。Win11 族没有 100ms 的 `TIMER_ID_POS`，1s 采样 tick 是它唯一
  的观察者。

顺带修掉一个观测到的坑：`FindWindowExW(parent, 0, "Start", NULL)` 在 26300 的左侧任务栏上
**查不到** Start 窗口（传本地化标题才查得到；`TrayNotifyWnd` / `ReBarWindow32` /
`TrayDummySearchControl` 则正常），导致「贴近开始按钮」静默失效。`FindClassChild` 先试
`FindWindowEx`，失败再手工走 `GW_CHILD`/`GW_HWNDNEXT` 比对类名（USER 锁内读，不走 §43 的
跨线程 worker）。

## 45. SetParent 嵌入任务栏会偶发 err=87；失败的嵌入绝不能「照常走嵌入流程」

*`src/UI/TaskbarWindow.cs`（`Start` 的嵌入重试与放弃、`DrainThreadQueue`、`WM_TIMER` 的嵌入
不变量）、`src/Interop/WindowInterop.cs`（`PeekMessageW`、`GA_PARENT`）*

事故（2026-10-06 日志，用户报告「任务栏图标跑到左上角」）：反复勾选/取消悬浮模式时，
「关闭悬浮 → 重新嵌入」这一轮约每三次失败一次：`SetParent 嵌入任务栏失败（目标=
Shell_TrayWnd）err=87`，覆盖层落在屏幕 **(569,0)** —— 顶层窗口贴在屏幕顶端、挡住那里的
点击，且永远不自愈（19:57:05 失败，19:57:54 仍在那里）。

机制分两层：

1. **err=87 本身**：`SetParent` 把我们的窗口挂进 explorer 的窗口，是跨线程/跨进程调用；
   紧跟一次悬浮切换时，150ms 前 explorer 刚被拆走一个子窗口（旧覆盖层），其收尾（队列
   解绑、任务栏重排）还没跑完，win32k 在这窗口期会拒绝新的 attach。开机首嵌没有「刚被
   拆走的旧子窗口」，所以从不触发——这就是它「只在反复切换时偶发」的原因。瞬态故障，
   重试即愈。
2. **滞留才是真 bug**：失败后代码只记了一行日志就**照常走嵌入流程** —— `MoveWindow`
   的坐标是**父窗口相对坐标**（xRel, 0），写在顶层窗口上就成了屏幕坐标 (xRel, 0)；
   而 tick 的自愈只查 `IsWindow(TaskbarHwnd)`（任务栏活着 ≠ 我们还是它的孩子），于是
   `RepositionOverlay` 每 tick 把父相对坐标再写一遍，窗口被钉死在屏幕顶端。

三层处置（缺一层都有对应的事故路径）：

- **就地重试**：`SetParentMaxAttempts=5 × 250ms`。判据不只看返回值——返回 NULL 对「生来
  顶层」的窗口既可能是失败也可能是「成功、无前父」，以 `GetAncestor(GA_PARENT) == 目标`
  为准。重试期间窗口先 `SW_HIDE`（嵌入形窗口是带 `WS_VISIBLE` 创建的，透明的顶层窗口
  会吃掉任务栏的点击）；目标 `IsWindow` 失活则立刻放弃（explorer 重启有自己的
  重建路径）。
- **重试耗尽 → 销毁本轮、走重建循环**（2s 退避）：绝不能「浮为顶层窗口继续跑」。销毁是
  同线程 `DestroyWindow`，同步跑与悬浮切换完全相同的 `TeardownOverlay`（幂等）；它
  `PostQuitMessage` 留下的 `WM_QUIT` 必须用 `DrainThreadQueue()` 排干——`Start()` 这时
  **没进消息循环**就返回了，残留的 WM_QUIT 会让下一轮 `GetMessage` 立刻返回 0，重建
  循环变成秒级热循环。
- **tick 持有嵌入不变量**（兜底）：`!Floating && GetAncestor(hwnd, GA_PARENT) !=
  (Classical ? BarHwnd : TaskbarHwnd)` → 自毁重建。一次 `GetAncestor` 的代价，覆盖
  「任务栏活着但我们已不是它的孩子」的一切冷门路径（含经典族 ReBar 被换掉——
  重建会重新探测整条链，比拿着死 hBar 硬撑正确）。

## 46. 多显示器 = 一套采样 + N 个独立覆盖层，绝不能复制采样器

*`src/Sampling/SamplingController.cs`、`src/UI/TaskbarOverlayManager.cs`、
`src/UI/TaskbarDisplayCatalog.cs`、`src/UI/TaskbarWindow.cs`、`src/App.xaml.cs`*

多选显示器不是给现有 `Start()` 外面套一个 `foreach new TaskbarWindow()`：那会把 SRUM、
PDH、DXCore、进程枚举和两个后台 poller 全复制一遍。正确边界是 **SamplingController
独占一套 SystemSampler；每个选中显示器只有自己的 STA + HWND + RenderState + 渲染管线**。
controller 一次发布，管理器逐 HWND 投递 `WM_APP_SNAPSHOT`，App 的详情/关于只刷新一轮。

不可破坏的约束：

- **身份不是序号。** 设置保存显示器设备接口 ID + 名称；`Shell_TrayWnd` 与
  `Shell_SecondaryTrayWnd` 通过 `MonitorFromWindow` 关联。HWND/HMONITOR、枚举序号和矩形
  只用于当次运行，不能写进 YAML。已断开的已选 ID 保留，重连恢复。名称只用于展示：按接口
  ID 定位注册表 EDID 并读取型号描述（离线项同样），缺失才回退 `DeviceString`；同名时附加
  GDI 显示器序号，绝不把显示名当身份。
- **目标不能被偷换。** `Start(target)` 每轮按 ID 重新解析任务栏；某块已选副屏失效只能等，
  不能嵌到主屏。只有“当前没有任何有效已选目标”才临时回退主屏，且不改写用户选择。
  设置 UI 禁止取消最后一项，避免没有主窗口的程序失去设置入口。
- **拓扑不是计数。** 显示器事件只是去抖提示，还要有低频目录重扫，覆盖副任务栏延迟创建、
  Windows 的“在所有显示器上显示任务栏”开关、主屏切换和 Explorer 重建。比较 ID、任务栏
  HWND 和 HMONITOR 归属，不能只比较副任务栏数量。
- **生命周期按实例。** desired/generation 失效后不得复活；等待任务栏可取消，建窗前及
  消息循环前都检查，退出走统一 DestroyWindow/teardown；每个经典 ReBar 独立恢复。退出先
  stop/join 全部覆盖层并移除各自 worker/CrashTrace slot，最后停止 controller 和 pollers。
- **DirectWrite 也必须按窗口隔离。** 每个 HWND 使用 `DWRITE_FACTORY_TYPE_ISOLATED`，
  factory 存在 `RenderState` 中直到最终销毁（设备丢失恢复保留）；不得共享给多个 STA。
  `Start()` 任意异常都必须 `AbortStart`：销毁半初始化 HWND、排干消息并释放文本/设备资源，
  不能留下持续重绘的空 context。
- **详情分数据与锚点。** controller 提供快照/Wi-Fi，实际被点击的 overlay 负责定位、
  select/deselect。pin 仍是每列全局一个，点击禁用广播并随全局 mask 应用到 NEW entries；
  移除锚点关闭 transient，pinned 脱离死锚点但继续收数据。
- **坐标是虚拟桌面的，不是主屏原点的。** `CalcPosition` 的 screen-X 下界必须是目标
  `taskbarRect.left`，不能写死 0；左侧/上方显示器及悬浮 home 的负坐标都合法。悬浮模式
  始终单实例，越界与 home-valid 规则见 §36/§38。

## 47. 每次 overlay resize 都必须同时落到 back buffer、真实 HWND 和悬浮窗 region

*`src/UI/TaskbarWindow.cs`（`RepositionOverlay`、`FloatingReposition`、`HandleDpiChange`、
`RenderState.LastPlaceW/H`）*

副屏启动时任务栏可能先报告一个临时高度，随后才恢复。旧的重定位节流只比较 X/Y：
back buffer 已按新高度重建，但锚点没变，于是 `MoveWindow` 被跳过，真实 HWND 保留启动时
的半高，文字被裁掉。设置里切换显示会强制重定位，所以表面上又能“恢复正常”。

规则：`RepositionOverlay` 只有在 **位置与宽高全部不变** 时才能跳过 `MoveWindow`。记录
`LastPlaceW/H`，任务栏带高或布局尺寸变化时必须实际移动/缩放 HWND，不能只重建交换链。

悬浮窗在 2026-10-25 的跨 DPI 拖动中暴露了同族的两个错误：高度仍取主屏任务栏（从
150% 到 300% 时宽度 441→882，高度却保持 72 而非 144）；`FloatingReposition` 又始终带
`SWP_NOSIZE`，于是交换链已是 882px，真实 HWND 仍是 441px，右侧 GPU/网络被裁在窗口外。
修复不是给某个截图补一个宽度，而是统一以下约束：

- **WPF 与原生 STA 都按 PerMonitorV2 运行。** 清单声明 `dpiAwareness`，`App` 静态构造函数
  在首个窗口前设置 `Switch.System.Windows.DoNotScaleForDpiChanges=false`（单 exe 发布没有
  外部 .config），让设置窗口和每个 DetailWindow 各自跟随所在显示器，主屏设置窗口不再决定
  副屏 detail 的 DPI。`TaskbarWindow.Start`
  仍在整个消息循环期间显式调用 `SetThreadDpiAwarenessContext(PER_MONITOR_AWARE_V2)`，
  返回时恢复原上下文，保证 home DPI 查询和 `GetMonitorInfo` 都使用目标显示器的物理值。
- **DetailWindow 首次跨屏要定位两次。** HWND 在屏外按旧 DPI 创建，第一次 `SetWindowPos`
  到目标屏会同步触发 `WM_DPICHANGED` 并改变物理尺寸；`ShowColumn` 必须 `UpdateLayout` 后
  再跑 `PositionNearTaskbar`，用最终尺寸重算列中心和任务栏间距，不能只定位一次。
- 悬浮窗没有任务栏 band。初始 DPI 按保存 home 所在显示器选择
  （`DisplayInterop.TryGetDpiAtPoint`），初始逻辑高度只换算一次并保存为
  `FloatingHeightDip`；之后 `ComputeFloatingTargetSize` 按当前 DPI 和采样布局独立计算，
  不再读取主屏 band。全部采样项关闭再开启时也不能把这个自然高度丢成 0。
- **交界贴边期间 DPI 也属于 home。** Windows 按 LIVE HWND 面积最大的显示器发送
  `WM_DPICHANGED`，所以主屏向右收起会被切成副屏 DPI。`FloatingEffectiveDpi` 在
  `WM_DPICHANGED(_AFTERPARENT)` 和 tick 校正两处统一决策：已停靠且未实际拖动时读取 home
  point 的 DPI，真实拖动/未停靠才跟随 live 显示器；`HandleDpiChange` 对相同 DPI 直接返回。
  这样 hide/peek 不会在 144↔120 之间反复改变细条宽高、文字和交换链。
- DPI/布局变化必须同时更新交换链与真实 HWND。`FloatingReposition` 用
  `LastPlaceW/H` 独立判断尺寸变化；位置不变、正在拖动或贴边滑动都只能暂缓位置重算，
  不能把 resize 一起跳过。`ApplyFloatingBounds` 应用尺寸并读取真实 rect 记录日志。
- 同一路径立即更新圆角 region，不能等下一 tick 留下旧尺寸的裁剪帧。尺寸为 0 的
  全关闭 stub 清 region，恢复采样后再按新尺寸创建。
- 悬浮几何诊断按悬浮窗自己的 HMONITOR 报告；允许越界或贴边隐藏是用户选择，不能再
  拿主屏边界误报“部分内容不可见”。

## 48. UAC / 锁屏后 WPF 停止渲染 = 多窗口 BitmapCache 缺陷

*`src/App.xaml.cs`（静态构造函数）、`src/UI/Common/ScrollCacheDuringTouch.cs`、iNKORE
`ShadowAssist` / Window 与 Popup 模板*

2026-11-06 的表象是“设置窗口打开时第二次启动会卡住，右键菜单也弹不出来”。关闭新加的
已运行提示框并不恢复，换成普通 WPF 窗口、原生消息框、把位置查询移出 UI 线程都无效。
关键隔离实验：第二次启动时在 UAC 选“否”，完全不发送单实例通知，故障仍然出现。也就是
触发点是 UAC 的安全桌面，不是通知或提示框；其他程序发起的 UAC 同样能触发。

这是 WPF 已知的 **multi-window + BitmapCache + display reset** 缺陷（dotnet/wpf
[#4276](https://github.com/dotnet/wpf/issues/4276)、
[#8919](https://github.com/dotnet/wpf/issues/8919)）：UAC、锁屏、Ctrl+Alt+Del 造成的显示
重置后，后续窗口可以停止渲染，而 managed Dispatcher、采样和日志仍继续运行。iNKORE 的
`ShadowAssist.UseBitmapCache` 默认是 `true`，其源码注释也明确要求多窗口应用关闭；本项目的
Window / Popup 模板、预热窗口、设置窗口和不可见菜单宿主正好组成多窗口场景，所以设置不
重绘与菜单弹层失效会同时出现。

修复是在**任何 WPF 窗口创建之前**设置 `ShadowAssist.UseBitmapCache = false`（現於 `WpfThemeLoader.EnsureLoaded` 按需執行，App 靜態建構函式則設定 `RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly`，避免閒置程序載入 WPF D3D9 驅動）。`ScrollCacheDuringTouch` 也必须服从同一开关，避免触屏拖拽重新引入一条临时 BitmapCache 路径。不得仅为阴影或动画性能重新打开此开关；要恢复必须先证明当前 WPF/runtime 已解决该 display-reset 缺陷。

## 49. CPU 温度感测包按需载入

**规则**：`LibreHardwareMonitorLib` 的型别只允许出现在 `src/Sampling/Sensors/LhmWorker.cs`。
任何其他档案出现 `using LibreHardwareMonitor...`、或者把 LHM 型别放进栏位初始化/建构式/启动
路径，都会在启动时就把 Costura 内嵌的 13 个组件解析进记忆体，按需设计的收益归零。

**实测（2026-11-17，本机 Ryzen 7 7800X3D / RTX 4070 SUPER）**：

- Costura 5.7 预设不预载：未触碰 LHM 型别时 `AppDomain` 只有 4 个组件、工作集 19 MB、
  启动 0.2 ms；第一次 `Type.GetType("...Computer, LibreHardwareMonitorLib")` 才花 8.6 ms
  解析并载入（5 个组件、26 MB）。
- LHM 各硬体类别单次 `Update()` 成本：`Cpu` **0.348 ms**、`Motherboard` 0.000 ms（本机
  Gigabyte EC 未实作，无 sub-hardware）、`Memory` 0.002 ms、`GpuNvidia` **93.518 ms**
  （39 个感测器）。→ CPU 温度走 LHM 完全合理；GPU 走 LHM 是灾难，本专案 GPU 一律 DXCore。
- 全套自订 `Computer` 的 `Open()` 约 108–466 ms（取决于启用的硬体类别），必须放在背景/采样
  绪而非 UI 绪；首次出值前显示 `--`。

**机制**：`SensorPack` 用 2 分钟的 **需求 TTL**（`RequestCpuTemperature()` 刷新，UI 绪可
安全呼叫，原子 32-bit 栏位），到期即 `Computer.Close()` 并丢弃 worker；开启失败（缺 PawnIO）
记 60 秒退避，绝不在 tick 路径上重试。**任务栏也是消费者**：CPU 槽显示温度时没有每 tick 的 UI 刷新可以挂需求，所以 SystemSampler.Sample 在 _cpuTempForTaskbar 为真时自行 Demand()——否则感测包两分钟后卸载、该行永久显示 --。
`new LhmWorker()` 的开启走背景绪（`Computer.Open()` 带磁盘枚举要 0.1–0.5 s），绝不在采样 tick 上同步做。

**诚实限制**：.NET Framework 无法卸载已载入的组件，
能释放的只有硬体句柄与物件图；要真正零残留得放进独立子行程。

**量测证据**：`Computer.Open()` 351.9 ms（CPU+MB+Controller）、`Update()` 0.589 ms/次、
62 个感测器、740 KB heap、13 个 DLL 2.9 MB（压缩后单档 +1.65 MB，实测 6,334,464 →
7,988,736 B）。

## 50. 任务栏栏宽由量测文字决定，不是手工常数

**规则**：水平双行带（横向任务栏 / 悬浮卡片）的每一栏宽度 = `RowInset*2 + 标签宽 +
LABEL_VALUE_GAP + 最宽值储备`（`src/UI/TaskbarWindow.cs` 的 `MeasureColumnNeeds` /
`ColumnWidth`）。`GroupWidths` / `CompactGroupWidths` 只是 **FLOOR**（下限），不是宽度；
`MaxColumnDip = 150f` 是上限。竖直任务栏仍用 `ComputeVerticalLayout` 的 `GroupW(g, compact)`。

**为什么用储备值而不是即时文字**：覆盖层是 `SetParent` 嵌进 Shell_TrayWnd 的子窗口，宽度
一变就得 `ResizeBackBuffer` + `RepositionOverlay` 重嵌。若按 live text 量（`9%`→`10%`），
宽度每秒都会变——等于每秒重设窗口。储备值是每种槽能出现的最宽文字：
`100%`（比率）、`212°F`（温度，华氏比摄氏宽，且温度单位是设置项）、`999.9 MB/s`（网络速率）。

**量测时机**：`Draw` 在 `ComputeLayout` **之前**先 `MeasureColumnNeeds(s)`（靠
`_slotNeedGen`/`_slotNeedMeasuredGen` 只做一次）；`CreateTextFormats`（字体大小变化重建
IDWriteTextFormat）尾端调用 `InvalidateColumnMetrics()` 让缓存失效。量测用
`IDWriteFactory.CreateTextLayout(...).GetMetrics(out DWRITE_TEXT_METRICS).width`，
量测失败退回 `text.Length * 8f`（绝不抛出）。

**resize 绝不在 draw 途中做**：`MeasureColumnNeeds` 只置 `RenderState.ColumnNeedsDirty`，
`WM_TIMER` 里 `DrawPublishedSnapshot` 返回后才 `ResizeForLayout` 再重绘一次。第一帧因此用
可以按 floor 宽度画（日志只会看到一次 `采样布局变化——覆盖层重设 394x48→405x48px`）。

**窗口宽度取 ceil**：量测结果是**小数 DIP**，`ComputeTargetSize` 的水平分支必须
`DpiScaleCeil`——截断会让最右一栏少 1 px，网络速率尾字(`s`)被切。

**`OverlayLayout` 的每一个 position / group-left 都必须以 -1 起手（"不存在"）**：
`ComputeLayout` 的物件初始器漏了 `Left4` 与 `Pos8/Pos9`（以及竖直用的 `PosCol8/9`、
`PosRow8/9`）时，它们停在默认值 0 =「存在，位于 slot 0（CPU）、x=0」。可见项目不足
`PackedPositionCount` 时第 5 组就成了 `(0,0)`，`GroupVisible(4) => GroupLeft(4) >= 0f` 判
真，`DrawHorizontal` 的融合标题循环于是在 x=0 又画一个 `CPU` 标题压在第一格上
（用户 2026-11-24「CPU 標籤看起來重疊」）。日志 `布局诊断` 的 `g4=(-1,-1) x=-1.0` 就是修好的样子。

**量测必须在 resize 之前完成，且设置重投要按变化门控**：`RebuildTextFormats` 会
`InvalidateColumnMetrics()` 把 `_slotNeed` 清零，若紧接着 `ResizeForLayout`（`WM_APP_SET_METRICS`
分支），窗口按 **floor** 宽度设成 366px，下一次 draw 量完再长回 374px —— 一秒来回一次，
内容被裁、相邻栏互相压（用户 2026-11-24「沒有自動讓位」）。两条都改：`WM_APP_SET_METRICS`
在 `RebuildTextFormats` 之后先 `MeasureColumnNeeds(s)` 再 resize；`SetOverlayMetricSamplingMask` /
`SetCompactLayout` / `SetItemOrder` / `SetOverlayLayoutScale` 全部按「值真的变了才 post」门控
（App 每次保存都会重投整个设置对象）。

**独格（栏里只坐着一个 item）**：`DrawLoneCell` 用整栏全高画「标签左 + 数值右、垂直居中」，
不是「标签上带 + 数值下带」。这是 LiteMonitor 的做法（`src/UI/HorizontalLayout.cs`
`col.ColumnWidth = Math.Max(widthTop, widthBottom)`、`TaskbarRenderer.cs` 单 item 栏用整个
`col.Bounds` 全高绘制）；它也顺带解决了「网络占两个 position 导致相邻出现一个空格」的问题
（见 `GroupIsLone`）。
## 51. 同一裝置的使用率與溫度是一個「圖磚」，不是兩格

工作列的每一個 cell（欄）可以放**一個**指標，也可以放同一裝置的**兩個**數量——CPU 的
使用率＋溫度、GPU 的使用率＋溫度。這兩者用起來必須像一個東西：一個標題、兩列數值、整欄
高亮、**一個**可按區。使用者原話：「CPU gpu溫度佔用應該像磁碟一樣只顯示一個標題然後上下兩個
數值顯示。然後應該只有一個可按地方，磁碟也應該將可按地方整欄高光。」

四條實作規則，都在 src/UI/TaskbarWindow.cs：

1. **標題畫一次**（TryColumnLabel）。兩列的 SlotLabelText 相同才算圖磚（CPU＋CPU、
   `GPU`＋`GPU`）；不同指標共用一格（顯存放在記憶體下面）**不算**，那種格子保留逐列標題，
   否則第二列的標題會變成謊言。圖磚的標題用 TryColumnRect 拿到整欄 rect 再畫，因此它是
   **垂直居中**在兩列之間，看起來是這一格的標題而不是第一列的標籤；兩列本身只畫值
   （DrawPosValue），不再重複裝置名。
2. **一個可按區**（HitTestSlot）。圖磚的兩列都回傳同一個 slot（上面那列），所以點溫度那行
   開的仍是 CPU 頁；獨格（GroupIsLone，某一格只有一列）下方那個「洞」也不再是死區。
   不同指標共用的格子仍按列判定，顯存與記憶體各自可點。
3. **整欄高亮**（TryHighlightRect）。圖磚與獨格的 hover/選取填滿整欄（top..bottom），
   逐列格子才填自己那一列。垂直任務欄的每一列本來就是一個指標，維持逐列。

4. **不畫中間那條橫線**（DrawHorizontal 的分隔線迴圈）。「顯示分割線」開啟時，只有「兩個不同指標
   共用一格」才在中線畫 hairline（顯存／記憶體）；圖磚與獨格都跳過——橫線會把圖磚的標題從中間
   切開。使用者原話：「分間線cpu同gpu不應該有橫線應該像磁碟一樣。」（2026-11-18）

背景：排列是「兩個 position 一個 cell」，網路獨佔兩個 position 且必須起於偶數位，所以它的
左邊會留下一個洞；那個洞由 GroupIsLone 認出來畫成獨格（LiteMonitor 的單 item 欄是整欄全高、
標籤左／數值右垂直居中）。圖磚只是把「兩列同一個裝置」套上同一條規則。

**顯示項目不放在右鍵選單**（使用者原話：「顯示項目裏面的所有東西不應該在右鍵選單控制」）。
哪個圖磚存在、順序怎麼排，全部由 設定 → 外觀 → 項目順序 的六張卡片（一張一個圖磚，各自一個 ToggleSwitch）
決定；右鍵選單只留「改變外觀」的動作（悬浮模式／置頂／字體大小／語言／監控歷史／設定／結束）。
App.ToggleExtraItem 與 menu.shown-items 子選單已移除，menu.metric.* 這組 id 只剩設定頁在用。

## 52. 动效跟随 Windows 的「动画效果」开关，不是我们自己的开关

三个会「出现」的界面（任务栏右键菜单、设置页换页、详情浮窗）里，设置页换页与详情浮窗各有一个
入场动效（淡入 + 上移若干 DIP 或缩短的 90 ms 淡出换页）；**右键菜单不再自己做入场动效**——
参考实现的选单就是系统 `MenuFlyout`，开合由框架负责（§53.5）。凡本专案自己的动效都经过同一个闸门，
规则只有一条 —— **用户关掉动画就不动画**。

- **闸门**：`src/UI/Common/SystemEffects.cs` 的 `AnimationsEnabled` 读
  `SystemParametersInfo(SPI_GETCLIENTAREAANIMATION)`，也就是 设置 → 辅助功能 → 视觉效果 → 动画效果。
  每次都现读，**不缓存**：这是人速度的事件（一次右键、一次换页），而用户可能正在改这个开关。
  API 调用失败时返回 true（宁可动画，也不要让人以为弹窗坏了）。
- **执行**：`src/UI/Common/Motion.cs` 的 `SlideFadeIn` 把**基础值写成终态**（`Opacity=1`、`TranslateY=0`），
  动画用 `FillBehavior.Stop`；动画关闭时直接 return。这样「被打断」和「零时长」两条路都落在终态，
  不会像 `HoldEnd` 那样把菜单透明度永久钉在第一帧（同一个菜单开第二次时最明显）。
- **不抢别人的变换**：滑动挂在自己的 `RenderTransform`（`TranslateTransform`）上；
  如果那里已经有一个非恒等变换，就只做淡入（`EnsureSlide` 返回 null），绝不覆盖调用方的布局变换。
- **现在的调用点**（WinUI 3 表面）：`SettingsUi` 换页（90 ms 淡出 → 重排 → 页内 `EntranceThemeTransition 16`）、
  `DetailWindowUi` 入场（180 ms 淡入 + 8 DIP 上浮，`StrongEaseOut`）。右键菜单由框架动画，不接管。
  `FluentStyle.MotionMs()` 是这层动效的统一闸门，`AnimateTo` / `FadeIn` / `SlideIn` 全走它。
- **设置页只读地反映 Windows 的状态**：外观 → 系統效果 两张卡片显示 动画效果 / 透明效果 的当前值
  （透明效果读 `HKCU\…\Themes\Personalize\EnableTransparency`），按钮用 `ms-settings:` 打开**真正的** Windows 页面。
  **绝不替用户改系统开关** —— 那属于系统设置，写入属于越权，而且会让「为什么我的 Windows 变了」无从追查。
- 为什么不用 iNKORE 的 `OpeningAnimationHelper` / `TransitioningContentControl`：前者是给 Popup 挂 Storyboard 的
  附加属性（语义不清、无源码可核对），后者是 WPF Toolkit 的 `TransitionType` 换页器（要替换掉现有
  NavigationView 的内容宿主）。两处都会把这次的规则埋进别人的模板里，而「关掉动画就不动画」必须能一眼查到。
## 53. WinUI 3 表面：三件套缺一不可，设置、详情、菜单都必须是真 WinUI 窗口

**適用**：`src/UI/SystemUi/`（`WinUi.cs`、`MenuHost.cs`、`SystemMenu.cs`、`WinUiWindow.cs`、`SettingsUi.cs`、`DetailWindowUi.cs`、`DetailKit.cs`、`FluentStyle.cs`）。這幾個檔是 WPF 程式裡唯一碰 `Microsoft.UI.Xaml` 的地方。

1. **三件套**（官方 [Host WinUI controls with XAML Islands](https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/host-controls-existing-desktop-apps)）：`WinUiApplication : Application, IXamlMetadataProvider`（轉發 `XamlControlsXamlMetaDataProvider`）+ `WindowsXamlManager.InitializeForCurrentThread()` + `Application.Resources.MergedDictionaries.Insert(0, new XamlControlsResources())`。**少任何一件，控制項全部退化成直角無色方塊**（PowerToys 遷移指南原話：「Omitting it gives you controls with no visual appearance」）。在 `Application` 建構子裡碰 `Resources` 會拋 `COMException 0x8000FFFF`，所以順序是：建 Application → 建 `WindowsXamlManager` → 之後才合併字典。
2. **第一個 XAML 物件必須晚於 `WinUi.EnsureStarted()`**：否則 `NavigationView..ctor()` 直接拋 `COMException 0x8001010E (RPC_E_WRONG_THREAD)`，堆疊指向 `_INavigationViewFactoryMethods.CreateInstance`。`SettingsUi.Build()` 第一行就是 `WinUi.EnsureStarted()`。
3. **设置必须是真 WinUI `Window`**（`WinUiWindow` + `MicaBackdrop`）。WPF `Window` 用自家表面填滿客戶區，DWM backdrop 被壓在下面——`DwmExtendFrameIntoClientArea(-1)` 和 `DwmSetWindowAttribute(DWMWA_SYSTEMBACKDROP_TYPE, 2)` 全部回 S_OK，畫面卻仍是實心深灰。`DwmMaterial` 留給「非 WinUI 的視窗想要 DWM 材質」這種未來需求。
4. **右鍵選單＝島內原生 `MenuFlyout`，島只是 1×1 錨點**：列規格照 TFMP `ShowMediaContextMenu`（10334–10556）與 `MakeActionContextMenuItem`（10234–10265）——12 px `FontIcon`、勾選在圖示槽、32 DIP 列高、子選單 chevron、分隔線。表面是 `MenuHost` 的 `HwndSource`（`FluentMonitorMenuIsland`、`WS_POPUP|WS_CLIPCHILDREN|WS_CLIPSIBLINGS`、`WS_EX_TOOLWINDOW`、1×1、`RootVisual = Brushes.Black`）+ `DesktopWindowXamlSource.Initialize(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd))`；`SystemMenu` 用 `_flyout.ShowAt(_host.Anchor)` 彈出。**flyout 必須 `ShouldConstrainToRootBounds = false`**（`Build(entries, constrain: false)`）：選單有兩個子選單（`src/App.xaml.cs:758` 語言、`:765` 字體大小），約束在島內會被切掉 —— 所以別再想把島撐成選單大小，也別用 `MenuFlyoutPresenter.DesiredSize` 去決定島的尺寸（那條路走過：量得到 137x448 px，子選單還是出不去）。代價是框架把 flyout 壓克力換成不透明 `FallbackColor`（[#9521](https://github.com/microsoft/microsoft-ui-xaml/issues/9521)）；本機 26H2 26300 上真 WinUI 視窗本來就沒有材質（設定窗 `MicaBackdrop` 取樣均勻 #202020、`DWMWA_SYSTEMBACKDROP_TYPE` 讀回 3、accent policy 回成功而畫面無模糊、`DWMWA_BORDER_COLOR(34)` 被回絕 `0x80070057`），所以沒有損失。**三條舊框架路線別重試**：① `FlyoutBase.SystemBackdrop = DesktopAcrylicBackdrop`（[#10087](https://github.com/microsoft/microsoft-ui-xaml/issues/10087) 說對 Flyout 有效）在本機靜默失效 —— setter 不拋、日誌印「已应用」、畫面仍不透明；② 對選單的 popup HWND 下 `DwmSetWindowAttribute(38, DWMSBT_TRANSIENTWINDOW)` 也沒用 —— 那個 HWND 是 `Microsoft.UI.Content.PopupWindowSiteBridge`、`ex=0x08200008`（`WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST | WS_EX_NOACTIVATE`），表面由 DirectComposition 直接送出，沒有 redirection bitmap 可模糊（2026-11-24 日誌：`右键菜单材料 hwnd=0x01290B94 类名=Microsoft.UI.Content.PopupWindowSiteBridge ex=0x08200008 无重定向位图(DWM 无法模糊此窗口)`）；③ 自截圖模糊（已刪的 `MenuWindow` + `MenuBackdrop`）在使用者四項裁決裡被否決。
   light-dismiss 框架不管，自己裝：全域按鍵邊緣偵測 —— Esc 立即關；開選單那一下還在按時不判定；全放開後的第一次按下才用 `GetCursorPos` + `MenuHost.ContainsPoint(x, y)` 判島外關閉。`MenuHost.TryTakeFocus()` 先 `SetForegroundWindow(_hwnd)`，失敗才 `AttachThreadInput(GetCurrentThreadId(), GetWindowThreadProcessId(GetForegroundWindow()), true)` 附著前景執行緒再設一次（提權工具視窗的 `SetForegroundWindow` 直接被拒，實測只有附著這條路有效，截圖 envelope 的 active window 因此變成 `FluentMonitorMenuIsland`）。島內的 flyout **不是**獨立頂層視窗（`EnumWindows` 找不到、類名也不是 `PopupWindowSiteBridge`），所以別用視窗枚舉去量它或定位它；也別用前景視窗判定關閉（前景一直是別的程序，選單會 87 ms 後自關）。
5. **樣式一律走 `FluentStyle.cs` 這一層**：每個顏色、圓角、度量、按鈕模板與動效曲線都照 [`Salyts/Taskbar-Fluent-Media-Player`](https://github.com/Salyts/Taskbar-Fluent-Media-Player)（`taskbar-fluent-media-player.wh.cpp`）搬過來，逐項對照表在 [`fluent-style.md`](fluent-style.md)。**表面程式碼裡不准再出現 `Color.FromArgb`、`FontSize`、圓角數字**——要新值就加進 `FluentStyle` 的令牌區並在對照表補一行。重點度量：卡片 `CornerRadius 8` + `Padding(14,4,14,4)` + `Margin(0,0,0,4)` + 1px 邊框（`BottomEdge(strokeEdge, stroke)`，深色 `Brush(24,255,255,255)`）；列 `MinHeight 44`、`Padding(4,6,4,6)`、兩欄各 `1*`、控制項貼右緣（只有 Combo/Slider/Text 用 Stretch）；頁標題 28pt SemiBold `Margin(0,4,0,14)`；區段 14pt SemiBold `Margin(2,24,0,8)`；內容區邊距 `(28,16,28,28)`；側欄**自建**（`NavigationView` 的 pane 樣式改不動）、寬 240、item 高 36、步進 40、選取 pill 3×16 且 `TranslateY = i*40 + 12`、`FontIcon` 16px + `Spacing 14`；Expander 用 `CornerRadius 8`，折角按鈕 32×32、箭頭 glyph `\uE972` 10px、旋轉 200ms。按鈕自行載入 ControlTemplate（內建模板無視 `Background`，hover/press 一律刷灰），`FluentStyle.Preflight()` 在啟動時預檢並印 `FluentStyle：按鈕模板預檢 …`，載入失敗自動退回資源鍵並 `WarnOnce`。
6. **重排不用 `ListView` 的內建拖曳**：WinUI `ListView` 的 reorder 在 elevated 行程裡是已知崩潰（WindowsAppSDK#896），而本程式永遠提權 —— 所以「項目順序」不是 ListView：`SettingsUi.OrderDrag` 在 `Grid` 列上手寫指標拖曳（`Translation` 跟指標、2 DIP 強調色插入線、放開才提交），▲/▼ 按鈕照舊並存；按壓位移 < 4 DIP 不接管，按鈕仍收得到 click。插入線是覆蓋層，**不要**用插入佔位列：那會移動拖曳正在量測的幾何。
7. **「項目順序」寫回必須先經過 model**：`SettingsUi.CommitOrder` 的順序是 ①`m.ItemOrder = normalized` ②`m.ItemOrderChanged?.Invoke` ③`RenderPage`。只發 callback 的話頁面重繪仍讀舊的 `m.ItemOrder`，第二次按就從舊順序開始、看起來「排序不生效」（2026-11-24 使用者回報）。另外 5/6（CPU/GPU 溫度列）沒有自己的列，改順序時**不能**像舊程式那樣用列表重建 order —— 那會把溫度列從工作列移除；`BuildOrder` 只寫回原本就在 order 裡的槽，並把 5/6 緊接在 0/3 之後（`ComputeLayout` 靠這個相鄰關係疊成同一格）。
8. **CPU/GPU 溫度列（slot 5/6）要有開關才不會「消失」**：它們沒有自己的設定列，只靠 `itemOrder` 裡有沒有 5/6 決定要不要畫（`ComputeLayout` 把 5 疊進 CPU 格、6 疊進 GPU 格）。舊程式的重排會把 5/6 從 `itemOrder` 刪掉且沒有任何 UI 能加回（使用者回報「現在溫度不顯示了」）。現在「外觀 → 項目順序」卡底部有兩列 `ToggleSwitch`（`SettingsUi.TempSwitch` → `WithTemp`，on 時插在 0/3 之後、off 時移除），拖曳與恢復預設都不會再弄丟它們。**列名不能走 `m.MetricTitle(slot)`**：`TaskbarWindow.MetricTileName` 對 5/6 回空字串（它們本來就不是獨立圖磚），第一版因此變成兩顆沒有標籤的裸開關、被使用者看成「下方多了兩個按鈕」；現在兩列各自 `Loc.T("menu.metric.cpu-temp")`／`menu.metric.gpu-temp`，且各自是 `Rows(...)` 裡的一列（中間才有分隔線），CPU 那列再帶一句 `settings.appearance.order.temp-desc` 說明。

## 54. 详情浮窗是 WinUI 3 窗口，页面「建树一次、每 tick 只改 Text」

**適用**：`src/UI/SystemUi/DetailWindowUi.cs`、`DetailPages.cs`、`DetailPages2.cs`、`DetailKit.cs`。

1. **宿主是真 WinUI `Window`**（`MicaBackdrop`、`OverlappedPresenter` 无边框、client 420 DIP 寬 × 560 DIP 上限（高度隨頁，`FitToContent`），依 `GetDpiForWindow` 换算）；WPF 的 `DetailWindow` 与其五个 `*DetailView` 已删除。**WPF 窗挡 Mica**（§53.3）。
2. **页面只建一次树**：`DetailKit.Page { Title, Root, Update(snapshot) }`；`Update` 只更新資料文字、圖表幾何、組成條寬度與長條縮放，不重建視覺樹。每 tick 重建 UI 會在 ScrollViewer 裡閃，也會把滾動位置打回頂部。
3. **定位沿用旧几何**：水平任务栏放列上方/下方、垂直任务栏放左/右侧，最后夹回工作区；跨屏 DPI 分两段定位（先按源 DPI 算，再按目标 DPI 修正）。 **锚点尺寸必须用意图值**（`ScaleDip(ClientWidthDip)` / `ScaleDip(_contentHeightDip)`），不能用 `GetWindowRect(_hwnd)`：`EnsureWindow` 到首次 `Activated` 之间窗口还带着标准框，外框比客区高一个标题列，拿它当高度会把浮窗顶到离任务栏 40+ px 的空中（`DwmMaterial.RemoveWindowBorder` 之后框被剥掉，只剩客区可见）。**宽度固定、高度按页**（用户原话「浮窗的闊度應該一樣但高度可以不一樣，不然會有一些奇怪的空位」）：`MeasureContentHeight()` 只量当前页的 `Root` + `Page.Header.Root`，`FitToContent()`（旧 `GrowToFit`）在首次真实更新后可增可减；每次 resize 都要重新 `PlaceNearOverlay()`（锚点是上缘，长高会压进任务栏、缩矮会悬空），落点写 `详情窗口落点 …` DEBUG 日志、高度写 `详情窗口高度：页 …` 日志备查。
4. **钉选与点外关闭**：`Deactivated` 关窗、`IsPinned` 时不关；`HWND_TOPMOST` + `SetForegroundWindow`（§7）。
5. **已移植到 WinUI 3**：钉选时增加 32 DIP 标题带并向上移动窗口以保持内容锚点，取消钉选时恢复原位置；钉选状态下可从非按钮／滚动条区域拖动窗口。五个详情页都使用共用的行程清单，带 16 px 图示、文件／服务提示及右键结束进程确认；图表恢复数据点悬浮值与时间提示。实现位于 `DetailWindowUi.cs`、`DetailKit.cs`、`DetailInteractions.cs`。提权下仍不要使用 `ListView` 拖曳重排（§53.6）。
6. **行程清单不要装 ScrollViewer**：参考的清单没有卷轴，八列本来就比旧固定 216 DIP 高，套 ScrollViewer 会同时画出卷轴并裁掉最后一列；让列自己撑开、清单撑开页面、页面撑开窗口（`FitToContent`）。
7. **統計格是一欄，不是兩欄**：`DetailKit.Stats(host, rows, margin)` 只建一欄、`StatsGrid.Place` 一律放 `column 0`，呼叫端只給 row（`column`/`span` 參數留在簽名裡只是為了呼叫端讀起來仍像參考的 cell 順序）。參考的兩欄是英文短標籤排版，中文標籤寬一倍而數值隨資料伸長：12 pt 實測 `執行時間：2天 23:29:24` 125.8 DIP、`已提交：18.2 GB / 34.4 GB` 138.1 DIP、`共用 GPU 記憶體：0.2 / 15.8 GB` 167 DIP、`負載類型：Video Decode (27.8%)` 177 DIP，而半欄只有 ~152 DIP —— 任何「這幾列兩欄、那幾列整行」的混合都會今天成立、明天換行；換行的 `標籤：值` 第一行留半截空隙，整塊就不再像表格。
7b. **CPU 名稱是量值塊的第一行**：`detail.cpu.label.name` 是 `名稱：`（三語都帶冒號，跟 `detail.gpu.label.name` 一致；漏冒號就是使用者說的「少了一個引號」），走 `StatsGrid.LabeledCell(0, 0, …, oneLine: true)`，位置对齐 GPU 页（名称格紧邻指标格、在折线图之下），不要再塞进 `PageHeader.Subtitle`。**名称一律一行**：`AMD Ryzen 7 7800X3D 8-Core Processor` 在 12 pt 约 330 DIP（420 DIP 窗口的内容宽是 380 DIP，刚好放得下；更长的型号仍会超），换行会让这一列变成两行高、跟相邻列错位；`oneLine: true` 走 `NoWrap` + `CharacterEllipsis`，完整字符串放 ToolTip（磁盘名与 GPU 名同样处理）。
7c. **温度放页首右侧**：CPU 与 GPU 都是 `header.Big = "12% · 48°C"` + `header.BigSize = 18`（无温度时退回纯百分比与 `DetailKit.HeaderTitleSize`），不要额外占一个指标格；GPU 取当前分页显卡的温度，不是 GPU 0。
8. **地址与两段数值各占整行**：三个 IP、`已提交`、`共用/專用 GPU 記憶體` 都独占一行（单栏之后自然成立）。IPv6 值用 `TextWrapping.Wrap` 而不是省略号 —— 截断的地址就是错的地址。

## 55. 长文件不要「整读再整写」：文件工具只回 ~978 行

**適用**：任何 >900 行的源码档（本仓 `App.xaml.cs` 1423 行、`TaskbarWindow.cs` 5754 行）。

文件读取工具一次最多回约 978 行，**超出的部分静默丢弃**。2026-11-25 把 `src/App.xaml.cs` 整读（需要 1423 行、只拿到 978）后整写回去，档案被砍成 957 行、尾端停在半句注释，编译报 `src/App.xaml.cs(956,10): error CS1513: 必须是 }` —— 那是档尾类别/命名空间的右括号不见了，**不是**某处少写一个括号，别去括号配对里找。

修法优先级：① 只做字串替换（一次性精确替换，其余内容不动）；② 确实要整档重写时按 `offset`／`limit` 分段读（例如 1–950 + 951–1900）拼成完整内容再写；③ 已经截断时别用 `git show HEAD:…` 的旧版本顶替（会把未提交的改动一起回退）—— 从同一轮打过的最新源码 zip 取档，再重套那几个未提交的小改动。

写回后一定要 `dotnet build`：CS1513 出现在档尾、紧跟在半句注释之后，就是这类截断。

## 56. 岛内 flyout：锚点 IsLoaded 恒 false、未就绪时 ShowAt 静默 no-op、岛必须放大成弹窗

**适用**：任何把 flyout 放进 `DesktopWindowXamlSource`（本仓 `MenuHost`／`DetailFlyoutHost`）的场合。

2026-11-25 把详情浮窗从 `Microsoft.UI.Xaml.Window` 改成岛内框架 `Flyout` 时连撞三个坑：

1. **锚点的 `IsLoaded` 永远是 `false`**，即使岛已经在画画（把 `_root` 涂洋红、屏幕上取样 `(255,0,255)` 一样）。`XamlRoot` 是好的、内容也在，只有 `IsLoaded` 不翻。别拿它当「可以 ShowAt 了」的门槛 —— 日志会写成 `锚点状态 XamlRoot=ok IsLoaded=False 内容=ok` 之后再没有下文。
2. **`FlyoutBase.ShowAt` 在树没就绪时是静默 no-op**：不抛异常、`IsOpen` 仍 `false`、也不会触 `Closing`/`Closed`（所以看起来像「开起来又被 light dismiss 关掉」，其实是根本没开）。
3. **`ShouldConstrainToRootBounds = false` 在岛里等于「什么都不显示」**：框架不会为岛内 flyout 建独立弹窗（`EnumWindows` 只看到岛自己 + `DesktopChildSiteBridge` 子窗），内容被裁在岛里 ⇒ 岛还是 1×1 就一片看不见。

落地方案（现在 `DetailFlyoutHost` 的写法）：**把岛放大成弹窗本身**（`_island.FitToRect(left, top, wPx, hPx)`、`constrain = true`），并且用 **`IsOpen` 为重试依据**（`DispatcherQueue.GetForCurrentThread().CreateTimer()`、40 ms、`IsRepeating`，最多 40 次），成功后 `StopRetry()`。**不要**在同一 tick 里 `Hide()` 再 `ShowAt()`：`Hide` 是异步的，会得到「闪烁 + IsOpen=false」；要重定位就在已开的状态下只改岛几何。

另外两条实测事实：岛窗口要 `SetWindowPos(HWND_TOPMOST, …, SWP_NOMOVE|SWP_NOSIZE|SWP_NOACTIVATE)` 才会出现在别的窗口之上（本进程是提权进程，抢不到前景，非 topmost 的岛会被盖住）；岛拿不到前景时用 `MenuHost.TryTakeFocus()`（`SetForegroundWindow` 失败就 `AttachThreadInput` 到当前前景线程再设一次），否则 light-dismiss 会把刚开的弹窗当「点到别处」。

**菜单反过来仍然是不约束**：它有語言／字體大小两个子选单，约束在岛内会被切掉（见 §53.4），所以 `MenuHost` 保持 1×1 锚点 + `constrain = false`。两种用法并存，别把其中一个的参数套到另一个上。


## 57. Mica 材质的两条硬约束：`IsInputActive` 绑定窗口激活；材质没挂上时透明根＝纯黑

**适用**：任何给 WinUI 3 表面挂材质的场合（`WinUiWindow` 设置窗、`DetailWindowHost` 详情浮窗、`MicaSurface`）。

1. **框架的 `MicaBackdrop` 把 controller 的 `IsInputActive` 绑到窗口激活**：窗口不是前台就只画 `FallbackColor` `#202020`，而本进程永远提权、几乎抢不到前景 ⇒ 设置窗/详情浮窗会一直是那块平灰。实测（本机 26H2 26300、同一矩形条带取样）：未激活 = `(32,32,32) sd 0.00`；先 `SetForegroundWindow`（失败则 `AttachThreadInput` 到前景线程再设一次）之后 = `(28.7,32.3,40.2) sd (2.24,0.47,3.79)`（偏蓝、有变化）——**同为 `MicaBackdrop`，差别只在是否激活**。
2. **`MicaSurface`（`src/UI/SystemUi/MicaSurface.cs`）自持 `SystemBackdropConfiguration` 并把 `IsInputActive` 恒设 `true`**：材质因此不随焦点掉。`GetDefaultSystemBackdropConfiguration(target, xamlRoot)` **必须传 xamlRoot**（只传 target 是 CS7036），`OnDefaultSystemBackdropConfigurationChanged` 里只更新 `Theme`。
3. **controller 没挂上时，透明根＝纯黑**：`SystemBackdrop.OnTargetConnected` 里的 `AddSystemBackdropTarget` 抛掉/不支持时什么都不会画，而「有材质」时 root 必须是 `Transparent`（否则盖住材质）⇒ 画面全黑。所以 `MicaSurface` 公开 `Painted`，宿主在挂上后立刻读它，并**让 root 恒为 `Transparent`**：变的是树内那一层——材质可用时用材质层画刷，不可用时（`Painted`=false、关闭透明效果、Windows 10）换成不透明系统画刷 `SolidBackgroundFillColorBaseBrush`（2026-11-26 起 `DetailWindowUi.ApplySurfaceLayer`；`WinUiWindow` 仍走 `FluentStyle.WindowBackground()`，`FluentStyle.MicaLayer()` 已删除）。**回调里绝不能让异常逃出去**，那会把整个窗口带死。
4. **别用 `RemoveWindowBorder` 去「理顺」材质窗**：它设 `DWMWA_NCRENDERING_POLICY = DWMNCRP_DISABLED`，而材质正是画在 non-client 带上 ⇒ 一并杀掉。材质窗只走 `DwmMaterial.ApplyMaterialFrame`（暗色 20 + `DWMWA_BORDER_COLOR`=NONE + 圆角 33），**不碰 NCRENDERING**。
5. **两条已经证伪的路线别重试**：① 裸 Win32 `WS_POPUP` + `DWMWA_SYSTEMBACKDROP_TYPE(38)=2`（`DWMWA_USE_IMMERSIVE_DARK_MODE` + `DwmExtendFrameIntoClientArea(-1)` 都回 S_OK、读回 `type38=2`/`dark20=1`）—— 画面纯黑 `(0,0,0) sd 0`；② 根透明 + 不挂材质 —— 同样纯黑。同时：同一矩形位置上**原版 WinUI 3 探针窗**能量到真 Mica，所以「本机全局没有 Mica」这个结论是错的，问题只出在宿主方式与激活状态上。
6. **窗框那一圈 1–2 px 亮线不是我们画的**：原版 WinUI 探针窗也有，是本机 DWM 默认窗框高光；`DWMWA_BORDER_COLOR(34)` 设得进但 `DwmGetWindowAttribute` 在本机回 `0x80070057`（读不回来），别拿它当验收项。

## 58. 详情浮窗重新是真 WinUI `Window`（岛内 flyout 方案已废）

**适用**：`src/UI/SystemUi/DetailWindowHost.cs`（`DetailFlyoutHost.cs` 已删除）。

§56 记录的是「用岛内 flyout 撑成弹窗」那一版，**现在不用了**：详情浮窗是货真价实的 `Microsoft.UI.Xaml.Window`（`OverlappedPresenter.SetBorderAndTitleBar(false, false)` + `IsAlwaysOnTop`），内容交给 `_window.Content`，材质走 §57 的 `MicaSurface`。建立顺序：`WinUi.EnsureStarted()` → `new WinUIWindow` → `ExtendsContentIntoTitleBar = true` → `Content = content` → `SystemBackdrop = surface` → `Win32Interop.GetWindowFromWindowId` → `DwmMaterial.ApplyMaterialFrame` → `Closed`；`Show()` 里 `AppWindow.Move` + `ResizeClient` → `Activate()` → `ForceForeground()` → **之后**才 `SetBorderAndTitleBar(false,false)`（先去掉边框会让材质/内容不上屏）→ `SetWindowPos(HWND_TOPMOST, …, SWP_NOACTIVATE)`。

light-dismiss 自己装（`DispatcherTimer` 80 ms + `GetAsyncKeyState` 边缘侦测：Esc 关、全放开后的第一次按下且 `WindowFromPoint`+`GetAncestor(GA_ROOT)` 不是自己就关），**不要挂 `Activated`/`Deactivated`** —— 提权进程拿不到前景，会像选单那样开起来 ~87 ms 就自关。

## 59. 右键菜单 light-dismiss：命中测试要看「真弹窗 HWND」，不能只比 1×1 岛

**适用**：`src/UI/SystemUi/SystemMenu.cs`。

旧写法是 `_host.ContainsPoint(cursor.x, cursor.y)` 才不关（`AnchorSizePx = 1`），而岛只有 1×1 ⇒ 菜单一旦弹出，鼠标停在**菜单项上**也算「外部点击」，按下就整张菜单消失（用户看到的「点单项没反应」）。

现在的判定（`IsOverMenuSurface`）依次是：① 岛自身 rect（`ContainsPoint`）；② `WindowFromPoint` 取命中窗，0 就是外部；③ `GetAncestor(hit, GA_ROOT)`（回 0 就用 hit）；④ 等于岛的 HWND ⇒ 内部；⑤ `GetWindowThreadProcessId` 的 pid 不是本进程 ⇒ **外部，立即收合**（点别的程序必须能关）；⑥ 本进程且类名等于 `Microsoft.UI.Content.PopupWindowSiteBridge` ⇒ 内部（主菜单与子菜单都住在这种弹窗里）。任何其他本进程窗口（工作列覆盖层等）算外部。

另外两条同源修复：**打开失败要重试** —— 框架卸载旧 flyout 是异步的，同一 dispatcher turn 里 `Hide()` 后立刻 `ShowAt()` 会静默不弹（快速右键两次曾变成完全没有菜单），所以 `Show()` 只做分流（`_open` 或 `_showPending` 时置 pending、`BeginInvoke(Background)` 再走 `Open()`），`Open()` 末尾 `if (!_flyout.IsOpen) StartOpenRetry()`（40 ms、最多 8 次，失败写 WARN 再 `Hide()`）。

## 60. 悬浮模式的可恢复性：保存的坐标必须是「仍存在的显示器上的点」

**适用**：`src/App.xaml.cs`（`ValidateFloatingHome`／`ClampFloatingOpacity`／`HookDisplayChanges`）、`AppSettings`、`TaskbarWindow` 的 clamp 分支。

`FloatingAllowOutOfBounds = true` 时建立窗会**跳过 clamp**（`TaskbarWindow.cs:1407-1433`），于是「曾经在副屏」的 `FloatingX/Y` 在副屏拔掉后永久落在不存在的坐标上，卡片再也回不来。现在有两道闸：① 启动时（`SetFloatingMode` 之前）与 `SystemEvents.DisplaySettingsChanged` 时，用 `MonitorFromPoint(point, MONITOR_DEFAULTTONULL)` 判定保存点是否仍在某台显示器上，不在就清 `FloatingX/FloatingY` + `TrySaveConfig()` + 回落默认落点（并 `CloseDetail()` 后重新 `SetFloatingMode(true, null, null)`）；② `FloatingOpacity` 低于 `MinFloatingOpacity = 0.35` 时抬回（否则用户把卡片调成全透明等于「消失」）。
**顺序有讲究**：必须在 `StartTaskbar()` 里 `_taskbars.SetFloatingMode(...)` **之前**跑 —— `Start` 会冻结一份配置快照，之后再改没人读。贴边隐藏/全屏时隐藏的 Owner 不变量（§38/§39）不受影响：这里只动 home 坐标与模式重设，不碰 slide/hide。

## 61. 本机「所有 WinUI 3 窗口全黑」通常是合成层坏了，不是你的回归

**适用**：任何「WinUI 表面上屏失败」的排查起点。

2026-11-26 凌晨的症状：设置窗、详情浮窗、连自己写的 `new Window{ Content = 红色 Grid }` 最小窗，截图全是 `(0,0,0)`，而同一时刻 WPF（工作管理员）与 Chromium 一切正常；日志里 `Activate=True visible=True 前台=…` 全对。判据与处置：

1. **先杀 DWM 试一次**：`Stop-Process -Name dwm -Force`（DWM 由系统自动重启，不需管理员）。有效 ⇒ 就是合成会话坏了，继续改代码只会把自己绕进去；无效 ⇒ 仍需重开机/登出（当时反复建立/销毁 WinUI 窗口数小时后 `dwm` 重启也不再有用了）。
2. **`PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT=2)` 对 WinUI 3 窗口回 0**，拿不到内容，别当证据；`ffmpeg -f lavfi -i ddagrab`（DXGI Desktop Duplication）在本机直接挂死不出图，也别当工具。
3. **验收是使用者的事**（AGENTS.md「UI testing is the USER's job」）：交付时给可重現的 checklist，别在仓里堆自制截图 harness。要确认「XAML 有没有画」这种纯代码问题的临时探针用完即删（`RenderTargetBitmap` 倒 BGRA 是唯一可靠的渲染 oracle，但它证明的是「树画了」，**不是**「上屏了」）。
4. **截图判读务必先对矩形**：工作管理员（提權、1036×771）与残留探针窗会正好压在取样点上，曾把工作管理员性能页当成「我们的设置窗」读了一整轮。取樣前先 `EnumWindows` 列出可見窗 + 矩形 + class，确认没别的窗盖住。
## 62. 这台机器上 `dotnet build` 会「假成功」：没重编译也报 0 error

**适用**：任何「改了源码但行为没变」的时刻（2026-11-26 一整天都在这里打转）。

`DOTNET_EnableWriteXorExecute=0 dotnet build FluentMonitor.csproj -c Debug` 只用 2.4 秒就回「建置成功。0 个警告 0 个错误」，而 `bin/.../win-x64/FluentMonitor.dll` 的 `LastWriteTime` **完全没变** —— 增量判定认为 up-to-date，命令没编译任何东西。之前所有实机观察都可能来自旧二进制。三个判据/措施：

1. 一律 `-t:Rebuild`（约 7–9 秒），并在建置后量 `ls -l --time-style=+%H:%M:%S` 的 dll 时间戳等于「现在」。
2. 更硬的判据：在 dll 里找只存在于新代码的 UTF-16 字符串字面量（.NET 的 `#US` heap 是 UTF-16LE），例如 `selftest`、`detail.sections` 的 ASCII 字节对；`python` 里 `data.find('selftest'.encode('utf-16-le'))`。找不到就是没编译进去。
3. **必须先停 app 再 Rebuild**：`touch <exeDir>/shutdown.sentinel` → `sleep 14`。顺序颠倒会得到「38 个警告 / 2 个错误」（MSB 拷贝失败，文件被锁）且 dll 不更新；更糟的是 `-t:Rebuild` 会先清输出目录，编译失败时 `FluentMonitor.exe` 直接不存在，`cmd.exe /c start "" FluentMonitor.exe` 只回「系统找不到文件」。

## 63. 自我提权（runas）的进程拿不到环境变量：自测开关只能用文件旗标

**适用**：任何想用 `TM_*` 环境变量给 FluentMonitor 加临时行为的日子。

App 在 `RunElevationGate` 里用 `ProcessStartInfo{ Verb = "runas" }` 重启自己，提权链路不继承环境，于是 `TM_MICA_LIGHT=1 cmd.exe /c start "" FluentMonitor.exe` 里的变量**到不了** app（`cmd.exe /c echo %TM_MICA_LIGHT%` 有值也没用，那只是 cmd 自己）。2026-11-26 因此误判「材质主题不影响画面 ⇒ Mica 没挂上」。正确做法：`System.IO.File.Exists(Path.Combine(AppContext.BaseDirectory, "probe-xxx"))` 的文件旗标，用完删旗标（探针代码在交付前必须整个删掉）。

## 64. 详情浮窗「不像原生 Mica」的真因：材质之上缺一层内容区覆盖层

**适用**：`src/UI/SystemUi/DetailWindowUi.cs`（`ApplySurfaceLayer` / `CreateSurfaceLayerElement`）、根 Grid 的背景、任何 Mica 表面「材质明明挂着却灰暗扁平」的判断。

同一屏幕矩形 (8,488) 420×896 逐像素比对（右侧同位置摆一个 `ms-settings` 原生窗做对照）：

| | 主色 | 相对原生 |
|---|---|---|
| 桌布本身 | 平滑渐变 | — |
| 修正前（根直接透明，材质裸露） | `#1E2024`/`#1E2025`/`#1E2026` | 暗约 11 级 |
| 加上 `LayerFillColorDefault`（卡片层） | `#26272A`/`#26272C` | 差 +3/+4/+5（≈1.5%） |
| WinUI 原生设置窗 | `#292B2F`/`#292B30`/`#292B31` | 基准 |

反推：白覆盖 α≈0.047–0.049，正是 `LayerFillColorDefault`（浅色 `#80FFFFFF`、深色 `#4C3A3A3A`，实测 `#4C3A3A3A`：0.298×58+0.702×30=38.4 对上实测 38–39）——所以当初补的是**卡片层**。2026-11-26 起改用原生内容区那层 `LayerOnMicaBaseAltFillColorDefault`（WinUI 1.8 `generic.xaml`：浅色 `#B3FFFFFF`（α 0.702）、深色 `#733A3A3A`（α 0.451）），比卡片层更淡。

**2026-11-26 已并排实测**（同一矩形 (0,496) 436×896，`CopyFromScreen` 抓整屏再裁切；桌布是 Wallpaper Engine 动态桌布，所以成对抓图间隔 ≤1 s，只比同一对）：

| | 主色（全图众数） |
|---|---|
| 详情浮窗（树内 `LayerOnMicaBaseAlt` 层 + Mica） | `#2A2C2E`／`#2A2C2F`（RGB 42,44,46／42,44,47，占 48%） |
| 同矩形原生设置窗 | `#292B2F`～`#292B32`（RGB 41,43,47～41,43,50） |
| 差 | +1/+1/−1，肉眼不可分 |

5 对连续帧复现同一结果。两个方法上的坑：① 别用「平坦块均值」横向对比——设置窗的平坦块里混了导航栏与卡片色，众数才是内容区底色；② `PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT)` 对 WinUI 3 窗返回**纯黑**（436×896 全 0），只能 `CopyFromScreen` 抓合成结果。左栏逐行亮度最大跳变 ≤1 级 ⇒ 内容区被这层铺满、两行之间没有亮缝；标题带不盖层，实测 40.5,42.5,46.6，比内容区暗约 1.5 级（裸 Mica 低于叠层）。要点：

- **层必须在视觉树里**：`{ThemeResource …}` 只有在树内才会按 `RequestedTheme`/`ActualTheme` 解析并随主题切换更新；树外用 `XamlReader` 解析出来的是**静态快照**，主题一换就不跟。做法是每次重建新造一个 `<Border Background="{ThemeResource LayerOnMicaBaseAltFillColorDefaultBrush}"/>` 放在根 Grid 的 index 0（Z 序在所有内容之下），钉选带与顶部标题区**不盖**这一层，让纯 Mica 透出。
- **别用「取样 sd=0 ⇒ 没材质」下结论**：暗部桌布本来就接近均匀。可靠判据是「强制浅色主题后主色变亮」和「根涂 Lime 后整窗纯绿」（XAML 上屏链路自证）。
- 别再写死色码：以前成功/失败是两种外观（`#B3FFFFFF`/`#0DFFFFFF` 常量 vs 解析出的画刷）。现在唯一来源是树内 `{ThemeResource LayerOnMicaBaseAltFillColorDefaultBrush}`，`XamlReader` 取到的 `Background` 只当「读不到画刷」的兜底。**`XamlReader` 必须写全名（`Microsoft.UI.Xaml.Markup`），写 `WUXM.XamlReader` 会 CS0234。**
- 材质**成功**时：根背景恒 `Transparent`，由这一层提供 Fluent 表面（裸露材质＝上表的「暗 11 级」，不透明底色则把材质完全遮住）。材质**失败**时：同一层换成 `SolidBackgroundFillColorBaseBrush`（不透明系统画刷，不写死色码）；`WinUiWindow`（设置窗）仍用 `FluentStyle.WindowBackground()`。

## 65. WinUI 窗去边框会连 DWM 圆角/高光/阴影一起删掉；client 尺寸还差一个 caption band

**适用**：`src/UI/SystemUi/DetailWindowHost.cs`（`ApplyBorderless`／`ResizeClient`／`PlaceClient`）。

1. `OverlappedPresenter.SetBorderAndTitleBar(false, false)` 的结果不是「只剩客户区」，而是 **DWM 不再画圆角、1 px 高光边框和窗口阴影** —— 对比原生设置窗一眼就能看出「扁平、贴边、像自制面板」。改成 `SetBorderAndTitleBar(true, false)`：标题栏仍隐藏，但边框/圆角/阴影由 DWM 正常提供（`IsAlwaysOnTop`／`IsResizable=false` 不受影响）。
2. `AppWindow.ResizeClient(420, 896)` 实测得到 client 420×**927**（多 31 px 的 caption band）。做法：`ResizeClient` 后用 `GetClientRect` 量实得高度，不等就按差值再 `ResizeClient` 一次；日志记「详情浮窗尺寸修正：请求 …，实得 …，改按 …」。
3. `AppWindow.Move` 移动的是**外框**，`AppWindow.ResizeClient`／落点算的是**客户区**。要让客户区左上角正好落在 (left, top)：`GetWindowRect` + `ClientToScreen` 求偏移再 `Move(left-dx, top-dy)`（`PlaceClient`）。否则窗会整体右移/下移一个边框+标题栏的量，工作列上缘对不齐。

## 66. 一个 XAML 元素不能换父再 Add：`0x800F1000`「并未侦测出安装元件」

**适用**：任何「把同一个控件在多个页面/容器间搬来搬去」的重建逻辑（`DetailWindowUi.BuildPage` 的 ✕/钉住按钮、header hoist）。

在已打开的详情浮窗上切页（`ShowColumn` → `BuildPage`）会抛：

```
System.Runtime.InteropServices.COMException (0x800F1000): 並未偵測出安裝元件。
  at Microsoft.UI.Xaml.Controls.UIElementCollection.Add(UIElement item)
  at FluentMonitor.UI.SystemUi.DetailWindowUi.BuildPage()
```

要素：① `UIElementCollection.Add` 对被**换过父**的元素会抛这个错，即使已经 `Parent=null`（先用 Panel/Border/ContentControl 三种方式摘下也不行）；② 被 catch 到 `ShowColumn` 的 try 里就 `Dispose` 掉整个浮窗 —— 用户看到的是「换个指标，浮窗自己没了」。结论：**每次重建就新建控件实例**（`CreatePinButton()` 每页一个新按钮，`_pinIcon` 一起换），只把可复用的“状态”留在字段里，不要把控件实例跨树 hoist。

## 67. 详情窗的 XAML 主题必须和材质同源

**适用**：`DetailWindowUi.BuildShell`／`OnThemeChanged`、`MicaSurface.OnTargetConnected`、`FluentStyle.IsLight`。

`_root.RequestedTheme` 曾读 WPF 的 `iNKORE.UI.WPF.Modern.ThemeManager.Current.ActualApplicationTheme`（只跟随 app 级开关），而 Mica 控制器主题与所有 Fluent 画刷读 `FluentStyle.IsLight`。强制/覆盖成浅色后：材质变亮、页面树仍是 Dark ⇒ 白色文字压在近白表面（`#F8F9FC` 占 79%），整页不可读。修法：两处都改成 `FluentStyle.IsLight`，让「材质主题 / 根层画刷 / 元素默认前景」只有一个真相源；改完浅色页实测黑字可读（`final-light.png`），深色页主色仍是 `#26272A`–`#26272C`、与改前一致（`final-dark.png`）。

**2026-11-26 起材质那一侧改读 `ActualTheme`。** `MicaSurface.ThemeSource`（`DetailWindowHost` 传进来的根元素）在 `OnTargetConnected` 与 `OnDefaultSystemBackdropConfigurationChanged` 都用 `Resolution = ActualTheme`，顺序是 `ActualTheme` → 仍为 `Default` 再读 `RequestedTheme` → 再回退 `FluentStyle.IsLight`；并订阅 `ActualThemeChanged` 即时同步。`RequestedTheme` 仍由 `FluentStyle.IsLight` 写，所以「根层画刷／元素默认前景／材质」现在真的同源：**`RequestedTheme` 一变**，`SystemBackdropConfiguration.Theme` 与树内层就一起变。`ThemeSource` 为 null 的窗（没有根元素可参照）退回 `FluentStyle.IsLight`。

**但「换主题时浮窗会跟上」这句话 2026-11-27 被实测推翻了。** 钉选浮窗开着、深 → 浅 → 深切换（广播 `ImmersiveColorSet` 之后 +1 s / +3 s 各截一张，共 6 帧），六帧主色**全是** `42,44,46`，内容带 39.3–40.0 / 42.0–42.6 / 50.1–50.7——浮窗一帧都没动。原因不在浮窗而在整支进程：`FluentStyle.RefreshTheme()` 只在 `!_themeKnown` 时被调用（`src/UI/SystemUi/FluentStyle.cs:203`），全仓**没有任何主题变更监听**（没有 `WM_SETTINGCHANGE` / `ImmersiveColorSet` / `UserPreferenceChanged` 订阅；只有前景钩子的 `SetWinEventHook`），所以 `FluentStyle.IsLight` 永远停在启动那一刻的值，`RequestedTheme` 从不变化，`ActualThemeChanged` 自然也就不会触发。同一轮里「启动时就设成浅色」是完全正常的（浅色 5 轮主色 `251,251,253`，与原生设置窗差 +2/+1/+2）。要做「运行中跟随」得先加应用级主题监听（刷新 `FluentStyle` 后对已开着的详情窗调 `ApplyTheme()`），那会同时改到任务栏覆盖层，属独立课题，本轮不做。

## 68. 详情页五页走查基准（2026-11-26，工作区 1376 DIP，DPI 96）

换密度/分节/布局后先用这组数字对回归：页 0 CPU 实测 **896.0** DIP（888→896 二次量测）、页 1 記憶體 **687.0**、页 2 磁碟 **763.0**、页 3 GPU **736.0**、页 4 網路 **685.0**；全部「normal 适配」，无 ScrollViewer、无分节。落点一律贴工作列上缘 1392（`top = 1392 - clientHeight`），client 宽 420。日志 oracle：`详情窗口密度：页 N 第 1 次量测，密度 normal 需要 X DIP，上限 Y DIP` → `normal 适配` → `详情窗口高度：页 N 实测需要 Z DIP，X → Z` → `详情浮窗落点 left/top 尺寸`。



## 69. 使用者看得见的「简体」字串有三个来源，不在 XAML 里

症状：繁体用户抱怨「引导界面没有繁体化」「网络页的连线还是简体『有线』」。三个真因，分别修：

1. **语言未设置时默认简体。** `AppSettings.UiLanguage` 为 null（全新解压的文件夹没有 settings.yaml）
   时 `Loc.Parse(null)` 回 `Lang.ZhCn`，而引导窗与提权询问都在用户能在设置里改语言之前就建好了。
   修法：`Loc.SystemCode()` 读 `CultureInfo.CurrentUICulture.Name` 兜底，
   调用点改成 `Loc.Current = Loc.Parse(_config.UiLanguage ?? Loc.SystemCode())`（App.xaml.cs 两处：
   RunElevationGate 与 StartTaskbar）。
2. **采样器里写死的中文字面值。** `NetInfoSampler.FillConnection()` 把有线网卡写成 `"有线"`
   直接塞进 `NetInfo.ConnectionType`，详情页 `ConnectionText()` 原样显示，绕过 `Loc`。
   语言档早就有 `detail.net.connection.wired`（zh-CN 有线 / zh-TW 有線 / en Wired）。
   同理 `ClashSampler.TestConnection()` 的六种结果（连接正常/认证失败/超时/无法建立/失败/无法解析）
   也已存在 `settings.sampling.net.clash.result.*`，改走 `Loc.T` / `Loc.F`。
   教训：**任何要塞进 UI 模型字段或回传给人看的字符串都必须过 Loc**；日志字符串保持中文是刻意的。
3. **对已翻译的字串再翻一次。** `StartupGuideWindow` 的 XAML 用 `{loc:Tr dialog.setup.title}`，
   构造子里又写了 `Title = Loc.T(Title)`。此时 Title 已经是译文，`Loc.T(译文)` 既不是 id，
   反向表（只由 zh-CN 的值构成）也查不到，于是每次都打 `缺少本地化 id: …` 警告。
   教训：`{loc:Tr}` 负责的属性不要再在代码里 `Loc.T` 一次。
## 70. 框架相依版把 753 個檔案壓到 17 個，代價是兩個執行時

使用者要求「檔案越少越好」，於是從自帶執行時改成框架相依版：

```xml
<WindowsAppSDKSelfContained>false</WindowsAppSDKSelfContained>
```
```powershell
dotnet publish FluentMonitor.csproj -c Release -r win-x64 --self-contained false -o dist\publish
```

結果：**17 個檔案 / 22 MiB**（原本 753 檔 / 283 MiB）。留下來的是 `FluentMonitor.exe`、
`FluentMonitor.dll`（Costura 已把 LibreHardwareMonitor、WebView2、Mono.Posix 等內嵌進去）、
`FluentMonitor.pri`、`deps.json`/`runtimeconfig.json`、`Microsoft.WindowsAppRuntime.Bootstrap.dll`、
`WebView2Loader.dll` 與幾個 System.* 附屬組件。

**代價（必須寫在 README，否則使用者只會看到「無法啟動」）：**
- .NET 8 Desktop Runtime（x64）——Windows 不附帶（Windows 只有 .NET Framework 4.8.1）。
- Windows App Runtime **1.8**（要與 `Microsoft.WindowsAppSDK` 套件的 1.8 主次版本相符）——
  只有裝過 WinUI 3 應用才會有；較新的 Windows 組建會以 `Microsoft.WindowsAppRuntime.CBS.*`
  形式內建一部分，但不能假定。

**踩到的坑：** 用 `robocopy /E /XD bin obj dist logs history` 搬專案時，`/XD` 認的是「目錄名」，
於是 `src/History/` 與 `src/UI/History/` 一起被排除，建置出現
`error CS0246: 找不到類型或命名空間名稱 'HistoryStore'`（三處）。搬完要對照
`find <old>/src -type f | wc -l` 與新目錄的檔案數；兩邊不同就是被 /XD 吃了。

## 71. 详情浮窗隐藏即释放材质；两份进程图示快取要有上限

**适用**：`src/UI/SystemUi/DetailWindowHost.cs`（`AttachMaterial`/`DetachMaterial`）、`src/UI/SystemUi/DetailInteractions.cs`（`DetailProcessIconBridge`）、`src/UI/Common/ProcessIconCache.cs`。

详情浮窗**每次打开都新建一扇窗**（`src/App.xaml.cs` 的 `ToggleDetail` 里 `_detail = new UI.SystemUi.DetailWindowUi(source, _sampling)`），所以「隐藏」本身不省内存：隐藏之后 XAML 树、`MicaSurface` 与 `MicaController` 全都还活着，已附着的 controller 仍持有合成目标、D3D 设备与自己的表面。

2026-11-26 实测（`docs/memory-measurement.md` §8，单机 n=2）：30 次开合在私人工作集上留下 **+72…+104 MB**（约 2.5 MB/次），当天日志里 62 次打开对应 **62 个不同的 `hwnd`**（`ApplyMaterialFrame` 只在 `EnsureCreated` 里调用，所以每扇都是新窗），而当时没有任何代码调 `DetailWindowUi.Dispose()`——`Close()` 只是 `_host.Hide()`。

- **`Hide()` 里 `DetachMaterial()`：先退订 `PaintedChanged`，再 `SystemBackdrop = null`。** 顺序不能反——先把 backdrop 置 null 会经 `OnTargetDisconnected` 报 `Painted=false`，宿主于是把树内那层切成不透明 fallback，下次打开就要先闪一帧平底色才回到 Mica。`Show()` 在显示前 `AttachMaterial()` 挂一个新的 `MicaSurface`（`ThemeSource` 仍指向同一个根元素），所以第一帧就有材质；万一挂失败，`OnMaterialChanged` 会把层切成不透明兜底。`Dispose()` 走同一条路径，controller 只释放一次。

**`Close()` 现在是 `Dispose()`（`c6ce1cf`）。** 关窗就把 WinUI 窗销毁：下一次点击本来就要重建 `DetailWindowUi`，留着那扇隐藏的窗只换来泄漏。同一套量测里，这把「详情1次 → 详情30次」的增量从 +72…+104 MB 压到 **+17 / +19 MB**，末端从 264 MB 降到 **192 MB**；残余约 0.6 MB/次，2026-11-27 的长跑定位了它（见下）。

**残余是原生合成对象，不是托管对象（2026-11-27，`long` 剧本，`docs/memory-measurement.md` §11）。** 每 50 次开合采一个点、取 50–200 次共 150 次开合的斜率：私人工作集 **+403 KB/次**、Private Bytes **+600 KB/次**，而托管堆只有 **+38 KB/次**；**顶层窗口数与线程数斜率为 0**（不是窗泄漏、不是线程泄漏），句柄 **+30.6/次**、GDI **+16.7/次**。约 190 次时的句柄类型普查：`Section` 2289、`DxgkCompositionObject` 1926、`Event` 1307、`Composition` 356、`WaitCompletionPacket` 262、`Semaphore` 184……全是 DirectComposition/DXGI 的合成对象与它们的 backing `Section`、外加等待原语。

- 结论：**关窗后留下的是 WinUI 3 / Windows App SDK 的合成资源**（原生），托管侧没有可断的引用，所以这条不要去找「谁还持有页面树」——那种修法量不到效果。上游 issue 编号未查证，别编。要再压只能在「少建窗」上做（例如复用一扇窗并彻底清内容），那是有风险的改动，不是修 bug。
- 弱引用普查（`Bench/InstanceTracker`）列里的 `alive_objects` **在没强制 GC 的那一行不是泄漏证据**：它含「只是还没回收」的对象。长跑的 `GC后` 行（`ForceCollectAndReport`）才是判据。
- **强制 GC 只准出现在基准里**：`ForceCollectAndReport` 连着两次 `GC.Collect` + `WaitForPendingFinalizers`，只在 exe 旁有 `memory-bench.flag` / `memory-trace.flag` 时才会被调用，**永远不许进 `TrimMemory` 或任何常规路径**（§20）。
- **图示快取**：`DetailProcessIconBridge.s_winUiIcons` 与 `ProcessIconCache._byPath` 都以 exe 路径为键、原本无上限。现在各是 **64 笔 LRU**（`LinkedList` 记最近使用，`TrimToLimit` 淘汰最旧），且在详情浮窗 `Close()` 时清掉 WinUI 那一份——PNG 还在临时目录里，重开只是重新解码，不必再跑 shell 抽取。淘汰一个条目的代价＝它本来也要付的那一次抽取。
- **量测**：`docs/memory-measurement.md`（`memory-trace.flag` 开关、VMMap/`dotnet-counters`/`dotnet-gcdump` 流程、对照表）；GC 设定的落点见 §20。实测数字都在 §10–§12 与 `docs/memory-measurement.md` §8–§12（同一台机、每个构建 ≥2 轮）；别把「上限 64」当成「已经省了多少」——它量不到。

## 72. 常駐低記憶體設計：WARP D3D11、DComp Refcount 與按需載入 WPF/WinUI

**適用**：`src/UI/TaskbarWindow.cs`（`CreateDeviceResources`）、`src/UI/SystemUi/DetailWindowHost.cs` / `WinUiWindow.cs`、`src/App.xaml` / `src/App.xaml.cs`、`src/UI/Common/WpfThemeLoader.cs`、`src/Sampling/`。

1. **工作列覆蓋層使用 WARP 軟體 D3D11 裝置（失敗才回退 `HARDWARE`），且不得洩漏 COM 指標**：1 FPS 文字覆蓋層不需常駐硬體 GPU 驅動 DLL（`nvwgf2umx.dll`/`nvgpucomp64.dll`）與驅動執行緒池，WARP 也能避開休眠喚醒時的 `0x887A0004` 裝置遺失。`DCompositionCreateDevice(..., out dcompPtr)` 之後 `Marshal.GetTypedObjectForIUnknown` 會 `AddRef`，**必須**在 `finally` 呼叫 `Marshal.Release(dcompPtr)`；`D3D11CreateDevice(..., out deviceContext)` 的 `deviceContext` 也必須立即 `Dispose()`，否則每次覆蓋層重建都會永久洩漏整套 DComp/DXGI/D3D11 物件與數十條執行緒。
2. **`MicaSurface.ThemeSource` 在 `DetachMaterial`/`Dispose`/`Closed` 必須清為 `null`**：`ThemeSource` 訂閱了 `_root.ActualThemeChanged`，若不清掉，長壽命的停泊 `_root` 會把歷次建立的 `MicaSurface` 全部釘在記憶體中。
3. **WPF 軟體渲染 + 按需載入 iNKORE / WinUI 3**：`App` 靜態建構函式設 `RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly`（不拉起 WPF D3D9 / `nvd3dumx.dll`）；`App.xaml` 不預載 `ThemeResources`/`XamlControlsResources`/`FluentWpfCore`，改由 `WpfThemeLoader.EnsureLoaded` 在第一個 WPF 視窗開啟前按需載入（並設 `ShadowAssist.UseBitmapCache = false`）；WinUI 3 不再於啟動期 `Prewarm()`，改於第一次點選浮窗／選單／設定時再初始化。主題切換監聽改走 `SystemEvents.UserPreferenceChanged` + 登錄檔 `AppsUseLightTheme`，避免啟動期引用 `iNKORE` 或 `FluentStyle` 觸發提前載入。
4. **採樣器長跑快取與卸載**：`ProcessCpuSampler`/`ProcessNetSampler`/`ProcessGpuSampler` 的 `_exeByPid` 定期清除已結束 PID；`ClashSampler` 共用靜態 `DataContractJsonSerializer` 並於連續失敗後退避至 5s 輪詢；`SystemSampler.Shutdown()` 一併釋放 `_procGpu`（`PdhCloseQuery`）、`_nvmlGpu`（`NvmlShutdown`）與 `_sensors`。

## 73. 应用内更新：自复制交接（--apply-update）、强制 SHA-256 与用户数据保护

**适用**：`src/Update/AppUpdater.cs`、`src/Update/UpdateApplier.cs`、`src/App.xaml.cs`（`static App()` / `OnStartup` / `OnExit` / `ApplyStagedUpdateAndShutdown`）。

1. **零常驻 HTTP 与受限启动时机**：`AppUpdater` 的每次查询与下载都临时新建并立即 `Dispose` `HttpClient`（不持有长生命周期连接）；启动自动检查在非 `MemoryBench` 时延迟 15s 单次执行（`autoCheckUpdates` 默认 null=开启），静默失败不扰民，仅在发现新版时于右键菜单与 设置 → 关于 提示。
2. **强制校验与 Zip Slip 防护**：只接受 `https://` 且主机属于 `github.com` / `*.githubusercontent.com` 的发布资源；必须同时具备 `.zip` 与 `.zip.sha256` 才允许自动更新，下载后校验整包 SHA-256、安全解压（拒绝路径穿越）、并二次核对包内 `FluentMonitor.exe.sha256`（若存在）。
3. **自复制交接早于一切初始化**：从暂存目录拉起新版 `FluentMonitor.exe --apply-update --pid … --source … --target … --cleanup …` 后，旧实例调用 `Shutdown()` 优雅退出（卸载 SRUM、flush 历史、释放互斥体与日志句柄）。`App` 静态构造与 `OnStartup` 最顶部优先截获 `--apply-update`，**绕过** `Logger.Init()`（避免在暂存目录建 `logs/`）、提权门与单实例互斥体；等旧进程退出后以可回滚复制覆盖目标目录，并**严格跳过** `settings.yaml*`、`logs/`、`history/` 等运行期用户数据。更新后启动的新实例自动继承管理员权限（无二次 UAC），并在后台通过 `--cleanup-update` 仅清理 `%TEMP%\FluentMonitor-Update\` 下的对应子目录。

## 74. Costura.Fody 5.7.0 在 .NET 8 下的並發雙重載入競態（`DirectN` 必須先於 STA 預載）

**適用**：`src/App.xaml.cs`（`StartTaskbar` → `PreloadDirectN`）。

`Costura.Fody 5.7.0` 內嵌的 `ILTemplate.ResolveAssembly` 在 `Common.ReadExistingAssembly` → `Common.ReadFromEmbeddedResources` → `Assembly.Load(byte[])` 之間**無鎖**。2026-12-21 實測：當 `TaskbarWindow` 與 `MediaTaskbarWindow` 兩條 STA 執行緒（或多螢幕 N 條 `TaskbarWindow` STA）在 1ms 內同時首次觸碰 `DirectN`（5.4 MB 解壓約數十 ms），兩邊各自呼叫 `Assembly.Load(byte[])`，在 .NET 8 下會於同一 AppDomain 載入**兩份獨立的 `DirectN` 實例**，導致後續任何跨型別簽章永久拋出 `MissingFieldException`（`D2D1_ROUNDED_RECT.rect`）或 `MissingMethodException`（`DWriteFunctions.DWriteCreateFactory`、`ID2D1DeviceContextExtensions.SetTarget`），覆蓋層完全無法顯示且 watchdog 重啟後仍重現。

- **規則**：不要在 `AssemblyResolve` 內加全域粗鎖（會與 CLR loader lock 形成鎖序反轉死鎖）；改在 `App.StartTaskbar()` 啟動任何覆蓋層 STA 前，於主執行緒單線程呼叫 `[MethodImpl(NoInlining)] PreloadDirectN()` 觸碰 `typeof(DirectN.D2D1_ROUNDED_RECT).Assembly`，確保所有背景 STA 命中 `ReadExistingAssembly` 共用單一實例且零額外常駐記憶體。

## 75. Win11「開始按鈕右側」原生讓位：XAML Diagnostics TAP（`FluentMonitor.TaskbarTap.dll`）與 Windhawk 共存鐵律

**適用**：`tools/TaskbarTap/TaskbarTap.cpp`、`src/UI/TaskbarSpacerClient.cs`、`src/UI/TaskbarLayoutCoordinator.cs`、`src/App.xaml.cs`。

Win11 置中工作列在「開始按鈕右側」並無獨立 Win32 預留槽，覆蓋系統搜尋方塊既醜又受 `UCPD.sys` 限制。改採微軟官方 XAML Diagnostics API（`Windows.UI.Xaml.dll!InitializeXamlDiagnosticsEx` + `IVisualTreeService3` + `IVisualTreeServiceCallback2`）於 `explorer.exe` 內精準設定主工作列 `StartButton.Margin.Right`（零 Windhawk 依賴、零 PDB 下載，實測 Win11 26H2 build `26300` 上 `Start` 與 `ReBarWindow32` 對稱展開精確到 1 px，退出或斷線即時歸零還原）。

2026-12-21 實機排查＋對照 `TranslucentTB`（`ExplorerTAP` commit `b8716c1`）與 `ramensoftware/windhawk-mods`（`windows-11-taskbar-styler` / `taskbar-icon-separators` / `taskbar-margin`）確認的硬規則：

1. **絕對不得持鎖呼叫外部 COM／WinRT**：`AdviseVisualTreeChange` 會在同執行緒同步重入 `OnVisualTreeChange`；若 `SetSite` 持非遞迴 `std::mutex` 呼叫它，MSVC STL 立刻拋 `std::system_error`（`0xe06d7363`）穿透 COM 邊界導致 `explorer.exe` 秒崩並陷入重啟閃爍迴圈。所有 COM 方法必須全程 `try/catch (...)`，且在解鎖後才派發任何 COM 呼叫。
2. **`AdviseVisualTreeChange` 必須由獨立背景執行緒在 `SetSite` 返回後呼叫，且 watcher 為 non-agile `IVisualTreeServiceCallback2`**：在 `SetSite` 內同步呼叫 `IVisualTreeService::AdviseVisualTreeChange` 只會收到 6 個空殼節點（`PopupRoot`/`FullWindowMediaRoot`/`RootScrollViewer`），永遠收不到 `DesktopWindowXamlSource` 與 `Taskbar.TaskbarFrame`。實作 `IVisualTreeServiceCallback2` 並在獨立 `std::thread` 呼叫 `IVisualTreeService3::AdviseVisualTreeChange` 後立刻收到全部 600+ 工作列節點，且必須以 `SysFreeString` 釋放回呼內 4 個 BSTR。
3. **每次呼叫 `InitializeXamlDiagnosticsEx` 必須開啟全新執行緒**：`Windows.UI.Xaml.dll` 每個呼叫執行緒只允許初始化一次 XAML Diagnostics（同執行緒重複呼叫不同 `VisualDiagConnection<N>` 會靜默無效）；掃描 `VisualDiagConnection1..64`（跳過 `0x80070490`）並先確認 `Shell_TrayWnd` 已有 `DesktopWindowContentBridge` 子窗。
4. **取得 `StartButton` 後 1.2s 自動 `UnadviseVisualTreeChange`**：避免 `Windows.UI.Xaml.dll` 持續掛著無鎖的全域 `CompVisualDiag` 與洩漏診斷 handle；僅改寫 `Margin.Right`、完整保留 `Left`/`Top`/`Bottom`；若後續 DPI／主題重建工作列導致 `XamlRoot` 失效，自動驅逐舊節點並重新探測。
5. **Windhawk 共存與影子複本**：
   - 不佔用 XAML Diagnostics 的 Windhawk 模組（`taskbar-clock-customization`、`taskbar-icon-separators`、`taskbar-margin`、`dark-menus` 等）完全相容共存（實機雙模組同開已驗證）。
   - 掛載前掃描 `explorer.exe` 模組清單，若偵測到互斥佔用唯一 XAML Diagnostics 通道的模組（`windows-11-taskbar-styler`、`ExplorerTAP`、`ExplorerBlurMica`）則主動避讓不覆蓋，避免破壞使用者既有主題或觸發衝突視窗。
   - 掛載前先複製 DLL 至 `cache/tap/` 帶版本戳記的影子複本，防止 `explorer.exe` 鎖住建置輸出目錄的 `FluentMonitor.TaskbarTap.dll`；並設 30 秒 Explorer PID 熔斷器，杜絕任何意外重啟迴圈。

## 76. 詳情與媒體浮窗＝Windows 11 開始選單風格（`AcrylicSurface` Base＋分區卡片＋44 DIP 頁尾列）

**適用**：`src/UI/SystemUi/AcrylicSurface.cs`、`DetailWindowHost.cs`、`FluentStyle.cs`、`DetailWindowUi.cs`、`DetailKit.cs`、`DetailPages*.cs`、`MediaFlyoutHost.cs`。

2026-12-22 起，詳情浮窗（5 頁）與媒體／歌詞浮窗統一改採 Windows 11 開始選單視覺語言（設定視窗 `WinUiWindow` 維持原 `MicaSurface`）：

1. **壓克力材質（`AcrylicSurface`）**：改用 `DesktopAcrylicController` + `DesktopAcrylicKind.Base`，**不覆寫** `TintColor`/`TintOpacity`/`LuminosityOpacity` 以直接沿用系統原生開始選單深／淺色毛玻璃配方，並將 `IsInputActive` 恆設 `true`（失焦與釘選不退回平灰）；釋放／隱藏時同樣必將 `ThemeSource = null`（§72）。
2. **有材質時不再疊加 `LayerOnMicaBaseAlt`**：§64 的內容覆蓋層僅適用 Mica；疊在 Desktop Acrylic 上會把毛玻璃霧化成死灰。改由 `FluentStyle.CreateFlyoutFallbackLayer` 在 `Painted=true` 時保持透明、`Painted=false`（Win10／關閉透明效果／`SuppressMica`）才切換為樹內 `SolidBackgroundFillColorBaseBrush` 防全黑。
3. **1 px 中性圓角內邊框＋12 DIP 間距＋四方位動效**：維持 `SetBorderAndTitleBar(true, false)` 與 `DWMWA_BORDER_COLOR = NONE`（留住 DWM 8px 圓角與陰影、避免 Windows 強調色污染外框），由頂層 `FluentStyle.CreateFlyoutFrameOverlay()`（`IsHitTestVisible=false`、`CornerRadius=8`、`1px` 半透明中性線）補上開始選單高光外框；間距統一為 `12 DIP`，進出滑動依工作列四方位（下／上／左／右）自適應。
4. **分區卡片＋44 DIP 微暗頁尾列＋釘選拖曳**：詳情頁（圖表／指標／高佔用程序）與媒體頁（歌詞／播放清單）以 `FluentStyle.CreateFlyoutSectionCard` 分區，行程列具圓角 hover 回饋；兩類浮窗底部共用 `44 DIP` 開始選單微暗頁尾列（`CreateFlyoutFooterBar`），釘選鈕與釘選關閉鈕移入頁尾列（詳情窗不再於頂部長出 32 DIP 標題帶、媒體封面右上角無遮擋），並由頁首／頁尾非互動空白區經 `DetailWindowHost.BeginDragMove()`（`WM_NCLBUTTONDOWN` + `HTCAPTION`）原生拖曳。

## 77. 桌面音樂條（外部行程 `WorkerW` 嵌入＋Win11 Process Loopback 隔離陷阱）

**適用**：`src/Interop/AudioVizInterop.cs`、`src/AudioViz/AudioCaptureEngine.cs`、`DesktopAudioVisualizerWindow.cs`、`AudioSpectrumAnalyzer.cs`。

1. **避免 DirectN `IAudioClient.Initialize(ref tWAVEFORMATEX)` 截斷 `WAVEFORMATEXTENSIBLE`**：Windows 混音裝置 `GetMixFormat` 常回傳 40-byte `WAVEFORMATEXTENSIBLE`（`wFormatTag=0xFFFE`），DirectN 的 `ref tWAVEFORMATEX` 僅封送 18 bytes 會導致 `AUDCLNT_E_UNSUPPORTED_FORMAT`（`0x88890008`）。必須經 `AudioVizInterop.IAudioClientRaw` 直接傳遞 `IntPtr pFormat`；而 Process Loopback 虛擬裝置不實作 `GetMixFormat`，須由呼叫端傳入標準 48 kHz IEEE Float `RawWaveFormatEx`。
2. **`ActivateAudioInterfaceAsync` 回呼必須實作 `IAgileObject` 與 24-byte x64 `PROPVARIANT(VT_BLOB)`**：C# 回呼類別未實作 `IAgileObject` 會導致跨 Apartment 卡死或失敗；`VT_BLOB` 的 `pBlobData` 在 x64 上位於 offset 16（`cbSize` 在 offset 8，中間 4 bytes 對齊填補）。啟動前須將同一行程樹的父子 PID 去重至頂層根 PID，否則 `INCLUDE_TARGET_PROCESS_TREE` 會重複擷取加倍音量；Win10 舊版回傳 `E_INVALIDARG`/`ERROR_NOT_SUPPORTED` 時自動降級為 `IAudioSessionManager2` + `IAudioMeterInformation` 門控。
3. **外部行程嵌入 `WorkerW` 必須採 `WS_EX_NOREDIRECTIONBITMAP`（嚴禁 `WS_EX_LAYERED` + `LWA_ALPHA=255`）**：先以不可見 `WS_POPUP` + `WS_EX_NOREDIRECTIONBITMAP | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW` 建立覆蓋窗，再切 `WS_CHILD | WS_CLIPSIBLINGS` 並 `SetParent` 嵌入 `WorkerW`/`Progman`（5×250ms 重試＋`GA_PARENT` 核驗，§45），配合 `CreateTargetForHwnd(hwnd, true)` 與 `WM_NCHITTEST → HTTRANSPARENT`。若改用 `WS_EX_LAYERED` + `SetLayeredWindowAttributes(0, 255, LWA_ALPHA)` 且缺 `WS_EX_NOREDIRECTIONBITMAP`，調整設定觸發 `SetWindowPos` 縮放時 USER/DWM 會重配零填滿的 GDI 重定向表面，在 DirectComposition 視覺樹後方永久疊出不透明純黑矩形（2026-12-22 實機回報與即時視窗屬性核驗確認）。先檢查現存兄弟 `WorkerW` 或 Win11 24H2/26H2 的 `Progman` 子層（掛進 `Progman` 時用 `SetWindowPos(hwnd, defViewSibling, ...)` 壓在 `SHELLDLL_DefView` 之後），找不到時才送一次 `0x052C`；呈現採非阻塞 `Present(0, 0)`、桌布模糊截圖禁用 `CAPTUREBLT`、全螢幕暫停須連續 2 次 1s 命中防抖；跨螢幕／DPI 變更或 `ResizeBuffers`/`EndDraw`/`Present` 失敗時單獨重啟音樂條覆蓋層視窗（60ms 快速重建，不動主程式與音訊擷取）。
4. **AGC 禁止乘以硬截斷高倍增益**：原版將 `rawEnergy / gainMax` 直接乘 5 倍後 `clamp(0,1)` 造成大聲滿條；升級為 2048 點 FFT（32 對數頻段）＋慢速全域響度基準與適度頻段平衡＋Soft-Knee `tanh` 壓縮保留 Headroom＋Spectral Flux 瞬態增強，使穩態音樂跳動在 65%–82%，僅重音鼓點衝頂。
5. **獨佔模式（WASAPI Exclusive / ASIO）按需二進位後備**：獨佔模式下系統混音器與 Process Loopback 皆收不到音訊（或回傳 `AUDCLNT_E_DEVICE_IN_USE`），僅當 MusicBee 正在播放且原生 Loopback 連續 ≥ 600ms 無聲時，`AudioCaptureEngine` 才按需發送 `spectrum=2` 請 `mb_FluentMonitorBridge.dll` v1.5.0 透過 `BassAudioTap` 以 8-byte 標頭零配置二進位訊框推送 BASS 混音器原始 32-bit 浮點 PCM（非獨佔模式下原生 Loopback 已有聲，完全不推流以零佔用 MusicBee CPU 與 Pipe I/O；`MusicBeePipeClient` 仍向下相容 v1.4.0 JSON）。靜音釋放離屏光暈目標、僅專輯配色模式才解碼取色、媒體浮窗隱藏即釋放高清封面與清單節點。

## 78. 統一 TAP v7（`FluentMonitor.TaskbarTap.dll`）：工作列時鐘自訂與圖示分隔線

**適用**：`tools/TaskbarTap/TapProtocol.h`、`TapClock.cpp`、`TapSeparators.cpp`、`TaskbarTap.cpp`、`src/UI/TaskbarSpacerClient.cs`、`src/TaskbarTweaks/`。

2026-12-22 起，工作列讓位（`RightOfStart`）、原生工作列時鐘自訂與工作列圖示分隔線共用單一官方 Windows 11 XAML Diagnostics TAP（管道 `\\.\pipe\FluentMonitor.TaskbarTap.v7`），零 Windhawk、零 PDB 符號下載、零二進位函式 Hook：

1. **WRL/ABI 與 C++/WinRT 分檔隔離**：`TaskbarTap.cpp` 維持純 WRL/ABI（處理 `IVisualTreeService3` / `IVisualTreeServiceCallback2` 與 Named Pipe 伺服器），`TapClock.cpp` 與 `TapSeparators.cpp` 各自在獨立翻譯單元使用純 C++/WinRT（`#include <inspectable.h>` 先於 `<winrt/base.h>`，另含 `<winrt/Windows.UI.Xaml.Interop.h>` 提供 `winrt::xaml_typename`，`build.ps1` 加 `/utf-8 /bigobj`），透過 `TapProtocol.h` 以原始 `IInspectable*` 橋接，避免 WRL 與 C++/WinRT 標頭衝突。
2. **時鐘重入防護與完整還原**：`TapClock.cpp` 鎖定全螢幕所有 `SystemTray.DateTimeIconContent` → `ContainerGrid` → `StackPanel` → `TimeInnerTextBlock`/`DateInnerTextBlock`，透過 `RegisterPropertyChangedCallback` 與 `thread_local ReentryGuard` 攔截 Explorer 系統每分鐘覆寫，並保存原始 `ReadLocalValue` 與文字／Tooltip；關閉或管線斷線時即時完整還原。
3. **分隔線擁有權標記與生命週期隔離**：`TaskbarSeparatorController` 為每條分隔線建立惰性 `systray.exe` 捷徑並寫入含 `.FMSEP8F3.` 標記的 `PKEY_AppUserModel_ID`；刪除或清理 `User Pinned\TaskBar` 複本前必先讀回 `IPropertyStore` 嚴格核驗該標記，絕不誤刪其他使用者釘選。`TapSeparators.cpp` 於 `explorer.exe` 行程內直接透過 COM `IPinManagerInterop3` 執行釘選／取消釘選，並在 `Taskbar.TaskListButton` 上套用窄寬（直立工作列切換套用 `MaxHeight` 與 90° `RotateTransform`）、置中與隱藏 hover 背景；正常退出主程式**不**取消釘選以保留使用者拖曳順序，唯有關閉分隔線總開關或點擊「移除全部」時才取消釘選並清檔。
4. **按需喚起與 350ms 外觀節流**：`TaskbarSpacerClient` 僅於 Spacer、時鐘或分隔線任一啟用時才建立背景執行緒與注入 TAP（全部預設關閉時零常駐）；設定頁的旋轉／亮度／不透明度滑桿經 350ms 節流（切換分頁或關閉視窗時自動 Flush）避免拖曳過程反覆重建 `.lnk` 閃爍工作列。

## 79. 低電源用量與低 CPU 不變量（2026-12-25 8% CPU /「電源用量：非常高」根因治理）

**適用**：`src/Interop/PowerInterop.cs`、`src/AudioViz/`、`src/UI/MediaTaskbarWindow.cs`、`src/UI/TaskbarWindow.cs`、`src/Sampling/`、`tools/MusicBeeBridge/Plugin.cs`。

2026-12-25 實機剖析（PID 11220，16 執行緒 CPU + RTX 4070 SUPER）確認 `FluentMonitor` 呈現 **8.0%–10.8% CPU（1.36–1.73 滿核）、5.9%–6.3% GPU、110 條執行緒、4,854 ctx sw/s、207 I/O ops/s、電源用量「非常高」**，並連帶推高 MusicBee 至 11%–23% CPU。對照 Microsoft Learn / DevBlogs 與 Lively Wallpaper / TrafficMonitor / System Informer 等開源實作，確立六條不可回退紅線：

1. **高幀率視覺化／高斯模糊嚴禁走 WARP**：DXGI LUID 核對顯示工作管理員回報的 5.9% GPU 實為 `Microsoft Basic Render Driver`（WARP 軟體算繪）！在 WARP 上以 60 FPS 跑 `816×180` `D2D1GaussianBlur` + 65 條 `SegmentedLed` 會讓 `d3d10warp.dll` 拉起 16 條 CPU 執行緒滿載軟算，並因「CPU + Basic Render Driver GPU + 60 Hz 喚醒」三重疊加觸發 E3「電源用量：非常高」。`DesktopAudioVisualizerWindow` 改為**硬體 D3D11 優先**（僅開啟音樂條時建立、關閉即釋放）並搭配 **1/2 解析度離屏光暈＋`D2D1_GAUSSIANBLUR_OPTIMIZATION_SPEED`＋`D2D1_BORDER_MODE_HARD`**。
2. **低頻 WARP 覆蓋層必須帶 `D3D11_CREATE_DEVICE_PREVENT_INTERNAL_THREADING_OPTIMIZATIONS`**：`TaskbarWindow`（1 Hz）與 `MediaTaskbarWindow`（靜止 0 FPS／跑馬燈 30 FPS）保留 WARP 以維持冷啟動低 RAM，但必加此官方旗標徹底禁止 WARP 建立 16 條背景光柵化執行緒（單機直接省下 32 條執行緒）。
3. **桌面音樂條必帶精準矩形遮蔽暫停與零喚醒靜音**：除全螢幕暫停外，`AudioVizInterop.IsRectOccludedOnMonitor` 仿 Lively Wallpaper 9 道過濾管線（`DWMWA_CLOAKED` 排除其他虛擬桌面、`DWMWA_EXTENDED_FRAME_BOUNDS`、不透明實心窗快速路徑與 64-bit 16×4 網格並集覆蓋）搭配 `SystemEvents.SessionSwitch` 鎖屏即停，只要桌面音樂條區域被視窗完全蓋住即於 2 次 500ms 防抖後同步暫停渲染、WASAPI 擷取與 MusicBee 推流；`PacerThreadLoop` 在 `FadeOut` 隱藏後改為 `_pacerWake.WaitOne(1000)` 等待 `AudioSpectrumAnalyzer.AudioActivity` 喚醒，禁止 `Thread.Sleep(Clamp(remain, 1, 20))` 空轉。
4. **WASAPI 事件驅動＋幀對齊 FFT＋獨佔模式按需二進位橋接**：`AudioCaptureEngine` 優先使用官方 `AUDCLNT_STREAMFLAGS_EVENTCALLBACK` + `SetEventHandle`（靜音 0% CPU）；`AudioSpectrumAnalyzer` 依 `TargetFps` 對齊步進並以 `Vector<float>` 向量化（省去 93.75 Hz 冗餘 FFT）；MusicBee 橋接僅於獨佔模式（Loopback 無聲 ≥ 600ms）才啟用 v1.5.0 零配置二進位 PCM 訊框。
5. **工作列媒體與歌詞跑馬燈預烘焙快取＋30 FPS 單槽重繪**：`MediaTaskbarWindow` 在 `UploadCoverBitmap` 一次性預烘焙抗鋸齒圓角（移除每幀 `CreateRoundedRectangleGeometry` + `PushLayer`）；超寬跑馬燈以 `CachedTextStrip`（離屏 `ID2D1Bitmap1`）在換歌／換句／換主題時光柵化一次，捲動每幀僅 `DrawBitmap`；常態跑馬燈採 30 FPS (`33ms`) 實體像素對齊步進、僅短過渡維持 60 FPS (`16ms`)，並只重繪實際動畫中的槽位。
6. **詳情專屬採樣按需閘門＋動態窗高自適應＋選擇性 LHM＋執行緒級 EcoQoS**：`App.SyncActiveDetailMask` 即時推送已開啟／釘選的詳情欄位至 `SamplingController.SetActiveDetailMask`（新開欄位立即 Prime 並於 ~350ms 快速補幀）；因開窗當下舊快照的進程清單（尤以 GPU/網路）為空，`DetailWindowUi.FitToContent` 不可採一次性 `_fitChecked` 鎖死窗高，而須永遠即時允許增高、等收到開窗後首筆新快照且滿 1.2s 並連續 2 tick 才縮矮（釘選態改走 `DetailWindowHost.ResizeInPlace` 不跳回工作列）。所有詳情窗關閉時跳過 `ProcessCpuSampler`（並立即釋放複用的 1–2 MiB NTQSI 緩衝）、`ServiceHostMap`、`ProcessGpuSampler`（Win11 非 fallback 態）、`MemoryDetailSampler`、`SystemSummarySampler`、`ProcessNetSampler.Sample`（保留單次 SRUM 註冊 §15），並讓 `NetInfoSampler`（ICMP Ping）與 `ClashSampler`（HTTP）完全休眠；`LhmWorker` 關閉無用的 `IsMemoryEnabled` 並於待機僅 `Update()` CPU 單節點（跳過 SuperIO 與硬碟 SMART）。背景採樣／網路執行緒套用執行緒級 `PowerInterop.SetCurrentThreadEcoQoS(true)`（絕不套用於前景 UI／音訊執行緒），低頻計時器一律走 `SetCoalescableTimer`。





