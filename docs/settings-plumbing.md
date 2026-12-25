# Settings plumbing

Every settings.yaml key reaches its sampler through the SAME chain. Learn the pattern
once and each section below only lists that setting's **differences** — do not re-derive
the chain per setting.

## The chain

```
AppSettings (settings.yaml, YamlDotNet)
  → App reads it at startup and on every settings-page change
  → TaskbarOverlayManager (layout broadcast) and/or SamplingController (one sampler setting)
  → SystemSampler volatile field         (single writer = UI thread, reader = sampling thread)
  → per-tick hand-off to the sampler     (SystemSampler.Sample)
  → re-applied only when the controller reconstructs a failed sampler
```

Conventions that hold for all of them:

- **null = the default**, and only the non-default state is written to yaml. A missing
  key must behave exactly like the documented default.
- **Re-apply belongs to the owner.** New overlays inherit layout state from the manager;
  only a sampler failure makes the controller replay sampler configuration. Overlay/Explorer
  rebuilds no longer construct a fresh `SystemSampler`.
- **`WM_APP_SET_METRICS` only when the OVERLAY LAYOUT changes** — i.e. the sampling mask
  (§2) and the GPU 任务栏显示 content (§4: its row count, and so the width, changes with
  it). Sampler-only settings take effect on the next tick. A pure rendering change may instead
  reuse `WM_APP_SNAPSHOT` for an immediate redraw (§13), but must not invoke the layout/re-sample path.
- Each sampler's calibration/derivation lives at its own code site; this file only
  records the wiring. Field-by-field yaml semantics are in `src/AppSettings.cs`.

---

## 1. 合并相同程序 — `MergeSamePathProcesses` (null = on)

| | |
|---|---|
| Setter | `TaskbarWindow.SetMergeSamePathProcesses(bool)` |
| Sampler state | `SystemSampler.SetMergeByPath` (volatile, next tick) |
| WM_APP | **no** — the overlay layout does not change |

Handed each tick to the five per-process samplers, which merge same-exe-path rows
(`ProcessListMerger.MergeByPath`) **before** their top-N cut. Semantics and the svchost
exemption: [`gotchas.md` §26](gotchas.md#26-合并相同程序-merges-before-the-top-8-cut).

## 2. 采样 (per-metric switches) — `{Cpu,Ram,Disk,Gpu,Net}SamplingEnabled` (null = enabled)

| | |
|---|---|
| Setter | `TaskbarWindow.SetMetricSamplingMask(int)` → `SystemSampler.SetEnabledMask` |
| Sampler state | `SystemSampler._enabledMask` (volatile, next tick) |
| WM_APP | **YES — `WM_APP_SET_METRICS`**: the slot is hidden and the overlay re-lays-out/resizes |

App converts the five nullable booleans to/from one int mask (`SamplingMaskOf`), bit order
= overlay hit-slot order (`SystemSampler.MaskCpu` … `MaskNet`). At least one metric must stay
enabled: the settings page restores the last switch when its close is attempted, and a
hand-edited all-off config falls back to CPU so the runtime mask is never zero. This mask is
**separate** from `TaskbarWindow._clickDisabledMask` (pinned-window press suppression) —
unpinning must never re-enable a sampling-disabled slot. Details, including the re-enable
baseline priming: [`gotchas.md` §25](gotchas.md#25-per-metric-sampling-switches-use-a-mask-separate-from-the-pinned-window-click-mask).

## 3. 磁盘 / GPU 显示方式 — `DiskDisplay` + `DiskDisplayIndex`, `GpuDisplay` + `GpuDisplayIndex`

| | |
|---|---|
| Setter | `TaskbarWindow.SetDiskDisplay(mode, index)` / `SetGpuDisplay(mode, index)` |
| Sampler state | `SystemSampler` volatile mode+index pairs |
| WM_APP | **no** — the layout does not change |

Per-tick hand-off to `DiskSampler.Sample(mode, index)` / `GpuSampler.Sample(mode, index,
tempIndex, pdhEngines)` (the last argument is ProcessGpuSampler's per-(adapter, engine) PDH
map — the Win10 utilization/name fallback, gated by `GpuSampler.NeedsPdhEngineData`,
gotchas §12; `tempIndex` belongs to §4 below). The samplers query every device each tick
regardless; the mode only selects the headline,
and a mode/index change **clears the history** so the chart never mixes semantics. Defaults
and the missing-device fallback: [`gotchas.md` §28](gotchas.md#28-磁盘gpu-显示方式).

## 4. GPU 温度（任务栏显示 / 温度来源 / 温度单位）— `GpuTaskbarContent` + `GpuTempIndex` + `GpuTempUnit`

| | |
|---|---|
| Setter | `TaskbarWindow.SetGpuTempDisplay(content, tempIndex, fahrenheit)` → `SystemSampler.SetGpuTempConfig(index, fahrenheit)` |
| Sampler state | `SystemSampler` volatile index+unit; the CONTENT is TaskbarWindow layout state (`_gpuTaskbarContent`, read by every `ComputeLayout`) |
| WM_APP | **YES — `WM_APP_SET_METRICS`**: slot 3's form changes with the content — 温度 swaps the utilization row for a temperature row, 两者 packs BOTH rows as ONE 网络-style two-row block (usage over temperature, the single "GPU" label vertically centred; a dedicated cell, with the horizontal grid padding a trailing hole before it — same width as the old two stacked rows). ResizeForLayout is a no-op when the width didn't move, so the source/unit combo changes reuse the same message harmlessly |

Temperature itself is already sampled every tick for every adapter (DXCore
`AdapterTemperatureCelsius`, driver-gated — the detail popup has always shown it); this
chain only adds the numeric headline (`GpuSample.TempValid/TempCelsius`, always Celsius)
and the taskbar row. `tempIndex` = -1/`null` picks the HOTTEST adapter (mirroring the
utilization's 最高利用率 default); a specific "GPU N" that is absent falls back to the max,
while a present-but-unsupported adapter stays "--". The unit is display-side only —
`GpuTempText.Format` is the ONE formatter for the taskbar row and the detail popup's
per-adapter texts alike. Orthogonal to: `GpuSamplingEnabled` (采样 gates the data, this
gates the row) and `GpuDisplay` (显示方式 still picks the utilization headline). Layout
consequences (5 packed positions, 4 groups, both rows are hit slot 3):
`TaskbarWindow.ComputeLayout` and its ASCII table.

## 5. 网络适配器 — `NetAdapterId` + `NetAdapterName` (null = 自动)

| | |
|---|---|
| Setter | `TaskbarWindow.SetNetAdapter(id)` |
| Sampler state | `SystemSampler` volatile id |
| WM_APP | **no** |

Per-tick `NetSampler.Sample(id)`. The picker's items are enumerated by App when the
settings window opens (`App.EnumerateNetAdapters`, non-loopback, sorted) — a one-time
~275ms cost that must stay off the per-tick path. Pinned-adapter semantics:
[`gotchas.md` §29](gotchas.md#29-网络适配器).

## 6. 公网 IP — `PublicIpEnabled` (null = on, 仅写关闭态)

| | |
|---|---|
| Setter | `TaskbarWindow.SetPublicIpLookup(bool)` |
| Sampler state | `SystemSampler` volatile → per-tick `NetInfoSampler.PublicIpLookupEnabled` |
| WM_APP | **no** |

Gates the what-is-my-ip HTTP lookups and the 公网延迟 ICMP probe. Off drops the cached
address and resets the next-try timestamp; re-enabling fetches immediately rather than
waiting out the cadence. [`gotchas.md` §30](gotchas.md#30-公网-ip-开关).

## 7. Clash/Mihomo — `ClashEnabled` (null = on) + `ClashApiAddress` + `ClashApiSecret`

| | |
|---|---|
| Setter | `TaskbarWindow.SetClashApi(enabled, address, secret)` |
| Sampler state | `SystemSampler` volatile triple |
| WM_APP | **no** |

Per-tick `ClashSampler.SetEndpoint(...)`. **`null` on the sampler means "off"**, and BOTH
the switch being off and network sampling being off call `SetEndpoint(null)` so the poll
thread sleeps completely. A null/empty address is replaced by `ClashSampler.DefaultAddress`
(127.0.0.1:9090) at the SystemSampler hand-off, so a stock core works with no setup.

Settings card behavior: the switch reports immediately; the two TextBoxes report through a
500ms single-shot debounce (a yaml write + sampler retarget must not fire per keystroke);
**测试连接** is a separate one-shot `GET /version` probe on `Task.Run` (never the UI
thread). Full design: [`gotchas.md` §31](gotchas.md#31-clashmihomo-代理流量).

## 8. 应用内更新 — `AutoCheckUpdates` (`autoCheckUpdates`, null = on)

| | |
|---|---|
| Owner | `AppUpdater` + `UpdateApplier` (`src/Update/`) — not a sampler chain |
| Storage | `autoCheckUpdates` = null (on, default) / `false` (off) |
| Applied | ~15 s one-shot check after startup when enabled, plus manual controls in 设置 → 关于 |

`AppUpdater` queries GitHub Releases (`BloodMoon912/FluentMonitor`) via a short-lived `HttpClient`
(created inside `using` and immediately disposed so idle RAM stays unchanged). Verified `.zip` +
`.zip.sha256` updates extract to `%TEMP%\FluentMonitor-Update\<guid>` and hand off to the staged
executable via `--apply-update`, preserving `settings.yaml`, `logs/`, and `history/`. Details:
[`gotchas.md` §73](gotchas.md#73-应用内更新自复制交接--apply-update强制-sha-256-与用户数据保护).

## 9. 悬浮模式 — `FloatingMode` + home + topmost/out-of-bounds/edge/fullscreen/opacity

Not a sampler chain. `TaskbarOverlayManager` stores the complete floating configuration and
applies it to the SINGLE floating entry; entering floating removes all embedded entries first.

| | |
|---|---|
| Setter | `TaskbarOverlayManager.SetFloatingMode(on, int? x, int? y)` and the other `SetFloatingXxx` |
| Window state | `_floating` / `_floatingHomeValid` / `_floatingX`/`_floatingY` / `_floatingAllowOutOfBounds` / the existing topmost, edge, fullscreen, dark and opacity fields |
| WM_APP | `WM_APP_SET_FLOATING` (creation-time form flip), `WM_APP_UPDATE_FLOATING` (live style), `WM_APP_SET_FLOAT_KEEPOUT`, `WM_APP_SET_FLOAT_EDGE_HIDE`, `WM_APP_SET_FLOAT_FULLSCREEN_HIDE`, `WM_APP_SET_FLOAT_OUT_OF_BOUNDS` |

- **`FloatingMode`** (null = off): the manager closes every embedded overlay and creates one
  floating window; turning it off recreates exactly the selected embedded set.
- **`FloatingX`/`FloatingY`** (null = never dragged): a nullable coordinate PAIR, not a `-1`
  sentinel. Negative values are valid on left/top monitors and for out-of-bounds homes. Start
  chooses the work area nearest the saved home rather than always using the primary taskbar.
  Drag end and disabling out-of-bounds report home through `FloatingPositionChanged`; a dodge
  or slide never writes it.
- **`FloatingTopmost`** (null = on): live; changes the topmost and (for the ordinary non-topmost
  form) activation bits, with the tick re-asserting the band.
- **`FloatingAllowOutOfBounds`** (null = off): live through
  `SetFloatingAllowOutOfBounds` → `WM_APP_SET_FLOAT_OUT_OF_BOUNDS`. ON skips the ordinary
  creation/drag/reposition `ClampFloatingToWorkArea`; OFF clamps immediately and normalizes
  live position, home and YAML once. DetailWindow keeps its own work-area clamp, and the
  edge-hide/peek derived positions remain edge-relative.
- **`FloatingEdgeHide`** (null = off): only left/right/top, using ABSOLUTE distance ≤8 DIP, so
  a far out-of-bounds negative coordinate cannot masquerade as an edge drop. The 8-DIP strip,
  slide/peek ownership and arming rules remain unchanged (gotchas §38).
- **`FloatingFullscreenHide`** (null = on): visibility only, using the fullscreen window on the
  widget's own monitor; it never owns or clamps position (gotchas §39).
- **`FloatingOpacity`** (null = 1.0; 0.2–1.0): brush alpha for the self-drawn card, not layered
  window alpha. Applied live per slider step; App debounces only the YAML write.
- **`FloatingDark`** is effective APP theme state, not a yaml key. Embedded overlays follow the
  taskbar's system theme instead.

Full mechanism and the creation-time rules: [`gotchas.md` §36](gotchas.md#36-悬浮模式--the-same-window-detached).

## 10. 紧凑模式 — `CompactLayout` (null = off)

A TaskbarWindow-layout chain, not a sampler one — like §4's content, the value is read by
every `ComputeLayout` call (it threads through `ComputeTargetSize`, Draw, HitTest and the
UI-thread layout accessors as the trailing `compact` argument):

| | |
|---|---|
| Setter | `TaskbarWindow.SetCompactLayout(bool)` |
| Taskbar state | `_compactLayout` (volatile; **no sampler state** — pure geometry) |
| WM_APP | **YES — `WM_APP_SET_METRICS`**: the item pitch changes with it, so the window resizes + redraws at once (`ResizeForLayout` reuses the 采样-toggle dance) |

Tightens the item pitch of EVERY form — taskbar overlay and floating widget alike:
horizontal cells 70/84 → 65/78 DIP (row inset 5 → 3), vertical multi-column grid row
24 → 18 DIP, two-line block 44 → 40 (its pad 4 → 2), and — inside the multi-row strip
blocks — GPU(两者)'s three lines and 网络's ↑/↓ four stack at natural line heights as a
centred cluster instead of span-derived bands (row gaps ~8–10 → ~1.2 DIP; the plain
two-line blocks keep the derived pair). The single-column one-line strip keeps its
16-DIP pitch (already the compact form). The floors of those values are text-fit
measurements at 13px Segoe UI (the widest row is 内存 + 100% = 57.7 DIP; the widest net
value a 10-Gbit NIC's "1192.1 MB/s" ≈ 71.3 DIP) — derivation and constants: the compact
block at the top of `TaskbarWindow`'s layout constants. Settings card (设置 → 外观,
never gated on 悬浮模式 — it applies to both forms) **and** a checkable right-click
menu item, both funnelling into `App.OnCompactLayoutChanged` (which also drops the
transient flyout, like a placement change — its anchor column moved).

## 11. 任务栏显示器 — `TaskbarDisplays`

Not a sampler setting. `TaskbarDisplayCatalog` enumerates every active monitor with
`EnumDisplayMonitors` + `MONITORINFOEX`, obtains its interface ID/name with
`EnumDisplayDevicesW`, and associates current primary/secondary taskbar HWNDs through
`MonitorFromWindow`.

- **Yaml shape:** a list of `{ id, name }`; never an enum index, HWND, HMONITOR or rect. null =
  legacy/default “current primary”. A user change saves the COMPLETE checked set. Disconnected
  entries remain visible in settings and are not deleted; they become active again on return.
- **UI:** `SettingsWindow` builds one `SettingsCard` + `CheckBox` per display (plus disconnected
  saved entries). The last checked item cannot be unchecked. `CatalogChanged` → `RefreshDisplays`
  rebuilds that list live on hotplug/taskbar changes without writing config or resetting selection.
  **Assign a NEW `Items` list, never Clear/Add the old one**: `SettingsExpander`'s `ItemsRepeater`
  only observes replacement, not plain `List<object>` mutations. Cards without a current taskbar
  explain the Windows prerequisite; floating mode disables the expander.
- **Runtime:** `App.OnTaskbarDisplaysChanged` → `TaskbarOverlayManager.SetDisplaySelection` →
  reconcile. Every valid selected target gets its own STA/HWND/render pipeline and the same
  layout/snapshot. If no selected target is currently usable, primary is used temporarily WITHOUT
  rewriting the saved set. A selected secondary never falls back to primary individually.
- **Topology:** `SystemEvents.DisplaySettingsChanged` is only a debounced hint; the 2s catalog
  rescan also covers delayed secondary taskbars and Explorer changes. Entries are compared by
  stable ID and current HWND/HMONITOR association, cancelled entries cannot restart, and every
  fresh entry inherits the manager's complete visual configuration.

## 12. 项目顺序 — `ItemOrder` (null = CPU/内存/磁盘/GPU/网络)

A TaskbarWindow-layout chain shared by the taskbar and floating forms; no sampler state.

| | |
|---|---|
| Setter | `App.OnItemOrderChanged` → `TaskbarOverlayManager.SetItemOrder` → `TaskbarWindow.SetItemOrder` |
| Window state | `_itemOrder`, an immutable normalized `int[]` of slots 0=CPU 1=内存 2=磁盘 3=GPU 4=网络 |
| WM_APP | **YES — `WM_APP_SET_METRICS`**: drawing, hit-testing, popup anchors and target size all recompute at once |

- **UI:** 设置 → 外观 → 项目顺序 is a SIX-row list (0 CPU · 1 内存 · 2 磁盘 · 3 GPU · 4 网络 · 7 显存) plus
  恢复默认. Rows reorder by drag (`SettingsUi.OrderDrag`, hand-rolled pointer drag — never ListView reorder,
  gotchas §53.6) or by the ▲/▼ buttons; the order is committed ONCE on release, never per mouse move.
  `CommitOrder` writes `SettingsModel.ItemOrder` before firing the callback and re-rendering — firing the
  callback alone leaves the page reading a stale model and the list looks like it ignores the buttons.
- **Yaml:** a list of slot numbers, or null for the default order. Normalization removes invalid/duplicate
  entries and keeps the rest VERBATIM (a switched-off metric stays absent — never re-appended); restoring
  the default writes null. Slots 5/6 have no row of their own and are written back directly after 0/3.
- **Runtime:** App saves, closes the transient detail popup and broadcasts to every current overlay;
  `ConfigureWindow` gives rebuilt/new overlays the same order. 网络 and GPU 两者 remain atomic two-row
  items in every orientation (geometry: architecture's overlay-layout section).

## 13. 显示分割线 — `ShowSeparators` (null = off)

A pure TaskbarWindow-rendering chain shared by the horizontal/vertical taskbar forms and the
floating widget; no sampler state and no geometry change.

| | |
|---|---|
| Setter | `App.OnShowSeparatorsChanged` → `TaskbarOverlayManager.SetShowSeparators` → `TaskbarWindow.SetShowSeparators` |
| Window state | `_showSeparators` (volatile, default false; the App replays the saved state) |
| WM_APP | **`WM_APP_SNAPSHOT`** — reuses the existing redraw path immediately; no resize or re-sample |

Off skips only the horizontal/vertical separator passes; text, hover/selection fills, card outline,
layout and hit-testing are unchanged. Default is OFF; App writes only the on state (`showSeparators: true`) and
logs the change. `ConfigureWindow` replays the setting to every new/rebuilt overlay, and the startup
geometry log includes `分割线=True/False`.

## 14. GPU 显存（任务栏显示 = 显存）— `GpuTaskbarContent.Vram`

| | |
|---|---|
| Setter | `TaskbarWindow.SetGpuTempDisplay(content, tempIndex, fahrenheit)` (unchanged — the content enum grew) |
| Sampler state | none — `GpuSampler` always publishes `VramValid`/`VramPercent` + per-adapter `GpuInfo.VramPercent` |
| WM_APP | **YES — `WM_APP_SET_METRICS`**: 显存 is a SINGLE row that replaces the utilization row, so the packing changes (same shape as 温度) |

`GpuTaskbarContent` = `{ Usage, Temperature, Both, Vram }`; the value is the dedicated-memory
percentage over the SAME Taskmgr-style cap the detail popup prints (`DedicatedAdapterMemory +
DedicatedSystemMemory`, nice-rounded by `ApplyTaskmgrCapRounding`), so the row and the popup can
never disagree. Adapters without a dedicated segment (iGPU) contribute NaN and are excluded from
the headline — the row shows `--` when no adapter has a cap. The label for this row is 显存
(`TaskbarWindow.GpuAltLabel`), everything else reuses the 温度 row's geometry.

## 15. 硬件感測包（按需）— `CpuTemperatureEnabled` (null = on)

Not the usual sampler chain: the value comes from an ON-DEMAND pack, not from a per-tick sampler.

| | |
|---|---|
| Setter | `SamplingController.SetCpuTemperatureEnabled(bool)` → `SystemSampler` → `SensorPack.Enabled` |
| Demand | `SamplingController.RequestCpuTemperature()` → `SensorPack.Demand()` (2-minute TTL, atomic, lock-free) |
| Consumers | `DetailWindow.ShowColumn(0)` + `DetailWindow.Refresh()` while `Column == 0` refresh the demand |
| Publish | `SystemSnapshot.CpuTempValid` / `CpuTempCelsius` / `CpuTempSource` + `SystemSnapshot.Sensors` (`SensorEntry[]`：CPU 功耗/電壓/頻率/風扇、主板溫度、磁碟溫度、電池) |

The pack opens LibreHardwareMonitor **only** while a consumer keeps refreshing the demand window
(the CPU detail window), reads at 2 s, and unloads (`Computer.Close()`) after the window lapses.
A failed open (no PawnIO driver) is remembered for 60 s so the tick path never retries. The LHM
assemblies stay unfetched until the first open — see gotchas §49.

## 16. CPU 任务栏显示（使用率 / 温度）— `CpuTaskbarContent`

| | |
|---|---|
| Setter | `TaskbarOverlayManager.SetCpuTaskbarContent` → `TaskbarWindow.SetCpuTaskbarContent` |
| Sampler state | none directly — the window also calls `SamplingController.SetCpuTaskbarTemperature` so the pack stays demanded while the row shows a temperature |
| WM_APP | **no layout message** — the row count never changes; the label/value swap happens at draw, so `WM_APP_SNAPSHOT` is enough |

Unlike the GPU's 两者 (which adds a row and therefore needs `WM_APP_SET_METRICS`), the CPU slot
keeps ONE row and simply draws "温度 52°C" instead of "CPU 42%". The context menu's checkable
CPU 显示温度 item is the primary switch (the settings card is muxed through the same handler).

**Invariant**: a taskbar row showing the temperature has no per-tick UI refresh to hang a demand
on, so `SystemSampler.Sample` demands from the sampling path itself while that flag is on —
otherwise the on-demand pack would unload two minutes in and the row would read `--` forever.

## 17. 界面语言 — `UiLanguage`

| | |
|---|---|
| Setter | right-click menu → 语言 → 简体中文 / 繁體中文 / English → `App.OnLanguageChanged` |
| Storage | `uiLanguage` = null (zh-CN) / "zh-TW" / "en" |
| Applied | at startup (`Loc.Current = Loc.Parse(...)`) and on switch: `CloseDetail()` + close settings + drop the cached menu + `TaskbarOverlayManager.RedrawAll()` |

The catalogue lives in `src/Localization/Loc.cs`; the Simplified-Chinese strings themselves are
the keys and `Loc.ApplyOnce` walks a freshly built window's visual tree (detail pages are created
per open, the settings shell on demand), so no live bindings are involved. Logs stay Chinese on
purpose — they are a troubleshooting channel.

## 18. 顯示項目 / 項目順序 — `ItemOrder`（8 個槽、5 個詳情欄）

| | |
|---|---|
| Setter | `TaskbarOverlayManager.SetItemOrder(int[])` → `TaskbarWindow.SetItemOrder` |
| Sampler state | none — the order only decides WHICH rows are packed and in what order |
| WM_APP | **YES — `WM_APP_SET_METRICS`**: the row count (and so the overlay width) changes |

Slots: `0 CPU使用率 · 1 記憶體 · 2 磁碟 · 3 GPU使用率 · 4 網路 · 5 CPU溫度 · 6 GPU溫度 · 7 GPU顯存`.
`SampleBit(slot)` maps a slot onto the 5-bit sampling mask (0,5→0; 1→1; 2→2; 3,6,7→3; 4→4) and
`DetailColumn(slot)` maps it onto the detail popup page (5→CPU, 6/7→GPU) — the overlay's hit test
returns the SLOT so hover/selection highlight the row the cursor is actually on, and only the
toggle callback translates it to a column.

The extra rows used to be "content modes" on the CPU/GPU card (`cpuTaskbarContent` /
`gpuTaskbarContent`). Those yaml keys still load: `App.EffectiveItemOrder()` folds the legacy mode
into the order (Temperature→6 / 5, Both→3+6, Vram→7) so an old settings.yaml keeps its look. The
right-click menu's **顯示項目** toggles 5/6/7 in and out of the order; 項目順序 then reorders them
like any other metric.

Capacity: `PackedPositionCount = 10` / `GroupCount = 5` — all eight slots fit (網路 contributes two
rows), which is exactly the 9 rows + 1 alignment hole a 5-cell grid needs.

## 19. 字體大小 — `UiFontScale`（WPF + 覆蓋層）

| | |
|---|---|
| Setter | right-click menu → 字體大小 → `Typography.Apply` + `TaskbarOverlayManager.SetOverlayLayoutScale` |
| Sampler state | none |
| WM_APP | **YES — `WM_APP_SET_METRICS`** (the overlay's pitch and its 5 DirectWrite formats both change) |

Two layers, one setting:

- **WPF windows** (detail + settings): a `LayoutTransform` zoom plus a matching window width/height
  (`DetailWindow.ApplyUiScale`, `SettingsWindow.ApplyUiScale`).
- **Native overlay**: `TaskbarWindow._layoutScale` multiplies every measured pitch constant
  (`S(dip)`) AND rebuilds the five `IDWriteTextFormat`s (DWrite has no SetFontSize — the size is
  baked in at creation, so `RebuildTextFormats()` runs on the owning HWND's thread).

Ceiling is **1.15** (`MaxLayoutScale`): a two-line block is 2×17.29 + 1 + 2×4 = 43.6 DIP inside a
~48 DIP taskbar band, so beyond that the band physically cannot hold the pair. `MinLayoutScale`
is 0.85.

## 20. 監控歷史 — `history\*.csv` + 歷史視窗

| | |
|---|---|
| Producer | `SystemSampler.History` (`HistoryStore.Record`, one call per tick) |
| Consumer | right-click menu → 監控歷史 → `HistoryWindow` (reads only; never samples) |
| I/O | append every 5 min on a pool thread + `FlushNow()` on exit; 30-day purge at startup/flush |

Nine metrics (`HistoryStore.MetricNames`) are accumulated into per-minute buckets (avg/max/min/
count); 24 h stay in memory, older days are read back from `history\yyyy-MM-dd.csv`
(`SeriesFromFiles`, today always comes from memory). Ranges ≤24 h use the memory ring, longer ones
(7 days) mix CSV + memory.

## 21. 媒體播放器、工作列獨立空間佈局與同步歌詞

| settings.yaml key | 預設值 | 接線與作用對象 |
|---|---|---|
| `layoutSchemaVersion` | `2` | `App.MigrateTaskbarLayoutIfNeeded`（首次升級若未手動設定 `overlayOnLeft`，自動套用左右平衡預設） |
| `mediaBarEnabled` | `true` | `App.OnMediaBarEnabledChanged` → 啟停 `_media`、`_mediaBar`、`_lyricsBar` |
| `monitorZone` / `mediaZone` / `lyricsZone` | 自動 / `LeftEdge` / `LeftEdge` | `App.OnMonitorZoneChanged` / `OnMediaZoneChanged` / `OnLyricsZoneChanged` → `TaskbarLayoutCoordinator`（五區獨立停靠：`LeftEdge`／`LeftOfStart`／`RightOfStart`／`RightOfIcons`／`LeftOfTray`；統一經 `TaskbarOverlayManager.SetMonitorZone` 傳遞；`RightOfStart` 經 `TaskbarSpacerClient` 透過 Windows 官方 `InitializeXamlDiagnosticsEx` 載入 `FluentMonitor.TaskbarTap.dll` 至 `explorer.exe` 動態調整主工作列 `StartButton.Margin.Right` 原生推開圖示，退出或管線中斷時自動歸零還原） |
| `iconLabels` | `false` (`null`) | `App.OnIconLabelsChanged` → `TaskbarOverlayManager.SetIconLabels` → `TaskbarWindow`（`WM_APP_SET_METRICS`：以 13px Fluent 圖示取代文字標籤、調降欄寬下限約 35%，並通知 `_mediaBar.RequestLayoutRefresh()` 即時補位） |
| `mediaLayoutOrder` | `["media","lyrics","monitor"]` | 同區域多元件的由左至右順序（`TaskbarLayoutCoordinator` 計算監控保留寬度與排列） |
| `mediaControlsMode` | `OnHover` | `MediaTaskbarWindow[Media]` 播放按鈕顯示方式（`OnHover` 平時極簡僅封面＋曲名、移入零跳動平滑浮現；或 `Always` 常駐） |
| `mediaBarWidth` | `210` (`160..340` DIP) | 媒體播放器固定寬度（`Always` 未設定時回退 `272` DIP） |
| `taskbarAntiCollision` | `true` | `TaskbarLayoutCoordinator` 即時偵測 Start／TrayNotifyWnd 邊界，空間不足優先收窄／暫隱歌詞防碰撞 |
| `monitorOffsetPx` / `mediaOffsetPx` / `lyricsOffsetPx` | `0` (`-200..200` DIP) | 三元件獨立水平微調偏移 |
| `mediaLyricsEnabled` | `true` | 啟停獨立 `_lyricsBar` 視窗與重算保留寬度 |
| `mediaLyricsBilingual` | `true` | `_lyricsBar` 工作列雙行雙語精湊／僅原文切換 |
| `mediaLyricsWidth` | `240` (`120..480` DIP) | `_lyricsBar` 槽位固定寬度（防抖寫檔） |
| `mediaTitleScrollMode` | `Loop` | `_mediaBar` 歌名／歌手捲動（`Loop`／`Bounce`） |
| `mediaLyricsScrollMode` | `Loop` | `_lyricsBar`（`Loop`／`Bounce`） |
| `mediaLocalLyricsDir` | `""` | `MediaController.UpdateSettings` → `LyricsEngine` 清快取重查 |
| `mediaLyricsOnline` | `true` | `MediaController.UpdateSettings`（開關 LRCLIB 查詢） |
| `mediaLyricsOffsetMs` | `0` (`-2000..2000`) | `App.OnMediaLyricsOffsetChanged` 或浮窗 `±100ms` 微調（防抖寫檔） |

此外，LRCLIB 線上結果快取存放於安裝目錄下的 `cache/lyrics/*.json`（上限 300 檔，由 `UpdateApplier.ProtectedTopLevelNames` 保護，設定頁可一鍵清除）。

## 22. 桌面音樂條（音訊視覺化）— `AudioVisualizer`（`audioVisualizer` 巢狀區塊，預設關閉）

| 項目 | 說明 |
|---|---|
| Owner | `AudioVisualizerController`（`src/AudioViz/`），由 `App` 持有並於 `OnExit` 釋放 |
| Storage | `settings.yaml` 的 `audioVisualizer:` 巢狀鍵（所有子欄位 nullable，僅寫入非預設值；預設 `enabled = false`） |
| 零常駐原則 | 停用時不建立任何擷取執行緒、桌面視窗、D3D11/D2D1/DComp 或 WASAPI 裝置 |
| 入口 | 右鍵選單群組 1 快捷開關（`menu.audioviz.show`）與 WinUI 3 設定頁獨立分頁「桌面音樂條」（`SettingsUi.AudioViz.cs`） |
| 媒體連動 | `MediaBarEnabled=false` 但桌面音樂條開啟且使用 `AlbumArt`/`DynamicAlbum`/`FollowMediaPlayer` 時，`App.PushMediaBarSettings` 按需維持 `MediaController` 執行 |
| 軟體篩選 | `filterMode`（`All`/`Whitelist`/`Blacklist`/`FollowMediaPlayer`）＋ `filterApps`（`.exe` 名稱清單）；Win11 優先透過 `ActivateAudioInterfaceAsync` + `VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK` 真・行程樹隔離擷取，不支援時自動降級為 `IAudioSessionManager2` 峰值門控 |
| AGC 與風格 | `agcMode`（`Off`/`Gentle`/`Dynamic`/`Punchy`）＋ `agcTargetLevel`（50–95%）＋ `sensitivity` ＋ `eqPreset`；`shape`（13 種風格）、`colorMode`（9 種色彩）、`glowEnabled`/`glowIntensity`（1/2 解析度 `SPEED`/`HARD` 光暈）、`monitorId`（`TaskbarDisplayCatalog` 穩定 ID）、`background*`、`targetFps`、`pauseOnFullscreen`、`pauseWhenOccluded`（預設 `true`，精準矩形遮蔽暫停）、`silentBehavior`（`FadeOut`/`IdleBars`） |

## 23. 工作列時鐘自訂 — `TaskbarClock`（`taskbarClock` 巢狀區塊，預設關閉）

| 項目 | 說明 |
|---|---|
| Owner | `TaskbarClockController`（`src/TaskbarTweaks/`），經 `TaskbarSpacerClient` 共用單一 TAP v7 管道（`\\.\pipe\FluentMonitor.TaskbarTap.v7`） |
| Storage | `settings.yaml` 的 `taskbarClock:` 巢狀鍵（所有子欄位 nullable，預設 `enabled = false`） |
| 零常駐原則 | 停用時不建立計時器、不訂閱 `SystemEvents.TimeChanged`，且不啟動 TAP 背景執行緒 |
| 範圍與語法 | 純本機日期／時間／星期／週數／多時區（`%time%`/`%timeN%`、`%date%`/`%dateN%`、`dateLocale`、`%weekday%`/`%weekday_num%`、`%weeknum%`/`%weeknum_iso%`、`%dayofyear%`、`%timezone%`、`%time_tzN%`/`%date_tzN%`/`%weekday_tzN%`、`%newline%`/`%n%`、`showSeconds`、`tooltipLine`+`Append`/`Replace`），**無任何外部網路請求或監控重複項**；搭配 `maxWidth`、`textSpacing` 與獨立 `topStyle`/`bottomStyle`（隱藏、色票、對齊、字型、大小、字重、斜體、寬度、字元間距、行高） |
| UI 入口 | WinUI 3 設定頁獨立分頁「工作列時鐘」（`SettingsUi.TaskbarClock.cs`，含即時格式預覽與語法速查） |

## 24. 工作列圖示分隔線 — `TaskbarSeparators`（`taskbarSeparators` 巢狀區塊，預設關閉）

| 項目 | 說明 |
|---|---|
| Owner | `TaskbarSeparatorController`（`src/TaskbarTweaks/`），經 `TaskbarSpacerClient` 呼叫 `explorer.exe` 內 `IPinManagerInterop3` 與 XAML 視覺樹樣式覆寫 |
| Storage | `settings.yaml` 的 `taskbarSeparators:` 巢狀鍵（`enabled`、`width`、`iconRotation`、`iconBrightness`、`iconAlpha`、`customIconPath`、`separatorIds`；預設 `enabled = false`） |
| 檔案與生命週期 | 惰性 `systray.exe`（回退 `cmd.exe /d /c exit`）捷徑與多尺寸 `.ico` 存於 `cache\separators\`，並寫入含 `.FMSEP8F3.` 擁有權標記的 `PKEY_AppUserModel_ID`。正常退出程式保留已釘選順序；**關閉總開關或點擊移除全部**會透過 `IPinManagerInterop3` 自動取消釘選並清除所有屬於本程式的 `.lnk`/`.ico` 及已驗證的 `User Pinned\TaskBar` 複本 |
| UI 入口 | WinUI 3 設定頁獨立分頁「圖示分隔線」（`SettingsUi.TaskbarSeparators.cs`，外觀旋轉／亮度／不透明度滑桿帶 350 ms 節流合併），開啟時亦於 FluentMonitor 右鍵選單提供快速「新增／移除最後一條」；工作列分隔線本體右鍵改顯示單一「移除分隔線」以防狀態失同步（不攔截工作列空白處中鍵） |

## Not in settings.yaml at all

**开机自启动** — the scheduled task itself is the state (`src/StartupTask.cs`). Never add a
key for it.
