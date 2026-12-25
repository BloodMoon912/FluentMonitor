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

        // Gap between the overlay and this window (12 DIP to align flush with Start Menu & Phone Link).
        private const int GapDip = FluentStyle.FlyoutGapDip;

        // Page entrance: a 180 ms fade plus an 8 DIP settle, both gated by FluentStyle.MotionOn
        // (gotcha §52) and both on the reference's own strong ease-out curve. Played once per
        // ShowColumn switch, never from the refresh path.
        private const int EntranceMs = 180;
        private const double EntranceOffsetDip = 8;

        private readonly SamplingController _sampling;
        private readonly Action _openSettings;
        private TaskbarWindow _owner;

        private DetailWindowHost _host;
        private IntPtr _hwnd;
        private WUXC.Grid _root;
        private WUXC.Border _frameOverlay;
        private WUXC.Border _footerBar;
        private WUXC.StackPanel _footerBrandRow;
        private WUXC.FontIcon _footerBrandIcon;
        private WUXC.TextBlock _footerStatusText;
        private WUXC.Button _pinButton;
        private WUXC.FontIcon _pinIcon;
        private WUXC.Button _taskMgrButton;
        private WUXC.FontIcon _taskMgrIcon;
        private WUXC.Button _settingsButton;
        private WUXC.FontIcon _settingsIcon;
        private WUXC.Button _closeButton;
        private WUXC.FontIcon _closeIcon;
        private WUXC.StackPanel _pageHost;

        // Backing surface layer behind the tree (index 0, RowSpan=3): completely transparent while
        // DesktopAcrylic Base is attached, or opaque SolidBackgroundFillColorBaseBrush when
        // unavailable (Windows 10, transparency off, or BenchSwitches.SuppressMica) so the window
        // never renders pure black (gotchas §57).
        private WUXC.Border _surfaceLayer;
        private bool _surfaceLayerPainted;
        private bool _surfaceLayerLight;
        private int _lastFooterIntervalMs = -1;

        // The page header sits at Row 0 above the section-card body (Row 1) and the 44 DIP Start
        // Menu footer bar (Row 2).
        private WUXC.StackPanel _headerHost;
        private DispatcherTimer _timer;
        private DetailKit.Page _page;

        private int _column = -1;
        private double _scale = 1.0;
        private bool _pinned;
        private bool _dismissed;
        private bool _closed;
        private bool _disposed;

        // Option A (2026-11-30): a closed popup is hidden and kept warm for reuse.
        private bool _parked;

        // Popup-lifetime listener for the system colour/theme broadcast.
        private Windows.UI.ViewManagement.UISettings _uiSettings;

        // Section paging (no-scroll fallback for very short screens): lives inline in the footer
        // bar's left slot so it costs zero extra body height.
        private readonly System.Collections.Generic.List<UIElement> _sections =
            new System.Collections.Generic.List<UIElement>();
        private readonly System.Collections.Generic.List<int> _sectionPageOf =
            new System.Collections.Generic.List<int>();
        private readonly System.Collections.Generic.List<Visibility> _sectionBaseVisible =
            new System.Collections.Generic.List<Visibility>();
        private WUXC.StackPanel _sectionPager;
        private WUXC.TextBlock _sectionPagerText;
        private WUXC.Button _sectionPrevBtn;
        private WUXC.Button _sectionNextBtn;
        private bool _sectionsPaged;
        private int _sectionPage;
        private int _sectionPageCount = 1;

        internal DetailWindowUi(TaskbarWindow owner, SamplingController sampling, Action openSettings = null)
        {
            _owner = owner;
            _sampling = sampling;
            _openSettings = openSettings;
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

        internal bool IsClosing => _host != null && _host.IsClosing;

        internal bool WasRecentlyLightDismissed(int windowMs = 350) => _host != null && _host.WasRecentlyLightDismissed(windowMs);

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
                        FluentStyle.ApplyAccentResources(_root.Resources);
                        ApplySurfaceLayer(_host != null && _host.HasMaterial);
                        RefreshShellTheme();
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
                if (wasOpen)
                {
                    PlayEntrance();
                }
                else if (_pageHost != null)
                {
                    _pageHost.Opacity = 1;
                    if (_pageHost.RenderTransform is WUXM.TranslateTransform tr) tr.Y = 0;
                }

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
                    if (!ReferenceEquals(snapshot, _openedSnapshot))
                    {
                        _hasFreshSnapshot = true;
                    }

                    _page.Update(snapshot);
                    UpdateFooterStatus(snapshot.SampleIntervalMs);

                    // 詳情專屬採樣（GPU/網路進程、NetInfo、感測器）為按需喚醒：開窗當下舊快照的進程列表可能為空，
                    // 約 350ms 後首筆新快照才填入 8 列。若像舊版只跑一次 _fitChecked，會把窗高鎖死在 0 列高度導致截斷。
                    // 因此改為：增高永遠立即生效（永不截斷）；縮矮須等開窗後收到新快照且過渡滿 1.2s 並連續 2 tick 確認。
                    bool allowShrink = _hasFreshSnapshot
                        && (Environment.TickCount64 - _pageBuiltTickMs) >= ShrinkGraceMs;
                    FitToContent(allowShrink);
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
                    _root.RequestedTheme = FluentStyle.IsLight ? ElementTheme.Light : ElementTheme.Dark;
                    FluentStyle.ApplyAccentResources(_root.Resources);
                    ApplySurfaceLayer(_host != null && _host.HasMaterial);
                    RefreshShellTheme();
                }

                BuildPage();
                Refresh();
            }
            catch (Exception ex)
            {
                Logger.Warn("详情窗口主题切换失败", ex);
            }
        }

        // Pinning keeps the exact Start Menu geometry (no extra top band added): the footer's
        // close button appears, the pin button illuminates in accent, and empty header/footer space
        // becomes a native window drag handle. Unpinning restores the taskbar-anchored position.
        internal void SetPinned(bool pinned)
        {
            if (_disposed || _closed || _pinned == pinned)
            {
                return;
            }

            _pinned = pinned;
            UpdatePinVisual();
            _host?.SetPinned(pinned);

            if (!pinned)
            {
                // Return from wherever the user dragged the pinned card back to its taskbar slot.
                PlaceNearOverlay();
            }

            if (_owner != null)
            {
                if (pinned)
                    _owner.RequestDeselect(_column);
                else
                    _owner.RequestSelect(_column);
            }

            PinStateChanged?.Invoke(this, pinned);
        }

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
                _openedSnapshot = null;
                _hasFreshSnapshot = false;
                _shrinkHoldTicks = 0;
                _parked = true;

                // 先讓整個浮窗帶著內容平滑向下收起，收起隱藏後再清空頁面樹與圖示快取
                _host?.Hide(animate: true, onHidden: ClearParkedContent);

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
                _owner = null;
            }
            catch (Exception ex)
            {
                Logger.Warn("隐藏详情窗口失败，改为销毁", ex);
                Dispose();
            }
        }

        private void ClearParkedContent()
        {
            if (!_parked || _disposed) return;

            _page = null;
            _contentHeightDip = 0;
            _sectionsPaged = false;
            _sectionPage = 0;
            _sectionPageCount = 1;
            _sections.Clear();
            _sectionPageOf.Clear();
            _sectionBaseVisible.Clear();
            if (_sectionPager != null) _sectionPager.Visibility = Visibility.Collapsed;
            if (_footerBrandRow != null) _footerBrandRow.Visibility = Visibility.Visible;

            try { _pageHost?.Children.Clear(); }
            catch (Exception ex) { Logger.WarnOnce("detail-park-page", "隐藏详情浮窗前清空页面失败", ex); }
            try { _headerHost?.Children.Clear(); }
            catch (Exception ex) { Logger.WarnOnce("detail-park-header", "隐藏详情浮窗前清空页首失败", ex); }

            DetailProcessIconBridge.ClearWinUiIcons();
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

        /// <summary>Snapshot present when the current page was built; shrinking waits until a fresh
        /// post-open on-demand sample arrives and settles, while growing always applies immediately.</summary>
        private SystemSnapshot _openedSnapshot;
        private bool _hasFreshSnapshot;
        private long _pageBuiltTickMs;
        private int _shrinkHoldTicks;
        private const long ShrinkGraceMs = 1200;
        private const int ShrinkHysteresisTicks = 2;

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
            _host.Moved += OnHostMoved;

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
        /// Builds the Start Menu–style flyout shell: transparent root over Desktop Acrylic Base,
        /// Row 0 header, Row 1 section-card body, Row 2 darker translucent 44 DIP footer bar
        /// (status/section-pager on the left, Pin / Task Manager / Settings / pinned Close on the
        /// right), and a top Z-order 1 px neutral rounded hairline frame overlay.
        /// </summary>
        private WUXC.Grid BuildShell()
        {
            bool dark = !FluentStyle.IsLight;

            var root = new WUXC.Grid
            {
                Background = new WUXM.SolidColorBrush(Colors.Transparent),
                RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light,
            };
            FluentStyle.ApplyAccentResources(root.Resources);

            // Row 0 = page header, Row 1 = section cards body, Row 2 = Start Menu 44 DIP footer bar.
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(FluentStyle.FlyoutFooterHeight) });

            // Index 0: transparent while Desktop Acrylic is attached; opaque system surface fallback
            // when unavailable (Win10 / transparency disabled).
            _surfaceLayer = FluentStyle.CreateFlyoutFallbackLayer(!dark, painted: false);
            WUXC.Grid.SetRow(_surfaceLayer, 0);
            WUXC.Grid.SetRowSpan(_surfaceLayer, 3);
            root.Children.Add(_surfaceLayer);
            _surfaceLayerPainted = false;
            _surfaceLayerLight = !dark;

            // Row 0: Header (doubles as pinned window drag handle on non-button space).
            _headerHost = new WUXC.StackPanel
            {
                Padding = new Thickness(HeaderInsetLeft, HeaderInsetTop, HeaderInsetRight, HeaderInsetBottom),
                Background = new WUXM.SolidColorBrush(Colors.Transparent),
            };
            _headerHost.PointerPressed += OnDragAreaPointerPressed;
            WUXC.Grid.SetRow(_headerHost, 0);
            root.Children.Add(_headerHost);

            // Row 1: Page body hosting Start Menu–style section cards.
            _pageHost = new WUXC.StackPanel
            {
                Padding = new Thickness(PageInsetLeft, 0, PageInsetRight, PageInsetBottom),
                VerticalAlignment = VerticalAlignment.Top,
            };
            WUXC.Grid.SetRow(_pageHost, 1);
            root.Children.Add(_pageHost);

            // Row 2: Start Menu darker translucent footer bar (left brand/pager, right action icons).
            _footerBrandIcon = FluentStyle.Icon("\uE9D2", 13);
            _footerBrandIcon.Foreground = FluentStyle.TertiaryText();
            _footerBrandIcon.VerticalAlignment = VerticalAlignment.Center;

            _footerStatusText = new WUXC.TextBlock
            {
                Text = "FluentMonitor",
                FontSize = FluentStyle.SecondarySize,
                Foreground = FluentStyle.SecondaryText(),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            };
            DetailKit.SetTabular(_footerStatusText);

            _footerBrandRow = new WUXC.StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _footerBrandRow.Children.Add(_footerBrandIcon);
            _footerBrandRow.Children.Add(_footerStatusText);

            // Inline section pager shown only when ultra-short screens activate LayoutSections.
            _sectionPagerText = new WUXC.TextBlock
            {
                FontSize = DetailKit.StatsFontSize,
                Foreground = DetailKit.SecondaryText(),
                VerticalAlignment = VerticalAlignment.Center,
            };
            _sectionPrevBtn = SectionPagerButton("\uE76B", Loc.T("detail.sections.prev"));
            _sectionNextBtn = SectionPagerButton("\uE76C", Loc.T("detail.sections.next"));
            _sectionPrevBtn.Click += (s, e) => FlipSection(-1);
            _sectionNextBtn.Click += (s, e) => FlipSection(1);

            _sectionPager = new WUXC.StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
            };
            _sectionPager.Children.Add(_sectionPagerText);
            _sectionPager.Children.Add(_sectionPrevBtn);
            _sectionPager.Children.Add(_sectionNextBtn);

            var footerLeft = new WUXC.Grid { VerticalAlignment = VerticalAlignment.Center };
            footerLeft.Children.Add(_footerBrandRow);
            footerLeft.Children.Add(_sectionPager);

            // Right action cluster: Pin · Task Manager · Settings · Close (pinned only).
            _pinButton = FluentStyle.MakeFlyoutFooterIconButton(
                "\uE718",
                Loc.T("detail.window.pin.tooltip"),
                () => SetPinned(!_pinned),
                out _pinIcon);

            _taskMgrButton = FluentStyle.MakeFlyoutFooterIconButton(
                "\uE9D9",
                Loc.T("detail.window.taskmgr.tooltip"),
                LaunchTaskManager,
                out _taskMgrIcon);

            _settingsButton = FluentStyle.MakeFlyoutFooterIconButton(
                "\uE713",
                Loc.T("detail.window.settings.tooltip"),
                OnOpenSettingsClicked,
                out _settingsIcon);

            _closeButton = FluentStyle.MakeFlyoutFooterIconButton(
                "\uE711",
                Loc.T("detail.window.close.tooltip"),
                Close,
                out _closeIcon);
            _closeButton.Visibility = Visibility.Collapsed;

            var footerRight = new WUXC.StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
            };
            footerRight.Children.Add(_pinButton);
            footerRight.Children.Add(_taskMgrButton);
            if (_openSettings != null)
            {
                footerRight.Children.Add(_settingsButton);
            }
            footerRight.Children.Add(_closeButton);

            _footerBar = FluentStyle.CreateFlyoutFooterBar(footerLeft, footerRight, painted: false);
            _footerBar.PointerPressed += OnDragAreaPointerPressed;
            WUXC.Grid.SetRow(_footerBar, 2);
            root.Children.Add(_footerBar);

            // Top Z-order 1 px neutral rounded hairline border framing all rows continuously.
            _frameOverlay = FluentStyle.CreateFlyoutFrameOverlay();
            WUXC.Grid.SetRow(_frameOverlay, 0);
            WUXC.Grid.SetRowSpan(_frameOverlay, 3);
            root.Children.Add(_frameOverlay);

            UpdatePinVisual();
            return root;
        }

        /// <summary>Updates backing fallback layer, footer tint, frame outline and section cards for
        /// the current Desktop Acrylic attachment verdict and theme.</summary>
        private void ApplySurfaceLayer(bool painted)
        {
            if (_root == null)
            {
                return;
            }

            bool light = _root.RequestedTheme == ElementTheme.Light
                || (_root.RequestedTheme == ElementTheme.Default && FluentStyle.IsLight);

            if (_frameOverlay != null)
            {
                _frameOverlay.BorderBrush = FluentStyle.StartMenuFrameBorder();
            }

            if (_footerBar != null)
            {
                _footerBar.Background = FluentStyle.StartMenuFooterFill(painted);
                _footerBar.BorderBrush = FluentStyle.StartMenuFooterDivider();
            }

            DetailKit.RefreshSectionCards(_page?.Root, painted);

            if (_surfaceLayer != null && _surfaceLayerPainted == painted && _surfaceLayerLight == light)
            {
                return;
            }

            WUXC.Border layer = FluentStyle.CreateFlyoutFallbackLayer(light, painted);
            WUXC.Grid.SetRow(layer, 0);
            WUXC.Grid.SetRowSpan(layer, 3);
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

            // Index 0 keeps the backing layer underneath header, cards, footer and frame overlay.
            _root.Children.Insert(index, layer);
            _surfaceLayer = layer;
            _surfaceLayerPainted = painted;
            _surfaceLayerLight = light;
        }

        private void RefreshShellTheme()
        {
            if (_footerBrandIcon != null) _footerBrandIcon.Foreground = FluentStyle.TertiaryText();
            if (_footerStatusText != null) _footerStatusText.Foreground = FluentStyle.SecondaryText();
            if (_sectionPagerText != null) _sectionPagerText.Foreground = DetailKit.SecondaryText();

            RestyleFooterButton(_pinButton);
            RestyleFooterButton(_taskMgrButton);
            RestyleFooterButton(_settingsButton);
            RestyleFooterButton(_closeButton);
            if (_sectionPrevBtn != null) FluentStyle.StyleButton(_sectionPrevBtn, ButtonLook.Subtle);
            if (_sectionNextBtn != null) FluentStyle.StyleButton(_sectionNextBtn, ButtonLook.Subtle);
            UpdatePinVisual();
        }

        private static void RestyleFooterButton(WUXC.Button button)
        {
            if (button == null) return;
            FluentStyle.StyleButton(button, ButtonLook.Subtle);
            button.CornerRadius = new CornerRadius(FluentStyle.MiniRadius);
        }

        private void UpdateFooterStatus(int sampleIntervalMs)
        {
            if (_footerStatusText == null || sampleIntervalMs <= 0 || sampleIntervalMs == _lastFooterIntervalMs)
            {
                return;
            }

            _lastFooterIntervalMs = sampleIntervalMs;
            double seconds = sampleIntervalMs / 1000.0;
            string rateText = Math.Abs(seconds - Math.Round(seconds)) < 0.05
                ? string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0}s", seconds)
                : string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0.#}s", seconds);
            _footerStatusText.Text = "FluentMonitor · " + rateText;
        }

        private void OnDragAreaPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!_pinned || _host == null || _disposed)
            {
                return;
            }

            try
            {
                var pt = e.GetCurrentPoint(null);
                if (!pt.Properties.IsLeftButtonPressed)
                {
                    return;
                }

                if (FluentStyle.IsInteractiveControl(e.OriginalSource as DependencyObject, sender as DependencyObject))
                {
                    return;
                }

                e.Handled = true;
                _host.BeginDragMove();
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-drag-press", "发起钉选浮窗拖动失败", ex);
            }
        }

        private void OnHostMoved()
        {
            if (!_disposed && !_closed)
            {
                BoundsChanged?.Invoke();
            }
        }

        private void LaunchTaskManager()
        {
            try
            {
                if (!_pinned)
                {
                    OnSurfaceDismissed();
                }

                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "taskmgr.exe",
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                Logger.Warn("启动任务管理器失败", ex);
            }
        }

        private void OnOpenSettingsClicked()
        {
            try
            {
                if (!_pinned)
                {
                    OnSurfaceDismissed();
                }

                _openSettings?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.Warn("从详情浮窗打开设置失败", ex);
            }
        }

        /// <summary>The tree's actual theme changed (settings window, system switch): the layer bakes
        /// its theme into its own XAML, so it is replaced rather than repainted.</summary>
        private void OnRootActualThemeChanged(FrameworkElement sender, object args)
        {
            ApplySurfaceLayer(_host != null && _host.HasMaterial);
        }

        /// <summary>The process-wide palette changed while this window is on screen: re-theme the
        /// tree and the DWM frame. The material follows on its own, because AcrylicSurface reads the
        /// root's ActualTheme and OnRootActualThemeChanged updates the layers.</summary>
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

        private void UpdatePinVisual()
        {
            if (_pinIcon != null)
            {
                _pinIcon.Glyph = _pinned ? "\uE77A" : "\uE718";
                _pinIcon.Foreground = _pinned ? FluentStyle.Accent() : FluentStyle.PrimaryText();
            }

            if (_pinButton != null)
            {
                _pinButton.Background = _pinned
                    ? FluentStyle.StartMenuPinActiveFill()
                    : FluentStyle.Solid(Colors.Transparent);
                WUXC.ToolTipService.SetToolTip(
                    _pinButton, Loc.T(_pinned ? "detail.window.unpin.tooltip" : "detail.window.pin.tooltip"));
            }

            if (_closeButton != null)
            {
                // While pinned the ✕ is shown at the far right of the Start Menu footer bar.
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
            _openedSnapshot = _sampling.LatestSnapshot;
            _hasFreshSnapshot = false;
            _pageBuiltTickMs = Environment.TickCount64;
            _shrinkHoldTicks = 0;
            _sectionsPaged = false;
            _sectionPage = 0;
            _sectionPageCount = 1;
            _sections.Clear();
            _sectionPageOf.Clear();
            _sectionBaseVisible.Clear();
            if (_sectionPager != null) _sectionPager.Visibility = Visibility.Collapsed;
            if (_footerBrandRow != null) _footerBrandRow.Visibility = Visibility.Visible;

            _page = page;
            _pageHost.Children.Clear();
            _headerHost?.Children.Clear();
            if (page != null)
            {
                _pageHost.Children.Add(page.Root);
                DetailKit.RefreshSectionCards(page.Root, _host != null && _host.HasMaterial);

                if (page.Header != null && _headerHost != null)
                {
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
                        Logger.WarnOnce("detail-header-host", "详情页首上移失败，保留在正文内", ex);
                    }
                }
            }

            UpdatePinVisual();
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

        // ---------- content height ----------

        private const double ClientMinHeightDip = 260;

        private const double HeaderInsetLeft = 16;

        private const double HeaderInsetRight = 16;

        private const double HeaderInsetTop = 14;

        private const double HeaderInsetBottom = 8;

        private const double PageInsetLeft = 14;

        private const double PageInsetRight = 14;

        private const double PageInsetBottom = 10;

        /// <summary>Spacing between top-level section cards inside the page body.</summary>
        private const double PageGapDip = 8;

        /// <summary>Small breathing room so live data never clips a card border.</summary>
        private const double HeightSlackDip = 4;

        /// <summary>The height the current page asks for (header + cards + 44 DIP Start Menu footer).</summary>
        private double MeasureWantedHeight()
        {
            double bodyWidth = ClientWidthDip - PageInsetLeft - PageInsetRight;
            double body = _page?.Root != null ? MeasureHeightDip(_page.Root, bodyWidth) : 0.0;
            if (body <= 0)
            {
                return ClientHeightDip;
            }

            double headerWidth = ClientWidthDip - HeaderInsetLeft - HeaderInsetRight;
            double header = _page.Header != null
                ? MeasureHeightDip(_page.Header.Root, headerWidth)
                : 0.0;
            return HeaderInsetTop + header + HeaderInsetBottom + body + PageInsetBottom
                + FluentStyle.FlyoutFooterHeight + HeightSlackDip;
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
                double bodyWidth = ClientWidthDip - PageInsetLeft - PageInsetRight;
                double headerWidth = ClientWidthDip - HeaderInsetLeft - HeaderInsetRight;
                double header = _page.Header != null
                    ? MeasureHeightDip(_page.Header.Root, headerWidth)
                    : 0.0;
                double spacing = DetailDensity.Spacing(PageGapDip);
                double budget = limit - HeaderInsetTop - header - HeaderInsetBottom - PageInsetBottom
                                - FluentStyle.FlyoutFooterHeight - HeightSlackDip;
                if (budget < 120)
                {
                    budget = Math.Max(120, limit * 0.55);
                }

                int pageIndex = 0;
                double used = 0;
                bool any = false;
                for (int i = 0; i < stack.Children.Count; i++)
                {
                    UIElement child = stack.Children[i];
                    double h = child.Visibility == Visibility.Collapsed ? 0.0 : MeasureHeightDip(child, bodyWidth);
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

        private static WUXC.Button SectionPagerButton(string glyph, string tooltip)
        {
            var button = new WUXC.Button
            {
                Content = FluentStyle.Icon(glyph, 11),
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
            };
            FluentStyle.StyleButton(button, ButtonLook.Subtle);
            button.CornerRadius = new CornerRadius(FluentStyle.MiniRadius);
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

            if (_footerBrandRow != null) _footerBrandRow.Visibility = Visibility.Collapsed;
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

            if (_sectionPager != null) _sectionPager.Visibility = Visibility.Collapsed;
            if (_footerBrandRow != null) _footerBrandRow.Visibility = Visibility.Visible;

            _sectionsPaged = false;
            _sectionPage = 0;
            _sectionPageCount = 1;
        }

        /// <summary>The host's material verdict: transparent over live Desktop Acrylic Base,
        /// or opaque SolidBackgroundFillColorBase when unavailable.</summary>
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
                    ? "详情浮窗根背景：材质已就绪（DesktopAcrylic Base 附着成功）→ 透明底＋开始菜单分区卡片"
                    : "详情浮窗根背景：材质不可用（控制器未附着或已断开）→ 树内 SolidBackgroundFillColorBase 不透明表面");
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-root-material", "详情浮窗根背景切换失败", ex);
            }
        }

        /// <summary>
        /// Real data unhides rows a measured tree had collapsed (進程清單、公網 IPv6、標準 / 頻段),
        /// and on-demand detail sampling populates rows asynchronously (~350ms) after open.
        /// Growth always applies immediately so rows are never clipped; shrinking waits until a fresh
        /// post-open snapshot settles and holds for <see cref="ShrinkHysteresisTicks"/> ticks so live
        /// process-count churn never causes vertical bounce.
        /// </summary>
        private void FitToContent(bool allowShrink, bool forceFit = false)
        {
            if (_page?.Root == null || _host == null)
            {
                return;
            }

            // Once a very short screen activated section paging, parts of _page.Root are intentionally
            // collapsed for the inactive section pages — do not shrink against the paged subset.
            if (_sectionsPaged && !forceFit)
            {
                return;
            }

            try
            {
                double bodyWidth = ClientWidthDip - PageInsetLeft - PageInsetRight;
                double body = MeasureHeightDip(_page.Root, bodyWidth);
                if (body <= 0)
                {
                    return;
                }

                double headerWidth = ClientWidthDip - HeaderInsetLeft - HeaderInsetRight;
                double header = _page.Header != null
                    ? MeasureHeightDip(_page.Header.Root, headerWidth)
                    : 0;
                double limit = MaxContentHeightDip();
                double natural = HeaderInsetTop + header + HeaderInsetBottom + body + PageInsetBottom
                    + FluentStyle.FlyoutFooterHeight + HeightSlackDip;
                if (natural > limit && DetailDensity.Escalate())
                {
                    // Real data pushed the page past the work area: make it denser and rebuild once,
                    // then immediately re-apply the latest snapshot and fit to the tighter tier.
                    Logger.Info(string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "详情窗口密度：页 {0} 数据后超高（需要 {1:F1} DIP，上限 {2:F1} DIP），降到 {3} 后重建",
                        _column, natural, limit, DetailDensity.Name));
                    BuildPage();
                    SystemSnapshot snap = _sampling.LatestSnapshot;
                    if (snap != null && _page != null)
                    {
                        _hasFreshSnapshot = true;
                        _page.Update(snap);
                    }
                    FitToContent(allowShrink: true, forceFit: true);
                    return;
                }

                // At the last tier (or already at it) the height comes from the measurement that owns
                // the paging decision, never from a clamp — see MeasureContentHeight.
                double wanted = natural <= limit
                    ? Math.Max(ClientMinHeightDip, natural)
                    : MeasureContentHeight();
                double delta = wanted - _contentHeightDip;
                if (Math.Abs(delta) <= 1.0)
                {
                    _shrinkHoldTicks = 0;
                    return;
                }

                if (delta < 0 && !forceFit)
                {
                    if (!allowShrink)
                    {
                        return;
                    }

                    if (++_shrinkHoldTicks < ShrinkHysteresisTicks)
                    {
                        return;
                    }
                }

                _shrinkHoldTicks = 0;
                Logger.Info(string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "详情窗口高度：页 {0} 实测需要 {1:F1} DIP，{2:F1} → {3:F1}",
                    _column, wanted, _contentHeightDip, wanted));
                _contentHeightDip = wanted;
                ResizeClient();

                // Pinned windows keep their user-dragged position and resize in place; unpinned
                // flyouts re-anchor to the taskbar so growing pushes upward instead of over the bar.
                if (_pinned)
                {
                    _host.ResizeInPlace(ScaleDip(ClientWidthDip), ScaleDip(_contentHeightDip));
                    BoundsChanged?.Invoke();
                }
                else
                {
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

            // The host moves its WinUI window to this rectangle and slides from the taskbar's edge.
            FlyoutSlideEdge slideEdge = edge switch
            {
                1 => FlyoutSlideEdge.Top,
                2 => FlyoutSlideEdge.Left,
                3 => FlyoutSlideEdge.Right,
                _ => FlyoutSlideEdge.Bottom,
            };
            _host?.Show(left, top, width, height, slideEdge);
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

            int interval = Math.Max(250, _sampling.LatestSnapshot?.SampleIntervalMs ?? 1000);
            _timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(interval),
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
                _host.Moved -= OnHostMoved;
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
            _sectionPrevBtn = null;
            _sectionNextBtn = null;
            StopTimer();
            _hwnd = IntPtr.Zero;
            _page = null;
            _pageHost = null;
            _surfaceLayer = null;
            _surfaceLayerPainted = false;
            _frameOverlay = null;
            _footerBar = null;
            _footerBrandRow = null;
            _footerBrandIcon = null;
            _footerStatusText = null;
            _root = null;
            _pinIcon = null;
            _pinButton = null;
            _taskMgrIcon = null;
            _taskMgrButton = null;
            _settingsIcon = null;
            _settingsButton = null;
            _closeIcon = null;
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
