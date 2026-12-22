# AGENTS.md

This file provides guidance to AI coding agents when working with code in this repository.

**This file is a MAP, not the manual** — rules and pointers only. Unwindings live in `docs/` and at the code site. See
[Maintaining this file](#maintaining-this-file) before adding anything here.

| When you touch… | Read |
|---|---|
| taskbar geometry, boot/explorer-restart, D2D/DXGI, samplers, theme, process rows, 悬浮模式/贴边隐藏/全屏时隐藏, crash & stall forensics | `docs/gotchas.md` |
| thread ownership, cross-thread contract, detail/pin model, startup & elevation, layout | `docs/architecture.md` |
| a 设置 item's wiring to its sampler | `docs/settings-plumbing.md` |
| any of the nine scroll views | `docs/scroll-stack.md` |

## 工程化原则

目标是把项目做成可长期维护的工程，不是逐条交需求：写得不够工程化的旧代码要主动提出并重构，而不是参照它的风格继续写。

## What this is

A Windows taskbar widget: a self-drawn overlay (default CPU/内存, 磁盘/GPU, 网络 ↑/↓; 外观 → 项目顺序
reorders and switches metrics on) that pops up a fluent detail window on click. .NET 8 with WPF for the
shell and **WinUI 3 (Windows App SDK) for the native-looking surfaces** — 选单/设置/详情.
**No main window**; the only persistent UI is that overlay —
optionally detached into a free-floating card (设置 → 外观 → 悬浮模式, gotchas §36). Life is kept by
`ShutdownMode="OnExplicitShutdown"`; exit via the overlay's right-click menu.

## Build & run

```shell
dotnet build -c Debug          # only toolchain here — no VS MSBuild / nuget.exe
bin\Debug\net8.0-windows10.0.19041.0\win-x64\FluentMonitor.exe
```

SDK-style csproj, `net8.0-windows10.0.19041.0`, `UseWPF=true`, `RuntimeIdentifier=win-x64` (the RID adds a directory level to every output path). No tests.

**A live exe locks the output**, so `dotnet build` fails at the copy step with `error
MSB3021`/`MSB3027` naming `FluentMonitor.exe (PID)` — that is NOT a compile failure. Stop the
instance first, and always use the sentinel, never `taskkill` (why: `docs/architecture.md`):

```shell
touch bin/Debug/net8.0-windows10.0.19041.0/win-x64/shutdown.sentinel   # 1s tick exits
dotnet build -c Debug
bin/Debug/net8.0-windows10.0.19041.0/win-x64/FluentMonitor.exe &
```

The app always runs **elevated and self-managed**; relaunching from an unelevated shell pops a UAC
prompt on the secure desktop — that one step is the user's. Elevation gate + mutex: `docs/architecture.md`.

**UI testing is the USER's job — all of it.** Driving the windows, screen capture, and every judgement about
how it looks. The agent's loop: implement → `dotnet build` → launch → verify from the **log and
`settings.yaml`** -> hand the user a short checklist → wait. No home-made UI harnesses.

**Git is READ-ONLY for the agent unless the user asks for a commit in that very turn.** No `git
commit` / `--amend` / `push` / `tag` / `reset` without an explicit request — do the work, leave it in
the working tree, and say it is uncommitted. "Finish the change" (including the docs-sync rule under
[Maintaining this file](#maintaining-this-file)) means *editing* the files, never committing them.
**Commit messages are always English** (subject and body), never Chinese — the history is read by
people who do not read Chinese.

**PowerShell's text cmdlets corrupt encodings** — use UTF-8-safe file tools only (`Get-Content`/`Set-Content` eat chars).



## 发布 / CI/CD

**`origin` = GitHub，唯一真仓库；CNB 镜像与签名可选**——`vars.CNB_REPO`/`secrets.CNB_TOKEN` 为空则跳过，
fork 不会因缺 secret 变红。**发布 = 两个 csproj 属性 + CHANGELOG 段落 + tag**（`<Version>` 四段数字、
`<InformationalVersion>` 带 `-BM`），推 tag 后 workflow 打包/可选签名/建 release。**签名材料永不进版控**，
只经 secret 注入。机制、凭据优先级、失败模式与 CNB 三个坑：[`docs/release.md`](docs/release.md)。

## Architecture (the part that spans files)

**One process: WPF UI + one sampling STA + N overlay STAs.** `SamplingController` owns the only
`SystemSampler`; `TaskbarOverlayManager` creates one native `TaskbarWindow` per selected display,
each with its own `RenderState`, DirectN pipeline and `SetParent` target. Layout has 8 hit SLOTS (0 CPU使用率 1 記憶體
2 磁碟 3 GPU使用率 4 網路 5 CPU溫度 6 GPU溫度 7 GPU顯存) folded onto 5 detail columns;
floating mode stays a SINGLE window.
The WPF thread owns detail/settings/menu windows.

**Single source of truth:** one snapshot; overlays redraw it, popups read it. Sampling and per-overlay
heartbeats/diagnostics stay live.

**Cross-thread contract** (Taskbar→UI callbacks, UI→taskbar `Set*`/`Request*` methods) and the
pinned-mode invariants: `docs/architecture.md`; the 设置→sampler chains: `docs/settings-plumbing.md`.

## Project layout (layered, under src/)

All source is under `src/`, grouped **by layer** (top-level `App.*` · `Logger` · `AppSettings` ·
`VersionInfo` · `StartupTask` · `Update/` · `Sampling/` · `Interop/` · `UI/` with
`Common/` `Details/` `Charts/` `Settings/` `SystemUi/`); tree: `docs/architecture.md`. Root-level rest
is build plumbing; `assets/` holds `logo.*` + the README banner. One `FluentMonitor` namespace — folders
are physical only.

**App.xaml under `src/`** needs the explicit `<Page Remove>` + `<ApplicationDefinition Include>`
pair in the csproj — it must stay, or the build loses `Main`.

**Adding a metric:** new `XxxSampler` (Sampling/) + a page in `DetailPages`, wired into
`SystemSampler.Sample` / `DetailWindowUi`, a `Mask*` bit, a settings.yaml key, a row in the WinUI 设置
取樣頁 (`SettingsUi`), and one row in `docs/settings-plumbing.md`.

## UI stack: WPF shell + WinUI 3 surfaces

All WPF UI targets **Fluent 2**; before adding any control/layout/icon/interaction, **first check
whether iNKORE.UI.WPF.Modern ships one**. Local checkouts: `D:\ai-ref\UI.WPF.Modern`
(source + samples), `D:\ai-ref\Documentation`. NuGet is **0.10.2.1** and matches — beware drift.
Quirks at each site: TabControl's strip "+"/per-tab "×" default VISIBLE; plain switchers need
`TabControlPivotStyle`/`TabItemPivotStyle`; the Pivot hit-test flaw needs `PivotNavButtonFix.Apply`.

**Right-click menu, 设置 and the five detail popups are real WinUI 3** (`src/UI/SystemUi/`, Windows App
SDK 1.8): menu = framework `MenuFlyout` from a 1×1 XAML-island anchor, deliberately unconstrained
(submenus must leave it); 设置 = WinUI `Window` + `MicaSurface`; detail popups =真 WinUI `Window` + `DetailWindowUi` +
`DetailPages`/`DetailKit` (build the tree once, mutate `.Text` per tick). Rules: gotchas §53–54、§57–65. ConsentDialog + crash/consent dialogs stay WPF (iNKORE
modern window, plain) — never mix iNKORE's `UseModernWindowStyle`/`SystemBackdropType` with
FluentWpfCore on one window.

## Non-obvious gotchas

The "don't regress" index. **Full unwinding of every entry — the incident, the measurements, the
mechanism — is [`docs/gotchas.md`](docs/gotchas.md), same numbering**; each rule's canonical
statement is a comment at the code site named there. Companions:
[`settings-plumbing.md`](docs/settings-plumbing.md), [`scroll-stack.md`](docs/scroll-stack.md).

**Taskbar / boot**

1. **Classical band is ours to restore** — `RestoreMinWindow` before ANY re-measure of our own, in `WM_DESTROY`, on an orientation flip, and on exit.
2. **Boot/explorer-restart:** `Start(target)` polls its own taskbar; ANY return → the manager re-resolves and re-enters after 2s; cancelled entries never revive; the WndProc delegate stays process-lifetime `static readonly`.
3. **Nothing escapes `WndProc`** — per-message try/catch → `CrashReporter`; an escaping managed exception is `0xC000041D`.
4. **Global crashes** = log file FIRST, then a code-only `CrashDialog`; a fatal report blocks the dying thread on it.
5. **`Logger`** — `logs/FluentMonitor-<date>.log`, 7-day retention, never throws; hot per-tick paths never log (`WarnOnce`).
6. **The overlay must never steal focus** — full no-activate set, incl. `SWP_NOACTIVATE` on every `SetWindowPos`; sole exception: 悬浮模式 with 置顶显示 OFF (§36).
7. **`SetWindowPos(HWND_TOPMOST)` no-ops when not foreground** — activate first; `EnsureTopmost` verifies the exstyle bit.
8. **Acrylic** — FluentWpfCore `UseWindowComposition=True` on every WPF window, never hand-rolled Accent P/Invoke (carve-out: DetailWindow on Win10, §40); the native floating overlay has NO material (§36); the menu host needs `WS_EX_TOOLWINDOW`.
44. **竖直任务栏与任务栏族无关** — orientation comes ONLY from the target rect's aspect, never `classical`; always use the column grid + tray/top anchor. Thickness selects two-line strip / one-line column / multi-column (`ComputeVerticalLayout` against BAND width, never the rounded window).
45. **`SetParent` 嵌入任务栏偶发 err=87（跨线程瞬态）** — retry in place (5×250ms), judge by `GetAncestor(GA_PARENT)`; a failed embed DESTROYS the round (never fall through top-level in parent coords → 屏幕左上角滞留); drain the teardown's WM_QUIT; the tick holds the embed invariant.
46. **多显示器 = one SamplingController + N overlays** — persist monitor interface IDs, never indices/HWNDs; each target has its own STA/RenderState/taskbar + cancellable lifecycle, never its own sampler. DWrite = per-HWND ISOLATED factory in RenderState; failed Start aborts cleanly. Detail data from controller, placement from CLICKED overlay; floating singleton.
47. **Native overlay STAs are PerMonitorV2; resize must reach the HWND** — compare X/Y + width/height; floating derives DPI/height independently of the primary band; docked hide/peek keeps home DPI (real drag/undock follows live); update region in the same pass. Back-buffer-only resize clips the card.

**Samplers / metrics**

9. **`NetSampler` never enumerates NICs per tick** (~275ms = ~97% of idle CPU).
10. **Live CPU speed = PDH `% Processor Performance` × base clock**, not `CallNtPowerInformation`.
11. **Per-process CPU/RAM/disk = ONE `NtQuerySystemInformation` walk**; the disk column is the 24H2+ trailer, NOT SRUM.
12. **Disk/GPU replicate Taskmgr exactly** (`IOCTL_DISK_PERFORMANCE` / DXCore COM); disk handles are opened and closed per query, never held. On Win10 fetch the base `IDXCoreAdapter` + all four attribute passes; capability gates — never OS-version checks — drive the fallbacks.
13. **Per-process GPU% is PDH, not DXCore** — encoding and aggregation at `ProcessGpuSampler.cs`; no elevation, unlike SRUM.
14. **Process-row tooltip = view-owned `Popup` on `MouseMove`**, never a row `ToolTip`.
15. **Per-process net = SRUM real-time API** (why we elevate). `SamplingController` owns the only registration; never unregister on overlay teardown. Failed SRUM/poller cleanup retries ≤3, then BLOCKS rebuild — never accumulate registrations or retire the callback root early.
16. **Wi-Fi `wlanapi` is on-demand only** — never on the per-tick path.
17. **Memory breakdown = `GlobalMemoryStatusEx` + NTQSI class-2/class-80**, not `GetPerformanceInfo`.
18. **Charts are hand-drawn WPF** — hover = `HitTest` + a real `Popup`.
19. **Scroll stack** — `Style="{DynamicResource {x:Type ScrollViewer}}"` on every scroller, or it silently falls back to the Aero bar.
20. **Idle GC at event points only** — no timer/burst, `WaitForPendingFinalizers`, or working-set trim (`TrimMemory`: 30 s limit, one plain `GC.Collect`); GC knobs live in `runtimeconfig.json`.
21. **开机自启动 = a logon scheduled task, never the Run key** (XML-registered, not schtasks switches).
49. **CPU 温度感測包按需載入** — LHM 型別限 `Sampling/Sensors/LhmWorker.cs`；別處引用會於啟動解析內嵌組件（§49）。
50. **工作列欄寬 = 量測文字，不是常數** — `GroupWidths` 只是 floor；儲備最寬值（`100%`/`212°F`/`999.9 MB/s`），量完由 tick resize 取 ceil；同裝置使用率+溫度合成一個圖磚（§50–51）。
52. **动效跟随 Windows「动画效果」** — 入场过 `Motion` 的 `SystemEffects.AnimationsEnabled` 闸门；基础值=终态 + `FillBehavior.Stop`，不抢 RenderTransform（§52）。
53. **WinUI 3 表面有三件套** — `IXamlMetadataProvider` + `WindowsXamlManager.InitializeForCurrentThread()` + `XamlControlsResources`；设置是真 WinUI `Window`；菜单自装 light-dismiss（§53）。
54. **详情浮窗＝真 WinUI `Window`（`DetailWindowHost`）** — 每 tick 只改 `Text`；`Activate()`+`ForceForeground()` 后设边框且保留边框（§54、§65）。
55. **`read` 只回 ~978 行** — 别整读再整写；只做字串替换或分段拼回（§55）。
56. **岛内 flyout 三坑** — 锚点 `IsLoaded` 恒 false、未就绪 `ShowAt` 静默 no-op、`constrain=false` 在岛内等于不显示（gotchas §56）。
57. **材质＝设置 `MicaSurface`、浮窗 `AcrylicSurface`（Base）** — 根恒 `Transparent`；浮窗有材质时底层透明（勿盖 `LayerOnMicaBaseAlt`）、无材质换 `SolidBackgroundFillColorBaseBrush`，外叠 1 px 中性内框；勿用 `RemoveWindowBorder`（§57、§64、§76）。
58. **别去掉 WinUI 窗边框** — `SetBorderAndTitleBar(true,false)` 才留 DWM 圆角/高光/阴影；`ResizeClient` 差 31 px caption band、落点用 `ClientToScreen` 反推（§65）。
59. **同一个控件不能换父再 Add** — `UIElementCollection.Add` 抛 `0x800F1000`，浮窗换页会自杀；每页新建实例（§66）。
60. **详情窗主题与材质同源** — 材质读根元素 `ActualTheme`，`RequestedTheme` 用 `FluentStyle.IsLight`（§67）。
61. **选单 light-dismiss 看 `PopupWindowSiteBridge` HWND**，`ShowAt` 按 `IsOpen` 重试 40ms×8（§59）；悬浮坐标用 `MonitorFromPoint(DEFAULTTONULL)` 校验（§60）。
62. **`dotnet build` 会假成功** — 一律 `-t:Rebuild` 且先停 app，再核 dll mtime/内含字符串；runas 不继承环境变量；WinUI 全黑先杀 `dwm`（§62–63、§61）。
71. **详情窗停泊復用、隐藏释材质；图示有上限**（§20、§71）。
72. **低常駐設計** — 覆蓋層用 WARP D3D11（`DCompositionCreateDevice` `Marshal.Release`、`deviceContext` `Dispose`）；WPF `SoftwareOnly` 並由 `WpfThemeLoader` 按需載入 iNKORE；WinUI 3 按需啟動；`MicaSurface`/`AcrylicSurface.ThemeSource` 釋放必置 `null`（§72）。
73. **应用内更新** — 临时 `HttpClient`（零常驻）查 GitHub Releases + 强制 `.zip.sha256`；`--apply-update` 在 `Logger.Init`/提权前接管，等旧 PID 退出后可回滚覆盖并保留 `settings.yaml`/`logs/`/`history/`（§73）。

**UI / theme / settings**

22. **深浅色 = `AppSettings.Theme` + `UserPreferenceChanged`**（WPF 按需載入後同步 `ThemeManager`）；never `GetActualTheme(window)` on DetailWindow; native overlay tracks system theme separately.
23. **Never `<StaticResource …/>`-alias a theme brush in `Window.Resources`** — it freezes the startup scheme.
24. **采样间隔 is runtime state** — rate samplers normalize over REAL elapsed time, never "1 tick = 1s".
25. **Sampling mask ≠ pinned-window click mask** — unpinning must not re-enable a sampling-disabled slot (toggle posts `WM_APP_SET_METRICS`; enable primes baselines).
26. **合并相同程序 merges BEFORE the top-8 cut**; svchost.exe is exempt.
27. **svchost→服务命名 runs AFTER the merge**; the hover 描述 is resolved lazily and cached per service.
28. **磁盘/GPU 显示方式** — the mode picks only the headline; every device is queried each tick, and a mode/index change clears the history.
29. **网络适配器** — the virtual-adapter filter does NOT apply to an explicit pin; absent/down → 自动, re-probed every 30 ticks.
30. **公网 IP off kills ALL public traffic** (lookups + the ICMP probe); the LAN gateway ping is unaffected.
31. **Clash/Mihomo** — `req.Proxy = null`; rows appended standalone and exempt from merging; `null` endpoint = poller asleep.
32. **DISPOSE back-buffer wrappers before `ResizeBuffers`** — they live on `RenderState`, never in locals.
33. **版本号是两个属性** — `<Version>` 四段数字（AssemblyVersion/FileVersion）、`<InformationalVersion>` 带 `-BM` 后缀（关于页 + 产物名）。tag 等于两者之一即可，发布细节见 `docs/release.md`。
34. **`Run.Text` is not a dependency property** (WPF) — a `{Binding}` on a `Run` throws at startup; set named Runs in code.

**Floating widget / rendering / forensics**

35. **A lost D3D device is recoverable, never a crash** — only the raw `EndDraw`/`Present`/`ResizeBuffers` HRESULTs can tell (DirectN's helpers lose the code as E_FAIL): latch `RenderState.DeviceLost`, rebuild in place, release DComp with `Marshal.FinalReleaseComObject`.
36. **悬浮模式始终单实例** — no `SetParent`; self-drawn rounded card, no material/frame; the drag moves the pair, the dodge separates it. Home uses independent validity (negative coords valid); ordinary clamp runs only when out-of-bounds is OFF.
37. **A native crash is invisible to managed handlers** — `CrashTrace`'s VEH is the only record; don't add a WndProc handler for one. Crashless stalls → per-thread `CheckOverlayHealth`, trace slots and `SystemSampler.Timed`.
38. **贴边隐藏 — home owns dock + clip, slide owns position** — ≤8 DIP (左/右/上); home point selects monitor; clip region to home work area, unclip while pressed; re-hide only when the cursor is outside the visible clip. Ordinary clamp depends on out-of-bounds; slides/held buttons suspend reposition; slides never write home.
39. **全屏时隐藏 — probe owns VISIBILITY, never position** — per-tick, DWM extended-frame bounds (MAXIMIZED never counts); `SW_HIDE`/`SW_SHOWNOACTIVATE` only; tick, heartbeat and sampling keep running; held button defers hiding; dodge suppressed while hidden.
40. **细节窗无亚克力** — 自绘圆角已废，走 §58 真 WinUI 窗。
41. **停泊/退出竞态** — `_stopping` 时跳过，启动在 mutex 后清残留 sentinel（§41）。
42. **经典任务栏(Win10)下覆盖层自画不透明底色** — `WS_CLIPCHILDREN` 残影只能遮盖（`CardBrush` alpha 恒 1）；底色每 tick 采样 `SampleTaskbarBackdropColor`；Win11 保持全透明（§42）。
43. **窗口死后必须退出消息循环；僵尸要自愈** — 裸 `WM_NCDESTROY` 也 teardown+quit；foreign calls 走有界 worker（`SetParent` inline）；entry 清理 worker/trace；watchdog 5s 唤醒、45s 重启。
48. **UAC/锁屏后 WPF 不渲染 = 多窗口 BitmapCache 缺陷** — 經 `WpfThemeLoader` 首个 WPF 窗口前设 `ShadowAssist.UseBitmapCache=false`；触屏缓存同此开关（§48）。

## Maintaining this file

**Keep it in sync with the code — update it in the same change, not later.** Stale guidance is worse
than none; fix or delete any claim that no longer matches the code.

**每次更新本文件前先检查体积，整体控制 ≤ 20 KB**；新增条目应精简或迁入 `docs/`。


**Route each fact to exactly one place, and point at it elsewhere** (a fact held in two prose copies
WILL drift — it already drifted once (合并相同程序)):

| The fact is… | Goes in |
|---|---|
| a rule an agent must not break, expressible in 1–2 lines | the gotcha index above |
| the reasoning, incident history, or multi-step mechanism behind that rule | `docs/gotchas.md` |
| the cross-file design (threads, contract, detail/pin model, startup, layout) | `docs/architecture.md` |
| how a 设置 item reaches its sampler | `docs/settings-plumbing.md` |
| the design of one module used from many places | a topic doc in `docs/` (e.g. `scroll-stack.md`) |
| derivation, calibration constants, offsets, reversed layouts | **the code site's own comment** — link to it, never copy it |
| what the code already says plainly (signature, field name, obvious branch) | **nowhere** |

New gotcha → a numbered line here + a matching `## N.` section in `docs/gotchas.md`.
