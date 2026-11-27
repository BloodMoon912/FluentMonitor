using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;

namespace FluentMonitor
{
    /// <summary>
    /// Process-wide file log: one rolling file per day — <c>logs/FluentMonitor-yyyy-MM-dd.log</c>
    /// next to the exe (the same place settings.yaml lives). Files older than
    /// <see cref="RetentionDays"/> days are pruned at startup and again at each day
    /// rollover. Levels: DEBUG / INFO / WARN / ERROR — everything is written; the volume
    /// is bounded by DESIGN, not by filtering: hot per-tick paths never log, only state
    /// changes, decisions, degradations and failures do (per-tick failure paths use the
    /// <c>Once</c> variants). Crash stacks land here through <see cref="CrashReporter"/>.
    ///
    /// Thread-safe — the WPF UI thread, the overlay's taskbar STA thread and the SRU
    /// callback thread all write. Every line is flushed immediately (AutoFlush), so a
    /// fatal crash never loses its own stack to a buffered writer. NEVER throws: a
    /// logging failure must not take down whatever it was describing — after
    /// <see cref="MaxFailures"/> consecutive I/O failures the log turns itself off
    /// silently for the rest of the run.
    /// </summary>
    internal static class Logger
    {
        private const int RetentionDays = 7;
        private const int MaxFailures = 5;

        private static readonly object _sync = new object();
        private static readonly HashSet<string> _onceKeys = new HashSet<string>(StringComparer.Ordinal);
        private static StreamWriter _writer;     // null until the first successful write
        private static string _dir;              // null = no usable log dir (read-only install)
        private static DateTime _fileDate;
        private static int _failures;
        private static bool? _memoryTrace;   // null = not looked up yet

        /// <summary>
        /// Locate/create the log dir and prune old files. Called once from App's static
        /// ctor (before Main), so even an early startup crash lands in the file. The
        /// unelevated first-run instance may find the install dir read-only — it simply
        /// runs without a log (the elevated relaunched child retries and succeeds).
        /// </summary>
        public static void Init()
        {
            lock (_sync)
            {
                if (_dir != null) return;
                try
                {
                    _dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
                    Directory.CreateDirectory(_dir);
                    CleanupLocked();
                }
                catch { _dir = null; }
            }
        }

        public static void Debug(string msg) => Write("DEBUG", msg, null);
        public static void Info(string msg) => Write("INFO", msg, null);
        public static void Warn(string msg) => Write("WARN", msg, null);
        public static void Warn(string msg, Exception ex) => Write("WARN", msg, ex);
        public static void Error(string msg, Exception ex = null) => Write("ERROR", msg, ex);

        /// <summary>Flush and drop the log handle. Called by the watchdog's zombie restart
        /// right before spawning the successor: the writer is opened with FileShare.Read, so
        /// while WE hold it the child's every write loses to a sharing violation and vanishes
        /// silently (the 2026-09-30 restart looked "never started" for exactly this reason).
        /// The next Write re-opens the file (this process still logs its last lines).</summary>
        public static void ReleaseHandle()
        {
            lock (_sync)
            {
                try { _writer?.Dispose(); } catch { }
                _writer = null;
            }
        }

        /// <summary>WARN only the first time per <paramref name="key"/> — for failure
        /// paths that run every sampling tick (a per-tick WARN would flood the file).</summary>
        public static void WarnOnce(string key, string msg, Exception ex = null)
        {
            lock (_sync) { if (!_onceKeys.Add(key)) return; }
            Write("WARN", msg, ex);
        }

        /// <summary>
        /// Whether the debug memory trace is on: the empty file <c>memory-trace.flag</c> next to the
        /// exe. A file, not an environment variable or a settings entry, because the elevated
        /// relaunch does not carry the unelevated parent's environment (gotchas §63) and this must
        /// never show up as a user-facing option. Looked up once; a missing file is the normal state
        /// and the whole trace then costs one cached bool per event point.
        /// </summary>
        internal static bool MemoryTraceEnabled
        {
            get
            {
                if (_memoryTrace.HasValue) return _memoryTrace.Value;
                bool on = false;
                try { on = File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "memory-trace.flag")); }
                catch { }
                _memoryTrace = on;
                return on;
            }
        }

        /// <summary>
        /// One memory snapshot at a named UI event (startup done, prewarm done, detail popup
        /// opened/closed, settings opened/closed) — the event log's side of
        /// <c>docs/memory-measurement.md</c>. Off unless <see cref="MemoryTraceEnabled"/>, so a
        /// release build without the flag pays nothing beyond one cached bool.
        ///
        /// <para>Everything is on ONE line so a run can be diffed against another without VMMap:
        /// private working set (Task Manager's Memory column), total working set, private bytes
        /// (VMMap's Private), the managed heap and its generations, GC counts and the assembly
        /// count (Costura loads embedded assemblies through Assembly.Load(byte[]), which shows up
        /// here and, if it lands in private memory, in Private Bytes).</para>
        /// </summary>
        /// <summary>The log directory (<c>logs</c> next to the exe), or null when the install dir is
        /// not writable. The memory bench drops its CSV beside the log file.</summary>
        internal static string LogsDirectory
        {
            get
            {
                lock (_sync) { return _dir; }
            }
        }

        /// <summary>
        /// One measurement row, raw (bytes and counts). <see cref="TryCapture"/> fills it,
        /// <see cref="MemorySnapshot"/> renders it into the log and <see cref="Bench.MemoryBench"/>
        /// writes it as CSV — raw values so the CSV carries what was measured and not a rounded
        /// rendering of it. A failed OS query is -1, never 0, so "unknown" cannot pass as "empty".
        /// </summary>
        internal struct MemorySample
        {
            public long PrivateWorkingSet;
            public long WorkingSet;
            public long PrivateBytes;
            public long ManagedHeap;
            public long ManagedCommitted;
            public long Gen0;
            public long Gen1;
            public long Gen2;
            public long Loh;
            public long Poh;
            public int Gc0;
            public int Gc1;
            public int Gc2;
            public int Assemblies;
            public int MemoryOnlyAssemblies;
            public int NativeModules;
            public long NativeModuleBytes;
            public string NativeTop;

            // Process-level counters (2026-11-27, task 1.2). A leaked Win32 window or a leaked
            // GDI/USER handle shows up here; a leaked XAML tree does not move them at all, which is
            // how the two kinds of residue get told apart without VMMap.
            public int Handles;
            public int GdiObjects;
            public int UserObjects;
            public int Threads;
            public int TopWindows;
            public int VisibleWindows;
            public string WindowClasses;
        }

        /// <summary>Collect one sample from the live process. Never throws: a query that fails
        /// leaves its field at -1 and the rest of the row is still filled.</summary>
        internal static void TryCapture(out MemorySample sample)
        {
            sample = new MemorySample
            {
                PrivateWorkingSet = SystemInfo.TryPrivateWorkingSet(out long privateWorkingSet) ? privateWorkingSet : -1,
                WorkingSet = -1,
                PrivateBytes = -1,
            };

            sample.Handles = -1;
            sample.GdiObjects = -1;
            sample.UserObjects = -1;
            sample.Threads = -1;
            sample.TopWindows = -1;
            sample.VisibleWindows = -1;
            sample.WindowClasses = "n/a";

            // Unmanaged detail: image (module) size is the share Costura's embedded assemblies would
            // show up in as private data, and the biggest modules are what a working set is made of.
            try
            {
                sample.ManagedHeap = GC.GetTotalMemory(false);
                GCMemoryInfo info = GC.GetGCMemoryInfo();
                sample.ManagedCommitted = info.TotalCommittedBytes;
                if (info.GenerationInfo.Length > 0) sample.Gen0 = info.GenerationInfo[0].SizeAfterBytes;
                if (info.GenerationInfo.Length > 1) sample.Gen1 = info.GenerationInfo[1].SizeAfterBytes;
                if (info.GenerationInfo.Length > 2) sample.Gen2 = info.GenerationInfo[2].SizeAfterBytes;
                if (info.GenerationInfo.Length > 3) sample.Loh = info.GenerationInfo[3].SizeAfterBytes;
                if (info.GenerationInfo.Length > 4) sample.Poh = info.GenerationInfo[4].SizeAfterBytes;
                sample.Gc0 = GC.CollectionCount(0);
                sample.Gc1 = GC.CollectionCount(1);
                sample.Gc2 = GC.CollectionCount(2);
            }
            catch
            {
            }

            if (SystemInfo.TryProcessMemory(out long workingSet, out long privateBytes))
            {
                sample.WorkingSet = workingSet;
                sample.PrivateBytes = privateBytes;
            }

            sample.Assemblies = 0;
            sample.MemoryOnlyAssemblies = 0;
            try
            {
                Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                sample.Assemblies = loaded.Length;
                foreach (Assembly assembly in loaded)
                {
                    // Costura loads embedded assemblies from bytes, so they have NO file on disk:
                    // Assembly.Location is empty exactly for those. This is the counter that says
                    // whether an embedded build really is resident as private memory.
                    try { if (string.IsNullOrEmpty(assembly.Location)) sample.MemoryOnlyAssemblies++; }
                    catch { sample.MemoryOnlyAssemblies++; }
                }
            }
            catch
            {
            }

            sample.NativeModules = 0;
            sample.NativeModuleBytes = 0;
            sample.NativeTop = "n/a";
            try
            {
                var modules = new List<KeyValuePair<string, long>>();
                using (Process process = Process.GetCurrentProcess())
                {
                    foreach (ProcessModule module in process.Modules)
                    {
                        try
                        {
                            modules.Add(new KeyValuePair<string, long>(module.ModuleName, module.ModuleMemorySize));
                            sample.NativeModuleBytes += module.ModuleMemorySize;
                        }
                        catch
                        {
                        }
                    }
                }

                modules.Sort((a, b) => b.Value.CompareTo(a.Value));
                sample.NativeModules = modules.Count;
                var text = new StringBuilder(160);
                for (int i = 0; i < modules.Count && i < 5; i++)
                {
                    if (i > 0) text.Append(", ");
                    text.Append(modules[i].Key).Append('=').Append(Mb(modules[i].Value));
                }

                sample.NativeTop = text.ToString();
            }
            catch
            {
            }

            // Kernel/USER/GDI handles, threads and this process's own top-level windows (task 1.2,
            // see src/Bench/ProcessProbe.cs). A popup that leaks a Win32 window adds +1 here per
            // open long before it costs a megabyte; a leaked XAML tree leaves these flat.
            try
            {
                Bench.ProcessProbe.Capture(out Bench.ProcessProbe.Probe probe);
                sample.Handles = probe.Handles;
                sample.GdiObjects = probe.GdiObjects;
                sample.UserObjects = probe.UserObjects;
                sample.Threads = probe.Threads;
                sample.TopWindows = probe.TopWindows;
                sample.VisibleWindows = probe.VisibleWindows;
                sample.WindowClasses = probe.Classes;
            }
            catch
            {
            }
        }

        /// <summary>
        /// One memory snapshot at a named UI event (startup done, prewarm done, detail popup
        /// opened/closed, settings opened/closed) — the event log's side of
        /// <c>docs/memory-measurement.md</c>. Off unless <see cref="MemoryTraceEnabled"/>, so a
        /// release build without the flag pays nothing beyond one cached bool.
        /// </summary>
        internal static void MemorySnapshot(string tag)
        {
            if (!MemoryTraceEnabled) return;
            try
            {
                TryCapture(out MemorySample s);
                var sb = new StringBuilder(420);
                sb.Append("内存快照 [").Append(tag).Append("] 私人工作集=").Append(MbOrNa(s.PrivateWorkingSet))
                  .Append("、工作集=").Append(MbOrNa(s.WorkingSet))
                  .Append("、Private Bytes=").Append(MbOrNa(s.PrivateBytes))
                  .Append("、托管堆(GetTotalMemory)=").Append(Mb(s.ManagedHeap))
                  .Append("、托管已提交=").Append(Mb(s.ManagedCommitted))
                  .Append("、各代(SizeAfter)=Gen0 ").Append(Mb(s.Gen0))
                  .Append("/Gen1 ").Append(Mb(s.Gen1))
                  .Append("/Gen2 ").Append(Mb(s.Gen2))
                  .Append("/LOH ").Append(Mb(s.Loh))
                  .Append("/POH ").Append(Mb(s.Poh))
                  .Append("、GC 次数(0/1/2)=").Append(s.Gc0).Append('/').Append(s.Gc1).Append('/').Append(s.Gc2)
                  .Append("、已载入组件=").Append(s.Assemblies)
                  .Append("（其中无磁盘位置=").Append(s.MemoryOnlyAssemblies).Append("）")
                  .Append("、原生模块=").Append(s.NativeModules)
                  .Append(" 共 ").Append(Mb(s.NativeModuleBytes))
                  .Append("（前5：").Append(s.NativeTop).Append("）")
                  .Append("、句柄=").Append(s.Handles)
                  .Append("、GDI=").Append(s.GdiObjects)
                  .Append("、USER=").Append(s.UserObjects)
                  .Append("、线程=").Append(s.Threads)
                  .Append("、顶层窗口=").Append(s.TopWindows)
                  .Append("（可见 ").Append(s.VisibleWindows).Append("）");
                Write("DEBUG", sb.ToString(), null);
            }
            catch (Exception ex)
            {
                WarnOnce("memory-snapshot", "内存快照写入失败", ex);
            }
        }

        private static string MbOrNa(long bytes)
        {
            return bytes < 0 ? "n/a" : Mb(bytes);
        }

        private static string Mb(long bytes)
        {
            return (bytes / 1048576.0).ToString("F1", CultureInfo.InvariantCulture) + "MB";
        }

        private static void Write(string level, string msg, Exception ex)
        {
            lock (_sync)
            {
                if (_dir == null || _failures >= MaxFailures) return;
                try
                {
                    DateTime today = DateTime.Today;
                    if (_writer == null || today != _fileDate)   // first write / day rollover
                    {
                        OpenLocked(today);
                        CleanupLocked();
                    }
                    Thread t = Thread.CurrentThread;
                    string thread = string.IsNullOrEmpty(t.Name)
                        ? "T" + t.ManagedThreadId.ToString(CultureInfo.InvariantCulture)
                        : t.Name;
                    var sb = new StringBuilder(256);
                    sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
                      .Append(" [").Append(level.PadRight(5)).Append("] [").Append(thread).Append("] ")
                      .Append(msg);
                    if (ex != null) sb.AppendLine().Append(ex);
                    _writer.WriteLine(sb.ToString());
                    _failures = 0;
                }
                catch { _failures++; }   // transient or not — retry next write, up to MaxFailures
            }
        }

        private static void OpenLocked(DateTime day)
        {
            try { _writer?.Dispose(); } catch { }
            _writer = null;
            _fileDate = day;
            _writer = new StreamWriter(
                Path.Combine(_dir, $"FluentMonitor-{day:yyyy-MM-dd}.log"), append: true)
            { AutoFlush = true };
        }

        // Best-effort per file — a locked log (another instance writing it) is skipped, never fatal.
        private static void CleanupLocked()
        {
            try
            {
                DateTime cutoff = DateTime.Now.AddDays(-RetentionDays);
                foreach (string f in Directory.GetFiles(_dir, "FluentMonitor-*.log"))
                {
                    try { if (File.GetLastWriteTime(f) < cutoff) File.Delete(f); }
                    catch { }
                }
            }
            catch { }
        }
    }
}
