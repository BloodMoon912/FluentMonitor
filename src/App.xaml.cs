using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FluentMonitor.UI.SystemUi;
using Microsoft.Win32;

namespace FluentMonitor
{
    /// <summary>
    /// Application entry point. There is intentionally no main window — this is a
    /// taskbar widget whose only persistent UI is the overlay (rendered on its own
    /// dedicated STA background thread). <see cref="ShutdownMode"/> is
    /// <c>OnExplicitShutdown</c>, so the process stays alive with no open WPF window;
    /// exit is via the overlay's right-click menu. Clicks on the overlay are marshaled
    /// here onto the UI thread to show the on-demand <see cref="UI.SystemUi.DetailWindowUi"/>.
    /// </summary>
    public partial class App : Application, Bench.IMemoryBenchHost
    {
        private readonly SamplingController _sampling = new SamplingController();
        private TaskbarOverlayManager _taskbars;
        private MediaController _media;
        private MediaTaskbarWindow _mediaBar;
        private AudioVisualizerController _audioViz;
        private TaskbarSpacerClient _taskbarSpacer;
        private TaskbarClockController _taskbarClock;
        private TaskbarSeparatorController _taskbarSeparators;
        private UI.SystemUi.MediaFlyoutHost _mediaFlyout;
        // 顯示器變更（拔副屏／DPI 變更）時重新檢查浮動卡片的位置是否還有意義（§7）。
        private EventHandler _displayChangedHandler;
        private UserPreferenceChangedEventHandler _userPrefChangedHandler;
        private bool _winUiTouched;
        // The transient (unpinned) flyout — at most one; torn down on every toggle.
        private UI.SystemUi.DetailWindowUi _detail;
        // Option A (2026-11-30): the flyout that was just closed, hidden instead of destroyed.
        // Destroying a WinUI 3 window does not give its native objects back — a real 13 h session
        // with 18 opens had leaked +151 MB, +2319 handles and +193 threads (~8.4 MB, 128 handles,
        // 11 threads per open). The spare keeps one shell warm; the next click reuses it, so the
        // cost is paid once per process instead of once per open.
        private UI.SystemUi.DetailWindowUi _spare;
        // Pinned windows — one per column at most; survive focus loss and coexist with
        // the transient flyout. All open windows get every snapshot push (one per tick).
        private readonly List<UI.SystemUi.DetailWindowUi> _pinned = new List<UI.SystemUi.DetailWindowUi>();

        private const string SingleInstanceMutexName = @"Global\FluentMonitor.exe__7f3a2c9e-4b1d-4e8a-9f2c-6a5b8c7d1e0a";
        private const string SecondInstanceEventName = SingleInstanceMutexName + ".AlreadyRunning";

        // Both handles live for the whole process. The event is created BEFORE the mutex so
        // any process that can observe the mutex can also signal this instance reliably.
        private Mutex _singleInstanceMutex;
        private EventWaitHandle _secondInstanceEvent;
        private RegisteredWaitHandle _secondInstanceWait;
        private AlreadyRunningDialog _alreadyRunningDialog;
        private bool _alreadyRunningPending;

        // Set in OnExit so the overlay-recreate loop in StartTaskbar stops re-entering
        // TaskbarWindow.Start() — a shutdown must not spawn a fresh overlay.
        private volatile bool _stopping;

        // The loaded settings.yaml (run directory). Read once by the elevation gate at
        // startup; kept on the instance — the settings pages share this same store.
        private AppSettings _config;

        // ---- 恢复入口（浮動模式的最后一道保險）------------------------------------
        // 全域快捷鍵 + 命令行參數是「浮窗被藏起來、任务欄右鍵選單也一起消失」之后唯一还能用的
        // 入口。刻意走 Win32 RegisterHotKey，不共用島內 flyout 的失效模式——恢复入口不能依賴
        // 被恢复对象。见 docs/gotchas.md §57。
        private UI.SystemUi.HotkeyService _hotkeys;
        private const int HotkeyIdSettings = 1;
        private const int HotkeyIdToggleFloating = 2;

        // 第二个实例带命令时（--reset-floating / --show-settings / --quit）无法通过单实例事件
        // 传参（EventWaitHandle 不携带负载），所以命令写进 settings.yaml 旁边的这个文件，
        // 拿到事件的实例读完即删。为什么放这里：运行期本来就要写 settings.yaml。
        private const string CommandRequestName = "command.request";
        private static string CommandRequestPath =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, CommandRequestName);

        // Global crash hooks that don't need Application.Current — installed in the
        // static ctor so they exist before Main() runs (even an App.xaml BAML failure
        // inside InitializeComponent is caught). The file log is initialized before the
        // hooks so even those earliest crashes have somewhere to be written; the Dispatcher
        // hook needs Application.Current, so it is added at the top of OnStartup. Every
        // unhandled managed exception funnels into CrashReporter → log file + crash dialog.
        static App()
        {
            // Releases ship only the exe, not its .config. Opt in before WPF creates any
            // window so each one scales to its own monitor under the PerMonitorV2 manifest.
            AppContext.SetSwitch("Switch.System.Windows.DoNotScaleForDpiChanges", false);
            // Taskbar overlay uses DirectN WARP and popups/settings use WinUI 3; WPF only
            // renders occasional dialogs/history, so force software rendering to avoid loading
            // WPF's D3D9 pipeline (nvd3dumx.dll, ~42 MB). iNKORE's ShadowAssist.UseBitmapCache
            // is disabled lazily inside WpfThemeLoader.EnsureLoaded before any WPF window opens.
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            if (!UpdateApplier.IsApplyMode(Environment.GetCommandLineArgs()))
            {
                Logger.Init();
                CrashReporter.Install();
            }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            if (UpdateApplier.IsApplyMode(e.Args))
            {
                int exitCode = UpdateApplier.Run(e.Args);
                Environment.Exit(exitCode);
                return;
            }

            // UI-thread crash hook FIRST — before the elevation gate, so even the
            // ConsentDialog path is covered. One fault must never silently kill the
            // process: report it, and only exit when the user picks 退出 in the dialog.
            DispatcherUnhandledException += (s, e2) =>
            {
                e2.Handled = true;
                if (!CrashReporter.Report(Loc.T("dialog.crash.source.ui-thread"), e2.Exception, fatal: false, block: true))
                    Shutdown();
            };

            // 界面語言 / 字體大小 are resolved at the TOP of RunElevationGate, before _config is
            // even read here — do NOT touch _config in OnStartup: it is still null until the gate
            // loads it (that exact line was a startup NullReferenceException).

            // Elevation gate FIRST: the app is designed to always run elevated, and every
            // unelevated path inside it ends in Shutdown(). This MUST come before the
            // single-instance mutex — an unelevated "launcher" instance that is about to
            // exit must never hold the mutex, or the elevated relaunched child would take
            // itself for a second instance and exit before doing any work.
            if (!RunElevationGate()) return;

            // Both objects are GLOBAL and therefore reachable only after elevation. Creating
            // the auto-reset event first closes the startup race: once another process can see
            // the mutex, this event already exists and its Set() cannot be lost with the handle.
            _secondInstanceEvent = new EventWaitHandle(false, EventResetMode.AutoReset, SecondInstanceEventName);
            _singleInstanceMutex = new Mutex(
                initiallyOwned: false,
                name: SingleInstanceMutexName,
                createdNew: out bool createdNew);
            if (!createdNew)
            {
                string forwarded = CommandOf(e.Args);
                if (forwarded != null) WriteCommandRequest(forwarded);
                Logger.Info(forwarded == null
                    ? "全局互斥体已存在——通知正在运行的实例显示位置，本实例退出"
                    : $"全局互斥体已存在——把命令 {forwarded} 转发给正在运行的实例，本实例退出");
                try { _secondInstanceEvent.Set(); }
                catch (Exception ex) { Logger.Warn("通知正在运行的实例失败", ex); }
                Shutdown();
                return;
            }
            _secondInstanceWait = ThreadPool.RegisterWaitForSingleObject(
                _secondInstanceEvent, OnSecondInstanceSignaled, null, Timeout.Infinite, false);

            // With the mutex held, any shutdown.sentinel on disk targeted a PREVIOUS
            // instance (the build flow's touch is always consumed by the still-running
            // old instance before we can start) — a leftover must not self-exit us 2s in
            // (2026-09-29: a double-touched sentinel did exactly that, and the shutdown
            // then raced the queued prewarm into a crash dialog).
            TaskbarWindow.ClearStaleShutdownSentinel();

            // 命令行命令（紧急恢复）：本实例是唯一实例时才执行，而且必须在 StartTaskbar 之前
            // ——Start 读的就是 _config 里的浮动模式快照。
            string startupCommand = CommandOf(e.Args);
            if (startupCommand != null) Logger.Info($"命令行命令：{startupCommand}");
            if (startupCommand == "reset-floating")
            {
                ApplyResetFloating("命令行 --reset-floating");
            }
            else if (startupCommand == "quit")
            {
                Logger.Info("命令行命令 --quit——立刻退出");
                Shutdown();
                return;
            }

            base.OnStartup(e);

            Logger.Info($"启动 — 版本 {VersionInfo.Current}，OS {Environment.OSVersion}，Win11+={TaskbarWindow.IsWin11OrLater}");

            // 監聽系統主題變更（不依賴 iNKORE ThemeManager，讓啟動期保持不載入 WPF 主題庫）：
            // 僅在「跟隨系統」時同步懸浮卡片，若 WinUI 3 已啟動則一併重繪已開啟的詳情視窗。
            _userPrefChangedHandler = (s, e2) =>
            {
                if (e2.Category != UserPreferenceCategory.General) return;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_stopping || _config?.Theme != null) return;
                    OnEffectiveThemeChanged();
                }));
            };
            SystemEvents.UserPreferenceChanged += _userPrefChangedHandler;

            if (ShouldShowStartupGuide()) ShowStartupGuide();
            StartTaskbar();
            if (startupCommand == "show-settings")
            {
                Dispatcher.BeginInvoke(new Action(ShowSettings),
                    System.Windows.Threading.DispatcherPriority.Background);
            }
            if (_alreadyRunningPending)
            {
                Dispatcher.BeginInvoke(new Action(ShowAlreadyRunning),
                    System.Windows.Threading.DispatcherPriority.Background);
            }

            // 卡死看门狗 — see CheckOverlayHealth. A freeze that heals itself leaves NOTHING
            // in the log, because the stalled thread is the very thread that would write it.
            StartOverlayWatchdog();

            // WinUI 3 採按需初始化（第一次右鍵選單、點擊詳情浮窗或開啟設定時再啟動），
            // 避免啟動即常駐 WinUI 3 核心、合成器與驅動執行緒，壓低閒置記憶體佔用。
            Logger.Info("WinUI 3 採按需初始化（略過啟動預熱以降低常駐記憶體）");

            // The memory trace's baseline: everything startup built, before any user surface.
            Logger.MemorySnapshot("启动完成");

            // Debug-only: with memory-bench.flag next to the exe the app replays a fixed open/close
            // sequence, writes a CSV per stage and exits (tools/memory-bench.ps1 drives it). Without
            // the flag Enabled is a cached false and nothing below is ever constructed.
            if (Bench.MemoryBench.Enabled)
            {
                Bench.MemoryBench.Start(this);
            }
            else
            {
                UpdateApplier.ScheduleCleanupFromArgs(e.Args);
                _updater = new AppUpdater();
                _updater.StateChanged += OnUpdateStateChanged;
                if (_config.AutoCheckUpdates != false)
                {
                    _updater.ScheduleStartupCheck();
                }
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            Logger.Info("退出");
            _stopping = true;
            if (_displayChangedHandler != null)
            {
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= _displayChangedHandler;
                _displayChangedHandler = null;
            }
            if (_userPrefChangedHandler != null)
            {
                SystemEvents.UserPreferenceChanged -= _userPrefChangedHandler;
                _userPrefChangedHandler = null;
            }

            _secondInstanceWait?.Unregister(null);
            _secondInstanceWait = null;
            _secondInstanceEvent?.Dispose();
            _secondInstanceEvent = null;
            // Flush a pending 透明度 debounce first: the timer dies with the dispatcher, so
            // quitting within its 500ms window silently reverted the last slider step even
            // though the comment above the timer promises the value still lands.
            if (_configSaveDebounce?.IsEnabled == true)
            {
                _configSaveDebounce.Stop();
                TrySaveConfig();
            }
            // 監控歷史: flush completed minutes before the sampler dies (the periodic flush is
            // every 5 minutes, so a quick exit would otherwise lose the tail).
            _updater?.Dispose();
            _updater = null;
            try { _settings?.Dispose(); } catch (Exception ex) { Logger.Warn("退出时关闭设置窗口失败", ex); }
            _settings = null;
            try { _systemMenu?.Dispose(); } catch (Exception ex) { Logger.Warn("退出时释放右键菜单失败", ex); }
            _systemMenu = null;
            try { _audioViz?.Dispose(); } catch (Exception ex) { Logger.Warn("退出时关闭桌面音乐条失败", ex); }
            _audioViz = null;
            try { _mediaFlyout?.Dispose(); } catch (Exception ex) { Logger.Warn("退出时关闭媒体飞出卡片失败", ex); }
            _mediaFlyout = null;
            try { _mediaBar?.Dispose(); } catch (Exception ex) { Logger.Warn("退出时关闭媒体与歌词任务栏失败", ex); }
            _mediaBar = null;
            try { _media?.Dispose(); } catch (Exception ex) { Logger.Warn("退出时停止媒体控制器失败", ex); }
            _media = null;
            try { _taskbarClock?.Dispose(); } catch (Exception ex) { Logger.Warn("退出时还原任务栏时钟失败", ex); }
            _taskbarClock = null;
            try
            {
                if (_taskbarSeparators != null)
                {
                    _taskbarSeparators.ConfigChangedByAction -= OnTaskbarSeparatorsChangedFromController;
                    _taskbarSeparators.Dispose();
                }
            }
            catch (Exception ex) { Logger.Warn("退出时清理任务栏分隔线控制器失败", ex); }
            _taskbarSeparators = null;
            try { _taskbarSpacer?.Dispose(); } catch (Exception ex) { Logger.Warn("退出时还原任务栏让位失败", ex); }
            _taskbarSpacer = null;
            DisposeSpare();
            _sampling?.History?.FlushNow();
            // 先撤入口再撤任务栏：快捷鍵回调指向本实例的 Dispatcher，晚撤会打到死窗口。
            try { _hotkeys?.Dispose(); } catch (Exception ex) { Logger.Warn("全局快捷鍵退出清理失败", ex); }
            _hotkeys = null;
            _taskbars?.StopAll();
            TaskbarWindow.ReleaseNativeCallChannel();
            _sampling.Stop();
            // We never took ownership of the mutex (initiallyOwned=false), so there's
            // nothing to release — just drop the handle. Done explicitly so the lifetime
            // is unambiguous; process death would close it regardless.
            _singleInstanceMutex?.Dispose();
            Logger.ReleaseHandle();
            base.OnExit(e);
        }

        private void OnSecondInstanceSignaled(object state, bool timedOut)
        {
            if (timedOut || _stopping) return;
            // Read the request file on the pool thread (not the UI thread) so a slow disk read
            // can never stall the dispatcher, then hand the command over.
            string command = TakeCommandRequest();
            try { Dispatcher.BeginInvoke(new Action(() => RunForwardedCommand(command))); }
            catch (Exception ex)
            {
                if (!_stopping) Logger.Warn("二次启动通知未能投递到 UI 线程", ex);
            }
        }

        private void ShowAlreadyRunning()
        {
            if (_stopping) return;
            if (_alreadyRunningDialog != null)
            {
                _alreadyRunningDialog.Activate();
                return;
            }
            if (_taskbars == null)
            {
                _alreadyRunningPending = true;
                return;
            }
            _alreadyRunningPending = false;
            List<string> locations;
            try { locations = _taskbars.GetLocationDescriptions(); }
            catch (Exception ex)
            {
                Logger.Warn("读取已运行窗口位置失败", ex);
                locations = new List<string>();
            }
            // 兩段文案與換行都在目錄裡（yaml 的值本身帶 \n\n），所以這裡用 Loc.T 取得整句：
            // 以前字面寫死簡體，英文/繁中介面只會看到簡體，而且把 "\n" 當普通字元印出來。
            string message = locations.Count == 0
                ? Loc.T("dialog.already-running.rebuilding")
                : Loc.T("dialog.already-running.location-header") + "\n" + string.Join("\n", locations);
            Logger.Info("收到二次启动通知，显示已运行提示");
            WpfThemeLoader.EnsureLoaded(_config?.Theme);
            var dialog = new AlreadyRunningDialog(message);
            _alreadyRunningDialog = dialog;
            dialog.Closed += (s, e2) =>
            {
                if (ReferenceEquals(_alreadyRunningDialog, dialog)) _alreadyRunningDialog = null;
            };
            dialog.Show();
            dialog.Activate();
        }

        // ---------- Elevation gate (first-run consent + runas self-relaunch) ----------
        // The app is designed to ALWAYS run elevated (the SRUM per-process network API
        // returns nothing useful otherwise), but the manifest is asInvoker so the first
        // launch can ask for consent WITHOUT a UAC prompt. The consent ("是否允许") is
        // persisted to settings.yaml in the run directory; refusal is deliberately NOT
        // persisted — the next launch asks again. Every unelevated path ends in
        // Shutdown(): the process never runs degraded.
        private bool RunElevationGate()
        {
            _config = AppSettings.Load();
            MigrateTaskbarLayoutIfNeeded();
            // 界面語言 / 字體大小 / 自定義名稱 must be resolved BEFORE any window is built:
            // the consent dialog below and the startup guide come up long before StartTaskbar,
            // and they translate at construction (Loc.ApplyOnce). Setting these there instead
            // left both of them in Simplified no matter what uiLanguage said.
            Loc.Current = Loc.Parse(_config.UiLanguage ?? Loc.SystemCode());
            Loc.Overrides = _config.OverlayLabels;
            Typography.Apply(_config.UiFontScale ?? Typography.Normal);
            // Theme first, before ANY window exists (the ConsentDialog below included) —
            // re-applied to open windows live via the ActualApplicationThemeChanged hook.
            ApplyThemeSetting();

            if (IsElevated()) return true;

            if (_config.ElevationConsent == true)
            {
                // Consented before → every launch self-elevates. A UAC-cancel lands in
                // TryRelaunchElevated's catch; either way this launcher exits.
                Logger.Info("提权门：已持久化同意——runas 自我重启提升权限");
                TryRelaunchElevated();
                Shutdown();
                return false;
            }

            // First run (or previously refused — nothing was written then): ask.
            bool consented = false;
            WpfThemeLoader.EnsureLoaded(_config?.Theme);
            if (new ConsentDialog().ShowDialog() == true)
            {
                consented = true;
                Logger.Info("提权门：用户首次同意, 持久化后 runas 自我重启提升权限");
                _config.ElevationConsent = true;
                if (_config.IsNewInstall) _config.StartupGuideCompleted = false;
                TrySaveConfig();        // best effort — a read-only install dir degrades to "ask again"
                TryRelaunchElevated();
            }
            // Refused (不允许 / ✕ / Esc), or the UAC prompt was cancelled (reported by
            // TryRelaunchElevated's own catch): exit rather than run degraded —
            // "始终保持在管理员权限的状态下运行". Logged only on the refusal path: an
            // unconditional line here made a consented relaunch look refused in the log.
            if (!consented) Logger.Info("提权门：未提权（用户拒绝或对话框取消）");
            Shutdown();
            return false;
        }

        /// <summary>This process' arguments (minus the exe), quoted for ShellExecute.</summary>
        private static string ForwardedArguments()
        {
            string[] args = Environment.GetCommandLineArgs();
            if (args == null || args.Length < 2) return string.Empty;
            var parts = new List<string>(args.Length - 1);
            for (int i = 1; i < args.Length; i++)
            {
                string arg = args[i] ?? string.Empty;
                if (arg.Length == 0) continue;
                // ShellExecute parses the string itself, so an argument with a space must be quoted
                // and an embedded quote doubled — the same rules CommandLineToArgvW applies.
                parts.Add(arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0
                    ? arg
                    : "\"" + arg.Replace("\"", "\\\"") + "\"");
            }
            return string.Join(" ", parts);
        }

        private static bool IsElevated() =>
            new WindowsPrincipal(WindowsIdentity.GetCurrent())
                .IsInRole(WindowsBuiltInRole.Administrator);

        // Relaunch this exe elevated via the shell's "runas" verb. Process.Start blocks
        // while the UAC prompt is up and throws Win32Exception (ERROR_CANCELLED 1223)
        // when the user declines — swallowed here because the caller exits regardless.
        private static void TryRelaunchElevated()
        {
            try
            {
                var exe = Process.GetCurrentProcess().MainModule.FileName;
                // The relaunch MUST carry the command line: an unelevated launcher is the only way
                // `--reset-floating` / `--show-settings` / `--quit` reach the elevated instance, and
                // dropping the arguments here silently turned every one of them into a plain start
                // (2026-11-25: --show-settings opened nothing because this was an argument-less runas).
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = ForwardedArguments(),
                    Verb = "runas",
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(exe),
                });
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Logger.Info($"UAC 提示被取消（Win32 err={ex.NativeErrorCode}）——启动器退出");
            }
        }

        private void TrySaveConfig()
        {
            try { _config.Save(); }
            catch (Exception ex) { Logger.Warn("settings.yaml 保存失败（下次启动将再询问）", ex); }
        }

        // ---- 恢复入口：全域快捷鍵 + 命令行參數 ----------------------------------------
        // 為什麼要有：浮動模式的卡片被贴边/全屏藏起来之后，任务欄（連同它的右鍵選單）也可能
        // 一起不可用，程式就再没有任何操作入口。这两个入口刻意走 WPF ContextMenu 与 Win32
        // RegisterHotKey，不共用島內 flyout / WinUI 的失效模式。见 docs/gotchas.md §57。
        private void StartRecoverySurfaces()
        {
            try
            {
                _hotkeys = new UI.SystemUi.HotkeyService();
                _hotkeys.Pressed += OnHotkeyPressed;
                RegisterHotkeys();
            }
            catch (Exception ex)
            {
                Logger.Error("全局快捷鍵初始化失败——浮动模式将只能靠命令行恢复（--reset-floating）", ex);
                _hotkeys = null;
            }
        }

        /// <summary>
        /// 注册两个全局快捷鍵。配置里的和弦解析失败或注册被别的程序占用都不致命：解析失败退回
        /// 默认键，注册失败只记日志（并留一条在设置页提示的失败原因），入口的其它两条路仍在。
        /// </summary>
        private void RegisterHotkeys()
        {
            if (_hotkeys == null) return;

            var openSettings = UI.SystemUi.HotkeyDefinition.ParseOrFallback(
                _config.HotkeySettingsOpen, UI.SystemUi.HotkeyDefinition.DefaultSettingsOpen,
                out string openError);
            if (openError != null)
                Logger.Warn($"快捷鍵（开设置）配置无效：{openError}——改用默认 {openSettings.Format()}");
            // HotkeyService logs the success line itself (it owns the chord formatting and the
            // conflict text); the caller only amplifies a failure, which is the actionable half.
            if (!_hotkeys.Register(HotkeyIdSettings, Loc.T("settings.hotkeys.settings-open"),
                    openSettings, out string openFailure))
                Logger.Warn($"快捷鍵（开设置）不可用：{openFailure}");

            var toggleFloating = UI.SystemUi.HotkeyDefinition.ParseOrFallback(
                _config.HotkeyToggleFloating, UI.SystemUi.HotkeyDefinition.DefaultToggleFloating,
                out string toggleError);
            if (toggleError != null)
                Logger.Warn($"快捷鍵（切换浮动）配置无效：{toggleError}——改用默认 {toggleFloating.Format()}");
            if (!_hotkeys.Register(HotkeyIdToggleFloating, Loc.T("settings.hotkeys.toggle-floating"),
                    toggleFloating, out string toggleFailure))
                Logger.Warn($"快捷鍵（切换浮动）不可用：{toggleFailure}");
        }

        /// <summary>The chord as it will be shown/parsed: stored value when it parses, default otherwise.</summary>
        private static string HotkeyChordOf(string stored, string fallback)
        {
            return UI.SystemUi.HotkeyDefinition.ParseOrFallback(stored, fallback, out _).Format();
        }

        /// <summary>
        /// 设置页改快捷鍵。任一条解析失败就原样返回原因（页面显示），并且**不写配置、不注销现有注册**
        /// ——改坏一个输入框不该让一条本来能用的恢复入口消失。成功时返回 null。
        /// </summary>
        private string ApplyHotkeysFromSettings(string openText, string toggleText)
        {
            if (!UI.SystemUi.HotkeyDefinition.TryParse(openText, out var open, out string openError))
                return Loc.F("settings.hotkeys.field-error", Loc.T("settings.hotkeys.settings-open"),
                    UI.SystemUi.HotkeyDefinition.DescribeError(openError));
            if (!UI.SystemUi.HotkeyDefinition.TryParse(toggleText, out var toggle, out string toggleError))
                return Loc.F("settings.hotkeys.field-error", Loc.T("settings.hotkeys.toggle-floating"),
                    UI.SystemUi.HotkeyDefinition.DescribeError(toggleError));
            if (string.Equals(open.Format(), toggle.Format(), StringComparison.OrdinalIgnoreCase))
                return Loc.T("settings.hotkeys.err.duplicate");

            _config.HotkeySettingsOpen = open.Format();
            _config.HotkeyToggleFloating = toggle.Format();
            TrySaveConfig();
            // Register() unregisters its own id first, so the old chord is released before the new
            // one is claimed; a conflict therefore leaves that command without a hotkey, which the
            // status line reports (and the command line still works).
            RegisterHotkeys();
            Logger.Info("快捷鍵已更新：开设置 = " + open.Format() + "、切换浮动 = " + toggle.Format());
            return null;
        }

        /// <summary>Restores the built-in chords and registers them again.</summary>
        private void ResetHotkeys()
        {
            _config.HotkeySettingsOpen = null;
            _config.HotkeyToggleFloating = null;
            TrySaveConfig();
            RegisterHotkeys();
            Logger.Info("快捷鍵已恢复默认");
        }

        /// <summary>
        /// 页面用的状态行：注册失败优先（那才是要用户处理的事），全部正常时报告当前生效的和弦。
        /// </summary>
        private string HotkeyStatusText()
        {
            if (_hotkeys == null) return Loc.T("settings.hotkeys.err.no-service");
            var failures = _hotkeys.Failures;
            if (failures.Count > 0)
            {
                var lines = new System.Collections.Generic.List<string>();
                foreach (var pair in failures) lines.Add(pair.Value);
                return string.Join("\n", lines);
            }
            var registered = _hotkeys.Registered;
            registered.TryGetValue(HotkeyIdSettings, out string open);
            registered.TryGetValue(HotkeyIdToggleFloating, out string toggle);
            return Loc.F("settings.hotkeys.saved", open ?? "-", toggle ?? "-");
        }

        // WM_HOTKEY 回到 WPF 的窗口过程（HotkeyService 的隐藏窗口），这里只做派发。
        private void OnHotkeyPressed(int id)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_stopping) return;
                if (id == HotkeyIdSettings) ShowSettings();
                else if (id == HotkeyIdToggleFloating) ToggleFloatingMode();
            }));
        }

        private void ToggleFloatingMode()
        {
            bool on = _config.FloatingMode != true;
            // OnFloatingModeChanged 自己会 TrySaveConfig + SetFloatingMode + RefreshLive，
            // 快捷鍵不再重复一遍。
            OnFloatingModeChanged(on);
            Logger.Info($"快捷鍵切换浮动模式 → {(on ? "开" : "关")}");
        }

        /// <summary>
        /// 紧急恢复（--reset-floating）：清掉浮动模式与它的 home 坐标。坐标必须一起清——否则
        /// 「坐标落在已拔掉的副屏外」这种卡死会原样复现（见审查报告 P0-C 的边界表）。
        /// </summary>
        private void ApplyResetFloating(string source)
        {
            bool changed = _config.FloatingMode != null
                || _config.FloatingX != null
                || _config.FloatingY != null;
            _config.FloatingMode = null;
            _config.FloatingX = null;
            _config.FloatingY = null;
            if (changed) TrySaveConfig();
            try
            {
                CloseDetail();
                _taskbars?.SetFloatingMode(false, null, null);
                UI.SystemUi.SettingsUi.RefreshLive();
            }
            catch (Exception ex)
            {
                Logger.Warn("重置浮动模式时关闭浮窗失败", ex);
            }
            Logger.Info($"浮动模式已重置（{source}）：{(changed ? "已写回 settings.yaml 并切回任务栏模式" : "settings.yaml 本来就是任务栏模式")}");
        }

        private static void WriteCommandRequest(string command)
        {
            try { File.WriteAllText(CommandRequestPath, command); }
            catch (Exception ex) { Logger.Warn("写命令请求文件失败——第二个实例的命令可能丢失", ex); }
        }

        private static string TakeCommandRequest()
        {
            try
            {
                if (!File.Exists(CommandRequestPath)) return null;
                string text = File.ReadAllText(CommandRequestPath).Trim().ToLowerInvariant();
                File.Delete(CommandRequestPath);
                return text.Length == 0 ? null : text;
            }
            catch (Exception ex)
            {
                Logger.Warn("读命令请求文件失败", ex);
                return null;
            }
        }

        // 只认这三个命令；其它参数忽略（本程序没有别的命令行参数）。大小写不敏感。
        private static string CommandOf(string[] args)
        {
            if (args == null) return null;
            foreach (var raw in args)
            {
                switch ((raw ?? string.Empty).Trim().ToLowerInvariant())
                {
                    case "--reset-floating":
                    case "-reset-floating":
                        return "reset-floating";
                    case "--show-settings":
                    case "-show-settings":
                        return "show-settings";
                    case "--quit":
                    case "-quit":
                        return "quit";
                }
            }
            return null;
        }

        private void RunForwardedCommand(string command)
        {
            if (_stopping) return;
            switch (command)
            {
                case "reset-floating":
                    ApplyResetFloating("第二个实例 --reset-floating");
                    return;
                case "show-settings":
                    ShowSettings();
                    return;
                case "quit":
                    Logger.Info("收到退出命令（--quit）——退出");
                    Shutdown();
                    return;
                default:
                    ShowAlreadyRunning();
                    return;
            }
        }

        private bool ShouldShowStartupGuide() =>
            _config.StartupGuideCompleted == false ||
            (_config.StartupGuideCompleted == null && _config.IsNewInstall);

        private void ShowStartupGuide()
        {
            var displays = TaskbarDisplayCatalog.GetDisplays();
            WpfThemeLoader.EnsureLoaded(_config?.Theme);
            var guide = new StartupGuideWindow(SupportsSnapToStart(displays, _config.TaskbarDisplays));
            if (guide.ShowDialog() == true)
            {
                _config.FloatingMode = guide.UseFloatingMode ? true : (bool?)null;
                if (!guide.UseFloatingMode)
                {
                    _config.OverlayOnLeft = guide.OverlayOnLeft ? (bool?)null : false;
                    _config.OverlaySnapToStart = guide.OverlaySnapToStart ? true : (bool?)null;
                }
                string placement = guide.UseFloatingMode ? Loc.T("dialog.already-running.place.floating")
                    : guide.OverlaySnapToStart ? Loc.T("dialog.already-running.place.start")
                    : guide.OverlayOnLeft ? Loc.T("dialog.already-running.place.edge")
                    : Loc.T("dialog.already-running.place.tray");
                Logger.Info($"首次启动引导完成：{placement}");
            }
            else
            {
                Logger.Info("首次启动引导已跳过——使用默认显示方式");
            }
            _config.StartupGuideCompleted = true;
            TrySaveConfig();
        }

        private void StartTaskbar()
        {
            _taskbars = new TaskbarOverlayManager(_sampling);
            _taskbars.ToggleCallback = (source, column) =>
                Dispatcher.BeginInvoke(new Action(() => ToggleDetail(source, column)));
            _taskbars.RightClickRequested = (x, y) =>
                Dispatcher.BeginInvoke(new Action(() => ShowTaskbarMenu(x, y)));
            _taskbars.AnchorRemoved = OnAnchorRemoved;
            _taskbars.CatalogChanged = OnTaskbarCatalogChanged;
            _sampling.SnapshotChanged = snapshot =>
            {
                _taskbars.PublishSnapshot(snapshot);
                Dispatcher.BeginInvoke(new Action(RefreshDetails));
            };

            _taskbars.SetMonitorZone(EffectiveMonitorZone());
            // 界面语言 first: every window/menu built below is translated at construction.
            Loc.Current = Loc.Parse(_config.UiLanguage ?? Loc.SystemCode());
            Loc.Overrides = _config.OverlayLabels;   // 自定義名稱 wins over the catalogue
            Typography.Apply(_config.UiFontScale ?? Typography.Normal);
            _taskbars.SetOverlayLayoutScale((float)Typography.Scale);
            _taskbars.SetCompactLayout(_config.CompactLayout == true);
            _taskbars.SetIconLabels(_config.IconLabels == true);
            _taskbars.SetShowSeparators(_config.ShowSeparators == true);
            _taskbars.SetItemOrder(EffectiveItemOrder().ToArray());
            _taskbars.SetSampleInterval(_config.SampleIntervalMs ?? 1000);
            _taskbars.SetMetricSamplingMask(SamplingMaskOf(_config));
            _sampling.SetMergeByPath(_config.MergeSamePathProcesses != false);
            _sampling.SetDiskDisplay(DiskDisplayModeIndexOf(_config), _config.DiskDisplayIndex ?? 0);
            _sampling.SetGpuDisplay(GpuDisplayModeIndexOf(_config), _config.GpuDisplayIndex ?? 0);
            _taskbars.SetGpuTempDisplay(_config.GpuTaskbarContent ?? GpuTaskbarContent.Usage,
                _config.GpuTempIndex ?? -1, _config.GpuTempUnit == GpuTempUnit.Fahrenheit);
            _taskbars.SetCpuTaskbarContent(_config.CpuTaskbarContent ?? CpuTaskbarContent.Usage);
            _sampling.SetNetAdapter(_config.NetAdapterId);
            _sampling.SetClashApi(_config.ClashEnabled != false, _config.ClashApiAddress, _config.ClashApiSecret);
            _sampling.SetPublicIpLookup(_config.PublicIpEnabled != false);
            // CPU temperature pack: on by default, but it only LOADS when a consumer asks
            // (CpuSensorPack's demand TTL) — this switch just forbids that entirely.
            _sampling.SetCpuTemperatureEnabled(_config.CpuTemperatureEnabled != false);

            ClampFloatingOpacity();
            ValidateFloatingHome("启动");

            _taskbars.SetFloatingMode(_config.FloatingMode == true, _config.FloatingX, _config.FloatingY);
            _taskbars.SetFloatingTopmost(_config.FloatingTopmost != false);
            _taskbars.SetFloatingAllowOutOfBounds(_config.FloatingAllowOutOfBounds == true);
            _taskbars.SetFloatingOpacity(_config.FloatingOpacity ?? 1.0);
            _taskbars.SetFloatingEdgeHide(_config.FloatingEdgeHide == true);
            _taskbars.SetFloatingFullscreenHide(_config.FloatingFullscreenHide != false);
            _taskbars.SetFloatingDark(IsAppDark());
            _taskbars.FloatingPositionChanged = (x, y) => Dispatcher.BeginInvoke(new Action(() =>
            {
                _config.FloatingX = x;
                _config.FloatingY = y;
                TrySaveConfig();
            }));
            _taskbars.FloatingDragged = (dx, dy) =>
                Dispatcher.BeginInvoke(new Action<int, int>(FollowFloatingDrag), dx, dy);

            // Costura.Fody 5.7.0 的 ResolveAssembly 在 ReadExistingAssembly → ReadFromEmbeddedResources
            // → Assembly.Load(byte[]) 之間沒有同步鎖。在 .NET 8 下，若多條覆蓋層 STA（TaskbarWindow
            // 與 MediaTaskbarWindow，或多螢幕 N 條 TaskbarWindow）同時首次觸碰 DirectN，會各自呼叫
            // Assembly.Load(byte[]) 載入兩份獨立的 DirectN 實例，導致整個行程永久拋出
            // MissingFieldException / MissingMethodException（例如 D2D1_ROUNDED_RECT.rect、
            // DWriteFunctions.DWriteCreateFactory）。在啟動任何覆蓋層執行緒前先於單線程 UI 路徑
            // 解析一次 DirectN，確保所有 STA 共用同一份已載入的組件且零額外記憶體成本。
            PreloadDirectN();

            _sampling.Start();
            _taskbars.Start(_config.FloatingMode == true, _config.TaskbarDisplays);
            StartMediaServices();
            HookDisplayChanges();
            StartRecoverySurfaces();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void PreloadDirectN()
        {
            _ = typeof(DirectN.D2D1_ROUNDED_RECT).Assembly;
        }

        // ---------- 浮动模式可恢复性（審查報告 P0-C / §7）----------

        /// <summary>Below this the card is effectively invisible and cannot be dragged back.</summary>
        private const double MinFloatingOpacity = 0.35;

        private void ClampFloatingOpacity()
        {
            if (_config.FloatingOpacity is double opacity && opacity < MinFloatingOpacity)
            {
                Logger.Warn($"浮动模式透明度 {opacity:F2} 过低（低于 {MinFloatingOpacity:F2}），已抬回可操作范围");
                _config.FloatingOpacity = MinFloatingOpacity;
                TrySaveConfig();
            }
        }

        /// <summary>
        /// 浮動模式的 home 只有落在某台顯示器上才有效。副屏被拔掉之後，存下來的 (x,y) 會指向
        /// 不存在的座標；FloatingAllowOutOfBounds 又讓 clamp 不生效，結果是一個永遠看不到、只能
        /// 用 --reset-floating 救的視窗（審查報告 P0-C 的邊界表）。開機與顯示器變更時清掉它，
        /// 讓預設落點接手。
        /// </summary>
        private bool ValidateFloatingHome(string when)
        {
            if (_config.FloatingMode != true) return false;
            if (_config.FloatingX == null && _config.FloatingY == null) return false;

            var point = new WindowInterop.POINT
            {
                x = _config.FloatingX ?? 0,
                y = _config.FloatingY ?? 0,
            };
            if (WindowInterop.MonitorFromPoint(point, WindowInterop.MONITOR_DEFAULTTONULL) != IntPtr.Zero)
            {
                return false;
            }

            Logger.Warn($"浮动模式保存的坐标 ({point.x},{point.y}) 不在任何显示器上（{when}），"
                        + "已清除并回落到默认落点");
            _config.FloatingX = null;
            _config.FloatingY = null;
            TrySaveConfig();
            return true;
        }

        /// <summary>Displays appear/disappear while the app runs; re-check the floating home and,
        /// when it was lost, ask the taskbar layer to re-place the card at its default spot.</summary>
        private void HookDisplayChanges()
        {
            if (_displayChangedHandler != null) return;
            _displayChangedHandler = (s, e) => Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    if (_stopping) return;
                    if (_config.FloatingMode != true) return;
                    if (!ValidateFloatingHome("显示器变更")) return;
                    CloseDetail();
                    _taskbars.SetFloatingMode(true, null, null);
                }
                catch (Exception ex)
                {
                    Logger.Warn("显示器变更后重置浮动位置失败", ex);
                }
            }));
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += _displayChangedHandler;
        }

        private void RefreshDetails()
        {
            _detail?.Refresh();
            foreach (var w in _pinned) w.Refresh();
        }

        /// <summary>同步目前所有開啟／釘選的詳情欄位給 <see cref="SamplingController"/>，
        /// 讓無詳情窗開啟時完全停用進程遍歷、PDH GPU、SCM、ICMP Ping 與 Clash 輪詢。</summary>
        private void SyncActiveDetailMask()
        {
            int mask = 0;
            if (_detail != null && _detail.IsOpen && _detail.Column >= 0 && _detail.Column <= 4)
                mask |= (1 << _detail.Column);
            foreach (var w in _pinned)
            {
                if (w != null && w.Column >= 0 && w.Column <= 4)
                    mask |= (1 << w.Column);
            }
            _sampling.SetActiveDetailMask(mask);
        }

        private TaskbarWindow _lastLightDismissSource;
        private int _lastLightDismissColumn = -1;

        /// <summary>UI-thread handler for a taskbar column toggle.</summary>
        private void ToggleDetail(TaskbarWindow source, int column)
        {
            if (source == null || !_taskbars.Contains(source)) return;
            bool sameOpen = _detail != null && ReferenceEquals(_detail.Anchor, source) && _detail.Column == column;
            CloseDetail();
            _mediaFlyout?.Hide();
            if (column < 0 || sameOpen) return;

            // 同一個監控欄浮窗剛因這一下點擊的 mouse-down 觸發外部點擊收起：mouse-up 不應再重開
            if (_spare != null
                && ReferenceEquals(_lastLightDismissSource, source)
                && _lastLightDismissColumn == column
                && (_spare.IsClosing || _spare.WasRecentlyLightDismissed(350)))
            {
                _lastLightDismissColumn = -1;
                source.RequestDeselect(column);
                return;
            }

            var existing = _pinned.Find(w => w.Column == column);
            if (existing != null)
            {
                source.RequestDeselect(column);
                existing.Activate();
                var existingHwnd = existing.Hwnd;
                if (existingHwnd != IntPtr.Zero) WindowInterop.SetForegroundWindow(existingHwnd);
                return;
            }

            _winUiTouched = true;
            // Option A: reuse the parked window when there is one. Re-targeting is what
            // ShowColumn already does for a column switch, so nothing in the popup itself
            // changes except that its window was never destroyed.
            var spare = _spare;
            _spare = null;
            if (spare != null && !spare.IsDead && !spare.IsOpen)
            {
                spare.Retarget(source);
                _detail = spare;
                Logger.Info("详情浮窗：复用已隐藏的窗口（不再新建）");
            }
            else
            {
                try { spare?.Close(); } catch (Exception ex) { Logger.Warn("释放备用详情窗口失败", ex); }

                _detail = new UI.SystemUi.DetailWindowUi(source, _sampling, () => ShowSettings(0));
                _detail.PinStateChanged += OnDetailPinStateChanged;
                _detail.BoundsChanged += ScheduleDetailKeepOut;
                _detail.Hidden += OnDetailHidden;
                _detail.Closed += w =>
                {
                    if (ReferenceEquals(_detail, w)) _detail = null;
                    _pinned.Remove(w);
                    _taskbars.SetColumnClickEnabled(w.Column, true);
                    SyncActiveDetailMask();
                    ScheduleDetailKeepOut();
                    ScheduleIdleTrim();
                };
            }
            _detail.ShowColumn(column);
            SyncActiveDetailMask();
            ScheduleDetailKeepOut();
        }

        // ---------- 记忆体量测（debug 专用，memory-bench.flag 打开）----------
        // The three actions below deliberately re-enter the SAME code a user's click runs, so the
        // bench measures the real popup/settings cost instead of a parallel path that could drift.

        bool Bench.IMemoryBenchHost.BenchToggleDetail()
        {
            if (_detail != null)
            {
                // Close through the overlay toggle, which is what a click on the same column does.
                // If the anchor is gone (display removed) the toggle refuses, so fall back to the
                // teardown itself — otherwise the bench would open a second popup instead.
                var anchor = _detail.Anchor;
                if (anchor != null && _taskbars != null && _taskbars.Contains(anchor))
                {
                    ToggleDetail(anchor, -1);
                }
                else
                {
                    CloseDetail();
                }

                return _detail == null;
            }

            List<TaskbarWindow> windows = _taskbars?.GetWatchdogWindows();
            TaskbarWindow source = windows != null && windows.Count > 0 ? windows[0] : null;
            if (source == null)
            {
                Logger.WarnOnce("memory-bench-anchor", "memory-bench：没有可用的覆盖层窗口，跳过详情浮窗步骤");
                return false;
            }

            ToggleDetail(source, 0);
            return _detail != null;
        }

        void Bench.IMemoryBenchHost.BenchPinDetail(bool pinned)
        {
            // The same entry point the pin button in the popup's title band uses: the hold scenario
            // needs a pinned popup, because an unpinned one dismisses itself the moment another
            // window takes focus — exactly what the theme capture does.
            _detail?.SetPinned(pinned);
        }

        void Bench.IMemoryBenchHost.BenchShowSettings()
        {
            ShowSettings();
        }

        void Bench.IMemoryBenchHost.BenchCloseSettings()
        {
            // Same teardown the window's own close button runs: Dispose raises Closed, which clears
            // the field, schedules the idle trim and takes the 设置窗口关闭 snapshot.
            var settings = _settings;
            _settings = null;
            try { settings?.Dispose(); }
            catch (Exception ex) { Logger.Warn("memory-bench：关闭设置窗口失败", ex); }
        }

        void Bench.IMemoryBenchHost.BenchQuit()
        {
            Logger.Info("memory-bench：量测结束，退出");
            CloseDetail();
            Shutdown();
        }


        private void OnAnchorRemoved(TaskbarWindow source)
        {
            if (_detail?.Anchor == source) CloseDetail();
            foreach (var window in _pinned) window.DetachAnchor(source);
        }

        // A window that pins itself leaves the transient slot (so a new popup may open
        // alongside it); unpinning makes it the transient popup again. Unpinning can only
        // be clicked while that window has focus, which guarantees the transient slot is
        // empty by then (any focus shift closes a transient flyout). While a window is
        // pinned its overlay column is press-disabled (hover retained) — the pinned
        // window owns the column until it is unpinned or closed.
        private void OnDetailPinStateChanged(UI.SystemUi.DetailWindowUi w, bool pinned)
        {
            if (pinned)
            {
                if (ReferenceEquals(_detail, w)) _detail = null;
                if (!_pinned.Contains(w)) _pinned.Add(w);
                _taskbars.SetColumnClickEnabled(w.Column, false);
            }
            else
            {
                _pinned.Remove(w);
                _detail = w;
                _taskbars.SetColumnClickEnabled(w.Column, true);
            }
            // Pin/unpin moves the window (the band grows out of the top; unpin restores the
            // pre-pin spot) — a different keep-out for the floating widget either way.
            SyncActiveDetailMask();
            ScheduleDetailKeepOut();
        }

        // ---------- 悬浮模式: the detail windows travel with the widget ----------
        // The widget is being dragged, one step at a time (TaskbarWindow.FloatingDragged). Every
        // open detail window is anchored to it — the flyout beside its column, a pinned window
        // wherever the user put it — so they all move by the same delta and the group stays
        // together. (A pinned window survives the drag by definition; the transient flyout
        // survives it too whenever 置顶显示 is on, because the widget is WS_EX_NOACTIVATE and
        // therefore never takes focus away from it. With 置顶显示 off, the click that starts the
        // drag activates the widget and the flyout dismisses itself, as any focus loss does.)
        private void FollowFloatingDrag(int dx, int dy)
        {
            _detail?.FollowFloatingDrag(dx, dy);
            foreach (var w in _pinned) w.FollowFloatingDrag(dx, dy);
        }

        // ---------- 悬浮模式: keep the widget out from under a detail window ----------
        // The widget's home is where the user dragged it, but a detail window can end up
        // covering that spot: its placement is anchored to the widget's column and CLAMPED into
        // the monitor work area, so on a screen too short to hold the popup beside the widget
        // the popup lands on top of it (and pinning grows the window further up). Rather than
        // re-place the popup, the widget steps aside — TaskbarWindow.ComputeFloatTarget — and
        // goes back home once no open window covers it. App owns the window LISTS, so it
        // publishes them; the taskbar thread reads the rects itself (and re-derives every tick,
        // which is what makes a change that raised no WPF event still land).
        //
        // Deferred AND coalesced: toggling a column closes the old popup and opens the new one
        // inside one dispatcher pass, so a synchronous push on the close would send the widget
        // home for a few ms and dodge it right back out (a visible blink). Background priority
        // also puts the push after the layout/render pass, i.e. after the new window's
        // placement has actually reached its HWND.
        private bool _keepOutQueued;

        private void ScheduleDetailKeepOut()
        {
            if (_keepOutQueued) return;
            _keepOutQueued = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _keepOutQueued = false;
                var hwnds = new List<IntPtr>(_pinned.Count + 1);
                AddKeepOut(_detail, hwnds);
                foreach (var w in _pinned) AddKeepOut(w, hwnds);
                _taskbars.SetFloatingKeepOut(hwnds.ToArray());
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        private static void AddKeepOut(UI.SystemUi.DetailWindowUi w, List<IntPtr> into)
        {
            if (w == null) return;
            var hwnd = w.Hwnd;
            if (hwnd != IntPtr.Zero) into.Add(hwnd);
        }

        private void CloseDetail()
        {
            var d = _detail;
            _detail = null;
            if (d == null) return;

            // Option A: keep the window (hidden) for the next click — Park raises Hidden, and
            // OnDetailHidden does the bookkeeping. A pinned window never parks.
            if (d.CanPark)
            {
                d.Park();
                SyncActiveDetailMask();
                return;
            }

            d.Close();
            SyncActiveDetailMask();
        }

        // The flyout closed itself (click-outside, the popup's own Close, a toggle): park it as
        // the spare so the next click reuses the window instead of building a new one. Only one
        // spare is kept; a second closing window is destroyed as before.
        private void OnDetailHidden(UI.SystemUi.DetailWindowUi w)
        {
            if (w == null) return;
            if (w.IsClosing || w.WasRecentlyLightDismissed(350))
            {
                _lastLightDismissSource = w.Anchor;
                _lastLightDismissColumn = w.Column;
            }
            if (ReferenceEquals(_detail, w)) _detail = null;
            _pinned.Remove(w);

            if (_spare == null && !w.IsDead)
            {
                _spare = w;
            }
            else
            {
                try { w.Close(); } catch (Exception ex) { Logger.Warn("释放多余详情窗口失败", ex); }
            }

            SyncActiveDetailMask();
            ScheduleIdleTrim();
            ScheduleDetailKeepOut();
        }

        /// <summary>Drops the parked window for real (shutdown only): a process exit would free it
        /// anyway, this makes the teardown ordered and testable.</summary>
        private void DisposeSpare()
        {
            var spare = _spare;
            _spare = null;
            try { spare?.Close(); } catch (Exception ex) { Logger.Warn("退出时释放备用详情窗口失败", ex); }
        }

        // A detail window closing leaves its whole UI tree (BAML-built controls, charts,
        // acrylic resources) resident until a GC happens to run — which, for a process
        // that then sits idle, may be never. Collect once the LAST window is gone. The check
        // is deferred to Background priority: Closed fires synchronously mid-ToggleDetail
        // (old window closes, new one hasn't been created yet), so checking inline would
        // see a false "all closed" and run an unnecessary full GC before the replacement.
        // Deferred, the toggle's new window already exists and the collection is skipped.
        private void ScheduleIdleTrim()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_detail != null || _pinned.Count != 0 || _settings != null) return;
                SystemInfo.TrimMemory();
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        // ---------- 卡死看门狗 (the reported 「进程卡死了…又恢复了」) ----------
        // SamplingController and every overlay have independent heartbeats. The UI-thread
        // watchdog checks each one because a stalled thread cannot report itself; waiting
        // for a selected taskbar or deliberately stopping an instance is not a zombie.
        private sealed class OverlayHealthState
        {
            public long StallLastTick;
            public long GoneSinceTick;
            public bool GoneLogged;
        }

        private System.Windows.Threading.DispatcherTimer _overlayWatch;
        private const int WatchIntervalMs = 2000;
        private readonly Dictionary<TaskbarWindow, OverlayHealthState> _overlayHealth = new Dictionary<TaskbarWindow, OverlayHealthState>();
        private readonly OverlayHealthState _samplingHealth = new OverlayHealthState();
        private bool _restartedForZombie;

        private void StartOverlayWatchdog()
        {
            _overlayWatch = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background)
            { Interval = TimeSpan.FromMilliseconds(WatchIntervalMs) };
            _overlayWatch.Tick += (s, e) => CheckOverlayHealth();
            _overlayWatch.Start();
        }

        private void CheckOverlayHealth()
        {
            if (_stopping) return;
            long now = (long)SystemInfo.GetTickCount64();
            CheckHeartbeat("采样", _sampling.LastTickTickCount, _sampling.NativeThreadId, _samplingHealth, now);

            var windows = _taskbars?.GetWatchdogWindows() ?? new List<TaskbarWindow>();
            var current = new HashSet<TaskbarWindow>(windows);
            foreach (var window in windows)
            {
                if (!_overlayHealth.TryGetValue(window, out var state))
                {
                    state = new OverlayHealthState();
                    _overlayHealth[window] = state;
                }
                CheckHeartbeat("覆盖层", window.LastTickTickCount, window.NativeThreadId, state, now);
                CheckZombie(window, state, now);
            }
            var stale = new List<TaskbarWindow>();
            foreach (var window in _overlayHealth.Keys)
            {
                if (!current.Contains(window)) stale.Add(window);
            }
            foreach (var window in stale) _overlayHealth.Remove(window);
        }

        private void CheckHeartbeat(string kind, long last, int nativeThreadId, OverlayHealthState state, long now)
        {
            if (last == 0) return;
            int interval = _config.SampleIntervalMs ?? 1000;
            long threshold = Math.Max(4000, interval * 3L);
            if (state.StallLastTick == 0)
            {
                if (now - last > threshold)
                {
                    state.StallLastTick = last;
                    Logger.Warn($"{kind}心跳停滞：已 {now - last}ms 没有 tick（阈值 {threshold}ms，线程 {nativeThreadId}）；当前步骤={CrashTrace.CurrentStepFor(nativeThreadId)}，最近消息=[{CrashTrace.RecentMessagesFor(nativeThreadId)}]，线程栈={CrashTrace.CaptureStackOf(nativeThreadId)}");
                }
            }
            else if (now - last <= interval * 2L)
            {
                Logger.Warn($"{kind}心跳恢复：本次停滞约 {now - state.StallLastTick}ms");
                state.StallLastTick = 0;
            }
        }

        private void CheckZombie(TaskbarWindow window, OverlayHealthState state, long now)
        {
            IntPtr hwnd = window.OverlayHwnd;
            bool there = hwnd != IntPtr.Zero && WindowInterop.IsWindow(hwnd);
            if (!there)
            {
                if (state.GoneSinceTick == 0) state.GoneSinceTick = now;
                else if (!state.GoneLogged && now - state.GoneSinceTick > 5000)
                {
                    state.GoneLogged = true;
                    Logger.Error($"覆盖层窗口已消失 {(now - state.GoneSinceTick) / 1000}s（线程 {window.NativeThreadId}）——先唤醒消息循环，45s 后仍无恢复将自动重启进程");
                    if (window.NativeThreadId > 0)
                        WindowInterop.PostThreadMessageW((uint)window.NativeThreadId, WindowInterop.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                }
                if (!_restartedForZombie && now - state.GoneSinceTick > 45000)
                    RestartForZombie(now - state.GoneSinceTick);
            }
            else
            {
                if (state.GoneLogged)
                    Logger.Info($"覆盖层窗口已恢复（消失约 {now - state.GoneSinceTick}ms）");
                state.GoneSinceTick = 0;
                state.GoneLogged = false;
            }
        }

        private void RestartForZombie(long goneMs)
        {
            _restartedForZombie = true;
            Logger.Error($"覆盖层窗口消失 {goneMs / 1000}s——判定为不可恢复卡死，自动重启进程");
            try
            {
                var exe = Process.GetCurrentProcess().MainModule.FileName;
                _singleInstanceMutex?.Dispose();
                _singleInstanceMutex = null;
                Logger.ReleaseHandle();
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(exe),
                });
            }
            catch (Exception ex) { Logger.Error("自动重启：拉起新进程失败", ex); }
            Environment.Exit(0);
        }

                // ---------- Right-click context menu (悬浮模式 / 置顶显示 / 设置 / Exit) ----------
        // The menu is the SYSTEM menu: a Windows.UI.Xaml MenuFlyout hosted in a XAML island
        // (SystemMenu), not a WPF ContextMenu dressed up to look like one. The entry list is
        // rebuilt from live state on every right-click, so there is no cached menu to rebuild
        // when the language, font size or a switch changes.
        private SystemMenu _systemMenu;
        private AppUpdater _updater;
        // The settings window — at most one; a second menu click re-activates it.
        // The settings surface is a real WinUI 3 window now (Mica + WinUI title bar); the old WPF
        // SettingsWindow is gone, and with it every Sync*/Refresh* poke below.
        private UI.SystemUi.WinUiWindow _settings;

        // The click's own coordinates, captured inside WndProc: reading the cursor again here would be
        // taken one or more message hops after the click, and the menu could land somewhere else.
        private void ShowTaskbarMenu(int screenX, int screenY)
        {
            _winUiTouched = true;
            if (_systemMenu == null) _systemMenu = new SystemMenu();
            _systemMenu.Show(BuildTaskbarMenu(), screenX, screenY);
        }

        // One row per entry, in the order the menu shows them. States mirror the live settings —
        // the same rules the 设置 → 外观 page uses: 置顶显示/贴边隐藏/全屏时隐藏 only mean anything
        // in the floating form, so they grey out with the mode; 紧凑模式 applies to both forms.
        //
        // 語言 strings come from Loc.T("<id>") and never from 簡體字面: a literal would be looked
        // up by value (Loc.ByText), which only works while that value belongs to a single id.
        private List<MenuEntry> BuildTaskbarMenu()
        {
            bool isFloating = _config.FloatingMode == true;
            bool barEnabled = _config.MediaBarEnabled != false;
            bool lyricsOn = _config.MediaLyricsEnabled != false;

            // 遵循 Windows 11 Context Menu 規範：僅保留高頻情境快捷命令（語言／字體大小等低頻全域偏好
            // 歸位至「設定 → 一般」），分為 3 個清晰功能群組 + 獨立置底「退出」；懸浮專屬開關僅於
            // 懸浮模式開啟時以子選單呈現，避免停靠時佔用 3 行灰色無效項目。
            var entries = new List<MenuEntry>
            {
                // 群組 1：音樂與歌詞快捷
                MenuEntry.Toggle(MenuGlyph.Media, Loc.T("menu.media.show-bar"), barEnabled,
                    on => OnMediaBarEnabledChanged(on)),
                MenuEntry.Toggle(MenuGlyph.Lyrics, Loc.T("menu.media.show-lyrics"), lyricsOn,
                    on => OnMediaLyricsEnabledChanged(on)).WithEnabled(barEnabled),
                MenuEntry.Toggle(MenuGlyph.AudioViz, Loc.T("menu.audioviz.show"), _config.AudioVisualizer?.Enabled == true,
                    on => OnAudioVisualizerEnabledChanged(on)),
                MenuEntry.Separator(),

                // 群組 2：工作列模式與外觀快捷
                MenuEntry.Toggle(MenuGlyph.Floating, Loc.T("menu.floating"), isFloating,
                    on => OnFloatingModeChanged(on)),
            };

            if (isFloating)
            {
                entries.Add(MenuEntry.Sub(MenuGlyph.None, Loc.T("menu.floating.options"),
                    MenuEntry.Toggle(MenuGlyph.None, Loc.T("menu.floating.topmost"), _config.FloatingTopmost != false,
                        on => OnFloatingTopmostChanged(on)),
                    MenuEntry.Toggle(MenuGlyph.None, Loc.T("menu.floating.edge-hide"), _config.FloatingEdgeHide == true,
                        on => OnFloatingEdgeHideChanged(on)),
                    MenuEntry.Toggle(MenuGlyph.None, Loc.T("menu.floating.fullscreen-hide"), _config.FloatingFullscreenHide != false,
                        on => OnFloatingFullscreenHideChanged(on))));
            }

            entries.Add(MenuEntry.Toggle(MenuGlyph.IconLabels, Loc.T("menu.icon-labels"), _config.IconLabels == true,
                on => OnIconLabelsChanged(on)));
            entries.Add(MenuEntry.Toggle(MenuGlyph.Compact, Loc.T("menu.compact"), _config.CompactLayout == true,
                on => OnCompactLayoutChanged(on)));
            if (_config.TaskbarSeparators?.Enabled == true)
            {
                entries.Add(MenuEntry.Separator());
                entries.Add(MenuEntry.Action(MenuGlyph.Separator, Loc.T("menu.separators.add"),
                    () => { _ = _taskbarSeparators?.AddSeparatorAsync(); }));
                if (_config.TaskbarSeparators.SeparatorIds != null && _config.TaskbarSeparators.SeparatorIds.Count > 0)
                {
                    entries.Add(MenuEntry.Action(MenuGlyph.Separator, Loc.T("menu.separators.remove-last"),
                        () => { _ = _taskbarSeparators?.RemoveLastSeparatorAsync(); }));
                }
            }
            entries.Add(MenuEntry.Separator());

            // 群組 3：工具視窗與設定
            entries.Add(MenuEntry.Action(MenuGlyph.History, Loc.T("menu.metric.history"), ShowHistory));

            UpdateSnapshot update = _updater?.Snapshot;
            if (update?.Phase == UpdatePhase.Available && update.Release != null)
            {
                entries.Add(MenuEntry.Action(
                    MenuGlyph.Update,
                    Loc.F("menu.update-available", update.Release.Version),
                    ShowSettingsAbout));
            }

            entries.Add(MenuEntry.Action(MenuGlyph.Settings, Loc.T("menu.settings"), ShowSettings));
            entries.Add(MenuEntry.Separator());
            entries.Add(MenuEntry.Action(MenuGlyph.Exit, Loc.T("menu.exit"), Shutdown));
            return entries;
        }

        private static bool IsScale(double scale)
        {
            return Math.Abs(Typography.Scale - scale) < 0.01;
        }


        private static bool SupportsSnapToStart(IReadOnlyList<TaskbarDisplayInfo> displays,
            IReadOnlyList<TaskbarDisplaySelection> selection)
        {
            bool matched = false;
            foreach (var display in displays)
            {
                bool use = selection == null ? display.IsPrimary : IsDisplaySelected(selection, display.Id);
                if (!use) continue;
                matched = true;
                if (display.HasTaskbar && TaskbarWindow.IsWindows11Taskbar(display.TaskbarHwnd)) return true;
            }
            if (matched) return false;
            var primary = TaskbarDisplayCatalog.GetPrimaryDisplay();
            return primary != null && primary.HasTaskbar && TaskbarWindow.IsWindows11Taskbar(primary.TaskbarHwnd);
        }

        private static bool IsDisplaySelected(IReadOnlyList<TaskbarDisplaySelection> selection, string id)
        {
            foreach (var display in selection)
            {
                if (display != null && string.Equals(display.Id, id, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>
        /// Fills the WinUI 3 设置 window's model from live state. Same values and same callbacks the
        /// WPF window took as constructor parameters — the shell changed, the plumbing did not.
        /// </summary>
        private SettingsModel BuildSettingsModel()
        {
            var displays = TaskbarDisplayCatalog.GetDisplays();
            return new SettingsModel
            {
                AutoStart = StartupTask.IsEnabled(),
                AutoStartChanged = OnAutoStartChanged,
                IntervalMs = _config.SampleIntervalMs ?? 1000,
                IntervalChanged = OnSampleIntervalChanged,
                AutoCheckUpdates = _config.AutoCheckUpdates != false,
                AutoCheckUpdatesChanged = OnAutoCheckUpdatesChanged,
                LanguageIndex = Loc.Current == Loc.Lang.ZhTw ? 1 : Loc.Current == Loc.Lang.En ? 2 : 0,
                LanguageChanged = idx => OnLanguageChanged(idx == 1 ? Loc.Lang.ZhTw : idx == 2 ? Loc.Lang.En : Loc.Lang.ZhCn),
                FontScaleIndex = IsScale(Typography.Small) ? 0 : IsScale(Typography.Large) ? 2 : IsScale(Typography.ExtraLarge) ? 3 : 1,
                FontScaleChanged = idx => OnFontScaleChanged(idx == 0 ? Typography.Small : idx == 2 ? Typography.Large : idx == 3 ? Typography.ExtraLarge : Typography.Normal),

                ThemeIndex = ThemeIndexOf(_config.Theme),
                ThemeChanged = OnThemeChanged,
                OverlayOnLeft = _config.OverlayOnLeft != false,
                SnapToStart = _config.OverlaySnapToStart == true,
                PlacementChanged = OnOverlayPlacementChanged,
                CompactLayout = _config.CompactLayout == true,
                CompactLayoutChanged = OnCompactLayoutChanged,
                IconLabels = _config.IconLabels == true,
                IconLabelsChanged = OnIconLabelsChanged,
                ShowSeparators = _config.ShowSeparators == true,
                ShowSeparatorsChanged = OnShowSeparatorsChanged,
                ItemOrder = _config.ItemOrder,
                ItemOrderChanged = OnItemOrderChanged,

                SnapToStartSupported = SupportsSnapToStart(displays, _config.TaskbarDisplays),
                Displays = displays,
                SelectedDisplays = _config.TaskbarDisplays,
                DisplaySelectionChanged = OnTaskbarDisplaysChanged,

                FloatingMode = _config.FloatingMode == true,
                FloatingChanged = OnFloatingModeChanged,
                FloatingTopmost = _config.FloatingTopmost != false,
                FloatingTopmostChanged = OnFloatingTopmostChanged,
                FloatingAllowOutOfBounds = _config.FloatingAllowOutOfBounds == true,
                FloatingAllowOutOfBoundsChanged = OnFloatingAllowOutOfBoundsChanged,
                FloatingEdgeHide = _config.FloatingEdgeHide == true,
                FloatingEdgeHideChanged = OnFloatingEdgeHideChanged,
                FloatingFullscreenHide = _config.FloatingFullscreenHide != false,
                FloatingFullscreenHideChanged = OnFloatingFullscreenHideChanged,
                FloatingOpacity = _config.FloatingOpacity ?? 1.0,
                FloatingOpacityChanged = OnFloatingOpacityChanged,

                SamplingMask = SamplingMaskOf(_config),
                SamplingChanged = OnMetricSamplingChanged,
                MergeSamePath = _config.MergeSamePathProcesses != false,
                MergeSamePathChanged = OnMergeSamePathChanged,
                DiskDisplayIndex = DiskDisplayModeIndexOf(_config),
                PickedDiskIndex = _config.DiskDisplayIndex ?? 0,
                Disks = _sampling.LatestSnapshot?.Disks,
                DiskDisplayChanged = OnDiskDisplayChanged,
                GpuDisplayIndex = GpuDisplayModeIndexOf(_config),
                PickedGpuIndex = _config.GpuDisplayIndex ?? 0,
                Gpus = _sampling.LatestSnapshot?.Gpus,
                GpuDisplayChanged = OnGpuDisplayChanged,
                GpuContentIndex = GpuTaskbarContentIndexOf(_config),
                PickedGpuTempIndex = _config.GpuTempIndex ?? -1,
                GpuTempUnitIndex = GpuTempUnitIndexOf(_config),
                GpuTaskbarContentChanged = OnGpuTaskbarContentChanged,
                NetAdapterId = _config.NetAdapterId,
                NetAdapterName = _config.NetAdapterName,
                Adapters = EnumerateNetAdapters(),
                NetAdapterChanged = OnNetAdapterChanged,
                PublicIpLookup = _config.PublicIpEnabled != false,
                PublicIpLookupChanged = OnPublicIpLookupChanged,
                ClashEnabled = _config.ClashEnabled != false,
                ClashApiAddress = _config.ClashApiAddress,
                ClashApiSecret = _config.ClashApiSecret,
                ClashApiChanged = OnClashApiChanged,
                HotkeySettingsOpen = HotkeyChordOf(_config.HotkeySettingsOpen, UI.SystemUi.HotkeyDefinition.DefaultSettingsOpen),
                HotkeyToggleFloating = HotkeyChordOf(_config.HotkeyToggleFloating, UI.SystemUi.HotkeyDefinition.DefaultToggleFloating),
                HotkeyChanged = ApplyHotkeysFromSettings,
                HotkeyStatus = HotkeyStatusText,
                HotkeysReset = ResetHotkeys,
                MediaBarEnabled = _config.MediaBarEnabled != false,
                MediaBarEnabledChanged = OnMediaBarEnabledChanged,
                MonitorZone = EffectiveMonitorZone(),
                MonitorZoneChanged = OnMonitorZoneChanged,
                MediaZone = _config.MediaZone ?? TaskbarAnchorZone.LeftEdge,
                MediaZoneChanged = OnMediaZoneChanged,
                LyricsZone = _config.LyricsZone ?? TaskbarAnchorZone.LeftEdge,
                LyricsZoneChanged = OnLyricsZoneChanged,
                ApplyLayoutPreset = OnApplyLayoutPreset,
                MediaControlsModeIndex = (_config.MediaControlsMode ?? MediaControlsDisplayMode.OnHover) == MediaControlsDisplayMode.Always ? 1 : 0,
                MediaControlsModeChanged = OnMediaControlsModeChanged,
                MediaBarWidth = GetEffectiveMediaBarWidth(),
                MediaBarWidthChanged = OnMediaBarWidthChanged,
                MediaTitleScrollModeIndex = (_config.MediaTitleScrollMode ?? LyricsScrollMode.Loop) == LyricsScrollMode.Bounce ? 1 : 0,
                MediaTitleScrollModeChanged = OnMediaTitleScrollModeChanged,
                TaskbarAntiCollision = _config.TaskbarAntiCollision != false,
                TaskbarAntiCollisionChanged = OnTaskbarAntiCollisionChanged,
                MonitorOffsetPx = _config.MonitorOffsetPx ?? 0,
                MonitorOffsetChanged = OnMonitorOffsetChanged,
                MediaOffsetPx = _config.MediaOffsetPx ?? 0,
                MediaOffsetChanged = OnMediaOffsetChanged,
                LyricsOffsetPx = _config.LyricsOffsetPx ?? 0,
                LyricsOffsetChanged = OnLyricsOffsetChanged,
                ResetLayoutOffsets = OnResetLayoutOffsets,
                MediaLyricsEnabled = _config.MediaLyricsEnabled != false,
                MediaLyricsEnabledChanged = OnMediaLyricsEnabledChanged,
                MediaLyricsBilingual = _config.MediaLyricsBilingual != false,
                MediaLyricsBilingualChanged = OnMediaLyricsBilingualChanged,
                MediaLyricsWidth = _config.MediaLyricsWidth ?? TaskbarLayoutCoordinator.DefaultLyricsWidthDip,
                MediaLyricsWidthChanged = OnMediaLyricsWidthChanged,
                MediaLyricsScrollModeIndex = (_config.MediaLyricsScrollMode ?? LyricsScrollMode.Loop) == LyricsScrollMode.Bounce ? 1 : 0,
                MediaLyricsScrollModeChanged = OnMediaLyricsScrollModeChanged,
                MediaLocalLyricsDir = _config.MediaLocalLyricsDir ?? "",
                MediaLocalLyricsDirChanged = OnMediaLocalLyricsDirChanged,
                BrowseMediaLyricsDir = BrowseFolderForLyrics,
                MediaLyricsOnline = _config.MediaLyricsOnline != false,
                MediaLyricsOnlineChanged = OnMediaLyricsOnlineChanged,
                MediaLyricsOffsetMs = _config.MediaLyricsOffsetMs ?? 0,
                MediaLyricsOffsetChanged = OnMediaLyricsOffsetChanged,
                ClearLyricsCache = () => _media?.ClearLyricsCache() ?? 0,
                MediaLayoutOrder = TaskbarLayoutCoordinator.NormalizeOrder(_config.MediaLayoutOrder),
                MediaLayoutOrderChanged = OnMediaLayoutOrderChanged,
                IsMusicBeeConnected = () => _media?.IsMusicBeeConnected == true,
                SubscribeMusicBeeConnection = handler => { if (_media != null) _media.MusicBeeConnectionChanged += handler; },
                UnsubscribeMusicBeeConnection = handler => { if (_media != null) _media.MusicBeeConnectionChanged -= handler; },
                InstallMusicBeePlugin = MusicBeePluginInstaller.InstallInteractive,
                AudioViz = AudioVizConfig.FromSettings(_config.AudioVisualizer),
                AudioVizChanged = OnAudioVisualizerChanged,
                AudioVizReset = OnAudioVisualizerReset,
                AudioVizRestartOverlay = () => _audioViz?.RestartOverlay(),
                GetAudioEndpoints = () => _audioViz?.GetRenderDevices() ?? AudioCaptureEngine.EnumerateRenderDevices(),
                GetAudioAppSessions = () => _audioViz?.GetAudioAppSessions() ?? AudioCaptureEngine.EnumerateAudioAppSessions(_config.AudioVisualizer?.AudioDeviceId),
                GetRunningAudioCandidateApps = () => _audioViz?.GetRunningCandidateApps() ?? AudioCaptureEngine.EnumerateRunningCandidateApps(),
                TaskbarClock = TaskbarClockConfig.FromSettings(_config.TaskbarClock),
                TaskbarClockChanged = OnTaskbarClockChanged,
                TaskbarClockReset = OnTaskbarClockReset,
                TaskbarSeparators = TaskbarSeparatorConfig.FromSettings(_config.TaskbarSeparators),
                TaskbarSeparatorsChanged = OnTaskbarSeparatorsChanged,
                TaskbarSeparatorsReset = OnTaskbarSeparatorsReset,
                AddTaskbarSeparator = () => _taskbarSeparators?.AddSeparatorAsync() ?? System.Threading.Tasks.Task.FromResult(false),
                RemoveTaskbarSeparator = id => _taskbarSeparators?.RemoveSeparatorAsync(id) ?? System.Threading.Tasks.Task.FromResult(false),
                RemoveAllTaskbarSeparators = () => _taskbarSeparators?.RemoveAllSeparatorsAsync() ?? System.Threading.Tasks.Task.CompletedTask,
                BrowseSeparatorIconFile = BrowseSeparatorIconFile,
                SnapshotProvider = () => _sampling.LatestSnapshot,
                GetUpdateSnapshot = () => _updater?.Snapshot ?? UpdateSnapshot.Idle(),
                CheckForUpdates = () => _updater?.CheckNow(),
                DownloadAndInstallUpdate = StartUpdateDownload,
                CancelUpdateDownload = () => _updater?.CancelDownload(),
            };
        }

        private void ShowSettings() => ShowSettings(0);

        private void ShowSettingsAbout() => ShowSettings(7);

        private void ShowSettings(int initialPage)
        {
            if (_settings != null)
            {
                if (_settings.Activate())
                {
                    if (initialPage >= 0) UI.SystemUi.SettingsUi.NavigateTo(initialPage);
                    return;
                }

                // A window that exists but can no longer come back (hidden, minimised, left behind
                // by a lost foreground hand-off) has to be rebuilt — calling Activate() and assuming
                // it worked is exactly why 设置 looked dead.
                Logger.Warn("设置窗口存在但已无法激活，重建");
                _settings.Dispose();
                _settings = null;
                UI.SystemUi.SettingsUi.OnWindowClosed();
            }

            try
            {
                _winUiTouched = true;
                Logger.Info("设置窗口：开始构建内容与窗口");
                _settings = new UI.SystemUi.WinUiWindow();
                _settings.Show(
                    Loc.T("settings.window.title"),
                    UI.SystemUi.SettingsUi.Build(BuildSettingsModel(), initialPage),
                    1020, 700,
                    onClosed: () =>
                    {
                        UI.SystemUi.SettingsUi.OnWindowClosed();
                        _settings = null;
                        ScheduleIdleTrim();
                        Logger.MemorySnapshot("设置窗口关闭");
                    });
                Logger.Info("设置窗口：已显示 hwnd=0x" + _settings.Hwnd.ToInt64().ToString("X"));
                Logger.MemorySnapshot("设置窗口打开");
            }
            catch (Exception ex)
            {
                // A WinUI 3 window needs the XAML core; if it fails we must not leave a dead
                // field behind, or 设置 would never open again.
                Logger.Error("打开设置窗口失败", ex);
                UI.SystemUi.SettingsUi.OnWindowClosed();
                _settings?.Dispose();
                _settings = null;
            }
        }

        private void OnAutoCheckUpdatesChanged(bool on)
        {
            _config.AutoCheckUpdates = on ? (bool?)null : false;
            TrySaveConfig();
        }

        private void OnUpdateStateChanged(UpdateSnapshot snapshot)
        {
            if (_stopping) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_stopping) return;
                    UI.SystemUi.SettingsUi.NotifyUpdateStateChanged(snapshot);
                }));
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("update-ui-dispatch", "更新状态派发到 UI 线程失败", ex);
            }
        }

        private void StartUpdateDownload()
        {
            _updater?.StartDownloadAndInstall((sourceDir, stagingRoot, version) =>
            {
                try
                {
                    Dispatcher.BeginInvoke(new Action(() => ApplyStagedUpdateAndShutdown(sourceDir, stagingRoot, version)));
                }
                catch (Exception ex)
                {
                    Logger.Error("派发应用更新任务失败", ex);
                }
            });
        }

        private void ApplyStagedUpdateAndShutdown(string sourceDir, string stagingRoot, string version)
        {
            if (_stopping) return;

            string targetDir = AppDomain.CurrentDomain.BaseDirectory
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string helperExe = Path.Combine(sourceDir, "FluentMonitor.exe");
            if (!File.Exists(helperExe))
            {
                _updater?.ReportApplyFailure(Loc.T("settings.about.update.err.package"));
                return;
            }

            try
            {
                Logger.Info($"准备应用更新：目标版本={version}，助手={helperExe}，安装目录={targetDir}");
                var psi = new ProcessStartInfo
                {
                    FileName = helperExe,
                    UseShellExecute = false,
                    WorkingDirectory = sourceDir,
                };
                psi.ArgumentList.Add(UpdateApplier.ApplyArg);
                psi.ArgumentList.Add("--pid");
                psi.ArgumentList.Add(Environment.ProcessId.ToString());
                psi.ArgumentList.Add("--source");
                psi.ArgumentList.Add(sourceDir);
                psi.ArgumentList.Add("--target");
                psi.ArgumentList.Add(targetDir);
                psi.ArgumentList.Add("--cleanup");
                psi.ArgumentList.Add(stagingRoot);

                Process.Start(psi);
                Shutdown();
            }
            catch (Exception ex)
            {
                Logger.Error("启动更新助手失败", ex);
                _updater?.ReportApplyFailure(ex.Message);
            }
        }

        private void OnTaskbarCatalogChanged(IReadOnlyList<TaskbarDisplayInfo> displays)
        {
            Logger.Info($"显示器目录变化通知设置窗口：在线={displays.Count}，设置打开={_settings != null}");
            UI.SystemUi.SettingsUi.RefreshLive();
        }

        private void OnTaskbarDisplaysChanged(IReadOnlyList<TaskbarDisplaySelection> selection)
        {
            var saved = new List<TaskbarDisplaySelection>();
            foreach (var display in selection)
                saved.Add(new TaskbarDisplaySelection { Id = display.Id, Name = display.Name });
            _config.TaskbarDisplays = saved;
            TrySaveConfig();
            CloseDetail();
            _taskbars.SetDisplaySelection(saved);
        }

        // 设置 外观 section's placement cards changed: persist, re-anchor the overlay, and
        // drop the transient flyout (its anchor just moved; pinned windows are user-placed
        // and stay where they are).
        private TaskbarAnchorZone EffectiveMonitorZone() =>
            _config.MonitorZone ?? TaskbarLayoutCoordinator.MonitorZoneFromFlags(_config.OverlayOnLeft != false, _config.OverlaySnapToStart == true);

        private void OnOverlayPlacementChanged(bool onLeft, bool snapToStart)
        {
            var zone = TaskbarLayoutCoordinator.MonitorZoneFromFlags(onLeft, snapToStart);
            _config.OverlayOnLeft = onLeft;
            _config.OverlaySnapToStart = snapToStart;
            _config.MonitorZone = zone;
            TrySaveConfig();
            _taskbars.SetMonitorZone(zone);
            PushMediaBarSettings();
            CloseDetail();
        }

        // ---------- 工作列媒體播放器、固定寬度歌詞欄與 MusicBee 橋接 ----------

        private void MigrateTaskbarLayoutIfNeeded()
        {
            if ((_config.LayoutSchemaVersion ?? 0) >= 2) return;

            bool legacyHidden = _config.MediaPlacement == MediaPlacementMode.Hidden;
            _config.MediaBarEnabled = !legacyHidden;

            if (_config.OverlayOnLeft == null && _config.MediaZone == null && _config.LyricsZone == null)
            {
                bool widgetsShown = TaskbarLayoutCoordinator.IsWidgetsButtonShown();
                if (widgetsShown)
                {
                    // TaskbarDa=1（Win11 Widgets 開啟）：三元件預設統一停靠系統匣左側，避免與 Widgets 重疊
                    _config.OverlayOnLeft = false;
                    _config.OverlaySnapToStart = false;
                    _config.MediaZone = TaskbarAnchorZone.LeftOfTray;
                    _config.LyricsZone = TaskbarAnchorZone.LeftOfTray;
                    _config.MediaLayoutOrder = new List<string> { "lyrics", "media", "monitor" };
                }
                else
                {
                    // 首次升級至 v2 獨立空間佈局：自動套用左右語意平衡推薦預設
                    // （左翼：媒體 210px 懸停顯控 + 歌詞 240px；右翼貼系統匣：系統監控）
                    _config.OverlayOnLeft = false;
                    _config.OverlaySnapToStart = false;
                    _config.MediaZone = TaskbarAnchorZone.LeftEdge;
                    _config.LyricsZone = TaskbarAnchorZone.LeftEdge;
                    _config.MediaLayoutOrder = new List<string>(TaskbarLayoutCoordinator.DefaultLayoutOrder);
                }
                _config.MediaControlsMode = MediaControlsDisplayMode.OnHover;
                _config.MediaBarWidth = TaskbarLayoutCoordinator.DefaultMediaWidthHoverDip;
            }
            else
            {
                var monZ = TaskbarLayoutCoordinator.MonitorZoneFromFlags(_config.OverlayOnLeft != false, _config.OverlaySnapToStart == true);
                var defaultMedZ = _config.MediaPlacement == MediaPlacementMode.SeparateOpposite
                    ? (monZ == TaskbarAnchorZone.LeftOfTray ? TaskbarAnchorZone.LeftEdge : TaskbarAnchorZone.LeftOfTray)
                    : monZ;
                _config.MediaZone ??= defaultMedZ;
                _config.LyricsZone ??= defaultMedZ;
                _config.MediaControlsMode ??= MediaControlsDisplayMode.OnHover;
            }

            _config.LayoutSchemaVersion = 2;
            TrySaveConfig();
            Logger.Info("已升級至工作列獨立三元件空間佈局 v2（預設左右平衡＋懸停顯控）");
        }

        private int GetEffectiveMediaBarWidth()
        {
            if (_config.MediaBarWidth.HasValue)
                return Math.Clamp(_config.MediaBarWidth.Value, TaskbarLayoutCoordinator.MinMediaWidthDip, TaskbarLayoutCoordinator.MaxMediaWidthDip);
            return (_config.MediaControlsMode ?? MediaControlsDisplayMode.OnHover) == MediaControlsDisplayMode.Always
                ? TaskbarLayoutCoordinator.DefaultMediaWidthAlwaysDip
                : TaskbarLayoutCoordinator.DefaultMediaWidthHoverDip;
        }

        private TaskbarLayoutCoordinator.LayoutConfig BuildLayoutConfigSnapshot()
        {
            bool monFloating = _taskbars?.IsFloating == true;
            MediaTaskbarWindow.RECT? monRect = null;
            var primary = _taskbars?.PrimaryTaskbarWindow;
            if (!monFloating && primary != null && primary.TryGetOverlayBounds(out var rc))
            {
                monRect = new MediaTaskbarWindow.RECT
                {
                    Left = rc.left,
                    Top = rc.top,
                    Right = rc.right,
                    Bottom = rc.bottom,
                };
            }

            return new TaskbarLayoutCoordinator.LayoutConfig
            {
                MonitorDocked = !monFloating,
                MonitorZone = EffectiveMonitorZone(),
                MonitorOffsetDip = _config.MonitorOffsetPx ?? 0,
                MonitorScreenRect = monRect,
                MediaEnabled = _config.MediaBarEnabled != false,
                MediaZone = _config.MediaZone ?? TaskbarAnchorZone.LeftEdge,
                MediaWidthDip = GetEffectiveMediaBarWidth(),
                MediaOffsetDip = _config.MediaOffsetPx ?? 0,
                LyricsEnabled = _config.MediaLyricsEnabled != false,
                LyricsZone = _config.LyricsZone ?? TaskbarAnchorZone.LeftEdge,
                LyricsWidthDip = Math.Clamp(_config.MediaLyricsWidth ?? TaskbarLayoutCoordinator.DefaultLyricsWidthDip, TaskbarLayoutCoordinator.MinLyricsWidthDip, TaskbarLayoutCoordinator.MaxLyricsWidthDip),
                LyricsOffsetDip = _config.LyricsOffsetPx ?? 0,
                AntiCollision = _config.TaskbarAntiCollision != false,
                Order = TaskbarLayoutCoordinator.NormalizeOrder(_config.MediaLayoutOrder),
            };
        }

        private void StartMediaServices()
        {
            _media = new MediaController();
            _media.UpdateSettings(
                _config.MediaLocalLyricsDir ?? "",
                _config.MediaLyricsOnline != false,
                _config.MediaLyricsOffsetMs ?? 0);
            _media.LyricsOffsetAdjustedFromUi += offsetMs =>
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _config.MediaLyricsOffsetMs = Math.Clamp(offsetMs, -2000, 2000);
                    ScheduleConfigSave();
                }));

            _mediaBar = new MediaTaskbarWindow(_media, BuildLayoutConfigSnapshot);
            _mediaBar.ToggleFlyoutRequested = (anchor, mode) =>
                Dispatcher.BeginInvoke(new Action(() => ToggleMediaFlyout(anchor, mode)));
            _mediaBar.RightClickRequested = (x, y) =>
                Dispatcher.BeginInvoke(new Action(() => ShowTaskbarMenu(x, y)));

            _taskbarSpacer = new TaskbarSpacerClient(() =>
                Dispatcher.BeginInvoke(new Action(RefreshAfterTaskbarSpaceApplied)));

            _taskbarClock = new TaskbarClockController(_taskbarSpacer);
            _taskbarSeparators = new TaskbarSeparatorController(_taskbarSpacer);
            _taskbarSeparators.ConfigChangedByAction += OnTaskbarSeparatorsChangedFromController;

            _audioViz = new AudioVisualizerController(_media);

            PushMediaBarSettings();
            PushAudioVisualizerSettings();
            PushTaskbarTweaksSettings();
            ScheduleSpacerRefreshAfterMonitorResize();
        }

        private void RefreshAfterTaskbarSpaceApplied()
        {
            if (_stopping) return;
            void RefreshOnce()
            {
                if (_stopping) return;
                _taskbars?.SetMonitorZone(EffectiveMonitorZone());
                _mediaBar?.RequestLayoutRefresh();
            }

            RefreshOnce();
            // Windows 11 XAML 佈局讓位動畫需 ~60–200ms 才同步回 Start HWND 矩形，分兩拍跟進對齊零延遲
            foreach (int delayMs in new[] { 90, 240 })
            {
                var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
                t.Tick += (s, e) => { t.Stop(); RefreshOnce(); };
                t.Start();
            }
        }

        private void ToggleMediaFlyout(MediaTaskbarWindow.RECT anchor, MediaFlyoutOpenMode mode)
        {
            if (_stopping || _media == null) return;
            CloseDetail();
            _winUiTouched = true;
            if (_mediaFlyout == null)
            {
                _mediaFlyout = new UI.SystemUi.MediaFlyoutHost(_media, () => ShowSettings(3));
            }
            _mediaFlyout.ToggleNear(anchor, mode);
        }

        private void PushMediaBarSettings()
        {
            bool barEnabled = _config.MediaBarEnabled != false;
            bool lyricsEnabled = barEnabled && _config.MediaLyricsEnabled != false;
            bool bilingualEnabled = _config.MediaLyricsBilingual != false;
            var controlsMode = _config.MediaControlsMode ?? MediaControlsDisplayMode.OnHover;
            var scrollMode = _config.MediaLyricsScrollMode ?? LyricsScrollMode.Loop;
            var mediaScrollMode = _config.MediaTitleScrollMode ?? LyricsScrollMode.Loop;

            var layoutCfg = BuildLayoutConfigSnapshot();
            TaskbarLayoutCoordinator.ComputeMonitorReserve(
                layoutCfg,
                TaskbarLayoutCoordinator.IsTaskbarCenterAligned(),
                out int reserveLeftDip,
                out int reserveRightDip,
                out int monOffsetDip);
            _taskbars?.SetPrimaryMediaHorizontalReserve(reserveLeftDip, reserveRightDip, monOffsetDip);
            _taskbarSpacer?.SetRightOfStartWidthDip(TaskbarLayoutCoordinator.ComputeRightOfStartSpacerDip(layoutCfg));

            bool mediaNeededByAudioViz = AudioVizConfig.FromSettings(_config.AudioVisualizer).NeedsMediaController;
            if (!barEnabled)
            {
                _mediaFlyout?.Hide();
                _mediaBar?.UpdateSettings(false, false, controlsMode, bilingualEnabled, scrollMode, mediaScrollMode);
                if (mediaNeededByAudioViz) _media?.Start();
                else _media?.Stop();
            }
            else
            {
                _media?.Start();
                _mediaBar?.UpdateSettings(true, lyricsEnabled, controlsMode, bilingualEnabled, scrollMode, mediaScrollMode);
            }
        }

        private void PushAudioVisualizerSettings()
        {
            var cfg = AudioVizConfig.FromSettings(_config.AudioVisualizer);
            _audioViz?.ApplyConfig(cfg);
        }

        private void OnAudioVisualizerEnabledChanged(bool enabled)
        {
            var next = AudioVizConfig.FromSettings(_config.AudioVisualizer)
                .With(s => s.Enabled = enabled ? true : (bool?)null);
            OnAudioVisualizerChanged(next);
            UI.SystemUi.SettingsUi.SyncAudioViz(next);
            UI.SystemUi.SettingsUi.RefreshLive();
        }

        private void OnAudioVisualizerChanged(AudioVizConfig cfg)
        {
            cfg ??= new AudioVizConfig();
            bool prevMediaNeed = AudioVizConfig.FromSettings(_config.AudioVisualizer).NeedsMediaController;
            _config.AudioVisualizer = cfg.ToSettings();
            ScheduleConfigSave();
            if (prevMediaNeed != cfg.NeedsMediaController)
                PushMediaBarSettings();
            _audioViz?.ApplyConfig(cfg);
        }

        private void OnAudioVisualizerReset()
        {
            bool wasEnabled = _config.AudioVisualizer?.Enabled == true;
            var reset = new AudioVizConfig().With(s => s.Enabled = wasEnabled ? true : (bool?)null);
            OnAudioVisualizerChanged(reset);
        }

        private void PushTaskbarTweaksSettings()
        {
            _taskbarClock?.ApplyConfig(TaskbarClockConfig.FromSettings(_config.TaskbarClock));
            _taskbarSeparators?.ApplyConfig(TaskbarSeparatorConfig.FromSettings(_config.TaskbarSeparators));
        }

        private void OnTaskbarClockChanged(TaskbarClockConfig cfg)
        {
            cfg ??= new TaskbarClockConfig();
            _config.TaskbarClock = cfg.ToSettings();
            ScheduleConfigSave();
            _taskbarClock?.ApplyConfig(cfg);
        }

        private void OnTaskbarClockReset()
        {
            bool wasEnabled = _config.TaskbarClock?.Enabled == true;
            var reset = new TaskbarClockConfig().With(s => s.Enabled = wasEnabled ? true : (bool?)null);
            OnTaskbarClockChanged(reset);
        }

        private void OnTaskbarSeparatorsChanged(TaskbarSeparatorConfig cfg)
        {
            cfg ??= new TaskbarSeparatorConfig();
            _config.TaskbarSeparators = cfg.ToSettings();
            ScheduleConfigSave();
            _taskbarSeparators?.ApplyConfig(cfg);
        }

        private void OnTaskbarSeparatorsChangedFromController(TaskbarSeparatorConfig next)
        {
            if (_stopping || next == null) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_stopping) return;
                    _config.TaskbarSeparators = next.ToSettings();
                    ScheduleConfigSave();
                    UI.SystemUi.SettingsUi.SyncTaskbarSeparators(next);
                    UI.SystemUi.SettingsUi.RefreshLive();
                }));
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("sep-ui-dispatch", "工作列分隔線變更派發到 UI 執行緒失敗", ex);
            }
        }

        private void OnTaskbarSeparatorsReset()
        {
            var cur = TaskbarSeparatorConfig.FromSettings(_config.TaskbarSeparators);
            var reset = new TaskbarSeparatorConfig().With(s =>
            {
                s.Enabled = cur.Enabled ? true : (bool?)null;
                s.SeparatorIds = cur.SeparatorIds.Count > 0 ? new List<string>(cur.SeparatorIds) : null;
            });
            OnTaskbarSeparatorsChanged(reset);
        }

        private static string BrowseSeparatorIconFile(string currentPath)
        {
            try
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = Loc.T("settings.separators.custom-icon.pick-title"),
                    Filter = Loc.T("settings.separators.custom-icon.filter"),
                    CheckFileExists = true,
                };
                if (!string.IsNullOrWhiteSpace(currentPath))
                {
                    string dir = Path.GetDirectoryName(currentPath);
                    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                        dlg.InitialDirectory = dir;
                }
                if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FileName))
                    return dlg.FileName.Trim();
            }
            catch (Exception ex)
            {
                Logger.Warn($"開啟分隔線自訂圖示選擇器失敗: {ex.Message}");
            }
            return null;
        }

        private void OnMediaBarEnabledChanged(bool enabled)
        {
            _config.MediaBarEnabled = enabled;
            TrySaveConfig();
            PushMediaBarSettings();
        }

        private void OnMonitorZoneChanged(TaskbarAnchorZone zone)
        {
            TaskbarLayoutCoordinator.FlagsFromMonitorZone(zone, out bool onLeft, out bool snapToStart);
            _config.MonitorZone = zone;
            _config.OverlayOnLeft = onLeft;
            _config.OverlaySnapToStart = snapToStart;
            TrySaveConfig();
            _taskbars.SetMonitorZone(zone);
            PushMediaBarSettings();
            CloseDetail();
        }

        private void OnMediaZoneChanged(TaskbarAnchorZone zone)
        {
            _config.MediaZone = zone;
            TrySaveConfig();
            PushMediaBarSettings();
        }

        private void OnLyricsZoneChanged(TaskbarAnchorZone zone)
        {
            _config.LyricsZone = zone;
            TrySaveConfig();
            PushMediaBarSettings();
        }

        private void OnApplyLayoutPreset(string presetId)
        {
            TaskbarAnchorZone monZ = TaskbarAnchorZone.LeftOfTray;
            TaskbarAnchorZone medZ = TaskbarAnchorZone.LeftEdge;
            TaskbarAnchorZone lyrZ = TaskbarAnchorZone.LeftEdge;
            string[] ord = TaskbarLayoutCoordinator.DefaultLayoutOrder;

            switch (presetId)
            {
                case TaskbarLayoutCoordinator.PresetBalancedLeftMonitor:
                    monZ = TaskbarAnchorZone.LeftEdge;
                    medZ = TaskbarAnchorZone.LeftOfTray;
                    lyrZ = TaskbarAnchorZone.LeftOfTray;
                    ord = new[] { "monitor", "media", "lyrics" };
                    break;
                case TaskbarLayoutCoordinator.PresetAllLeft:
                    monZ = TaskbarAnchorZone.LeftEdge;
                    medZ = TaskbarAnchorZone.LeftEdge;
                    lyrZ = TaskbarAnchorZone.LeftEdge;
                    ord = new[] { "monitor", "media", "lyrics" };
                    break;
                case TaskbarLayoutCoordinator.PresetAllRight:
                    monZ = TaskbarAnchorZone.LeftOfTray;
                    medZ = TaskbarAnchorZone.LeftOfTray;
                    lyrZ = TaskbarAnchorZone.LeftOfTray;
                    ord = new[] { "lyrics", "media", "monitor" };
                    break;
            }

            TaskbarLayoutCoordinator.FlagsFromMonitorZone(monZ, out bool onLeft, out bool snapToStart);
            _config.MonitorZone = monZ;
            _config.OverlayOnLeft = onLeft;
            _config.OverlaySnapToStart = snapToStart;
            _config.MediaBarEnabled = true;
            _config.MediaZone = medZ;
            _config.LyricsZone = lyrZ;
            _config.MediaLayoutOrder = new List<string>(ord);
            TrySaveConfig();
            _taskbars.SetMonitorZone(monZ);
            PushMediaBarSettings();
            CloseDetail();
        }

        private void OnMediaControlsModeChanged(int idx)
        {
            _config.MediaControlsMode = idx == 1 ? MediaControlsDisplayMode.Always : MediaControlsDisplayMode.OnHover;
            TrySaveConfig();
            PushMediaBarSettings();
        }

        private void OnMediaBarWidthChanged(int widthPx)
        {
            _config.MediaBarWidth = Math.Clamp(widthPx, TaskbarLayoutCoordinator.MinMediaWidthDip, TaskbarLayoutCoordinator.MaxMediaWidthDip);
            ScheduleConfigSave();
            PushMediaBarSettings();
        }

        private void OnTaskbarAntiCollisionChanged(bool enabled)
        {
            _config.TaskbarAntiCollision = enabled ? (bool?)null : false;
            TrySaveConfig();
            PushMediaBarSettings();
        }

        private void OnMonitorOffsetChanged(int px)
        {
            _config.MonitorOffsetPx = Math.Clamp(px, TaskbarLayoutCoordinator.MinOffsetDip, TaskbarLayoutCoordinator.MaxOffsetDip);
            ScheduleConfigSave();
            PushMediaBarSettings();
        }

        private void OnMediaOffsetChanged(int px)
        {
            _config.MediaOffsetPx = Math.Clamp(px, TaskbarLayoutCoordinator.MinOffsetDip, TaskbarLayoutCoordinator.MaxOffsetDip);
            ScheduleConfigSave();
            PushMediaBarSettings();
        }

        private void OnLyricsOffsetChanged(int px)
        {
            _config.LyricsOffsetPx = Math.Clamp(px, TaskbarLayoutCoordinator.MinOffsetDip, TaskbarLayoutCoordinator.MaxOffsetDip);
            ScheduleConfigSave();
            PushMediaBarSettings();
        }

        private void OnResetLayoutOffsets()
        {
            _config.MonitorOffsetPx = null;
            _config.MediaOffsetPx = null;
            _config.LyricsOffsetPx = null;
            TrySaveConfig();
            PushMediaBarSettings();
        }

        private void OnMediaLayoutOrderChanged(IReadOnlyList<string> order)
        {
            _config.MediaLayoutOrder = new List<string>(TaskbarLayoutCoordinator.NormalizeOrder(order));
            TrySaveConfig();
            PushMediaBarSettings();
        }

        private void OnMediaLyricsEnabledChanged(bool enabled)
        {
            _config.MediaLyricsEnabled = enabled;
            TrySaveConfig();
            PushMediaBarSettings();
        }

        private void OnMediaLyricsBilingualChanged(bool enabled)
        {
            _config.MediaLyricsBilingual = enabled ? (bool?)null : false;
            TrySaveConfig();
            PushMediaBarSettings();
        }

        private void OnMediaLyricsWidthChanged(int widthPx)
        {
            _config.MediaLyricsWidth = Math.Clamp(widthPx, MediaTaskbarWindow.MinLyricsWidthDip, MediaTaskbarWindow.MaxLyricsWidthDip);
            ScheduleConfigSave();
            PushMediaBarSettings();
        }

        private void OnMediaLyricsScrollModeChanged(int idx)
        {
            _config.MediaLyricsScrollMode = idx == 1 ? LyricsScrollMode.Bounce : LyricsScrollMode.Loop;
            TrySaveConfig();
            PushMediaBarSettings();
        }

        private void OnMediaTitleScrollModeChanged(int idx)
        {
            _config.MediaTitleScrollMode = idx == 1 ? LyricsScrollMode.Bounce : LyricsScrollMode.Loop;
            TrySaveConfig();
            PushMediaBarSettings();
        }

        private void OnMediaLocalLyricsDirChanged(string dir)
        {
            _config.MediaLocalLyricsDir = dir ?? "";
            TrySaveConfig();
            _media?.UpdateSettings(_config.MediaLocalLyricsDir, _config.MediaLyricsOnline != false, _config.MediaLyricsOffsetMs ?? 0);
        }

        private static string BrowseFolderForLyrics(string currentDir)
        {
            try
            {
                var dlg = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = Loc.T("settings.media.lyrics.local-dir.pick-title"),
                };
                if (!string.IsNullOrWhiteSpace(currentDir) && Directory.Exists(currentDir))
                    dlg.InitialDirectory = currentDir;
                if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
                    return dlg.FolderName.Trim();
            }
            catch (Exception ex)
            {
                Logger.Warn($"開啟本地音樂資料夾選擇器失敗: {ex.Message}");
            }
            return null;
        }

        private void OnMediaLyricsOnlineChanged(bool enabled)
        {
            _config.MediaLyricsOnline = enabled;
            TrySaveConfig();
            _media?.UpdateSettings(_config.MediaLocalLyricsDir ?? "", enabled, _config.MediaLyricsOffsetMs ?? 0);
        }

        private void OnMediaLyricsOffsetChanged(int offsetMs)
        {
            _config.MediaLyricsOffsetMs = Math.Clamp(offsetMs, -2000, 2000);
            ScheduleConfigSave();
            _media?.UpdateSettings(_config.MediaLocalLyricsDir ?? "", _config.MediaLyricsOnline != false, _config.MediaLyricsOffsetMs ?? 0);
        }

        private void ScheduleConfigSave()
        {
            if (_configSaveDebounce == null)
            {
                _configSaveDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _configSaveDebounce.Tick += (s, e) =>
                {
                    _configSaveDebounce.Stop();
                    TrySaveConfig();
                };
            }
            _configSaveDebounce.Stop();
            _configSaveDebounce.Start();
        }

        private HistoryWindow _history;

        /// <summary>監控歷史: one window, re-activated on repeat opens. It only reads the
        /// sampler's minute buckets — it never samples.</summary>
        private void ShowHistory()
        {
            if (_history != null) { _history.Activate(); return; }
            var store = _sampling?.History;
            if (store == null)
            {
                Logger.WarnOnce("history-no-store", "監控歷史：採樣器尚未就緒");
                return;
            }
            store.PurgeOldFiles();
            WpfThemeLoader.EnsureLoaded(_config?.Theme);
            _history = new HistoryWindow(store);
            _history.Closed += (s, e) => _history = null;
            _history.Show();
        }

        // 字體大小: persist + apply. Open popups/windows are recreated per open, so closing them
        // IS the refresh (same rule as the language switch).
        private void OnFontScaleChanged(double scale)
        {
            if (Math.Abs(Typography.Scale - scale) < 0.01) return;
            Typography.Apply(scale);
            _taskbars.SetOverlayLayoutScale((float)scale);
            _config.UiFontScale = Math.Abs(scale - Typography.Normal) < 0.01 ? (double?)null : scale;
            TrySaveConfig();
            CloseDetail();
            _mediaFlyout?.Hide();
            PushMediaBarSettings();
            ScheduleSpacerRefreshAfterMonitorResize();
            bool reopenSettings = _settings != null;
            _settings?.Dispose();
            _settings = null;
            UI.SystemUi.SettingsUi.OnWindowClosed();
            CloseMenuHost();                     // rebuilt with the new metrics on the next open
            Logger.Info($"字體大小切換為 {scale:0.00}");
            if (reopenSettings)
                Dispatcher.BeginInvoke(new Action(() => ShowSettings(0)));
        }
        // 设置 外观 → 紧凑模式 (or the right-click menu's checkable item): persist (null =
        // off — only the enabled state is written) and hand the flip to the taskbar thread,
        // whose WM_APP_SET_METRICS resize re-lays the overlay out at once (cells, row pitch
        // and insets all change — in the floating form the card narrows with them). The
        // transient flyout is dropped like a placement change: its anchor column's centre
        // just moved. Pinned windows are user-placed and stay.
        private void OnCompactLayoutChanged(bool on)
        {
            _config.CompactLayout = on ? true : (bool?)null;
            TrySaveConfig();
            CloseDetail();
            _taskbars.SetCompactLayout(on);
            _mediaBar?.RequestLayoutRefresh();
            ScheduleSpacerRefreshAfterMonitorResize();
            UI.SystemUi.SettingsUi.RefreshLive();
        }

        private void OnIconLabelsChanged(bool on)
        {
            _config.IconLabels = on ? true : (bool?)null;
            TrySaveConfig();
            CloseDetail();
            _taskbars.SetIconLabels(on);
            _mediaBar?.RequestLayoutRefresh();
            ScheduleSpacerRefreshAfterMonitorResize();
            UI.SystemUi.SettingsUi.RefreshLive();
        }

        private void ScheduleSpacerRefreshAfterMonitorResize()
        {
            if (EffectiveMonitorZone() != TaskbarAnchorZone.RightOfStart) return;
            foreach (int delayMs in new[] { 180, 650 })
            {
                var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
                t.Tick += (s, e) =>
                {
                    t.Stop();
                    if (_stopping) return;
                    _taskbarSpacer?.SetRightOfStartWidthDip(
                        TaskbarLayoutCoordinator.ComputeRightOfStartSpacerDip(BuildLayoutConfigSnapshot()));
                };
                t.Start();
            }
        }

        private void OnShowSeparatorsChanged(bool on)
        {
            _config.ShowSeparators = on ? true : (bool?)null;
            TrySaveConfig();
            _taskbars.SetShowSeparators(on);
            PushMediaBarSettings();
            ScheduleSpacerRefreshAfterMonitorResize();
            Logger.Info($"显示分割线{(on ? "开启" : "关闭")}——重绘所有覆盖层");
        }

        // CPU 任务栏显示 (使用率 / 温度) 的舊入口已移除——溫度是 CPU 圖磚的第二列，由
        // 設定 → 外觀 → 項目順序 的「CPU」那一列控制（CpuTaskbarContent 只剩 yaml 遷移用）。

        // 界面语言 (right-click menu → 语言): persist, then let the next window/menu rebuild
        // translated. Open popups/windows are closed rather than re-labelled in place — they
        // are recreated per open by design, so closing IS the refresh.
        private void OnLanguageChanged(Loc.Lang lang)
        {
            if (Loc.Current == lang) return;
            Loc.Current = lang;
            _config.UiLanguage = lang == Loc.Lang.ZhCn ? null : Loc.Code(lang);
            TrySaveConfig();
            CloseDetail();
            _mediaFlyout?.Dispose();
            _mediaFlyout = null;
            bool reopenSettings = _settings != null;
            _settings?.Dispose();
            _settings = null;
            UI.SystemUi.SettingsUi.OnWindowClosed();
            CloseMenuHost();                     // rebuilt (translated) on the next right-click
            _taskbars.RedrawAll();               // the overlay labels are baked into the draw pass
            PushMediaBarSettings();
            PushTaskbarTweaksSettings();
            Logger.Info($"界面语言切换为 {Loc.Code(lang)}");
            if (reopenSettings)
                Dispatcher.BeginInvoke(new Action(() => ShowSettings(0)));
        }

        private void OnItemOrderChanged(IReadOnlyList<int> order)
        {
            var normalized = TaskbarWindow.NormalizeItemOrder(order);
            _config.ItemOrder = TaskbarWindow.IsDefaultItemOrder(normalized) ? null : new List<int>(normalized);
            TrySaveConfig();
            CloseDetail();
            _taskbars.SetItemOrder(normalized);
            ScheduleSpacerRefreshAfterMonitorResize();
        }

        // ---------- 獨立項目 (溫度 / 顯存 rows as their own orderable slots) ----------

        /// <summary>
        /// The item list the overlay actually uses. Legacy configs expressed "show the GPU
        /// temperature instead of its utilization" through GpuTaskbarContent / CpuTaskbarContent;
        /// those modes are now just extra SLOTS (5 CPU 溫度, 6 GPU 溫度, 7 GPU 顯存), so a legacy
        /// yaml keeps working without rewriting the user's file: the mode is folded into the
        /// order the first time the app reads it.
        /// </summary>
        private List<int> EffectiveItemOrder()
        {
            var order = _config.ItemOrder != null
                ? new List<int>(_config.ItemOrder)
                : new List<int>(TaskbarWindow.StandardItemOrder);

            // CPU: 溫度 replaces the utilization row in the old model → becomes its own slot.
            if (_config.CpuTaskbarContent == CpuTaskbarContent.Temperature)
            {
                int at = order.IndexOf(0);
                if (at >= 0 && !order.Contains(5)) order[at] = 5;
                else if (!order.Contains(5)) order.Add(5);
            }

            // GPU: 溫度 / 显存 / 两者 → their own slot(s) next to the utilization row.
            switch (_config.GpuTaskbarContent)
            {
                case GpuTaskbarContent.Temperature:
                    {
                        int at = order.IndexOf(3);
                        if (at >= 0 && !order.Contains(6)) order[at] = 6;
                        else if (!order.Contains(6)) order.Add(6);
                        break;
                    }
                case GpuTaskbarContent.Both:
                    if (!order.Contains(6))
                    {
                        int at = order.IndexOf(3);
                        order.Insert(at >= 0 ? at + 1 : order.Count, 6);
                    }
                    break;
                case GpuTaskbarContent.Vram:
                    {
                        int at = order.IndexOf(3);
                        if (at >= 0 && !order.Contains(7)) order[at] = 7;
                        else if (!order.Contains(7)) order.Add(7);
                        break;
                    }
            }
            return PairWithAnchors(order);
        }

        // The overlay packs the order TWO ROWS PER CELL, so adjacency IS the pairing: an item that
        // lands right after another shares its cell and stacks underneath it. 溫度 (5) therefore
        // has to sit directly after CPU 使用率 (0), and GPU 溫度 (6) / 显存 (7) directly after GPU
        // 使用率 (3) — the report 「你應該將溫度和 cpu 或 gpu 的佔用上下共同一格」. The stored order
        // comes from the settings page's drag list, which lets a user drop 溫度 anywhere, so this
        // normalises it on every read instead of trusting the file. An attached slot whose anchor
        // row is switched off keeps its place in the list (its metric's mask bit hides it anyway);
        // dropping it would make it unreachable from the settings list.
        private static List<int> PairWithAnchors(List<int> order)
        {
            int[] attached = { 5, 6, 7 };
            bool anyAttached = false;
            foreach (int slot in attached)
                if (order.Contains(slot)) anyAttached = true;
            if (!anyAttached) return order;

            var paired = new List<int>(order.Count + 3);
            foreach (int slot in order)
            {
                if (Array.IndexOf(attached, slot) >= 0) continue;   // re-inserted under its anchor
                paired.Add(slot);
                if (slot == 0 && order.Contains(5)) paired.Add(5);
                if (slot == 3)
                {
                    if (order.Contains(6)) paired.Add(6);
                    if (order.Contains(7)) paired.Add(7);
                }
            }
            foreach (int slot in attached)
                if (order.Contains(slot) && !paired.Contains(slot)) paired.Add(slot);
            return paired;
        }

        // Closes the right-click menu (its MenuFlyout island) before something that
        // changes the menu's content or the overlay's form: a language/layout switch, or a metric
        // being switched off.
        //
        // The entry list itself is rebuilt on every open (BuildTaskbarMenu), so this is only about
        // not leaving a live flyout hanging over a layout that just moved under it.
        private void CloseMenuHost()
        {
            _systemMenu?.Hide();
        }

        // 设置 外观 → 悬浮模式 (or the right-click menu's checkable item): persist (null =
        // off — only the enabled state is written) and hand the flip to the taskbar thread,
        // which rebuilds the overlay window in its other form (top-level card widget instead
        // of a taskbar child, or back). That also moves the flyout's anchor, so drop the
        // transient popup; pinned windows are user-placed and stay. The saved home
        // (FloatingX/Y) rides along, so turning the mode back on restores where the user
        // last dragged the widget. An open settings window is synced back — a no-op when
        // the change came from there.
        private void OnFloatingModeChanged(bool on)
        {
            _config.FloatingMode = on ? true : (bool?)null;
            TrySaveConfig();
            CloseDetail();
            _taskbars.SetFloatingMode(on, _config.FloatingX, _config.FloatingY);
            PushMediaBarSettings();
            UI.SystemUi.SettingsUi.RefreshLive();
        }

        // 设置 外观 → 悬浮模式 → 置顶显示 (or the right-click menu's checkable item): persist
        // (null = on, the default — only the disabled state is written). No rebuild: the
        // widget just changes z-order band, and the taskbar thread verifies + re-asserts the
        // promotion (the foreground lock can eat it).
        private void OnFloatingTopmostChanged(bool on)
        {
            _config.FloatingTopmost = on ? (bool?)null : false;
            TrySaveConfig();
            _taskbars.SetFloatingTopmost(on);
            UI.SystemUi.SettingsUi.RefreshLive();
        }

        private void OnFloatingAllowOutOfBoundsChanged(bool on)
        {
            _config.FloatingAllowOutOfBounds = on ? true : (bool?)null;
            TrySaveConfig();
            _taskbars.SetFloatingAllowOutOfBounds(on);
        }

        // 设置 外观 → 悬浮模式 → 贴边隐藏 (or the right-click menu's checkable item): persist
        // (null = off, the default — only the enabled state is written) and hand it to the
        // taskbar thread, which re-derives the dock from the home position — ON slides a
        // home-at-edge widget out at once, OFF slides a hidden/peeked one back home. The
        // dock itself is derived state (a home within the snap distance of a 左/右/上 work
        // edge), so nothing but the switch is stored.
        private void OnFloatingEdgeHideChanged(bool on)
        {
            _config.FloatingEdgeHide = on ? true : (bool?)null;
            TrySaveConfig();
            _taskbars.SetFloatingEdgeHide(on);
            UI.SystemUi.SettingsUi.RefreshLive();
        }

        // 设置 外观 → 悬浮模式 → 全屏时隐藏 (or the right-click menu's checkable item):
        // persist (null = on, the default — only the disabled state is written) and hand it
        // to the taskbar thread, whose probe runs at once — ON with a fullscreen foreground
        // hides the widget immediately, OFF restores it no matter what is on screen. The
        // fullscreen state itself is derived live by the tick; only the switch is stored.
        private void OnFloatingFullscreenHideChanged(bool on)
        {
            _config.FloatingFullscreenHide = on ? (bool?)null : false;
            TrySaveConfig();
            _taskbars.SetFloatingFullscreenHide(on);
            UI.SystemUi.SettingsUi.RefreshLive();
        }

        // 设置 外观 → 悬浮模式 → 透明度: applied LIVE (a plain re-tint on the taskbar thread —
        // the widget must follow the thumb, so no debounce on the visual), but persisted
        // debounced: the slider reports per step and every step would rewrite settings.yaml
        // (the Clash text boxes debounce for the same reason — only the write is delayed
        // here, not the effect). null = 不透明 (only a non-default value is written).
        // Settings-page only: a percent slider has no right-click-menu shape.
        private void OnFloatingOpacityChanged(double opacity)
        {
            _taskbars.SetFloatingOpacity(opacity);
            _config.FloatingOpacity = opacity < 0.999 ? opacity : (double?)null;
            if (_configSaveDebounce == null)
            {
                _configSaveDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _configSaveDebounce.Tick += (s, e) =>
                {
                    _configSaveDebounce.Stop();
                    TrySaveConfig();
                };
            }
            _configSaveDebounce.Stop();
            _configSaveDebounce.Start();
        }

        // The 透明度 slider's yaml-write debounce (see OnFloatingOpacityChanged). A fired
        // timer outlives the settings window on purpose: the last dragged value still lands.
        private DispatcherTimer _configSaveDebounce;

        // ---------- 设置: 开机自启动 / 主题 / 采样间隔 ----------

        // The scheduled task itself is the auto-start state (nothing in settings.yaml):
        // create/delete it on toggle; on a schtasks failure snap the toggle back to the
        // real state.
        private void OnAutoStartChanged(bool on)
        {
            if (StartupTask.SetEnabled(on)) return;
            UI.SystemUi.SettingsUi.RefreshLive();
        }

        // 主题 combo: 0=跟随系统 (yaml null — the ThemeManager tracks the system theme
        // live) 1=浅色 2=深色. Persisted + pushed to the ThemeManager; the
        // ActualApplicationThemeChanged hook in OnStartup repaints open detail windows.
        private void OnThemeChanged(int index)
        {
            _config.Theme = index == 1 ? AppThemeSetting.Light
                          : index == 2 ? AppThemeSetting.Dark
                          : (AppThemeSetting?)null;
            TrySaveConfig();
            ApplyThemeSetting();
        }

        private void ApplyThemeSetting()
        {
            if (WpfThemeLoader.IsLoaded)
            {
                WpfThemeLoader.ApplyTheme(_config?.Theme);
            }
            OnEffectiveThemeChanged();
        }

        private void OnEffectiveThemeChanged()
        {
            bool dark = IsAppDark();
            _taskbars?.SetFloatingDark(dark);
            if (_winUiTouched)
            {
                ApplyWinUiTheme(dark);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ApplyWinUiTheme(bool dark)
        {
            if (!UI.SystemUi.WinUi.IsReady) return;
            UI.SystemUi.FluentStyle.SetTheme(!dark, UI.SystemUi.DwmMaterial.IsBackdropSupported);
            _detail?.ApplyTheme();
            _mediaFlyout?.RefreshTheme();
            foreach (var w in _pinned) w.ApplyTheme();
        }

        private bool IsAppDark() =>
            _config?.Theme == AppThemeSetting.Dark ? true
            : _config?.Theme == AppThemeSetting.Light ? false
            : ReadSystemIsDark();

        private static bool ReadSystemIsDark()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(
                           @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    return !(key?.GetValue("AppsUseLightTheme") is int v && v != 0);
                }
            }
            catch
            {
                return true;
            }
        }

        private static int ThemeIndexOf(AppThemeSetting? theme)
            => theme == AppThemeSetting.Light ? 1 : theme == AppThemeSetting.Dark ? 2 : 0;

        // 采样间隔 combo: persist (1000ms stays implicit in the yaml) and re-arm the
        // taskbar overlay's timer.
        private void OnSampleIntervalChanged(int ms)
        {
            _config.SampleIntervalMs = ms == 1000 ? (int?)null : ms;
            TrySaveConfig();
            _taskbars.SetSampleInterval(ms);
        }

        // 合并相同程序 toggle: persist (null = on, the default — only the disabled state
        // is written) and push to the sampler. Open detail windows pick it up on the next
        // snapshot tick — the per-process lists rebuild every Refresh, so no window needs
        // closing.
        private void OnMergeSamePathChanged(bool on)
        {
            _config.MergeSamePathProcesses = on ? (bool?)null : false;
            TrySaveConfig();
            _taskbars.SetMergeSamePathProcesses(on);
        }

        // ---------- 设置 → 采样 → 磁盘: 显示方式 ----------

        // yaml DiskDisplay ↔ the settings combo index (0=所有磁盘平均 = yaml null, the
        // default — only non-default modes are written; 1=最高利用率 2=特定磁盘).
        private static int DiskDisplayModeIndexOf(AppSettings c)
            => c.DiskDisplay == MetricDisplayMode.Max ? 1 : c.DiskDisplay == MetricDisplayMode.Specific ? 2 : 0;

        // 显示方式 / 特定磁盘 combo changed: persist (null = 平均, the default; the picked
        // PhysicalDrive index is kept even when the mode leaves 特定磁盘, so switching back
        // restores it) and push to the taskbar thread. Open disk windows pick it up on the
        // next snapshot tick — the headline and chart rebuild every Refresh.
        private void OnDiskDisplayChanged(int modeIndex, int diskIndex)
        {
            _config.DiskDisplay = modeIndex == 1 ? MetricDisplayMode.Max
                                : modeIndex == 2 ? MetricDisplayMode.Specific
                                : (MetricDisplayMode?)null;
            _config.DiskDisplayIndex = diskIndex;
            TrySaveConfig();
            _taskbars.SetDiskDisplay(modeIndex, diskIndex);
        }

        // ---------- 设置 → 采样 → GPU: 显示方式 ----------

        // yaml GpuDisplay ↔ the settings combo index (1=最高利用率 = yaml null, the GPU
        // default — Task Manager's sidebar rule; 0=所有 GPU 平均 2=特定 GPU).
        private static int GpuDisplayModeIndexOf(AppSettings c)
            => c.GpuDisplay == MetricDisplayMode.Average ? 0 : c.GpuDisplay == MetricDisplayMode.Specific ? 2 : 1;

        // GPU 显示方式 / 特定 GPU combo changed — same contract as the disk one above
        // (the picked "GPU N" number is kept when the mode leaves 特定 GPU).
        private void OnGpuDisplayChanged(int modeIndex, int gpuIndex)
        {
            _config.GpuDisplay = modeIndex == 0 ? MetricDisplayMode.Average
                               : modeIndex == 2 ? MetricDisplayMode.Specific
                               : (MetricDisplayMode?)null;
            _config.GpuDisplayIndex = gpuIndex;
            TrySaveConfig();
            _taskbars.SetGpuDisplay(modeIndex, gpuIndex);
        }

        // ---------- 设置 → 采样 → GPU: 任务栏显示 / 温度来源 / 温度单位 ----------

        // yaml GpuTaskbarContent ↔ the 任务栏显示 combo index (0=使用率 = yaml null, the
        // default; 1=温度 2=使用率+温度 3=显存).
        private static int GpuTaskbarContentIndexOf(AppSettings c)
            => c.GpuTaskbarContent == GpuTaskbarContent.Temperature ? 1
               : c.GpuTaskbarContent == GpuTaskbarContent.Both ? 2
               : c.GpuTaskbarContent == GpuTaskbarContent.Vram ? 3 : 0;

        // yaml GpuTempUnit ↔ the 温度单位 combo index (0=摄氏度 = yaml null, the default).
        private static int GpuTempUnitIndexOf(AppSettings c)
            => c.GpuTempUnit == GpuTempUnit.Fahrenheit ? 1 : 0;

        // 任务栏显示 / 温度来源 / 温度单位 combo changed: persist (the pick ≥0 and the
        // unit are KEPT when the content returns to 使用率, so switching back restores
        // them — same keep rule as GpuDisplayIndex) and push to the taskbar thread.
        // SetGpuTempDisplay posts WM_APP_SET_METRICS — unlike 显示方式 — because the row
        // count (and so the overlay's layout width) changes with the content.
        private void OnGpuTaskbarContentChanged(int contentIndex, int tempIndex, bool fahrenheit)
        {
            var content = contentIndex == 1 ? GpuTaskbarContent.Temperature
                        : contentIndex == 2 ? GpuTaskbarContent.Both
                        : contentIndex == 3 ? GpuTaskbarContent.Vram
                        : GpuTaskbarContent.Usage;
            _config.GpuTaskbarContent = content == GpuTaskbarContent.Usage ? (GpuTaskbarContent?)null : content;
            _config.GpuTempIndex = tempIndex >= 0 ? tempIndex : (int?)null;   // -1/absent = 最高温度
            _config.GpuTempUnit = fahrenheit ? GpuTempUnit.Fahrenheit : (GpuTempUnit?)null;
            TrySaveConfig();
            _taskbars.SetGpuTempDisplay(content, tempIndex, fahrenheit);
        }

        // ---------- 设置 → 采样 → 网络: 适配器 ----------

        // The 适配器 combo's items: every non-loopback adapter (virtual ones included —
        // an explicit pick is exactly how the user watches a VPN/vEthernet adapter),
        // sorted by display name. Enumerated HERE on settings open: GetAllNetworkInterfaces()
        // is expensive (~275ms on machines with many virtual adapters), so it must never
        // run on the sampler's per-tick path — a one-time cost per settings open is fine.
        private static List<(string Id, string Label)> EnumerateNetAdapters()
        {
            var adapters = new List<(string Id, string Label)>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    adapters.Add((nic.Id, $"{nic.Description} ({nic.Name})"));
                }
                adapters.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.CurrentCultureIgnoreCase));
            }
            catch (Exception ex) { Logger.Warn("网络适配器枚举失败", ex); }
            return adapters;
        }

        // 适配器 combo changed: persist (null/"" = 自动 — only a pinned pick is written,
        // with its display name for the picker's （未连接） placeholder) and push to the
        // taskbar thread. A pinned adapter that's gone falls back to 自动 inside
        // NetSampler; open network windows follow on the next snapshot tick.
        private void OnNetAdapterChanged(string id, string name)
        {
            _config.NetAdapterId = string.IsNullOrEmpty(id) ? null : id;
            _config.NetAdapterName = string.IsNullOrEmpty(id) ? null : name;
            TrySaveConfig();
            _taskbars.SetNetAdapter(_config.NetAdapterId);
        }

        // Clash/Mihomo integration changed (the switch reports immediately, text edits are
        // debounced by the settings page): persist (enabled null = on — only the disabled
        // state is written; null/"" address = the 127.0.0.1:9090 default, kept across the
        // switch so turning back on restores it) and push to the taskbar thread;
        // ClashSampler's poll thread retargets/idles on the change, and the Network
        // list's "Clash"-tagged rows appear/decay on their own.
        private void OnClashApiChanged(bool enabled, string address, string secret)
        {
            _config.ClashEnabled = enabled ? (bool?)null : false;
            _config.ClashApiAddress = string.IsNullOrWhiteSpace(address) ? null : address.Trim();
            _config.ClashApiSecret = _config.ClashApiAddress == null || string.IsNullOrEmpty(secret)
                ? null : secret;
            TrySaveConfig();
            _taskbars.SetClashApi(enabled, _config.ClashApiAddress, _config.ClashApiSecret);
        }

        // ---------- 设置 → 采样 → 网络: 公网 IP ----------

        // 公网 IP toggle: persist (null = on, the default — only the disabled state is
        // written) and push to the taskbar thread; NetInfoSampler's poll thread drops its
        // cached address and stops BOTH the HTTP lookups and the 公网延迟 ICMP probe, so
        // the Network panel's 公网 IPv4 / 公网延迟 cells go "—" (the v6 row collapses) on
        // the next snapshot tick — and resume immediately when turned back on.
        private void OnPublicIpLookupChanged(bool on)
        {
            _config.PublicIpEnabled = on ? (bool?)null : false;
            TrySaveConfig();
            _taskbars.SetPublicIpLookup(on);
        }

        // ---------- 设置 → 采样: per-metric sampling switches ----------

        // 设置 → 采样 toggles ↔ the SystemSampler mask (one bit per overlay hit slot;
        // a null yaml value means enabled, so only "off" is ever written). The settings
        // page keeps at least one metric on; CPU is the fallback for a hand-edited all-off
        // config, so neither the sampler nor the overlay can receive an empty mask.
        private static int SamplingMaskOf(AppSettings c)
        {
            int mask = 0;
            if (c.CpuSamplingEnabled != false) mask |= SystemSampler.MaskCpu;
            if (c.RamSamplingEnabled != false) mask |= SystemSampler.MaskRam;
            if (c.DiskSamplingEnabled != false) mask |= SystemSampler.MaskDisk;
            if (c.GpuSamplingEnabled != false) mask |= SystemSampler.MaskGpu;
            if (c.NetSamplingEnabled != false) mask |= SystemSampler.MaskNet;
            return mask == 0 ? SystemSampler.MaskCpu : mask;
        }

        // A metric expander's toggle flipped: persist (null = enabled), push the new mask
        // to the taskbar thread (the slot hides and the overlay reflows, its press is
        // suppressed) and close that column's open windows — they have no live data until
        // re-enabled. The Closed handlers do their usual cleanup (unpin mask, idle GC)
        // on the way out.
        private void OnMetricSamplingChanged(int slot, bool on)
        {
            switch (slot)
            {
                case 0: _config.CpuSamplingEnabled = on ? (bool?)null : false; break;
                case 1: _config.RamSamplingEnabled = on ? (bool?)null : false; break;
                case 2: _config.DiskSamplingEnabled = on ? (bool?)null : false; break;
                case 3: _config.GpuSamplingEnabled = on ? (bool?)null : false; break;
                case 4: _config.NetSamplingEnabled = on ? (bool?)null : false; break;
                default: return;
            }
            TrySaveConfig();
            _taskbars.SetMetricSamplingMask(SamplingMaskOf(_config));
            ScheduleSpacerRefreshAfterMonitorResize();
            if (on) return;
            if (_detail?.Column == slot) CloseDetail();
            foreach (var w in _pinned.FindAll(w => w.Column == slot)) w.Close();
        }


    }
}
