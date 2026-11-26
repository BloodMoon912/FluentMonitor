using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Threading;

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

        void BenchShowSettings();

        void BenchCloseSettings();

        void BenchQuit();
    }

    /// <summary>
    /// Debug-only measurement driver (Task B, stage 0). With the empty file
    /// <c>memory-bench.flag</c> next to the exe — a file, not a setting and not an environment
    /// variable, for the same reason as <c>memory-trace.flag</c> (gotcha §63: the elevated relaunch
    /// does not inherit the parent's environment) — the app replays a fixed open/close sequence
    /// after startup, writes one CSV row per stage to
    /// <c>logs/memory-bench-yyyyMMdd-HHmmss.csv</c> and then exits. Without the flag
    /// <see cref="Enabled"/> is a cached false, so a release build pays one bool and constructs
    /// nothing.
    ///
    /// <para>The sequence is the user's real interaction, not a synthetic loop: 120 s settle →
    /// open/close the detail popup once → 30 s → thirty open/close cycles (1 s open, 1 s closed) →
    /// 60 s → open/close the settings window once → 30 s → exit. tools/memory-bench.ps1 runs this
    /// once per build so two builds can be compared row by row.</para>
    /// </summary>
    internal sealed class MemoryBench
    {
        private const string FlagName = "memory-bench.flag";

        // Stage timings, straight from the task: a 2 minute settle, one open/close, 30 s, the
        // 30-cycle loop, 60 s, one settings open/close, 30 s, then exit.
        private const int SettleMs = 120000;
        private const int AfterFirstOpenMs = 30000;
        private const int CycleCount = 30;
        private const int OpenDwellMs = 1000;
        private const int ClosedDwellMs = 1000;
        private const int AfterCyclesMs = 60000;
        private const int SettingsDwellMs = 2000;
        private const int AfterSettingsMs = 30000;

        private static bool? _enabled;

        private readonly IMemoryBenchHost _host;
        private readonly List<Step> _steps = new List<Step>();
        private readonly DispatcherTimer _timer;
        private readonly DateTime _started = DateTime.UtcNow;
        private StreamWriter _csv;
        private int _index;
        private DateTime _nextAt;
        private bool _finished;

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

        private MemoryBench(IMemoryBenchHost host)
        {
            _host = host;
            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(200),
            };
            _timer.Tick += OnTick;
        }

        /// <summary>Run the sequence once. Returns immediately; a dispatcher timer drives the steps
        /// so the UI thread stays responsive (a blocked UI thread would change every number).</summary>
        internal static void Start(IMemoryBenchHost host)
        {
            if (host == null || !Enabled)
            {
                return;
            }

            new MemoryBench(host).Run();
        }

        private void Run()
        {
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
                    string path = Path.Combine(
                        dir,
                        "memory-bench-" + _started.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".csv");
                    _csv = new StreamWriter(path, append: false, encoding: new UTF8Encoding(false))
                    {
                        AutoFlush = true,
                    };
                    _csv.WriteLine(
                        "elapsed_s,tag,private_ws_bytes,ws_bytes,private_bytes,managed_heap_bytes,"
                        + "managed_committed_bytes,gen0_bytes,gen1_bytes,gen2_bytes,loh_bytes,poh_bytes,"
                        + "gc0,gc1,gc2,assemblies,memory_only_assemblies,native_modules,native_module_bytes,native_top5");
                    Logger.Info("memory-bench：开始量测，CSV=" + path);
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
            _timer.Start();
        }

        private void BuildSteps()
        {
            // Settle: startup is over, the overlay is up, the prewarm has been collected.
            _steps.Add(Step.After(SettleMs, "稳定2分钟"));

            // One real open/close.
            _steps.Add(Step.Do(0, "详情浮窗", () => { _host.BenchToggleDetail(); }));
            _steps.Add(Step.Do(OpenDwellMs, "详情1次", () => { _host.BenchToggleDetail(); }));

            // Thirty cycles: 1 s open, 1 s closed. Every open/close goes through the overlay's own
            // toggle path, so this is the leak slope of the real popup.
            _steps.Add(Step.After(AfterFirstOpenMs, null));
            for (int i = 0; i < CycleCount; i++)
            {
                _steps.Add(Step.Do(0, null, () => { _host.BenchToggleDetail(); }));
                _steps.Add(Step.Do(OpenDwellMs, null, () => { _host.BenchToggleDetail(); }));
                _steps.Add(Step.After(ClosedDwellMs, null));
            }

            // Sampled BEFORE the 60 s idle wait: an idle wait lets ScheduleIdleTrim collect, which
            // would hide the popup's own residue behind a GC.
            _steps.Add(Step.After(0, "详情30次"));
            _steps.Add(Step.After(AfterCyclesMs, null));

            _steps.Add(Step.Do(0, "设置窗口打开", _host.BenchShowSettings));
            _steps.Add(Step.Do(SettingsDwellMs, "设置窗口关闭", _host.BenchCloseSettings));
            _steps.Add(Step.After(AfterSettingsMs, "结束"));
            _steps.Add(Step.Do(0, null, _host.BenchQuit));
        }

        private void OnTick(object sender, EventArgs e)
        {
            if (_finished || DateTime.UtcNow < _nextAt)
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
                    Logger.Warn("memory-bench：步骤执行失败（" + (_index.ToString(CultureInfo.InvariantCulture)) + "）", ex);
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

        private void Snapshot(string tag)
        {
            Logger.MemorySnapshot(tag);
            if (_csv == null)
            {
                return;
            }

            try
            {
                Logger.TryCapture(out Logger.MemorySample s);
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
                }));
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("memory-bench-csv", "memory-bench：写 CSV 失败", ex);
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

        private void Finish()
        {
            if (_finished)
            {
                return;
            }

            _finished = true;
            _timer.Stop();
            try
            {
                _csv?.Flush();
                _csv?.Dispose();
            }
            catch
            {
            }

            _csv = null;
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
