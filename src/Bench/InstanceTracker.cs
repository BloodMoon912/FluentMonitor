using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace FluentMonitor.Bench
{
    /// <summary>
    /// The bench's object census (2026-11-27, task 1.3). It counts how many popup windows, hosts,
    /// roots and Mica surfaces were created and disposed, and keeps a WEAK reference to each so the
    /// end of a measurement run can say how many are still reachable after a forced collection.
    ///
    /// <para>That is the line between the two answers a leak can have: a managed reference that
    /// outlived Dispose (fixable here — a missed unsubscribe, a static list, an event handler held
    /// by the object it points at) versus a native holder inside WinUI 3 / the Windows App SDK (not
    /// fixable from this side). Without this census a growing private working set is just a number.</para>
    ///
    /// <para>OFF unless <c>memory-bench.flag</c> or <c>memory-trace.flag</c> sits next to the exe:
    /// the flag is read once and cached, and every hook returns on one bool, so a shipped build pays
    /// nothing. The forced collection in <see cref="ForceCollectAndReport"/> is BENCH-ONLY — it must
    /// never reach <c>SystemInfo.TrimMemory</c>, which is bound by gotchas §20 (no burst, no
    /// WaitForPendingFinalizers in normal operation).</para>
    /// </summary>
    internal static class InstanceTracker
    {
        private const string BenchFlag = "memory-bench.flag";
        private const string TraceFlag = "memory-trace.flag";

        private static bool? _enabled;
        private static readonly object _sync = new object();
        private static readonly Dictionary<string, int> _created = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<string, int> _released = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly List<Entry> _tracked = new List<Entry>();

        private struct Entry
        {
            public string Kind;
            public WeakReference Ref;
        }

        /// <summary>True when one of the two debug flags is next to the exe.</summary>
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
                    string dir = AppDomain.CurrentDomain.BaseDirectory;
                    on = File.Exists(Path.Combine(dir, BenchFlag)) || File.Exists(Path.Combine(dir, TraceFlag));
                }
                catch
                {
                }

                _enabled = on;
                return on;
            }
        }

        internal static void Created(string kind)
        {
            if (!Enabled || kind == null)
            {
                return;
            }

            lock (_sync)
            {
                _created.TryGetValue(kind, out int n);
                _created[kind] = n + 1;
            }
        }

        internal static void Released(string kind)
        {
            if (!Enabled || kind == null)
            {
                return;
            }

            lock (_sync)
            {
                _released.TryGetValue(kind, out int n);
                _released[kind] = n + 1;
            }
        }

        /// <summary>Remembers <paramref name="target"/> weakly. Call it from the teardown path, once
        /// the object is expected to be dead — a strong reference here would be the leak itself.</summary>
        internal static void Track(string kind, object target)
        {
            if (!Enabled || kind == null || target == null)
            {
                return;
            }

            try
            {
                lock (_sync)
                {
                    _tracked.Add(new Entry { Kind = kind, Ref = new WeakReference(target) });
                }
            }
            catch
            {
            }
        }

        /// <summary>Numbers for one CSV row. Cheap: the weak references are only probed, not forced.</summary>
        internal static void Capture(out int createdTotal, out int releasedTotal, out int tracked, out int aliveTotal, out string aliveKinds)
        {
            createdTotal = 0;
            releasedTotal = 0;
            tracked = 0;
            aliveTotal = 0;
            aliveKinds = "n/a";
            if (!Enabled)
            {
                return;
            }

            lock (_sync)
            {
                foreach (KeyValuePair<string, int> pair in _created)
                {
                    createdTotal += pair.Value;
                }

                foreach (KeyValuePair<string, int> pair in _released)
                {
                    releasedTotal += pair.Value;
                }

                tracked = _tracked.Count;
                var alive = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (Entry entry in _tracked)
                {
                    bool isAlive;
                    try { isAlive = entry.Ref.IsAlive; }
                    catch { isAlive = false; }
                    if (!isAlive)
                    {
                        continue;
                    }

                    aliveTotal++;
                    alive.TryGetValue(entry.Kind, out int n);
                    alive[entry.Kind] = n + 1;
                }

                if (alive.Count > 0)
                {
                    var sb = new StringBuilder(80);
                    foreach (KeyValuePair<string, int> pair in alive)
                    {
                        if (sb.Length > 0)
                        {
                            sb.Append("; ");
                        }

                        sb.Append(pair.Key).Append('=').Append(pair.Value.ToString(CultureInfo.InvariantCulture));
                    }

                    aliveKinds = sb.ToString();
                }
            }
        }

        /// <summary>
        /// BENCH ONLY: two full collections plus one finalizer pass, then the census. This is exactly
        /// what gotcha §20 forbids on a normal path (it costs a visible pause); it runs once, at the
        /// very end of a measurement run, behind the flag, to answer "is the residue reachable at
        /// all". Never call it from the app's own lifecycle.
        /// </summary>
        internal static void ForceCollectAndReport(string stage)
        {
            if (!Enabled)
            {
                return;
            }

            int beforeAlive;
            int createdTotal;
            int releasedTotal;
            int tracked;
            string beforeKinds;
            Capture(out createdTotal, out releasedTotal, out tracked, out beforeAlive, out beforeKinds);

            GC.Collect();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            int afterAlive;
            string afterKinds;
            Capture(out createdTotal, out releasedTotal, out tracked, out afterAlive, out afterKinds);

            var sb = new StringBuilder(220);
            sb.Append("实例普查 [").Append(stage).Append("] 建立=").Append(createdTotal)
              .Append("、释放=").Append(releasedTotal)
              .Append("、追踪=").Append(tracked)
              .Append("、GC 前存活=").Append(beforeAlive)
              .Append("（").Append(beforeKinds).Append("）")
              .Append("、强制两次 GC 后存活=").Append(afterAlive)
              .Append("（").Append(afterKinds).Append("）");
            Logger.Info(sb.ToString());
        }
    }
}
