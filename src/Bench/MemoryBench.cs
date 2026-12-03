using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Threading;
using FluentMonitor.UI.SystemUi;

namespace FluentMonitor.Bench
{
    /// <summary>The UI actions a bench step may perform. Implemented by <see cref="App"/> because
    /// they must go through the SAME entry points a user's click uses (ToggleDetail for the popup,
    /// ShowSettings for the settings window) — a side road would measure code the user never runs.</summary>
    internal interface IMemoryBenchHost
    {
        /// <summary>Open column 0 when the popup is closed, close it when it is open. False when
        /// there is no overlay window to anchor a popup to.</summary>
        bool BenchToggleDetail();

        /// <summary>Pin or unpin the popup that is currently open (the "hold" scenario keeps it on
        /// screen while an external script flips the system theme).</summary>
        void BenchPinDetail(bool pinned);

        void BenchShowSettings();

        void BenchCloseSettings();

        void BenchQuit();
    }

    /// <summary>
    /// Debug-only measurement driver. With the empty file <c>memory-bench.flag</c> next to the exe —
    /// a file, not a setting and not an environment variable, for the same reason as
    /// <c>memory-trace.flag</c> (gotcha §63: the elevated relaunch does not inherit the parent's
    /// environment) — the app replays one of the scenarios below and exits. Without the flag
    /// <see cref="Enabled"/> is a cached false, so a release build pays one bool and constructs
    /// nothing.
    ///
    /// <para>Scenarios are selected by <c>memory-bench-scenario.txt</c> next to the exe (missing or
    /// unknown = <c>standard</c>):</para>
    /// <list type="bullet">
    /// <item><c>standard</c> — 120 s settle → one popup open/close → 30 s → 30 cycles (1 s open,
    /// 1 s closed) → 60 s → one settings open/close → 30 s → exit. The round-2 baseline.</item>
    /// <item><c>long</c> — 120 s settle → 300 popup cycles with a full sample every 50 → 60 s →
    /// exit, then a forced two-pass collection and one more sample. This is the residual-growth
    /// run: seven points fit a slope, and the last row says how much of it a real GC would take
    /// back.</item>
    /// <item><c>long-smoke</c> — the same shape at 1/30 scale, for checking the harness in three
    /// minutes instead of fifteen.</item>
    /// <item><c>hold</c> — open the popup, pin it and stay up until <c>memory-bench-stop.flag</c>
    /// appears (or a four minute cap), so an external script can flip the system theme with the
    /// window on screen.</item>
    /// <item><c>gdi-base</c>, <c>gdi-noicon</c>, <c>gdi-nomica</c> — 30 s settle then 100 popup
    /// cycles sampled every 50, with nothing suppressed / icons suppressed / the Mica controller
    /// suppressed. Attribution, not a leak verdict: the three slopes differ by what the suppressed
    /// subsystem costs per open.</item>
    /// <item><c>gdi-bare</c> — the same as <c>gdi-base</c> with no page content, so the window +
    /// shell can be measured against the page tree. <c>gdi-check</c> is the 200-cycle form of
    /// <c>gdi-base</c>, used to verify a fix.</item>
    /// <item><c>gdi-iconwork</c> — the icon path on its own: 1000 resolve calls in four batches with
    /// the WinUI icon cache cleared between calls (what a popup pays per icon), no popup at all.</item>
    /// </list>
    ///
    /// <para>Every sample is one CSV row in <c>logs/memory-bench-yyyyMMdd-HHmmss.csv</c>; the UI
    /// heartbeat's worst stall goes to a <c>-beat.txt</c> next to it (task 2 needs it: a GC setting
    /// that lowers memory but adds 20 ms hitches must be visible as such).</para>
    /// </summary>
    internal sealed class MemoryBench
    {
        private const string FlagName = "memory-bench.flag";
        private const string ScenarioFileName = "memory-bench-scenario.txt";
        private const string StopFileName = "memory-bench-stop.flag";
        private const string GcdumpFlagName = "memory-gcdump.flag";

        // The heartbeat samples the UI thread's own timer latency. 20 ms is one frame at 50 Hz: a
        // gap much larger than that is a hitch the user can see, and a stop-the-world GC is the
        // usual cause during a measurement run.
        private const int BeatIntervalMs = 20;
        private const int BeatSlowMs = 50;

        private static bool? _enabled;

        private readonly IMemoryBenchHost _host;
        private readonly List<Step> _steps = new List<Step>();
        private readonly DispatcherTimer _timer;
        private readonly DispatcherTimer _beat;
        private readonly Stopwatch _beatWatch = new Stopwatch();
        private readonly List<Process> _dumps = new List<Process>();
        private readonly DateTime _started = DateTime.UtcNow;
        private Plan _plan;
        private StreamWriter _csv;
        private string _csvPath;
        private int _index;
        private DateTime _nextAt;
        private bool _finished;
        private long _lastBeatMs;
        private long _maxGapMs;
        private int _beatTicks;
        private int _slowGaps;

        // Where the slow gaps happened (milliseconds since the first beat), so a 600ms hitch can be
        // told apart from a snapshot that stopped the UI thread itself.
        private readonly System.Collections.Generic.List<long> _slowMarks = new System.Collections.Generic.List<long>();

        private List<string> _iconPaths;
        private int _iconIndex;
        private Microsoft.UI.Xaml.Window _probeWindow;
        private DateTime _lastHoldLog = DateTime.UtcNow;

        /// <summary>True when <c>memory-bench.flag</c> sits next to the exe. Looked up once — the
        /// normal state is a missing file, and then every caller pays one cached bool.</summary>
        internal static bool Enabled
        {
            get
            {
                if (_enabled.HasValue)
                {
                    return _enabled.Value;
                }

                bool on = false;
                try
                {
                    on = File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, FlagName));
                }
                catch
                {
                }

                _enabled = on;
                return on;
            }
        }

        private MemoryBench(IMemoryBenchHost host, Plan plan)
        {
            _host = host;
            _plan = plan;
            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(200),
            };
            _timer.Tick += OnTick;

            // Highest priority on purpose: this timer measures how long the UI thread was NOT
            // available, so anything queued ahead of it would be misread as a GC pause.
            _beat = new DispatcherTimer(DispatcherPriority.Send)
            {
                Interval = TimeSpan.FromMilliseconds(BeatIntervalMs),
            };
            _beat.Tick += OnBeat;
        }

        /// <summary>Run the sequence once. Returns immediately; a dispatcher timer drives the steps
        /// so the UI thread stays responsive (a blocked UI thread would change every number).</summary>
        internal static void Start(IMemoryBenchHost host)
        {
            if (host == null || !Enabled)
            {
                return;
            }

            new MemoryBench(host, ResolveScenario()).Run();
        }

        private static Plan ResolveScenario()
        {
            string name = "standard";
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ScenarioFileName);
                if (File.Exists(path))
                {
                    name = File.ReadAllText(path).Trim().ToLowerInvariant();
                }
            }
            catch
            {
            }

            bool gcdump = false;
            try
            {
                gcdump = File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, GcdumpFlagName));
            }
            catch
            {
            }

            var plan = new Plan { Name = name };
            switch (name)
            {
                case "long":
                    plan.Cycles = 300;
                    plan.SampleEvery = 50;
                    plan.Settings = false;
                    plan.ForcedCollect = true;
                    plan.ExpectedSamples = 12;
                    plan.Gcdump = gcdump;
                    break;

                case "long-smoke":
                    plan.SettleMs = 20000;
                    plan.Cycles = 8;
                    plan.SampleEvery = 4;
                    plan.AfterFirstOpenMs = 5000;
                    plan.AfterCyclesMs = 10000;
                    plan.Settings = false;
                    plan.AfterSettingsMs = 0;
                    plan.ExpectedSamples = 8;
                    break;

                case "gdi-base":
                case "gdi-noicon":
                case "gdi-nomica":
                case "gdi-bare":
                    // Attribution runs: short settle, 100 cycles, two slope points. Same shape for
                    // all of them so the slopes subtract cleanly.
                    plan.SettleMs = 30000;
                    plan.SettleTag = "稳定30秒";
                    plan.Cycles = 100;
                    plan.SampleEvery = 50;
                    plan.AfterFirstOpenMs = 5000;
                    plan.AfterCyclesMs = 10000;
                    plan.Settings = false;
                    plan.AfterSettingsMs = 0;
                    plan.ExpectedSamples = 7;
                    plan.Icons = name != "gdi-noicon";
                    plan.Mica = name != "gdi-nomica";
                    plan.Pages = name != "gdi-bare";
                    break;

                case "gdi-check":
                    // Gate-1 verification: 200 cycles in the same shape, sampled every 50.
                    plan.SettleMs = 30000;
                    plan.SettleTag = "稳定30秒";
                    plan.Cycles = 200;
                    plan.SampleEvery = 50;
                    plan.AfterFirstOpenMs = 5000;
                    plan.AfterCyclesMs = 10000;
                    plan.Settings = false;
                    plan.AfterSettingsMs = 0;
                    plan.ExpectedSamples = 9;
                    break;

                case "gdi-window":
                case "gdi-wincontent":
                    // Micro-benchmark of WinUI itself, outside the popup: create and close N bare
                    // windows (gdi-window), or keep one window and swap its content N times
                    // (gdi-wincontent). Whichever leaks tells us whether the cost is the window or
                    // the XAML tree, and whether any app-side change can reach it at all.
                    plan.SettleMs = 20000;
                    plan.SettleTag = "稳定20秒";
                    plan.WindowWork = 100;
                    plan.ReuseProbeWindow = name == "gdi-wincontent";
                    plan.SingleOpenFirst = false;
                    plan.Cycles = 0;
                    plan.Settings = false;
                    plan.AfterSettingsMs = 0;
                    plan.ExpectedSamples = 7;
                    break;

                case "gdi-iconwork":
                    // The icon path alone: no popup, no window, no material.
                    plan.SettleMs = 30000;
                    plan.SettleTag = "稳定30秒";
                    plan.IconWork = 1000;
                    plan.SingleOpenFirst = false;
                    plan.Cycles = 0;
                    plan.Settings = false;
                    plan.AfterSettingsMs = 0;
                    plan.ExpectedSamples = 7;
                    break;

                case "settle":
                    // No popup at all: the idle steady state only, so the runtimeconfig knobs can be
                    // compared without any open/close test (round 3, user directive m01436).
                    plan.SettleOnly = true;
                    plan.Settings = false;
                    plan.AfterSettingsMs = 0;
                    plan.ExpectedSamples = 2;
                    break;

                case "open-once":
                    // One popup, nothing else: the cost of the FIRST open (the 详情浮窗/详情1次 sample
                    // pair plus the log line "詳情浮窗首次建構 Nms"), with no open/close stress test.
                    plan.SettleMs = 15000;
                    plan.SettleTag = "稳定15秒";
                    plan.AfterFirstOpenMs = 3000;
                    plan.Cycles = 0;
                    plan.Settings = false;
                    plan.AfterSettingsMs = 0;
                    plan.AfterCyclesMs = 10000;
                    plan.ExpectedSamples = 5;
                    break;

                case "reuse3":
                    // Option A verification (2026-11-30): the first open builds the window, the next
                    // three opens reuse the parked one. The three "开合N次" samples are taken after
                    // the close, so a flat line proves the per-open residue is gone (the destroyed
                    // window left ~8.4 MB, 128 handles and 11 threads per open: 18 opens = +151 MB).
                    plan.SettleMs = 15000;
                    plan.SettleTag = "稳定15秒";
                    plan.Cycles = 3;
                    plan.SampleEvery = 1;
                    plan.OpenDwellMs = 3000;
                    plan.ClosedDwellMs = 3000;
                    plan.Settings = false;
                    plan.AfterSettingsMs = 0;
                    plan.AfterCyclesMs = 45000;
                    plan.ExpectedSamples = 8;
                    break;

                case "reuse6":
                    // Same as reuse3 with twice the cycles so the per-open slope has four points to
                    // fit instead of one. Paired with memory-no-park.flag (BenchSwitches.NoPark) this
                    // is the A/B: hide-and-reuse against destroy-and-rebuild on the same binary.
                    plan.SettleMs = 15000;
                    plan.SettleTag = "稳定15秒";
                    plan.Cycles = 6;
                    plan.SampleEvery = 1;
                    plan.OpenDwellMs = 3000;
                    plan.ClosedDwellMs = 3000;
                    plan.Settings = false;
                    plan.AfterSettingsMs = 0;
                    plan.AfterCyclesMs = 45000;
                    plan.ExpectedSamples = 11;
                    break;

                case "hold":
                    plan.SettleMs = 15000;
                    plan.Hold = true;
                    plan.Settings = false;
                    plan.AfterSettingsMs = 0;
                    plan.ExpectedSamples = 2;
                    break;

                default:
                    name = "standard";
                    plan.Name = name;
                    plan.ExpectedSamples = 8;
                    break;
            }

            plan.SingleOpenFirst = !plan.Hold;
            return plan;
        }

        private void Run()
        {
            BenchSwitches.SuppressIcons = !_plan.Icons;
            BenchSwitches.SuppressMica = !_plan.Mica;
            BenchSwitches.SuppressPages = !_plan.Pages;
            BuildSteps();
            if (_steps.Count == 0)
            {
                return;
            }

            try
            {
                string dir = Logger.LogsDirectory;
                if (!string.IsNullOrEmpty(dir))
                {
                    _csvPath = Path.Combine(
                        dir,
                        "memory-bench-" + _started.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".csv");
                    _csv = new StreamWriter(_csvPath, append: false, encoding: new UTF8Encoding(false))
                    {
                        AutoFlush = true,
                    };
                    _csv.WriteLine(
                        "elapsed_s,tag,private_ws_bytes,ws_bytes,private_bytes,managed_heap_bytes,"
                        + "managed_committed_bytes,gen0_bytes,gen1_bytes,gen2_bytes,loh_bytes,poh_bytes,"
                        + "gc0,gc1,gc2,assemblies,memory_only_assemblies,native_modules,native_module_bytes,native_top5,"
                        + "handles,gdi_objects,user_objects,threads,top_windows,visible_windows,window_classes,"
                        + "alive_objects,alive_kinds,created_objects,released_objects");
                    Logger.Info("memory-bench：开始量测，场景=" + _plan.Name + "，CSV=" + _csvPath);
                }
                else
                {
                    Logger.Warn("memory-bench：log 目录不可写，只写事件日志，不产出 CSV");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("memory-bench：无法建立 CSV，继续只写事件日志", ex);
            }

            Snapshot("量测开始");
            _index = 0;
            _nextAt = DateTime.UtcNow.AddMilliseconds(_steps[0].DelayMs);
            _beatWatch.Start();
            _lastBeatMs = _beatWatch.ElapsedMilliseconds;
            _beat.Start();
            _timer.Start();
        }

        private void BuildSteps()
        {
            if (_plan.SettleOnly)
            {
                _steps.Add(Step.After(_plan.SettleMs, "结束"));
                _steps.Add(Step.Do(0, null, _host.BenchQuit));
                return;
            }

            // Settle: startup is over, the overlay is up, the prewarm has been collected.
            _steps.Add(Step.After(_plan.SettleMs, _plan.SettleTag));

            if (_plan.WindowWork > 0)
            {
                int batch = Math.Max(1, _plan.WindowWork / 4);
                for (int done = batch; done <= _plan.WindowWork; done += batch)
                {
                    int count = batch;
                    int reached = done;
                    _steps.Add(Step.Do(0, "窗口" + reached.ToString(CultureInfo.InvariantCulture), () => WindowWorkBatch(count)));
                }
                _steps.Add(Step.Do(0, null, CloseProbeWindow));
                _steps.Add(Step.After(0, "结束"));
                _steps.Add(Step.Do(0, null, _host.BenchQuit));
                return;
            }

            if (_plan.IconWork > 0)
            {
                BuildIconPaths();
                int batch = Math.Max(1, _plan.IconWork / 4);
                for (int done = batch; done <= _plan.IconWork; done += batch)
                {
                    int count = batch;
                    int reached = done;
                    _steps.Add(Step.Do(0, "图标" + reached.ToString(CultureInfo.InvariantCulture), () => IconWorkBatch(count)));
                }
                _steps.Add(Step.After(0, "结束"));
                _steps.Add(Step.Do(0, null, _host.BenchQuit));
                return;
            }

            if (_plan.Hold)
            {
                // Open and PIN: an unpinned popup dismisses itself as soon as another window gets
                // focus, and the theme capture has to focus the Settings window next to it.
                _steps.Add(Step.Do(0, null, () =>
                {
                    _host.BenchToggleDetail();
                    _host.BenchPinDetail(true);
                }));
                _steps.Add(Step.After(_plan.HoldMs, "保持结束"));
                _steps.Add(Step.Do(0, null, _host.BenchQuit));
                return;
            }

            if (_plan.SingleOpenFirst)
            {
                // One real open/close before the loop: the cost of the first popup, isolated.
                _steps.Add(Step.Do(0, "详情浮窗", () => { _host.BenchToggleDetail(); }));
                _steps.Add(Step.Do(_plan.OpenDwellMs, "详情1次", () => { _host.BenchToggleDetail(); }));
                _steps.Add(Step.After(_plan.AfterFirstOpenMs, null));
            }

            if (_plan.Gcdump)
            {
                _steps.Add(Step.Do(2000, null, () => MaybeGcdump("c0")));
            }

            // The cycle loop: every open/close goes through the overlay's own toggle path, so this
            // is the leak slope of the real popup.
            for (int i = 1; i <= _plan.Cycles; i++)
            {
                int cycle = i;
                _steps.Add(Step.Do(0, null, () => { _host.BenchToggleDetail(); }));
                _steps.Add(Step.Do(_plan.OpenDwellMs, null, () => { _host.BenchToggleDetail(); }));

                bool sample = _plan.SampleEvery > 0 && cycle % _plan.SampleEvery == 0;
                _steps.Add(Step.After(_plan.ClosedDwellMs, sample ? ("开合" + cycle.ToString(CultureInfo.InvariantCulture) + "次") : null));

                if (sample && _plan.Gcdump && (cycle == 150 || cycle == 300))
                {
                    string tag = "c" + cycle.ToString(CultureInfo.InvariantCulture);
                    _steps.Add(Step.Do(2000, null, () => MaybeGcdump(tag)));
                }
            }

            // Sampled BEFORE the idle wait: an idle wait lets ScheduleIdleTrim collect, which would
            // hide the popup's own residue behind a GC.
            if (_plan.SampleEvery <= 0 && _plan.Cycles > 0)
            {
                _steps.Add(Step.After(0, "详情30次"));
            }

            // Standard keeps its historic tags (round-2 CSVs must stay comparable); only the long
            // run names this point, because there it is a measurement, not a pause.
            _steps.Add(Step.After(_plan.AfterCyclesMs, _plan.ForcedCollect ? "长测结束" : null));
            if (_plan.ForcedCollect)
            {
                // BENCH ONLY (gotchas §20 forbids this on a normal path): what survives Dispose and
                // two full collections is the native side, not the managed side.
                _steps.Add(Step.Do(0, null, () => InstanceTracker.ForceCollectAndReport("长测结束")));
                _steps.Add(Step.After(3000, "GC后"));
            }

            if (_plan.Settings)
            {
                _steps.Add(Step.Do(0, "设置窗口打开", _host.BenchShowSettings));
                _steps.Add(Step.Do(_plan.SettingsDwellMs, "设置窗口关闭", _host.BenchCloseSettings));
                _steps.Add(Step.After(_plan.AfterSettingsMs, _plan.ForcedCollect ? null : "结束"));
            }
            else if (!_plan.ForcedCollect)
            {
                _steps.Add(Step.After(0, "结束"));
            }

            _steps.Add(Step.Do(0, null, _host.BenchQuit));
        }

        /// <summary>Bare WinUI windows, with nothing from this app in them: the smallest thing that
        /// can be measured. Either a new window per iteration (and closed again) or one window whose
        /// content is replaced — the two shapes the popup has had historically.</summary>
        private void WindowWorkBatch(int count)
        {
            try
            {
                WinUi.EnsureStarted();
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("bench-winui-start", "bench：WinUI 启动失败", ex);
                return;
            }

            for (int i = 0; i < count; i++)
            {
                try
                {
                    if (_plan.ReuseProbeWindow)
                    {
                        if (_probeWindow == null)
                        {
                            _probeWindow = new Microsoft.UI.Xaml.Window();
                            _probeWindow.Activate();
                        }

                        _probeWindow.Content = null;
                        _probeWindow.Content = new Microsoft.UI.Xaml.Controls.Grid();
                    }
                    else
                    {
                        var window = new Microsoft.UI.Xaml.Window();
                        window.Content = new Microsoft.UI.Xaml.Controls.Grid();
                        window.Activate();
                        window.Close();
                    }
                }
                catch (Exception ex)
                {
                    Logger.WarnOnce("bench-window-work", "bench：WinUI 窗口操作失败", ex);
                }
            }
        }

        private void CloseProbeWindow()
        {
            var window = _probeWindow;
            _probeWindow = null;
            if (window == null)
            {
                return;
            }

            try
            {
                window.Close();
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("bench-window-close", "bench：关闭探测窗口失败", ex);
            }
        }

        /// <summary>Distinct exe paths of the processes that are running now: the same population the
        /// popup's process list resolves icons for.</summary>
        private void BuildIconPaths()
        {
            _iconPaths = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (Process process in Process.GetProcesses())
                {
                    try
                    {
                        string path = process.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(path) && seen.Add(path))
                            _iconPaths.Add(path);
                    }
                    catch
                    {
                        // A process we may not inspect; the popup's list skips those too.
                    }
                    finally
                    {
                        process.Dispose();
                    }

                    if (_iconPaths.Count >= 40)
                        break;
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("bench-icon-paths", "bench：列出进程失败", ex);
            }

            Logger.Info("memory-bench：图标负载使用 " + _iconPaths.Count.ToString(CultureInfo.InvariantCulture) + " 个进程路径");
        }

        /// <summary>One batch of the icon path exactly as the popup pays it: the WinUI icon cache is
        /// cleared between calls so every call re-creates the WinUI image from the cached PNG, and the
        /// WPF side resolves through the same LRU the popup uses.</summary>
        private void IconWorkBatch(int count)
        {
            if (_iconPaths == null || _iconPaths.Count == 0)
                return;

            for (int i = 0; i < count; i++)
            {
                string path = _iconPaths[_iconIndex++ % _iconPaths.Count];
                DetailProcessIconBridge.ClearWinUiIcons();
                try
                {
                    DetailProcessIconBridge.Resolve(path);
                }
                catch (Exception ex)
                {
                    Logger.WarnOnce("bench-icon-work", "bench：图标解析失败", ex);
                }
            }
        }

        private void OnTick(object sender, EventArgs e)
        {
            if (_finished)
            {
                return;
            }

            if (_plan.Hold)
            {
                if (File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, StopFileName)))
                {
                    Logger.Info("memory-bench：看到 memory-bench-stop.flag，结束保持");
                    Finish();
                    return;
                }

                if ((DateTime.UtcNow - _lastHoldLog).TotalSeconds >= 15)
                {
                    _lastHoldLog = DateTime.UtcNow;
                    Logger.Info("memory-bench：保持中，已 " + ((DateTime.UtcNow - _started).TotalSeconds).ToString("F0", CultureInfo.InvariantCulture) + "s");
                }
            }

            if (DateTime.UtcNow < _nextAt)
            {
                return;
            }

            Step step = _steps[_index];
            string tag = step.Tag;
            if (step.Action != null)
            {
                try
                {
                    step.Action();
                }
                catch (Exception ex)
                {
                    Logger.Warn("memory-bench：步骤执行失败（" + _index.ToString(CultureInfo.InvariantCulture) + "）", ex);
                }
            }

            _index++;
            if (tag != null)
            {
                Snapshot(tag);
            }

            if (_index >= _steps.Count)
            {
                Finish();
                return;
            }

            _nextAt = DateTime.UtcNow.AddMilliseconds(_steps[_index].DelayMs);
        }

        private void OnBeat(object sender, EventArgs e)
        {
            long now = _beatWatch.ElapsedMilliseconds;
            long gap = now - _lastBeatMs;
            _lastBeatMs = now;
            _beatTicks++;

            // The first tick only measures the timer's own start-up.
            if (_beatTicks == 1)
            {
                return;
            }

            if (gap > _maxGapMs)
            {
                _maxGapMs = gap;
            }

            if (gap > BeatSlowMs)
            {
                _slowGaps++;
                if (_slowMarks.Count < 40)
                {
                    _slowMarks.Add(now);
                }
            }
        }

        private void Snapshot(string tag)
        {
            long t0 = _beatWatch.ElapsedMilliseconds;
            Logger.MemorySnapshot(tag);
            if (_csv == null)
            {
                return;
            }

            try
            {
                Logger.TryCapture(out Logger.MemorySample s);
                InstanceTracker.Capture(out int created, out int released, out int tracked, out int alive, out string aliveKinds);
                double elapsed = (DateTime.UtcNow - _started).TotalSeconds;
                _csv.WriteLine(string.Join(",", new string[]
                {
                    elapsed.ToString("F2", CultureInfo.InvariantCulture),
                    Csv(tag),
                    s.PrivateWorkingSet.ToString(CultureInfo.InvariantCulture),
                    s.WorkingSet.ToString(CultureInfo.InvariantCulture),
                    s.PrivateBytes.ToString(CultureInfo.InvariantCulture),
                    s.ManagedHeap.ToString(CultureInfo.InvariantCulture),
                    s.ManagedCommitted.ToString(CultureInfo.InvariantCulture),
                    s.Gen0.ToString(CultureInfo.InvariantCulture),
                    s.Gen1.ToString(CultureInfo.InvariantCulture),
                    s.Gen2.ToString(CultureInfo.InvariantCulture),
                    s.Loh.ToString(CultureInfo.InvariantCulture),
                    s.Poh.ToString(CultureInfo.InvariantCulture),
                    s.Gc0.ToString(CultureInfo.InvariantCulture),
                    s.Gc1.ToString(CultureInfo.InvariantCulture),
                    s.Gc2.ToString(CultureInfo.InvariantCulture),
                    s.Assemblies.ToString(CultureInfo.InvariantCulture),
                    s.MemoryOnlyAssemblies.ToString(CultureInfo.InvariantCulture),
                    s.NativeModules.ToString(CultureInfo.InvariantCulture),
                    s.NativeModuleBytes.ToString(CultureInfo.InvariantCulture),
                    Csv(s.NativeTop),
                    s.Handles.ToString(CultureInfo.InvariantCulture),
                    s.GdiObjects.ToString(CultureInfo.InvariantCulture),
                    s.UserObjects.ToString(CultureInfo.InvariantCulture),
                    s.Threads.ToString(CultureInfo.InvariantCulture),
                    s.TopWindows.ToString(CultureInfo.InvariantCulture),
                    s.VisibleWindows.ToString(CultureInfo.InvariantCulture),
                    Csv(s.WindowClasses),
                    alive.ToString(CultureInfo.InvariantCulture),
                    Csv(aliveKinds),
                    created.ToString(CultureInfo.InvariantCulture),
                    released.ToString(CultureInfo.InvariantCulture),
                }));
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("memory-bench-csv", "memory-bench：写 CSV 失败", ex);
            }
            finally
            {
                // Process.Modules + EnumWindows cost real time on this thread; say so, otherwise the
                // heartbeat would report the harness as a GC hitch.
                long spent = _beatWatch.ElapsedMilliseconds - t0;
                if (spent >= BeatSlowMs)
                {
                    Logger.Info("memory-bench：快照「" + tag + "」耗时 " + spent.ToString(CultureInfo.InvariantCulture)
                        + "ms（UI 线程被测量本身占用，不是 GC 停顿）");
                }
            }
        }

        private static string Csv(string value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            bool quote = value.IndexOf(',') >= 0 || value.IndexOf('"') >= 0;
            return quote ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        }

        /// <summary>Heap snapshot at one point of the long run (task 1.4). It runs out of process on
        /// purpose: dotnet-gcdump suspends the runtime and walks the heap, and doing that inline
        /// would replace the measurement with the measurement tool's own pause.</summary>
        private void MaybeGcdump(string tag)
        {
            try
            {
                string tool = FindGcdump();
                if (tool == null)
                {
                    Logger.WarnOnce("memory-bench-gcdump", "memory-bench：找不到 dotnet-gcdump，跳过堆快照");
                    return;
                }

                string dir = Logger.LogsDirectory ?? AppDomain.CurrentDomain.BaseDirectory;
                string path = Path.Combine(dir, "gcdump-" + tag + ".gcdump");
                var psi = new ProcessStartInfo(
                    tool,
                    "collect -p " + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + " -o \"" + path + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                Process process = Process.Start(psi);
                if (process != null)
                {
                    _dumps.Add(process);
                }

                Logger.Info("memory-bench：已启动 dotnet-gcdump（" + tag + "）-> " + path);
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("memory-bench-gcdump-start", "memory-bench：启动 dotnet-gcdump 失败", ex);
            }
        }

        private static string FindGcdump()
        {
            try
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(home))
                {
                    string local = Path.Combine(home, ".dotnet", "tools", "dotnet-gcdump.exe");
                    if (File.Exists(local))
                    {
                        return local;
                    }
                }

                string path = Environment.GetEnvironmentVariable("PATH");
                if (!string.IsNullOrEmpty(path))
                {
                    foreach (string dir in path.Split(Path.PathSeparator))
                    {
                        try
                        {
                            if (string.IsNullOrWhiteSpace(dir))
                            {
                                continue;
                            }

                            string candidate = Path.Combine(dir.Trim(), "dotnet-gcdump.exe");
                            if (File.Exists(candidate))
                            {
                                return candidate;
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        private void Finish()
        {
            if (_finished)
            {
                return;
            }

            _finished = true;
            _timer.Stop();
            _beat.Stop();

            long stall = Math.Max(0, _maxGapMs - BeatIntervalMs);
            string beatLine = string.Format(
                CultureInfo.InvariantCulture,
                "ui_max_stall_ms={0} beat_ticks={1} gaps_over_{2}ms={3} max_gap_ms={4}",
                stall, _beatTicks, BeatSlowMs, _slowGaps, _maxGapMs);
            if (_slowMarks.Count > 0)
            {
                var marks = new System.Text.StringBuilder();
                for (int i = 0; i < _slowMarks.Count; i++)
                {
                    if (i == 10)
                    {
                        marks.Append("...");
                        break;
                    }
                    if (i > 0)
                    {
                        marks.Append(' ');
                    }
                    marks.Append((_slowMarks[i] / 1000.0).ToString("F1", CultureInfo.InvariantCulture)).Append('s');
                }
                Logger.Info("memory-bench：超过 " + BeatSlowMs.ToString(CultureInfo.InvariantCulture) + "ms 的心跳间隔出现在 " + marks);
            }
            Logger.Info("memory-bench：UI 心跳 最大停顿=" + stall.ToString(CultureInfo.InvariantCulture) + "ms（间隔 "
                + BeatIntervalMs.ToString(CultureInfo.InvariantCulture) + "ms，采样 " + _beatTicks.ToString(CultureInfo.InvariantCulture)
                + " 次，超过 " + BeatSlowMs.ToString(CultureInfo.InvariantCulture) + "ms 的间隔 " + _slowGaps.ToString(CultureInfo.InvariantCulture) + " 次）");

            try
            {
                if (!string.IsNullOrEmpty(_csvPath))
                {
                    string beatPath = Path.ChangeExtension(_csvPath, null) + "-beat.txt";
                    File.WriteAllText(beatPath, beatLine + Environment.NewLine, new UTF8Encoding(false));
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("memory-bench-beat", "memory-bench：写心跳摘要失败", ex);
            }

            try
            {
                _csv?.Flush();
                _csv?.Dispose();
            }
            catch
            {
            }

            _csv = null;

            // Heap dumps are started out of process and keep running after the sequence; give them
            // a bounded wait so the .gcdump files are complete when the exe exits.
            foreach (Process dump in _dumps)
            {
                try
                {
                    if (!dump.HasExited && !dump.WaitForExit(180000))
                    {
                        Logger.Warn("memory-bench：dotnet-gcdump 未在 180s 内结束");
                    }
                }
                catch (Exception ex)
                {
                    Logger.WarnOnce("memory-bench-gcdump-wait", "memory-bench：等待 dotnet-gcdump 失败", ex);
                }
            }

            Logger.Info("memory-bench：量测序列结束，退出");
            try
            {
                _host.BenchQuit();
            }
            catch (Exception ex)
            {
                Logger.Warn("memory-bench：退出失败", ex);
            }
        }

        private sealed class Plan
        {
            internal string Name = "standard";
            internal int SettleMs = 120000;

            // The settle row is named after its duration, because the gdi-* scenarios settle for
            // 30 s and a row tagged '稳定2分钟' there would be a lie in every CSV.
            internal string SettleTag = "稳定2分钟";

            // Bench isolation (BenchSwitches): false means the subsystem is skipped for this
            // scenario so its share of the slope can be read off by subtraction.
            internal bool Icons = true;
            internal bool Mica = true;
            internal bool Pages = true;

            // Resolve this many process icons and nothing else (gdi-iconwork).
            internal int IconWork;

            // Create/close this many bare WinUI windows (gdi-window), or swap one window's content
            // this many times (gdi-wincontent).
            internal int WindowWork;
            internal bool ReuseProbeWindow;
            internal bool SingleOpenFirst = true;
            internal int AfterFirstOpenMs = 30000;
            internal int Cycles = 30;
            internal int SampleEvery;
            internal int OpenDwellMs = 1000;
            internal int ClosedDwellMs = 1000;
            internal int AfterCyclesMs = 60000;
            internal bool Settings = true;
            internal int SettingsDwellMs = 2000;
            internal int AfterSettingsMs = 30000;
            internal bool ForcedCollect;
            internal bool Hold;

            // Settle and nothing else: one numeric point for the idle footprint, used to compare
            // runtimeconfig variants without opening the popup.
            internal bool SettleOnly;
            internal int HoldMs = 240000;
            internal bool Gcdump;
            internal int ExpectedSamples = 7;
        }

        private struct Step
        {
            public int DelayMs;
            public string Tag;
            public Action Action;

            internal static Step After(int delayMs, string tag)
            {
                return new Step { DelayMs = delayMs, Tag = tag };
            }

            internal static Step Do(int delayMs, string tag, Action action)
            {
                return new Step { DelayMs = delayMs, Tag = tag, Action = action };
            }
        }
    }
}
