using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Color = Windows.UI.Color;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using WUX = Microsoft.UI.Xaml;
using WUXC = Microsoft.UI.Xaml.Controls;
using WUXM = Microsoft.UI.Xaml.Media;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// The settings surface, built as WinUI 3 XAML (code, not .xaml: this project is a WPF project,
    /// and its .xaml files compile as WPF XAML — WinUI 3 markup would need its own class library and
    /// metadata provider).
    ///
    /// Every metric, colour, radius and duration comes from <see cref="FluentStyle"/>, which is the
    /// translation of the reference implementation
    /// (github.com/Salyts/Taskbar-Fluent-Media-Player, taskbar-fluent-media-player.wh.cpp, settings
    /// surface at lines 23784-29560; MIT). Where this file still spells a number out, the comment
    /// names the reference function and line it comes from.
    ///
    /// Reference structure reproduced here, in the reference's own terms:
    ///
    ///  * a hand-built navigation pane — MakeNavItem (28594-28626): 36 px items on a 40 px step
    ///    (4/2 margins), 16 px Segoe Fluent Icons glyph, 14 px icon/label spacing, 14/0/12 padding,
    ///    subtle-hover fill on the selected item (NavSelect 28567) and an accent pill (3×16) that
    ///    stretches toward its destination and settles behind it (NavMovePill 28541-28565);
    ///  * the pane is 240 px (shell grid 28786-28800) with 4/12/4/0 padding, the list in a scroller
    ///    and a footer under it — an icon row, the accent primary button, the credit line
    ///    (28802-28868);
    ///  * pages — BuildPage 28351-28370: 28 px SemiBold title (0/4/0/14), 14 px SemiBold section
    ///    headers (2/24/0/8), content margin 28/16/28/28, entrance offset 16;
    ///  * cards — MakeCard 28325-28336: 8 px radius, 1 px stroke, 14/4 padding, 4 px bottom margin,
    ///    translucent over the backdrop; a 1 px rule between rows of the same card
    ///    (renderCardInto 28434-28438);
    ///  * rows — MakeRow 26101-26132: two equal columns, 44 px minimum, 4/6 padding, label plus a
    ///    12 px/60 % description, control centred in column 1 and stretched for pickers and sliders
    ///    (26123-26127);
    ///  * expanders — AttachExpander 28255-28323: the master row becomes the header, a 10 px chevron
    ///    (32×32, subtle) rotates 0↔180 in 200 ms, the body slides from -8 px over 220 ms and fades
    ///    over 180 ms, its opacity is 1.0 or 0.45 by the master switch, and its rows are inset 40 px
    ///    on the right so their controls line up under the header's switch (28440); the fold state
    ///    survives a rebuild, as it does in s_expanderOpen (28249-28251);
    ///  * the scroll edges carry a 28 px fade whose opacity ramps over the first 24 px of travel
    ///    (UpdateScrollFades 28689-28696);
    ///  * page changes fade the old page out over 90 ms and rebuild with the entrance transition
    ///    (SwitchToPage 28580-28592); every animation goes through FluentStyle.MotionOn, which is the
    ///    system's 动画效果 switch, read live.
    ///
    /// Deliberate deviations from the reference, both documented at the code site:
    ///
    ///  * switches, sliders and pickers stay the stock WinUI controls, styled through
    ///    <see cref="FluentStyle.StyleToggleSwitch"/> and <see cref="FluentStyle.ApplyAccentResources"/>,
    ///    instead of the reference's hand-drawn 40×20 switch (BuildControl 25509-25573) and custom
    ///    slider (25575+). FluentStyle is this project's single token/styling module and already ships
    ///    the toggle styling; porting the widgets here would put styling outside it;
    ///  * the GPU / 磁盘 / 网络 expander bodies stay interactive while their sampling mask is off
    ///    (the reference always gates the body on the master switch, 28299) — that is pre-existing
    ///    behaviour of this page, not a visual one, so it is preserved.
    ///
    /// Every value is read from <see cref="SettingsModel"/> and written back through it, so the
    /// plumbing is unchanged from the WPF window this replaced.
    /// </summary>
    internal static partial class SettingsUi
    {
        // ---- the few reference numbers FluentStyle does not carry ---------------------------
        //
        // NavMovePill 28556-28560: an 110 ms stretch stage and a 250 ms settle stage.
        private const int PillStretchMs = 110;
        private const int PillSettleMs = 250;

        // BuildNavList 28635: Canvas::SetLeft(pill, 4.0) — the pill sits on the item's left edge.
        private const double PillLeft = 4;

        // UpdateScrollFades 28661-28662: the fade reaches full strength after 24 px of travel.
        private const double ScrollFadeRamp = 24.0;

        // MakeScrollFade 28661: the 28 DIP edge is also 28 layers of 1 DIP. Derived from the height
        // FluentStyle carries, so the two cannot drift apart into a short edge.
        private static readonly int ScrollFadeStripCount = (int)FluentStyle.ScrollFadeHeight;

        // renderCardInto 28440: expander-body rows are inset by the chevron's 32 px plus the header's
        // 8 px spacing, so their controls line up under the header's switch.
        private const double ExpanderBodyInset = FluentStyle.IconButtonSize + 8;

        // Shell 28794 / MakeNavItem 28614 / MakeScrollFade 28749.
        private static readonly Thickness NavPanePadding = new Thickness(4, 12, 4, 0);
        private static readonly Thickness NavItemMargin = new Thickness(4, FluentStyle.NavItemMarginV, 4, FluentStyle.NavItemMarginV);
        private static readonly Thickness FooterPadding = new Thickness(12, 8, 12, 12);

        // Footer icon row 28812-28819: Grid::ColumnSpacing(6).
        private const double FooterIconGap = 6;
        private static readonly Thickness ScrollFadeMargin = new Thickness(0, 0, 16, 0);

        private static bool _light;
        private static bool _mica;
        private static SettingsModel _model;
        private static int _page;
        private static int _pendingPage;
        private static bool _pageSwitching;

        private static WUXC.StackPanel _pagePanel;
        private static WUXC.ScrollViewer _pageScroller;
        private static ScrollFade _fadeTop;
        private static ScrollFade _fadeBottom;

        private static WUXC.StackPanel _navPanel;
        private static WUXC.Border _navPill;
        private static WUXC.Border _aboutUpdateDot;
        private static AboutUpdateViews _aboutViews;
        private static Storyboard _pillBoard;
        private static readonly List<WUXC.Button> _navButtons = new List<WUXC.Button>();
        private static readonly List<WUXC.Border> _navHighlights = new List<WUXC.Border>();

        private sealed class AboutUpdateViews
        {
            public WUXC.TextBlock StatusText;
            public WUXC.Button CheckButton;
            public WUXC.Button CancelButton;
            public WUXC.ProgressBar ProgressBar;
            public WUXC.StackPanel NotesHost;
            public WUXC.TextBlock NotesText;
            public WUXC.StackPanel ActionHost;
            public WUXC.Button DownloadButton;
            public WUXC.Button ViewReleaseButton;
            public string CurrentReleaseUrl;
        }

        /// <summary>Fold state per card, kept across rebuilds like the reference's s_expanderOpen
        /// (28249-28251).</summary>
        private static readonly Dictionary<string, bool> _expanderOpen = new Dictionary<string, bool>(StringComparer.Ordinal);

        private static readonly string[] NavIcons = { "\uE713", "\uE790", "\uE9D9", "\uE8D6", "\uE9E9", "\uE823", "\uE76F", "\uE946" };
        private static readonly string[] NavLabels =
        {
            "settings.nav.general", "settings.nav.taskbar", "settings.nav.monitor",
            "settings.nav.media", "settings.nav.audioviz", "settings.nav.clock",
            "settings.nav.separators", "settings.nav.about",
        };

        internal static UIElement Build(SettingsModel model, int initialPage = 0)
        {
            // The first XAML object must come after the XAML core exists, otherwise the class
            // factories answer RPC_E_WRONG_THREAD (the settings page is built before any island).
            WinUi.EnsureStarted();

            _model = model;
            _light = FluentStyle.ReadLightTheme();
            _mica = DwmMaterial.IsBackdropSupported;
            int clampedPage = Math.Max(0, Math.Min(NavLabels.Length - 1, initialPage));
            _page = clampedPage;
            _pendingPage = clampedPage;
            _pageSwitching = false;

            // One theme for the whole surface before any brush is created. The accent is pushed the
            // same way the reference repoints its root resources (28776-28782): controls this page
            // does not style by hand (check boxes, sliders, the picker's selection) land on it too.
            FluentStyle.SetTheme(_light, _mica);

            // Root background 28762: WindowBackground() — 243/243/243 light, 32/32/32 dark. The
            // reference paints its own mica layer *in front of* that root; here the backdrop is a
            // WinUI SystemBackdrop *behind* the XAML root (WinUiWindow.Show), so an opaque root would
            // hide it. Opaque only where there is no backdrop to show — the same split
            // FluentStyle.WindowBackground() documents.
            var root = new WUXC.Grid
            {
                Background = _mica
                    ? new WUXM.SolidColorBrush(Colors.Transparent)
                    : FluentStyle.WindowBackground(),
            };
            FluentStyle.ApplyAccentResources(root.Resources);
            ApplyAccentKeysAboveStyledControls(root.Resources);

            // Shell 28786-28800: 240 px pane + page column.
            root.ColumnDefinitions.Add(new WUXC.ColumnDefinition
            {
                Width = new WUX.GridLength(FluentStyle.NavPaneWidth, WUX.GridUnitType.Pixel),
            });
            root.ColumnDefinitions.Add(new WUXC.ColumnDefinition
            {
                Width = new WUX.GridLength(1, WUX.GridUnitType.Star),
            });

            WUXC.Grid nav = BuildNav();
            WUXC.Grid.SetColumn(nav, 0);
            root.Children.Add(nav);

            // Page scroll 28871-28886: the panel carries the 28/16/28/28 margin, the two fade strips
            // are appended after the scroller in the same column.
            _pagePanel = new WUXC.StackPanel { Margin = FluentStyle.PageMargin };
            _pageScroller = new WUXC.ScrollViewer
            {
                Content = _pagePanel,
                VerticalScrollBarVisibility = WUXC.ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = WUXC.ScrollBarVisibility.Disabled,
                HorizontalScrollMode = WUXC.ScrollMode.Disabled,
                VerticalScrollMode = WUXC.ScrollMode.Auto,
                Background = new WUXM.SolidColorBrush(Colors.Transparent),
            };
            _pageScroller.ViewChanged += (s, e) => UpdateScrollFades();
            _pageScroller.SizeChanged += (s, e) => UpdateScrollFades();
            _pageScroller.RegisterPropertyChangedCallback(WUXC.ScrollViewer.ScrollableHeightProperty,
                (d, p) => UpdateScrollFades());
            _pagePanel.SizeChanged += (s, e) => UpdateScrollFades();

            // Focus parking 28888-28903: without it a click on a non-focusable area made the island
            // jump back to the first text box.
            _pageScroller.IsTabStop = true;
            _pageScroller.UseSystemFocusVisuals = false;
            _pageScroller.PointerPressed += (s, e) => ParkFocus(e);

            WUXC.Grid.SetColumn(_pageScroller, 1);
            root.Children.Add(_pageScroller);

            _fadeTop = MakeScrollFade(atTop: true);
            _fadeBottom = MakeScrollFade(atTop: false);
            // 28738-28744: colours first — they follow the theme and the material — then the ramp,
            // which RenderPage's UpdateScrollFades settles right after.
            RefreshScrollFade(_fadeTop);
            RefreshScrollFade(_fadeBottom);
            WUXC.Grid.SetColumn(_fadeTop.Host, 1);
            WUXC.Grid.SetColumn(_fadeBottom.Host, 1);
            root.Children.Add(_fadeTop.Host);
            root.Children.Add(_fadeBottom.Host);

            RenderPage(_page, animate: false);
            return root;
        }

        /// <summary>28888-28903: a click that does not land on a focusable control parks the focus on
        /// the scroller instead of letting XAML pick the first text box of the page.</summary>
        private static void ParkFocus(WUX.Input.PointerRoutedEventArgs e)
        {
            try
            {
                var node = e.OriginalSource as DependencyObject;
                while (node != null)
                {
                    if (node is WUXC.Control control && control.IsTabStop) return;
                    node = WUXM.VisualTreeHelper.GetParent(node);
                }

                _pageScroller?.Focus(WUX.FocusState.Pointer);
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("settings-focus-park", "设置页焦点停放失败", ex);
            }
        }

        // ================================ navigation pane =================================

        private static WUXC.Grid BuildNav()
        {
            // Pane 28794: 4/12/4/0 padding, list in row 0, footer in row 1.
            var pane = new WUXC.Grid
            {
                Background = new WUXM.SolidColorBrush(Colors.Transparent),
                Padding = NavPanePadding,
            };
            pane.RowDefinitions.Add(new WUXC.RowDefinition { Height = new WUX.GridLength(1, WUX.GridUnitType.Star) });
            pane.RowDefinitions.Add(new WUXC.RowDefinition { Height = new WUX.GridLength(0, WUX.GridUnitType.Auto) });

            // BuildNavList 28629-28654: the pill is on a Canvas overlay over the items, never
            // hit-testable, and the pair scrolls together inside the pane's scroller.
            var host = new WUXC.Grid();
            var pillLayer = new WUXC.Canvas { IsHitTestVisible = false };

            // 28631-28640: 3 x 16 px, radius 1.5, accent fill, Canvas::SetLeft(4.0). Its travel is a
            // TranslateY on the render transform — NavMovePill animates that, never the layout.
            _navPill = new WUXC.Border
            {
                Width = FluentStyle.NavPillWidth,
                Height = FluentStyle.NavPillHeight,
                CornerRadius = new WUX.CornerRadius(1.5),
                Background = FluentStyle.Accent(),
                RenderTransform = new WUXM.CompositeTransform { TranslateY = PillTop(_page) },
            };
            WUXC.Canvas.SetLeft(_navPill, PillLeft);
            pillLayer.Children.Add(_navPill);

            _navPanel = new WUXC.StackPanel();
            _navButtons.Clear();
            _navHighlights.Clear();
            for (int i = 0; i < NavLabels.Length; i++)
            {
                int index = i;

                // MakeNavItem 28594-28626: 16 px glyph, 14 px spacing, 14/0/12 padding, 36 px high.
                var icon = FluentStyle.Icon(NavIcons[i], FluentStyle.NavIconSize);
                icon.Width = FluentStyle.NavIconSize;
                icon.VerticalAlignment = WUX.VerticalAlignment.Center;
                var label = new WUXC.TextBlock
                {
                    Text = Loc.T(NavLabels[i]),
                    VerticalAlignment = WUX.VerticalAlignment.Center,
                    TextTrimming = WUX.TextTrimming.CharacterEllipsis,
                };
                var content = new WUXC.StackPanel
                {
                    Orientation = WUXC.Orientation.Horizontal,
                    Spacing = FluentStyle.NavIconSpacing,
                    VerticalAlignment = WUX.VerticalAlignment.Center,
                };
                content.Children.Add(icon);
                content.Children.Add(label);
                if (i == NavLabels.Length - 1)
                {
                    _aboutUpdateDot = new WUXC.Border
                    {
                        Width = 6,
                        Height = 6,
                        CornerRadius = new WUX.CornerRadius(3),
                        Background = FluentStyle.Accent(),
                        VerticalAlignment = WUX.VerticalAlignment.Center,
                        Margin = new Thickness(-6, 0, 0, 0),
                        Visibility = _model?.GetUpdateSnapshot?.Invoke()?.Phase == UpdatePhase.Available
                            ? WUX.Visibility.Visible
                            : WUX.Visibility.Collapsed,
                    };
                    content.Children.Add(_aboutUpdateDot);
                }

                var button = new WUXC.Button
                {
                    Content = content,
                    Height = FluentStyle.NavItemHeight,
                    Margin = NavItemMargin,
                    HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = WUX.HorizontalAlignment.Left,
                    VerticalContentAlignment = WUX.VerticalAlignment.Center,
                    Padding = new Thickness(FluentStyle.NavItemPadLeft, 0, FluentStyle.NavItemPadRight, 0),
                };
                FluentStyle.StyleButton(button, ButtonLook.Subtle);
                button.Click += (s, e) => Select(index, animate: true);
                _navButtons.Add(button);

                // NavSelect 28567-28575 fills the selected item with Fluent().subtleHover. The button's
                // own template repaints its background on hover-exit, so the fill lives on a Border
                // underneath the transparent button: the same visual, and it survives the pointer.
                var highlight = new WUXC.Border
                {
                    Background = FluentStyle.Solid(FluentStyle.Palette.SubtleHover),
                    CornerRadius = new WUX.CornerRadius(FluentStyle.ControlRadius),
                    Margin = NavItemMargin,
                    IsHitTestVisible = false,
                    Visibility = WUX.Visibility.Collapsed,
                };
                _navHighlights.Add(highlight);

                var cell = new WUXC.Grid();
                cell.Children.Add(highlight);
                cell.Children.Add(button);
                _navPanel.Children.Add(cell);
            }

            host.Children.Add(_navPanel);
            host.Children.Add(pillLayer);

            var scroller = new WUXC.ScrollViewer
            {
                Content = host,
                VerticalScrollBarVisibility = WUXC.ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = WUXC.ScrollBarVisibility.Disabled,
                HorizontalScrollMode = WUXC.ScrollMode.Disabled,
                VerticalScrollMode = WUXC.ScrollMode.Auto,
                Background = new WUXM.SolidColorBrush(Colors.Transparent),
            };
            WUXC.Grid.SetRow(scroller, 0);
            pane.Children.Add(scroller);

            // Footer 28802-28868: an icon row (6 px columns, 32 px buttons, 14 px glyphs), the accent
            // primary button, then the 11 px / 55 % credit line — the reference's default order
            // (s_uiIconsAboveSave, 28847-28860). Its primary button saves a draft; nothing on this page
            // is a draft (every control writes through on change), so it is 完成 and closes the window
            // rather than pretending to save. The icon row keeps only actions this app really has: the
            // reference's copy / restart / Windhawk trio becomes copy settings, open the settings
            // folder, open settings.yaml — no Windhawk, no YAML export pipeline exists here.
            var footer = new WUXC.StackPanel { Spacing = 6, Margin = FooterPadding };

            var iconRow = new WUXC.Grid { ColumnSpacing = FooterIconGap };
            AddFooterIcon(iconRow, "\uE8C8", "settings.footer.copy", CopySettingsToClipboard);
            AddFooterIcon(iconRow, "\uE8A7", "settings.footer.folder", OpenSettingsFolder);
            AddFooterIcon(iconRow, "\uE8B7", "settings.footer.file", OpenSettingsFile);
            footer.Children.Add(iconRow);

            var done = FluentStyle.AccentButton(Loc.T("settings.footer.done"));
            done.HorizontalAlignment = WUX.HorizontalAlignment.Stretch;
            done.Click += (s, e) => CloseSettingsWindow();
            footer.Children.Add(done);

            var version = FluentStyle.Caption("FluentMonitor " + VersionInfo.Current);
            version.HorizontalAlignment = WUX.HorizontalAlignment.Center;
            version.Margin = new Thickness(0, 8, 0, 0);
            footer.Children.Add(version);

            WUXC.Grid.SetRow(footer, 1);
            pane.Children.Add(footer);

            return pane;
        }

        /// <summary>28808-28824 (addIcon): one 1* column per footer icon button, 6 px apart, 32 px
        /// tall, 14 px glyph. <see cref="FluentStyle.IconButton"/> is this project's MakeIconButton
        /// (24722-24735), so the button itself needs nothing else. On success the glyph flashes the
        /// same check mark the reference flashes (FlashCheckMark 24707-24719).</summary>
        private static void AddFooterIcon(WUXC.Grid row, string glyph, string tooltipId, Func<bool> action)
        {
            var button = FluentStyle.IconButton(glyph, Loc.T(tooltipId));
            button.HorizontalAlignment = WUX.HorizontalAlignment.Stretch;
            button.Click += (s, e) =>
            {
                if (!action()) return;
                if (button.Content is WUXC.FontIcon icon) FluentStyle.FlashCheckMark(icon);
            };
            WUXC.Grid.SetColumn(button, row.ColumnDefinitions.Count);
            row.ColumnDefinitions.Add(new WUXC.ColumnDefinition
            {
                Width = new WUX.GridLength(1, WUX.GridUnitType.Star),
            });
            row.Children.Add(button);
        }

        /// <summary>The reference copies a YAML export of every setting (28824-28827). This app's
        /// settings file <em>is</em> its full persisted state, so the text of settings.yaml is the
        /// exact counterpart — no invented export format.</summary>
        private static bool CopySettingsToClipboard()
        {
            try
            {
                if (!System.IO.File.Exists(AppSettings.FilePath))
                {
                    Logger.WarnOnce("settings-copy-missing", "设置文件尚不存在，暂无可复制的设置");
                    return false;
                }

                var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                package.SetText(System.IO.File.ReadAllText(AppSettings.FilePath, System.Text.Encoding.UTF8));
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                Windows.ApplicationModel.DataTransfer.Clipboard.Flush();   // outlives this process
                return true;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("settings-copy-failed", "复制设置到剪贴板失败", ex);
                return false;
            }
        }

        /// <summary>The reference opens the Windhawk mod folder (28829-28840); this app has no such
        /// external tool, so this opens the run directory that holds settings.yaml and logs.</summary>
        private static bool OpenSettingsFolder()
        {
            try
            {
                SystemEffects.Open(AppDomain.CurrentDomain.BaseDirectory);
                return true;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("settings-open-folder", "打开设置文件夹失败", ex);
                return false;
            }
        }

        /// <summary>The settings file the page writes through to (AppSettings.FilePath), opened in
        /// whatever the user has associated with .yaml.</summary>
        private static bool OpenSettingsFile()
        {
            try
            {
                if (!System.IO.File.Exists(AppSettings.FilePath))
                {
                    Logger.WarnOnce("settings-open-missing", "设置文件尚不存在");
                    return false;
                }

                SystemEffects.Open(AppSettings.FilePath);
                return true;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("settings-open-file", "打开设置文件失败", ex);
                return false;
            }
        }

        /// <summary>完成. The reference's Save button commits a draft; every control on this page
        /// writes through to the running app and to settings.yaml as it changes, so the honest
        /// primary action is to close the window. WM_CLOSE is exactly what the title bar's close
        /// button sends, so the window's own Closed handler runs and App drops its reference
        /// (App.xaml.cs ShowSettings -> onClosed).</summary>
        private static void CloseSettingsWindow()
        {
            try
            {
                IntPtr hwnd = SettingsWindowHandle();
                if (hwnd == IntPtr.Zero)
                {
                    Logger.WarnOnce("settings-close-no-hwnd", "未取到设置窗口句柄，无法关闭窗口");
                    return;
                }

                if (!WindowInterop.PostMessageW(hwnd, WindowInterop.WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
                    Logger.WarnOnce("settings-close-post", "关闭设置窗口的消息发送失败");
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("settings-close-failed", "关闭设置窗口失败", ex);
            }
        }

        /// <summary>This page has no Window reference (App owns it), so the host HWND comes from the
        /// XAML root's island environment — WinAppSDK maps that to the same top-level window.</summary>
        private static IntPtr SettingsWindowHandle()
        {
            WUX.XamlRoot xamlRoot = _navPill?.XamlRoot ?? _pageScroller?.XamlRoot;
            if (xamlRoot == null) return IntPtr.Zero;
            Microsoft.UI.Content.ContentIslandEnvironment environment = xamlRoot.ContentIslandEnvironment;
            if (environment == null) return IntPtr.Zero;
            return Microsoft.UI.Win32Interop.GetWindowFromWindowId(environment.AppWindowId);
        }

        /// <summary>28776-28783: the reference points every accent-consuming key at AccentBrush().
        /// <see cref="FluentStyle.ApplyAccentResources"/> covers the app-level ones;
        /// <see cref="FluentStyle.StyleToggleSwitch"/> sets the toggle-switch keys per control, so a
        /// switch that does not go through it would still paint system blue. Root-level keys, as in
        /// the reference.</summary>
        private static void ApplyAccentKeysAboveStyledControls(WUX.ResourceDictionary resources)
        {
            if (resources == null) return;
            resources["SystemAccentColorBrush"] = FluentStyle.Accent();
            resources["ToggleSwitchFillOn"] = FluentStyle.Accent();
            resources["ToggleSwitchFillOnPointerOver"] = FluentStyle.AccentHover();
            resources["ToggleSwitchFillOnPressed"] = FluentStyle.AccentPressed();
            resources["ToggleSwitchStrokeOn"] = FluentStyle.Accent();
            resources["ToggleSwitchStrokeOnPointerOver"] = FluentStyle.AccentHover();
            resources["ToggleSwitchStrokeOnPressed"] = FluentStyle.AccentPressed();
        }

        private static double PillTop(int index) =>
            index * FluentStyle.NavStep + (FluentStyle.NavStep - FluentStyle.NavPillHeight) / 2.0;

        private static void Select(int index, bool animate)
        {
            if (index == _page) return;
            int from = _page;
            _page = index;
            UpdateNavSelection();
            AnimatePill(from, index, animate);
            SwitchPage(index, animate);
        }

        private static void UpdateNavSelection()
        {
            for (int i = 0; i < _navHighlights.Count; i++)
            {
                _navHighlights[i].Visibility = i == _page
                    ? WUX.Visibility.Visible
                    : WUX.Visibility.Collapsed;
            }
        }

        /// <summary>
        /// NavMovePill (28541-28565): the pill stretches toward the destination first (110 ms) and then
        /// settles behind it (250 ms), so it reads as one connected move rather than a slide.
        ///
        /// The storyboard is local rather than <see cref="FluentStyle.AnimateTo"/> because that helper
        /// is single-property and FillBehavior.Stop; this move is two keyframed properties that must
        /// hold their final value. The easings, the durations and the 动画效果 gate still come from
        /// FluentStyle.
        /// </summary>
        private static void AnimatePill(int from, int to, bool animate)
        {
            if (_navPill?.RenderTransform is not WUXM.CompositeTransform transform) return;

            // Read the live value first: while a board runs the property reports the animated value,
            // which is the value the next move has to start from.
            double y = transform.TranslateY;
            double scale = transform.ScaleY;
            double yTo = PillTop(to);

            StopPillBoard();
            transform.TranslateY = y;
            transform.ScaleY = scale;

            if (!animate || !FluentStyle.MotionOn || Math.Abs(yTo - y) < 0.5)
            {
                transform.TranslateY = yTo;
                transform.ScaleY = 1.0;
                return;
            }

            try
            {
                double bottom = y + FluentStyle.NavPillHeight * scale;
                bool down = yTo > y;
                double midTop = down ? y : yTo;
                double midBottom = down ? yTo + FluentStyle.NavPillHeight : bottom;
                double midScale = (midBottom - midTop) / FluentStyle.NavPillHeight;

                var board = new Storyboard { FillBehavior = WUX.Media.Animation.FillBehavior.HoldEnd };
                board.Children.Add(PillKeys(transform, "TranslateY", y, midTop, yTo, midScale: 0));
                board.Children.Add(PillScaleKeys(transform, scale, midScale));
                _pillBoard = board;
                board.Completed += (s, e) =>
                {
                    if (ReferenceEquals(_pillBoard, board)) _pillBoard = null;
                };
                board.Begin();
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("nav-pill-anim", "导航指示条动画失败", ex);
                transform.TranslateY = yTo;
                transform.ScaleY = 1.0;
            }
        }

        private static DoubleAnimationUsingKeyFrames PillKeys(DependencyObject target, string property,
            double start, double mid, double end, double midScale)
        {
            var animation = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = true };
            animation.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
                Value = start,
            });
            animation.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(PillStretchMs)),
                Value = mid,
                // 28556-28557: CubicEase, EaseIn — the end facing the new item starts slow and
                // arrives fast, so the stretch reads as a snap rather than a slide.
                EasingFunction = FluentStyle.CubicEaseIn(),
            });
            animation.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(PillStretchMs + PillSettleMs)),
                Value = end,
                // 28558-28560: ExponentialEase(Exponent 4.0), EaseOut. Deliberately not the 5.0
                // page-entrance curve (StrongEaseOut) — the settle is softer than an entrance.
                EasingFunction = FluentStyle.SettleEase(),
            });
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            return animation;
        }

        private static DoubleAnimationUsingKeyFrames PillScaleKeys(DependencyObject target, double start, double mid)
        {
            var animation = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = true };
            animation.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
                Value = start,
            });
            animation.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(PillStretchMs)),
                Value = mid,
                // 28562: ScaleY rides the same two stages as TranslateY — EaseIn stretch, then the
                // 4.0 exponential settle.
                EasingFunction = FluentStyle.CubicEaseIn(),
            });
            animation.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(PillStretchMs + PillSettleMs)),
                Value = 1.0,
                EasingFunction = FluentStyle.SettleEase(),
            });
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, "ScaleY");
            return animation;
        }

        private static void StopPillBoard()
        {
            if (_pillBoard == null) return;
            try { _pillBoard.Stop(); }
            catch (Exception ex) { Logger.WarnOnce("nav-pill-anim", "导航指示条动画停止失败", ex); }
            _pillBoard = null;
        }

        /// <summary>
        /// SwitchToPage (28580-28592): remember the requested page, fade the panel out over 90 ms, then
        /// rebuild it with the entrance transition. A second click during the fade only moves the
        /// pending page — the fade in flight finishes once.
        /// </summary>
        private static void SwitchPage(int index, bool animate)
        {
            _pendingPage = index;
            if (_pagePanel == null) return;
            if (_pageSwitching) return;

            if (!animate || !FluentStyle.MotionOn || _pagePanel.Children.Count == 0)
            {
                LandPage();
                return;
            }

            _pageSwitching = true;
            try
            {
                // FluentStyle.AnimateTo is FillBehavior.Stop, so the base value has to be the terminal
                // one (gotchas §52); the fade runs 1.0 -> 0.0.
                _pagePanel.Opacity = 0;
                FluentStyle.AnimateTo(_pagePanel, "Opacity", 0, FluentStyle.PageFadeOutMs, 1.0, null, LandPage);
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("page-fade", "页面切换动画失败", ex);
                _pageSwitching = false;
                LandPage();
            }
        }

        private static void LandPage()
        {
            _pageSwitching = false;
            if (_pagePanel == null) return;
            _pagePanel.Opacity = 1;
            RenderPage(_pendingPage, animate: true);
        }

        private static void RenderPage(int index, bool animate)
        {
            if (_pagePanel == null) return;
            DetachMusicBeeStatusSubscription();
            _page = index;
            _aboutViews = null;
            UpdateNavSelection();
            _pagePanel.Children.Clear();
            _pagePanel.ChildrenTransitions = animate ? EntranceTransitions() : null;

            UIElement page = index switch
            {
                0 => BuildGeneralPage(_model),
                1 => BuildTaskbarLayoutPage(_model),
                2 => BuildMonitorPage(_model),
                3 => BuildMediaPage(_model),
                4 => BuildAudioVizPage(_model),
                5 => BuildTaskbarClockPage(_model),
                6 => BuildTaskbarSeparatorsPage(_model),
                _ => BuildAboutPage(_model),
            };
            if (page != null) _pagePanel.Children.Add(page);
            UpdateScrollFades();
        }

        private static TransitionCollection EntranceTransitions()
        {
            // BuildPage 28351-28370: the entrance transition starts the page 16 px lower.
            var transitions = new TransitionCollection();
            transitions.Add(new EntranceThemeTransition { FromVerticalOffset = 16 });
            return transitions;
        }

        // ================================ scroll fades ====================================

        /// <summary>
        /// 28657-28662 / 28664-28671: one edge's fade. The page melts away where there is more to
        /// scroll to; XAML has no opacity mask, so the window's own colour is painted back over it.
        /// <see cref="Host"/> is the 28 px strip pinned to the edge, <see cref="Solid"/> the plain
        /// gradient shown where nothing sits behind the surface, and <see cref="Strips"/> the 28
        /// one-DIP layers that carry the ramp over Mica.
        /// </summary>
        private sealed class ScrollFade
        {
            internal WUXC.Grid Host;
            internal WUXC.Border Solid;
            internal readonly List<WUXC.Border> Strips = new List<WUXC.Border>();
            internal bool AtTop = true;

            // What the last PaintScrollFade wrote (28668-28669). -1 = nothing painted yet.
            internal double Painted = -1.0;
            internal bool PaintedMica;
        }

        /// <summary>MakeScrollFade (28746-28758): a 28 px host pinned to a scroll edge, inset 16 px so
        /// it never covers the scroll bar, that does not take clicks. The layers are built here but
        /// coloured by <see cref="RefreshScrollFade"/>, because their colour follows the theme and
        /// whether a backdrop is really behind the surface.</summary>
        private static ScrollFade MakeScrollFade(bool atTop)
        {
            double edge = FluentStyle.ScrollFadeHeight;
            double strip = edge / ScrollFadeStripCount;

            var fade = new ScrollFade { AtTop = atTop };
            fade.Host = new WUXC.Grid
            {
                Height = edge,
                VerticalAlignment = atTop ? WUX.VerticalAlignment.Top : WUX.VerticalAlignment.Bottom,
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
                Margin = ScrollFadeMargin,
                IsHitTestVisible = false,
            };

            // 28724-28727: one fixed row per DIP, so the layers stack exactly and no fractional
            // layout can open a seam between two of them.
            for (int i = 0; i < ScrollFadeStripCount; i++)
            {
                fade.Host.RowDefinitions.Add(new WUXC.RowDefinition
                {
                    Height = new WUX.GridLength(strip, WUX.GridUnitType.Pixel),
                });
            }

            // 28749-28752: the gradient covers the whole edge, underneath the layers. It is the only
            // layer a surface without a backdrop shows.
            fade.Solid = new WUXC.Border { Opacity = 0, IsHitTestVisible = false };
            WUXC.Grid.SetRowSpan(fade.Solid, ScrollFadeStripCount);
            fade.Host.Children.Add(fade.Solid);

            // 28724-28734: 28 layers, one per DIP. The ramp lives in each layer's opacity, and the
            // layers never overlap — which is what lets 28 of them add up to one gradient.
            for (int i = 0; i < ScrollFadeStripCount; i++)
            {
                var layer = new WUXC.Border
                {
                    Height = strip,
                    VerticalAlignment = WUX.VerticalAlignment.Top,
                    HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
                    Opacity = 0,
                    IsHitTestVisible = false,
                };
                fade.Strips.Add(layer);
                fade.Host.Children.Add(layer);
                // 28728: layer 0 sits on the edge, so the bottom edge stacks them in reverse. The
                // ramp itself does not care which edge it is — only where the layer is drawn.
                WUXC.Grid.SetRow(layer, atTop ? i : ScrollFadeStripCount - 1 - i);
            }

            return fade;
        }

        /// <summary>
        /// RefreshScrollFade (28700-28736): both layers take the window colour. Over Mica that is the
        /// 28 one-DIP layers, because a single semi-transparent block over the translucent 8 px cards
        /// leaves a hard band where it stops; without a backdrop the layers stay invisible and the
        /// gradient — window colour at the edge, the same RGB at alpha 0 on the page side — does the
        /// whole job (28704-28713).
        ///
        /// The reference paints its captured Mica brush into those layers, which XAML cannot do; the
        /// window colour from <see cref="FluentStyle.WindowBackground"/> is the approximation, and it
        /// is the same colour FluentStyle already puts behind the cards in both themes.
        /// </summary>
        private static void RefreshScrollFade(ScrollFade fade)
        {
            if (fade?.Host == null) return;
            if (fade.Solid != null) fade.Solid.Background = ScrollFadeGradient(fade.AtTop);
            WUXM.Brush layer = ScrollFadeStripBrush();
            for (int i = 0; i < fade.Strips.Count; i++) fade.Strips[i].Background = layer;
            fade.Painted = -1.0;  // 28714: the next UpdateScrollFades has to repaint the ramp
        }

        /// <summary>
        /// 28658-28659: the layer colour — the window colour from the palette, in both themes. The
        /// reference paints its captured Mica brush into the layers, which XAML cannot do, so the
        /// edge keeps the little of the backdrop the previous single block kept (0xE6). What changes
        /// is the shape of the ramp, not the colour: 28 steps of smoothstep instead of one hard end.
        /// </summary>
        private static WUXM.Brush ScrollFadeStripBrush()
        {
            WUXM.Brush background = FluentStyle.WindowBackground();
            if (background is not WUXM.SolidColorBrush solid) return background;
            Color c = solid.Color;
            return new WUXM.SolidColorBrush(Color.FromArgb(0xE6, c.R, c.G, c.B));
        }

        /// <summary>28702-28713: the window colour at the edge, the same RGB at alpha 0 on the page
        /// side. No alpha cap — this layer is only shown where there is no backdrop to preserve.</summary>
        private static WUXM.Brush ScrollFadeGradient(bool atTop)
        {
            WUXM.Brush background = FluentStyle.WindowBackground();
            Color edge = background is WUXM.SolidColorBrush solid ? solid.Color : Colors.Transparent;

            var brush = new WUXM.LinearGradientBrush
            {
                StartPoint = new Point(0, atTop ? 0 : 1),
                EndPoint = new Point(0, atTop ? 1 : 0),
            };
            brush.GradientStops.Add(new WUXM.GradientStop
            {
                Color = Color.FromArgb(0xFF, edge.R, edge.G, edge.B),
                Offset = 0,
            });
            brush.GradientStops.Add(new WUXM.GradientStop
            {
                Color = Color.FromArgb(0, edge.R, edge.G, edge.B),
                Offset = 1,
            });
            return brush;
        }

        /// <summary>
        /// PaintScrollFade (28674-28687): the gradient takes the whole amount, or — over Mica — each
        /// of the 28 layers takes it by <c>smoothstep</c> of its own distance from the page. 28683-28685
        /// computes <c>t = 1 - (i + 0.5) / n</c> and <c>curve = t * t * (3 - 2t)</c>, so the ramp is
        /// flat at both ends and the 28th layer meets the page without a visible step.
        /// </summary>
        private static void PaintScrollFade(ScrollFade fade, double amount)
        {
            if (fade?.Host == null) return;
            bool mica = _mica && fade.Strips.Count > 0;
            if (amount == fade.Painted && mica == fade.PaintedMica) return;
            fade.Painted = amount;
            fade.PaintedMica = mica;

            if (fade.Solid != null) fade.Solid.Opacity = mica ? 0.0 : amount;
            for (int i = 0; i < fade.Strips.Count; i++)
            {
                if (!mica)
                {
                    fade.Strips[i].Opacity = 0.0;
                    continue;
                }

                double t = 1.0 - (i + 0.5) / fade.Strips.Count;  // 1 at the edge, 0 at the page
                double curve = t * t * (3.0 - 2.0 * t);
                fade.Strips[i].Opacity = curve * amount;
            }
        }

        /// <summary>UpdateScrollFades (28689-28696): full strength over the first 24 px of travel.</summary>
        private static void UpdateScrollFades()
        {
            if (_pageScroller == null) return;
            double offset = _pageScroller.VerticalOffset;
            double left = _pageScroller.ScrollableHeight - offset;
            PaintScrollFade(_fadeTop, Math.Max(0, Math.Min(1, offset / ScrollFadeRamp)));
            PaintScrollFade(_fadeBottom, Math.Max(0, Math.Min(1, left / ScrollFadeRamp)));
        }

        // ================================ pages ===========================================

        private static UIElement BuildGeneralPage(SettingsModel m)
        {
            var panel = PagePanel("settings.nav.general");
            panel.Children.Add(Section("settings.general.section.system"));

            panel.Children.Add(Card(
                Row("settings.general.autostart.title", "settings.general.autostart.desc",
                    Switch(m.AutoStart, on => m.AutoStartChanged?.Invoke(on))),
                Row("settings.general.auto-update.title", "settings.general.auto-update.desc",
                    Switch(m.AutoCheckUpdates, on =>
                    {
                        m.AutoCheckUpdates = on;
                        m.AutoCheckUpdatesChanged?.Invoke(on);
                    })),
                Row("settings.general.interval.title", "settings.general.interval.desc",
                    Combo(
                        new[] { "settings.general.interval.half-second", "settings.general.interval.one-second", "settings.general.interval.two-seconds" },
                        IntervalToIndex(m.IntervalMs),
                        i => m.IntervalChanged?.Invoke(IndexToInterval(i))))));

            panel.Children.Add(Section("settings.general.section.display"));
            panel.Children.Add(Card(
                Row("settings.appearance.theme.title", "settings.appearance.theme.desc",
                    Combo(
                        new[] { "settings.appearance.theme.system", "settings.appearance.theme.light", "settings.appearance.theme.dark" },
                        m.ThemeIndex, i => m.ThemeChanged?.Invoke(i))),
                Row("settings.general.language.title", "settings.general.language.desc",
                    Combo(
                        new[] { "menu.language.zh-cn", "menu.language.zh-tw", "menu.language.en" },
                        Math.Clamp(m.LanguageIndex, 0, 2),
                        i => m.LanguageChanged?.Invoke(i))),
                Row("settings.general.font-size.title", "settings.general.font-size.desc",
                    Combo(
                        new[] { "menu.font-size.small", "menu.font-size.normal", "menu.font-size.large", "menu.font-size.xlarge" },
                        Math.Clamp(m.FontScaleIndex, 0, 3),
                        i => m.FontScaleChanged?.Invoke(i)))));

            AppendHotkeysSections(panel, m);
            return panel;
        }

        private static UIElement BuildTaskbarLayoutPage(SettingsModel m)
        {
            var panel = PagePanel("settings.nav.taskbar");

            // ==================== 1. 工作列 5 區視覺佈局總控（單一真理來源） ====================
            panel.Children.Add(Section("settings.media.section.layout"));

            // 動態預覽條：左翼 (最左 / 開始左) ｜ 中央 (⊞ + 開始右 + App群組) ｜ 右翼 (圖示右 / 系統匣左 + 12:00)
            var previewLeftEdge = new WUXC.StackPanel { Orientation = WUXC.Orientation.Horizontal, Spacing = 4, VerticalAlignment = WUX.VerticalAlignment.Center };
            var previewLeftStart = new WUXC.StackPanel { Orientation = WUXC.Orientation.Horizontal, Spacing = 4, HorizontalAlignment = WUX.HorizontalAlignment.Right, VerticalAlignment = WUX.VerticalAlignment.Center };
            var previewLeftWing = new WUXC.Grid();
            previewLeftWing.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
            previewLeftWing.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = WUX.GridLength.Auto });
            WUXC.Grid.SetColumn(previewLeftEdge, 0);
            WUXC.Grid.SetColumn(previewLeftStart, 1);
            previewLeftWing.Children.Add(previewLeftEdge);
            previewLeftWing.Children.Add(previewLeftStart);

            var previewRightStart = new WUXC.StackPanel { Orientation = WUXC.Orientation.Horizontal, Spacing = 4, VerticalAlignment = WUX.VerticalAlignment.Center };
            var previewCenter = new WUXC.StackPanel
            {
                Orientation = WUXC.Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = WUX.VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 8, 0),
            };
            var startDot = new WUXC.Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(3),
                Background = FluentStyle.Accent(),
                Child = new WUXC.FontIcon
                {
                    Glyph = "\uE80F",
                    FontFamily = FluentStyle.IconFont,
                    FontSize = 10,
                    Foreground = new WUXM.SolidColorBrush(FluentStyle.Contrast(FluentStyle.AccentColor)),
                    HorizontalAlignment = WUX.HorizontalAlignment.Center,
                    VerticalAlignment = WUX.VerticalAlignment.Center,
                },
            };
            previewCenter.Children.Add(startDot);
            previewCenter.Children.Add(previewRightStart);
            for (int k = 0; k < 3; k++)
            {
                previewCenter.Children.Add(new WUXC.Border
                {
                    Width = 16,
                    Height = 16,
                    CornerRadius = new CornerRadius(3),
                    Background = FluentStyle.CardStroke(),
                    Opacity = 0.65,
                });
            }

            var previewRightIcons = new WUXC.StackPanel { Orientation = WUXC.Orientation.Horizontal, Spacing = 4, HorizontalAlignment = WUX.HorizontalAlignment.Left, VerticalAlignment = WUX.VerticalAlignment.Center };
            var previewRightTray = new WUXC.StackPanel { Orientation = WUXC.Orientation.Horizontal, Spacing = 4, HorizontalAlignment = WUX.HorizontalAlignment.Right, VerticalAlignment = WUX.VerticalAlignment.Center };
            var mockTray = new WUXC.Border
            {
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(6, 0, 0, 0),
                Background = FluentStyle.CardStroke(),
                Opacity = 0.75,
                VerticalAlignment = WUX.VerticalAlignment.Center,
                Child = new WUXC.TextBlock
                {
                    Text = "12:00",
                    FontSize = 10,
                    Foreground = FluentStyle.SecondaryText(),
                },
            };
            var previewRightWing = new WUXC.Grid();
            previewRightWing.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = WUX.GridLength.Auto });
            previewRightWing.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
            previewRightWing.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = WUX.GridLength.Auto });
            WUXC.Grid.SetColumn(previewRightIcons, 0);
            WUXC.Grid.SetColumn(previewRightTray, 1);
            WUXC.Grid.SetColumn(mockTray, 2);
            previewRightWing.Children.Add(previewRightIcons);
            previewRightWing.Children.Add(previewRightTray);
            previewRightWing.Children.Add(mockTray);

            var previewGrid = new WUXC.Grid();
            previewGrid.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
            previewGrid.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = WUX.GridLength.Auto });
            previewGrid.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
            WUXC.Grid.SetColumn(previewLeftWing, 0);
            WUXC.Grid.SetColumn(previewCenter, 1);
            WUXC.Grid.SetColumn(previewRightWing, 2);
            previewGrid.Children.Add(previewLeftWing);
            previewGrid.Children.Add(previewCenter);
            previewGrid.Children.Add(previewRightWing);

            var previewStrip = new WUXC.Border
            {
                Height = 46,
                CornerRadius = new CornerRadius(FluentStyle.CardRadius),
                Background = FluentStyle.InsetBackground(),
                BorderBrush = FluentStyle.CardStroke(),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 6, 0, 8),
                Child = previewGrid,
            };

            static WUXC.Border MakePreviewPill(string glyph, string label, bool accentTint)
            {
                var bg = accentTint
                    ? new WUXM.SolidColorBrush(Windows.UI.Color.FromArgb(0x30, FluentStyle.AccentColor.R, FluentStyle.AccentColor.G, FluentStyle.AccentColor.B))
                    : FluentStyle.CardFill();
                var fg = accentTint ? FluentStyle.Accent() : FluentStyle.PrimaryText();
                var sp = new WUXC.StackPanel { Orientation = WUXC.Orientation.Horizontal, Spacing = 4, VerticalAlignment = WUX.VerticalAlignment.Center };
                sp.Children.Add(new WUXC.FontIcon { Glyph = glyph, FontFamily = FluentStyle.IconFont, FontSize = 10, Foreground = fg });
                sp.Children.Add(new WUXC.TextBlock { Text = label, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = fg });
                return new WUXC.Border
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 3, 7, 3),
                    Background = bg,
                    BorderBrush = accentTint ? FluentStyle.Accent() : FluentStyle.CardStroke(),
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = WUX.VerticalAlignment.Center,
                    Child = sp,
                };
            }

            WUXC.ComboBox monitorZoneCombo = null;
            WUXC.ComboBox mediaZoneCombo = null;
            WUXC.ComboBox lyricsZoneCombo = null;
            WUXC.StackPanel orderSectionHost = null;
            WUXC.Button presetBtn1 = null, presetBtn2 = null, presetBtn3 = null, presetBtn4 = null;
            bool syncingUi = false;

            var curOrder = new List<string>(TaskbarLayoutCoordinator.NormalizeOrder(m.MediaLayoutOrder));
            var orderListPanel = new WUXC.StackPanel { Spacing = 4, Margin = new Thickness(0, 4, 0, 4) };

            void RefreshLayoutPreviewAndState()
            {
                previewLeftEdge.Children.Clear();
                previewLeftStart.Children.Clear();
                previewRightStart.Children.Clear();
                previewRightIcons.Children.Clear();
                previewRightTray.Children.Clear();

                bool monVisible = !m.FloatingMode;
                bool mediaOn = m.MediaBarEnabled;
                bool lyricsOn = mediaOn && m.MediaLyricsEnabled;

                void AddToZone(TaskbarAnchorZone zone, WUXC.Border pill)
                {
                    if (zone == TaskbarAnchorZone.LeftEdge) previewLeftEdge.Children.Add(pill);
                    else if (zone == TaskbarAnchorZone.LeftOfStart) previewLeftStart.Children.Add(pill);
                    else if (zone == TaskbarAnchorZone.RightOfStart) previewRightStart.Children.Add(pill);
                    else if (zone == TaskbarAnchorZone.RightOfIcons) previewRightIcons.Children.Add(pill);
                    else previewRightTray.Children.Add(pill);
                }

                foreach (string key in curOrder)
                {
                    if (key == "monitor" && monVisible)
                        AddToZone(m.MonitorZone, MakePreviewPill("\uE9D9", Loc.T("settings.media.preview.monitor"), accentTint: false));
                    else if (key == "media" && mediaOn)
                        AddToZone(m.MediaZone, MakePreviewPill("\uE8D6", Loc.T("settings.media.preview.media"), accentTint: true));
                    else if (key == "lyrics" && lyricsOn)
                        AddToZone(m.LyricsZone, MakePreviewPill("\uE8D2", Loc.T("settings.media.preview.lyrics"), accentTint: false));
                }

                string activePreset = TaskbarLayoutCoordinator.DetectActivePreset(m.MonitorZone, m.MediaBarEnabled, m.MediaZone, m.LyricsZone);
                void StylePreset(WUXC.Button b, string id)
                {
                    if (b == null) return;
                    bool on = activePreset == id;
                    FluentStyle.StyleButton(b, on ? ButtonLook.Standard : ButtonLook.Subtle);
                    b.FontWeight = on ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
                }
                StylePreset(presetBtn1, TaskbarLayoutCoordinator.PresetBalancedLeftMedia);
                StylePreset(presetBtn2, TaskbarLayoutCoordinator.PresetBalancedLeftMonitor);
                StylePreset(presetBtn3, TaskbarLayoutCoordinator.PresetAllLeft);
                StylePreset(presetBtn4, TaskbarLayoutCoordinator.PresetAllRight);

                bool hasSharedZone = false;
                for (int z = 0; z <= (int)TaskbarAnchorZone.LeftOfTray; z++)
                {
                    var tz = (TaskbarAnchorZone)z;
                    int cnt = (monVisible && m.MonitorZone == tz ? 1 : 0)
                            + (mediaOn && m.MediaZone == tz ? 1 : 0)
                            + (lyricsOn && m.LyricsZone == tz ? 1 : 0);
                    if (cnt >= 2) { hasSharedZone = true; break; }
                }
                if (orderSectionHost != null)
                    orderSectionHost.Visibility = hasSharedZone ? WUX.Visibility.Visible : WUX.Visibility.Collapsed;
                if (monitorZoneCombo != null)
                    monitorZoneCombo.IsEnabled = monVisible;
                if (lyricsZoneCombo != null)
                    lyricsZoneCombo.IsEnabled = lyricsOn;
            }

            void SyncZoneCombosFromModel()
            {
                syncingUi = true;
                try
                {
                    if (monitorZoneCombo != null) monitorZoneCombo.SelectedIndex = (int)m.MonitorZone;
                    if (mediaZoneCombo != null) mediaZoneCombo.SelectedIndex = m.MediaBarEnabled ? ((int)m.MediaZone + 1) : 0;
                    if (lyricsZoneCombo != null) lyricsZoneCombo.SelectedIndex = (int)m.LyricsZone;
                }
                finally { syncingUi = false; }
            }

            void RebuildOrderRows()
            {
                orderListPanel.Children.Clear();
                for (int i = 0; i < curOrder.Count; i++)
                {
                    int idx = i;
                    string key = curOrder[i];
                    string labelKey = key == "monitor" ? "settings.media.order.monitor"
                                    : key == "media" ? "settings.media.order.media"
                                    : "settings.media.order.lyrics";

                    var rowGrid = new WUXC.Grid { ColumnSpacing = 6 };
                    rowGrid.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(22) });
                    rowGrid.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
                    rowGrid.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = WUX.GridLength.Auto });
                    rowGrid.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = WUX.GridLength.Auto });

                    var num = FluentStyle.Secondary((i + 1).ToString() + ".");
                    num.VerticalAlignment = WUX.VerticalAlignment.Center;
                    var name = new WUXC.TextBlock
                    {
                        Text = Loc.T(labelKey),
                        FontSize = FluentStyle.SectionSize,
                        VerticalAlignment = WUX.VerticalAlignment.Center,
                        TextTrimming = WUX.TextTrimming.CharacterEllipsis,
                    };
                    var upBtn = FluentStyle.IconButton("\uE74A", "↑");
                    upBtn.IsEnabled = idx > 0;
                    upBtn.Width = 28;
                    upBtn.Height = 28;
                    upBtn.Click += (s, e) =>
                    {
                        if (idx <= 0) return;
                        (curOrder[idx - 1], curOrder[idx]) = (curOrder[idx], curOrder[idx - 1]);
                        m.MediaLayoutOrder = new List<string>(curOrder);
                        m.MediaLayoutOrderChanged?.Invoke(m.MediaLayoutOrder);
                        RebuildOrderRows();
                        RefreshLayoutPreviewAndState();
                    };
                    var downBtn = FluentStyle.IconButton("\uE74B", "↓");
                    downBtn.IsEnabled = idx < curOrder.Count - 1;
                    downBtn.Width = 28;
                    downBtn.Height = 28;
                    downBtn.Click += (s, e) =>
                    {
                        if (idx >= curOrder.Count - 1) return;
                        (curOrder[idx + 1], curOrder[idx]) = (curOrder[idx], curOrder[idx + 1]);
                        m.MediaLayoutOrder = new List<string>(curOrder);
                        m.MediaLayoutOrderChanged?.Invoke(m.MediaLayoutOrder);
                        RebuildOrderRows();
                        RefreshLayoutPreviewAndState();
                    };

                    WUXC.Grid.SetColumn(num, 0);
                    WUXC.Grid.SetColumn(name, 1);
                    WUXC.Grid.SetColumn(upBtn, 2);
                    WUXC.Grid.SetColumn(downBtn, 3);
                    rowGrid.Children.Add(num);
                    rowGrid.Children.Add(name);
                    rowGrid.Children.Add(upBtn);
                    rowGrid.Children.Add(downBtn);
                    orderListPanel.Children.Add(FluentStyle.InsetCard(
                        FluentStyle.ControlRadius,
                        new Thickness(10, 5, 8, 5),
                        rowGrid));
                }
            }

            void TriggerPreset(string presetId, TaskbarAnchorZone monZ, TaskbarAnchorZone medZ, TaskbarAnchorZone lyrZ, string[] ord)
            {
                m.MediaBarEnabled = true;
                m.MonitorZone = monZ;
                TaskbarLayoutCoordinator.FlagsFromMonitorZone(monZ, out m.OverlayOnLeft, out m.SnapToStart);
                m.MediaZone = medZ;
                m.LyricsZone = lyrZ;
                curOrder.Clear();
                curOrder.AddRange(ord);
                m.MediaLayoutOrder = new List<string>(curOrder);
                m.ApplyLayoutPreset?.Invoke(presetId);
                SyncZoneCombosFromModel();
                RebuildOrderRows();
                RefreshLayoutPreviewAndState();
            }

            WUXC.Button MakePresetBtn(string labelKey, Action onClick)
            {
                var btn = FluentStyle.TextButton(Loc.T(labelKey));
                btn.HorizontalAlignment = WUX.HorizontalAlignment.Stretch;
                btn.Padding = new Thickness(8, 6, 8, 6);
                btn.Click += (s, e) => onClick();
                return btn;
            }

            presetBtn1 = MakePresetBtn("settings.media.preset.balanced-left-media", () =>
                TriggerPreset(TaskbarLayoutCoordinator.PresetBalancedLeftMedia, TaskbarAnchorZone.LeftOfTray, TaskbarAnchorZone.LeftEdge, TaskbarAnchorZone.LeftEdge, new[] { "media", "lyrics", "monitor" }));
            presetBtn2 = MakePresetBtn("settings.media.preset.balanced-left-monitor", () =>
                TriggerPreset(TaskbarLayoutCoordinator.PresetBalancedLeftMonitor, TaskbarAnchorZone.LeftEdge, TaskbarAnchorZone.LeftOfTray, TaskbarAnchorZone.LeftOfTray, new[] { "monitor", "media", "lyrics" }));
            presetBtn3 = MakePresetBtn("settings.media.preset.all-left", () =>
                TriggerPreset(TaskbarLayoutCoordinator.PresetAllLeft, TaskbarAnchorZone.LeftEdge, TaskbarAnchorZone.LeftEdge, TaskbarAnchorZone.LeftEdge, new[] { "monitor", "media", "lyrics" }));
            presetBtn4 = MakePresetBtn("settings.media.preset.all-right", () =>
                TriggerPreset(TaskbarLayoutCoordinator.PresetAllRight, TaskbarAnchorZone.LeftOfTray, TaskbarAnchorZone.LeftOfTray, TaskbarAnchorZone.LeftOfTray, new[] { "lyrics", "media", "monitor" }));

            var presetGrid = new WUXC.Grid { ColumnSpacing = 6, Margin = new Thickness(0, 0, 0, 6) };
            for (int c = 0; c < 4; c++)
                presetGrid.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
            WUXC.Grid.SetColumn(presetBtn1, 0);
            WUXC.Grid.SetColumn(presetBtn2, 1);
            WUXC.Grid.SetColumn(presetBtn3, 2);
            WUXC.Grid.SetColumn(presetBtn4, 3);
            presetGrid.Children.Add(presetBtn1);
            presetGrid.Children.Add(presetBtn2);
            presetGrid.Children.Add(presetBtn3);
            presetGrid.Children.Add(presetBtn4);

            bool taskbarCentered = TaskbarLayoutCoordinator.IsTaskbarCenterAligned();
            var fiveZones = new[]
            {
                "settings.media.zone.left-edge",
                "settings.media.zone.left-start",
                "settings.media.zone.right-start",
                "settings.media.zone.right-icons",
                "settings.media.zone.left-tray",
            };
            var mediaZones = new[]
            {
                "settings.media.placement.disabled",
                "settings.media.zone.left-edge",
                "settings.media.zone.left-start",
                "settings.media.zone.right-start",
                "settings.media.zone.right-icons",
                "settings.media.zone.left-tray",
            };

            static void DisableCenteredOnlyItems(WUXC.ComboBox combo, bool centered, int offset)
            {
                if (centered) return;
                if (combo.Items.Count > 1 + offset && combo.Items[1 + offset] is WUXC.ComboBoxItem leftStartItem)
                    leftStartItem.IsEnabled = false;
                if (combo.Items.Count > 3 + offset && combo.Items[3 + offset] is WUXC.ComboBoxItem rightIconsItem)
                    rightIconsItem.IsEnabled = false;
            }

            monitorZoneCombo = Combo(
                fiveZones,
                (int)m.MonitorZone,
                idx =>
                {
                    if (syncingUi) return;
                    var z = (TaskbarAnchorZone)Math.Clamp(idx, 0, 4);
                    m.MonitorZone = z;
                    TaskbarLayoutCoordinator.FlagsFromMonitorZone(z, out m.OverlayOnLeft, out m.SnapToStart);
                    m.MonitorZoneChanged?.Invoke(z);
                    RefreshLayoutPreviewAndState();
                });
            DisableCenteredOnlyItems(monitorZoneCombo, taskbarCentered, 0);

            mediaZoneCombo = Combo(
                mediaZones,
                m.MediaBarEnabled ? ((int)m.MediaZone + 1) : 0,
                idx =>
                {
                    if (syncingUi) return;
                    if (idx == 0)
                    {
                        m.MediaBarEnabled = false;
                        m.MediaBarEnabledChanged?.Invoke(false);
                    }
                    else
                    {
                        m.MediaBarEnabled = true;
                        m.MediaZone = (TaskbarAnchorZone)Math.Clamp(idx - 1, 0, 4);
                        m.MediaBarEnabledChanged?.Invoke(true);
                        m.MediaZoneChanged?.Invoke(m.MediaZone);
                    }
                    RefreshLayoutPreviewAndState();
                });
            DisableCenteredOnlyItems(mediaZoneCombo, taskbarCentered, 1);

            lyricsZoneCombo = Combo(
                fiveZones,
                (int)m.LyricsZone,
                idx =>
                {
                    if (syncingUi) return;
                    m.LyricsZone = (TaskbarAnchorZone)Math.Clamp(idx, 0, 4);
                    m.LyricsZoneChanged?.Invoke(m.LyricsZone);
                    RefreshLayoutPreviewAndState();
                });
            DisableCenteredOnlyItems(lyricsZoneCombo, taskbarCentered, 0);

            RebuildOrderRows();

            var resetOrderBtn = FluentStyle.TextButton(Loc.T("settings.media.order.reset"));
            FluentStyle.StyleButton(resetOrderBtn, ButtonLook.Standard);
            resetOrderBtn.Click += (s, e) =>
            {
                curOrder.Clear();
                curOrder.AddRange(TaskbarLayoutCoordinator.DefaultLayoutOrder);
                m.MediaLayoutOrder = new List<string>(curOrder);
                m.MediaLayoutOrderChanged?.Invoke(m.MediaLayoutOrder);
                RebuildOrderRows();
                RefreshLayoutPreviewAndState();
            };

            orderSectionHost = new WUXC.StackPanel { Spacing = 0 };
            orderSectionHost.Children.Add(FluentStyle.Separator());
            orderSectionHost.Children.Add(Row("settings.media.order.title", "settings.media.order.desc", resetOrderBtn));
            orderSectionHost.Children.Add(orderListPanel);

            panel.Children.Add(Card(
                previewStrip,
                presetGrid,
                Row("settings.media.zone.monitor.title", "settings.media.zone.monitor.desc", monitorZoneCombo),
                Row("settings.media.zone.media.title", "settings.media.zone.media.desc", mediaZoneCombo),
                Row("settings.media.zone.lyrics.title", "settings.media.zone.lyrics.desc", lyricsZoneCombo),
                orderSectionHost));

            // 進階防碰撞與水平微調（1 層折疊卡，預設收合）
            string advExpKey = "settings.media.advanced.title|settings.media.advanced.desc";
            if (!_expanderOpen.ContainsKey(advExpKey)) _expanderOpen[advExpKey] = false;

            var antiCollisionSwitch = Switch(m.TaskbarAntiCollision, v =>
            {
                m.TaskbarAntiCollision = v;
                m.TaskbarAntiCollisionChanged?.Invoke(v);
            });

            (WUXC.StackPanel Box, WUXC.Slider Slider, WUXC.TextBlock Label) MakeOffsetSlider(int initVal, Action<int> onChanged)
            {
                var txt = FluentStyle.Secondary($"{initVal:+#;-#;0} px");
                txt.MinWidth = 56;
                txt.TextAlignment = WUX.TextAlignment.Right;
                txt.VerticalAlignment = WUX.VerticalAlignment.Center;
                txt.Margin = new Thickness(8, 0, 0, 0);

                var sl = new WUXC.Slider
                {
                    Minimum = TaskbarLayoutCoordinator.MinOffsetDip,
                    Maximum = TaskbarLayoutCoordinator.MaxOffsetDip,
                    StepFrequency = 2,
                    Value = Math.Clamp(initVal, TaskbarLayoutCoordinator.MinOffsetDip, TaskbarLayoutCoordinator.MaxOffsetDip),
                    MinWidth = 160,
                    HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
                };
                sl.ValueChanged += (s, e) =>
                {
                    int v = (int)Math.Round(e.NewValue);
                    txt.Text = $"{v:+#;-#;0} px";
                    onChanged(v);
                };
                var box = new WUXC.StackPanel
                {
                    Orientation = WUXC.Orientation.Horizontal,
                    VerticalAlignment = WUX.VerticalAlignment.Center,
                    HorizontalAlignment = WUX.HorizontalAlignment.Right,
                };
                box.Children.Add(sl);
                box.Children.Add(txt);
                return (box, sl, txt);
            }

            var monOff = MakeOffsetSlider(m.MonitorOffsetPx, v => { m.MonitorOffsetPx = v; m.MonitorOffsetChanged?.Invoke(v); });
            var medOff = MakeOffsetSlider(m.MediaOffsetPx, v => { m.MediaOffsetPx = v; m.MediaOffsetChanged?.Invoke(v); });
            var lyrOff = MakeOffsetSlider(m.LyricsOffsetPx, v => { m.LyricsOffsetPx = v; m.LyricsOffsetChanged?.Invoke(v); });

            var resetOffBtn = FluentStyle.TextButton(Loc.T("settings.media.offset.reset"));
            FluentStyle.StyleButton(resetOffBtn, ButtonLook.Standard);
            resetOffBtn.Click += (s, e) =>
            {
                monOff.Slider.Value = 0;
                medOff.Slider.Value = 0;
                lyrOff.Slider.Value = 0;
                m.MonitorOffsetPx = 0;
                m.MediaOffsetPx = 0;
                m.LyricsOffsetPx = 0;
                m.ResetLayoutOffsets?.Invoke();
            };

            panel.Children.Add(ExpanderCard(
                "settings.media.advanced.title",
                "settings.media.advanced.desc",
                antiCollisionSwitch,
                BodyRows(
                    Row("settings.media.offset.monitor.title", "settings.media.offset.monitor.desc", monOff.Box),
                    Row("settings.media.offset.media.title", "settings.media.offset.media.desc", medOff.Box),
                    Row("settings.media.offset.lyrics.title", "settings.media.offset.lyrics.desc", lyrOff.Box),
                    Row("settings.media.offset.reset.title", null, resetOffBtn)),
                on: false,
                dimWhenOff: false));

            panel.Children.Add(Section("settings.appearance.displays.title"));
            panel.Children.Add(DisplaysCard(m));

            panel.Children.Add(Section("settings.appearance.floating.title"));
            panel.Children.Add(FloatingCard(m));

            RefreshLayoutPreviewAndState();
            return panel;
        }

        private static UIElement DisplaysCard(SettingsModel m)
        {
            var displays = m.Displays ?? Array.Empty<TaskbarDisplayInfo>();
            var list = new WUXC.StackPanel { Margin = new Thickness(4, 2, 4, 8), Spacing = 2 };
            foreach (var display in displays)
            {
                var name = string.IsNullOrEmpty(display.Name) ? display.DeviceName : display.Name;
                if (display.IsPrimary) name += Loc.T("settings.appearance.displays.primary");
                if (!display.HasTaskbar) name += Loc.T("settings.appearance.displays.disconnected");

                bool on = m.SelectedDisplays != null && m.SelectedDisplays.Any(s => s.Id == display.Id);
                var box = new WUXC.CheckBox
                {
                    Content = name,
                    IsChecked = on,
                    MinWidth = 0,
                    Margin = new Thickness(0, 2, 0, 2),
                };
                var captured = display;
                box.Checked += (s, e) => ToggleDisplay(m, captured, true);
                box.Unchecked += (s, e) => ToggleDisplay(m, captured, false);
                list.Children.Add(box);
            }

            if (displays.Count == 0)
            {
                var empty = FluentStyle.Secondary(Loc.T("settings.appearance.displays.no-taskbar"));
                empty.Margin = new Thickness(4, 2, 4, 6);
                list.Children.Add(empty);
            }

            return Card(Rows(
                Row("settings.appearance.displays.title", "settings.appearance.displays.desc", null),
                list));
        }

        /// <summary>
        /// The display list: toggling cannot leave the selection empty (an overlay with no target is
        /// invisible but still eats clicks), so the last remaining one is put back.
        /// </summary>
        private static void ToggleDisplay(SettingsModel m, TaskbarDisplayInfo display, bool on)
        {
            var current = new List<TaskbarDisplaySelection>(m.SelectedDisplays ?? Array.Empty<TaskbarDisplaySelection>());
            current.RemoveAll(s => s.Id == display.Id);
            if (on) current.Add(new TaskbarDisplaySelection { Id = display.Id });
            if (current.Count == 0)
            {
                current.Add(new TaskbarDisplaySelection { Id = display.Id });
                RenderPage(_page, animate: false);   // rebuild so the checkbox snaps back on
                return;
            }
            m.DisplaySelectionChanged?.Invoke(current);
        }

        private static UIElement FloatingCard(SettingsModel m)
        {
            var rows = new List<UIElement>
            {
                Row("settings.appearance.floating.topmost", null,
                    Switch(m.FloatingTopmost, on => m.FloatingTopmostChanged?.Invoke(on)), gated: true),
                Row("settings.appearance.floating.out-of-bounds", "settings.appearance.floating.out-of-bounds.desc",
                    Switch(m.FloatingAllowOutOfBounds, on => m.FloatingAllowOutOfBoundsChanged?.Invoke(on)), gated: true),
                Row("settings.appearance.floating.edge-hide", "settings.appearance.floating.edge-hide.desc",
                    Switch(m.FloatingEdgeHide, on => m.FloatingEdgeHideChanged?.Invoke(on)), gated: true),
                Row("settings.appearance.floating.fullscreen-hide", "settings.appearance.floating.fullscreen-hide.desc",
                    Switch(m.FloatingFullscreenHide, on => m.FloatingFullscreenHideChanged?.Invoke(on)), gated: true),
            };

            // The opacity row: the slider is a picker, so it fills its column (26123-26127); the
            // percentage readout sits beside it at the reference's secondary size.
            var opacityText = FluentStyle.Secondary(((int)Math.Round(m.FloatingOpacity * 100)) + "%");
            opacityText.MinWidth = 44;
            opacityText.TextAlignment = WUX.TextAlignment.Right;
            opacityText.VerticalAlignment = WUX.VerticalAlignment.Center;
            opacityText.Margin = new Thickness(8, 0, 0, 0);

            var slider = new WUXC.Slider
            {
                Minimum = 20,
                Maximum = 100,
                StepFrequency = 1,
                Value = Math.Max(20, Math.Min(100, m.FloatingOpacity * 100)),
                MinWidth = 160,
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
            };
            slider.ValueChanged += (s, e) =>
            {
                opacityText.Text = ((int)Math.Round(e.NewValue)) + "%";
                m.FloatingOpacityChanged?.Invoke(e.NewValue / 100.0);
            };

            var value = new WUXC.StackPanel
            {
                Orientation = WUXC.Orientation.Horizontal,
                VerticalAlignment = WUX.VerticalAlignment.Center,
                HorizontalAlignment = WUX.HorizontalAlignment.Right,
            };
            value.Children.Add(slider);
            value.Children.Add(opacityText);
            rows.Add(Row("settings.appearance.floating.opacity", "settings.appearance.floating.opacity.desc", value));

            return ExpanderCard(
                "settings.appearance.floating.title", "settings.appearance.floating.desc",
                Switch(m.FloatingMode, on => m.FloatingChanged?.Invoke(on)), BodyRows(rows.ToArray()), m.FloatingMode,
                dimWhenOff: true);
        }

        private static UIElement ItemOrderCard(SettingsModel m)
        {
            var order = CurrentOrder(m);
            var slots = TileSlots(order);

            var list = new WUXC.StackPanel { Margin = new Thickness(4, 2, 4, 4), Spacing = OrderRowGap };
            var rows = new List<WUXC.Grid>(slots.Count);
            for (int i = 0; i < slots.Count; i++)
            {
                int index = i;
                bool on = order.Contains(slots[i]) || (slots[i] == 0 && order.Contains(5)) || (slots[i] == 3 && order.Contains(6));
                var tile = new WUXC.Grid
                {
                    MinHeight = FluentStyle.RowMinHeight,
                    Padding = new Thickness(10, 4, 10, 4),
                    CornerRadius = new WUX.CornerRadius(FluentStyle.MiniRadius),
                    Background = ReorderTileFill(),
                };
                tile.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
                tile.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(0, WUX.GridUnitType.Auto) });

                var name = new WUXC.TextBlock
                {
                    Text = m.MetricTitle(slots[i]),
                    VerticalAlignment = WUX.VerticalAlignment.Center,
                    Opacity = on ? 1.0 : FluentStyle.BodyOffOpacity,
                };
                WUXC.Grid.SetColumn(name, 0);
                tile.Children.Add(name);

                var buttons = new WUXC.StackPanel
                {
                    Orientation = WUXC.Orientation.Horizontal,
                    Spacing = 2,
                    VerticalAlignment = WUX.VerticalAlignment.Center,
                };
                var up = GlyphButton("\uE70E", () => MoveTile(m, index, -1));
                var down = GlyphButton("\uE70D", () => MoveTile(m, index, +1));
                up.IsEnabled = index > 0;
                down.IsEnabled = index < slots.Count - 1;
                buttons.Children.Add(up);
                buttons.Children.Add(down);
                WUXC.Grid.SetColumn(buttons, 1);
                tile.Children.Add(buttons);

                rows.Add(tile);
                list.Children.Add(tile);
            }

            // The drop indicator is an OVERLAY, never a placeholder row: inserting a row mid-drag
            // would move the very geometry the drag is measuring.
            var dropLine = new WUXC.Border
            {
                Height = 2,
                Background = FluentStyle.Accent(),
                CornerRadius = new WUX.CornerRadius(1),
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
                VerticalAlignment = WUX.VerticalAlignment.Top,
                Visibility = WUX.Visibility.Collapsed,
                IsHitTestVisible = false,
            };
            var host = new WUXC.Grid();
            host.Children.Add(list);
            host.Children.Add(dropLine);

            var drag = new OrderDrag(m, order, slots, rows, host, dropLine);
            for (int i = 0; i < rows.Count; i++) drag.Attach(rows[i], i);

            // Slots 5/6 (CPU · GPU 溫度) are the second row of the 0/3 cell, so they have no tile of
            // their own and no row in the list above — and were consequently unreachable from this page.
            // The taskbar only draws a metric that is IN the order, so once these two fell out of it
            // (old settings, or 恢复默认 written by an older build) there was no way to bring them back:
            // user report 2026-11-24, 原本 cpu 和 gpu 會顯示溫度，現在溫度不顯示了. These rows are that switch.
            //
            // Each is its OWN row inside Rows(...) and carries its own label: MetricTileName() returns
            // "" for 5/6 (they are not tiles), so the first version put two bare toggles under the list
            // and read as 多了兩個按鈕 (user report 2026-11-24). Rows() then draws the separators.

            var reset = FluentStyle.TextButton(Loc.T("settings.appearance.order.reset"));
            reset.Margin = new Thickness(4, 0, 4, 8);
            reset.HorizontalAlignment = WUX.HorizontalAlignment.Left;
            reset.Click += (s, e) => CommitOrder(m, DefaultOrder(order));

            return Card(Rows(
                Row("settings.appearance.order.title", "settings.appearance.order.desc", null),
                host,
                RowRaw(Loc.T("menu.metric.cpu-temp"), Loc.T("settings.appearance.order.temp-desc"),
                       TempSwitch(m, TempSlotCpu, order)),
                RowIdOnly(Loc.T("menu.metric.gpu-temp"), TempSwitch(m, TempSlotGpu, order)),
                reset));
        }

        /// <summary>
        /// The reorder tile fill (26152-26158: 10/0/0/0 light, 14/255/255/255 dark). FluentStyle has no
        /// token for this inset; it is one alpha step away from Palette.SubtleHover, so the reference's
        /// values are kept here and named.
        /// </summary>
        private static WUXM.Brush ReorderTileFill() => FluentStyle.Solid(_light
            ? Windows.UI.Color.FromArgb(10, 0, 0, 0)
            : Windows.UI.Color.FromArgb(14, 255, 255, 255));

        // Row pitch of the 项目顺序 list (StackPanel.Spacing). The drag math and the layout must
        // agree, so it is one constant rather than a literal in two places.
        private const double OrderRowGap = 4.0;

        /// <summary>The order the taskbar uses right now, as a mutable copy.</summary>
        private static List<int> CurrentOrder(SettingsModel m)
            => new List<int>(m.ItemOrder ?? TaskbarWindow.StandardItemOrder);

        /// <summary>
        /// The ROWS of the 项目顺序 list: one per reorderable tile (0 CPU, 1 内存, 2 磁盘, 3 GPU,
        /// 4 网络, 7 显存). Slots 5/6 have no row of their own — they are the second rows of 0/3 —
        /// but they are NOT dropped here: the old button code rebuilt the order out of this list, so
        /// moving any tile silently removed a 溫度 row from the taskbar. <see cref="BuildOrder"/>
        /// puts them back.
        /// </summary>
        private static List<int> TileSlots(IReadOnlyList<int> order)
        {
            var slots = new List<int>();
            if (order != null)
                foreach (int slot in order)
                    if (slot != 5 && slot != 6 && !slots.Contains(slot)) slots.Add(slot);
            foreach (int slot in TaskbarWindow.StandardItemOrder)
                if (!slots.Contains(slot)) slots.Add(slot);
            return slots;
        }

        /// <summary>CPU 溫度 (the second row of the CPU cell) and GPU 溫度 (of the GPU cell).</summary>
        private const int TempSlotCpu = 5;
        private const int TempSlotGpu = 6;

        private static WUXC.ToggleSwitch TempSwitch(SettingsModel m, int slot, IReadOnlyList<int> order)
            => Switch(order != null && order.Contains(slot),
                      on => CommitOrder(m, WithTemp(CurrentOrder(m), slot, on)));

        /// <summary>
        /// Switches a 溫度 row on or off. On inserts it directly after its anchor (0 CPU / 3 GPU),
        /// because <c>ComputeLayout</c> shows a slot in the cell of the position BEFORE it — that
        /// adjacency IS the second row. With the anchor itself switched off there is no cell to stack
        /// into, so the slot goes last rather than being lost.
        /// </summary>
        private static List<int> WithTemp(List<int> order, int slot, bool on)
        {
            order.Remove(slot);
            if (!on) return order;

            int anchor = slot == TempSlotCpu ? 0 : 3;
            int at = order.IndexOf(anchor);
            if (at >= 0) order.Insert(at + 1, slot);
            else order.Add(slot);
            return order;
        }

        /// <summary>
        /// Turns the ROW order back into a taskbar order. Two rules, both load-bearing:
        /// <list type="bullet">
        /// <item>only slots that were ALREADY in the order are written — a row dimmed by 取樣項目 is
        /// switched off, and reordering must never switch a metric back on;</item>
        /// <item>5/6 are written directly after their anchor 0/3 — <c>ComputeLayout</c> stacks a
        /// slot in the cell of the position before it, so that adjacency IS the "second row".</item>
        /// </list>
        /// </summary>
        private static List<int> BuildOrder(IReadOnlyList<int> order, IEnumerable<int> rows)
        {
            bool cpuTemp = order != null && order.Contains(5);
            bool gpuTemp = order != null && order.Contains(6);
            var next = new List<int>();
            foreach (int slot in rows)
            {
                if (slot == 5 || slot == 6) continue;
                if (order == null || !order.Contains(slot)) continue;
                next.Add(slot);
                if (slot == 0 && cpuTemp) next.Add(5);
                if (slot == 3 && gpuTemp) next.Add(6);
            }

            // A 溫度 row whose anchor (0/3) is itself switched out of the order has no cell to
            // stack into. Keep it at the END rather than silently dropping it: dropping it here
            // would switch the metric off as a side effect of reordering the other rows.
            if (cpuTemp && !next.Contains(5)) next.Add(5);
            if (gpuTemp && !next.Contains(6)) next.Add(6);

            return next;
        }

        /// <summary>恢复默认: the standard ORDER of the tiles that are switched on today.</summary>
        private static List<int> DefaultOrder(IReadOnlyList<int> order)
        {
            var slots = TileSlots(order);
            var standard = new List<int>();
            foreach (int slot in TaskbarWindow.StandardItemOrder)
                if (slots.Contains(slot)) standard.Add(slot);
            foreach (int slot in slots)
                if (!standard.Contains(slot)) standard.Add(slot);
            return BuildOrder(order, standard);
        }

        /// <summary>
        /// Writes a new order out — the MODEL first, then the app, then the page. It used to call
        /// the callback alone, so the re-render read the OLD <see cref="SettingsModel.ItemOrder"/>
        /// and every second press started from stale data: the list looked like it ignored the
        /// buttons (user report 2026-11-24, 排序不生效).
        /// </summary>
        private static void CommitOrder(SettingsModel m, List<int> order)
        {
            var normalized = new List<int>(TaskbarWindow.NormalizeItemOrder(order));
            m.ItemOrder = normalized;
            m.ItemOrderChanged?.Invoke(normalized);
            RenderPage(_page, animate: false);
        }

        /// <summary>
        /// Moves one tile a single step, from the ▲/▼ buttons. Dragging is <see cref="OrderDrag"/>.
        /// </summary>
        private static void MoveTile(SettingsModel m, int index, int delta)
        {
            var order = CurrentOrder(m);
            var slots = TileSlots(order);
            int target = index + delta;
            if (index < 0 || index >= slots.Count || target < 0 || target >= slots.Count) return;
            (slots[index], slots[target]) = (slots[target], slots[index]);
            CommitOrder(m, BuildOrder(order, slots));
        }

        /// <summary>
        /// Drag-to-reorder for the 项目顺序 rows, hand-rolled on plain <see cref="WUXC.Grid"/>s.
        /// The reference reorders a WinUI ListView, and ListView's built-in reorder is a known crash
        /// in an ELEVATED process (microsoft/WindowsAppSDK#896) — which is where this app always
        /// runs — so no ListView is involved: the dragged row follows the pointer through
        /// <c>Translation</c>, a 2 DIP accent line marks the insertion gap, and the order is applied
        /// once on release. A press that travels less than 4 DIP leaves the row untouched, so the
        /// ▲/▼ buttons inside it still receive their click.
        /// </summary>
        private sealed class OrderDrag
        {
            private const double Threshold = 4.0;

            private readonly SettingsModel _model;
            private readonly List<int> _order;
            private readonly List<int> _slots;
            private readonly List<WUXC.Grid> _rows;
            private readonly WUXC.Grid _host;
            private readonly WUXC.Border _line;
            private double[] _tops = Array.Empty<double>();
            private double[] _heights = Array.Empty<double>();
            private int _from = -1;
            private int _gap = -1;
            private double _grabY;
            private bool _moved;

            internal OrderDrag(SettingsModel model, List<int> order, List<int> slots,
                List<WUXC.Grid> rows, WUXC.Grid host, WUXC.Border line)
            {
                _model = model;
                _order = order;
                _slots = slots;
                _rows = rows;
                _host = host;
                _line = line;
            }

            internal void Attach(WUXC.Grid row, int index)
            {
                row.PointerPressed += (s, e) => OnPressed(row, index, e);
                row.PointerMoved += (s, e) => OnMoved(row, index, e);
                row.PointerReleased += (s, e) => Finish(row, e, apply: true);
                row.PointerCaptureLost += (s, e) => Finish(row, e, apply: false);
            }

            private void OnPressed(WUXC.Grid row, int index, WUX.Input.PointerRoutedEventArgs e)
            {
                if (!e.GetCurrentPoint(_host).Properties.IsLeftButtonPressed) return;
                _from = index;
                _grabY = e.GetCurrentPoint(_host).Position.Y;
                _gap = -1;
                _moved = false;
                Measure();
            }

            // Row tops are read ONCE, before any Translation: a translated row reports a moved
            // transform, so measuring during the drag would make the gap chase its own shadow.
            private void Measure()
            {
                _tops = new double[_rows.Count];
                _heights = new double[_rows.Count];
                for (int i = 0; i < _rows.Count; i++)
                {
                    _tops[i] = _rows[i].TransformToVisual(_host).TransformPoint(new Point(0, 0)).Y;
                    _heights[i] = _rows[i].ActualHeight > 0 ? _rows[i].ActualHeight : _rows[i].MinHeight;
                }
            }

            private void OnMoved(WUXC.Grid row, int index, WUX.Input.PointerRoutedEventArgs e)
            {
                if (_from != index) return;
                var point = e.GetCurrentPoint(_host);
                if (!point.Properties.IsLeftButtonPressed)
                {
                    Finish(row, e, apply: false);
                    return;
                }
                double dy = point.Position.Y - _grabY;
                if (!_moved)
                {
                    if (Math.Abs(dy) < Threshold) return;
                    _moved = true;
                    row.CapturePointer(e.Pointer);
                    row.Opacity = 0.65;
                }
                row.Translation = new System.Numerics.Vector3(0, (float)dy, 0);
                ShowGap(GapFor(_tops[index] + _heights[index] / 2 + dy));
            }

            /// <summary>Insertion gap (0..rows.Count) for the dragged row's CENTRE.</summary>
            private int GapFor(double centreY)
            {
                for (int i = 0; i < _rows.Count; i++)
                    if (centreY < _tops[i] + _heights[i] / 2) return i;
                return _rows.Count;
            }

            private void ShowGap(int gap)
            {
                if (gap == _gap) return;
                _gap = gap;
                double y = gap <= 0
                    ? (_tops.Length > 0 ? _tops[0] : 0)
                    : gap >= _rows.Count
                        ? (_tops.Length > 0 ? _tops[_tops.Length - 1] + _heights[_heights.Length - 1] : 0)
                        : (_tops[gap - 1] + _heights[gap - 1] + _tops[gap]) / 2;
                // The line is 2 DIP tall; lift one to centre it on the gap.
                _line.Margin = new Thickness(4, Math.Max(0, y - 1), 4, 0);
                _line.Visibility = WUX.Visibility.Visible;
            }

            private void Finish(WUXC.Grid row, WUX.Input.PointerRoutedEventArgs e, bool apply)
            {
                if (_from < 0) return;
                int from = _from;
                int gap = _gap;
                bool moved = _moved;
                _from = -1;
                _gap = -1;
                _moved = false;
                row.Opacity = 1.0;
                row.Translation = new System.Numerics.Vector3(0, 0, 0);
                _line.Visibility = WUX.Visibility.Collapsed;
                row.ReleasePointerCapture(e.Pointer);
                if (!apply || !moved || gap < 0) return;

                // The gap counts rows of the ORIGINAL list, so removing the dragged row first
                // shifts every gap below it up by one.
                int insert = gap > from ? gap - 1 : gap;
                if (insert == from) return;
                var slots = new List<int>(_slots);
                int slot = slots[from];
                slots.RemoveAt(from);
                slots.Insert(insert, slot);
                CommitOrder(_model, BuildOrder(_order, slots));
            }
        }

        private static UIElement EffectCard(string titleId, string descId, bool on, string uri)
        {
            return Card(Row(titleId, descId, EffectBox(on, uri)));
        }

        private static FrameworkElement EffectBox(bool on, string uri)
        {
            var panel = new WUXC.StackPanel
            {
                Orientation = WUXC.Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = WUX.VerticalAlignment.Center,
            };
            panel.Children.Add(new WUXC.TextBlock
            {
                Text = Loc.T(on ? "settings.appearance.system-effect.state-on" : "settings.appearance.system-effect.state-off"),
                MinWidth = 56,
                VerticalAlignment = WUX.VerticalAlignment.Center,
                Foreground = on ? ThemeBrush("SystemFillColorSuccessBrush") : FluentStyle.SecondaryText(),
            });
            var open = FluentStyle.TextButton(Loc.T("settings.appearance.system-effect.open"));
            open.Click += (s, e) => SystemEffects.Open(uri);
            panel.Children.Add(open);
            return panel;
        }

        private static UIElement BuildMonitorPage(SettingsModel m)
        {
            var panel = PagePanel("settings.nav.monitor");

            panel.Children.Add(Section("settings.monitor.section.appearance"));
            panel.Children.Add(Card(
                Row("settings.appearance.icon-labels.title", "settings.appearance.icon-labels.desc",
                    Switch(m.IconLabels, on =>
                    {
                        m.IconLabels = on;
                        m.IconLabelsChanged?.Invoke(on);
                    })),
                Row("settings.appearance.compact.title", "settings.appearance.compact.desc",
                    Switch(m.CompactLayout, on =>
                    {
                        m.CompactLayout = on;
                        m.CompactLayoutChanged?.Invoke(on);
                    })),
                Row("settings.appearance.separators.title", "settings.appearance.separators.desc",
                    Switch(m.ShowSeparators, on =>
                    {
                        m.ShowSeparators = on;
                        m.ShowSeparatorsChanged?.Invoke(on);
                    }))));

            panel.Children.Add(Section("settings.appearance.order.title"));
            panel.Children.Add(ItemOrderCard(m));

            panel.Children.Add(Section("settings.sampling.section.metrics"));
            var metrics = new List<UIElement>();
            foreach (int slot in new[] { 0, 1, 2, 3, 4 })
            {
                int bit = slot switch { 0 => SystemSampler.MaskCpu, 1 => SystemSampler.MaskRam, 2 => SystemSampler.MaskDisk, 3 => SystemSampler.MaskGpu, _ => SystemSampler.MaskNet };
                bool on = (m.SamplingMask & bit) != 0;
                int captured = bit;
                metrics.Add(RowIdOnly(m.MetricTitle(slot), Switch(on, value => m.SamplingChanged?.Invoke(captured, value))));
            }
            panel.Children.Add(Card(Rows(metrics.ToArray())));

            panel.Children.Add(Section("settings.sampling.section.aggregate"));

            panel.Children.Add(Card(Row("settings.sampling.merge.title", "settings.sampling.merge.desc",
                Switch(m.MergeSamePath, on => m.MergeSamePathChanged?.Invoke(on)))));

            panel.Children.Add(DiskGroup(m));
            panel.Children.Add(GpuGroup(m));
            panel.Children.Add(NetGroup(m));

            return panel;
        }

        private static UIElement DiskGroup(SettingsModel m)
        {
            bool on = (m.SamplingMask & SystemSampler.MaskDisk) != 0;
            var rows = new List<UIElement>();

            rows.Add(Row("settings.sampling.disk.mode.title", null, Combo(
                new[] { "settings.sampling.disk.mode.average", "settings.sampling.disk.mode.max", "settings.sampling.disk.mode.specific" },
                Math.Max(0, Math.Min(2, m.DiskDisplayIndex)),
                i =>
                {
                    m.DiskDisplayChanged?.Invoke(i, m.PickedDiskIndex);
                    RenderPage(_page, animate: false);
                })));

            if (m.DiskDisplayIndex == 2)
            {
                var items = DiskPickers(m);
                rows.Add(Row("settings.sampling.disk.pick.title", null, Combo(items, m.PickedDiskIndex,
                    i => m.DiskDisplayChanged?.Invoke(2, i))));
            }

            return ExpanderCard("settings.sampling.disk.title", null,
                Switch(on, value => m.SamplingChanged?.Invoke(SystemSampler.MaskDisk, value)), BodyRows(rows.ToArray()), on, dimWhenOff: false);
        }

        private static string[] DiskPickers(SettingsModel m)
        {
            var disks = m.Disks ?? Array.Empty<DiskInfo>();
            if (disks.Count == 0) return new[] { Loc.F("settings.sampling.disk.pick.disconnected", 0) };
            return disks.Select(d => d.TabTitle + " · " + d.Name).ToArray();
        }

        private static UIElement GpuGroup(SettingsModel m)
        {
            bool on = (m.SamplingMask & SystemSampler.MaskGpu) != 0;
            var rows = new List<UIElement>();

            rows.Add(Row("settings.sampling.gpu.mode.title", null, Combo(
                new[] { "settings.sampling.gpu.mode.average", "settings.sampling.gpu.mode.max", "settings.sampling.gpu.mode.specific" },
                Math.Max(0, Math.Min(2, m.GpuDisplayIndex)),
                i =>
                {
                    m.GpuDisplayChanged?.Invoke(i, m.PickedGpuIndex);
                    RenderPage(_page, animate: false);
                })));

            if (m.GpuDisplayIndex == 2)
            {
                var gpus = m.Gpus ?? Array.Empty<GpuInfo>();
                var items = gpus.Count == 0
                    ? new[] { Loc.F("settings.sampling.gpu.pick.disconnected", 0) }
                    : gpus.Select(g => g.TabTitle + " · " + g.Name).ToArray();
                rows.Add(Row("settings.sampling.gpu.pick.title", null,
                    Combo(items, m.PickedGpuIndex, i => m.GpuDisplayChanged?.Invoke(2, i))));
            }

            rows.Add(Row("settings.sampling.gpu.display.title", null, Combo(
                new[]
                {
                    "settings.sampling.gpu.display.usage", "settings.sampling.gpu.display.temp",
                    "settings.sampling.gpu.display.usage-temp", "settings.sampling.gpu.display.vram",
                },
                Math.Max(0, Math.Min(3, m.GpuContentIndex)),
                i =>
                {
                    m.GpuTaskbarContentChanged?.Invoke(i, m.PickedGpuTempIndex, m.GpuTempUnitIndex == 1);
                    RenderPage(_page, animate: false);
                })));

            bool tempShows = m.GpuContentIndex == 1 || m.GpuContentIndex == 2;
            if (tempShows)
            {
                var sources = TempSourceItems(m);
                rows.Add(Row("settings.sampling.gpu.tempsource.title", null,
                    Combo(sources, TempSourceIndex(m, sources), i =>
                    {
                        m.PickedGpuTempIndex = i;
                        m.GpuTaskbarContentChanged?.Invoke(m.GpuContentIndex, i, m.GpuTempUnitIndex == 1);
                    })));
            }

            rows.Add(Row("settings.sampling.gpu.tempunit.title", "settings.sampling.gpu.tempunit.desc", Combo(
                new[] { "settings.sampling.gpu.tempunit.celsius", "settings.sampling.gpu.tempunit.fahrenheit" },
                m.GpuTempUnitIndex == 1 ? 1 : 0,
                i => m.GpuTaskbarContentChanged?.Invoke(m.GpuContentIndex, m.PickedGpuTempIndex, i == 1))));

            return ExpanderCard("GPU", null,
                Switch(on, value => m.SamplingChanged?.Invoke(SystemSampler.MaskGpu, value)), BodyRows(rows.ToArray()), on, dimWhenOff: false);
        }

        private static UIElement NetGroup(SettingsModel m)
        {
            bool on = (m.SamplingMask & SystemSampler.MaskNet) != 0;
            var rows = new List<UIElement>();

            var adapters = AdapterItems(m);
            rows.Add(Row("settings.sampling.net.adapter.title", null,
                Combo(adapters, AdapterIndex(m), i =>
                {
                    if (i == 0) m.NetAdapterChanged?.Invoke("", "");
                    else
                    {
                        var pair = Adapters(m)[i - 1];
                        m.NetAdapterChanged?.Invoke(pair.Id, pair.Label);
                    }
                    RenderPage(_page, animate: false);
                })));

            rows.Add(Row("settings.sampling.net.public-ip.title", "settings.sampling.net.public-ip.desc",
                Switch(m.PublicIpLookup, v => m.PublicIpLookupChanged?.Invoke(v))));

            var clashSwitch = Switch(m.ClashEnabled, v =>
            {
                m.ClashApiChanged?.Invoke(v, (m.ClashApiAddress ?? "").Trim(), (m.ClashApiSecret ?? "").Trim());
                RenderPage(_page, animate: false);
            });
            rows.Add(Row("Clash / Mihomo", "settings.sampling.net.clash.desc", clashSwitch));

            if (m.ClashEnabled)
            {
                // The two fields explain themselves through their row labels (the hint keys), so the
                // boxes carry only the current value — no duplicated placeholder text.
                var address = new WUXC.TextBox
                {
                    Text = m.ClashApiAddress ?? "",
                    MinWidth = 200,
                    HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
                };
                var secret = new WUXC.PasswordBox
                {
                    Password = m.ClashApiSecret ?? "",
                    MinWidth = 200,
                    HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
                };
                FluentStyle.StyleTextBox(address);
                // PasswordBox draws itself from the same TextControl* keys, so the same helper path
                // gives the two fields one look (FluentStyle.StylePasswordBox).
                FluentStyle.StylePasswordBox(secret);

                var result = new WUXC.TextBlock
                {
                    FontSize = FluentStyle.SecondarySize,
                    TextWrapping = WUX.TextWrapping.Wrap,
                    Foreground = FluentStyle.SecondaryText(),
                    Margin = new Thickness(4, 0, 4, 6),
                    Visibility = WUX.Visibility.Collapsed,
                };
                var test = FluentStyle.TextButton(Loc.T("settings.sampling.net.clash.test"));
                // The probe is synchronous and names its own result strings (ClashSampler's
                // TestConnection contract), so it runs off the UI thread; a probe against a dead
                // endpoint would otherwise freeze the window until the HTTP timeout.
                test.Click += async (s, e) =>
                {
                    test.IsEnabled = false;
                    result.Visibility = WUX.Visibility.Visible;
                    result.Text = Loc.T("settings.sampling.net.clash.testing");
                    result.Foreground = FluentStyle.SecondaryText();
                    string enteredAddress = address.Text.Trim();
                    string enteredSecret = secret.Password;
                    (bool ok, string detail) = await Task.Run(
                        () => ClashSampler.TestConnection(enteredAddress, enteredSecret));
                    result.Text = detail;
                    result.Foreground = ok ? ThemeBrush("SystemFillColorSuccessBrush") : ThemeBrush("SystemFillColorCriticalBrush");
                    test.IsEnabled = true;
                };

                address.LostFocus += (s, e) => m.ClashApiChanged?.Invoke(true, address.Text.Trim(), secret.Password);
                secret.LostFocus += (s, e) => m.ClashApiChanged?.Invoke(true, address.Text.Trim(), secret.Password);

                rows.Add(Row("settings.sampling.net.clash.address.hint", null, address));
                rows.Add(Row("settings.sampling.net.clash.secret.hint", null, secret));
                var actions = new WUXC.StackPanel
                {
                    Orientation = WUXC.Orientation.Horizontal,
                    Spacing = 8,
                    Margin = new Thickness(4, 0, 4, 8),
                };
                actions.Children.Add(test);
                rows.Add(actions);
                rows.Add(result);
            }

            return ExpanderCard("settings.sampling.net.title", null,
                Switch(on, value => m.SamplingChanged?.Invoke(SystemSampler.MaskNet, value)), BodyRows(rows.ToArray()), on, dimWhenOff: false);
        }

        internal static IReadOnlyList<(string Id, string Label)> Adapters(SettingsModel m) =>
            m.Adapters ?? Array.Empty<(string, string)>();

        private static string[] AdapterItems(SettingsModel m)
        {
            var items = new List<string> { Loc.T("settings.sampling.net.adapter.auto") };
            foreach (var (_, label) in Adapters(m)) items.Add(label);
            return items.ToArray();
        }

        private static int AdapterIndex(SettingsModel m)
        {
            var id = m.NetAdapterId ?? "";
            if (id.Length == 0) return 0;
            var list = Adapters(m);
            for (int i = 0; i < list.Count; i++)
                if (list[i].Id == id) return i + 1;
            return 0;
        }

        private static string[] TempSourceItems(SettingsModel m)
        {
            var gpus = m.Gpus ?? Array.Empty<GpuInfo>();
            var items = new List<string> { Loc.T("settings.sampling.gpu.tempsource.auto"), Loc.T("settings.sampling.gpu.tempsource.max") };
            if (gpus.Count > 0) items.AddRange(gpus.Select(g => g.TabTitle + " · " + g.Name));
            return items.ToArray();
        }

        private static int TempSourceIndex(SettingsModel m, string[] items) =>
            Math.Max(0, Math.Min(items.Length - 1, m.PickedGpuTempIndex));

        /// <summary>
        /// 设置 → 快捷键。系统匣入口移除之后（m04322 §1），这两条快捷鍵和下面三条命令行参数就是
        /// 卡片被藏起来之后唯一的路，所以这一页既是编辑器也是说明书：解析失败的原文显示在状态行，
        /// 冲突（RegisterHotKey 报 1409）由 <see cref="HotkeyService"/> 记在 Failures 里一并显示。
        /// </summary>
        private static void AppendHotkeysSections(WUXC.StackPanel panel, SettingsModel m)
        {
            panel.Children.Add(Section("settings.hotkeys.section"));

            var open = new WUXC.TextBox
            {
                Text = m.HotkeySettingsOpen ?? "",
                MinWidth = 200,
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
            };
            var toggle = new WUXC.TextBox
            {
                Text = m.HotkeyToggleFloating ?? "",
                MinWidth = 200,
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
            };
            FluentStyle.StyleTextBox(open);
            FluentStyle.StyleTextBox(toggle);

            var status = new WUXC.TextBlock
            {
                FontSize = FluentStyle.SecondarySize,
                TextWrapping = WUX.TextWrapping.Wrap,
                Margin = new Thickness(4, 0, 4, 6),
            };

            void Paint(string text, bool ok)
            {
                status.Text = text ?? "";
                status.Foreground = ok ? FluentStyle.SecondaryText() : ThemeBrush("SystemFillColorCriticalBrush");
                status.Visibility = string.IsNullOrEmpty(status.Text) ? WUX.Visibility.Collapsed : WUX.Visibility.Visible;
            }

            Paint(m.HotkeyStatus?.Invoke() ?? "", true);

            // Enter and leaving the box both commit: a single chord does not need a Save button, and
            // the page does not rebuild on success (a rebuild would drop the caret mid-typing).
            void Commit()
            {
                string error = m.HotkeyChanged?.Invoke((open.Text ?? "").Trim(), (toggle.Text ?? "").Trim());
                if (error == null)
                {
                    if (HotkeyDefinition.TryParse((open.Text ?? "").Trim(), out HotkeyDefinition a, out _))
                        open.Text = a.Format();
                    if (HotkeyDefinition.TryParse((toggle.Text ?? "").Trim(), out HotkeyDefinition b, out _))
                        toggle.Text = b.Format();
                    Paint(m.HotkeyStatus?.Invoke() ?? "", true);
                }
                else
                {
                    Paint(error, false);
                }
            }

            open.LostFocus += (s, e) => Commit();
            toggle.LostFocus += (s, e) => Commit();
            open.KeyDown += (s, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { Commit(); e.Handled = true; } };
            toggle.KeyDown += (s, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { Commit(); e.Handled = true; } };

            var hint = new WUXC.TextBlock
            {
                Text = Loc.T("settings.hotkeys.hint"),
                FontSize = FluentStyle.SecondarySize,
                TextWrapping = WUX.TextWrapping.Wrap,
                Foreground = FluentStyle.SecondaryText(),
                Margin = new Thickness(4, 0, 4, 4),
            };
            var reset = FluentStyle.TextButton(Loc.T("settings.hotkeys.reset"));
            reset.Click += (s, e) =>
            {
                m.HotkeysReset?.Invoke();
                open.Text = HotkeyDefinition.DefaultSettingsOpen;
                toggle.Text = HotkeyDefinition.DefaultToggleFloating;
                Paint(m.HotkeyStatus?.Invoke() ?? "", true);
            };

            panel.Children.Add(Card(
                Row("settings.hotkeys.settings-open", null, open),
                Row("settings.hotkeys.toggle-floating", null, toggle),
                hint,
                status,
                reset));

            panel.Children.Add(Section("settings.hotkeys.recovery.section"));
            WUXC.TextBlock Line(string id) => new WUXC.TextBlock
            {
                Text = Loc.T(id),
                FontSize = FluentStyle.SecondarySize,
                TextWrapping = WUX.TextWrapping.Wrap,
                Foreground = FluentStyle.SecondaryText(),
                Margin = new Thickness(4, 2, 4, 2),
            };
            panel.Children.Add(Card(
                Line("settings.hotkeys.recovery.desc"),
                Line("settings.hotkeys.recovery.hotkeys"),
                Line("settings.hotkeys.recovery.reset"),
                Line("settings.hotkeys.recovery.show-settings"),
                Line("settings.hotkeys.recovery.quit")));
        }

        // ================================ media & lyrics ====================================

        private static Action<bool> _mbConnectionHandler;
        private static Action<Action<bool>> _mbConnectionUnsubscribe;

        private static void DetachMusicBeeStatusSubscription()
        {
            if (_mbConnectionHandler != null && _mbConnectionUnsubscribe != null)
            {
                try { _mbConnectionUnsubscribe(_mbConnectionHandler); } catch { }
            }
            _mbConnectionHandler = null;
            _mbConnectionUnsubscribe = null;
        }

        private static UIElement BuildMediaPage(SettingsModel m)
        {
            var panel = PagePanel("settings.nav.media");

            WUXC.StackPanel mediaStyleHost = null;
            WUXC.StackPanel lyricsSectionHost = null;
            WUXC.StackPanel lyricsDetailsHost = null;

            void RefreshMediaEnabledState()
            {
                bool mediaOn = m.MediaBarEnabled;
                bool lyricsOn = mediaOn && m.MediaLyricsEnabled;
                if (mediaStyleHost != null)
                {
                    mediaStyleHost.IsHitTestVisible = mediaOn;
                    mediaStyleHost.Opacity = mediaOn ? 1.0 : FluentStyle.BodyOffOpacity;
                }
                if (lyricsSectionHost != null)
                {
                    lyricsSectionHost.IsHitTestVisible = mediaOn;
                    lyricsSectionHost.Opacity = mediaOn ? 1.0 : FluentStyle.BodyOffOpacity;
                }
                if (lyricsDetailsHost != null)
                {
                    lyricsDetailsHost.IsHitTestVisible = lyricsOn;
                    lyricsDetailsHost.Opacity = lyricsOn ? 1.0 : FluentStyle.BodyOffOpacity;
                }
            }

            // ==================== 1. 媒體播放器外觀與 MusicBee 橋接 ====================
            panel.Children.Add(Section("settings.media.section.player"));

            var mediaEnabledSwitch = Switch(m.MediaBarEnabled, v =>
            {
                m.MediaBarEnabled = v;
                m.MediaBarEnabledChanged?.Invoke(v);
                RefreshMediaEnabledState();
            });

            var controlsModeCombo = Combo(
                new[]
                {
                    "settings.media.controls.hover",
                    "settings.media.controls.always",
                },
                Math.Clamp(m.MediaControlsModeIndex, 0, 1),
                idx =>
                {
                    m.MediaControlsModeIndex = idx;
                    m.MediaControlsModeChanged?.Invoke(idx);
                });

            var mediaWidthText = FluentStyle.Secondary($"{m.MediaBarWidth} px");
            mediaWidthText.MinWidth = 52;
            mediaWidthText.TextAlignment = WUX.TextAlignment.Right;
            mediaWidthText.VerticalAlignment = WUX.VerticalAlignment.Center;
            mediaWidthText.Margin = new Thickness(8, 0, 0, 0);

            var mediaWidthSlider = new WUXC.Slider
            {
                Minimum = TaskbarLayoutCoordinator.MinMediaWidthDip,
                Maximum = TaskbarLayoutCoordinator.MaxMediaWidthDip,
                StepFrequency = 10,
                Value = Math.Clamp(m.MediaBarWidth, TaskbarLayoutCoordinator.MinMediaWidthDip, TaskbarLayoutCoordinator.MaxMediaWidthDip),
                MinWidth = 160,
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
            };
            mediaWidthSlider.ValueChanged += (s, e) =>
            {
                int px = (int)Math.Round(e.NewValue);
                mediaWidthText.Text = $"{px} px";
                m.MediaBarWidth = px;
                m.MediaBarWidthChanged?.Invoke(px);
            };
            var mediaWidthBox = new WUXC.StackPanel
            {
                Orientation = WUXC.Orientation.Horizontal,
                VerticalAlignment = WUX.VerticalAlignment.Center,
                HorizontalAlignment = WUX.HorizontalAlignment.Right,
            };
            mediaWidthBox.Children.Add(mediaWidthSlider);
            mediaWidthBox.Children.Add(mediaWidthText);

            var mbStatus = new WUXC.TextBlock
            {
                FontSize = FluentStyle.SecondarySize,
                VerticalAlignment = WUX.VerticalAlignment.Center,
            };
            void UpdateMusicBeeStatus()
            {
                bool connected = m.IsMusicBeeConnected?.Invoke() == true;
                mbStatus.Text = Loc.T(connected ? "settings.media.musicbee.connected" : "settings.media.musicbee.disconnected");
                mbStatus.Foreground = connected
                    ? ThemeBrush("SystemFillColorSuccessBrush")
                    : FluentStyle.SecondaryText();
            }
            UpdateMusicBeeStatus();

            var mbInstallHint = new WUXC.TextBlock
            {
                FontSize = FluentStyle.SecondarySize,
                Foreground = FluentStyle.SecondaryText(),
                TextWrapping = WUX.TextWrapping.Wrap,
                Margin = new Thickness(4, 2, 4, 4),
                Visibility = WUX.Visibility.Collapsed,
            };

            var mbInstallBtn = FluentStyle.TextButton(Loc.T("settings.media.musicbee.install.btn"));
            FluentStyle.StyleButton(mbInstallBtn, ButtonLook.Standard);
            mbInstallBtn.Margin = new Thickness(10, 0, 0, 0);
            mbInstallBtn.Click += (s, e) =>
            {
                if (m.InstallMusicBeePlugin == null) return;
                var res = m.InstallMusicBeePlugin();
                if (res.Cancelled) return;
                if (res.Ok)
                {
                    mbInstallHint.Foreground = ThemeBrush("SystemFillColorSuccessBrush");
                    mbInstallHint.Text = res.NeedsRestart
                        ? Loc.F("settings.media.musicbee.install.ok-restart", res.TargetPath)
                        : Loc.F("settings.media.musicbee.install.ok", res.TargetPath);
                    mbInstallHint.Visibility = WUX.Visibility.Visible;
                    FluentStyle.FlashButtonLabel(mbInstallBtn, Loc.T("settings.media.musicbee.install.done"), Loc.T("settings.media.musicbee.install.btn"));
                }
                else
                {
                    mbInstallHint.Foreground = ThemeBrush("SystemFillColorCriticalBrush");
                    mbInstallHint.Text = string.IsNullOrEmpty(res.ErrorDetail)
                        ? Loc.T(res.ErrorKey ?? "settings.media.musicbee.install.err-generic")
                        : Loc.F(res.ErrorKey ?? "settings.media.musicbee.install.err-generic", res.ErrorDetail);
                    mbInstallHint.Visibility = WUX.Visibility.Visible;
                }
                UpdateMusicBeeStatus();
            };

            var mbRight = new WUXC.StackPanel
            {
                Orientation = WUXC.Orientation.Horizontal,
                VerticalAlignment = WUX.VerticalAlignment.Center,
                HorizontalAlignment = WUX.HorizontalAlignment.Right,
            };
            mbRight.Children.Add(mbStatus);
            mbRight.Children.Add(mbInstallBtn);

            DetachMusicBeeStatusSubscription();
            if (m.SubscribeMusicBeeConnection != null)
            {
                var dq = mbStatus.DispatcherQueue;
                Action<bool> handler = _ =>
                {
                    try { dq?.TryEnqueue(UpdateMusicBeeStatus); } catch { }
                };
                _mbConnectionHandler = handler;
                _mbConnectionUnsubscribe = m.UnsubscribeMusicBeeConnection;
                m.SubscribeMusicBeeConnection(handler);
            }

            var mediaScrollCombo = Combo(
                new[]
                {
                    "settings.media.lyrics.scroll.loop",
                    "settings.media.lyrics.scroll.bounce",
                },
                Math.Max(0, Math.Min(1, m.MediaTitleScrollModeIndex)),
                idx =>
                {
                    m.MediaTitleScrollModeIndex = idx;
                    m.MediaTitleScrollModeChanged?.Invoke(idx);
                });

            mediaStyleHost = new WUXC.StackPanel { Spacing = 0 };
            mediaStyleHost.Children.Add(Row("settings.media.controls.title", "settings.media.controls.desc", controlsModeCombo));
            mediaStyleHost.Children.Add(FluentStyle.Separator());
            mediaStyleHost.Children.Add(Row("settings.media.width.title", "settings.media.width.desc", mediaWidthBox));
            mediaStyleHost.Children.Add(FluentStyle.Separator());
            mediaStyleHost.Children.Add(Row("settings.media.scroll.title", "settings.media.scroll.desc", mediaScrollCombo));

            panel.Children.Add(Card(
                Row("menu.media.show-bar", "settings.media.zone.media.desc", mediaEnabledSwitch),
                mediaStyleHost,
                Row("settings.media.musicbee.title", "settings.media.musicbee.desc", mbRight),
                mbInstallHint));

            // ==================== 2. 固定寬度歌詞欄 ====================
            lyricsSectionHost = new WUXC.StackPanel { Spacing = 0 };
            lyricsSectionHost.Children.Add(Section("settings.media.section.lyrics"));

            var lyricsSwitch = Switch(m.MediaLyricsEnabled, v =>
            {
                m.MediaLyricsEnabled = v;
                m.MediaLyricsEnabledChanged?.Invoke(v);
                RefreshMediaEnabledState();
            });

            var bilingualSwitch = Switch(m.MediaLyricsBilingual, v =>
            {
                m.MediaLyricsBilingual = v;
                m.MediaLyricsBilingualChanged?.Invoke(v);
            });

            var widthText = FluentStyle.Secondary($"{m.MediaLyricsWidth} px");
            widthText.MinWidth = 52;
            widthText.TextAlignment = WUX.TextAlignment.Right;
            widthText.VerticalAlignment = WUX.VerticalAlignment.Center;
            widthText.Margin = new Thickness(8, 0, 0, 0);

            var widthSlider = new WUXC.Slider
            {
                Minimum = MediaTaskbarWindow.MinLyricsWidthDip,
                Maximum = MediaTaskbarWindow.MaxLyricsWidthDip,
                StepFrequency = 10,
                Value = Math.Clamp(m.MediaLyricsWidth, MediaTaskbarWindow.MinLyricsWidthDip, MediaTaskbarWindow.MaxLyricsWidthDip),
                MinWidth = 160,
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
            };
            widthSlider.ValueChanged += (s, e) =>
            {
                int px = (int)Math.Round(e.NewValue);
                widthText.Text = $"{px} px";
                m.MediaLyricsWidth = px;
                m.MediaLyricsWidthChanged?.Invoke(px);
            };
            var widthBox = new WUXC.StackPanel
            {
                Orientation = WUXC.Orientation.Horizontal,
                VerticalAlignment = WUX.VerticalAlignment.Center,
                HorizontalAlignment = WUX.HorizontalAlignment.Right,
            };
            widthBox.Children.Add(widthSlider);
            widthBox.Children.Add(widthText);

            var scrollCombo = Combo(
                new[]
                {
                    "settings.media.lyrics.scroll.loop",
                    "settings.media.lyrics.scroll.bounce",
                },
                Math.Max(0, Math.Min(1, m.MediaLyricsScrollModeIndex)),
                idx =>
                {
                    m.MediaLyricsScrollModeIndex = idx;
                    m.MediaLyricsScrollModeChanged?.Invoke(idx);
                });

            var dirInput = new WUXC.TextBox
            {
                Text = m.MediaLocalLyricsDir ?? "",
                MinWidth = 190,
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
            };
            FluentStyle.StyleTextBox(dirInput);
            var dirBrowse = FluentStyle.TextButton(Loc.T("settings.media.lyrics.local-dir.browse"));
            dirBrowse.Margin = new Thickness(6, 0, 0, 0);
            dirBrowse.Click += (s, e) =>
            {
                string picked = m.BrowseMediaLyricsDir?.Invoke((dirInput.Text ?? "").Trim());
                if (!string.IsNullOrWhiteSpace(picked))
                {
                    dirInput.Text = picked;
                    m.MediaLocalLyricsDir = picked;
                    m.MediaLocalLyricsDirChanged?.Invoke(picked);
                }
            };
            var dirApply = FluentStyle.TextButton(Loc.T("settings.media.lyrics.local-dir.apply"));
            dirApply.Margin = new Thickness(6, 0, 0, 0);
            dirApply.Click += (s, e) =>
            {
                string val = (dirInput.Text ?? "").Trim();
                m.MediaLocalLyricsDir = val;
                m.MediaLocalLyricsDirChanged?.Invoke(val);
                FluentStyle.FlashButtonLabel(dirApply, "✓", Loc.T("settings.media.lyrics.local-dir.apply"));
            };
            var dirRow = new WUXC.StackPanel
            {
                Orientation = WUXC.Orientation.Horizontal,
                VerticalAlignment = WUX.VerticalAlignment.Center,
                HorizontalAlignment = WUX.HorizontalAlignment.Right,
            };
            dirRow.Children.Add(dirInput);
            dirRow.Children.Add(dirBrowse);
            dirRow.Children.Add(dirApply);

            var onlineSwitch = Switch(m.MediaLyricsOnline, v =>
            {
                m.MediaLyricsOnline = v;
                m.MediaLyricsOnlineChanged?.Invoke(v);
            });

            var offsetText = FluentStyle.Secondary($"{m.MediaLyricsOffsetMs:+#;-#;0} ms");
            offsetText.MinWidth = 64;
            offsetText.TextAlignment = WUX.TextAlignment.Right;
            offsetText.VerticalAlignment = WUX.VerticalAlignment.Center;
            offsetText.Margin = new Thickness(8, 0, 0, 0);

            var offsetSlider = new WUXC.Slider
            {
                Minimum = -2000,
                Maximum = 2000,
                StepFrequency = 50,
                Value = Math.Max(-2000, Math.Min(2000, m.MediaLyricsOffsetMs)),
                MinWidth = 160,
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
            };
            offsetSlider.ValueChanged += (s, e) =>
            {
                int ms = (int)Math.Round(e.NewValue);
                offsetText.Text = $"{ms:+#;-#;0} ms";
                m.MediaLyricsOffsetMs = ms;
                m.MediaLyricsOffsetChanged?.Invoke(ms);
            };
            var offsetBox = new WUXC.StackPanel
            {
                Orientation = WUXC.Orientation.Horizontal,
                VerticalAlignment = WUX.VerticalAlignment.Center,
                HorizontalAlignment = WUX.HorizontalAlignment.Right,
            };
            offsetBox.Children.Add(offsetSlider);
            offsetBox.Children.Add(offsetText);

            var clearCacheBtn = FluentStyle.TextButton(Loc.T("settings.media.lyrics.cache.clear"));
            FluentStyle.StyleButton(clearCacheBtn, ButtonLook.Standard);
            clearCacheBtn.Click += (s, e) =>
            {
                int n = m.ClearLyricsCache?.Invoke() ?? 0;
                FluentStyle.FlashButtonLabel(clearCacheBtn, Loc.F("settings.media.lyrics.cache.cleared", n), Loc.T("settings.media.lyrics.cache.clear"));
            };

            lyricsDetailsHost = new WUXC.StackPanel { Spacing = 0 };
            var detailRows = new UIElement[]
            {
                Row("settings.media.lyrics.bilingual.title", "settings.media.lyrics.bilingual.desc", bilingualSwitch),
                Row("settings.media.lyrics.width.title", "settings.media.lyrics.width.desc", widthBox),
                Row("settings.media.lyrics.scroll.title", "settings.media.lyrics.scroll.desc", scrollCombo),
                Row("settings.media.lyrics.local-dir.title", "settings.media.lyrics.local-dir.desc", dirRow),
                Row("settings.media.lyrics.online.title", "settings.media.lyrics.online.desc", onlineSwitch),
                Row("settings.media.lyrics.offset.title", "settings.media.lyrics.offset.desc", offsetBox),
                Row("settings.media.lyrics.cache.title", "settings.media.lyrics.cache.desc", clearCacheBtn),
            };
            for (int i = 0; i < detailRows.Length; i++)
            {
                if (i > 0) lyricsDetailsHost.Children.Add(FluentStyle.Separator());
                lyricsDetailsHost.Children.Add(detailRows[i]);
            }

            lyricsSectionHost.Children.Add(Card(
                Row("settings.media.lyrics.enabled.title", "settings.media.lyrics.enabled.desc", lyricsSwitch),
                lyricsDetailsHost));
            panel.Children.Add(lyricsSectionHost);

            RefreshMediaEnabledState();
            return panel;
        }

        private static UIElement BuildAboutPage(SettingsModel m)
        {
            var panel = PagePanel("settings.nav.about");

            panel.Children.Add(Card(RowRaw("FluentMonitor", Loc.F("settings.about.version", VersionInfo.Current), null)));

            var box = new WUXC.StackPanel
            {
                Orientation = WUXC.Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = WUX.VerticalAlignment.Center,
            };
            var github = FluentStyle.TextButton("GitHub");
            github.Click += (s, e) => SystemEffects.Open(SettingsLinks.GitHub);
            var credits = FluentStyle.TextButton(Loc.T("settings.about.credits"));
            credits.Click += (s, e) => SystemEffects.Open(SettingsLinks.Acknowledgements);
            box.Children.Add(github);
            box.Children.Add(credits);
            panel.Children.Add(Card(RowRaw(Loc.T("settings.about.license.title"), Loc.T("settings.about.copyright"), box)));

            panel.Children.Add(Section("settings.about.update.section"));

            WUXC.Grid headerRow = FluentStyle.Row("GitHub Releases", out WUXC.StackPanel labelHost);
            WUXC.TextBlock statusText = FluentStyle.Secondary(Loc.T("settings.about.update.idle"));
            labelHost.Children.Add(statusText);

            var checkBtn = FluentStyle.TextButton(Loc.T("settings.about.update.check"));
            checkBtn.Click += (s, e) => m.CheckForUpdates?.Invoke();
            var cancelBtn = FluentStyle.TextButton(Loc.T("settings.about.update.cancel"));
            cancelBtn.Visibility = WUX.Visibility.Collapsed;
            cancelBtn.Click += (s, e) => m.CancelUpdateDownload?.Invoke();

            var headerButtons = new WUXC.StackPanel
            {
                Orientation = WUXC.Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = WUX.VerticalAlignment.Center,
                HorizontalAlignment = WUX.HorizontalAlignment.Right,
            };
            headerButtons.Children.Add(checkBtn);
            headerButtons.Children.Add(cancelBtn);
            WUXC.Grid.SetColumn(headerButtons, 1);
            headerRow.Children.Add(headerButtons);

            var progressBar = new WUXC.ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Height = 4,
                Margin = new Thickness(4, 4, 4, 8),
                Foreground = FluentStyle.Accent(),
                Visibility = WUX.Visibility.Collapsed,
            };

            var notesText = new WUXC.TextBlock
            {
                FontSize = FluentStyle.SecondarySize,
                TextWrapping = WUX.TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            };
            var notesScroll = new WUXC.ScrollViewer
            {
                MaxHeight = 160,
                VerticalScrollBarVisibility = WUXC.ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = WUXC.ScrollBarVisibility.Disabled,
                Content = notesText,
            };
            var notesBox = FluentStyle.InsetCard(FluentStyle.ControlRadius, new Thickness(12, 8, 12, 8), notesScroll);
            var notesHeader = FluentStyle.Caption(Loc.T("settings.about.update.notes-title"));
            notesHeader.Margin = new Thickness(0, 0, 0, 4);
            var notesHost = new WUXC.StackPanel
            {
                Margin = new Thickness(4, 4, 4, 6),
                Visibility = WUX.Visibility.Collapsed,
            };
            notesHost.Children.Add(notesHeader);
            notesHost.Children.Add(notesBox);

            var downloadBtn = FluentStyle.AccentButton(Loc.T("settings.about.update.download"));
            downloadBtn.Click += (s, e) => m.DownloadAndInstallUpdate?.Invoke();
            var viewReleaseBtn = FluentStyle.TextButton(Loc.T("settings.about.update.view-release"));
            var views = new AboutUpdateViews
            {
                StatusText = statusText,
                CheckButton = checkBtn,
                CancelButton = cancelBtn,
                ProgressBar = progressBar,
                NotesHost = notesHost,
                NotesText = notesText,
                DownloadButton = downloadBtn,
                ViewReleaseButton = viewReleaseBtn,
                CurrentReleaseUrl = AppUpdater.FallbackReleasesUrl,
            };
            viewReleaseBtn.Click += (s, e) =>
            {
                string url = string.IsNullOrWhiteSpace(views.CurrentReleaseUrl)
                    ? AppUpdater.FallbackReleasesUrl
                    : views.CurrentReleaseUrl;
                SystemEffects.Open(url);
            };

            var actionHost = new WUXC.StackPanel
            {
                Orientation = WUXC.Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(4, 4, 4, 8),
                Visibility = WUX.Visibility.Collapsed,
            };
            actionHost.Children.Add(downloadBtn);
            actionHost.Children.Add(viewReleaseBtn);
            views.ActionHost = actionHost;

            _aboutViews = views;
            panel.Children.Add(Card(headerRow, progressBar, notesHost, actionHost));
            ApplyUpdateSnapshot(m.GetUpdateSnapshot?.Invoke() ?? UpdateSnapshot.Idle());

            panel.Children.Add(Section("settings.appearance.section.system-effects"));
            panel.Children.Add(EffectCard("settings.appearance.system-animation.title", "settings.appearance.system-animation.desc",
                SystemEffects.AnimationsEnabled, SystemEffects.AnimationSettingsUri));
            panel.Children.Add(EffectCard("settings.appearance.system-transparency.title", "settings.appearance.system-transparency.desc",
                SystemEffects.TransparencyEnabled, SystemEffects.TransparencySettingsUri));

            return panel;
        }

        private static void ApplyUpdateSnapshot(UpdateSnapshot snapshot)
        {
            if (snapshot == null) snapshot = UpdateSnapshot.Idle();
            if (_aboutUpdateDot != null)
            {
                _aboutUpdateDot.Visibility = snapshot.Phase == UpdatePhase.Available
                    ? WUX.Visibility.Visible
                    : WUX.Visibility.Collapsed;
            }

            AboutUpdateViews v = _aboutViews;
            if (v == null) return;

            v.StatusText.Text = string.IsNullOrEmpty(snapshot.StatusMessage)
                ? Loc.T("settings.about.update.idle")
                : snapshot.StatusMessage;

            bool busy = snapshot.IsBusy;
            bool canCancel = snapshot.Phase == UpdatePhase.Downloading;
            v.CheckButton.Visibility = canCancel ? WUX.Visibility.Collapsed : WUX.Visibility.Visible;
            v.CheckButton.IsEnabled = !busy;
            v.CancelButton.Visibility = canCancel ? WUX.Visibility.Visible : WUX.Visibility.Collapsed;
            v.CancelButton.IsEnabled = canCancel;

            if (busy && snapshot.Phase != UpdatePhase.Idle)
            {
                v.ProgressBar.Visibility = WUX.Visibility.Visible;
                if (snapshot.Progress >= 0 && snapshot.Phase == UpdatePhase.Downloading)
                {
                    v.ProgressBar.IsIndeterminate = false;
                    v.ProgressBar.Value = Math.Max(0, Math.Min(100, snapshot.Progress * 100.0));
                }
                else
                {
                    v.ProgressBar.IsIndeterminate = true;
                }
            }
            else
            {
                v.ProgressBar.IsIndeterminate = false;
                v.ProgressBar.Visibility = WUX.Visibility.Collapsed;
            }

            UpdateReleaseInfo release = snapshot.Release;
            v.CurrentReleaseUrl = release?.ReleasePageUrl ?? AppUpdater.FallbackReleasesUrl;

            string notes = release?.ReleaseNotes;
            if (!string.IsNullOrWhiteSpace(notes))
            {
                v.NotesText.Text = notes;
                v.NotesHost.Visibility = WUX.Visibility.Visible;
            }
            else
            {
                v.NotesHost.Visibility = WUX.Visibility.Collapsed;
            }

            bool showDownload = !busy && release != null && release.CanAutoInstall &&
                (snapshot.Phase == UpdatePhase.Available || snapshot.Phase == UpdatePhase.Failed);
            bool showViewRelease = !busy && (release != null || snapshot.Phase == UpdatePhase.Failed);
            v.DownloadButton.Visibility = showDownload ? WUX.Visibility.Visible : WUX.Visibility.Collapsed;
            v.ViewReleaseButton.Visibility = showViewRelease ? WUX.Visibility.Visible : WUX.Visibility.Collapsed;
            v.ActionHost.Visibility = (showDownload || showViewRelease) ? WUX.Visibility.Visible : WUX.Visibility.Collapsed;
        }

        internal static void NavigateTo(int pageIndex)
        {
            if (_pagePanel == null) return;
            int clamped = Math.Max(0, Math.Min(NavLabels.Length - 1, pageIndex));
            Select(clamped, animate: true);
        }

        internal static void NotifyUpdateStateChanged(UpdateSnapshot snapshot)
        {
            if (_pagePanel == null && _aboutUpdateDot == null) return;
            try { ApplyUpdateSnapshot(snapshot); }
            catch (Exception ex) { Logger.WarnOnce("settings-update-refresh", "刷新更新状态失败", ex); }
        }

        internal static void OnWindowClosed()
        {
            StopPillBoard();
            DetachMusicBeeStatusSubscription();
            _aboutViews = null;
            _aboutUpdateDot = null;
            _pagePanel = null;
            _pageScroller = null;
            _fadeTop = null;
            _fadeBottom = null;
            _navPanel = null;
            _navPill = null;
            _navButtons.Clear();
            _navHighlights.Clear();
            _model = null;
        }

        // ================================ building blocks =================================

        private static WUXC.StackPanel PagePanel(string titleId)
        {
            var panel = new WUXC.StackPanel();
            panel.Children.Add(FluentStyle.PageTitle(Loc.T(titleId)));
            return panel;
        }

        private static WUXC.TextBlock Section(string textOrId) => FluentStyle.SectionHeader(Loc.T(textOrId));

        private static WUXC.Border Card(params UIElement[] children) => FluentStyle.Card(children);

        private static WUXC.Grid Row(string titleId, string descId, FrameworkElement control, bool gated = false)
            => RowRaw(Loc.T(titleId), string.IsNullOrEmpty(descId) ? null : Loc.T(descId), control, gated);

        private static WUXC.Grid RowIdOnly(string literal, FrameworkElement control)
            => RowRaw(literal, null, control, false);

        /// <summary>
        /// MakeRow (26101-26132) through <see cref="FluentStyle.Row"/>: two equal columns, 44 px minimum,
        /// 4/6 padding, label plus an optional 12 px/60 % description. The control is centred in column
        /// 1 — stretched when it fills the column (pickers, sliders, text fields, 26123-26127),
        /// right-aligned otherwise. A gated row (a control the master switch disables) dims to the
        /// reference's 0.45 and stops taking input.
        /// </summary>
        private static WUXC.Grid RowRaw(string title, string description, FrameworkElement control, bool gated = false)
        {
            WUXC.Grid grid = FluentStyle.Row(title, out WUXC.StackPanel labelHost);
            if (!string.IsNullOrEmpty(description)) labelHost.Children.Add(FluentStyle.Secondary(description));
            if (gated) labelHost.Opacity = FluentStyle.BodyOffOpacity;

            if (control != null)
            {
                control.VerticalAlignment = WUX.VerticalAlignment.Center;
                bool fills = control is WUXC.ComboBox || control is WUXC.Slider
                    || control is WUXC.TextBox || control is WUXC.PasswordBox;
                control.HorizontalAlignment = fills
                    ? WUX.HorizontalAlignment.Stretch
                    : WUX.HorizontalAlignment.Right;
                if (gated)
                {
                    control.Opacity = FluentStyle.BodyOffOpacity;
                    control.IsHitTestVisible = false;
                }

                WUXC.Grid.SetColumn(control, 1);
                grid.Children.Add(control);
            }
            else
            {
                // The reference's MakeRow always carries a control in column 1 (26101-26132); a row
                // that is only a label (a card heading, 关于's version line) spans both columns instead
                // of wrapping inside half the card.
                WUXC.Grid.SetColumnSpan(labelHost, 2);
            }

            return grid;
        }

        /// <summary>renderCardInto 28434-28438: a 1 px rule between the rows of the same card.</summary>
        private static WUXC.StackPanel Rows(params UIElement[] rows)
        {
            var panel = new WUXC.StackPanel { Spacing = 0 };
            foreach (UIElement row in rows)
            {
                if (row == null) continue;
                if (panel.Children.Count > 0) panel.Children.Add(FluentStyle.Separator());
                panel.Children.Add(row);
            }

            return panel;
        }

        /// <summary>An expander body: the same rows, inset so their controls sit under the header's
        /// switch and clear of the chevron (28440).</summary>
        private static WUXC.StackPanel BodyRows(params UIElement[] rows)
        {
            WUXC.StackPanel panel = Rows(rows);
            foreach (UIElement child in panel.Children)
            {
                if (child is FrameworkElement element) element.Margin = new Thickness(0, 0, ExpanderBodyInset, 0);
            }

            return panel;
        }

        /// <summary>
        /// AttachExpander (28255-28323): the master row is the card's header, a chevron collapses the
        /// body, and the body's opacity follows the master switch (1.0 / 0.45, animated over 180 ms).
        /// The fold state is remembered per card so a rebuild does not re-open what the user closed
        /// (s_expanderOpen, 28249-28251).
        ///
        /// Deviation: <paramref name="dimWhenOff"/> false cards (GPU / 磁盘 / 网络) keep their pickers
        /// usable while the mask is off. The reference always gates the body on the master switch
        /// (28299); here that would change behaviour rather than appearance, so it is preserved.
        /// </summary>
        private static UIElement ExpanderCard(string titleId, string descId, FrameworkElement master,
            WUXC.StackPanel body, bool on, bool dimWhenOff)
        {
            string key = titleId + "|" + (descId ?? "");
            bool open = _expanderOpen.TryGetValue(key, out bool saved) ? saved : (on || !dimWhenOff);
            _expanderOpen[key] = open;

            bool Active() => master is WUXC.ToggleSwitch toggle ? toggle.IsOn : on;
            double Level() => Active() || !dimWhenOff ? 1.0 : FluentStyle.BodyOffOpacity;

            var inner = new WUXC.StackPanel { Spacing = 0 };
            var header = new WUXC.Grid { ColumnSpacing = 8 };
            header.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
            header.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(0, WUX.GridUnitType.Auto) });

            WUXC.Grid masterRow = Row(titleId, descId, master);
            WUXC.Grid.SetColumn(masterRow, 0);
            header.Children.Add(masterRow);

            // Chevron 28278-28295: the 10 px glyph turns 0 -> 180, inside a 32 px subtle button.
            var glyph = FluentStyle.Icon("\uE972", 10);
            glyph.RenderTransformOrigin = new Point(0.5, 0.5);
            var turn = new WUXM.RotateTransform { Angle = open ? 180 : 0 };
            glyph.RenderTransform = turn;

            var chevron = new WUXC.Button
            {
                Content = glyph,
                Width = FluentStyle.IconButtonSize,
                Height = FluentStyle.IconButtonSize,
                Padding = new Thickness(0),
                VerticalAlignment = WUX.VerticalAlignment.Center,
            };
            FluentStyle.StyleButton(chevron, ButtonLook.Subtle);
            WUX.Automation.AutomationProperties.SetName(chevron, Loc.T(titleId));
            WUXC.Grid.SetColumn(chevron, 1);
            header.Children.Add(chevron);

            inner.Children.Add(header);

            body.Visibility = open ? WUX.Visibility.Visible : WUX.Visibility.Collapsed;
            body.Opacity = Level();
            body.IsHitTestVisible = Active() || !dimWhenOff;
            inner.Children.Add(body);

            // 28300-28301: the body dims or brightens in 180 ms when the master switch flips.
            if (master is WUXC.ToggleSwitch toggleSwitch)
            {
                toggleSwitch.Toggled += (s, e) =>
                {
                    double from = body.Opacity;
                    double level = Level();
                    body.Opacity = level;
                    body.IsHitTestVisible = Active() || !dimWhenOff;
                    if (FluentStyle.MotionOn)
                    {
                        FluentStyle.AnimateTo(body, "Opacity", level, FluentStyle.ExpanderBodyMs, from);
                    }
                };
            }

            void Toggle()
            {
                bool opening = body.Visibility != WUX.Visibility.Visible;
                _expanderOpen[key] = opening;
                if (!opening)
                {
                    // Closing is immediate: the chevron turns (200 ms) and the body leaves the layout
                    // at once (28304-28308).
                    turn.Angle = 0;
                    if (FluentStyle.MotionOn)
                    {
                        FluentStyle.AnimateTo(turn, "Angle", 0, FluentStyle.ExpanderChevronMs, 180);
                    }

                    body.Visibility = WUX.Visibility.Collapsed;
                    return;
                }

                body.Visibility = WUX.Visibility.Visible;
                double level = Level();
                body.Opacity = level;
                turn.Angle = 180;
                if (!FluentStyle.MotionOn) return;

                // Opening: the body drops in from -8 px over 220 ms while it fades in over 180 ms
                // (28309-28314).
                var slide = new WUXM.TranslateTransform { Y = 0 };
                body.RenderTransform = slide;
                FluentStyle.AnimateTo(slide, "Y", 0, FluentStyle.ExpanderSlideMs, -8, FluentStyle.StrongEaseOut());
                FluentStyle.AnimateTo(body, "Opacity", level, FluentStyle.ExpanderBodyMs, 0, null);
                FluentStyle.AnimateTo(turn, "Angle", 180, FluentStyle.ExpanderChevronMs, 0, null);
            }

            chevron.Click += (s, e) => Toggle();

            // 28317-28322: the header toggles too, except where the click landed on a control — that
            // control keeps its own click. The reference walks up looking for a Button; the stock
            // controls are several types, so every interactive one is checked.
            header.Tapped += (s, e) =>
            {
                var node = e.OriginalSource as DependencyObject;
                while (node != null && !ReferenceEquals(node, header))
                {
                    if (node is WUXC.Primitives.ButtonBase || node is WUXC.ToggleSwitch
                        || node is WUXC.ComboBox || node is WUXC.Slider || node is WUXC.TextBox
                        || node is WUXC.PasswordBox || node is WUXC.CheckBox)
                    {
                        return;
                    }

                    node = WUXM.VisualTreeHelper.GetParent(node);
                }

                Toggle();
            };

            var card = Card(inner);
            return card;
        }

        private static WUXC.Button GlyphButton(string glyph, Action onClick)
        {
            var button = new WUXC.Button
            {
                Content = FluentStyle.Icon(glyph, 12),
                Width = FluentStyle.IconButtonSize,
                Height = FluentStyle.IconButtonSize,
                Padding = new Thickness(0),
                VerticalAlignment = WUX.VerticalAlignment.Center,
            };
            FluentStyle.StyleButton(button, ButtonLook.Subtle);
            button.Click += (s, e) => onClick();
            return button;
        }

        private static WUXC.ToggleSwitch Switch(bool isOn, Action<bool> changed)
        {
            var toggle = new WUXC.ToggleSwitch
            {
                IsOn = isOn,
                OnContent = "",
                OffContent = "",
                MinWidth = 0,
            };
            FluentStyle.StyleToggleSwitch(toggle);
            toggle.Toggled += (s, e) => changed?.Invoke(toggle.IsOn);
            return toggle;
        }

        private static WUXC.ComboBox Combo(string[] items, int selectedIndex, Action<int> changed)
        {
            var combo = new WUXC.ComboBox
            {
                MinWidth = 160,
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
            };
            FluentStyle.StyleComboBox(combo);
            // Items are either resource ids ("settings.…") or literal device names, so only the
            // former are looked up — a device name that happens to contain a dot stays verbatim.
            foreach (string item in items)
            {
                combo.Items.Add(new WUXC.ComboBoxItem
                {
                    Content = item.StartsWith("settings.", StringComparison.Ordinal) ? Loc.T(item) : item,
                });
            }
            combo.SelectedIndex = Math.Max(0, Math.Min(items.Length - 1, selectedIndex));
            bool ready = false;
            combo.SelectionChanged += (s, e) =>
            {
                if (!ready) return;
                changed?.Invoke(combo.SelectedIndex);
            };
            ready = true;
            return combo;
        }

        private static WUXM.Brush ThemeBrush(string key)
        {
            if (Application.Current?.Resources != null &&
                Application.Current.Resources.TryGetValue(key, out object value) &&
                value is WUXM.Brush brush)
            {
                return brush;
            }
            Logger.WarnOnce("settings-brush", "缺少主题画刷：" + key);
            return new WUXM.SolidColorBrush(Colors.Transparent);
        }

        /// <summary>Re-renders the visible page after state changed elsewhere (the right-click menu
        /// can toggle 精簡模式 / 悬浮模式 while this window is open). No-op when no page is built.</summary>
        internal static void RefreshLive()
        {
            if (_pagePanel == null) return;
            try
            {
                // The surface can be refreshed because the theme changed, so the tokens are re-read
                // before the page is rebuilt; the fade strips and the accent pill carry their brushes
                // by value and have to be repainted here.
                _light = FluentStyle.ReadLightTheme();
                _mica = DwmMaterial.IsBackdropSupported;
                FluentStyle.SetTheme(_light, _mica);
                RefreshScrollFade(_fadeTop);
                RefreshScrollFade(_fadeBottom);
                if (_navPill != null) _navPill.Background = FluentStyle.Accent();
                if (_aboutUpdateDot != null) _aboutUpdateDot.Background = FluentStyle.Accent();
                RenderPage(_page, false);
            }
            catch (Exception ex) { Logger.WarnOnce("settings-refresh", "刷新设置页失败", ex); }
        }

        private static int IntervalToIndex(int ms) => ms <= 500 ? 0 : ms >= 2000 ? 2 : 1;

        private static int IndexToInterval(int index) => index switch { 0 => 500, 2 => 2000, _ => 1000 };
    }

    /// <summary>Links the 关于 page opens in the browser.</summary>
    internal static class SettingsLinks
    {
        internal const string GitHub = "https://github.com/BloodMoon912/FluentMonitor";
        internal const string Acknowledgements = "https://github.com/BloodMoon912/FluentMonitor#参考--致谢--开源许可";
    }
}
