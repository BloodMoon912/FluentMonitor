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
内存快照 [预热完成] 私人工作集=182.4MB、工作集=241.9MB、Private Bytes=198.7MB、托管堆(GetTotalMemory)=21.3MB、托管已提交=24.8MB、各代(SizeAfter)=Gen0 0.4MB/Gen1 2.1MB/Gen2 12.6MB/LOH 1.8MB/POH 0.2MB、GC 次数(0/1/2)=37/5/2、已载入组件=214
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

触发点（只有这 5 个，都在 UI 事件上）：

| 时机 | 记录者 |
| --- | --- |
| 预热完成（`Prewarm()` 之后） | `src/App.xaml.cs`（`Logger.MemorySnapshot("预热完成")`） |
| 启动完成（`OnStartup` 末尾） | `src/App.xaml.cs` |
| 详情浮窗打开 / 关闭 | `src/UI/SystemUi/DetailWindowUi.cs`（关闭时每次记，打开时只在**真正从关到开**时记） |
| 设置窗口打开 / 关闭 | `src/App.xaml.cs` |

## 3. 三件工具，各管一段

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
| `DetailWindowHost` 常驻的 XAML 树与 Mica 控制器 | 私有内存，一次性 + 每次重建 | 部分能（隐藏时释放材质控制器），全部释放要关窗 |
| 图标缓存（`DetailInteractions.s_winUiIcons`、`ProcessIconCache._byPath`） | 托管 + 原生位图，**无上限**，随打开过的 exe 数增长 | 能，加 LRU 上限 |
| `HistoryStore` 环形缓冲（24×60 笔） | 托管，固定 | 不是大户 |

## 6. 别做的事

`docs/gotchas.md` §20：`TrimMemory` 只做 GC，**不许**恢复 `SetProcessWorkingSetSize(-1,-1)` 强行修剪工作集——那只是把页换出去，下次访问再换回来，量出来的数字好看、实际更慢；也不许 burst / `WaitForPendingFinalizers`。真要「闲置后修剪工作集」，只能是独立、默认关闭的选项，且闲置 ≥ 60 秒、所有窗口都隐藏才执行（阶段 3 讨论，尚未实现）。

## 7. 现在还没实测

这份文件与快照代码是照着设计写的，**没有在任何一台 Windows 上跑过量测**。第一次使用时请按上面四行填表，并把结果贴到对应的 issue；数字出来后，阶段 2 的三项改动的真实收益才有依据。
