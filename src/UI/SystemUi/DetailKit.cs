using System;
using System.Collections.Generic;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using WUXC = Microsoft.UI.Xaml.Controls;
using WUXM = Microsoft.UI.Xaml.Media;
using WUXS = Microsoft.UI.Xaml.Shapes;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// Builders for the five detail pages, rebuilt against the old WPF release's own XAML
    /// (<c>git show HEAD:src/UI/Details/*DetailView.xaml</c>) instead of the mini-player language
    /// the first WinUI port borrowed from the settings surface.
    ///
    /// The five pages share one shape, and that shape is the release's, not a new arrangement:
    /// <list type="number">
    /// <item>頁首 — <c>Grid Margin="0,2,0,4"</c>: a 24 px icon (top margin 3, K8 px right gap) and
    /// the 22 pt title with the pin slot, plus the live 22 pt figure right-aligned
    /// (CpuDetailView.xaml 19-37, RamDetailView.xaml 21-33, NetDetailView.xaml 24-49,
    /// DiskDetailView.xaml 26-37, GpuDetailView.xaml 21-32).</item>
    /// <item>歷史圖 — <c>Border Padding="0,4" Height="124"</c> (CpuDetailView.xaml 33-35).</item>
    /// <item>統計格 — two equal columns, one label/value per cell, 12 pt: label in the secondary
    /// brush, value in the primary one, 8 px between rows and 8 px from the left column to the
    /// right one (CpuDetailView.xaml 40-110, RamDetailView.xaml 46-87, GpuDetailView.xaml 97-208,
    /// DiskDetailView.xaml 81-155, NetDetailView.xaml 73-188).</item>
    /// <item>行程清單 — <c>Border Padding="0,4"</c>, 6 px spacing, a fixed 216 px scroller and rows
    /// at <c>Margin="0,5"</c> (CpuDetailView.xaml 112-160, NetDetailView.xaml 192-292, …).</item>
    /// </list>
    ///
    /// There is no card, no inset block, no section header and no divider inside a release page:
    /// the old pages sat straight on the acrylic, so nothing here paints a surface. The old
    /// iNKORE/FluentWpfCore controls (FontIcon, Pivot, HyperlinkButton, FollowTagPanel) are only
    /// metrics references — the elements below are their WinUI 3 equivalents.
    ///
    /// Contract with <see cref="DetailPages"/>/<see cref="DetailPages2"/> and
    /// <see cref="DetailWindowUi"/>: a page tree is built once; per-tick updates change data text,
    /// chart geometry, composition widths and transform-driven gauges (gotcha §54), but never
    /// rebuild the visual tree.
    /// </summary>
    internal static class DetailKit
    {
        // --- Start Menu–style detail page metrics -----------------------------------------

        /// <summary>Sentinel tag marking Start Menu section cards for in-place backdrop/theme updates.</summary>
        internal const string SectionCardTag = "FluentMonitor.StartMenuSectionCard";

        /// <summary>The header's title/live-figure tier: 20 pt SemiBold on all five pages.</summary>
        internal const double HeaderTitleSize = 20;

        /// <summary>The header's leading icon: 22 px with an 8 px right gap.</summary>
        internal const double HeaderIconSize = 22;

        /// <summary>The header row's own margin (the shell header host supplies outer padding).</summary>
        internal static readonly Thickness HeaderMargin = new Thickness(0, 0, 0, 0);

        /// <summary>The history chart block height inside its section card.</summary>
        internal const double ChartHeight = 104;

        /// <summary>Inner drawing height inside the history frame.</summary>
        internal const double ChartInnerHeight = ChartHeight - 6;

        /// <summary>The per-core bar chart block height inside the CPU chart card.</summary>
        internal const double PerCoreHeight = 64;

        /// <summary>Inner drawing height inside the per-core frame.</summary>
        internal const double PerCoreInnerHeight = PerCoreHeight - 6;

        /// <summary>Every stat cell and every process row is 12 pt.</summary>
        internal const double StatsFontSize = 12;

        /// <summary>Compact stat row spacing inside a section card (scaled by DetailDensity).</summary>
        internal const double StatsGap = 5.5;

        /// <summary>Spacing between rounded process row items inside the process section card.</summary>
        internal const double ProcessRowGap = 1.5;

        /// <summary>網路 keeps its two header rate lines at 13.5 pt with tabular numerals.</summary>
        internal const double NetFlowSize = 13.5;

        /// <summary>Pivot headers: 13 pt, 20 px apart on a 28 px strip inside device cards.</summary>
        internal const double PivotHeaderSize = 13;

        internal const double PivotHeaderGap = 20;

        internal const double PivotHeaderHeight = 28;

        /// <summary>The 10 pt tag chip next to a process name.</summary>
        internal const double TagFontSize = 10;

        // --- brushes & shared helpers -----------------------------------------------------

        internal static WUXM.Brush SecondaryText() => FluentStyle.SecondaryText();

        /// <summary>The 1 px rule (<see cref="FluentStyle.Separator"/>).</summary>
        internal static Border Divider() => FluentStyle.Separator();

        /// <summary>Applies tabular numeral alignment so live telemetry digits stay column-aligned.</summary>
        internal static void SetTabular(WUXC.TextBlock block)
        {
            if (block == null) return;
            try { Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(block, FontNumeralAlignment.Tabular); }
            catch { }
        }

        /// <summary>Wraps a page section (charts, telemetry stats, or process list) in a Start Menu–style
        /// translucent rounded card and appends it to <paramref name="host"/>.</summary>
        internal static WUXC.Border SectionCard(WUXC.StackPanel host, UIElement child, Thickness? padding = null, bool painted = true)
        {
            WUXC.Border card = FluentStyle.CreateFlyoutSectionCard(
                child,
                padding ?? DetailDensity.CardPadding(),
                painted);
            card.Tag = SectionCardTag;
            host?.Children.Add(card);
            return card;
        }

        /// <summary>Updates all Start Menu section cards inside <paramref name="root"/> in-place when
        /// Desktop Acrylic attaches/detaches or the theme updates (zero tree rebuild).</summary>
        internal static void RefreshSectionCards(UIElement root, bool painted)
        {
            if (root == null) return;
            if (root is WUXC.Border border && Equals(border.Tag, SectionCardTag))
            {
                border.Background = FluentStyle.StartMenuCardFill(painted);
                border.BorderBrush = FluentStyle.StartMenuCardStroke();
                return;
            }

            if (root is WUXC.Panel panel)
            {
                for (int i = 0; i < panel.Children.Count; i++)
                {
                    RefreshSectionCards(panel.Children[i], painted);
                }
            }
        }

        /// <summary>Small Fluent tooltip host that keeps the currently hovered datapoint live on refresh.</summary>
        internal sealed class ChartHoverTip
        {
            private readonly FrameworkElement _target;
            private readonly WUXC.TextBlock _text;
            private readonly Func<Windows.Foundation.Point, int> _hitTest;
            private readonly Func<int, string> _format;
            private int _index = -1;

            internal ChartHoverTip(FrameworkElement target,
                                   Func<Windows.Foundation.Point, int> hitTest,
                                   Func<int, string> format)
            {
                _target = target;
                _hitTest = hitTest;
                _format = format;
                _text = new WUXC.TextBlock
                {
                    FontSize = StatsFontSize,
                    TextWrapping = TextWrapping.NoWrap,
                };
                var border = new Border
                {
                    Padding = new Thickness(8, 4, 8, 4),
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    BorderBrush = FluentStyle.CardStroke(),
                    Background = FluentStyle.CardFill(),
                    Child = _text,
                };
                WUXC.ToolTipService.SetToolTip(_target, new WUXC.ToolTip { Content = border });

                _target.PointerMoved += (sender, args) =>
                {
                    _index = _hitTest(args.GetCurrentPoint(_target).Position);
                    Refresh();
                };
                _target.PointerExited += (sender, args) =>
                {
                    _index = -1;
                    _text.Text = string.Empty;
                };
            }

            internal void Refresh()
            {
                _text.Text = _index >= 0 ? (_format(_index) ?? string.Empty) : string.Empty;
            }
        }

        // --- the history frame ------------------------------------------------------------

        /// <summary>
        /// <c>Border Background="Transparent" BorderThickness="0" Padding="0,4" Height="124"</c>
        /// around whatever chart the page puts in it — every page declares exactly this block.
        /// </summary>
        internal static Border ChartFrame(FrameworkElement chart, double height = ChartHeight)
        {
            return new Border
            {
                Background = FluentStyle.Solid(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0, DetailDensity.Spacing(3), 0, DetailDensity.Spacing(3)),
                Height = DetailDensity.Chart(height),
                Child = chart,
            };
        }

        // --- the header row ---------------------------------------------------------------

        /// <summary>
        /// The view header all five release pages declared themselves: a
        /// <c>Grid Margin="0,2,0,4"</c> whose left <c>StackPanel</c> runs a 24 px icon, the 22 pt
        /// title and the pin slot, and whose right side carries the live figure at 22 pt. The
        /// window parks its real pin/close buttons in <see cref="PageHeader.Slot"/> /
        /// <see cref="PageHeader.CloseSlot"/> — the same hand-off the old shell did with its
        /// <c>PinSlotHost</c> ContentControl.
        /// </summary>
        internal static PageHeader Header(WUXC.StackPanel host, string glyph, string title,
                                          string big = null, double iconTopMargin = 3)
        {
            var header = new PageHeader(glyph, title, big, iconTopMargin);
            host.Children.Add(header.Root);
            return header;
        }

        /// <summary>One page header. <see cref="Big"/> and <see cref="Subtitle"/> are text-only paths.</summary>
        internal sealed class PageHeader
        {
            private const string FallbackGlyph = "\uE7C3";
            private readonly WUXC.TextBlock _big;
            private readonly WUXC.TextBlock _subtitle;

            internal PageHeader(string glyph, string title, string big, double iconTopMargin)
            {
                var left = new WUXC.StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                WUXC.FontIcon icon = FluentStyle.Icon(
                    string.IsNullOrEmpty(glyph) ? FallbackGlyph : glyph, HeaderIconSize);
                icon.VerticalAlignment = VerticalAlignment.Center;
                icon.Margin = new Thickness(0, iconTopMargin, 8, 0);
                left.Children.Add(icon);

                var titles = new WUXC.StackPanel { VerticalAlignment = VerticalAlignment.Center };
                titles.Children.Add(new WUXC.TextBlock
                {
                    Text = title ?? string.Empty,
                    FontSize = HeaderTitleSize,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });

                // Deliberate addition: collapsed unless a page sets a subtitle.
                _subtitle = new WUXC.TextBlock
                {
                    FontSize = StatsFontSize,
                    Foreground = SecondaryText(),
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Visibility = Visibility.Collapsed,
                };
                titles.Children.Add(_subtitle);
                left.Children.Add(titles);

                // Page-owned header extra slot (網路's 公網 IP eye toggle).
                ExtraSlot = new WUXC.StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0),
                };
                left.Children.Add(ExtraSlot);

                _big = new WUXC.TextBlock
                {
                    Text = big ?? string.Empty,
                    FontSize = HeaderTitleSize,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0),
                    Visibility = string.IsNullOrEmpty(big) ? Visibility.Collapsed : Visibility.Visible,
                };
                SetTabular(_big);

                Trailing = new WUXC.StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                var right = new WUXC.StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                right.Children.Add(Trailing);
                right.Children.Add(_big);

                Root = new WUXC.Grid
                {
                    Margin = HeaderMargin,
                    Background = FluentStyle.Solid(Microsoft.UI.Colors.Transparent),
                };
                Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                WUXC.Grid.SetColumn(left, 0);
                Root.Children.Add(left);
                WUXC.Grid.SetColumn(right, 1);
                Root.Children.Add(right);
            }

            internal WUXC.Grid Root { get; }

            /// <summary>Right of the title, owned by the page (網路's eye toggle).</summary>
            internal WUXC.StackPanel ExtraSlot { get; }

            /// <summary>Left of the big figure (網路 puts its two rate lines here).</summary>
            internal WUXC.StackPanel Trailing { get; }

            /// <summary>The live headline figure; null/empty hides it (網路 shows rates instead).</summary>
            internal string Big
            {
                set
                {
                    _big.Text = value ?? string.Empty;
                    _big.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
                }
            }

            /// <summary>
            /// The headline figure's own size: 22 pt normally, 18 pt when the CPU page pairs the
            /// temperature with the percentage so the pair never crowds the pin button on a 420 DIP
            /// window (<c>CpuDetailView.xaml.cs</c> 74-82 did exactly that).
            /// </summary>
            internal double BigSize
            {
                set => _big.FontSize = value > 0 ? value : HeaderTitleSize;
            }

            internal string Subtitle
            {
                set
                {
                    _subtitle.Text = value ?? string.Empty;
                    _subtitle.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
                }
            }
        }

        // --- the two-column stat grid -----------------------------------------------------

        /// <summary>
        /// The release's 統計格 in its own cell order, one «標籤：值» per row across the full
        /// content width at 12 pt, <see cref="StatsGap"/> between rows.
        /// <para>
        /// The release itself used two equal columns, which works for short English labels but not
        /// here: a Chinese label is twice as wide and the value grows with the data
        /// (「執行時間：12天 23:59:59」, 「已提交：38.4 GB / 107.5 GB」, 「負載類型：Video Decode (27.8%)」),
        /// so a cell that fits today wraps tomorrow. A wrapped «標籤：值» leaves its first line
        /// half empty and the block stops reading as a table — measured at 12 pt, six of the
        /// five pages' cells cross the ~150 DIP half column. One quantity per row keeps every
        /// label on one left edge and can never wrap.
        /// </para>
        /// </summary>
        internal static StatsGrid Stats(WUXC.StackPanel host, int rows, Thickness margin)
        {
            var grid = new WUXC.Grid { Margin = margin };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < rows; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }

            host.Children.Add(grid);
            return new StatsGrid(grid, rows);
        }

        /// <summary>One stat grid. <see cref="Cell"/> hands back the value <see cref="Run"/> — the tick path.</summary>
        internal sealed class StatsGrid
        {
            private readonly WUXC.Grid _grid;
            private readonly int _rows;

            internal StatsGrid(WUXC.Grid grid, int rows)
            {
                _grid = grid;
                _rows = Math.Max(1, rows);
            }

            internal WUXC.Grid Root => _grid;

            /// <summary>
            /// One «標籤：值» cell as a single wrapping <see cref="TextBlock"/> with two runs — the
            /// release's own form on the CPU/記憶體/網路 pages (label run secondary, value run
            /// primary) — and returns the value run.
            /// </summary>
            internal Run Cell(int row, int column, string label, int span = 1, bool ellipsis = false)
            {
                Block(row, column, label, out Run value, span, ellipsis);
                return value;
            }

            /// <summary>
            /// A cell whose block itself needs tuning — alignment, a tooltip, collapse — while the
            /// value stays a live <see cref="Run"/>. 網路's cells all work this way.
            /// </summary>
            internal WUXC.TextBlock Block(int row, int column, string label, out Run value,
                                          int span = 1, bool ellipsis = false)
            {
                WUXC.TextBlock block = LabelValueBlock(label, out value, ellipsis);
                Place(block, row, column, span);
                return block;
            }

            /// <summary>
            /// A cell whose label and value are two text blocks (Auto + * columns), the form the
            /// release used where the value must be able to ellipsize on its own — the device NAME
            /// rows (DiskDetailView.xaml 95-104, GpuDetailView.xaml 80-90) and 公網 IPv6.
            /// </summary>
            /// <param name="oneLine">
            /// Keep the value on a single line and let it ellipsize instead of wrapping — the device
            /// NAME rows ("AMD Ryzen 7 7800X3D 8-Core Processor" is ~330 DIP at 12 pt, wider than the
            /// 320 DIP content width). A name that wraps pushes the whole cell to two lines and the
            /// row stops lining up with its neighbours; the callers put the full string in a tooltip.
            /// </param>
            internal WUXC.TextBlock LabeledCell(int row, int column, string label, bool oneLine = false,
                                                int span = 1)
            {
                var inner = new WUXC.Grid();
                inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var labelBlock = new WUXC.TextBlock
                {
                    Text = label ?? string.Empty,
                    FontSize = StatsFontSize,
                    Foreground = SecondaryText(),
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Top,
                };
                WUXC.Grid.SetColumn(labelBlock, 0);
                inner.Children.Add(labelBlock);

                var value = new WUXC.TextBlock
                {
                    Text = "--",
                    FontSize = StatsFontSize,
                    TextWrapping = oneLine ? TextWrapping.NoWrap : TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Top,
                };
                WUXC.Grid.SetColumn(value, 1);
                inner.Children.Add(value);

                Place(inner, row, column, span);
                return value;
            }

            /// <summary>A labelled control cell with a finite-width value column (public IPv6).</summary>
            internal WUXC.Grid LabeledControlCell(int row, int column, string label, FrameworkElement value, int span = 1)
            {
                var inner = new WUXC.Grid();
                inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var labelBlock = new WUXC.TextBlock
                {
                    Text = label ?? string.Empty,
                    FontSize = StatsFontSize,
                    Foreground = SecondaryText(),
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                WUXC.Grid.SetColumn(labelBlock, 0);
                inner.Children.Add(labelBlock);

                if (value != null)
                {
                    value.VerticalAlignment = VerticalAlignment.Center;
                    WUXC.Grid.SetColumn(value, 1);
                    inner.Children.Add(value);
                }

                Place(inner, row, column, span);
                return inner;
            }

            /// <summary>A cell that ends in a control instead of a run (網路's two IP cells).</summary>
            internal WUXC.StackPanel ControlCell(int row, int column, string label, int span = 1)
            {
                var panel = new WUXC.StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                panel.Children.Add(new WUXC.TextBlock
                {
                    Text = label ?? string.Empty,
                    FontSize = StatsFontSize,
                    Foreground = SecondaryText(),
                    VerticalAlignment = VerticalAlignment.Center,
                });

                Place(panel, row, column, span);
                return panel;
            }

            private void Place(FrameworkElement element, int row, int column, int span)
            {
                // The row index is what places a cell: the grid has one column, so every cell spans
                // the whole width. column/span stay in the signature so the call sites still read
                // like the release's cell order.
                WUXC.Grid.SetRow(element, Math.Max(0, Math.Min(_rows - 1, row)));
                WUXC.Grid.SetColumn(element, 0);
                WUXC.Grid.SetColumnSpan(element, 1);
                element.Margin = CellMargin(row);
                _grid.Children.Add(element);
            }

            private Thickness CellMargin(int row)
            {
                bool lastRow = row >= _rows - 1;
                return new Thickness(0, 0, 0, lastRow ? 0.0 : DetailDensity.Spacing(StatsGap));
            }
        }

        /// <summary>
        /// A «標籤：值» text block whose label run is secondary and whose value run is primary.
        /// Uses tabular numerals so live figures stay rock-steady every tick.
        /// </summary>
        internal static WUXC.TextBlock LabelValueBlock(string label, out Run value, bool ellipsis = false)
        {
            var block = new WUXC.TextBlock
            {
                FontSize = StatsFontSize,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = ellipsis ? TextTrimming.CharacterEllipsis : TextTrimming.None,
            };
            SetTabular(block);

            block.Inlines.Add(new Run { Text = label ?? string.Empty, Foreground = SecondaryText() });
            value = new Run { Text = "--" };
            block.Inlines.Add(value);
            return block;
        }

        // --- per-core bar chart (the release's CpuCoresChart) -----------------------------

        /// <summary>
        /// The release's <c>CpuCoresChart</c> in its 80 px frame (CpuDetailView.xaml 37-39): one
        /// rounded column per logical core, a full-height track behind a bottom-anchored accent
        /// fill. <c>CpuCoresChart.cs</c> derived the column as
        /// <c>barWidth = min(slotWidth - 2×BarPadding, MaxBarWidth)</c> with
        /// <c>BarPadding 2</c>, <c>MaxBarWidth 16</c>, <c>CornerRadius 4</c> and a fill opacity of
        /// 48/255; the same numbers are used here, with the fill scaled instead of re-laid out so a
        /// tick never costs a layout pass.
        /// </summary>
        internal sealed class PerCoreChart
        {
            private const double MaxBarWidth = 16.0;
            private const double BarPadding = 2.0;
            private const double MaxCornerRadius = 4.0;
            private const byte FillAlpha = 0x54;
            private const byte TrackAlphaLight = 0x12;
            private const byte TrackAlphaDark = 0x16;

            private readonly WUXC.Grid _grid;
            private readonly double _height;
            private readonly List<Border> _fills = new List<Border>();
            private readonly List<WUXM.ScaleTransform> _scales = new List<WUXM.ScaleTransform>();
            private readonly List<ColumnDefinition> _columns = new List<ColumnDefinition>();
            private readonly ChartHoverTip _tip;
            private IReadOnlyList<double> _values;
            private double _radius = MaxCornerRadius;

            internal PerCoreChart(WUXC.StackPanel host, double height = PerCoreInnerHeight)
            {
                _height = Math.Max(16.0, height);
                _grid = new WUXC.Grid
                {
                    Height = _height,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Background = FluentStyle.Solid(Microsoft.UI.Colors.Transparent),
                };
                _tip = new ChartHoverTip(_grid, HitTest, FormatTip);
                _grid.SizeChanged += (sender, args) =>
                {
                    if (_values != null) UpdateCornerRadius(_values.Count);
                };
                host.Children.Add(_grid);
            }

            internal FrameworkElement Root => _grid;

            internal void Set(IReadOnlyList<double> values)
            {
                _values = values;
                if (values == null || values.Count == 0)
                {
                    _tip.Refresh();
                    return;
                }

                Windows.UI.Color accent = FluentStyle.AccentColor;
                while (_fills.Count < values.Count)
                {
                    var column = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
                    _columns.Add(column);
                    _grid.ColumnDefinitions.Add(column);

                    int index = _fills.Count;
                    var slot = new WUXC.Grid
                    {
                        Margin = new Thickness(BarPadding, 0, BarPadding, 0),
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                    };
                    var trackColor = FluentStyle.IsLight
                        ? Windows.UI.Color.FromArgb(TrackAlphaLight, 0, 0, 0)
                        : Windows.UI.Color.FromArgb(TrackAlphaDark, 0xFF, 0xFF, 0xFF);
                    var track = new Border
                    {
                        Height = _height,
                        MaxWidth = MaxBarWidth,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        CornerRadius = new CornerRadius(_radius),
                        Background = FluentStyle.Solid(trackColor),
                        IsHitTestVisible = false,
                    };
                    var scale = new WUXM.ScaleTransform { ScaleX = 1.0, ScaleY = 0.0, CenterY = _height };
                    var fill = new Border
                    {
                        Height = _height,
                        MaxWidth = MaxBarWidth,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        CornerRadius = new CornerRadius(_radius),
                        Background = FluentStyle.Solid(Windows.UI.Color.FromArgb(FillAlpha, accent.R, accent.G, accent.B)),
                        RenderTransform = scale,
                        IsHitTestVisible = false,
                    };
                    slot.Children.Add(track);
                    slot.Children.Add(fill);
                    WUXC.Grid.SetColumn(slot, index);
                    _grid.Children.Add(slot);
                    _fills.Add(fill);
                    _scales.Add(scale);
                }

                UpdateCornerRadius(values.Count);
                for (int i = 0; i < values.Count && i < _scales.Count; i++)
                {
                    double value = values[i];
                    if (double.IsNaN(value) || double.IsInfinity(value)) value = 0.0;
                    _scales[i].ScaleY = Math.Max(0.0, Math.Min(1.0, value / 100.0));
                }
                _tip.Refresh();
            }

            private int HitTest(Windows.Foundation.Point point)
            {
                if (_values == null || _values.Count == 0 || point.Y < 0 || point.Y > _height)
                    return -1;
                double width = _grid.ActualWidth > 1.0 ? _grid.ActualWidth : 300.0;
                double slotWidth = width / _values.Count;
                double barWidth = Math.Min(slotWidth - BarPadding * 2.0, MaxBarWidth);
                for (int i = 0; i < _values.Count; i++)
                {
                    double centre = (i + 0.5) * slotWidth;
                    if (point.X >= centre - barWidth / 2.0 && point.X <= centre + barWidth / 2.0)
                        return i;
                }
                return -1;
            }

            private string FormatTip(int index)
            {
                if (_values == null || index < 0 || index >= _values.Count)
                    return string.Empty;
                return "CPU " + index + " · " + _values[index].ToString("F0") + "%";
            }

            private void UpdateCornerRadius(int count)
            {
                if (count <= 0) return;
                double width = _grid.ActualWidth > 1.0 ? _grid.ActualWidth : 300.0;
                double barWidth = Math.Min(width / count - BarPadding * 2.0, MaxBarWidth);
                double radius = Math.Max(1.0, Math.Min(MaxCornerRadius, barWidth / 2.0));
                if (Math.Abs(radius - _radius) < 0.05) return;
                _radius = radius;
                foreach (Border bar in _fills) bar.CornerRadius = new CornerRadius(radius);
            }
        }

        // --- per-process list -------------------------------------------------------------

        /// <summary>
        /// The release's per-process block: 16 px process icon + 8 px gap, a star name/tag cell,
        /// up to two value columns, and the fixed 216 px scroller. The WinUI rows keep their
        /// ProcessInfo snapshot for context-menu actions, and share the release's description /
        /// svchost tooltip and terminate-process flow through <see cref="DetailProcessInteractions"/>.
        /// </summary>
        internal sealed class ProcessList
        {
            private const int MaxRows = 8;
            private const double ValueGap = 14.0;

            private readonly WUXC.TextBlock[] _names = new WUXC.TextBlock[MaxRows];
            private readonly WUXC.Border[] _chips = new WUXC.Border[MaxRows];
            private readonly WUXC.TextBlock[] _chipTexts = new WUXC.TextBlock[MaxRows];
            private readonly WUXC.Border[] _rowBorders = new WUXC.Border[MaxRows];
            private readonly WUXC.Image[] _icons = new WUXC.Image[MaxRows];
            private readonly WUXC.TextBlock[] _toolTipTitles = new WUXC.TextBlock[MaxRows];
            private readonly WUXC.TextBlock[] _toolTipDetails = new WUXC.TextBlock[MaxRows];
            private readonly ProcessInfo[] _items = new ProcessInfo[MaxRows];
            private readonly WUXC.TextBlock[] _first = new WUXC.TextBlock[MaxRows];
            private readonly WUXC.TextBlock[] _second = new WUXC.TextBlock[MaxRows];
            private readonly bool _hasSecond;

            /// <summary>How many of the eight rows this density tier shows (8 / 6 / 4).</summary>
            private readonly int _visibleRows;

            // The snapshot carries MaxRows processes; a density tier shows _visibleRows of them, so
            // the pager below the list flips between the pages instead of dropping the rest
            // (2026-11-26 review 2.4: the popup may never scroll, but it may not lose data either).
            private IReadOnlyList<ProcessInfo> _source;
            private Func<ProcessInfo, string> _nameOf;
            private Func<ProcessInfo, string> _tagOf;
            private Func<ProcessInfo, string> _firstOf;
            private Func<ProcessInfo, string> _secondOf;
            private WUXC.Border _pager;
            private WUXC.TextBlock _pagerText;
            private int _page;
            private int _pages = 1;
            private int _count;

            internal ProcessList(WUXC.StackPanel host, string title,
                                 string firstHeader, double firstWidth,
                                 string secondHeader = null, double secondWidth = 0,
                                 bool firstSecondary = false)
            {
                _visibleRows = DetailDensity.ProcessRows(MaxRows);
                var body = new WUXC.StackPanel { Spacing = DetailDensity.Spacing(4) };

                var header = new WUXC.Grid();
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                AddValueColumns(header, firstWidth, secondWidth, secondHeader != null);

                var titleBlock = new WUXC.TextBlock
                {
                    Text = title ?? string.Empty,
                    FontSize = StatsFontSize,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = SecondaryText(),
                };
                WUXC.Grid.SetColumn(titleBlock, 0);
                header.Children.Add(titleBlock);
                AddHeaderCell(header, firstHeader, 1);
                if (secondHeader != null)
                    AddHeaderCell(header, secondHeader, 3);

                body.Children.Add(header);
                body.Children.Add(Divider());
                _hasSecond = firstHeader != null && secondHeader != null;

                var rows = new WUXC.StackPanel();
                for (int i = 0; i < MaxRows; i++)
                {
                    WUXC.Border row = BuildRow(i, firstWidth, secondWidth, firstSecondary);
                    _rowBorders[i] = row;
                    rows.Children.Add(row);
                }

                // Deliberately no ScrollViewer: the rows size the list, the list sizes the card.
                body.Children.Add(rows);

                // The pager is the only affordance that exists because this list may not scroll: it
                // names which rows of how many are on screen and flips to the next page. A density
                // tier that shows 4 of 8 therefore hides nothing — the other 4 are one click away
                // and the label says so (2026-11-26 review 2.4).
                _pagerText = new WUXC.TextBlock
                {
                    FontSize = TagFontSize,
                    Foreground = SecondaryText(),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                WUXC.Grid.SetColumn(_pagerText, 0);

                var prev = PagerButton("\uE76B", Loc.T("detail.list.prev"));
                var next = PagerButton("\uE76C", Loc.T("detail.list.next"));
                prev.Click += (s, e) => FlipPage(-1);
                next.Click += (s, e) => FlipPage(1);
                var buttons = new WUXC.StackPanel
                {
                    Orientation = WUXC.Orientation.Horizontal,
                    Spacing = 2,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                buttons.Children.Add(prev);
                buttons.Children.Add(next);
                WUXC.Grid.SetColumn(buttons, 1);

                var pagerGrid = new WUXC.Grid();
                pagerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                pagerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                pagerGrid.Children.Add(_pagerText);
                pagerGrid.Children.Add(buttons);

                _pager = new WUXC.Border
                {
                    Margin = new Thickness(0, DetailDensity.Spacing(2), 0, 0),
                    Padding = new Thickness(0),
                    Background = FluentStyle.Solid(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Visibility = Visibility.Collapsed,
                    Child = pagerGrid,
                };
                body.Children.Add(_pager);

                Root = SectionCard(host, body);
            }

            internal WUXC.Border Root { get; }

            internal void Set(IReadOnlyList<ProcessInfo> items,
                               Func<ProcessInfo, string> name,
                               Func<ProcessInfo, string> tag,
                               Func<ProcessInfo, string> first,
                               Func<ProcessInfo, string> second)
            {
                // The page index survives a sample tick on purpose: the raw list is re-sorted every
                // tick, and resetting to page 0 would fight the user's finger once per second.
                _source = items;
                _count = items?.Count ?? 0;
                _nameOf = name;
                _tagOf = tag;
                _firstOf = first;
                _secondOf = second;
                _pages = Math.Max(1, (_count + _visibleRows - 1) / _visibleRows);
                if (_page >= _pages)
                {
                    _page = _pages - 1;
                }

                if (_page < 0)
                {
                    _page = 0;
                }

                RenderPage();
            }

            /// <summary>Paints the rows of the current page. Nothing is dropped: the rows a density
            /// tier does not show on this page are the same rows the pager reaches on the next one.</summary>
            private void RenderPage()
            {
                int offset = _page * _visibleRows;
                for (int i = 0; i < MaxRows; i++)
                {
                    int index = offset + i;
                    bool visible = index < _count && i < _visibleRows && _source != null;
                    _rowBorders[i].Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                    if (!visible)
                    {
                        _items[i] = null;
                        continue;
                    }

                    ProcessInfo item = _source[index];
                    _items[i] = item;
                    _names[i].Text = Or(_nameOf?.Invoke(item));
                    _icons[i].Source = DetailProcessIconBridge.Resolve(item.ExePath);
                    DetailProcessInteractions.UpdateTooltip(_toolTipTitles[i], _toolTipDetails[i], item);

                    string tagText = _tagOf?.Invoke(item);
                    bool hasTag = !string.IsNullOrEmpty(tagText);
                    _chipTexts[i].Text = hasTag ? tagText : string.Empty;
                    _chips[i].Visibility = hasTag ? Visibility.Visible : Visibility.Collapsed;

                    _first[i].Text = Or(_firstOf?.Invoke(item));
                    if (_hasSecond && _second[i] != null)
                        _second[i].Text = Or(_secondOf?.Invoke(item));
                }

                if (_pager == null)
                {
                    return;
                }

                bool paging = _pages > 1;
                _pager.Visibility = paging ? Visibility.Visible : Visibility.Collapsed;
                if (paging && _pagerText != null)
                {
                    int shown = Math.Min(_count - offset, _visibleRows);
                    _pagerText.Text = Loc.F(
                        "detail.list.pager", offset + 1, offset + shown, _count, _page + 1, _pages);
                }
            }

            private void FlipPage(int delta)
            {
                int next = _page + delta;
                if (next < 0)
                {
                    next = _pages - 1;
                }
                else if (next >= _pages)
                {
                    next = 0;
                }

                if (next == _page)
                {
                    return;
                }

                _page = next;
                RenderPage();
                Logger.Debug("详情程序清单：翻到第 " + (_page + 1) + "/" + _pages + " 页（每页 "
                             + _visibleRows + " 项，共 " + _count + " 项）");
            }

            private static WUXC.Button PagerButton(string glyph, string tooltip)
            {
                var button = new WUXC.Button
                {
                    Content = FluentStyle.Icon(glyph, 10),
                    Width = 24,
                    Height = 24,
                    Padding = new Thickness(0),
                };
                FluentStyle.StyleButton(button, ButtonLook.Subtle);
                WUXC.ToolTipService.SetToolTip(button, tooltip);
                return button;
            }

            private static string Or(string value) => string.IsNullOrEmpty(value) ? "--" : value;

            private WUXC.Border BuildRow(int index, double firstWidth, double secondWidth, bool firstSecondary)
            {
                var row = new WUXC.Grid
                {
                    Background = FluentStyle.Solid(Microsoft.UI.Colors.Transparent),
                };
                // 16 px icon + 8 px gap + star name/tag cell + value columns.
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                AddValueColumns(row, firstWidth, secondWidth, secondWidth > 0);

                _icons[index] = new WUXC.Image
                {
                    Width = 16,
                    Height = 16,
                    Margin = new Thickness(0, 0, 8, 0),
                    Stretch = WUXM.Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                WUXC.Grid.SetColumn(_icons[index], 0);
                row.Children.Add(_icons[index]);

                var nameCell = new WUXC.Grid { VerticalAlignment = VerticalAlignment.Center };
                nameCell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                nameCell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                _names[index] = new WUXC.TextBlock
                {
                    FontSize = StatsFontSize,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap,
                };
                WUXC.Grid.SetColumn(_names[index], 0);
                nameCell.Children.Add(_names[index]);

                _chipTexts[index] = new WUXC.TextBlock
                {
                    FontSize = TagFontSize,
                    Foreground = SecondaryText(),
                };
                _chips[index] = new WUXC.Border
                {
                    Margin = new Thickness(6, 0, 0, 0),
                    Padding = new Thickness(4, 0.5, 4, 0.5),
                    CornerRadius = new CornerRadius(3),
                    BorderThickness = new Thickness(1),
                    BorderBrush = FluentStyle.CardStroke(),
                    Background = FluentStyle.Solid(Microsoft.UI.Colors.Transparent),
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = Visibility.Collapsed,
                    Child = _chipTexts[index],
                };
                WUXC.Grid.SetColumn(_chips[index], 1);
                nameCell.Children.Add(_chips[index]);

                WUXC.Grid.SetColumn(nameCell, 1);
                row.Children.Add(nameCell);

                _first[index] = ValueBlock(firstSecondary);
                WUXC.Grid.SetColumn(_first[index], 2);
                row.Children.Add(_first[index]);

                if (secondWidth > 0)
                {
                    _second[index] = ValueBlock(false);
                    WUXC.Grid.SetColumn(_second[index], 4);
                    row.Children.Add(_second[index]);
                }

                // Rounded Start Menu–style hover container so each process row feels responsive.
                double padV = DetailDensity.Spacing(3.5);
                double gapV = DetailDensity.Spacing(ProcessRowGap);
                var transparent = FluentStyle.Solid(Microsoft.UI.Colors.Transparent);
                var container = new WUXC.Border
                {
                    CornerRadius = new CornerRadius(FluentStyle.FlyoutRowRadius),
                    Padding = new Thickness(6, padV, 6, padV),
                    Margin = new Thickness(-6, gapV, -6, gapV),
                    Background = transparent,
                    Child = row,
                };
                container.PointerEntered += (s, e) => container.Background = FluentStyle.SubtleHoverBrush();
                container.PointerExited += (s, e) => container.Background = transparent;
                container.PointerCaptureLost += (s, e) => container.Background = transparent;
                container.PointerPressed += (s, e) => container.Background = FluentStyle.SubtlePressedBrush();
                container.PointerReleased += (s, e) => container.Background = FluentStyle.SubtleHoverBrush();

                WUXC.ToolTip tip = DetailProcessInteractions.CreateTooltip(
                    out _toolTipTitles[index], out _toolTipDetails[index]);
                WUXC.ToolTipService.SetToolTip(container, tip);
                DetailProcessInteractions.AttachKillMenu(container, () => _items[index]);
                return container;
            }

            private static WUXC.TextBlock ValueBlock(bool secondary)
            {
                var block = new WUXC.TextBlock
                {
                    FontSize = StatsFontSize,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Right,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                SetTabular(block);

                // Do NOT write "Foreground = secondary ? SecondaryText() : null": assigning null to
                // the brush leaves the run without any paint and the whole value column renders blank.
                if (secondary)
                {
                    block.Foreground = SecondaryText();
                }

                return block;
            }

            private static void AddValueColumns(WUXC.Grid grid, double firstWidth, double secondWidth, bool hasSecond)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(1.0, firstWidth)) });
                if (hasSecond)
                {
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ValueGap) });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(1.0, secondWidth)) });
                }
            }

            private static void AddHeaderCell(WUXC.Grid header, string text, int column)
            {
                if (text == null)
                    return;

                var block = new WUXC.TextBlock
                {
                    Text = text,
                    FontSize = StatsFontSize,
                    TextAlignment = TextAlignment.Right,
                    Foreground = SecondaryText(),
                };
                WUXC.Grid.SetColumn(block, column);
                header.Children.Add(block);
            }
        }

        // --- sparkline (the release's UsageHistoryChart) ----------------------------------

        /// <summary>
        /// The 60 s history line: an accent area at 0.18 over a 1.5 px stroke, drawn by hand
        /// (the release's chart did the same, gotcha §18).
        /// </summary>
        internal sealed class Sparkline
        {
            private const int HistoryCapacity = 60;
            private readonly WUXC.Grid _host;
            private readonly WUXS.Polygon _area;
            private readonly WUXS.Polyline _line;
            private readonly double _height;
            private readonly ChartHoverTip _tip;
            private IReadOnlyList<double> _values;
            private int _intervalMs = 1000;
            private int _startIndex;

            internal Sparkline(WUXC.Grid host, double height = ChartInnerHeight)
            {
                Windows.UI.Color accent = FluentStyle.AccentColor;
                _height = Math.Max(16.0, height);
                _host = host;
                _host.Background = FluentStyle.Solid(Microsoft.UI.Colors.Transparent);
                _area = new WUXS.Polygon
                {
                    Fill = FluentStyle.Solid(Windows.UI.Color.FromArgb(0x2E, accent.R, accent.G, accent.B)),
                    IsHitTestVisible = false,
                };
                _line = new WUXS.Polyline
                {
                    Stroke = FluentStyle.Accent(),
                    StrokeThickness = 1.5,
                    StrokeLineJoin = WUXM.PenLineJoin.Round,
                    IsHitTestVisible = false,
                };
                _host.Children.Add(_area);
                _host.Children.Add(_line);
                _tip = new ChartHoverTip(_host, HitTest, FormatTip);
                _host.SizeChanged += (sender, args) =>
                {
                    if (_values != null) Set(_values, _intervalMs);
                };
            }

            internal FrameworkElement Root => _host;

            /// <summary>60-tick history, oldest first; startup gaps stay empty on the left.</summary>
            internal void Set(IReadOnlyList<double> values, int intervalMs = 1000)
            {
                _values = values;
                _intervalMs = Math.Max(1, intervalMs);
                int count = values?.Count ?? 0;
                _startIndex = Math.Max(0, HistoryCapacity - count);
                if (count == 0)
                {
                    _area.Points = new WUXM.PointCollection();
                    _line.Points = new WUXM.PointCollection();
                    _tip.Refresh();
                    return;
                }

                double width = _host.ActualWidth > 1.0 ? _host.ActualWidth : 300.0;
                double step = width / (HistoryCapacity - 1);
                double height = _height;
                var line = new WUXM.PointCollection();
                for (int i = 0; i < count; i++)
                {
                    double value = values[i];
                    if (double.IsNaN(value) || double.IsInfinity(value)) value = 0;
                    double y = height - (Math.Max(0.0, Math.Min(100.0, value)) / 100.0 * (height - 2.0)) - 1.0;
                    line.Add(new Windows.Foundation.Point((_startIndex + i) * step, y));
                }

                var area = new WUXM.PointCollection();
                foreach (Windows.Foundation.Point point in line) area.Add(point);
                area.Add(new Windows.Foundation.Point(width, height));
                area.Add(new Windows.Foundation.Point(_startIndex * step, height));
                _line.Points = line;
                _area.Points = area;
                _tip.Refresh();
            }

            private int HitTest(Windows.Foundation.Point point)
            {
                if (_values == null || _values.Count < 2) return -1;
                double width = _host.ActualWidth > 1.0 ? _host.ActualWidth : 300.0;
                if (point.X < 0 || point.X > width) return -1;
                double step = width / (HistoryCapacity - 1);
                int globalIndex = Math.Max(0, Math.Min(HistoryCapacity - 1, (int)Math.Round(point.X / step)));
                double tolerance = Math.Max(step * 0.5, 8.0);
                if (Math.Abs(point.X - globalIndex * step) > tolerance) return -1;
                int index = globalIndex - _startIndex;
                return index >= 0 && index < _values.Count ? index : -1;
            }

            private string FormatTip(int index)
            {
                if (_values == null || index < 0 || index >= _values.Count) return string.Empty;
                return HistoryTimeFormatter.Ago(59 - (_startIndex + index), _intervalMs)
                    + " · " + _values[index].ToString("F0") + "%";
            }
        }

        /// <summary>
        /// The 網路 page's bidirectional chart (the release's <c>NetThroughputChart</c>): ↑ upload
        /// grows up from the centreline, ↓ download mirrors down, both halves share one symmetric
        /// maximum so the two directions are directly comparable.
        /// </summary>
        internal sealed class DualChart
        {
            private const int HistoryCapacity = 60;
            private readonly WUXC.Grid _host;
            private readonly WUXS.Polygon _upArea;
            private readonly WUXS.Polygon _downArea;
            private readonly WUXS.Polyline _upLine;
            private readonly WUXS.Polyline _downLine;
            private readonly double _height;
            private readonly ChartHoverTip _tip;
            private IReadOnlyList<long> _upValues;
            private IReadOnlyList<long> _downValues;
            private int _upStart;
            private int _downStart;
            private int _intervalMs = 1000;

            internal DualChart(WUXC.Grid host, double height = ChartInnerHeight)
            {
                Windows.UI.Color accent = FluentStyle.AccentColor;
                _height = Math.Max(16.0, height);
                _host = host;
                _host.Background = FluentStyle.Solid(Microsoft.UI.Colors.Transparent);
                _upArea = new WUXS.Polygon
                {
                    Fill = FluentStyle.Solid(Windows.UI.Color.FromArgb(0x2E, accent.R, accent.G, accent.B)),
                    IsHitTestVisible = false,
                };
                _downArea = new WUXS.Polygon
                {
                    Fill = FluentStyle.Solid(Windows.UI.Color.FromArgb(0x1A, accent.R, accent.G, accent.B)),
                    IsHitTestVisible = false,
                };
                _upLine = new WUXS.Polyline
                {
                    Stroke = FluentStyle.Accent(),
                    StrokeThickness = 1.5,
                    StrokeLineJoin = WUXM.PenLineJoin.Round,
                    IsHitTestVisible = false,
                };
                _downLine = new WUXS.Polyline
                {
                    Stroke = SecondaryText(),
                    StrokeThickness = 1.5,
                    StrokeLineJoin = WUXM.PenLineJoin.Round,
                    IsHitTestVisible = false,
                };
                var baseline = new Border
                {
                    Height = 1,
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = FluentStyle.RowSeparator(),
                    IsHitTestVisible = false,
                };
                _host.Children.Add(_upArea);
                _host.Children.Add(_downArea);
                _host.Children.Add(baseline);
                _host.Children.Add(_upLine);
                _host.Children.Add(_downLine);
                _tip = new ChartHoverTip(_host, HitTest, FormatTip);
                _host.SizeChanged += (sender, args) =>
                {
                    if (_upValues != null || _downValues != null)
                        Set(_upValues, _downValues, _intervalMs);
                };
            }

            internal FrameworkElement Root => _host;

            internal void Set(IReadOnlyList<long> up, IReadOnlyList<long> down, int intervalMs = 1000)
            {
                _upValues = up;
                _downValues = down;
                _intervalMs = Math.Max(1, intervalMs);
                _upStart = Math.Max(0, HistoryCapacity - (up?.Count ?? 0));
                _downStart = Math.Max(0, HistoryCapacity - (down?.Count ?? 0));

                double width = _host.ActualWidth > 1.0 ? _host.ActualWidth : 300.0;
                double half = (_height - 2.0) / 2.0;
                double centre = _height / 2.0;
                double peak = Math.Max(1.0, Math.Max(Peak(up), Peak(down)));
                _upLine.Points = Line(up, _upStart, width, centre, half, peak, -1.0);
                _downLine.Points = Line(down, _downStart, width, centre, half, peak, 1.0);
                _upArea.Points = Area(_upLine.Points, width, centre, _upStart);
                _downArea.Points = Area(_downLine.Points, width, centre, _downStart);
                _tip.Refresh();
            }

            private int HitTest(Windows.Foundation.Point point)
            {
                if ((_upValues == null || _upValues.Count < 2) && (_downValues == null || _downValues.Count < 2))
                    return -1;
                double width = _host.ActualWidth > 1.0 ? _host.ActualWidth : 300.0;
                if (point.X < 0 || point.X > width) return -1;
                double step = width / (HistoryCapacity - 1);
                int index = Math.Max(0, Math.Min(HistoryCapacity - 1, (int)Math.Round(point.X / step)));
                if (Math.Abs(point.X - index * step) > Math.Max(step * 0.5, 8.0)) return -1;
                bool hasUp = _upValues != null && index >= _upStart && index < _upStart + _upValues.Count;
                bool hasDown = _downValues != null && index >= _downStart && index < _downStart + _downValues.Count;
                return hasUp || hasDown ? index : -1;
            }

            private string FormatTip(int index)
            {
                bool hasUp = _upValues != null && index >= _upStart && index < _upStart + _upValues.Count;
                bool hasDown = _downValues != null && index >= _downStart && index < _downStart + _downValues.Count;
                if (!hasUp && !hasDown) return string.Empty;
                long up = hasUp ? _upValues[index - _upStart] : 0;
                long down = hasDown ? _downValues[index - _downStart] : 0;
                string upText = hasUp ? NetRateFormatter.Format(up) : "—";
                string downText = hasDown ? NetRateFormatter.Format(down) : "—";
                return HistoryTimeFormatter.Ago(59 - index, _intervalMs) + " · ↑ " + upText + "  ↓ " + downText;
            }

            private static double Peak(IReadOnlyList<long> values)
            {
                double peak = 0.0;
                if (values == null) return peak;
                for (int i = 0; i < values.Count; i++)
                    if (values[i] > peak) peak = values[i];
                return peak;
            }

            private static WUXM.PointCollection Line(IReadOnlyList<long> values, int start, double width,
                double centre, double half, double peak, double direction)
            {
                var points = new WUXM.PointCollection();
                if (values == null || values.Count == 0) return points;
                double step = width / (HistoryCapacity - 1);
                for (int i = 0; i < values.Count; i++)
                {
                    double value = Math.Max(0.0, Math.Min(peak, values[i]));
                    points.Add(new Windows.Foundation.Point((start + i) * step,
                        centre + direction * (value / peak * half)));
                }
                return points;
            }

            private static WUXM.PointCollection Area(WUXM.PointCollection line, double width, double centre, int start)
            {
                var area = new WUXM.PointCollection();
                foreach (Windows.Foundation.Point point in line) area.Add(point);
                if (area.Count > 0)
                {
                    area.Add(new Windows.Foundation.Point(width, centre));
                    area.Add(new Windows.Foundation.Point(start * width / (HistoryCapacity - 1), centre));
                }
                return area;
            }
        }

        // --- 記憶體 composition bar ------------------------------------------------------

        /// <summary>
        /// The release's <c>MemoryCompositionBar</c> (RamDetailView.xaml 40-41): one 10 px bar whose
        /// four segments are 使用中 / 已修改 / 備用(cached) / 可用, in that order and with the release's
        /// accent alphas (RamDetailView.xaml.cs 78-84 for the values, 130-138 for the colours).
        /// Segment widths are star columns, so a tick rewrites four GridLengths and nothing else.
        /// </summary>
        internal static CompositionBar Composition(WUXC.StackPanel host, double height = 10)
        {
            var bar = new CompositionBar(height);
            host.Children.Add(bar.Root);
            return bar;
        }

        /// <summary>Four segments, accent alphas only — no hand-rolled palette.</summary>
        internal sealed class CompositionBar
        {
            private readonly ColumnDefinition[] _columns;
            private readonly Border[] _segments;
            private readonly ChartHoverTip _tip;
            private long[] _values = new long[4];

            internal CompositionBar(double height)
            {
                double h = Math.Max(4.0, height);
                Windows.UI.Color accent = FluentStyle.AccentColor;
                _columns = new ColumnDefinition[4];
                _segments = new Border[4];
                var grid = new WUXC.Grid { Background = FluentStyle.Solid(Microsoft.UI.Colors.Transparent) };
                for (int i = 0; i < 4; i++)
                {
                    _columns[i] = new ColumnDefinition { Width = new GridLength(i == 3 ? 1.0 : 0.0, GridUnitType.Star) };
                    grid.ColumnDefinitions.Add(_columns[i]);
                    _segments[i] = new Border
                    {
                        Height = h,
                        Background = SegmentBrush(i, accent),
                        CornerRadius = new CornerRadius(
                            i == 0 ? h / 2.0 : 0.0,
                            i == 3 ? h / 2.0 : 0.0,
                            i == 3 ? h / 2.0 : 0.0,
                            i == 0 ? h / 2.0 : 0.0),
                        IsHitTestVisible = false,
                    };
                    WUXC.Grid.SetColumn(_segments[i], i);
                    grid.Children.Add(_segments[i]);
                }

                Root = new Border
                {
                    Height = h,
                    CornerRadius = new CornerRadius(h / 2.0),
                    Background = FluentStyle.Solid(Windows.UI.Color.FromArgb(0x08, accent.R, accent.G, accent.B)),
                    Child = grid,
                };
                _tip = new ChartHoverTip(Root, HitTest, FormatTip);
            }

            internal Border Root { get; }

            private static WUXM.Brush SegmentBrush(int index, Windows.UI.Color accent)
            {
                byte alpha = index switch
                {
                    0 => (byte)0xFF,
                    1 => (byte)0x66,
                    2 => (byte)0x1A,
                    _ => (byte)0x08,
                };
                return FluentStyle.Solid(Windows.UI.Color.FromArgb(alpha, accent.R, accent.G, accent.B));
            }

            internal void Set(long inUse, long modified, long standby, long available)
            {
                _values = new[]
                {
                    Math.Max(0L, inUse),
                    Math.Max(0L, modified),
                    Math.Max(0L, standby),
                    Math.Max(0L, available),
                };
                long total = 0;
                for (int i = 0; i < _values.Length; i++) total += _values[i];
                for (int i = 0; i < _columns.Length; i++)
                {
                    double share = total > 0 ? _values[i] * 1000.0 / total : 0.0;
                    _columns[i].Width = new GridLength(share, GridUnitType.Star);
                }
                _tip.Refresh();
            }

            private int HitTest(Windows.Foundation.Point point)
            {
                if (_values == null || _values.Length < 4 || point.Y < 0 || point.Y > Root.ActualHeight)
                    return -1;
                double width = Root.ActualWidth;
                if (width <= 0 || point.X < 0 || point.X > width) return -1;
                double total = 0;
                for (int i = 0; i < 4; i++) total += _values[i];
                if (total <= 0) return -1;
                double cumulative = 0;
                for (int i = 0; i < 4; i++)
                {
                    cumulative += _values[i] / total * width;
                    if (point.X <= cumulative) return i;
                }
                return 3;
            }

            private string FormatTip(int index)
            {
                if (index < 0 || index >= _values.Length) return string.Empty;
                string[] keys =
                {
                    "detail.ram.composition.in-use",
                    "detail.ram.composition.modified",
                    "detail.ram.composition.standby",
                    "detail.ram.composition.available",
                };
                return Loc.T(keys[index]) + " · " + Formatter.Size(_values[index]);
            }
        }

        // --- device pivots (the release's TabControl + Pivot style) -----------------------

        /// <summary>
        /// The 磁碟/GPU pages put one pivot header per device (<c>TabControl x:Name="DiskTabs"</c> /
        /// <c>GpuTabs</c>) using iNKORE's <c>TabControlPivotStyle</c> with compact overrides —
        /// 13 pt headers, <c>PivotHeaderItemMargin 0,0,24,0</c>, <c>PivotItemMargin 0,2,0,0</c>, a
        /// 30 px item height and an accent underline under the selected one
        /// (DiskDetailView.xaml 55-71, GpuDetailView.xaml 52-68). Switching only flips
        /// <see cref="UIElement.Visibility"/>, so every device body keeps updating exactly like the
        /// old TabControl's bindings did.
        /// </summary>
        internal static Tabs TabStrip(WUXC.StackPanel host)
        {
            var tabs = new Tabs();
            host.Children.Add(tabs.Root);
            return tabs;
        }

        /// <summary>A pivot row: headers on top, one visible body underneath.</summary>
        internal sealed class Tabs
        {
            private readonly WUXC.StackPanel _headers;
            private readonly WUXC.StackPanel _bodies;
            private readonly List<WUXC.TextBlock> _labels = new List<WUXC.TextBlock>();
            private readonly List<Border> _underlines = new List<Border>();
            private readonly List<UIElement> _bodiesByIndex = new List<UIElement>();
            private int _selected = -1;

            internal Tabs()
            {
                _headers = new WUXC.StackPanel { Orientation = Orientation.Horizontal };
                _bodies = new WUXC.StackPanel { Margin = new Thickness(0, DetailDensity.Spacing(8), 0, 0) };

                Root = new WUXC.StackPanel();
                Root.Children.Add(_headers);
                Root.Children.Add(Divider());
                Root.Children.Add(_bodies);
            }

            internal WUXC.StackPanel Root { get; }

            internal int Selected => _selected;

            internal event Action<int> SelectionChanged;

            internal void Clear()
            {
                _headers.Children.Clear();
                _bodies.Children.Clear();
                _labels.Clear();
                _underlines.Clear();
                _bodiesByIndex.Clear();
                _selected = -1;
            }

            internal void Add(string label, UIElement content)
            {
                if (content == null)
                {
                    return;
                }

                int index = _bodiesByIndex.Count;

                var caption = new WUXC.TextBlock
                {
                    Text = label ?? string.Empty,
                    FontSize = PivotHeaderSize,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = SecondaryText(),
                };

                var button = new WUXC.Button
                {
                    Content = caption,
                    Height = PivotHeaderHeight,
                    Padding = new Thickness(0, 0, 0, 2),
                    MinWidth = 0,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                FluentStyle.StyleButton(button, ButtonLook.Subtle);
                button.Click += (s, e) => Select(index);

                var underline = new Border
                {
                    Height = 2,
                    CornerRadius = new CornerRadius(1),
                    Background = FluentStyle.Accent(),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Visibility = Visibility.Collapsed,
                };

                var cell = new WUXC.Grid
                {
                    Height = PivotHeaderHeight,
                    Margin = new Thickness(0, 0, PivotHeaderGap, 0),
                };
                cell.Children.Add(button);
                cell.Children.Add(underline);

                _headers.Children.Add(cell);
                _labels.Add(caption);
                _underlines.Add(underline);

                content.Visibility = Visibility.Collapsed;
                _bodies.Children.Add(content);
                _bodiesByIndex.Add(content);

                if (_selected < 0)
                {
                    _selected = 0;
                }

                ApplySelection();
            }

            internal void Select(int index)
            {
                if (index < 0 || index >= _bodiesByIndex.Count || index == _selected)
                {
                    return;
                }

                _selected = index;
                ApplySelection();
                SelectionChanged?.Invoke(index);
            }

            private void ApplySelection()
            {
                for (int i = 0; i < _bodiesByIndex.Count; i++)
                {
                    bool on = i == _selected;
                    _bodiesByIndex[i].Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                    _labels[i].FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
                    _labels[i].Foreground = on ? FluentStyle.Accent() : SecondaryText();
                    _underlines[i].Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                }
            }
        }

        // --- page contract ---------------------------------------------------------------

        /// <summary>
        /// One detail column: the tree is built once, <see cref="Update"/> only rewrites text and
        /// scales, and <see cref="Title"/> also feeds the window's title.
        /// </summary>
        internal sealed class Page
        {
            internal string Title;
            internal UIElement Root;
            internal PageHeader Header;
            internal Action<SystemSnapshot> Update;
        }
    }
}
