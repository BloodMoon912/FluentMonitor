using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace FluentMonitor.Bench
{
    /// <summary>
    /// The process-level counters a memory number alone cannot explain (2026-11-27, task 1.2):
    /// kernel/USER/GDI handle counts, thread count, and the number of top-level windows this process
    /// owns together with their window classes. A popup that leaks a Win32 window shows up as
    /// +1 top-level window and +1 handle per open long before it shows up as a megabyte; a leaked
    /// XAML tree does not move these counters at all, which is exactly how the two get told apart.
    ///
    /// <para>Called from the bench's snapshot path only (flag-gated); the cost is one EnumWindows
    /// and three cheap queries, at the handful of sample points a run has.</para>
    /// </summary>
    internal static class ProcessProbe
    {
        internal struct Probe
        {
            public int Handles;
            public int GdiObjects;
            public int UserObjects;
            public int Threads;
            public int TopWindows;
            public int VisibleWindows;
            public string Classes;

            /// <summary>Every field starts at -1: a failed query must never read as "zero".</summary>
            internal static Probe Empty()
            {
                return new Probe
                {
                    Handles = -1,
                    GdiObjects = -1,
                    UserObjects = -1,
                    Threads = -1,
                    TopWindows = -1,
                    VisibleWindows = -1,
                    Classes = "n/a",
                };
            }
        }

        // USER objects = window/user handles, GDI objects = pens/brushes/bitmaps/DC handles.
        private const uint GrGdiObjects = 0;
        private const uint GrUserObjects = 1;

        [DllImport("user32.dll")]
        private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int maxCount);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        internal static void Capture(out Probe probe)
        {
            probe = Probe.Empty();
            IntPtr self = IntPtr.Zero;
            uint pid = (uint)Environment.ProcessId;

            try
            {
                using (Process process = Process.GetCurrentProcess())
                {
                    self = process.Handle;
                    probe.Threads = process.Threads.Count;
                }
            }
            catch
            {
            }

            // GetGuiResources needs a handle that is still open: the Process object above is disposed
            // by its using block, so its Handle is already closed by now and any query on it returns
            // 0. The kernel's own pseudo-handle for this process never closes.
            try
            {
                using (Process current = Process.GetCurrentProcess())
                {
                    probe.Handles = current.HandleCount;
                }

                IntPtr selfHandle = GetCurrentProcess();
                probe.GdiObjects = (int)GetGuiResources(selfHandle, GrGdiObjects);
                probe.UserObjects = (int)GetGuiResources(selfHandle, GrUserObjects);
            }
            catch
            {
            }

            var classes = new Dictionary<string, int>(StringComparer.Ordinal);
            int total = 0;
            int visible = 0;
            try
            {
                EnumWindowsProc callback = (IntPtr hWnd, IntPtr lParam) =>
                {
                    GetWindowThreadProcessId(hWnd, out uint owner);
                    if (owner != pid)
                    {
                        return true;
                    }

                    total++;
                    if (IsWindowVisible(hWnd))
                    {
                        visible++;
                    }

                    var name = new StringBuilder(256);
                    if (GetClassName(hWnd, name, name.Capacity) > 0)
                    {
                        string cls = name.ToString();
                        classes.TryGetValue(cls, out int n);
                        classes[cls] = n + 1;
                    }

                    return true;
                };

                EnumWindows(callback, IntPtr.Zero);

                // The delegate must outlive the native call; the call above is synchronous, but the
                // JIT may otherwise treat the local as dead before it returns.
                GC.KeepAlive(callback);
                probe.TopWindows = total;
                probe.VisibleWindows = visible;
            }
            catch
            {
            }

            if (classes.Count > 0)
            {
                var list = new List<KeyValuePair<string, int>>(classes);
                list.Sort((a, b) => b.Value.CompareTo(a.Value));
                var sb = new StringBuilder(160);
                for (int i = 0; i < list.Count && i < 8; i++)
                {
                    if (i > 0)
                    {
                        sb.Append("; ");
                    }

                    sb.Append(list[i].Key).Append('=').Append(list[i].Value.ToString(CultureInfo.InvariantCulture));
                }

                probe.Classes = sb.ToString();
            }
        }
    }
}
