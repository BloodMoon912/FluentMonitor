using System;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using WUXC = Microsoft.UI.Xaml.Controls;
using WUXM = Microsoft.UI.Xaml.Media;
using WinUIWindow = Microsoft.UI.Xaml.Window;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// The WinUI 3 host for the five detail pages — the replacement for the old WPF
    /// <c>DetailWindow</c>. It is a borderless Mica window 420 DIP wide, sized to its content,
    /// placed next to
    /// the overlay that was clicked (anchored to that overlay's rect rather than the cursor),
    /// and it keeps the three behaviours the WPF shell owned:
    ///
    /// <list type="bullet">
    /// <item>per-column content — <see cref="ShowColumn"/> picks one of the five
    /// <see cref="DetailKit.Page"/>s;</item>
    /// <item>pin — while pinned the window survives "click outside"; the owner lights the
    /// column up as selected again when it is unpinned;</item>
    /// <item>click-outside close — an unpinned window closes on <c>Activated</c> with
    /// <see cref="WindowActivationState.Deactivated"/>, the WinUI equivalent of the old
    /// <c>Window_Deactivated</c>, so <see cref="App"/> keeps its single dismissal path.</item>
    /// </list>
    ///
    /// <para>Refresh model: the pages are built once per open and only ever rewrite text. Two
    /// drivers feed them — <see cref="Refresh"/> from App's sampling-tick push, and a
    /// <see cref="DispatcherTimer"/> at <c>snapshot.SampleIntervalMs</c> so the window stays
    /// live even if that push ever stops.</para>
    /// </summary>
    internal sealed class DetailWindowUi : IDisposable
    {
        // Client size in DIPs. The WIDTH is the same for all five pages — a flyout that narrowed
        // per page made the same window jump as the user switched between 磁碟/GPU/網路; the
        // HEIGHT follows the current page (FitToContent). 420 wide leaves 380 DIP of content, which
        // is what a one-line 名稱 needs: "名稱：AMD Ryzen 7 7800X3D 8-Core Processor" measures
        // ~330 DIP at 12 pt (measured with WPF FormattedText, _measure.ps1). The old WPF window was
        // 360 wide; 560 remains the ceiling the device lists (磁碟/GPU) get without a second
        // scroller.
        private const int ClientWidthDip = 420;
        private const int ClientHeightDip = 560;

        // Gap between the overlay and this window, and the margin kept against the work area.
        private const int GapDip = 8;

        // Page entrance: a 180 ms fade plus an 8 DIP settle, both gated by FluentStyle.MotionOn
        // (gotcha §52) and both on the reference's own strong ease-out curve — the same entrance
        // the mini player plays when its card appears (13382-13436). Played once per ShowColumn,
        // never from the refresh path.
        private const int EntranceMs = 180;
        private const double EntranceOffsetDip = 8;

        private readonly SamplingController _sampling;
        private TaskbarWindow _owner;

        private DetailWindowHost _host;
        private IntPtr _hwnd;
        private WUXC.Grid _root;
        private WUXC.Button _pinButton;
        private WUXC.FontIcon _pinIcon;
        private WUXC.Button _closeButton;
        private WUXC.StackPanel _pageHost;
        private WUXC.Border _pinBand;

        // The single layer that sits ON the material (gotchas §64, §67). A top-level WinUI window
        // paints its Mica behind the XAML root, and the system's own content area then puts one
        // translucent layer on top of it (LayerOnMicaBaseAltFillColorDefault, α 0.702 light /
        // 0.451 dark). Without that layer the popup reads ~11 levels darker than Windows Settings,
        // because the material's own base is darker than the composited result. The layer is a real
        // child of the tree (row 2 only, so the pin band and the header keep the bare material) and
        // its brush comes from a {ThemeResource}, so it follows the tree's actual theme instead of
        // being a snapshot resolved outside the tree.
        private WUXC.Border _surfaceLayer;
        private bool _surfaceLayerPainted;
        private bool _surfaceLayerLight;

        // The page header stays fixed below the optional 32 DIP pinned caption band.
        private WUXC.StackPanel _headerHost;
        private DispatcherTimer _timer;
        private DetailKit.Page _page;

        private int _column = -1;
        private double _scale = 1.0;
        private bool _pinned;
        private bool _dismissed;
        private bool _closed;
        private bool _disposed;

        // Option A (2026-11-30): a closed popup is hidden and kept, not destroyed. App parks the
        // instance in its spare slot and hands it back to the next click, so the WinUI window, its
        // XAML shell and its composition plumbing are built once per process instead of once per
        // click — measured 2026-11-29/30, every destroyed window left ~8.4 MB committed, ~128
        // handles and ~11 threads behind (18 opens = +151 MB in a real 13 h session). While parked
        // the instance owns no page: the tree is emptied so only the shell stays warm.
        private bool _parked;

        // Popup-lifetime listener for the system colour/theme broadcast (task 2).
        private Windows.UI.ViewManagement.UISettings _uiSettings;

        // Section paging (§6 no-scroll + 2026-11-26 review 2.3): when even the compressed density is
        // taller than the work area, the page's blocks are grouped into pages that each fit and the
        // pager below them flips between the groups. Nothing is clipped and nothing is dropped.
        private const double SectionPagerHeightDip = 26;

        private readonly System.Collections.Generic.List<UIElement> _sections =
            new System.Collections.Generic.List<UIElement>();
        private readonly System.Collections.Generic.List<int> _sectionPageOf =
            new System.Collections.Generic.List<int>();
        private readonly System.Collections.Generic.List<Visibility> _sectionBaseVisible =
            new System.Collections.Generic.List<Visibility>();
        private WUXC.Border _sectionPager;
        private WUXC.TextBlock _sectionPagerText;
        private bool _sectionsPaged;
        private int _sectionPage;
        private int _sectionPageCount = 1;

        internal DetailWindowUi(TaskbarWindow owner, SamplingController sampling)
        {
            _owner = owner;
            _sampling = sampling;
            Bench.InstanceTracker.Created("DetailWindowUi");
        }

        /// <summary>Raised when the user toggles pin. App moves the window between its single
        /// popup slot and the pinned list on this.</summary>
        internal event Action<DetailWindowUi, bool> PinStateChanged;

        /// <summary>Raised after the window moved or was placed — App re-computes the floating
        /// keep-out band on this (the WPF shell used SizeChanged/LocationChanged).</summary>
        internal event Action BoundsChanged;

        /// <summary>Raised once the WinUI window is really gone (user close or
        /// <see cref="Close"/>); the instance is dead afterwards, never reused.</summary>
        internal event Action<DetailWindowUi> Closed;

        /// <summary>Raised after the window was hidden and kept (<see cref="Park"/>). The instance
        /// is still alive and App owns it in its spare slot; no WinUI object died.</summary>
        internal event Action<DetailWindowUi> Hidden;

        internal int Column => _column;

        internal bool IsPinned => _pinned;

        internal bool IsOpen => _host != null && _host.IsOpen && !_closed;

        /// <summary>The overlay this window is anchored to, or null once that overlay is gone.</summary>
        internal TaskbarWindow Anchor => _owner;

        internal IntPtr Hwnd => _hwnd;

        /// <summary>Opens (or re-targets) the page for <paramref name="column"/> and places the
        /// window next to the clicked overlay.</summary>
        internal void ShowColumn(int column)
        {
            if (_disposed)
            {
                return;
            }

            if (column < 0 || column > 4)
            {
                Logger.Warn("详情窗口收到无效栏位: " + column);
                return;
            }

            // The memory trace (§Task B) only counts a real open; a column switch re-targets the
            // window that is already up.
            bool wasOpen = IsOpen;
            bool reusingHost = _host != null;
            var openWatch = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                EnsureHost();
                _column = column;

                // A parked window brings its shell back, not its state: the system theme may have
                // flipped while it sat hidden (the shell is not rebuilt any more, so EnsureHost's
                // own re-read never runs again). Re-pick the tree theme before the page is built
                // so every brush resolves against the current palette (§67).
                if (_parked)
                {
                    _parked = false;
                    if (FluentStyle.RefreshThemeFromSystem())
                    {
                        Logger.Info("详情浮窗：系统主题已改变，复用窗口按当前主题重建页面（"
                            + (FluentStyle.IsLight ? "浅色" : "深色") + "）");
                    }

                    if (_root != null)
                    {
                        _root.RequestedTheme = FluentStyle.IsLight ? ElementTheme.Light : ElementTheme.Dark;
                        ApplySurfaceLayer(_host != null && _host.HasMaterial);
                    }
                }

                BuildPage();

                _scale = DetectScale();

                // §6: no scrolling at all, so a page that needs more than the work area is made
                // denser (spacing → chart heights → process rows) and measured again.
                DetailDensity.Reset();
                FitDensity();
                _contentHeightDip = MeasureContentHeight();
                ResizeClient();

                // Opening AND re-targeting are the same call: the flyout is re-anchored, so switching
                // between the five columns never needs a second surface on screen at once.
                PlaceNearOverlay();

                // The columns that need an on-demand sampler kick (temperature / Wi-Fi) ask for
                // it here, exactly where the WPF ShowColumn did.
                if (_column == 0 || _column == 2)
                {
                    _sampling.RequestCpuTemperature();
                }
                else if (_column == 4)
                {
                    _sampling.RequestWifiDetails();
                }

                StartTimer();
                Refresh();
                PlayEntrance();

                if (!wasOpen)
                {
                    // Measurement only (stage 5.1): the synchronous cost of the click that creates
                    // the window, the page, the material and the placement — the work that
                    // deferring Prewarm() would move into the first click instead of startup.
                    Logger.Info(string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        reusingHost
                            ? "详情浮窗复用构建 {0:F1}ms（页面+测量+放置+入场，窗口沿用）"
                            : "详情浮窗首次构建 {0:F1}ms（建窗+页面+测量+放置+入场）",
                        openWatch.Elapsed.TotalMilliseconds));
                    Logger.MemorySnapshot("详情浮窗打开");
                }
            }
            catch (Exception ex)
            {
                Logger.Error("打开详情窗口失败", ex);
                Dispose();
            }
        }

        /// <summary>Live update from the sampling tick (App pushes this). Cheap: the page only
        /// rewrites text and bar widths.</summary>
        internal void Refresh()
        {
            if (_disposed || _closed || _parked || _page == null)
            {
                return;
            }

            try
            {
                if (_column == 0 || _column == 2)
                {
                    _sampling.RequestCpuTemperature();
                }

                SystemSnapshot snapshot = _sampling.LatestSnapshot;
                if (snapshot != null)
                {
                    _page.Update(snapshot);

                    // First update after a page is built: what is on screen now is the truth, so the
                    // window gets one chance to grow to it (see GrowToFit).
                    if (!_fitChecked)
                    {
                        _fitChecked = true;
                        FitToContent();
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-ui-refresh", "详情窗口更新失败", ex);
            }
        }

        internal void Activate()
        {
            try
            {
                _host?.BringToFront();
            }
            catch (Exception ex)
            {
                Logger.Warn("激活详情窗口失败", ex);
            }
        }

        /// <summary>The app theme changed: rebuild the page so every brush is re-resolved, and
        /// flip the content's requested theme (Mica follows the element theme).</summary>
        internal void ApplyTheme()
        {
            if (_disposed || _closed || _parked || _host == null)
            {
                return;
            }

            try
            {
                if (_root != null)
                {
                    // The window's XAML theme must follow the SAME source as the Mica controller and
                    // the FluentStyle brushes. It used to read the WPF iNKORE ThemeManager, which only
                    // tracks the app-level switch: with a forced/overridden light theme the material
                    // went light while the tree stayed dark, i.e. white text on a near-white surface
                    // (2026-11-26 light-theme run: values were unreadable).
                    _root.RequestedTheme = FluentStyle.IsLight ? ElementTheme.Light : ElementTheme.Dark;

                    // The layer bakes its theme into its own XAML, and ActualThemeChanged can arrive
                    // before the new ActualTheme is readable — so re-pick the layer here as well; the
                    // idempotence guard makes the second call free.
                    ApplySurfaceLayer(_host != null && _host.HasMaterial);
                }

                BuildPage();
                Refresh();
            }
            catch (Exception ex)
            {
                Logger.Warn("详情窗口主题切换失败", ex);
            }
        }

        // Pinning adds the release's 32 DIP title band above the detail content. The window
        // moves up by the same physical amount so the content remains anchored where the user
        // opened it; unpinning returns to the pre-pin position even after the user dragged it.
        internal void SetPinned(bool pinned)
        {
            if (_disposed || _closed || _pinned == pinned)
            {
                return;
            }

            _pinned = pinned;
            if (_pinBand != null)
                _pinBand.Visibility = pinned ? Visibility.Visible : Visibility.Collapsed;
            UpdatePinVisual();

            // The band is part of the shell's measured height, so the window grows by 32 DIP when it
            // is pinned, and the host stops dismissing on click-outside while pinned. The anchor edge
            // is the page's top, so re-placing keeps that edge exactly where it was.
            _contentHeightDip = MeasureContentHeight();
            ResizeClient();
            _host?.SetPinned(pinned);
            PlaceNearOverlay();

            if (_owner != null)
            {
                if (pinned)
                    _owner.RequestDeselect(_column);
                else
                    _owner.RequestSelect(_column);
            }

            PinStateChanged?.Invoke(this, pinned);
        }

        private const double PinnedBandHeightDip = 32.0;

        /// <summary>The floating widget was dragged by (dx,dy) physical pixels; follow it and
        /// keep the window inside the monitor's work area.</summary>
        internal void FollowFloatingDrag(int dxPhysical, int dyPhysical)
        {
            if (_disposed || _closed || _host == null || (dxPhysical == 0 && dyPhysical == 0))
            {
                return;
            }

            // The host owns the window and places it from the overlay's rectangle, so a drag
            // re-anchors to the overlay's NEW rect instead of nudging the HWND by (dx,dy).
            try
            {
                PlaceNearOverlay();
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-ui-follow", "详情浮窗跟随拖动失败", ex);
            }
        }

        /// <summary>The anchored overlay went away (display change, overlay gone): the window
        /// loses its anchor but stays usable rather than vanishing under the user's hands —
        /// App closes it explicitly when the whole display set changes.</summary>
        internal void DetachAnchor(TaskbarWindow owner)
        {
            if (_owner == null || !ReferenceEquals(_owner, owner))
            {
                return;
            }

            _owner = null;
        }

        /// <summary>Whether the window can be parked for reuse instead of destroyed. A pinned
        /// window is user-placed and keeps its own life cycle, so it never parks.</summary>
        internal bool CanPark => !_disposed && !_pinned && _host != null;

        /// <summary>True once <see cref="Dispose"/> ran: the instance is dead and must not be
        /// handed out again (App checks this before reusing its spare).</summary>
        internal bool IsDead => _disposed;

        /// <summary>The next click may anchor the parked window to a different overlay (another
        /// display, another column), and <see cref="Park"/> drops the stale owner so a dead overlay
        /// is not kept alive by the spare.</summary>
        internal void Retarget(TaskbarWindow owner)
        {
            _owner = owner;
        }

        /// <summary>Option A: hides the window and keeps it warm for the next click instead of
        /// destroying it. The page tree is emptied (a fresh page is built on every show anyway),
        /// the timer stops and the material is released by the host's Hide(), so what stays is the
        /// shell: one borderless WinUI window, its root grid and its band. Never raises
        /// <see cref="Closed"/> — App moves the instance into its spare slot on return.</summary>
        internal void Park()
        {
            if (_disposed || _parked)
            {
                return;
            }

            if (Bench.BenchSwitches.NoPark)
            {
                // A/B arm: the pre-Option-A behaviour. Destroy instead of hiding so the same
                // binary can price the residue both ways (memory-no-park.flag next to the exe).
                Logger.Info("详情浮窗关闭：销毁（memory-no-park.flag）");
                Close();
                return;
            }

            if (!CanPark)
            {
                // Pinned or never shown: there is nothing worth keeping warm.
                Close();
                return;
            }

            try
            {
                StopTimer();
                _dismissed = false;
                _fitChecked = false;
                _parked = true;

                // The page belongs to one open, not to the shell: drop its rows so the brushes,
                // charts and text of the last open can go on the next GC while the window sits
                // hidden (the header/pager fields are rebuilt by BuildPage).
                _page = null;
                _contentHeightDip = 0;
                _sectionsPaged = false;
                _sectionPage = 0;
                _sectionPageCount = 1;
                _sections.Clear();
                _sectionPageOf.Clear();
                _sectionBaseVisible.Clear();
                _sectionPager = null;
                _sectionPagerText = null;
                _pinIcon = null;
                _pinButton = null;

                try { _pageHost?.Children.Clear(); }
                catch (Exception ex) { Logger.WarnOnce("detail-park-page", "隐藏详情浮窗前清空页面失败", ex); }
                try { _headerHost?.Children.Clear(); }
                catch (Exception ex) { Logger.WarnOnce("detail-park-header", "隐藏详情浮窗前清空页首失败", ex); }

                // Same reason as Close(): the dropped rows resolved these icons, and holding them
                // would keep every decoded exe icon alive for the whole parked lifetime.
                DetailProcessIconBridge.ClearWinUiIcons();

                _host?.Hide();
                _owner = null;

                Logger.Info("详情浮窗已隐藏保留（下一次点击复用同一个窗口）");
                Logger.MemorySnapshot("详情浮窗隐藏");

                try
                {
                    Hidden?.Invoke(this);
                }
                catch (Exception ex)
                {
                    Logger.Error("详情窗口隐藏回调失败", ex);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("隐藏详情窗口失败，改为销毁", ex);
                Dispose();
            }
        }

        /// <summary>Closes and DESTROYS the window. Only used when the instance cannot be parked
        /// (pinned, never shown, or App already holds another spare) and at shutdown. Before
        /// option A (2026-11-30) every close took this path: measured 2026-11-26, 30 open/close
        /// cycles grew the private working set by 78 MB, and a destroyed WinUI 3 window never
        /// gives all of its native objects back (microsoft-ui-xaml#9063, #11010).</summary>
        internal void Close()
        {
            if (_disposed)
            {
                return;
            }

            // The window's content still holds the page trees whose rows resolved these icons;
            // dropping the bridge's references before the window dies is what lets the decoded
            // surfaces go on the next GC instead of accumulating with every exe the user opened.
            DetailProcessIconBridge.ClearWinUiIcons();

            Dispose();

            Logger.MemorySnapshot("详情浮窗关闭");
        }

        /// <summary>Warm the WinUI stack (core + control styles) so the first click is not the
        /// first time WinUI starts. The five page trees used to be built here as well and no longer
        /// are: measured 2026-11-29 (docs/memory-measurement.md §14) they cost 4.8 MB of steady
        /// idle for 22.6 ms of first-open time, and MeasureTallestPageDip already builds all five
        /// off-tree on every open, so the work is paid exactly once either way. Never throws (the
        /// WPF shell's Prewarm contract).</summary>
        internal void Prewarm()
        {
            try
            {
                WinUi.EnsureStarted();
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-ui-prewarm", "详情窗口预热失败", ex);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopTimer();

            // Remember the root WEAKLY before MarkClosed drops the field: the end-of-run census asks
            // whether the tree really died (InstanceTracker is inert unless a debug flag is present).
            Bench.InstanceTracker.Track("RootGrid", _root);

            try
            {
                _host?.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Warn("销毁详情窗口失败", ex);
            }
            finally
            {
                MarkClosed();
                Bench.InstanceTracker.Released("DetailWindowUi");
                Bench.InstanceTracker.Track("DetailWindowUi", this);
            }
        }

        // ---------- window construction ----------

        /// <summary>Client height for the page on screen — the old <c>SizeToContent="Height"</c>.</summary>
        private double _contentHeightDip;

        /// <summary>Whether the freshly built page has been re-measured against real data.</summary>
        private bool _fitChecked;

        /// <summary>
        /// Builds the popup's surface: a real borderless WinUI 3 window carrying a
        /// MicaBackdrop, with the XAML root
        /// left transparent and one translucent content layer inside the tree over it, so the material
        /// is what the user sees. Mica is the platform's material
        /// for a top-level window; the taskbar menu's acrylic is a different surface and is not
        /// imitated here. Where the system paints no material the same surface falls back to an
        /// opaque Fluent colour (never a screenshot blur, never a hand-tuned alpha).
        /// </summary>
        private void EnsureHost()
        {
            if (_host != null)
            {
                return;
            }

            // Must run before the first WinUI object on this thread, or construction dies with
            // RPC_E_WRONG_THREAD (the settings window does the same on its first line).
            WinUi.EnsureStarted();

            // Every click builds this window from scratch, so it must not inherit the theme the
            // process read at startup: re-read the system theme before the shell is built (§67).
            if (FluentStyle.RefreshThemeFromSystem())
            {
                Logger.Info("详情浮窗：系统主题已改变，按当前主题建窗（" + (FluentStyle.IsLight ? "浅色" : "深色") + "）");
            }

            _root = BuildShell();

            _host = new DetailWindowHost();
            _host.EnsureCreated(_root);
            _hwnd = _host.Hwnd;

            // Setting SystemBackdrop only *schedules* the material; OnTargetConnected runs later on
            // the compositor thread and may never run at all. So this is the starting guess and the
            // host's MaterialChanged is the verdict (2026-11-26 review 3.1). The verdict swaps the
            // content layer's brush; the root itself stays transparent (§64).
            if (_root != null)
            {
                _root.ActualThemeChanged += OnRootActualThemeChanged;
                ApplySurfaceLayer(_host.HasMaterial);
            }

            _host.MaterialChanged += OnMaterialChanged;

            // Click-outside: the host's own input poll — a window's Activated/Deactivated pair
            // cannot be trusted here (an elevated process never owns the foreground, so the popup
            // would dismiss itself right after opening, exactly as the menu once did).
            _host.Dismissed += OnSurfaceDismissed;
            _host.Closed += MarkClosed;

            // Live theme switch while the window is on screen: the popup subscribes, the taskbar
            // overlay does not, so the overlay's colours never change under this change.
            FluentStyle.ThemeChanged += OnFluentThemeChanged;
            SubscribeColorValues();

            _closed = false;
        }

        /// <summary>
        /// The window's whole surface: the page in a fixed row and nothing else — there is no scroll
        /// surface at all (§6), so the page must fit, and a page that cannot fit is presented
        /// section by section (see <see cref="LayoutSections"/>). The
        /// header row belongs to the PAGE, not the shell, because the old views each declared it
        /// themselves (CpuDetailView.xaml 19-30 and its four siblings: 24 px icon + 22 pt title +
        /// pin slot + the big live figure). The shell owns the pin button and the pinned-only
        /// caption close button; BuildPage parks the pin beside each page title.
        ///
        /// <para>No outline is painted here: the root is a transparent grid, DWM's frame is
        /// removed in <see cref="EnsureWindow"/>, and nothing wraps the window in a stroked
        /// <see cref="WUXC.Border"/> (a card stroke on the root edge reads as a white frame on
        /// the dark theme, which is exactly what the old window avoided with WindowStyle=None +
        /// a transparent root).</para>
        /// </summary>
        private WUXC.Grid BuildShell()
        {
            // Same source as the Mica controller and every FluentStyle brush, so the tree's default
            // text colour can never disagree with the surface it is painted on (see OnThemeChanged).
            bool dark = !FluentStyle.IsLight;

            var root = new WUXC.Grid
            {
                // Explicitly transparent, not null (§64): the window's own page brush must never show
                // through, and the translucent layer inserted below is the only thing over the
                // material — the same two steps the system's own windows use.
                Background = new WUXM.SolidColorBrush(Colors.Transparent),
                RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light,
            };
            // Row 0 = pinned-only title band, row 1 = page header, row 2 = the page body. Nothing
            // here scrolls: the body is measured, and paged by section when it cannot fit.
            // The band is a Fluent surface, but the actual title / page header stays in the same
            // place relative to the taskbar because SetPinned offsets the whole HWND by 32 DIP.
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // The material's content layer goes in FIRST, so the pin band, the header and the page all
            // paint above it and rows 0-1 keep the bare material — exactly how a native window paints
            // its content area and leaves its title area to the material (§64). The initial brush is
            // the opaque fallback: until the host reports a verdict nothing else is behind the root,
            // and a translucent layer over an unattached controller is pure black (§57).
            _surfaceLayer = CreateSurfaceLayerElement(!dark, painted: false);
            if (_surfaceLayer != null)
            {
                WUXC.Grid.SetRow(_surfaceLayer, 2);
                root.Children.Add(_surfaceLayer);
                _surfaceLayerPainted = false;
                _surfaceLayerLight = !dark;
            }

            _pinBand = new WUXC.Border
            {
                Height = PinnedBandHeightDip,
                Visibility = Visibility.Collapsed,
                Background = FluentStyle.CardFill(),
                BorderBrush = FluentStyle.CardStroke(),
                BorderThickness = new Thickness(0, 0, 0, 1),
                CornerRadius = new CornerRadius(8, 8, 0, 0),
            };
            WUXC.Grid.SetRow(_pinBand, 0);
            root.Children.Add(_pinBand);

            _headerHost = new WUXC.StackPanel
            {
                Padding = new Thickness(PageInsetLeft, PageInsetTop, PageInsetRight, 0),
            };
            WUXC.Grid.SetRow(_headerHost, 1);
            root.Children.Add(_headerHost);

            // The pin button is parked in the page header; the close button lives in the optional
            // pinned title band. The pin button is rebuilt with every page (CreatePinButton): a
            // button that has already been parented once cannot be moved to the next page's header
            // — UIElementCollection.Add throws COMException 0x800F1000 ("並未偵測出安裝元件") even
            // after it is detached, so its identity must not outlive the page it was shown in
            // (2026-11-26, five-page walk).
            _closeButton = MakeHeaderButton(FluentStyle.Icon("\uE711"));
            _closeButton.Click += (s, e) => Close();
            _closeButton.Visibility = Visibility.Collapsed;

            var bandContent = new WUXC.Grid();
            var bandTitle = new WUXC.TextBlock
            {
                Text = "FluentMonitor",
                FontSize = 12,
                Foreground = DetailKit.SecondaryText(),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
            };
            bandContent.Children.Add(bandTitle);
            _closeButton.HorizontalAlignment = HorizontalAlignment.Right;
            _closeButton.VerticalAlignment = VerticalAlignment.Center;
            bandContent.Children.Add(_closeButton);
            _pinBand.Child = bandContent;

            // Page inset: the old content Border used Padding="20,16,20,4". The header now rides
            // inside the page, so the top inset becomes the header's own 14 px; the small bottom
            // inset is breathing room, NOT space reserved for a scroll end (there is no scroller).
            _pageHost = new WUXC.StackPanel
            {
                Padding = new Thickness(PageInsetLeft, 0, PageInsetRight, PageInsetBottom),
            };
            // No scroll surface at all (§6): neither a visible scrollbar nor a hidden-but-scrollable
            // region. The window is measured to the page and the body simply fills row 2; a page that
            // would outgrow the work area is made denser by FitDensity before the window is sized.
            _pageHost.VerticalAlignment = VerticalAlignment.Top;
            WUXC.Grid.SetRow(_pageHost, 2);
            root.Children.Add(_pageHost);

            UpdatePinVisual();
            return root;
        }

        /// <summary>
        /// Picks the content layer for the current material verdict and theme. The element is rebuilt
        /// (never re-parented: a UIElement that left one parent cannot join another, §66) only when
        /// the verdict or the theme actually changed, so a plain <see cref="Refresh"/> never churns the
        /// material's own repaint.
        /// </summary>
        private void ApplySurfaceLayer(bool painted)
        {
            if (_root == null)
            {
                return;
            }

            bool light = _root.RequestedTheme == ElementTheme.Light
                || (_root.RequestedTheme == ElementTheme.Default && FluentStyle.IsLight);
            if (_surfaceLayer != null && _surfaceLayerPainted == painted && _surfaceLayerLight == light)
            {
                return;
            }

            WUXC.Border layer = CreateSurfaceLayerElement(light, painted);
            if (layer == null)
            {
                // The theme resource could not be resolved at all. The last resort is the same opaque
                // window colour the settings window uses — only when there is no layer yet, so a failed
                // swap never strips a working surface off the material.
                if (_surfaceLayer == null)
                {
                    _root.Background = FluentStyle.WindowBackground();
                }

                return;
            }

            WUXC.Grid.SetRow(layer, 2);
            int index = 0;
            if (_surfaceLayer != null)
            {
                int existing = _root.Children.IndexOf(_surfaceLayer);
                if (existing >= 0)
                {
                    index = existing;
                    _root.Children.RemoveAt(existing);
                }
            }

            // Index 0 is what keeps the layer under the pin band, the header and the page.
            _root.Children.Insert(index, layer);
            _surfaceLayer = layer;
            _surfaceLayerPainted = painted;
            _surfaceLayerLight = light;
        }

        /// <summary>
        /// One layer for the material's content area, resolved by the theme resources rather than by
        /// copied numbers: <c>LayerOnMicaBaseAltFillColorDefault</c> over a live material,
        /// <c>SolidBackgroundFillColorBase</c> when there is none (transparency off, Windows 10, no
        /// controller). Both live in the tree-internal dictionary, so a theme switch is handled by
        /// XAML and not by this class. Null when neither resolves — the caller keeps what it has.
        /// </summary>
        private static WUXC.Border CreateSurfaceLayerElement(bool light, bool painted)
        {
            string brush = painted
                ? "LayerOnMicaBaseAltFillColorDefaultBrush"
                : "SolidBackgroundFillColorBaseBrush";
            try
            {
                string xaml =
                    "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'"
                    + " RequestedTheme='" + (light ? "Light" : "Dark") + "'"
                    + " Background='{ThemeResource " + brush + "}' />";
                if (Microsoft.UI.Xaml.Markup.XamlReader.Load(xaml) is WUXC.Border border)
                {
                    return border;
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-surface-layer", "读取详情浮窗的材质层画刷失败", ex);
            }

            return null;
        }

        /// <summary>The tree's actual theme changed (settings window, system switch): the layer bakes
        /// its theme into its own XAML, so it is replaced rather than repainted.</summary>
        private void OnRootActualThemeChanged(FrameworkElement sender, object args)
        {
            ApplySurfaceLayer(_host != null && _host.HasMaterial);
        }

        /// <summary>The process-wide palette changed while this window is on screen: re-theme the
        /// tree and the DWM frame. The material follows on its own, because MicaSurface reads the
        /// root's ActualTheme and OnRootActualThemeChanged replaces the layer.</summary>
        private void OnFluentThemeChanged()
        {
            if (_disposed || _closed)
            {
                return;
            }

            ApplyTheme();
            _host?.ApplyThemeToFrame(FluentStyle.IsLight);
        }

        /// <summary>Listens for the system's colour/theme broadcast for the popup's lifetime only.
        /// The event arrives on a worker thread, so the refresh is queued onto the XAML thread, where
        /// <see cref="FluentStyle.RefreshThemeFromSystem"/> raises <c>ThemeChanged</c> if anything
        /// actually changed (accent-only changes resolve to no change and repaint nothing).</summary>
        private void SubscribeColorValues()
        {
            if (_uiSettings != null)
            {
                return;
            }

            try
            {
                _uiSettings = new Windows.UI.ViewManagement.UISettings();
                _uiSettings.ColorValuesChanged += OnColorValuesChanged;
            }
            catch (Exception ex)
            {
                _uiSettings = null;
                Logger.WarnOnce("detail-theme-watch", "详情浮窗订阅系统色彩变更失败", ex);
            }
        }

        private void UnsubscribeColorValues()
        {
            var settings = _uiSettings;
            _uiSettings = null;
            if (settings == null)
            {
                return;
            }

            try
            {
                settings.ColorValuesChanged -= OnColorValuesChanged;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-theme-watch-off", "详情浮窗退订系统色彩变更失败", ex);
            }
        }

        private void OnColorValuesChanged(Windows.UI.ViewManagement.UISettings sender, object args)
        {
            var root = _root;
            if (root == null)
            {
                return;
            }

            Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()?.TryEnqueue(() =>
            {
                if (_disposed || _closed)
                {
                    return;
                }

                try
                {
                    FluentStyle.RefreshThemeFromSystem();
                }
                catch (Exception ex)
                {
                    Logger.WarnOnce("detail-theme-refresh", "详情浮窗跟随系统主题失败", ex);
                }
            });
        }

        /// <summary>
        /// A square icon button for the header row. Metrics: 32 px square with a 14 pt glyph
        /// (FluentStyle.IconButtonSize / IconSize, the reference's mini-player button metrics at
        /// 12897-12916), and the shared subtle button style so hover/press run the same transition
        /// every other surface uses (6203-6254) instead of a hand-rolled background.
        /// </summary>
        private static WUXC.Button MakeHeaderButton(WUXC.FontIcon icon)
        {
            var button = new WUXC.Button
            {
                Content = icon,
                Width = FluentStyle.IconButtonSize,
                Height = FluentStyle.IconButtonSize,
                Padding = new Thickness(0),
            };

            FluentStyle.StyleButton(button, ButtonLook.Subtle);
            return button;
        }

        /// <summary>
        /// A fresh pin button for the page about to be shown. It is NOT reusable across pages: once
        /// a header button has been in a page's header slot, adding that same instance to the next
        /// page's slot fails with COMException 0x800F1000, so each page gets its own.
        /// </summary>
        private WUXC.Button CreatePinButton()
        {
            _pinIcon = FluentStyle.Icon(_pinned ? "\uE77A" : "\uE718");
            WUXC.Button button = MakeHeaderButton(_pinIcon);
            button.Click += (s, e) => SetPinned(!_pinned);
            return button;
        }

        private void UpdatePinVisual()
        {
            if (_pinIcon == null)
            {
                return;
            }

            _pinIcon.Glyph = _pinned ? "\uE77A" : "\uE718";
            WUXC.ToolTipService.SetToolTip(
                _pinButton, Loc.T(_pinned ? "detail.window.unpin.tooltip" : "detail.window.pin.tooltip"));

            if (_closeButton != null)
            {
                // While pinned the ✕ is the only way out (click-outside no longer closes it).
                _closeButton.Visibility = _pinned ? Visibility.Visible : Visibility.Collapsed;
                WUXC.ToolTipService.SetToolTip(_closeButton, Loc.T("detail.window.close.tooltip"));
            }
        }

        /// <summary>
        /// The five page trees, by column. <see cref="BuildPage"/> uses the one it shows;
        /// <see cref="MeasureTallestPageDip"/> builds all of them off-tree to size the window, which
        /// is the same work every open pays for, warm-up or not.
        /// </summary>
        private static DetailKit.Page BuildPageFor(int column)
        {
            return column switch
            {
                0 => DetailPages.Cpu(),
                1 => DetailPages.Ram(),
                2 => DetailPages2.Disk(),
                3 => DetailPages2.Gpu(),
                _ => DetailPages2.Net(),
            };
        }

        /// <summary>
        /// Frees an element from whatever parent it has. Adding an element that is still parented
        /// throws 0x800F1000 out of UIElementCollection.Add, and WinUI has no single "Parent = null":
        /// each container shape frees its child differently.
        /// </summary>
        private static void DetachFromParent(FrameworkElement element)
        {
            if (element == null)
            {
                return;
            }

            switch (element.Parent)
            {
                case WUXC.Panel panel:
                    panel.Children.Remove(element);
                    break;
                case WUXC.Border border:
                    if (ReferenceEquals(border.Child, element))
                    {
                        border.Child = null;
                    }

                    break;
                case WUXC.ContentControl content:
                    if (ReferenceEquals(content.Content, element))
                    {
                        content.Content = null;
                    }

                    break;
            }
        }

        private void BuildPage()
        {
            if (_pageHost == null)
            {
                return;
            }

            // Bench isolation only (gdi-bare): the shell and window without any page content.
            if (Bench.BenchSwitches.SuppressPages)
            {
                _pageHost.Children.Clear();
                _headerHost?.Children.Clear();
                return;
            }

            DetailKit.Page page = BuildPageFor(_column);
            _fitChecked = false;

            _page = page;
            _pageHost.Children.Clear();
            _headerHost?.Children.Clear();
            if (page != null)
            {
                _pageHost.Children.Add(page.Root);

                // Park the window buttons in the page's own header row, which sits where the old
                // shell's TitleBarBand + view header used to be: pin next to the title (the old
                // PinSlotHost), ✕ on the far right (the old title-bar ✕). UpdatePinVisual runs
                // after the move so the pins' visibility and tooltips track the current state.
                if (page.Header != null && _headerHost != null)
                {
                    // Lift the header out of the page and into the shell's fixed row. The old window
                    // was SizeToContent=Height with no scroller, so its view header never moved; leaving
                    // it inside the scrolling page made the title and the pinned window's only ✕ scroll
                    // out of reach.
                    // Detach it from whatever the page used as its host. Adding an element that is
                    // still parented throws 0x800F1000 out of UIElementCollection.Add, so the parent
                    // is cleared for every container shape and the add only happens once it is free.
                    // A failed hoist must never cost the user the window: it degrades to the header
                    // staying inside the scrolling page, which is where it was before.
                    try
                    {
                        DetachFromParent(page.Header.Root);

                        if (page.Header.Root.Parent == null)
                        {
                            _headerHost.Children.Add(page.Header.Root);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.WarnOnce("detail-header-host", "详情页首上移失败，保留在滚动页内", ex);
                    }

                    page.Header.Slot.Children.Clear();
                    page.Header.CloseSlot.Children.Clear();
                    _pinButton = CreatePinButton();
                    page.Header.Slot.Children.Add(_pinButton);

                    // The close button belongs to the pinned title band, not the page header.
                    // Keep its slot empty while unpinned so the header geometry does not change.
                }
            }

            UpdatePinVisual();

            // The page title used to become the window title; a flyout has none, so the pin button's
            // tooltip is what names the surface now (UpdatePinVisual above).
            Logger.Debug("详情浮窗页：" + (page?.Title ?? Loc.T("detail.window.title")));
        }

        /// <summary>
        /// The single entrance: 180 ms fade from 0 plus an 8 DIP settle upward, both on
        /// FluentStyle.StrongEaseOut (the reference's strong ease-out, 13382-13436) and both
        /// skipped when the system's animation switch is off — FluentStyle.MotionOn reads it now,
        /// never caches it (gotcha §52). The transform is owned here (nothing else writes the page
        /// host's RenderTransform), and the final state is the base value so a cancelled
        /// storyboard leaves the page fully visible.
        /// </summary>
        private void PlayEntrance()
        {
            if (_pageHost == null)
            {
                return;
            }

            var translate = _pageHost.RenderTransform as WUXM.TranslateTransform;
            if (translate == null)
            {
                translate = new WUXM.TranslateTransform();
                _pageHost.RenderTransform = translate;
            }

            if (!FluentStyle.MotionOn)
            {
                translate.Y = 0;
                _pageHost.Opacity = 1;
                return;
            }

            translate.Y = EntranceOffsetDip;
            _pageHost.Opacity = 1;
            FluentStyle.FadeIn(_pageHost, EntranceMs, 0);
            FluentStyle.AnimateTo(translate, "Y", 0, EntranceMs, EntranceOffsetDip, FluentStyle.StrongEaseOut());
        }

        // ---------- frame / material ----------

        /// <summary>
        /// 讓 DWM 收掉 1 px 的窗外白線並把視窗四角切成圓角
        /// (<c>DWMWA_BORDER_COLOR=34</c> / <c>DWMWA_WINDOW_CORNER_PREFERENCE=33</c>)，接著把兩個
        /// 屬性讀回來寫進 log。視窗顯示前呼叫一次、第一次 activation 再呼叫一次 —— 屬性只有在
        /// HWND 存在之後才會被 DWM 接受，讀回值就是「哪一次生效」的證據。
        /// </summary>
        // This is a real WinUI window now, so the 1 px outline is DWM's own frame highlight. The
        // method reports what is left (DwmGetWindowAttribute(34) is refused on this build, so the log
        // is the only evidence) and never touches DWMWA_NCRENDERING_POLICY — the material is painted
        // on that non-client band.
        private void ApplyWindowFrame(string when)
        {
            if (_hwnd == IntPtr.Zero)
            {
                Logger.WarnOnce("detail-frame-hwnd", "详情浮窗岛取不到 HWND，边框属性未套用");
                return;
            }

            try
            {
                bool removed = DwmMaterial.RemoveWindowBorder(_hwnd);
                Logger.Info("详情浮窗去边框(" + when + ") result="
                            + (removed ? "removed" : "rejected") + "; " + DwmMaterial.ReadFrame(_hwnd));
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-frame-apply", "详情浮窗套用去边框失败(" + when + ")", ex);
            }
        }

        // ---------- content height (the old window's SizeToContent="Height") ----------

        // No SizeToContent and no scroller: the height is measured from the built page (頁首 + the
        // release's 12 px gap + the body, plus the shell's insets). A page taller than the work area
        // is NOT clamped — it is paged by section (LayoutSections), so nothing is cut off.
        private const double ClientMinHeightDip = 240;

        private const double PageInsetLeft = 20;

        private const double PageInsetRight = 20;

        /// <summary>Top inset above the page header. The release used 16, but the header now lives
        /// in its own fixed row and the window has no caption band, so 16 read as empty space at the
        /// top (the report was "詳情浮窗的頂部太空").</summary>
        private const double PageInsetTop = 10;

        private const double PageInsetBottom = 4;

        /// <summary>The release's SimpleStackPanel Spacing, i.e. the gap between 頁首 and the body.</summary>
        private const double PageGapDip = 12;

        /// <summary>Breathing room so a row that appears with real data never clips.</summary>
        private const double HeightSlackDip = 8;

        /// <summary>The height the current page asks for, with no clamping (see FitDensity).</summary>
        private double MeasureWantedHeight()
        {
            double width = ClientWidthDip - PageInsetLeft - PageInsetRight;
            double body = _page?.Root != null ? MeasureHeightDip(_page.Root, width) : 0.0;
            if (body <= 0)
            {
                // Measurement failed entirely; fall back to the fixed height rather than a sliver.
                return ClientHeightDip;
            }

            double header = _page.Header != null
                ? MeasureHeightDip(_page.Header.Root, width) + DetailKit.HeaderMargin.Bottom
                : 0.0;
            return PageInsetTop + header + body + PageInsetBottom + HeightSlackDip;
        }

        /// <summary>
        /// §6: the popup has no scrollbar, so the page may never simply be cut off at the work area.
        /// Measure the page, and while it does not fit, step the density down (normal → tight →
        /// compressed) and rebuild it. Rebuilding is a page-level operation that only happens while
        /// opening, never on a sample tick.
        /// </summary>
        private bool FitDensity()
        {
            try
            {
                // One measurement per tier, INCLUDING the last one: the old "step < 2" loop escalated
                // to compressed and then left the loop without ever measuring it, so the window was
                // sized from a tier that had never been measured (2026-11-26 review 2.1).
                for (int step = 0; step <= (int)DetailDensity.Level.Compressed; step++)
                {
                    double limit = MaxContentHeightDip();
                    double wanted = MeasureWantedHeight();
                    Logger.Info(string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "详情窗口密度：页 {0} 第 {1} 次量测，密度 {2} 需要 {3:F1} DIP，上限 {4:F1} DIP",
                        _column, step + 1, DetailDensity.Name, wanted, limit));

                    if (wanted <= limit)
                    {
                        Logger.Info(string.Format(
                            System.Globalization.CultureInfo.InvariantCulture,
                            "详情窗口密度：{0} 适配（页 {1} 需要 {2:F1} DIP，上限 {3:F1} DIP）",
                            DetailDensity.Name, _column, wanted, limit));
                        return true;
                    }

                    if (!DetailDensity.Escalate())
                    {
                        Logger.Warn(string.Format(
                            System.Globalization.CultureInfo.InvariantCulture,
                            "详情窗口密度：已到 {0}（最后一档），页 {1} 仍需要 {2:F1} DIP，上限 {3:F1} DIP，改由分节呈现处理",
                            DetailDensity.Name, _column, wanted, limit));
                        return false;
                    }

                    Logger.Info(string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "详情窗口密度：页 {0} 超高（需要 {1:F1} DIP，上限 {2:F1} DIP），降到 {3} 后重建",
                        _column, wanted, limit, DetailDensity.Name));
                    BuildPage();
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-density", "详情窗口密度调整失败", ex);
            }

            return false;
        }

        /// <summary>
        /// The client height for the page on screen. Fixed width, per-page height: each page gets
        /// exactly the room its own content needs (the report was "浮窗的闊度應該一樣但高度可以不
        /// 一樣，不然會有一些奇怪的空位"). The result is exact when the page fits the work area;
        /// when it does not, the page is paged by section and the window takes the work area — never
        /// a clamped page (2026-11-26 review 2.2: the old Math.Min(wanted, limit) silently cut the
        /// bottom of the page while the window still looked "sized to the work area").
        /// </summary>
        private double MeasureContentHeight()
        {
            double limit = MaxContentHeightDip();
            double wanted = MeasureWantedHeight();
            if (wanted <= limit)
            {
                if (_sectionsPaged)
                {
                    RestoreSections();
                }

                double height = Math.Max(ClientMinHeightDip, wanted);
                Logger.Info(string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "详情窗口高度：页 {0} 需要 {1:F1} DIP，上限 {2:F1} DIP，完整显示", _column, wanted, limit));
                return height;
            }

            if (LayoutSections(limit))
            {
                Logger.Warn(string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "详情窗口高度：页 {0} 在 {1} 密度下仍需要 {2:F1} DIP，上限 {3:F1} DIP：改为分节呈现（共 {4} 节，当前第 {5} 节），窗高取上限",
                    _column, DetailDensity.Name, wanted, limit, _sectionPageCount, _sectionPage + 1));
                return Math.Max(ClientMinHeightDip, limit);
            }

            Logger.Warn(string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "详情窗口高度：页 {0} 需要 {1:F1} DIP，超过上限 {2:F1} DIP，且页面根不是 StackPanel，无法分节，窗高取上限",
                _column, wanted, limit));
            return Math.Max(ClientMinHeightDip, limit);
        }

        // ---------- section paging: the no-scroll answer for a short screen ----------

        /// <summary>
        /// Splits the page's blocks into as many groups as the work area needs and shows one group
        /// with a pager naming the position. This is the zero-scroll answer for a screen that is
        /// genuinely too short (2026-11-26 review 2.3): every block stays reachable — nothing is
        /// dropped and nothing is cut — and the window keeps a sane height. Returns false when the
        /// page root is not a StackPanel of blocks, so the caller logs the cut instead of pretending.
        /// </summary>
        private bool LayoutSections(double limit)
        {
            _sections.Clear();
            _sectionPageOf.Clear();
            _sectionBaseVisible.Clear();
            _sectionPageCount = 1;
            _sectionsPaged = false;

            if (!(_page?.Root is WUXC.StackPanel stack) || _pageHost == null)
            {
                return false;
            }

            try
            {
                EnsureSectionPager();

                double width = ClientWidthDip - PageInsetLeft - PageInsetRight;
                double header = _page.Header != null
                    ? MeasureHeightDip(_page.Header.Root, width) + DetailKit.HeaderMargin.Bottom
                    : 0.0;
                double spacing = DetailDensity.Spacing(PageGapDip);
                double budget = limit - PageInsetTop - header - PageInsetBottom
                                - HeightSlackDip - SectionPagerHeightDip - spacing;
                if (budget < 120)
                {
                    // A work area this small cannot hold much: give the content a usable slice rather
                    // than one row per page.
                    budget = Math.Max(120, limit * 0.6);
                }

                int pageIndex = 0;
                double used = 0;
                bool any = false;
                for (int i = 0; i < stack.Children.Count; i++)
                {
                    UIElement child = stack.Children[i];
                    if (ReferenceEquals(child, _sectionPager))
                    {
                        continue;
                    }

                    double h = child.Visibility == Visibility.Collapsed ? 0.0 : MeasureHeightDip(child, width);
                    double add = any ? spacing + h : h;
                    if (any && used + add > budget)
                    {
                        pageIndex++;
                        used = h;
                    }
                    else
                    {
                        used += add;
                    }

                    _sections.Add(child);
                    _sectionPageOf.Add(pageIndex);
                    _sectionBaseVisible.Add(child.Visibility);
                    any = true;
                }

                if (_sections.Count == 0)
                {
                    return false;
                }

                _sectionPageCount = pageIndex + 1;
                _sectionPage = 0;
                _sectionsPaged = true;
                ApplySectionPage(0);
                Logger.Info(string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "详情窗口分节：页 {0} 的 {1} 个区块排成 {2} 节（每节上限 {3:F1} DIP）",
                    _column, _sections.Count, _sectionPageCount, budget));
                return true;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-sections", "详情页分节排版失败", ex);
                _sectionsPaged = false;
                return false;
            }
        }

        private void EnsureSectionPager()
        {
            if (_sectionPager == null)
            {
                _sectionPagerText = new WUXC.TextBlock
                {
                    FontSize = DetailKit.StatsFontSize,
                    Foreground = DetailKit.SecondaryText(),
                    VerticalAlignment = VerticalAlignment.Center,
                };

                WUXC.Button prev = SectionPagerButton("\uE76B", Loc.T("detail.sections.prev"));
                WUXC.Button next = SectionPagerButton("\uE76C", Loc.T("detail.sections.next"));
                prev.Click += (s, e) => FlipSection(-1);
                next.Click += (s, e) => FlipSection(1);

                var buttons = new WUXC.StackPanel
                {
                    Orientation = WUXC.Orientation.Horizontal,
                    Spacing = 2,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                buttons.Children.Add(prev);
                buttons.Children.Add(next);

                var grid = new WUXC.Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.Children.Add(_sectionPagerText);
                WUXC.Grid.SetColumn(buttons, 1);
                grid.Children.Add(buttons);

                _sectionPager = new WUXC.Border
                {
                    Height = SectionPagerHeightDip,
                    Background = FluentStyle.Solid(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Child = grid,
                };
            }

            if (_page?.Root is WUXC.StackPanel host && !host.Children.Contains(_sectionPager))
            {
                host.Children.Add(_sectionPager);
            }
        }

        private static WUXC.Button SectionPagerButton(string glyph, string tooltip)
        {
            var button = new WUXC.Button
            {
                Content = FluentStyle.Icon(glyph, 12),
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
            };
            FluentStyle.StyleButton(button, ButtonLook.Subtle);
            WUXC.ToolTipService.SetToolTip(button, tooltip);
            return button;
        }

        private void FlipSection(int delta)
        {
            if (!_sectionsPaged)
            {
                return;
            }

            int page = _sectionPage + delta;
            if (page < 0 || page >= _sectionPageCount || page == _sectionPage)
            {
                return;
            }

            ApplySectionPage(page);
            Logger.Info(string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "详情窗口分节：页 {0} 切到第 {1}/{2} 节", _column, page + 1, _sectionPageCount));
        }

        private void ApplySectionPage(int page)
        {
            _sectionPage = page;
            for (int i = 0; i < _sections.Count; i++)
            {
                bool show = _sectionPageOf[i] == page && _sectionBaseVisible[i] == Visibility.Visible;
                _sections[i].Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            }

            if (_sectionPager != null)
            {
                _sectionPager.Visibility = Visibility.Visible;
                if (_sectionPagerText != null)
                {
                    _sectionPagerText.Text = Loc.F("detail.sections.pager", page + 1, _sectionPageCount);
                }
            }
        }

        /// <summary>Puts every tracked block back to the visibility its page chose, so a page that
        /// once needed paging is whole again as soon as it fits.</summary>
        private void RestoreSections()
        {
            for (int i = 0; i < _sections.Count; i++)
            {
                _sections[i].Visibility = _sectionBaseVisible[i];
            }

            if (_sectionPager != null)
            {
                _sectionPager.Visibility = Visibility.Collapsed;
            }

            _sectionsPaged = false;
            _sectionPage = 0;
            _sectionPageCount = 1;
        }

        /// <summary>The host's material verdict, not the guess made when SystemBackdrop was set:
        /// swap the content layer so the translucent one sits over the material when the controller
        /// really attached, and the opaque system surface shows when it did not (2026-11-26
        /// review 3.1).</summary>
        private void OnMaterialChanged(bool painted)
        {
            if (_disposed || _closed || _root == null)
            {
                return;
            }

            try
            {
                ApplySurfaceLayer(painted);
                Logger.Info(painted
                    ? "详情浮窗根背景：材质已就绪（Mica 控制器附着成功）→ 树内 LayerOnMicaBaseAlt 层覆盖，材质可见"
                    : "详情浮窗根背景：材质不可用（控制器未附着或已断开）→ 树内 SolidBackgroundFillColorBase 不透明表面");
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-root-material", "详情浮窗根背景切换失败", ex);
            }
        }

        /// <summary>
        /// Real data unhides rows a measured tree had collapsed (公網 IPv6, 標準 / 頻段), so the first
        /// update of a freshly built page re-measures what is actually on screen and resizes to it —
        /// both ways. Height is per page; only the width is pinned.
        /// </summary>
        private void FitToContent()
        {
            if (_page?.Root == null || _host == null)
            {
                return;
            }

            try
            {
                double width = ClientWidthDip - PageInsetLeft - PageInsetRight;
                double body = MeasureHeightDip(_page.Root, width);
                if (body <= 0)
                {
                    return;
                }

                double header = _page.Header != null
                    ? MeasureHeightDip(_page.Header.Root, width) + DetailKit.HeaderMargin.Bottom
                    : 0;
                double limit = MaxContentHeightDip();
                double natural = PageInsetTop + header + body + PageInsetBottom + HeightSlackDip;
                if (natural > limit && DetailDensity.Escalate())
                {
                    // Real data pushed the page past the work area: make it denser and rebuild once
                    // (the next Refresh re-measures), instead of clamping the content away.
                    Logger.Info(string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "详情窗口密度：页 {0} 数据后超高（需要 {1:F1} DIP，上限 {2:F1} DIP），降到 {3} 后重建",
                        _column, natural, limit, DetailDensity.Name));
                    BuildPage();
                    Refresh();
                    return;
                }

                // At the last tier (or already at it) the height comes from the measurement that owns
                // the paging decision, never from a clamp — see MeasureContentHeight.
                double wanted = natural <= limit
                    ? Math.Max(ClientMinHeightDip, natural)
                    : MeasureContentHeight();
                if (Math.Abs(wanted - _contentHeightDip) > 1.0)
                {
                    Logger.Info(string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "详情窗口高度：页 {0} 实测需要 {1:F1} DIP，{2:F1} → {3:F1}",
                        _column, wanted, _contentHeightDip, wanted));
                    _contentHeightDip = wanted;
                    ResizeClient();

                    // The anchor is the top edge, so a resize has to re-place: growing would push
                    // the bottom into the taskbar, and shrinking would leave the card floating high.
                    PlaceNearOverlay();
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-ui-grow", "详情窗口高度自适应失败", ex);
            }
        }

        private double MaxContentHeightDip()
        {
            try
            {
                if (_hwnd != IntPtr.Zero)
                {
                    IntPtr monitor = WindowInterop.MonitorFromWindow(
                        _hwnd, WindowInterop.MONITOR_DEFAULTTONEAREST);
                    if (monitor != IntPtr.Zero && TryGetWorkArea(monitor, out WindowInterop.RECT work))
                    {
                        int height = work.bottom - work.top;
                        if (height > 0)
                        {
                            // Keep the anchor gap on both sides so the window still fits the column.
                            return height / Math.Max(1.0, _scale) - GapDip * 2;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-ui-measure", "详情窗口量测工作区失败", ex);
            }

            return ClientHeightDip;
        }

        /// <summary>
        /// The desired height of one element at a fixed width — measurement only, nothing is added to
        /// the tree, and a page that refuses to measure falls back to the fixed client height.
        /// </summary>
        private static double MeasureHeightDip(UIElement element, double width)
        {
            try
            {
                element.Measure(new Windows.Foundation.Size(width, double.PositiveInfinity));
                return element.DesiredSize.Height;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-ui-measure-page", "详情页高度量测失败", ex);
                return 0.0;
            }
        }

        // ---------- sizing and placement ----------

        private double DetectScale()
        {
            IntPtr reference = _hwnd != IntPtr.Zero ? _hwnd : _owner?.OverlayHwnd ?? IntPtr.Zero;
            uint dpi = reference != IntPtr.Zero ? WindowInterop.GetDpiForWindow(reference) : 96u;
            if (dpi == 0)
            {
                dpi = 96;
            }

            return dpi / 96.0;
        }

        /// <summary>Sizes the page's CONTENT in DIPs: the fixed 420 DIP width and the measured
        /// per-page height go on the root, and the host turns that into the window's client size in
        /// physical pixels at the window's own DPI.</summary>
        private void ResizeClient()
        {
            try
            {
                if (_root == null)
                {
                    return;
                }

                _root.Width = ClientWidthDip;
                _root.Height = _contentHeightDip > 0 ? _contentHeightDip : ClientHeightDip;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-ui-resize", "详情浮窗调整大小失败", ex);
            }
        }

        private int ScaleDip(double dip) => (int)Math.Round(dip * _scale);

        /// <summary>Anchor the window to the overlay that was clicked — same geometry as the WPF
        /// <c>PositionNearTaskbar</c>: below/above the band for a horizontal taskbar, beside it
        /// for a vertical one, always clamped into the overlay monitor's work area.</summary>
        private void PlaceNearOverlay()
        {
            if (_host == null || _column < 0)
            {
                return;
            }

            IntPtr overlay = _owner?.OverlayHwnd ?? IntPtr.Zero;
            if (overlay == IntPtr.Zero)
            {
                return;
            }

            if (!WindowInterop.GetWindowRect(overlay, out WindowInterop.RECT overlayRect))
            {
                return;
            }

            // The intended client size, NOT GetWindowRect(_hwnd): between EnsureWindow and the first
            // activation the window still carries the standard frame, so the outer rect is a caption
            // taller than the client and anchoring with it left the flyout floating ~40 px above the
            // taskbar instead of sitting on it. The frame is stripped a moment later and only the
            // client area is ever visible, so the client size is the honest number here.
            int width = ScaleDip(ClientWidthDip);
            int height = ScaleDip(_contentHeightDip > 0 ? _contentHeightDip : ClientHeightDip);

            int gap = ScaleDip(GapDip);
            int edge = TaskbarWindow.GetTaskbarEdge(overlay);
            int left;
            int top;

            if (edge == 0 || edge == 1)
            {
                float logicalWidth = _owner?.LogicalWidth ?? 0f;
                if (logicalWidth <= 0f)
                {
                    return;
                }

                float ratio = _owner.ColumnCenter(_column) / logicalWidth;
                int centerX = overlayRect.left
                              + (int)Math.Round((overlayRect.right - overlayRect.left) * (double)ratio);
                left = centerX - width / 2;
                top = edge == 0 ? overlayRect.top - height - gap : overlayRect.bottom + gap;
            }
            else
            {
                float logicalHeight = _owner?.LogicalHeight ?? 0f;
                if (logicalHeight <= 0f)
                {
                    return;
                }

                float ratio = _owner.ColumnCenterY(_column) / logicalHeight;
                int centerY = overlayRect.top
                              + (int)Math.Round((overlayRect.bottom - overlayRect.top) * (double)ratio);
                top = centerY - height / 2;
                left = edge == 2 ? overlayRect.right + gap : overlayRect.left - width - gap;
            }

            IntPtr monitor = WindowInterop.MonitorFromWindow(overlay, WindowInterop.MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero && TryGetWorkArea(monitor, out WindowInterop.RECT work))
            {
                int margin = ScaleDip(GapDip);
                int minLeft = work.left + margin;
                int minTop = work.top + margin;
                int maxLeft = work.right - margin - width;
                int maxTop = work.bottom - margin - height;

                left = maxLeft >= minLeft ? Math.Max(minLeft, Math.Min(maxLeft, left)) : work.left;
                top = maxTop >= minTop ? Math.Max(minTop, Math.Min(maxTop, top)) : work.top;
            }

            // The host moves its WinUI window to this rectangle; the content is already sized to it.
            _host?.Show(left, top, width, height);
            Logger.Debug(string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "详情浮窗落点 left={0} top={1} 尺寸={2}x{3} 工作列上缘={4} 工作列方向={5}",
                left, top, width, height, overlayRect.top, edge));
            BoundsChanged?.Invoke();
        }

        private static bool TryGetWorkArea(IntPtr monitor, out WindowInterop.RECT work)
        {
            var info = new WindowInterop.MONITORINFO
            {
                cbSize = (uint)Marshal.SizeOf(typeof(WindowInterop.MONITORINFO)),
            };

            if (WindowInterop.GetMonitorInfoW(monitor, ref info))
            {
                work = info.rcWork;
                return true;
            }

            work = default(WindowInterop.RECT);
            return false;
        }

        // ---------- timer ----------

        private void StartTimer()
        {
            StopTimer();

            int interval = _sampling.LatestSnapshot?.SampleIntervalMs ?? 1000;
            _timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(Math.Max(250, interval)),
            };
            _timer.Tick += (s, e) => Refresh();
            _timer.Start();
        }

        private void StopTimer()
        {
            if (_timer == null)
            {
                return;
            }

            try
            {
                _timer.Stop();
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-ui-timer", "停止详情窗口计时器失败", ex);
            }

            _timer = null;
        }

        // ---------- window events ----------

        // Click-outside dismissal — the host's own input poll (§5): an elevated process never owns
        // the foreground, so WinUI's Activated/Deactivated pair cannot be trusted here. A pinned
        // popup never gets here (the host stops polling while pinned); a repeated one is ignored.
        private void OnSurfaceDismissed()
        {
            if (_pinned || _dismissed || _disposed || _closed)
            {
                return;
            }

            _dismissed = true;
            _owner?.RequestDeselect(_column);

            // Option A: a click-outside close parks the window (App keeps it as its spare) instead
            // of destroying it; destroying was what leaked 8.4 MB per open forever.
            Park();
        }

        private void MarkClosed()
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            if (_host != null)
            {
                _host.MaterialChanged -= OnMaterialChanged;
            }

            FluentStyle.ThemeChanged -= OnFluentThemeChanged;
            UnsubscribeColorValues();

            if (_root != null)
            {
                _root.ActualThemeChanged -= OnRootActualThemeChanged;
            }

            _contentHeightDip = 0;
            _sectionsPaged = false;
            _sectionPage = 0;
            _sectionPageCount = 1;
            _sections.Clear();
            _sectionPageOf.Clear();
            _sectionBaseVisible.Clear();
            _sectionPager = null;
            _sectionPagerText = null;
            StopTimer();
            _hwnd = IntPtr.Zero;
            _page = null;
            _pageHost = null;
            _surfaceLayer = null;
            _surfaceLayerPainted = false;
            _root = null;
            _pinIcon = null;
            _pinButton = null;
            _closeButton = null;

            try
            {
                Closed?.Invoke(this);
            }
            catch (Exception ex)
            {
                Logger.Error("详情窗口关闭回调失败", ex);
            }
        }
    }
}
