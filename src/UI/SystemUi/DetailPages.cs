using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Documents;
using WUXC = Microsoft.UI.Xaml.Controls;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// The CPU and 記憶體 detail pages, rebuilt from the release's own view XAML
    /// (<c>git show HEAD:src/UI/Details/CpuDetailView.xaml</c>, <c>RamDetailView.xaml</c>).
    ///
    /// Both pages are exactly four blocks stacked with the release's 12 px spacing and nothing
    /// else — no card, no section header, no divider:
    /// <list type="number">
    /// <item>頁首 (icon + title + pin slot + live figure),</item>
    /// <item>60 秒歷史圖 in its <c>Height="124" Padding="0,4"</c> frame,</item>
    /// <item>CPU: 每核柱狀圖 in a <c>Height="80"</c> frame / 記憶體: the 10 px composition bar,</item>
    /// <item>統計格 (CPU 4 列, 記憶體 3 列, two equal columns, 12 pt),</item>
    /// <item>行程清單 in its 216 px scroller.</item>
    /// </list>
    /// Chart hover values, per-process description / service tooltips, and right-click process
    /// termination are implemented with WinUI ToolTip, MenuFlyout and ContentDialog equivalents.
    /// </summary>
    internal static class DetailPages
    {
        // ---------- CPU -------------------------------------------------------------

        internal static DetailKit.Page Cpu()
        {
            var root = new WUXC.StackPanel { Spacing = DetailDensity.Spacing(8) };
            DetailKit.PageHeader header = DetailKit.Header(
                root, "\uE950", Loc.T("detail.cpu.title"), "—", iconTopMargin: 0);

            // Card 1: 60s history chart + per-core utilization bars.
            var chartCardBody = new WUXC.StackPanel { Spacing = DetailDensity.Spacing(6) };
            var historyHost = new WUXC.Grid();
            var history = new DetailKit.Sparkline(historyHost);
            chartCardBody.Children.Add(DetailKit.ChartFrame(historyHost));

            WUXC.Border perCoreDivider = DetailKit.Divider();
            chartCardBody.Children.Add(perCoreDivider);

            var coreHost = new WUXC.StackPanel();
            var cores = new DetailKit.PerCoreChart(coreHost);
            WUXC.Border perCoreFrame = DetailKit.ChartFrame(coreHost, DetailKit.PerCoreHeight);
            chartCardBody.Children.Add(perCoreFrame);
            DetailKit.SectionCard(root, chartCardBody, DetailDensity.CardPadding(12, 6));

            // Card 2: CPU model + live telemetry stats.
            var statsHost = new WUXC.StackPanel();
            DetailKit.StatsGrid stats = DetailKit.Stats(statsHost, 9, new Thickness(0));
            WUXC.TextBlock cpuName = stats.LabeledCell(
                0, 0, Loc.T("detail.cpu.label.name"), oneLine: true);
            Run speed = stats.Cell(1, 0, Loc.T("detail.cpu.label.speed"));
            Run processes = stats.Cell(2, 0, Loc.T("detail.cpu.label.processes"));
            Run threads = stats.Cell(3, 0, Loc.T("detail.cpu.label.threads"));
            Run handles = stats.Cell(4, 0, Loc.T("detail.cpu.label.handles"));
            Run uptime = stats.Cell(5, 0, Loc.T("detail.cpu.label.uptime"));
            Run power = stats.Cell(6, 0, Loc.T("detail.cpu.label.power"));
            Run voltage = stats.Cell(7, 0, Loc.T("detail.cpu.label.voltage"));
            Run fan = stats.Cell(8, 0, Loc.T("detail.cpu.label.fan"));
            DetailKit.SectionCard(root, statsHost);

            // Card 3: Top processes (ProcessList wraps itself in SectionCard).
            var list = new DetailKit.ProcessList(
                root, Loc.T("common.top-processes"), Loc.T("common.usage"), 56);

            var page = new DetailKit.Page
            {
                Title = Loc.T("detail.cpu.title"),
                Root = root,
                Header = header,
            };

            page.Update = snapshot =>
            {
                if (snapshot == null)
                {
                    return;
                }

                // 溫度 rides beside the utilization in the header — the big percent stays the
                // headline, the temperature the secondary fact (CpuDetailView.xaml.cs 70-82).
                if (snapshot.CpuTempValid)
                {
                    header.Big = string.Format("{0:F0}% · {1:F0}°C", snapshot.CpuPercent, snapshot.CpuTempCelsius);
                    header.BigSize = 18;
                }
                else
                {
                    header.Big = string.Format("{0:F0}%", snapshot.CpuPercent);
                    header.BigSize = DetailKit.HeaderTitleSize;
                }

                // One line: the model name is wider than the content column, so it ellipsizes and the
                // full string rides in the tooltip (a wrapped name made the row two lines tall).
                string cpuModel = string.IsNullOrWhiteSpace(snapshot.CpuName) ? "—" : snapshot.CpuName;
                if (cpuName.Text != cpuModel)
                {
                    cpuName.Text = cpuModel;
                    WUXC.ToolTipService.SetToolTip(cpuName, cpuModel);
                }

                speed.Text = Formatter.Mhz(snapshot.CpuCurrentMhz);
                processes.Text = Formatter.Count(snapshot.ProcessCount);
                threads.Text = Formatter.Count(snapshot.ThreadCount);
                handles.Text = Formatter.Count(snapshot.HandleCount);
                uptime.Text = Formatter.Uptime(snapshot.UptimeMs);
                power.Text = double.IsNaN(snapshot.CpuPowerWatts)
                    ? "—"
                    : string.Format("{0:F1} W", snapshot.CpuPowerWatts);
                voltage.Text = double.IsNaN(snapshot.CpuVoltageV)
                    ? "—"
                    : string.Format("{0:F3} V", snapshot.CpuVoltageV);
                fan.Text = string.IsNullOrEmpty(snapshot.MotherboardFanText)
                    ? "—"
                    : snapshot.MotherboardFanText;

                bool hasCores = snapshot.PerCoreUsage != null && snapshot.PerCoreUsage.Length > 0;
                perCoreDivider.Visibility = hasCores ? Visibility.Visible : Visibility.Collapsed;
                perCoreFrame.Visibility = hasCores ? Visibility.Visible : Visibility.Collapsed;
                if (hasCores)
                {
                    cores.Set(snapshot.PerCoreUsage);
                }

                history.Set(snapshot.CpuHistory, snapshot.SampleIntervalMs);
                list.Set(
                    snapshot.TopProcesses,
                    process => process.Name,
                    TagOf,
                    process => string.Format("{0:F1}%", process.CpuPercent),
                    null);
            };

            return page;
        }

        // ---------- 記憶體 -----------------------------------------------------------

        internal static DetailKit.Page Ram()
        {
            var root = new WUXC.StackPanel { Spacing = DetailDensity.Spacing(8) };
            DetailKit.PageHeader header = DetailKit.Header(
                root, "\uE964", Loc.T("detail.ram.title"), "—", iconTopMargin: 0);

            // Card 1: 60s history chart + memory composition bar.
            var chartCardBody = new WUXC.StackPanel { Spacing = DetailDensity.Spacing(8) };
            var historyHost = new WUXC.Grid();
            var history = new DetailKit.Sparkline(historyHost);
            chartCardBody.Children.Add(DetailKit.ChartFrame(historyHost));
            DetailKit.CompositionBar composition = DetailKit.Composition(chartCardBody, 10);
            DetailKit.SectionCard(root, chartCardBody, DetailDensity.CardPadding(12, 8));

            // Card 2: Memory telemetry breakdown.
            var statsHost = new WUXC.StackPanel();
            DetailKit.StatsGrid stats = DetailKit.Stats(statsHost, 6, new Thickness(0));
            Run inUse = stats.Cell(0, 0, Loc.T("detail.ram.label.inuse"));
            Run available = stats.Cell(1, 0, Loc.T("detail.ram.label.available"));
            Run committed = stats.Cell(2, 0, Loc.T("detail.ram.label.committed"));
            Run cached = stats.Cell(3, 0, Loc.T("detail.ram.label.cached"));
            Run paged = stats.Cell(4, 0, Loc.T("detail.ram.label.paged-pool"));
            Run nonPaged = stats.Cell(5, 0, Loc.T("detail.ram.label.nonpaged-pool"));
            DetailKit.SectionCard(root, statsHost);

            // Card 3: Top memory processes.
            var list = new DetailKit.ProcessList(
                root, Loc.T("common.top-processes"), Loc.T("detail.ram.top-processes.usage"), 72);

            var page = new DetailKit.Page
            {
                Title = Loc.T("detail.ram.title"),
                Root = root,
                Header = header,
            };

            page.Update = snapshot =>
            {
                if (snapshot == null)
                {
                    return;
                }

                header.Big = string.Format("{0:F0}%", snapshot.RamPercent);

                MemoryDetail detail = snapshot.MemoryDetail;
                long modified = Math.Max(0L, detail.ModifiedBytes);
                long standby = Math.Max(0L, detail.CachedBytes);

                // 使用中(已壓縮) — the parenthesised figure appears only once Windows actually
                // reports compression (RamDetailView.xaml.cs 86-89).
                inUse.Text = detail.CompressedBytes > 0
                    ? Formatter.Size(detail.InUseBytes) + " (" + Formatter.Size(detail.CompressedBytes) + ")"
                    : Formatter.Size(detail.InUseBytes);
                committed.Text = Formatter.Size(detail.CommittedBytes) + " / "
                                 + Formatter.Size(detail.CommitLimitBytes);
                available.Text = Formatter.Size(detail.AvailableBytes);
                // Task Manager "已快取" = standby + modified (CachedBytes is pure standby, which
                // only the bar's 備用 segment uses).
                cached.Text = Formatter.Size(detail.CachedBytes + detail.ModifiedBytes);
                paged.Text = Formatter.Size(detail.PagedPoolBytes);
                nonPaged.Text = Formatter.Size(detail.NonPagedPoolBytes);

                // 使用中 | 已修改 | 備用 | 可用 — the four segments always sum to physical RAM
                // (RamDetailView.xaml.cs 103-112).
                composition.Set(
                    Math.Max(0L, detail.InUseBytes - modified),
                    modified,
                    standby,
                    Math.Max(0L, detail.AvailableBytes - standby));

                history.Set(snapshot.RamHistory, snapshot.SampleIntervalMs);
                list.Set(
                    snapshot.TopMemoryProcesses,
                    process => process.Name,
                    TagOf,
                    process => Formatter.Size(process.WorkingSetBytes),
                    null);
            };

            return page;
        }

        /// <summary>
        /// The release's tag chip only appears when the sampler turned it on
        /// (<c>TagVisibility</c>); an empty string here means "no chip".
        /// </summary>
        private static string TagOf(ProcessInfo process)
        {
            return process.TagVisibility.ToString() == "Visible" ? process.TagText : null;
        }
    }

    /// <summary>
    /// Value formatting for the detail pages, kept identical to what the release's views produced
    /// in code (the old pages formatted in C# too — only the labels came from the XAML).
    /// </summary>
    internal static class Formatter
    {
        /// <summary><c>CpuDetailView.xaml.cs</c> 68: <c>"{mhz / 1000.0:F2} GHz"</c>, "—" without a reading.</summary>
        internal static string Mhz(uint mhz)
        {
            return mhz == 0 ? "—" : string.Format("{0:F2} GHz", mhz / 1000.0);
        }

        /// <summary>A count with thousands separators; 0 means "the sampler has no answer yet".</summary>
        internal static string Count(int value)
        {
            return value > 0 ? value.ToString("N0") : "—";
        }

        /// <summary>
        /// 執行時間 — <c>CpuDetailView.xaml.cs</c> 132-138: "d天 hh:mm:ss" once a day has passed,
        /// "h:mm:ss" inside the first day.
        /// </summary>
        internal static string Uptime(long ms)
        {
            if (ms < 0)
            {
                ms = 0;
            }

            TimeSpan span = TimeSpan.FromMilliseconds(ms);
            return span.Days >= 1
                ? string.Format("{0}天 {1:00}:{2:00}:{3:00}", span.Days, span.Hours, span.Minutes, span.Seconds)
                : string.Format("{0}:{1:00}:{2:00}", span.Hours, span.Minutes, span.Seconds);
        }

        /// <summary>
        /// The release's <c>BytesToSizeConverter</c>/<c>MemorySizeFormatter</c>: GB with one
        /// decimal, MB with one, KB without — and "—" for a missing reading.
        /// </summary>
        internal static string Size(long bytes)
        {
            if (bytes <= 0)
            {
                return "—";
            }

            const double Kb = 1024.0;
            const double Mb = Kb * 1024.0;
            const double Gb = Mb * 1024.0;

            double value = bytes;
            if (value >= Gb)
            {
                return string.Format("{0:F1} GB", value / Gb);
            }

            if (value >= Mb)
            {
                return string.Format("{0:F1} MB", value / Mb);
            }

            return string.Format("{0:F0} KB", value / Kb);
        }
    }
}
