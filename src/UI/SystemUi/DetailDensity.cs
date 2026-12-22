using System;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// The detail popup has no scrollbar at all (§6), so a page that outgrows the work area has to
    /// get denser instead of scrolling. Three tiers, tried in order by
    /// <c>DetailWindowUi.FitDensity</c>: the normal release spacing, a tightened one, and a
    /// compressed one that also shortens the charts and halves the process list. Nothing here clips
    /// content: it only changes paddings, gaps, chart heights and how many process rows are shown,
    /// and the window is then re-measured against the new tree.
    /// </summary>
    internal static class DetailDensity
    {
        internal enum Level
        {
            Normal,
            Tight,
            Compressed,
        }

        internal static Level Current { get; private set; } = Level.Normal;

        internal static string Name => Current switch
        {
            Level.Tight => "tight",
            Level.Compressed => "compressed",
            _ => "normal",
        };

        internal static void Reset() => Current = Level.Normal;

        /// <summary>One step denser; returns false when already at the last tier.</summary>
        internal static bool Escalate()
        {
            switch (Current)
            {
                case Level.Normal:
                    Current = Level.Tight;
                    return true;
                case Level.Tight:
                    Current = Level.Compressed;
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Stack spacing / padding, scaled per tier.</summary>
        internal static double Spacing(double normal)
        {
            switch (Current)
            {
                case Level.Tight:
                    return Math.Round(normal * 0.65, 1);
                case Level.Compressed:
                    return Math.Round(normal * 0.4, 1);
                default:
                    return normal;
            }
        }

        /// <summary>Inner padding for Start Menu–style section cards, tightened cleanly on shorter screens.</summary>
        internal static Microsoft.UI.Xaml.Thickness CardPadding(double horizontal = 12, double vertical = 8)
        {
            switch (Current)
            {
                case Level.Tight:
                    return new Microsoft.UI.Xaml.Thickness(
                        Math.Round(horizontal * 0.85, 1),
                        Math.Round(vertical * 0.72, 1),
                        Math.Round(horizontal * 0.85, 1),
                        Math.Round(vertical * 0.72, 1));
                case Level.Compressed:
                    return new Microsoft.UI.Xaml.Thickness(
                        Math.Round(horizontal * 0.75, 1),
                        Math.Round(vertical * 0.5, 1),
                        Math.Round(horizontal * 0.75, 1),
                        Math.Round(vertical * 0.5, 1));
                default:
                    return new Microsoft.UI.Xaml.Thickness(horizontal, vertical, horizontal, vertical);
            }
        }

        /// <summary>Chart frames shrink before anything else; a 124 DIP sparkline is the tallest
        /// single block on every page.</summary>
        internal static double Chart(double normal)
        {
            switch (Current)
            {
                case Level.Tight:
                    return Math.Round(normal * 0.82, 1);
                case Level.Compressed:
                    return Math.Round(normal * 0.62, 1);
                default:
                    return normal;
            }
        }

        /// <summary>The process list's row budget: 8 / 6 / 4 (§6's three densities).</summary>
        internal static int ProcessRows(int normal)
        {
            switch (Current)
            {
                case Level.Tight:
                    return Math.Min(normal, 6);
                case Level.Compressed:
                    return Math.Min(normal, 4);
                default:
                    return normal;
            }
        }
    }
}
