# 内存量测流程（RAM 400 MB 调查）

面向维护者。代码侧的硬规则在 `AGENTS.md`，这里是**怎么量**，以及量出来的数字该记在哪。

结论先行：本项目一进程同时载入 .NET 8、WPF、WinUI 3（Windows App SDK 1.8）与 DirectN/D2D，四个框架各有自己的堆；**只看一个数字没有意义**，必须把「私有工作集」「Private Bytes」「托管堆」「Image / Mapped File」分开看，否则会把共享的映射页当成泄漏，或把 GC 未回收当成内嵌组件的锅。

## 1. 开关：exe 旁的 `memory-trace.flag`

日志里的内存快照默认**关闭**，关闭时开销只有一次 `File.Exists`（结果缓存在 `Logger.MemoryTraceEnabled`），Release 版也能用：

```text
bin/Debug/net8.0-windows10.0.19041.0/win-x64/memory-trace.flag
```

建空文件即可开启。为什么用文件而不是环境变量：提权重启后子进程拿不到父进程的环境变量（`docs/gotchas.md` §63），而这个 app 正常运行时就是提权的。

关闭 = 删掉该文件并重启 app。

## 2. 日志行的字段

每次触发写**一行** `DEBUG`，格式固定，可以直接拿两次运行做 diff：

```text
内存快照 [预热完成] 私人工作集=182.4MB、工作集=241.9MB、Private Bytes=198.7MB、托管堆(GetTotalMemory)=21.3MB、托管已提交=24.8MB、各代(SizeAfter)=Gen0 0.4MB/Gen1 2.1MB/Gen2 12.6MB/LOH 1.8MB/POH 0.2MB、GC 次数(0/1/2)=37/5/2、已载入组件=214（其中无磁盘位置=96）、原生模块=142 共 88.6MB（前5：Microsoft.UI.Xaml.dll=24.1MB, coreclr.dll=12.2MB, …）
```

| 字段 | 来源 | 看什么 |
| --- | --- | --- |
| 私人工作集 | `NtQuerySystemInformation` 的 `WorkingSetPrivateSize` | 任务管理器的「内存」列。**判泄漏用这个**：只算本进程独占的驻留页 |
| 工作集 | `K32GetProcessMemoryInfo` 的 `WorkingSetSize` | 含共享的 Image / Mapped 页，会被别的进程抬高 |
| Private Bytes | `ProcessMemoryCountersEx.PrivateUsage` | VMMap 的 **Private** 总数（提交量，不是驻留量）。比私人工作集大是正常的 |
| 托管堆 | `GC.GetTotalMemory(false)` | 不含未回收对象以外的原生内存；不代表 .NET 进程的真实占用 |
| 托管已提交 | `GC.GetGCMemoryInfo().TotalCommittedBytes` | GC 已经从 OS 要来的托管段。比上一项大很多 = 段碎片化 |
| 各代 `SizeAfter` | `GenerationInfo[].SizeAfterBytes` | 哪一代在涨。Gen2/LOH 涨而 Gen0 平 = 长期存活对象 |
| GC 次数 | `GC.CollectionCount(0/1/2)` | 0 代次数涨得飞快而内存不降 = 分配率过高 |
| 已载入组件 | `AppDomain.CurrentDomain.GetAssemblies().Length` | Costura 内嵌组件在启动时一次性全部解压载入，这个数在启动后就该稳定 |
| 组件中「无磁盘位置」数 | `Assembly.Location` 为空的组件数 | Costura 用 `Assembly.Load(byte[])` 载入的组件**没有文件落盘**，`Location` 正好为空。这个数要和 `private_bytes` 一起涨，才能证明内嵌的那部分是私有内存而不是共享映射 |
| 原生模块数 / 总大小 / 前 5 大 | `Process.GetCurrentProcess().Modules` 的 `ModuleMemorySize` | Image 侧的大头。工作集 − 私人工作集 ≈ 这些 DLL 的映射页；某个 DLL 在 Private 里另有影子，就是它被 `Load(byte[])` 过 |

OS 查询失败写 `-1` / `n/a`，不写 `0`：让「未知」无法冒充「空」。

触发点（只有这 5 个，都在 UI 事件上）：

| 时机 | 记录者 |
| --- | --- |
| 预热完成（`Prewarm()` 之后） | `src/App.xaml.cs`（`Logger.MemorySnapshot("预热完成")`） |
| 启动完成（`OnStartup` 末尾） | `src/App.xaml.cs` |
| 详情浮窗打开 / 关闭 | `src/UI/SystemUi/DetailWindowUi.cs`（关闭时每次记，打开时只在**真正从关到开**时记） |
| 设置窗口打开 / 关闭 | `src/App.xaml.cs` |

## 3. 量测手段：三件外部工具 + 一个内置基准

### 3.1 VMMap（拆 Private Data / Managed Heap / Image）

1. 启动 app，等日志出现「启动完成」，**再等 30 秒**让 `SystemInfo.TrimMemory` 的空闲 GC 跑完（`TrimMinIntervalMs = 30000`）。
2. VMMap → *Select…* → 选中 `FluentMonitor.exe` 进程。
3. 先看 **Summary** 页的五行：`Private Data`、`Managed Heap`、`Image`、`Mapped File`、`Shareable`。
4. *File → Save*，存成 `before.vmmap`；改完代码后再存 `after.vmmap`，VMMap 可直接 diff 两个存档。
5. 需要归因到模块时切 **Private Data** 页，按 `Size` 排序：
   - 大量 `Private Data` 计入某个 `*.dll` 但没有 `Image` 影子 → 该 DLL 是经 `Assembly.Load(byte[])` 进来的（Costura 的行为），这部分**必然**是私有内存，删不删得掉取决于能不能改成散档或单档发布（见 §5）。
   - `Managed Heap` 一点一点长、`Private Data` 跟着长 → 托管对象（图标缓存、历史环形缓冲、XAML 树）没有上限。
   - `Image` 涨 → 新加载的 DLL，或 JIT / ReadyToRun 的代码页。

### 3.2 `dotnet-counters`（实时看 GC 与工作集）

```powershell
dotnet tool install --global dotnet-counters   # 一次性
dotnet-counters monitor --process-id <pid> --counters System.Runtime
```

看四个值：`working-set`（含共享）、`gc-heap-size`、`gen-2-size`、`loh-size`。开关详情浮窗时盯 `working-set` 的锯齿——涨上去不落说明释放依赖下一次 GC，不是泄漏；峰值持续抬高才是。

要区分「GC 之后没降」还是「根本没触发 GC」：加 `--counters System.Runtime[gc-collection-count-0,gc-collection-count-2]`，或直接看日志行里的 `GC 次数`。

### 3.3 `dotnet-gcdump`（托管堆归因）

```powershell
dotnet-gcdump collect -p <pid> -o before.gcdump
# …开关 30 次详情浮窗…
dotnet-gcdump collect -p <pid> -o after.gcdump
```

在 Visual Studio 里打开两个 `.gcdump`（*File → Open*），用 **Compare** 看哪种类型在涨。重点怀疑对象：`Microsoft.UI.Xaml.*` 控件实例（每次 `BuildPage()` 都是新建实例，旧树是否真的断开）、`System.Drawing.Bitmap` / `HICON` 包装（`ProcessIconCache`）、`SolidColorBrush`（FluentStyle 每次调用都 new）。

`gcdump` 只看托管堆，**看不到** WinUI 的原生 DComp/D2D 表面；那部分要靠 VMMap 的 Private Data 页和「开关 30 次后回不回落」判断。

### 3.4 内置基准：`memory-bench.flag` + `tools/memory-bench.ps1`

手点 30 次没人能保证两次运行一模一样，所以阶段 0 把量测脚本化：

1. 在 exe 旁建空文件 `memory-bench.flag`（和 `memory-trace.flag` 同样的理由：提权重启后子进程拿不到环境变量，§63）。
2. 启动 app。它立刻记一行 `量测开始`，然后按固定剧本自己跑完并退出：

| 顺序 | 等待 | 动作 | 快照标签 |
| --- | --- | --- | --- |
| 0 | — | — | `量测开始` |
| 1 | 120 s | — | `稳定2分钟`（启动基线；`TrimMemory` 的 30 s 空闲 GC 早已落地） |
| 2 | 0 | 打开详情浮窗 | — |
| 3 | 1 s | 关闭详情浮窗 | `详情1次` |
| 4 | 30 s | — | — |
| 5 | 30 轮 ×（打开 → 1 s → 关闭 → 1 s） | | — |
| 6 | 0 | — | `详情30次`（**在** 60 s 空闲 GC 之前取样，否则残留会被一次 `GC.Collect` 抹掉） |
| 7 | 60 s | — | — |
| 8 | 0 | 打开设置窗口 | `设置窗口打开` |
| 9 | 2 s | 关闭设置窗口 | `设置窗口关闭` |
| 10 | 30 s | — | `结束`，随后 app 自行退出 |

总共约 5 分钟。`tag` 为空的行只写在日志里，不进 CSV。

同一时刻还会写一份 CSV（原始字节与计数，一行一个快照）：

```text
<exe>/logs/memory-bench-yyyyMMdd-HHmmss.csv
```

```text
elapsed_s,tag,private_ws_bytes,ws_bytes,private_bytes,managed_heap_bytes,managed_committed_bytes,
gen0_bytes,gen1_bytes,gen2_bytes,loh_bytes,poh_bytes,gc0,gc1,gc2,assemblies,
memory_only_assemblies,native_modules,native_module_bytes,native_top5,
handles,gdi_objects,user_objects,threads,top_windows,visible_windows,window_classes,
alive_objects,alive_kinds,created_objects,released_objects
```

`memory_only_assemblies` 是整份调查的关键列：它统计 `Assembly.Location` 为空的组件，也就是 Costura 用 `Assembly.Load(byte[])` 载进来的那些。**只有它和 `private_bytes` 同步上涨，才能说「内嵌组件确实是私有内存」**——否则别在报告里把它当结论。

`handles` / `gdi_objects` / `user_objects` / `threads` 来自 `GetGuiResources` 与 `Process.HandleCount`，`top_windows` / `visible_windows` / `window_classes` 是自己 pid 的顶层窗口普查（**顶层窗口数不涨而句柄涨**，说明残留在子对象而不是 HWND），`alive_objects` 是弱引用普查：`InstanceTracker` 在构造时 `Created`、在确定性释放点 `Released`，并对 `DetailWindowUi` / `DetailWindowHost` / `RootGrid` / `MicaSurface` / `WinUIWindow` 各留一个 `WeakReference`，每行快照读一次「建了几次 / 放了几次 / 还活着几个」。**注意：没有强制 GC 的那一行，`alive_objects` 含「只是还没回收」的对象，不是泄漏证据**——只有长跑的 `GC后` 行（`ForceCollectAndReport`，只在基准旗标下执行）才是。

`native_top5` 是模块映像前五名（NVIDIA 驱动三件套通常占前四）。

一键跑多轮（Release；脚本自己提权一次，然后逐轮启动 app、收集 CSV、清旗标）：

```powershell
pwsh -File tools/memory-bench.ps1 -Count 5 -Label B3 -Scenario standard
```

`-Scenario` 决定 app 里跑哪套剧本（脚本把名字写进 exe 旁的 `memory-bench-scenario.txt`，app 启动时读一次）：

| 剧本 | 做什么 | 行数 | 用来回答 |
| --- | --- | --- | --- |
| `standard` | 稳定 2 分钟 → 开 1 次 → 30 次开合 → 设置窗开关 → 结束 | 8 | 开合成本、泄漏斜率、设置窗成本 |
| `long` | 稳定 2 分钟 → 1 次开 → **300 次**开合（每 50 次快照一次）→ 结束态强制 GC | 12 | 增长是否线性、残留归谁 |
| `long-smoke` | 同 `long` 但只 8 次、20 秒稳定期 | 7 | 改完代码先确认基准还活着 |
| `settle` | **完全不开浮窗**：稳定 2 分钟后直接结束 | 2 | 只比 GC 设定，不受开合噪声干扰 |
| `hold` | 开 1 次并钉选，等到 `memory-bench-stop.flag` 或 4 分钟 | 2 | 截屏对照时要让窗一直在 |

产物在 `artifacts/memory-bench/`：`B3-run1.csv`…、`B3-run1-beat.txt`（UI 心跳：`ui_max_stall_ms` / `beat_ticks` / `gaps_over_50ms` / `max_gap_ms`）、`B3-summary.txt`（每轮耗时 / 行数 / 是否失败）、每轮的当天日志 `B3-run1.log`（`Show→PaintedChanged` 与 `首次构建` 的毫秒数只在日志里）。

脚本刻意做的几件事：发现已有 `FluentMonitor` 在跑就**报错退出**（它不会杀不是自己启动的进程）；启动前删掉残留的 `shutdown.sentinel`（否则 app 一起来就退出）；旗标只在一轮的存在期间存在；每轮之间等 5 s，避免两个进程抢同一个日志文件。

还有两条会让量测失真的坑，脚本已经处理：

- **首次启动引导**。exe 旁没有 `settings.yaml` 时 app 视为新安装，会在启动时弹引导窗并**卡住约 2 分钟**，量测根本没开始。脚本在缺文件时先写一份只含 `startupGuideCompleted: true` 与 `elevationConsent: true` 的 `settings.yaml`（已有文件绝不覆盖），否则每轮白等两分钟。
- **被截断的运行**。每个剧本有固定行数（上表），脚本按 `-Scenario` 校验。行数不足说明 app 中途死了或被杀了，脚本记 `FAILED` 并退出非零——**半轮的 CSV 不许和完整轮平均**，否则「泄漏」会被一次早死洗掉。历史上就吃过这个亏：一轮 176 秒只写了 1 行仍被当成 `ok`，因为当时只要求 ≥6 行而 `standard` 本来写 7 行。

**版本对照**（每行 = 一个构建跑 `-Count N`，只比较**同一 `tag`** 跨构建的差）：

| 代号 | 组成 | 回答什么 |
| --- | --- | --- |
| B0 | `6f0d6a6`（量测代码）+ 基准驱动 | 现状：启动基线多大、单次开合成本、30 次是否线性 |
| B1 | B0 + `0288903` | 只改 GC 设定（非并发 GC、关 TieredPGO、`ConserveMemory=5`）能省多少、有没有变慢 |
| B2 | B1 + `465491a` | 图示快取 LRU 64 + 关闭时清 WinUI 图示，到底值多少 |
| B3 | B2 + `9af6c3f`（= main） | 隐藏时释放 Mica 控制器，常驻的那一个 DComp/Mica 表面值多少 |
| B4 | B3 + `c6ce1cf`（关闭即销毁 WinUI 窗） | 每次开窗都新建一扇窗、关时只 `Hide()`，一扇窗值多少 MB |
| B5 | `round3` 分支（多出句柄/GDI/窗口/弱引用列与 UI 心跳） | 残留在托管还是原生、GC 设定哪个有效（§10、§11） |
| B4costura | B4 拆掉 Costura | 内嵌组件到底值多少（§8.1） |

## 4. 对照表（贴进 issue / PR 用这个格式）

同一台机、同一桌布、透明效果开启、每个时点都等到日志静默 ≥ 30 秒后再取数：

| 时点 | 私人工作集 | Private Bytes | 托管堆 | 托管已提交 | Gen2+LOH | 已载入组件 | VMMap Private Data | VMMap Managed Heap | VMMap Image |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 启动后 2 分钟 | | | | | | | | | |
| 开 / 关详情 1 次 | | | | | | | | | |
| 开 / 关详情 30 次 | | | | | | | | | |
| 开启设置窗口 | | | | | | | | | |

四行分别回答四个问题：

1. **启动基线**有多大，其中 Image 占多少（框架依赖发布时，Windows App SDK / WPF 的 DLL 大多是 mapped image，不算私有）。
2. 一次打开浮窗的**单次成本**（XAML 树 + 材质层 + 图标）。
3. 30 次后**是否线性增长**：涨了 = 每次都没释放；不涨 = 只是首次成本。
4. 设置窗口的**额外常驻**（它自己一整套页面树，且隐藏后未必回收）。

## 5. 已知的大户与它们的性质

| 项目 | 性质 | 能不能省 |
| --- | --- | --- |
| Costura 内嵌组件（`Assembly.Load(byte[])`） | 私有内存，随组件数线性 | 能，但要改打包方式（散档 / 单档发布），见阶段 3 方案 |
| 启动时的 `Prewarm()`（WinUI core + 控制项样式；五个页面树自 2026-11-29 起不再预热，见 §14） | 私有内存，一次性 | 能，但换成首次打开的延迟 |
| `DetailWindowHost` 的窗与 XAML 树 | 私有内存，**每次打开一扇新窗** | `c6ce1cf` 起 `Close()` 直接 `Dispose()` 销毁窗（实测约 2.5 MB/次）；隐藏时仍释放材质控制器 |
| 图标缓存（`DetailInteractions.s_winUiIcons`、`ProcessIconCache._byPath`） | 托管 + 原生位图，阶段 2 起各 64 笔 LRU，且浮窗关闭时清 WinUI 那份 | 已加上限；真实收益要看 B1/B2 同一 `tag` 的差 |
| `HistoryStore` 环形缓冲（24×60 笔） | 托管，固定 | 不是大户 |

## 6. 别做的事

`docs/gotchas.md` §20：`TrimMemory` 只做 GC，**不许**恢复 `SetProcessWorkingSetSize(-1,-1)` 强行修剪工作集——那只是把页换出去，下次访问再换回来，量出来的数字好看、实际更慢；也不许 burst / `WaitForPendingFinalizers`。真要「闲置后修剪工作集」，只能是独立、默认关闭的选项，且闲置 ≥ 60 秒、所有窗口都隐藏才执行（阶段 3 讨论，尚未实现）。

## 7. 实测结果记在哪

§4 的对照表由 §3.4 的基准填：同一台机、同一桌布、透明效果开启，B0 与 B1/B2/B3 各跑一遍，把**同一 `tag`** 的数字并列。原始 CSV 留在 `artifacts/memory-bench/`（不进版本库），结论写进 issue。

没有跑过的构建不要写数字，也不要拿另一个 `tag` 的行去凑：`稳定2分钟` 是启动基线，`详情30次` 是 30 次开合后的残留，两者混比会得出「改了反而变多」的假结论。

## 8. 2026-11-26 的实测结果（单机，每个构建 2 轮）

同一台机、同一桌布、透明效果开启，每轮 319–321 秒、8 行快照。B0–B2 跑的是 D:/bench 下的 git worktree，B3/B4 跑仓库自己的 bin/Release。下表是 `private_ws_bytes`（任务管理器「内存」列），单位 MB，两轮分别列出。

| 时点 | B0 现状 | B1 +GC 设定 | B2 +图示 LRU | B3 +材质释放 | B4 +关闭销窗 |
| --- | --- | --- | --- | --- | --- |
| 量测开始 | 134.4 / 135.2 | 82.5 / 82.6 | 82.6 / 82.6 | 82.5 / 82.7 | 82.2 / 82.1 |
| 稳定2分钟 | 186.0 / 186.4 | 134.1 / 153.4 | 135.0 / 135.2 | 135.3 / 134.7 | 135.6 / 135.2 |
| 详情浮窗（首次打开） | 197.4 / 197.0 | 145.7 / 153.7 | 146.8 / 146.9 | 147.3 / 146.4 | 146.1 / 145.4 |
| 详情1次（刚关） | 221.0 / 217.3 | 168.0 / 155.5 | 168.6 / 168.9 | 169.4 / 168.8 | 168.4 / 168.0 |
| 详情30次 | 256.4 / 264.3 | 241.2 / 246.2 | 241.2 / 272.7 | 247.1 / 240.9 | 185.6 / 186.6 |
| 设置窗口打开 | 266.5 / 277.9 | 258.8 / 263.3 | 257.1 / 292.9 | 259.3 / 260.0 | 189.9 / 191.4 |
| 结束 | 269.4 / 278.8 | 263.6 / 268.4 | 259.6 / 299.4 | 264.1 / 267.8 | 191.7 / 192.2 |

结论，按证据强度排：

1. **每次打开详情浮窗都新建一扇 WinUI 窗，关了只 Hide()**，没有任何代码调 `DetailWindowUi.Dispose()`，30 次开合因此留下 30 扇窗。B0–B3 的「详情1次 → 详情30次」增量是 **+72…+104 MB**（约 2.4–3.5 MB/次，n=2 的方差就在这个量级），B4（`c6ce1cf` 关闭即销毁）把它压到 **+17 / +19 MB**，末端从 259–279 MB 降到 **192 MB**。这一条是 400 MB 的主因，其它几项都是零头。
2. **GC 设定（`0288903`）把 2 分钟基线压掉约 50 MB**：186 → 134 MB，4 轮里 3 轮落在 134–136；B1 第 2 轮 153 MB 是启动时就多载了 40 个原生模块、托管堆 51 MB 的离群值。末端只差约 10 MB。
3. **图示 LRU（`465491a`）与隐藏时释放材质（`9af6c3f`）在这个量级上测不出差异**：B1/B2/B3 同一 `tag` 互差都在噪声内（±30 MB）。没有实测支持就不许写「省了多少 MB」——它们的价值是「有上限」这件事本身，不是已量到的数字。
4. **设置窗口**在这个已预热的进程里只要 **4–6 MB**（B4：185.6 → 189.9），关掉后不回收（189.9 → 192.2）。
5. **首次点击的同步成本**（`详情浮窗首次构建`，B4 两轮 62 次）：p50 **143–149 ms**、p90 181 ms、最大 **342 ms**（冷启动后第一次），之后每次 130–190 ms。**建窗 → 材质 Painted** 的 p50 只有 **0.7 ms**、最大 8.6 ms，所以树内那层不透明兜底基本看不见，不存在「先闪一帧平底色」的窗口。
6. B4 在 30 次开合后仍有 **+17 MB（约 0.6 MB/次）**的残留，未定位（页面树、图标位图、离屏表面都有可能），要继续查就用 §3 的 `dotnet-gcdump` 做两份 diff。

测量本身的已知噪声：每轮结束时的托管堆在 11–60 MB 之间跳（最后一次采样撞上或错过一次 GC），所以**托管堆那一列不要跨轮比较**，只看 `private_ws`、`private_bytes`、`native_modules` 三列。

### 8.1 把 Costura 拆掉之后（B4costura，2 轮）

B4 = `/d/bench/B4` 工作树：删 `FodyWeavers.xml`、删 csproj 里的 `Fody` / `Costura.Fody` 两个 `PackageReference`，Release 出 272,896 字节的 exe 加 **57 个散档 DLL**。同样跑 2 轮（319.2 / 319.1 秒）。

| 时点 | 保留 Costura（B4 两轮） | 拆掉（两轮） | 差 |
| --- | --- | --- | --- |
| 量测开始（0.03 秒） | 82.2 / 82.1 | 31.1 / 32.3 | **−50.5** |
| 稳定2分钟 | 135.6 / 135.2 | 132.1 / 131.8 | −3.4 |
| 详情浮窗（首次打开） | 146.1 / 145.4 | 143.7 / 143.8 | −2.0 |
| 详情1次（刚关） | 168.4 / 168.0 | 165.8 / 166.9 | −1.9 |
| 详情30次 | 185.6 / 186.6 | 185.7 / 185.2 | −0.7 |
| 设置窗口打开 | 189.9 / 191.4 | 193.6 / 189.9 | +1.1 |
| 结束 | 191.7 / 192.2 | 189.9 / 191.3 | −1.4 |

机制证据：`memory_only_assemblies` 从 **10–14 → 0/1**（内嵌组件的 `Assembly.Load(byte[])` 副本确实消失了），启动瞬间 `private_bytes` 从 142 MB 降到 **82 MB**。

结论：Costura 那 50 MB 是「刚载入还没被换出去」的私人页，2 分钟后就只剩 2–3 MB，30 次开合之后测不出差异（落在 ±2–4 MB 噪声里），`private_bytes` 稳态反而略高。**所以不值得为内存拆 Costura**：收益是一次性的、只在启动头几秒，代价是发布件从 1 个 exe 变成 58 个文件、`tools/pack.ps1` 第 5 行的说法和整条发包链都要改。

顺带确认一件事：任务管理器「記憶體」列是**私人工作集**（这里的 `private_ws`），而 `ws_bytes`（工作集）在 B4 是 **405 MB**——多出来的是映射的 image，前三是 `nvgpucomp64.dll` 110.3 MB、`nvwgf2umx.dll` 88.6 MB、`nvd3dumx.dll` 42.4 MB（NVIDIA 驱动），不属于这个程序能省的部分。

## 9. 阶段 3 的三项取舍（2026-11-26 决定，未改代码）

1. **延后预热**：`Prewarm()` 实测 **108.8 ms**（一次，`预热耗时` 日志）。而首次点击的 p50 143–149 ms 是在**已预热**的进程里量的，所以挪掉预热 = 每次冷启动后的第一次点击再多等 100–150 ms（未实测）。决定：**保留预热**，这个程序常驻工作列，手感优先于那 108 ms 的启动内存。
2. **闲置后关闭详情窗**：`c6ce1cf` 起 `Close()` 已经 `Dispose()` 整个 WinUI 窗，每次点击本来就走「新建」，重建成本就是首次点击的 **p50 143–149 ms**。也就是说这条目标已经等价达成，不需要再加「隐藏 N 秒后关闭」的计时器。
3. **ReadyToRun**：**未实施**。R2R 只改善 JIT 与启动时间，不影响本任务量到的稳态 `private_ws`；它也不解决 Costura 的问题（内嵌组件是运行期 `Assembly.Load`，R2R 编的是 exe 自己的 native image）。将来若做，发布件仍要带 .NET 8 Desktop Runtime x64 与 Windows App Runtime 1.8（§70），且 `runtimeconfig.json` 必须随件发出，否则 §20 的 GC 设定静默失效。


## 10. GC 设定的六变体对照（2026-11-27，`settle` 剧本，每个变体 3 轮）

方法：不改代码，只替换 `bin/Release/net8.0-windows10.0.19041.0/win-x64/FluentMonitor.runtimeconfig.json`——MSBuild 把 csproj 的三行开关写进这个文件，所以换文件就等于换设定。每换一次跑 `-Scenario settle -Count 3`。`settle` 剧本**完全不开浮窗**，比的是「启动 + 静置 2 分钟」的成本，不含开合噪声。

| 代号 | runtimeconfig | 量测开始（中位） | 结束（中位） | 结束态与 G0 差 |
| --- | --- | --- | --- | --- |
| G0 | 无（三项都不写） | 137.3 MB | 191.3 MB | — |
| G1 | `System.GC.Concurrent=false` | 112.7 | 160.8 | −30.5 |
| G2 | `System.Runtime.TieredPGO=false` | 137.3 | 185.4 | −5.9（G0 自身波动 11.1 MB，量不到） |
| G3 | `System.GC.ConserveMemory=5` | 114.0 | 132.8 | −58.5 |
| G4 | 三项全开（当时 csproj） | 83.1 | 135.5 | −55.8 |
| G5 | 非并发 + `ConserveMemory=5`（无 TieredPGO） | 83.2 | ≈137.2 | −54.1 |

每轮原始值（结束态私人工作集）：G0 200.7 / 191.3 / 189.6，G1 160.8 / 160.7 / 160.9，G2 185.6 / 184.9 / 185.4，G3 132.7 / 133.2 / 132.8，G4 134.5 / 135.6 / 135.5，G5 137.4 / 137.1。G5 第三轮跑完前汇总脚本已取数，故只取两轮。

成本（`dotnet-counters collect --counters System.Runtime`，18 轮 = 6 变体 × 3；计数器真名是 `% Time in GC since last GC (%)`、`Time paused by GC (ms / 1 sec)`、`Allocation Rate (B / 1 sec)`、`GC Heap Size (MB)`）：

- `% Time in GC` 均值 **0.44–0.89 %**（每个变体每一轮都在此区间，最大 1–2 %）；GC 造成的暂停 0.02–0.29 ms/s；分配率 0.9 MB/s（含启动的三轮 1.5–2.1）；`GC Heap Size` 均值 **27.0–28.0 MB，六个变体没有差别**。
- UI 线程最大停顿（20 ms 心跳计时器，读 `-beat.txt`）：G0 **294**（那一轮撞上启动，随后两轮 39 / 29）、G1 37 / 38 / 40、G2 28 / 34 / 35、G3 28 / 28 / 39、G4 28 / 27 / 29、G5 35 / 28 / 29 ms。没有任何变体比 G0 多 20 ms，`gaps_over_50ms` 全程 0–2 次。

结论：

1. `System.GC.ConserveMemory=5` 是主力（结束态 −58 MB，启动基线 −23 MB），保留。
2. `ConcurrentGarbageCollection=false` 也有效（−30 MB），而且是唯一把启动时 GC 次数从 6/6/6 拉到 18/18/18 的一项——它把回收提前做掉，代价是启动多花一点 CPU；启动基线压到 83 MB 的很大一部分来自它。保留。
3. `TieredPGO=false` **量不到效果**：单独开 185.4 落在 G0 自己 11 MB 的波动内，从全开组里拿掉只差 1.7 MB（G5 vs G4），也落在该组 2.5 MB 的轮间波动内。PGO 影响的是代码堆与 JIT 工作量，不是常驻足迹，量不到符合预期——已由 `87604b6` 移除。
4. 保留的那两项都没有让 `% Time in GC` 涨超过 2 个百分点、也没让 UI 最大停顿涨超过 20 ms，所以**没有「省了内存但付出可量测代价」需要用户裁决**。
5. `GC Heap Size` 六变体相同，说明省下的不是托管堆，而是 GC 自己的账本、卡表与保留的段。
6. 绝对值不能和 §8 的表直接比：那一轮跑的是 `standard`（含 30 次开合），这一轮是 `settle`，而且都带着 round-3 新增的心跳与句柄普查。同表内比较才成立。

`ConserveMemory` 取 3 / 7 / 9 的对照**未量到**（每档 3 轮 × 6.5 分钟，按使用者「非必要测试不做」的指示跳过）。5 是当前值，要调的话照上表补测即可。

## 11. 长跑：残留到底在哪（2026-11-27，`long` 剧本）

`long` 剧本原计划 300 次开合、每 50 次一个采样点；按使用者指示中途停止，实际拿到 6 个点（50–200 次），全部在同一轮 CSV 里：

| 时点 | 私人工作集 | Private Bytes | 托管堆 | 句柄 | GDI | 顶层窗口 | 线程 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 稳定2分钟 | 135.3 MB | 211.9 MB | 12.0 MB | 1432 | 16 | 12 | 105 |
| 详情1次 | 168.8 | 258.5 | 19.6 | 2023 | 79 | 13 | 144 |
| 开合50次 | 206.2 | 310.3 | 17.9 | 3564 | 901 | 15 | 144 |
| 开合100次 | 235.6 | 352.3 | 32.2 | 5092 | 1749 | 15 | 143 |
| 开合150次 | 253.7 | 380.8 | 27.9 | 6586 | 2561 | 15 | 142 |
| 开合200次 | 265.9 | 398.5 | 25.4 | 8169 | 3413 | 15 | 141 |

最小二乘斜率（50→200 次，共 150 次开合）：私人工作集 **403.4 KB/次**、Private Bytes **600.1 KB/次**、托管堆 **37.9 KB/次**、句柄 **+30.6/次**、GDI **+16.7/次**、顶层窗口 **0/次**、线程 **0/次**、USER 对象 0/次。增长是**直线**（没有趋于平台）。

句柄类型普查（外部工具，约 190 次开合时，pid 12628，总句柄 7411）：`Section` 2289、`DxgkCompositionObject` 1926、`Event` 1307、`Composition` 356、`WaitCompletionPacket` 262、`Semaphore` 184、`Thread` 167、`File` 141、`Timer` 134、`Key` 128、`Mutant` 77。

判读：

- 每次多出来的 600 KB 里，托管堆只占 38 KB；**顶层窗口数与线程数完全不动**，所以不是窗泄漏、也不是线程泄漏。
- 句柄全是 DirectComposition / DXGI 的合成对象及其 backing `Section`，外加 `Event`/`Semaphore` 这类等待原语 ⇒ **WinUI 3 / Windows App SDK 的合成资源没有随窗销毁而释放**。这是原生（DComp/DXGI）残留，没有可以「修」的托管引用可断。
- 因此本轮**没有托管修复项**。上游 issue 编号未查证，这里不写（只记现象与数据）。`c6ce1cf` 之后每次开合从 2.4–3.5 MB 降到约 0.6 MB（§8），剩下的 0.6 MB 就是上面这些合成对象。

未量到，并说明原因：

- `dotnet-gcdump` 三次对照（0/150/300 次）——300 次那一轮按使用者指示取消；采集跑过，报告没做。
- 弱引用的「强制两次 GC 后存活」行——只在 `long` 剧本的结束步出现（`GC后` 行），200 次被 terminate 时还没走到；中途的 `alive_objects` 含「只是还没回收」的对象，不能当泄漏证据。

## 12. 主题三态与运行中切换（2026-11-27）

个人化设定（HKCU `Software\Microsoft\Windows\CurrentVersion\Themes\Personalize`）：开测前 `AppsUseLightTheme=0`、`SystemUsesLightTheme=0`、`EnableTransparency=1`；备份写在 `artifacts/personalization-backup.json`（**不提交**），还原用新增的 `tools/restore-personalization.ps1 -Backup <路径>`（写回三个值 + 广播 `WM_SETTINGCHANGE` 的 `ImmersiveColorSet` + 回读核对，不一致则 exit 1）。每一轮结束后脚本回读三项都是 `ok`。

方法与 §64 完全相同（`SetWindowPos` 把原生设置窗移到浮窗矩形 0,496 436×896；`CopyFromScreen` 而不是 `PrintWindow`；取 2 px 步长的众数）：

| 状态 | 浮窗主色 | 原生设置窗主色（同一秒、同一矩形） | 差 |
| --- | --- | --- | --- |
| 深色（默认） | `42,44,46`（28.5 %） | `41,43,47`（13.8 %） | **+1/+1/−1** |
| 浅色 | `251,251,253`（84.9 %） | `249,250,251`（73.8 %） | **+2/+1/+2** |
| 透明效果关闭 | `44,44,44`（86.8 %，全域均匀） | `27,27,28`（设置窗自身更暗） | — |

浅色 5 轮全部一致；深色 6 轮（含一次隐藏控制台的截图）全部与 §64 的深色值逐字节相同。浅色差 +2/+1/+2，在 ±3 级门限内。

接缝（内容区 vs 标题带，同为 2 px 取样、x 250–424）：深色标题带 `40.0,42.0,46.3` vs 内容区 `42.0,44.0,48.1`（标题带暗 1.5–2 级，因为标题带是裸材质、没有覆盖层）；浅色 `249.3,249.7,252.3` vs `251.0,251.0,253.0`（1.7 级）。内容区内部逐行差 ≤1 级，**没有断层**。

透明效果关闭：浮窗 `44,44,44` 全域均匀，正好是 WinUI 深色 `SolidBackgroundFillColorBase`，桌布不透色。日志显示 `MicaSurface：OnTargetConnected 成功 … Painted=True`——**透明效果关掉时 `MicaController.IsSupported()` 仍返回 true，是 DWM 把材质画成实色**；所以应用自己的「Painted=false → 换 SolidBackgroundFillColorBase 画刷」分支这次没有被走到（**未验证**，不能宣称那条路可用）。切回 `EnableTransparency=1` 后材质自动回来，不需要重启。

运行中切换（钉选状态下深 → 浅 → 深，每次切换后 +1 s 与 +3 s 各截一张，共 6 帧）：六帧众数**全部是** `42,44,46`，内容带 39.3–40.0 / 42.0–42.6 / 50.1–50.7 ⇒ **浮窗不跟随运行中的主题切换**。原因不在浮窗，而在整支进程：`FluentStyle.RefreshTheme()` 只在 `!_themeKnown` 时被调用（`src/UI/SystemUi/FluentStyle.cs:203`），全仓没有任何主题变更监听（没有 `WM_SETTINGCHANGE` / `ImmersiveColorSet` / `UserPreferenceChanged` 订阅；只有前景钩子的 `SetWinEventHook`）。主题只在启动时读一次注册表。这是**应用级**行为，改它等于改任务栏覆盖层，超出本轮范围，列为后续项（实现方式：监听 `WM_SETTINGCHANGE` 的 `ImmersiveColorSet`，刷新 `FluentStyle` 后对已开着的详情窗调 `ApplyTheme()`，材质侧靠 `ActualThemeChanged` 自动跟上）。
## 13. 基准代码要不要编进正式 exe（2026-11-27 的取舍）

现状：`src/Bench/*`（`MemoryBench`、`InstanceTracker`、`ProcessProbe`）与 `App` 里的四个 `Bench` 回调都编在正式 exe 里，靠 exe 旁的旗标文件启用（`memory-bench.flag` 开跑、`memory-trace.flag` 开日志快照、`memory-gcdump.flag` 开 gcdump、`memory-bench-scenario.txt` 选剧本）。

**风险面**：旗标在 exe 所在目录，普通用户对该目录有写权限（解压/便携安装），所以「误触」在理论上是可能的。实际失控需要同时满足三件事：写出 `memory-bench.flag`、在该目录启动 app、并且不手动关它——那之后 app 会自己跑 5 分钟剧本然后 `Shutdown()`，日志里从第一行就写明 `memory-bench：`。`InstanceTracker` 与 `ProcessProbe` 只有在旗标存在时才记录/采样；`ForceCollectAndReport` 只在 `long` 剧本的结束步调用。

**两种做法**：

| | 旗标（现状） | `#if FM_BENCH` 条件编译 |
| --- | --- | --- |
| 正式发布件里有无该代码 | 有（约 30 KB IL + 三个类型） | 无 |
| 误触风险 | 需要写文件到安装目录 | 0（代码不在） |
| 量测版本与发布版本是否同一个二进制 | 是（同一构建直接跑） | 否（必须另外建 `-c Release -p:DefineConstants=FM_BENCH`，量到的不是发布件） |
| 使用者回报问题时能否原地开量测 | 能（放一个空文件即可） | 不能 |
| 维护成本 | 每加字段只改一处 | 每处调用都要 `#if` 包夹，漏一处就是正式件里残留半套（`App` 那四个接口成员、`Logger.MemorySnapshot`、`DetailWindowUi`/`DetailWindowHost` 的构造与释放点） |

## 14. 闲置占用的两个可控项：ConserveMemory 的档位与预热的两半（2026-11-29）

这一节的用途：在**不改任何外观**的前提下把闲置占用往下压，能压多少、代价多少，都量出来。

量测条件：Release，旗标文件驱动，每个配置 3 轮；`settle` 剧本（启动 → 静置 120 s → 退出，全程不开浮窗）给「闲置」的数，`open-once` 剧本（静置 15 s → 开一次浮窗并关闭 → 等 1 min → 退出）给「第一次点开要多久」的数。ConserveMemory 的档位只改 exe 旁的 `FluentMonitor.runtimeconfig.json`，不重新编译；预热的两半各用一个旗标文件切换。

### 14.1 `System.GC.ConserveMemory` 5 / 7 / 9

| 值 | 结束 private WS（3 轮，MB） | 中位数 | 量测开始 private WS | 判定 |
| --- | --- | --- | --- | --- |
| 5（现状） | 136.6 / 136.8 / 134.4 | 136.6 | 82.0 | — |
| 7 | 136.5 / 136.1 / 137.3 | 136.5 | 82.8 | 无可量测效果（差 0.1 MB，轮间极差 2.4 MB） |
| 9 | 136.8 / 135.8 / 136.7 | 136.7 | 103.4 | 闲置无收益，启动多 20 MB（Private Bytes 163.1 → 143.4） |

结论：官方文档建议「从 5 到 7 之间起试」，这台机器上 5 已经落到底，再加档只买到启动时的额外 20 MB。**保持 5，不动 csproj。**

### 14.2 预热的两个半段

现有预热做两件事：`WinUi.EnsureStarted()`（WinUI 核心 + 控制项样式）和五个页面树的构建。把后半段拿掉，两半的价钱就分开了。

| 配置 | 静置 120 s 结束（3 轮，MB） | 中位数 | 详情浮窗首次构建（ms，3 轮） | 中位数 | 详情 1 次后 | 结束 |
| --- | --- | --- | --- | --- | --- | --- |
| 全量预热（旧行为） | 136.6 / 136.8 / 134.4 | 136.6 | 530.9 / 302.8 / 277.7 | 302.8 | 136.9 / 135.6 / 136.4 | 156.7 / 156.1 / 155.7 |
| 只暖核心 + 样式（新行为） | 132.0 / 131.8 / 133.4 | 131.8 | 325.4 / 322.3 / 332.0 | 325.4 | 135.1 / 134.5 / 136.8 | 157.4 / 157.8 / 156.9 |
| 完全不预热 | 125.0 / 125.3 / 125.3 | 125.3 | 367.3 / 341.1 / 354.0 | 354.0 | 174.6 / 136.6 / 136.4 | 152.5 / 153.4 / 147.1 |

读法：五个页面树的预热值 **4.8 MB 闲置内存**，换 **22.6 ms 的首次点开时间**；WinUI 核心与样式那半段值 **6.5 MB**，换 **29 ms**。

决定：**保留核心 + 样式的预热，去掉五个页面树的预热。** 理由是 `MeasureTallestPageDip` 在每次打开时都要把五个页面的树建一遍来量高度，所以这份工作无论预热与否都只做一次、都在首次点开里付；把它挪到启动只是提前付，代价是整程多背 4.8 MB。

注意：`open-once` 的「稳定 15 秒」那一点不可跨配置比较（全量 101.5、只暖核心 98.6、不预热 130.2）——全量与只暖核心都会在预热后调用 `SystemInfo.TrimMemory()`，不预热那条路径不会，所以差值里混着 trim 的时机，不是 30 MB 的真实差距。

`memory-no-prewarm-pages.flag` 已随这次改动删除；`memory-no-prewarm.flag` 保留，用于量「完全不初始化 WinUI」的地板（两进程方案要打的就是这个数）。


## 15. 詳情浮窗：留住一個隱藏視窗（Option A）的量測（2026-11-30）

背景：一個實際跑了 13 小時、開過 18 次浮窗的實例，比較同版本剛啟動的基準是多出 private 231 MB、handles +2319、threads +193，且放著不動也不再降。浮窗本身不是常駐的，所以做法是「關閉時不銷毀、藏起來、下次點擊復用同一個 WinUI 視窗」（`DetailWindowUi.Park()`，頁面樹清空、計時器停、材質由 host 的 `Hide()` 釋放）。

量測：**同一顆二進位**，只差 exe 旁一個旗標檔 `memory-no-park.flag`（`BenchSwitches.NoPark` 讓 `Park()` 走舊的銷毀路徑），所以兩組的差異只可能是那條路徑。劇本 `reuse6`：靜置 15 s → 開一次浮窗 → 再開合 6 輪（每輪開 3 s、關 3 s，**關閉後**取樣）→ 再閒置 45 s → 退出。Release，每組 3 輪。

| 路徑 | 開合1 | 開合2 | 開合3 | 開合4 | 開合5 | 開合6 | 結束 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 留住（新） | 155.2 / 155.4 / 154.8 | 158.2 / 157.5 / 157.2 | 161.1 / 160.7 / 160.3 | 160.5 / 160.3 / 159.3 | 161.7 / 161.8 / 159.8 | 162.2 / 161.9 / 160.5 | 168.0 / 169.5 / 168.8 |
| 銷毀（舊） | 155.6 / 155.0 / 155.0 | 155.2 / 156.7 / 158.3 | 158.4 / 158.5 / 159.2 | 159.7 / 160.1 / 159.3 | 162.0 / 161.7 / 159.9 | 162.8 / 162.3 / 162.3 | 165.5 / 165.1 / 164.4 |

（private WS，MB；開一次之前的靜置點兩組都是 97.6–98.2。）

| 路徑 | handles 開合1 → 開合6 | GDI 物件 | threads | 每次開窗殘留的物件 |
| --- | --- | --- | --- | --- |
| 留住（新） | 2059 → 2041（−18） | 79 → 77（不動） | 151 → 142 | 0（created 10 / released 10） |
| 銷毀（舊） | 2045 → 2268（**+223**，約 +45/次） | 79 → 183（**+104**，約 +21/次） | 147 → 143 | 1（created 22 / released 21） |

讀法：
1. **private WS 在兩條路徑上都只爬到第 3 輪就平了**（155 → 162 上下），結束態留住 168.8、銷毀 165.0 —— 留住反而多 3.8 MB。所以「每次開窗都漏 RAM」在 6 輪尺度**不成立**，RAM 的爬升不是視窗生死造成的，而是第一次開窗時頁面樹／WinUI content 的暖機（開窗前的 98 → 開完 162，兩組一樣）。
2. **無界增長的是 handle 與 GDI 物件**：銷毀路徑每開一次 +45 handle、+21 GDI 物件，6 輪就 +223／+104 且不回頭；留住路徑整段持平。GDI 上限是每個 process 10000，+21/次意味著約 480 次開窗後工作管理員就畫不出東西了。
3. 復用路徑的開窗成本（日誌）：首次 `详情浮窗首次构建 338 ms`，之後 `详情浮窗复用构建 41.9–48.6 ms`。

決定：**保留 Option A**。它換掉的正是唯一無界的那條曲線（handle／GDI／物件殘留），代價是閒置多 3.8 MB、RAM 完全打平。

仍未歸因：13 小時實機那筆 +151 MB／+2319 handles。以 18 次開窗回推是 +128 handle/次，方向與銷毀路徑一致但幅度大 3 倍，所以實機的成長除了開窗還有別的路徑（那晚有 3 次覆蓋層重建與一次 8.6 h 睡眠）。要歸因得在實機掛 `memory-trace.flag` 長跑，目前沒做。

**建议：保留旗标写法，不引入 `FM_BENCH`。** 理由：(1) 这套量测的价值就在「和发布件同一个二进制」，条件编译会破坏这一点，量到的就不算数；(2) 误触要写文件到安装目录，而写进去之后的表现是可观测且无害的（自己退出，日志说明白），不是静默降级；(3) 真正需要防的是「自动跑完就把进程关掉」——那一点已经用**只跑一轮、跑完 `Shutdown`、并在日志开头写明**控制住了。若将来要彻底消掉这份代码，正确做法不是 `#if`，而是把它拆成独立的 `FluentMonitor.Bench` 组件在发布流程里排除，`tools/pack.ps1` 已经能区分发布目录。