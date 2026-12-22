using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Documents;
using WUXC = Microsoft.UI.Xaml.Controls;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// 磁碟 / GPU / 網路 detail pages — the second half of the five-column set (CPU and 記憶體 live
    /// in <see cref="DetailPages"/>). Element order, labels, type sizes and spacing are the old WPF
    /// views' own (<c>git show HEAD:src/UI/Details/{Disk,Gpu,Net}DetailView.xaml</c>): 頁首 → the
    /// 124 px history chart → the no-device placeholder (GPU) → one pivot per device (磁碟/GPU) or
    /// the 連線資訊帶 (網路) → that device's metrics → 高占用行程.
    ///
    /// <para>The contract is unchanged: the tree is built once, <see cref="DetailKit.Page.Update"/>
    /// only rewrites text, and the device pivots are rebuilt only when the device SET changes — the
    /// samplers recreate their <see cref="DiskInfo"/>/<see cref="GpuInfo"/> instances on
    /// re-enumeration, so index+name is what decides a rebuild, exactly like the old views'
    /// "rebind only when the adapter set changes" rule.</para>
    /// </summary>
    internal static class DetailPages2
    {
        // Remember the selected physical device across popup recreation, as in the release.
        private static int s_lastSelectedDiskIndex = -1;
        private static int s_lastSelectedGpuIndex = -1;

        // ---------- 磁碟 ----------

        /// <summary>
        /// DiskDetailView.xaml: 頁首 26-37 → 歷史圖 40-41 → <c>TabControl DiskTabs</c> 55-71 →
        /// pivot 內容 Grid 0,10,0,2 的 five-row stat grid (81-155) → 進程清單 163-232.
        /// </summary>
        internal static DetailKit.Page Disk()
        {
            var root = new WUXC.StackPanel { Spacing = DetailDensity.Spacing(8) };
            DetailKit.PageHeader header = DetailKit.Header(
                root, "\uEDA2", Loc.T("detail.tab.disk"), "—", iconTopMargin: 0);

            // Card 1: 60s disk activity chart.
            var chartHost = new WUXC.Grid();
            var chart = new DetailKit.Sparkline(chartHost);
            DetailKit.SectionCard(root, DetailKit.ChartFrame(chartHost), DetailDensity.CardPadding(12, 6));

            // Card 2: Per-disk tabs + metrics.
            var tabsHost = new WUXC.StackPanel();
            DetailKit.Tabs tabs = DetailKit.TabStrip(tabsHost);
            DetailKit.SectionCard(root, tabsHost);

            // Card 3: Top disk processes.
            var list = new DetailKit.ProcessList(
                root,
                Loc.T("common.top-processes"),
                Loc.T("detail.disk.label.read"), 72,
                Loc.T("detail.disk.label.write"), 72);

            var sets = new List<DiskRowSet>();
            tabs.SelectionChanged += selected =>
            {
                if (selected >= 0 && selected < sets.Count)
                    s_lastSelectedDiskIndex = sets[selected].DeviceIndex;
            };
            var page = new DetailKit.Page
            {
                Title = Loc.T("detail.tab.disk"),
                Root = root,
                Header = header,
            };

            page.Update = snapshot =>
            {
                if (snapshot == null)
                {
                    return;
                }

                header.Big = string.Format("{0:F0}%", snapshot.DiskPercent);
                chart.Set(snapshot.DiskHistory, snapshot.SampleIntervalMs);

                List<DiskInfo> disks = snapshot.Disks;
                if (disks != null)
                {
                    SyncDisks(tabs, sets, disks);
                }

                list.Set(
                    snapshot.TopDiskProcesses,
                    process => process.Name,
                    TagOf,
                    process => NetRateFormatter.Format(process.DiskReadBytesPerSec),
                    process => NetRateFormatter.Format(process.DiskWriteBytesPerSec));
            };

            return page;
        }

        private sealed class DiskRowSet
        {
            internal string Key;
            internal int DeviceIndex;
            internal WUXC.TextBlock Name;
            internal Run Kind;
            internal Run Utilization;
            internal Run Read;
            internal Run Write;
            internal Run Response;
            internal Run Temperature;
            internal Run Capacity;
        }

        private static void SyncDisks(DetailKit.Tabs tabs, List<DiskRowSet> sets, List<DiskInfo> disks)
        {
            int keepDeviceIndex = tabs.Selected >= 0 && tabs.Selected < sets.Count
                ? sets[tabs.Selected].DeviceIndex : s_lastSelectedDiskIndex;
            bool rebuild = sets.Count != disks.Count;
            for (int i = 0; !rebuild && i < disks.Count; i++)
            {
                if (sets[i].Key != DiskKey(disks[i]))
                {
                    rebuild = true;
                }
            }

            if (rebuild)
            {
                tabs.Clear();
                sets.Clear();
                for (int i = 0; i < disks.Count; i++)
                {
                    DiskInfo disk = disks[i];

                    // The pivot's own grid, in the release's cell order, one quantity per row —
                    // 平均回應時間 is the widest label and the speeds are the widest values.
                    var body = new WUXC.StackPanel();
                    DetailKit.StatsGrid grid = DetailKit.Stats(body, 8, new Thickness(0));
                    var set = new DiskRowSet
                    {
                        Key = DiskKey(disk),
                        DeviceIndex = disk.Index,
                        Name = grid.LabeledCell(0, 0, Loc.T("detail.disk.label.name"), oneLine: true),
                    };
                    set.Kind = grid.Cell(1, 0, Loc.T("detail.disk.label.kind"));
                    // The release's own key here is the GPU one (DiskDetailView.xaml row 1 right:
                    // <c>detail.gpu.label.usage</c>), and that is the only 使用率 label carrying the
                    // trailing colon — reproduced rather than "fixed", so the cell reads 利用率：NN%.
                    set.Utilization = grid.Cell(2, 0, Loc.T("detail.gpu.label.usage"));
                    set.Read = grid.Cell(3, 0, Loc.T("detail.disk.label.read-speed"));
                    set.Write = grid.Cell(4, 0, Loc.T("detail.disk.label.write-speed"));
                    set.Response = grid.Cell(5, 0, Loc.T("detail.disk.label.response-time"));
                    set.Temperature = grid.Cell(6, 0, Loc.T("detail.gpu.label.temp"));
                    set.Capacity = grid.Cell(7, 0, Loc.T("detail.disk.capacity.label"));

                    tabs.Add(DiskTabLabel(disk, i), body);
                    sets.Add(set);
                }

                int selected = disks.FindIndex(disk => disk.Index == keepDeviceIndex);
                if (selected < 0 && disks.Count > 0) selected = 0;
                if (selected >= 0)
                {
                    tabs.Select(selected);
                    s_lastSelectedDiskIndex = disks[selected].Index;
                }
            }

            for (int i = 0; i < disks.Count && i < sets.Count; i++)
            {
                DiskInfo disk = disks[i];
                DiskRowSet set = sets[i];
                string diskName = string.IsNullOrEmpty(disk.Name) ? "—" : disk.Name;
                if (set.Name.Text != diskName)
                {
                    set.Name.Text = diskName;
                    WUXC.ToolTipService.SetToolTip(set.Name, diskName);
                }
                set.Kind.Text = string.IsNullOrEmpty(disk.DriveLetters)
                    ? DiskKindText.Text(disk.Kind)
                    : DiskKindText.Text(disk.Kind) + " (" + disk.DriveLetters + ")";
                set.Utilization.Text = string.Format("{0:F0}%", disk.UtilPercent);
                set.Read.Text = NetRateFormatter.Format(disk.ReadBytesPerSec);
                set.Write.Text = NetRateFormatter.Format(disk.WriteBytesPerSec);
                set.Response.Text = double.IsNaN(disk.ResponseMs)
                    ? "—"
                    : string.Format("{0:F1} ms", disk.ResponseMs);
                set.Temperature.Text = string.IsNullOrEmpty(disk.TemperatureText) ? "—" : disk.TemperatureText;
                set.Capacity.Text = string.IsNullOrEmpty(disk.CapacityText) ? "—" : disk.CapacityText;
            }
        }

        private static string DiskTabLabel(DiskInfo disk, int index)
        {
            if (!string.IsNullOrEmpty(disk.TabTitle))
            {
                return disk.TabTitle;
            }

            return string.Format(Loc.T("detail.tab.disk.n"), index);
        }

        private static string DiskKey(DiskInfo disk) => disk.Index + "|" + (disk.Name ?? string.Empty);

        // ---------- GPU ----------

        /// <summary>
        /// GpuDetailView.xaml: 頁首 21-32 → 歷史圖 35-36 → <c>NoGpuPlaceholder</c> 40-42 →
        /// <c>TabControl GpuTabs</c> 52-68 → pivot 內容 (80-208) → 進程清單 217-286.
        /// </summary>
        internal static DetailKit.Page Gpu()
        {
            var root = new WUXC.StackPanel { Spacing = DetailDensity.Spacing(8) };
            DetailKit.PageHeader header = DetailKit.Header(
                root, "\uE714", Loc.T("detail.gpu.title"), "—", iconTopMargin: 0);

            // Card 1: 60s GPU utilization chart.
            var chartHost = new WUXC.Grid();
            var chart = new DetailKit.Sparkline(chartHost);
            WUXC.Border chartCard = DetailKit.SectionCard(
                root, DetailKit.ChartFrame(chartHost), DetailDensity.CardPadding(12, 6));

            // Empty placeholder card when no GPU adapter is present.
            var empty = new WUXC.TextBlock
            {
                Text = Loc.T("detail.gpu.not-detected"),
                FontSize = 13,
                Foreground = DetailKit.SecondaryText(),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 24, 0, 24),
            };
            WUXC.Border emptyHost = DetailKit.SectionCard(root, empty);
            emptyHost.Visibility = Visibility.Collapsed;

            // Card 2: Per-GPU adapter tabs + metrics.
            var tabsHost = new WUXC.StackPanel();
            DetailKit.Tabs tabs = DetailKit.TabStrip(tabsHost);
            WUXC.Border tabsCard = DetailKit.SectionCard(root, tabsHost);

            // Card 3: Top GPU processes.
            var list = new DetailKit.ProcessList(
                root,
                Loc.T("common.top-processes"),
                Loc.T("detail.gpu.top-processes.engine"), 96,
                Loc.T("common.usage"), 56,
                firstSecondary: true);
            FrameworkElement listRoot = list.Root;

            var sets = new List<GpuRowSet>();
            tabs.SelectionChanged += selected =>
            {
                if (selected >= 0 && selected < sets.Count)
                    s_lastSelectedGpuIndex = sets[selected].DeviceIndex;
            };
            var page = new DetailKit.Page
            {
                Title = Loc.T("detail.gpu.title"),
                Root = root,
                Header = header,
            };

            page.Update = snapshot =>
            {
                if (snapshot == null)
                {
                    return;
                }

                bool present = snapshot.GpuAvailable;
                chartCard.Visibility = present ? Visibility.Visible : Visibility.Collapsed;
                emptyHost.Visibility = present ? Visibility.Collapsed : Visibility.Visible;
                tabsCard.Visibility = present ? Visibility.Visible : Visibility.Collapsed;
                listRoot.Visibility = present ? Visibility.Visible : Visibility.Collapsed;
                if (!present)
                {
                    header.Big = null;
                    return;
                }

                chart.Set(snapshot.GpuHistory, snapshot.SampleIntervalMs);

                List<GpuInfo> gpus = snapshot.Gpus;
                if (gpus != null)
                {
                    SyncGpus(tabs, sets, gpus);
                }

                // 溫度 joins the utilisation in the header, the CPU page's shape ("2% · 48°C"), and
                // it belongs to the GPU on screen — not to GPU 0, which the old cell showed.
                string temperature = null;
                if (gpus != null && gpus.Count > 0)
                {
                    int shown = tabs.Selected;
                    if (shown < 0 || shown >= gpus.Count)
                    {
                        shown = 0;
                    }

                    string text = gpus[shown].TemperatureText;
                    if (!string.IsNullOrEmpty(text) && text != "—")
                    {
                        temperature = text;
                    }
                }

                header.Big = temperature != null
                    ? string.Format("{0:F0}% · {1}", snapshot.GpuPercent, temperature)
                    : string.Format("{0:F0}%", snapshot.GpuPercent);
                header.BigSize = temperature != null ? 18 : DetailKit.HeaderTitleSize;

                list.Set(
                    snapshot.TopGpuProcesses,
                    process => process.Name,
                    TagOf,
                    process => process.GpuEngineName,
                    process => string.Format("{0:F1}%", process.GpuPercent));
            };

            return page;
        }

        private sealed class GpuRowSet
        {
            internal string Key;
            internal int DeviceIndex;
            internal WUXC.TextBlock Name;
            internal Run Utilization;
            internal Run Power;
            internal Run Fan;
            internal Run Engine;
            internal Run Shared;
            internal WUXC.TextBlock Dedicated;
            internal WUXC.TextBlock Vram;
        }

        private static void SyncGpus(DetailKit.Tabs tabs, List<GpuRowSet> sets, List<GpuInfo> gpus)
        {
            int keepDeviceIndex = tabs.Selected >= 0 && tabs.Selected < sets.Count
                ? sets[tabs.Selected].DeviceIndex : s_lastSelectedGpuIndex;
            bool rebuild = sets.Count != gpus.Count;
            for (int i = 0; !rebuild && i < gpus.Count; i++)
            {
                if (sets[i].Key != GpuKey(gpus[i]))
                {
                    rebuild = true;
                }
            }

            if (rebuild)
            {
                tabs.Clear();
                sets.Clear();
                for (int i = 0; i < gpus.Count; i++)
                {
                    GpuInfo gpu = gpus[i];

                    var body = new WUXC.StackPanel { Spacing = DetailDensity.Spacing(6) };
                    DetailKit.StatsGrid nameGrid = DetailKit.Stats(body, 1, new Thickness(0));

                    var set = new GpuRowSet
                    {
                        Key = GpuKey(gpu),
                        DeviceIndex = gpu.Index,
                        Name = nameGrid.LabeledCell(0, 0, Loc.T("detail.gpu.label.name"), oneLine: true),
                    };

                    // 溫度 no longer takes a cell: it rides in the header with the percentage, the
                    // way the CPU page does ("2% · 48°C"), so the two pages read the same way.
                    // One quantity per row, in the release's own order. 共用 GPU 記憶體,
                    // 負載類型 ("Video Decode (27.8%)") and 專用 GPU 記憶體 all carry values wider
                    // than half a column once the Chinese label sits in front of them.
                    DetailKit.StatsGrid grid = DetailKit.Stats(body, 6, new Thickness(0, 2, 0, 0));
                    set.Utilization = grid.Cell(0, 0, Loc.T("detail.gpu.label.usage"));
                    set.Power = grid.Cell(1, 0, Loc.T("detail.gpu.label.power"));
                    set.Fan = grid.Cell(2, 0, Loc.T("detail.gpu.label.fan"));
                    set.Shared = grid.Cell(3, 0, Loc.T("detail.gpu.label.shared"));
                    set.Engine = grid.Cell(4, 0, Loc.T("detail.gpu.label.engine"));

                    // 專用 GPU 記憶體 | 數值 | （8 px）VRAM 百分比 — the release's three-part row,
                    // which is why this one cell is built from controls instead of two runs.
                    WUXC.StackPanel dedicatedCell = grid.ControlCell(
                        5, 0, Loc.T("detail.gpu.label.dedicated"));
                    set.Dedicated = new WUXC.TextBlock
                    {
                        FontSize = DetailKit.StatsFontSize,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextWrapping = TextWrapping.NoWrap,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    };
                    dedicatedCell.Children.Add(set.Dedicated);
                    set.Vram = new WUXC.TextBlock
                    {
                        FontSize = DetailKit.StatsFontSize,
                        Foreground = DetailKit.SecondaryText(),
                        Margin = new Thickness(8, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    dedicatedCell.Children.Add(set.Vram);

                    tabs.Add(GpuTabLabel(gpu, i), body);
                    sets.Add(set);
                }

                int selected = gpus.FindIndex(gpu => gpu.Index == keepDeviceIndex);
                if (selected < 0 && gpus.Count > 0) selected = 0;
                if (selected >= 0)
                {
                    tabs.Select(selected);
                    s_lastSelectedGpuIndex = gpus[selected].Index;
                }
            }

            for (int i = 0; i < gpus.Count && i < sets.Count; i++)
            {
                GpuInfo gpu = gpus[i];
                GpuRowSet set = sets[i];
                string gpuName = string.IsNullOrEmpty(gpu.Name) ? "—" : gpu.Name;
                if (set.Name.Text != gpuName)
                {
                    set.Name.Text = gpuName;
                    WUXC.ToolTipService.SetToolTip(set.Name, gpuName);
                }
                set.Utilization.Text = string.Format("{0:F0}%", gpu.UtilPercent);
                set.Power.Text = Or(gpu.PowerText);
                set.Fan.Text = Or(gpu.FanText);
                set.Engine.Text = Or(gpu.TopEngineText);
                set.Shared.Text = Or(gpu.SharedText);
                set.Dedicated.Text = Or(gpu.DedicatedText);
                set.Vram.Text = Or(gpu.VramPercentText);
            }
        }

        private static string GpuTabLabel(GpuInfo gpu, int index)
        {
            if (!string.IsNullOrEmpty(gpu.TabTitle))
            {
                return gpu.TabTitle;
            }

            return "GPU " + index;
        }

        private static string GpuKey(GpuInfo gpu) => gpu.Index + "|" + (gpu.Name ?? string.Empty);

        // ---------- 網路 ----------

        /// <summary>
        /// NetDetailView.xaml: 頁首 24-53 (the eye toggle in the header, the two 14 pt rate lines on
        /// the right) → 歷史圖 54-55 → 連線資訊帶 73-188 (連線 / 速率 / 標準 / 頻段 / 本機位址 /
        /// 公網 IPv4 / 公網 IPv6 / 本地延遲 / 公網延遲) → 進程清單 192-292.
        /// </summary>
        internal static DetailKit.Page Net()
        {
            var root = new WUXC.StackPanel { Spacing = DetailDensity.Spacing(8) };
            DetailKit.PageHeader header = DetailKit.Header(
                root, "\uE774", Loc.T("detail.net.title"), iconTopMargin: 0);

            // Header right: ↑ / ↓ at 13.5 pt with tabular numerals.
            var flow = new WUXC.StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var upLine = new WUXC.TextBlock
            {
                FontSize = DetailKit.NetFlowSize,
                HorizontalAlignment = HorizontalAlignment.Right,
                TextAlignment = TextAlignment.Right,
                TextWrapping = TextWrapping.NoWrap,
            };
            DetailKit.SetTabular(upLine);
            var downLine = new WUXC.TextBlock
            {
                FontSize = DetailKit.NetFlowSize,
                Foreground = DetailKit.SecondaryText(),
                HorizontalAlignment = HorizontalAlignment.Right,
                TextAlignment = TextAlignment.Right,
                TextWrapping = TextWrapping.NoWrap,
            };
            DetailKit.SetTabular(downLine);
            flow.Children.Add(upLine);
            flow.Children.Add(downLine);
            header.Trailing.Children.Add(flow);

            // Card 1: 60s bidirectional throughput chart.
            var chartHost = new WUXC.Grid();
            var chart = new DetailKit.DualChart(chartHost);
            DetailKit.SectionCard(root, DetailKit.ChartFrame(chartHost), DetailDensity.CardPadding(12, 6));

            // Card 2: Connection details, click-to-copy IPs, latencies.
            var bandHost = new WUXC.StackPanel();
            DetailKit.StatsGrid band = DetailKit.Stats(bandHost, 9, new Thickness(0));

            WUXC.TextBlock connBlock = band.Block(
                0, 0, Loc.T("detail.net.label.connection"), out Run conn, ellipsis: true);
            connBlock.HorizontalAlignment = HorizontalAlignment.Left;

            WUXC.TextBlock rateBlock = band.Block(
                1, 0, Loc.T("detail.net.label.rate"), out Run rate, ellipsis: true);
            rateBlock.HorizontalAlignment = HorizontalAlignment.Left;

            WUXC.TextBlock standardBlock = band.Block(
                2, 0, Loc.T("detail.net.label.standard"), out Run standard, ellipsis: true);
            WUXC.TextBlock bandBlock = band.Block(
                3, 0, Loc.T("detail.net.label.band"), out Run bandValue, ellipsis: true);

            // Three click-to-copy IP values. Public v4/v6 share the persistent privacy mask; the local
            // address always stays visible.
            var localIp = new IpCopyValue();
            WUXC.Grid localCell = band.LabeledControlCell(
                4, 0, Loc.T("detail.net.label.local-ipv4"), localIp.Button);
            WUXC.TextBlock localLabel = (WUXC.TextBlock)localCell.Children[0];

            var publicIpV4 = new IpCopyValue();
            band.LabeledControlCell(5, 0, Loc.T("detail.net.label.public-ipv4"), publicIpV4.Button);

            WUXC.TextBlock lanBlock = band.Block(
                6, 0, Loc.T("detail.net.label.lan-latency"), out Run lanRtt);
            WUXC.ToolTipService.SetToolTip(lanBlock, Loc.T("detail.net.tip.lan-latency"));

            WUXC.TextBlock publicRttBlock = band.Block(
                7, 0, Loc.T("detail.net.label.public-latency"), out Run publicRtt);
            WUXC.ToolTipService.SetToolTip(publicRttBlock, Loc.T("detail.net.tip.public-latency"));

            // Last row, so hiding it costs no gap at the bottom.
            var publicIpV6 = new IpCopyValue(echoAddress: true);
            WUXC.Grid publicV6Cell = band.LabeledControlCell(
                8, 0, Loc.T("detail.net.label.public-ipv6"), publicIpV6.Button);
            publicV6Cell.Visibility = Visibility.Collapsed;
            DetailKit.SectionCard(root, bandHost);

            // 公網 IP 遮蔽 — static state intentionally survives a newly-created detail page.
            var eyeIcon = FluentStyle.Icon(s_publicIpMasked ? "\uE8A7" : "\uE890");
            var eye = new WUXC.Button
            {
                Content = eyeIcon,
                Width = FluentStyle.IconButtonSize,
                Height = FluentStyle.IconButtonSize,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            FluentStyle.StyleButton(eye, ButtonLook.Subtle);
            eye.CornerRadius = new CornerRadius(FluentStyle.MiniRadius);
            UpdateEyeTooltip(eye);
            eye.Click += (s, e) =>
            {
                s_publicIpMasked = !s_publicIpMasked;
                publicIpV4.SetValue(publicIpV4.Value, s_publicIpMasked);
                publicIpV6.SetValue(publicIpV6.Value, s_publicIpMasked);
                eyeIcon.Glyph = s_publicIpMasked ? "\uE8A7" : "\uE890";
                UpdateEyeTooltip(eye);
            };
            header.ExtraSlot.Children.Add(eye);

            var list = new DetailKit.ProcessList(
                root,
                Loc.T("common.top-processes"),
                Loc.T("detail.net.top-processes.upload"), 72,
                Loc.T("detail.net.top-processes.download"), 72);

            var page = new DetailKit.Page
            {
                Title = Loc.T("detail.net.title"),
                Root = root,
                Header = header,
            };

            page.Update = snapshot =>
            {
                if (snapshot == null)
                {
                    return;
                }

                upLine.Text = "↑ " + NetRateFormatter.Format(snapshot.NetUpBytesPerSec);
                downLine.Text = "↓ " + NetRateFormatter.Format(snapshot.NetDownBytesPerSec);
                chart.Set(snapshot.NetUpHistory, snapshot.NetDownHistory, snapshot.SampleIntervalMs);

                NetInfo info = snapshot.NetInfo ?? NetInfo.Empty;
                string connectionText = ConnectionText(info);
                conn.Text = string.IsNullOrEmpty(connectionText)
                    ? Loc.T("detail.net.connection.disconnected")
                    : connectionText;

                rate.Text = Or(FormatLinkRate(info.LinkRxBps, info.LinkTxBps));
                standard.Text = Or(info.WifiStandard);
                bandValue.Text = Or(BandAndWidth(info));

                // The release collapsed 標準 / 頻段 outright while the adapter reports nothing.
                standardBlock.Visibility = string.IsNullOrEmpty(info.WifiStandard)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                bandBlock.Visibility = string.IsNullOrEmpty(BandAndWidth(info))
                    ? Visibility.Collapsed
                    : Visibility.Visible;

                localLabel.Text = Loc.T(info.LocalIp != null && info.LocalIp.IndexOf(':') >= 0
                    ? "detail.net.label.local-ipv6"
                    : "detail.net.label.local-ipv4");
                localIp.SetValue(info.LocalIp, masked: false);
                publicIpV4.SetValue(info.PublicIp, s_publicIpMasked);
                publicIpV6.SetValue(info.PublicIpV6, s_publicIpMasked);
                publicV6Cell.Visibility = string.IsNullOrEmpty(info.PublicIpV6)
                    ? Visibility.Collapsed
                    : Visibility.Visible;

                lanRtt.Text = FormatRtt(info.GatewayRttMs);
                publicRtt.Text = FormatRtt(info.PublicRttMs);

                list.Set(
                    snapshot.TopNetProcesses,
                    process => process.Name,
                    TagOf,
                    process => NetRateFormatter.Format(process.NetUpBytesPerSec),
                    process => NetRateFormatter.Format(process.NetDownBytesPerSec));
            };

            return page;
        }

        // Static like the release's s_publicIpMasked: opening another detail page does not
        // silently reveal public addresses after the user chose to hide them.
        private static bool s_publicIpMasked;

        private static void UpdateEyeTooltip(WUXC.Button eye)
        {
            WUXC.ToolTipService.SetToolTip(eye, Loc.T(s_publicIpMasked
                ? "detail.net.tip.show-public-ip"
                : "detail.net.tip.hide-public-ip"));
        }

        /// <summary>WinUI click-to-copy control with mask-aware display and release-style 1.2 s feedback.</summary>
        private sealed class IpCopyValue
        {
            private const string MaskedAddress = "••••••••";
            private readonly WUXC.TextBlock _text;
            private readonly bool _echoAddress;
            private readonly DispatcherTimer _copiedTimer;
            private string _value;
            private bool _masked;
            private bool _flashing;

            internal IpCopyValue(bool echoAddress = false)
            {
                _echoAddress = echoAddress;
                _text = new WUXC.TextBlock
                {
                    FontSize = DetailKit.StatsFontSize,

                    // IPv6 never fits one line, and an ellipsized address is a wrong address: the
                    // v6 value wraps instead (its tooltip still echoes the whole thing).
                    TextWrapping = echoAddress ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    TextTrimming = echoAddress ? TextTrimming.None : TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Button = new WUXC.HyperlinkButton
                {
                    Content = _text,
                    Padding = new Thickness(0),
                    BorderThickness = new Thickness(0),
                    Background = FluentStyle.Solid(Microsoft.UI.Colors.Transparent),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                Button.Click += (s, e) => Copy();
                _copiedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
                _copiedTimer.Tick += (s, e) =>
                {
                    _copiedTimer.Stop();
                    _flashing = false;
                    Refresh();
                };
                Refresh();
            }

            internal WUXC.HyperlinkButton Button { get; }
            internal string Value => _value;

            internal void SetValue(string value, bool masked)
            {
                _value = string.IsNullOrWhiteSpace(value) ? null : value;
                _masked = masked;
                if (!_flashing) Refresh();
            }

            private void Refresh()
            {
                bool hasValue = !string.IsNullOrEmpty(_value);
                Button.IsEnabled = hasValue;
                _text.Text = !hasValue ? "—" : _masked ? MaskedAddress : _value;
                string tip = hasValue ? Loc.T("common.copy") : null;
                if (_echoAddress && hasValue && !_masked)
                    tip += "\n" + _value;
                WUXC.ToolTipService.SetToolTip(Button, tip);
            }

            private void Copy()
            {
                if (string.IsNullOrEmpty(_value)) return;
                try
                {
                    var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    package.SetText(_value);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                    _flashing = true;
                    _text.Text = Loc.T("common.copied");
                    _copiedTimer.Stop();
                    _copiedTimer.Start();
                    WUXC.ToolTipService.SetToolTip(Button, Loc.T("common.copied"));
                }
                catch (Exception ex)
                {
                    Logger.WarnOnce("detail-net-copy", "複製地址到剪貼簿失敗", ex);
                }
            }
        }

        private static string ConnectionText(NetInfo info)
        {
            if (info == null || string.IsNullOrEmpty(info.ConnectionType))
            {
                return null;
            }

            return string.IsNullOrEmpty(info.Ssid)
                ? info.ConnectionType
                : info.ConnectionType + " (" + info.Ssid + ")";
        }

        private static string BandAndWidth(NetInfo info)
        {
            if (info == null)
            {
                return null;
            }

            if (string.IsNullOrEmpty(info.WifiBand))
            {
                return info.WifiChannelWidth;
            }

            return string.IsNullOrEmpty(info.WifiChannelWidth)
                ? info.WifiBand
                : info.WifiBand + " · " + info.WifiChannelWidth;
        }

        /// <summary>Negotiated link rate (bits/s): one figure when both directions match, "rx / tx"
        /// otherwise — the way an adapter reports an asymmetric link.</summary>
        private static string FormatLinkRate(long rx, long tx)
        {
            if (rx <= 0 && tx <= 0)
            {
                return null;
            }

            if (rx == tx)
            {
                return FormatBitsPerSec(rx);
            }

            return (rx > 0 ? FormatBitsPerSec(rx) : "—")
                   + " / "
                   + (tx > 0 ? FormatBitsPerSec(tx) : "—");
        }

        private static string FormatBitsPerSec(long bitsPerSec)
        {
            if (bitsPerSec >= 1000000000L)
            {
                return (bitsPerSec / 1000000000.0).ToString("0.##") + " Gbps";
            }

            if (bitsPerSec >= 1000000L)
            {
                return (bitsPerSec / 1000000.0).ToString("0.#") + " Mbps";
            }

            if (bitsPerSec >= 1000L)
            {
                return (bitsPerSec / 1000L) + " Kbps";
            }

            return bitsPerSec + " bps";
        }

        /// <summary>ICMP RTT: -1 = unknown, 0 = below the clock's resolution.</summary>
        private static string FormatRtt(long milliseconds)
        {
            if (milliseconds < 0)
            {
                return "—";
            }

            return milliseconds == 0 ? "<1 ms" : milliseconds + " ms";
        }

        private static string Or(string value) => string.IsNullOrEmpty(value) ? "—" : value;

        /// <summary>The release's tag chip appears only when the sampler turned it on.</summary>
        private static string TagOf(ProcessInfo process)
        {
            return process.TagVisibility.ToString() == "Visible" ? process.TagText : null;
        }
    }
}
