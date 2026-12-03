using System;

namespace FluentMonitor.Bench
{
    /// <summary>Process-wide switches the bench scenarios use to attribute a resource slope to one
    /// subsystem. They are inert unless a bench scenario sets them, and a scenario only runs when
    /// <c>memory-bench.flag</c> is next to the exe (<see cref="InstanceTracker.Enabled"/>), so the
    /// shipped app never takes the suppressed path.</summary>
    internal static class BenchSwitches
    {
        /// <summary>Resolve no process icon at all: the popup draws empty icon slots, which is what
        /// the shell-failure path already does. Isolates the icon pipeline from everything else the
        /// popup builds.</summary>
        internal static volatile bool SuppressIcons;

        /// <summary>Skip <c>MicaSurface</c> entirely: no controller, no backdrop, the popup keeps the
        /// opaque in-tree fallback layer. Isolates the composition/material path.</summary>
        internal static volatile bool SuppressMica;

        /// <summary>Build the popup's shell but no page content: isolates the page tree (labels,
        /// charts, icon slots) from the window and the material.</summary>
        internal static volatile bool SuppressPages;

        /// <summary>Skip the startup warm-up entirely. Unlike the flags above this one is read
        /// from disk at startup (the scenario driver cannot reach it that early), so the file
        /// <c>memory-no-prewarm.flag</c> next to the exe is the only way to turn it on. A settle
        /// run with it shows what the process keeps WITHOUT ever initialising WinUI, which is the
        /// number the two-process split has to beat.</summary>
        internal static bool NoPrewarm => _noPrewarm;

        static readonly bool _noPrewarm =
            System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "memory-no-prewarm.flag"));

        /// <summary>Close the popup the pre-Option-A way: destroy the WinUI window instead of
        /// hiding it for reuse. Also read from disk, because the close path runs on the UI thread
        /// outside a scenario's reach. It lets ONE binary measure both paths over the same scenario,
        /// which is the only clean A/B for the ~8.4 MB, 128 handles and 11 threads per open the
        /// destroyed window used to leave behind.</summary>
        internal static bool NoPark => _noPark;

        static readonly bool _noPark =
            System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "memory-no-park.flag"));

    }
}