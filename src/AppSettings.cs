using System;
using System.Collections.Generic;
using System.IO;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace FluentMonitor
{
    /// <summary>深浅色设置 (settings.yaml <c>theme</c>). null = 跟随系统.</summary>
    public enum AppThemeSetting { Light, Dark }

    /// <summary>磁盘/GPU headline 显示方式 (settings.yaml <c>diskDisplay</c> / <c>gpuDisplay</c>):
    /// what the overlay slot and the detail chart show — the mean / max across disks
    /// (adapters), or one specific one's. null = the metric's default (磁盘 Average, GPU Max).</summary>
    public enum MetricDisplayMode { Average, Max, Specific }

    /// <summary>GPU 任务栏显示内容 (settings.yaml <c>gpuTaskbarContent</c>): the taskbar GPU
    /// slot shows the utilization (the default), the temperature, or BOTH — "both" packs TWO
    /// stacked rows ("GPU 42%" + "GPU 65°C"), not one concatenated line. Values = the settings
    /// combo indices. null = Usage.</summary>
    public enum GpuTaskbarContent { Usage, Temperature, Both, Vram }

    /// <summary>CPU 任务栏显示内容 (settings.yaml <c>cpuTaskbarContent</c>): the taskbar CPU
    /// slot shows the utilization (the default) or the CPU temperature in its place. Kept to
    /// ONE row on purpose — a two-row CPU block would need its own packing slot in
    /// ComputeLayout; the detail popup carries the full picture either way. null = Usage.</summary>
    public enum CpuTaskbarContent { Usage, Temperature }

    /// <summary>GPU 温度单位 (settings.yaml <c>gpuTempUnit</c>): the display unit for GPU
    /// temperatures (taskbar row + detail popup) — the snapshot itself always carries Celsius;
    /// the conversion is display-side only. null = Celsius.</summary>
    public enum GpuTempUnit { Celsius, Fahrenheit }

    public sealed class TaskbarDisplaySelection
    {
        public string Id { get; set; }
        public string Name { get; set; }
    }

    /// <summary>
    /// 桌面音訊視覺化（音樂條）設定區塊（settings.yaml <c>audioVisualizer</c>）。
    /// 所有欄位皆為可空，null 代表預設值；僅寫入非預設設定。
    /// </summary>
    public sealed class AudioVisualizerSettings
    {
        public bool? Enabled { get; set; }
        public string MonitorId { get; set; }
        public int? HorizontalPosition { get; set; }
        public int? VerticalPosition { get; set; }

        public string AudioDeviceId { get; set; }
        public AudioVizFilterMode? FilterMode { get; set; }
        public List<string> FilterApps { get; set; }

        public AudioVizAgcMode? AgcMode { get; set; }
        public int? AgcTargetLevel { get; set; }
        public int? Sensitivity { get; set; }
        public AudioVizEqPreset? EqPreset { get; set; }

        public AudioVizShape? Shape { get; set; }
        public AudioVizOrientation? Orientation { get; set; }
        public AudioVizAnchor? VerticalAnchor { get; set; }
        public int? BarCount { get; set; }
        public int? BarWidth { get; set; }
        public int? BarGap { get; set; }
        public int? BarMaxSize { get; set; }
        public int? BarIdleSize { get; set; }
        public string BarCornerRadius { get; set; }

        public AudioVizColorMode? ColorMode { get; set; }
        public string Color { get; set; }
        public string GradientColor1 { get; set; }
        public string GradientColor2 { get; set; }
        public bool? GlowEnabled { get; set; }
        public int? GlowIntensity { get; set; }

        public bool? BackgroundEnabled { get; set; }
        public string BackgroundColor { get; set; }
        public int? BackgroundPadding { get; set; }
        public string BackgroundCornerRadius { get; set; }
        public int? BackgroundBlur { get; set; }
        public int? BackgroundBorderSize { get; set; }
        public string BackgroundBorderColor { get; set; }

        public int? TargetFps { get; set; }
        public bool? PauseOnFullscreen { get; set; }
        public bool? PauseWhenOccluded { get; set; }
        public AudioVizSilentBehavior? SilentBehavior { get; set; }
        public int? PauseWhenSilentSeconds { get; set; }
    }

    /// <summary>工作列時鐘單行文字樣式設定（settings.yaml <c>taskbarClock.topStyle</c> / <c>bottomStyle</c>）。</summary>
    public sealed class ClockTextStyleSettings
    {
        public bool? Hidden { get; set; }
        public string TextColor { get; set; }
        public string TextAlignment { get; set; }
        public int? FontSize { get; set; }
        public string FontFamily { get; set; }
        public string FontWeight { get; set; }
        public string FontStyle { get; set; }
        public string FontStretch { get; set; }
        public int? CharacterSpacing { get; set; }
        public int? LineHeight { get; set; }
    }

    /// <summary>工作列時鐘自訂設定區塊（settings.yaml <c>taskbarClock</c>）。null 代表停用且全預設。</summary>
    public sealed class TaskbarClockSettings
    {
        public bool? Enabled { get; set; }
        public bool? ShowSeconds { get; set; }
        public string TimeFormat { get; set; }
        public string DateFormat { get; set; }
        public string DateLocale { get; set; }
        public ClockWeekdayFormat? WeekdayFormat { get; set; }
        public string WeekdayFormatCustom { get; set; }
        public string TopLine { get; set; }
        public string BottomLine { get; set; }
        public string TooltipLine { get; set; }
        public ClockTooltipMode? TooltipLineMode { get; set; }
        public List<string> TimeZones { get; set; }
        public int? MaxWidth { get; set; }
        public int? TextSpacing { get; set; }
        public ClockTextStyleSettings TopStyle { get; set; }
        public ClockTextStyleSettings BottomStyle { get; set; }
    }

    /// <summary>工作列圖示分隔線設定區塊（settings.yaml <c>taskbarSeparators</c>）。null 代表停用且全預設。</summary>
    public sealed class TaskbarSeparatorSettings
    {
        public bool? Enabled { get; set; }
        public int? Width { get; set; }
        public int? IconRotation { get; set; }
        public int? IconBrightness { get; set; }
        public int? IconAlpha { get; set; }
        public string CustomIconPath { get; set; }
        public List<string> SeparatorIds { get; set; }
    }

    /// <summary>
    /// Persistent settings store — <c>settings.yaml</c> in the exe's own directory (the
    /// run directory; resolved from <see cref="AppDomain.BaseDirectory"/> because the
    /// working directory is not stable across the runas self-relaunch). The single store
    /// for ALL settings; each key is documented on its own property below. The 开机自启动
    /// toggle is deliberately NOT here — the scheduled task itself is the state
    /// (<see cref="StartupTask"/>).
    /// </summary>
    public sealed class AppSettings
    {
        /// <summary>
        /// Whether the user has allowed the app to always run elevated. null = never
        /// asked (first run) → the consent dialog shows. Only ever written as true;
        /// "不允许" is deliberately NOT persisted — the next launch asks again.
        /// </summary>
        public bool? ElevationConsent { get; set; }

        /// <summary>
        /// 首次启动引导状态。null = 旧版配置（不补弹）或尚未标记；false = 新安装已完成提权同意、
        /// 等待提升后的进程显示向导；true = 已完成或跳过。<see cref="IsNewInstall"/> 区分全新安装与旧配置。
        /// </summary>
        public bool? StartupGuideCompleted { get; set; }

        /// <summary>本次启动时 settings.yaml 不存在（或为空）；仅用于首次启动判定，不写入配置文件。</summary>
        [YamlIgnore]
        public bool IsNewInstall { get; private set; }

        /// <summary>
        /// Show the taskbar overlay on the LEFT side of the taskbar instead of right of
        /// it. null/true = left (the default); only an explicit false is right. Which spot
        /// "left" means per taskbar family — and Win11's fallback to the right side on a
        /// left-aligned taskbar (no room left of Start) — is the placement code's own
        /// contract: TaskbarWindow.CalcPosition / ClassicalReposition.
        /// </summary>
        public bool? OverlayOnLeft { get; set; }

        /// <summary>
        /// When <see cref="OverlayOnLeft"/>: where on the left the overlay sits — WIN11
        /// taskbar only (the classical taskbar has a single left-side spot, so the
        /// settings page hides this there). true = snap just left of the Start button
        /// (follows the centred icon group as it resizes); null/false = the taskbar's
        /// far-left corner (shifted right by a fixed reserve when the Widgets button is
        /// shown, to avoid overlapping it).
        /// </summary>
        public bool? OverlaySnapToStart { get; set; }

        /// <summary>
        /// 系統監控獨立停靠區域（settings.yaml <c>monitorZone</c>）：支援四區（含中央圖示群組右側
        /// <see cref="TaskbarAnchorZone.RightOfIcons"/>）。null = 由舊欄位 <see cref="OverlayOnLeft"/> /
        /// <see cref="OverlaySnapToStart"/> 向下相容推導。
        /// </summary>
        public TaskbarAnchorZone? MonitorZone { get; set; }

        /// <summary>
        /// 工作列監控圖示化精簡標籤（settings.yaml <c>iconLabels</c>）：true = 以 Fluent 小圖示取代
        /// CPU/RAM/GPU/磁碟/VRAM 文字標籤，縮減監控寬度約 30–35%，讓音樂與歌詞成為視覺中心；null/false = 文字標籤。
        /// </summary>
        public bool? IconLabels { get; set; }

        /// <summary>
        /// CPU 温度 (设置 → 采样项目 → CPU → 温度, yaml <c>cpuTemperatureEnabled</c>):
        /// null = on. Off forbids the on-demand sensor pack from ever loading. On does NOT
        /// cost anything at idle — the pack only opens when a consumer (the CPU detail
        /// window) refreshes its demand window, and it unloads again 2 minutes after the
        /// last refresh (see <see cref="CpuSensorPack"/>).
        /// </summary>
        public bool? CpuTemperatureEnabled { get; set; }

        /// <summary>
        /// CPU 任务栏显示内容 (settings.yaml <c>cpuTaskbarContent</c>): null = 使用率 (the
        /// default), <see cref="CpuTaskbarContent.Temperature"/> = the CPU slot shows the
        /// temperature instead. The value comes from the on-demand sensor pack, so this
        /// switch alone does not load it — the CPU detail popup's demand does.
        /// </summary>
        public CpuTaskbarContent? CpuTaskbarContent { get; set; }

        /// <summary>
        /// 界面语言 (settings.yaml <c>uiLanguage</c>): null = 简体中文 (the original strings),
        /// "zh-TW" = 繁體中文, "en" = English. Applied at startup and from the right-click
        /// menu; windows created afterwards come up translated (see <see cref="Loc"/>).
        /// </summary>
        public string UiLanguage { get; set; }

        /// <summary>
        /// 字體大小 (settings.yaml <c>uiFontScale</c>): 0.9 / 1.0 (null) / 1.15 / 1.3, applied to
        /// the WPF detail windows. The taskbar overlay is NOT scaled — its 44-DIP two-line block
        /// sits inside a ~48-DIP band, so it can only absorb ~4 % (see <see cref="Typography"/>).
        /// </summary>
        public double? UiFontScale { get; set; }

        /// <summary>
        /// 覆盖层自定義名稱 (settings.yaml <c>overlayLabels</c>): key = the built-in label
        /// ("内存", "磁盘", "GPU"…), value = what the taskbar draws instead. Null = none.
        /// Beats both the built-in label and the language catalogue; the value is drawn
        /// as-is, so a label longer than the cell will squeeze its value (the cell is 74 DIP).
        /// </summary>
        public Dictionary<string, string> OverlayLabels { get; set; }

        /// <summary>任务栏窗口同时显示的显示器。null = 跟随当前主显示器（旧配置默认）；
        /// 非空时保存完整选择，已断开项保留到重连；运行时无有效目标才临时回退主屏。</summary>
        public List<TaskbarDisplaySelection> TaskbarDisplays { get; set; }

        /// <summary>
        /// 紧凑模式 (设置 → 外观): tighten the item pitch of the taskbar overlay and the
        /// floating widget alike — narrower horizontal cells (65/78 vs 70/84 DIP, plus a
        /// smaller row inset), a tighter vertical grid row (18 vs 24 DIP) and two-line block
        /// (40 vs 44), and inside the multi-row strip blocks (GPU 两者 / 网络) natural-height
        /// lines clustered tight instead of span-derived bands. null = off (the default —
        /// only the enabled state is written). The floors of those values are text-fit
        /// measurements at 13px Segoe UI — see the compact constants block in TaskbarWindow.
        /// Pushed live via <see cref="TaskbarWindow.SetCompactLayout"/> (a layout change:
        /// the overlay resizes at once).
        /// </summary>
        public bool? CompactLayout { get; set; }

        /// <summary>
        /// 显示分割线（设置 → 外观）：任务栏窗口与悬浮窗口中各采样项目之间的分割线。
        /// null = 不显示（默认，仅开启时写入 true）。只影响绘制，不改变布局或点击区域，
        /// 通过 <see cref="TaskbarWindow.SetShowSeparators"/> 即时重绘。
        /// </summary>
        public bool? ShowSeparators { get; set; }

        /// <summary>
        /// 任务栏窗口与悬浮窗口的采样项目顺序（设置 → 外观 → 项目顺序）。值为点击槽位
        /// 0=CPU、1=内存、2=磁盘、3=GPU、4=网络；null = CPU/内存/磁盘/GPU/网络。
        /// 读取时会去除重复、非法项并补齐缺项，关闭采样的项目仍保留在顺序中。
        /// </summary>
        public List<int> ItemOrder { get; set; }

        /// <summary>
        /// 悬浮模式 (设置 → 外观): true = the overlay DETACHES from the taskbar (从任务栏脱离开来
        /// — the taskbar keeps no copy; mechanism + rules: gotchas §36) and lives on the desktop
        /// as a free-floating card widget; null = off (the default — only the enabled state is
        /// written). The window form is creation-time state, so App hands the flip to
        /// <see cref="TaskbarWindow.SetFloatingMode"/>, which rebuilds the window.
        /// </summary>
        public bool? FloatingMode { get; set; }

        /// <summary>
        /// 置顶显示 (设置 → 外观 → 悬浮模式), floating form only: null = on (the default —
        /// only the disabled state is written). On = the widget stays above every normal
        /// window (like the taskbar overlay it replaces); off = an ordinary z-order window
        /// that other windows cover. Applied live via
        /// <see cref="TaskbarWindow.SetFloatingTopmost"/>.
        /// </summary>
        public bool? FloatingTopmost { get; set; }

        /// <summary>允许悬浮窗超出屏幕边界（设置 → 外观 → 悬浮模式）。null = off；
        /// 开启后拖动和常规重定位不再拉回工作区，关闭时立即恢复约束。</summary>
        public bool? FloatingAllowOutOfBounds { get; set; }

        /// <summary>
        /// 透明度 (设置 → 外观 → 悬浮模式), floating form only: the BACKGROUND's opacity,
        /// 0.2–1.0 — the card's alpha IS this value (1.0 = a fully opaque card; the old
        /// see-through 0xCC tint look sits at 0.8) and the card's outline scales with it,
        /// while text, labels and interaction fills keep their fixed alphas
        /// (文字不要有透明度 — the numbers stay fully legible at every step). null = 1.0
        /// (the default — only a non-default value is written); out-of-range values are
        /// clamped by <see cref="TaskbarWindow.SetFloatingOpacity"/>. Applied live via
        /// <see cref="TaskbarWindow.SetFloatingOpacity"/>; the taskbar-embedded form ignores
        /// it (it must match the opaque taskbar surface).
        /// </summary>
        public double? FloatingOpacity { get; set; }

        /// <summary>
        /// 贴边隐藏 (设置 → 外观 → 悬浮模式), floating form only: null = off (the default —
        /// only the enabled state is written). On = a widget dropped at its monitor work
        /// area's 左/右/上 edge docks there and hides (behaviour + the slide/peek rules:
        /// gotchas §38). The dock itself is DERIVED from <see cref="FloatingX"/>/<
        /// <see cref="FloatingY"/> (a home at an edge reopens hidden) — nothing but this
        /// switch and the home are stored. Applied live via
        /// <see cref="TaskbarWindow.SetFloatingEdgeHide"/>; the taskbar-embedded form
        /// ignores it.
        /// </summary>
        public bool? FloatingEdgeHide { get; set; }

        /// <summary>
        /// 全屏时隐藏 (设置 → 外观 → 悬浮模式), floating form only: null = on (the default —
        /// only the disabled state is written). On = a fullscreen application in the
        /// foreground on the widget's own monitor hides the widget until the foreground
        /// stops being fullscreen (probe + rules: gotchas §39). Purely a switch — the
        /// fullscreen state is probed live on the tick, nothing derived is stored. Applied
        /// live via <see cref="TaskbarWindow.SetFloatingFullscreenHide"/>; the
        /// taskbar-embedded form ignores it.
        /// </summary>
        public bool? FloatingFullscreenHide { get; set; }

        /// <summary>
        /// The floating widget's home, as SCREEN coordinates in physical pixels. null = never
        /// dragged; negative coordinates are valid for left/top monitors and out-of-bounds homes.
        /// Written by App after a drag or when disabling out-of-bounds. Restores clamp only
        /// when <see cref="FloatingAllowOutOfBounds"/> is off.
        /// </summary>
        public int? FloatingX { get; set; }
        public int? FloatingY { get; set; }

        /// <summary>
        /// 全局快捷键 — 打开设置 (设置 → 通用 → 快捷键): a chord such as "Ctrl+Alt+Shift+S";
        /// null = <c>HotkeyDefinition.DefaultSettingsOpen</c>. Parsed strictly at startup
        /// (<see cref="UI.SystemUi.HotkeyDefinition.TryParse"/>): an unparsable value or a chord
        /// another program already owns is reported in the settings page and NOT replaced.
        /// </summary>
        public string HotkeySettingsOpen { get; set; }

        /// <summary>全局快捷键 — 切换悬浮模式: same contract as
        /// <see cref="HotkeySettingsOpen"/>; null = <c>HotkeyDefinition.DefaultToggleFloating</c>.</summary>
        public string HotkeyToggleFloating { get; set; }

        /// <summary>
        /// 深浅色外观: null = 跟随系统 (the iNKORE ThemeManager tracks the system theme
        /// live), Light/Dark = forced. Applied to <c>ThemeManager.Current.ApplicationTheme</c>
        /// at startup and on every settings-page change (App.ApplyThemeSetting).
        /// </summary>
        public AppThemeSetting? Theme { get; set; }

        /// <summary>
        /// Taskbar overlay sampling/refresh cadence in ms (500 / 1000 / 2000 from the
        /// settings combo). null = the 1000ms default. Read by App at startup and pushed
        /// to the taskbar thread's Win32 timer (<see cref="TaskbarWindow.SetSampleInterval"/>).
        /// </summary>
        public int? SampleIntervalMs { get; set; }

        /// <summary>
        /// Per-metric sampling switches (设置 → 采样, one toggle per metric). null = enabled
        /// (the default — only the disabled state is ever written). At least one metric stays
        /// enabled; a hand-edited all-off config falls back to CPU at runtime. A disabled
        /// metric's samplers are skipped entirely (<see cref="TaskbarWindow.SetMetricSamplingMask"/>
        /// → <see cref="SystemSampler.SetEnabledMask"/>), its
        /// overlay slot is hidden (the remaining slots reflow to fill the space) and its
        /// column press is suppressed. App converts these to/from the SystemSampler mask
        /// (bit order = the overlay hit slots).
        /// </summary>
        public bool? CpuSamplingEnabled { get; set; }
        public bool? RamSamplingEnabled { get; set; }
        public bool? DiskSamplingEnabled { get; set; }
        public bool? GpuSamplingEnabled { get; set; }
        public bool? NetSamplingEnabled { get; set; }

        /// <summary>
        /// 合并相同程序 (设置 → 采样项目): null = on (the default — same-exe-path rows in
        /// the five per-process detail lists merge into one, values summed, the member count
        /// shown as a "×N" tag chip next to the name; only the disabled state is ever
        /// written). Merging happens BEFORE the top-8 cut (<see cref="ProcessListMerger"/>;
        /// svchost.exe 不合并).
        /// Pushed live via <see cref="TaskbarWindow.SetMergeSamePathProcesses"/>.
        /// </summary>
        public bool? MergeSamePathProcesses { get; set; }

        /// <summary>
        /// 磁盘显示方式 (设置 → 采样项目 → 磁盘): what the headline disk utilization is —
        /// Average (null, the default — only non-default modes are written), Max (最高利用率
        /// across disks) or Specific (<see cref="DiskDisplayIndex"/>'s one disk; a missing
        /// specific disk falls back to the remaining disks' mean until it returns). Pushed
        /// live via <see cref="TaskbarWindow.SetDiskDisplay"/>.
        /// </summary>
        public MetricDisplayMode? DiskDisplay { get; set; }

        /// <summary>
        /// The PhysicalDrive index (N of \\.\PhysicalDriveN) shown when
        /// <see cref="DiskDisplay"/> is Specific. null/absent = disk 0. Kept when the mode
        /// switches back to Average/Max, so returning to Specific restores the last pick.
        /// </summary>
        public int? DiskDisplayIndex { get; set; }

        /// <summary>
        /// GPU 显示方式 (设置 → 采样项目 → GPU): what the headline GPU utilization is —
        /// Max (null, the default — Task Manager's sidebar rule), Average (所有 GPU 平均) or
        /// Specific (<see cref="GpuDisplayIndex"/>'s one adapter; a missing specific adapter
        /// falls back to the remaining adapters' max until it returns). Pushed live via
        /// <see cref="TaskbarWindow.SetGpuDisplay"/>.
        /// </summary>
        public MetricDisplayMode? GpuDisplay { get; set; }

        /// <summary>
        /// The "GPU N" tab number shown when <see cref="GpuDisplay"/> is Specific.
        /// null/absent = GPU 0. The numbering follows the adapter-set sort order, so it can
        /// shift when the set changes (same caveat as the disk PhysicalDrive index). Kept
        /// when the mode leaves Specific, like <see cref="DiskDisplayIndex"/>.
        /// </summary>
        public int? GpuDisplayIndex { get; set; }

        /// <summary>
        /// GPU 任务栏显示 (设置 → 采样项目 → GPU): what the taskbar GPU slot shows —
        /// utilization (null, the default), the temperature, or <see cref="GpuTaskbarContent.Both"/>
        /// (two stacked rows: the utilization row plus a temperature row). Orthogonal to
        /// <see cref="GpuSamplingEnabled"/> (采样 gates the data, this gates the row) and to
        /// <see cref="GpuDisplay"/> (显示方式 still picks WHICH adapters feed the utilization
        /// headline). Pushed live via <see cref="TaskbarWindow.SetGpuTempDisplay"/> and posts
        /// WM_APP_SET_METRICS because the row count (and so the layout width) changes with it.
        /// </summary>
        public GpuTaskbarContent? GpuTaskbarContent { get; set; }

        /// <summary>
        /// The "GPU N" number whose temperature the taskbar shows when
        /// <see cref="GpuTaskbarContent"/> is Temperature/Both. null = 最高温度 (the default —
        /// the hottest adapter, mirroring the utilization default 最高利用率); a specific adapter
        /// that isn't currently present falls back to the max until it returns (same fallback
        /// rule as the utilization's Specific mode). The numbering follows the adapter-set sort
        /// order and can shift when the set changes (same caveat as
        /// <see cref="GpuDisplayIndex"/>). Kept when the content switches back to 使用率.
        /// </summary>
        public int? GpuTempIndex { get; set; }

        /// <summary>
        /// GPU 温度单位 (设置 → 采样项目 → GPU): display unit for GPU temperatures — the
        /// taskbar row and the detail popup's per-adapter 温度 both follow it. null = 摄氏度
        /// (the default — only 华氏度 is ever written). Pure display-side conversion; the
        /// snapshot always carries Celsius.
        /// </summary>
        public GpuTempUnit? GpuTempUnit { get; set; }

        /// <summary>
        /// 网络适配器 (设置 → 采样项目 → 网络): the NetworkInterface.Id (GUID) of the adapter
        /// to sample, null = 自动 (the default — the sampler picks the Up, non-virtual
        /// adapter carrying the most traffic, re-selecting when it goes silent or vanishes).
        /// A pinned adapter that disappears or goes down falls back to 自动 and resumes
        /// when it returns. Pushed live via <see cref="TaskbarWindow.SetNetAdapter"/>.
        /// </summary>
        public string NetAdapterId { get; set; }

        /// <summary>
        /// Display name of <see cref="NetAdapterId"/> ("Description (Name)") — kept only so
        /// the settings picker can show a "…（未连接）" placeholder when the pinned adapter
        /// is absent; never used for matching (the Id is).
        /// </summary>
        public string NetAdapterName { get; set; }

        /// <summary>
        /// 公网 IP 查询 (设置 → 采样项目 → 网络): null = on (the default — the Network
        /// detail panel shows the public IPv4/IPv6, fetched from the what-is-my-ip
        /// endpoints in <see cref="NetInfoSampler"/>, plus the 公网延迟 ICMP ping to
        /// www.baidu.com); only the disabled state is ever written. Off stops BOTH the
        /// HTTP lookups and the latency probe — no traffic to the public internet at all
        /// (the LAN-only 本地延迟 gateway ping is unaffected). Pushed live via
        /// <see cref="TaskbarWindow.SetPublicIpLookup"/>.
        /// </summary>
        public bool? PublicIpEnabled { get; set; }

        /// <summary>
        /// Clash/Mihomo integration switch (设置 → 采样项目 → 网络 → Clash/Mihomo 卡片):
        /// null = on (the default — the core at <see cref="ClashApiAddress"/>, or the
        /// 127.0.0.1:9090 default when that's unset, is polled and its proxied per-process
        /// traffic joins the Network list as "Clash"-tagged rows); only the disabled
        /// state is ever written. Off idles the poller completely (zero network).
        /// Pushed live via <see cref="TaskbarWindow.SetClashApi"/>.
        /// </summary>
        public bool? ClashEnabled { get; set; }

        /// <summary>
        /// Clash/Mihomo external-controller address (设置 → 采样项目 → 网络 → Clash/Mihomo):
        /// "host:port" (an http:// prefix is tolerated), null/empty = the conventional
        /// <see cref="ClashSampler.DefaultAddress"/> (127.0.0.1:9090) — a stock core works
        /// with zero setup, and only a custom address is ever written here. Pushed live via
        /// <see cref="TaskbarWindow.SetClashApi"/>.
        /// </summary>
        public string ClashApiAddress { get; set; }

        /// <summary>
        /// API secret for <see cref="ClashApiAddress"/> (the controller's
        /// <c>Authorization: Bearer</c> token), null/empty = none. Stored in plain text
        /// here, like the core's own config file does — the endpoint is meant to be
        /// loopback-only.
        /// </summary>
        public string ClashApiSecret { get; set; }

        /// <summary>
        /// 启动时自动检查更新 (设置 → 常规, settings.yaml <c>autoCheckUpdates</c>):
        /// null = on (the default — only the disabled state is written). When on, a
        /// single one-shot GitHub Releases check runs ~15 s after startup and disposes
        /// its HttpClient immediately (zero resident overhead).
        /// </summary>
        public bool? AutoCheckUpdates { get; set; }

        /// <summary>舊版媒體擺放設定（僅保留作 settings.yaml 向下相容遷移）。</summary>
        public MediaPlacementMode? MediaPlacement { get; set; }

        /// <summary>是否啟用工作列媒體播放器（settings.yaml <c>mediaBarEnabled</c>）：null = 開啟。</summary>
        public bool? MediaBarEnabled { get; set; }

        /// <summary>工作列媒體播放器獨立停靠區域（settings.yaml <c>mediaZone</c>）：null = 工作列最左側（LeftEdge）。</summary>
        public TaskbarAnchorZone? MediaZone { get; set; }

        /// <summary>工作列同步歌詞獨立停靠區域（settings.yaml <c>lyricsZone</c>）：null = 工作列最左側（LeftEdge）。</summary>
        public TaskbarAnchorZone? LyricsZone { get; set; }

        /// <summary>媒體區播放按鈕顯示方式（settings.yaml <c>mediaControlsMode</c>）：null = 懸停顯示（OnHover）。</summary>
        public MediaControlsDisplayMode? MediaControlsMode { get; set; }

        /// <summary>媒體區固定寬度 DIP（settings.yaml <c>mediaBarWidth</c>）：null = 210（懸停）或 272（常駐），範圍 160..340。</summary>
        public int? MediaBarWidth { get; set; }

        /// <summary>媒體區歌名／歌手超寬水平捲動模式（settings.yaml <c>mediaTitleScrollMode</c>）：null = 無縫循環捲動（Loop）。</summary>
        public LyricsScrollMode? MediaTitleScrollMode { get; set; }

        /// <summary>是否啟用工作列智慧防碰撞（settings.yaml <c>taskbarAntiCollision</c>）：null = 開啟，空間不足時優先平滑收窄歌詞防壓置中圖示。</summary>
        public bool? TaskbarAntiCollision { get; set; }

        /// <summary>系統監控水平微調偏移 DIP（settings.yaml <c>monitorOffsetPx</c>）：-200..200。</summary>
        public int? MonitorOffsetPx { get; set; }

        /// <summary>媒體播放器水平微調偏移 DIP（settings.yaml <c>mediaOffsetPx</c>）：-200..200。</summary>
        public int? MediaOffsetPx { get; set; }

        /// <summary>同步歌詞水平微調偏移 DIP（settings.yaml <c>lyricsOffsetPx</c>）：-200..200。</summary>
        public int? LyricsOffsetPx { get; set; }

        /// <summary>工作列佈局結構版本（settings.yaml <c>layoutSchemaVersion</c>）：用於首次升級自動套用左右平衡推薦預設。</summary>
        public int? LayoutSchemaVersion { get; set; }

        /// <summary>是否顯示工作列即時歌詞（settings.yaml <c>mediaLyricsEnabled</c>）：null = 開啟。</summary>
        public bool? MediaLyricsEnabled { get; set; }

        /// <summary>歌詞槽位固定寬度 px（settings.yaml <c>mediaLyricsWidth</c>）：null = 240；鎖定寬度以根源消除工作列跳動。</summary>
        public int? MediaLyricsWidth { get; set; }

        /// <summary>歌詞超寬水平捲動模式（settings.yaml <c>mediaLyricsScrollMode</c>）：null = 無縫循環捲動（Loop）。</summary>
        public LyricsScrollMode? MediaLyricsScrollMode { get; set; }

        /// <summary>本機 FLAC/MP3 內嵌歌詞根目錄（settings.yaml <c>mediaLocalLyricsDir</c>）：MusicBee 連線時優先直接讀取檔案路徑，SMTC 時以此目錄後備。</summary>
        public string MediaLocalLyricsDir { get; set; }

        /// <summary>本機找不到歌詞時是否查詢 LRCLIB（settings.yaml <c>mediaLyricsOnline</c>）：null = 開啟。</summary>
        public bool? MediaLyricsOnline { get; set; }

        /// <summary>歌詞時間軸微調 ms（settings.yaml <c>mediaLyricsOffsetMs</c>）：正值提前、負值延後。</summary>
        public int? MediaLyricsOffsetMs { get; set; }

        /// <summary>同區工作列區塊由左至右順序（settings.yaml <c>mediaLayoutOrder</c>）：由 "monitor"、"media"、"lyrics" 組成，null = ["media", "lyrics", "monitor"]。</summary>
        public List<string> MediaLayoutOrder { get; set; }

        /// <summary>工作列是否以雙行精湊呈現雙語翻譯歌詞（settings.yaml <c>mediaLyricsBilingual</c>）：null = 開啟。</summary>
        public bool? MediaLyricsBilingual { get; set; }

        /// <summary>桌面音訊視覺化（音樂條）設定（settings.yaml <c>audioVisualizer</c>）：null = 停用且全預設。</summary>
        public AudioVisualizerSettings AudioVisualizer { get; set; }

        /// <summary>工作列時鐘自訂設定（settings.yaml <c>taskbarClock</c>）：null = 停用且全預設。</summary>
        public TaskbarClockSettings TaskbarClock { get; set; }

        /// <summary>工作列圖示分隔線設定（settings.yaml <c>taskbarSeparators</c>）：null = 停用且全預設。</summary>
        public TaskbarSeparatorSettings TaskbarSeparators { get; set; }

        public static string FilePath { get; } =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.yaml");

        public static AppSettings Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new AppSettings { IsNewInstall = true };
                var deserializer = new DeserializerBuilder()
                    .WithNamingConvention(CamelCaseNamingConvention.Instance)
                    .IgnoreUnmatchedProperties()   // tolerate keys from newer builds
                    .Build();
                return deserializer.Deserialize<AppSettings>(File.ReadAllText(FilePath))
                       ?? new AppSettings { IsNewInstall = true };  // header-only / empty file
            }
            catch (Exception ex)
            {
                // Never lose a hand-edited or corrupt file silently — keep a copy as .bad.
                // COPY, overwriting: net48's File.Move refuses an existing target, so after
                // one corruption every later preservation silently failed and the next Save
                // destroyed the file it was meant to keep. Logger (not Debug) because a
                // Release build has no Debug listener — "所有设置都重置了" must not arrive
                // with an empty log (§4/§5). Logger never throws.
                try { File.Copy(FilePath, FilePath + ".bad", true); } catch { /* best effort */ }
                Logger.Warn("settings.yaml 不可读，改用默认值（原文件已另存为 .bad）", ex);
                return new AppSettings();
            }
        }

        public void Save()
        {
            var serializer = new SerializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
                .Build();
            // Atomic swap. The old Delete-then-Move left a window in which settings.yaml did
            // not exist at all: a kill there (or a failing Move — AV holding the file) lost
            // every setting for good, while the complete .tmp sat there unread. File.Replace
            // does the exchange in one step, so the live file is always readable.
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, serializer.Serialize(this));
            if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
            else File.Move(tmp, FilePath);
        }
    }
}
