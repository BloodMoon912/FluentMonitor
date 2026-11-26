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
memory_only_assemblies,native_modules,native_module_bytes,native_top5
```

`memory_only_assemblies` 是整份调查的关键列：它统计 `Assembly.Location` 为空的组件，也就是 Costura 用 `Assembly.Load(byte[])` 载进来的那些。**只有它和 `private_bytes` 同步上涨，才能说「内嵌组件确实是私有内存」**——否则别在报告里把它当结论。

一键跑多轮（Release；脚本自己提权一次，然后逐轮启动 app、收集 CSV、清旗标）：

```powershell
pwsh -File tools/memory-bench.ps1 -Count 5 -Label B3
```

产物在 `artifacts/memory-bench/`：`B3-run1.csv`…、`B3-summary.txt`（每轮耗时 / 行数 / 是否失败）、每轮的当天日志 `B3-run1.log`（每轮的 `Show→PaintedChanged` 毫秒数只在日志里）。

脚本刻意做的几件事：发现已有 `FluentMonitor` 在跑就**报错退出**（它不会杀不是自己启动的进程）；启动前删掉残留的 `shutdown.sentinel`（否则 app 一起来就退出）；旗标只在一轮的存在期间存在；每轮之间等 5 s，避免两个进程抢同一个日志文件。

还有两条会让量测失真的坑，脚本已经处理：

- **首次启动引导**。exe 旁没有 `settings.yaml` 时 app 视为新安装，会在启动时弹引导窗并**卡住约 2 分钟**，量测根本没开始。脚本在缺文件时先写一份只含 `startupGuideCompleted: true` 与 `elevationConsent: true` 的 `settings.yaml`（已有文件绝不覆盖），否则每轮白等两分钟。
- **被截断的运行**。完整一轮写 7 行快照（`量测开始`、`稳定2分钟`、`详情1次`、`详情30次`、`设置窗口打开`、`设置窗口关闭`、`结束`）。少于 6 行说明 app 中途死了或被杀了，脚本记 `FAILED` 并退出非零——**半轮的 CSV 不许和完整轮平均**，否则「泄漏」会被一次早死洗掉。

**版本对照**（每行 = 一个构建跑 `-Count N`，只比较**同一 `tag`** 跨构建的差）：

| 代号 | 组成 | 回答什么 |
| --- | --- | --- |
| B0 | `6f0d6a6`（量测代码）+ 基准驱动 | 现状：启动基线多大、单次开合成本、30 次是否线性 |
| B1 | B0 + `0288903` | 只改 GC 设定（非并发 GC、关 TieredPGO、`ConserveMemory=5`）能省多少、有没有变慢 |
| B2 | B1 + `465491a` | 图示快取 LRU 64 + 关闭时清 WinUI 图示，到底值多少 |
| B3 | B2 + `9af6c3f`（= main） | 隐藏时释放 Mica 控制器，常驻的那一个 DComp/Mica 表面值多少 |
| B4 | B3 + `c6ce1cf`（关闭即销毁 WinUI 窗） | 每次开窗都新建一扇窗、关时只 `Hide()`，一扇窗值多少 MB |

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
| 启动时的 `Prewarm()`（WinUI core + 控制项样式 + 五个页面树） | 私有内存，一次性 | 能，但换成首次打开的延迟 |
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

