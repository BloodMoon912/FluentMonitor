using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using DirectN;

namespace FluentMonitor
{
    /// <summary>
    /// 主螢幕工作列獨立媒體與歌詞覆蓋層宿主（Direct2D + DirectWrite + DirectComposition）：
    /// <para>
    /// - 單一 STA 執行緒與單一 WARP D3D11／DXGI／D2D1／DirectWrite／DirectComposition 裝置，同時驅動
    ///   媒體（<see cref="MediaBarSurfaceRole.Media"/>）與歌詞（<see cref="MediaBarSurfaceRole.Lyrics"/>）兩個獨立工作列子 HWND。
    /// - 嚴格跟隨系統工作列底色（<c>SystemUsesLightTheme</c> 與 <c>ColorPrevalence=1</c> Accent 相對亮度），
    ///   透過隱藏頂層監聽視窗接收 <c>TaskbarCreated</c>、<c>WM_SETTINGCHANGE</c>、<c>WM_DISPLAYCHANGE</c> 與 <c>EVENT_OBJECT_LOCATIONCHANGE</c>。
    /// - SwapChain 一次配置至最大寬度（媒體 340 DIP、歌詞 496 DIP × DPI），寬度變更不觸發 <c>ResizeBuffers</c>、
    ///   先 Render→Present→Commit 再移動視窗以消除閃爍；靜止時完全停止動畫計時器（0 FPS）。
    /// </para>
    /// </summary>
    internal sealed class MediaTaskbarWindow : IDisposable
    {
        private const string SurfaceClassName = "FluentMonitorMediaOverlay";
        private const string WatcherClassName = "FluentMonitorMediaWatcher";
        private const uint USER_DEFAULT_SCREEN_DPI = 96;

        public const int MinLyricsWidthDip = TaskbarLayoutCoordinator.MinLyricsWidthDip;
        public const int MaxLyricsWidthDip = TaskbarLayoutCoordinator.MaxLyricsWidthDip;

        private const int TimerIdAnim = 1;
        private const int TimerIdLayout = 2;
        private const int TimerIdLyricWake = 3;

        private const uint WM_DESTROY = 0x0002;
        private const uint WM_NCDESTROY = 0x0082;
        private const uint WM_CLOSE = 0x0010;
        private const uint WM_SETTINGCHANGE = 0x001A;
        private const uint WM_MOUSEACTIVATE = 0x0021;
        private const uint WM_DISPLAYCHANGE = 0x007E;
        private const uint WM_TIMER = 0x0113;
        private const uint WM_MOUSEMOVE = 0x0200;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_LBUTTONUP = 0x0202;
        private const uint WM_RBUTTONUP = 0x0205;
        private const uint WM_CAPTURECHANGED = 0x0215;
        private const uint WM_MOUSELEAVE = 0x02A3;
        private const uint WM_DPICHANGED = 0x02E0;
        private const uint WM_APP_DIRTY = 0x8001;
        private const uint WM_APP_SETTINGS = 0x8002;
        private const uint WM_APP_LAYOUT = 0x8003;

        private const int MA_NOACTIVATE = 3;
        private const uint ASFW_ANY = unchecked((uint)-1);
        private const uint SPI_SETWORKAREA = 0x002F;
        private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;
        private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

        private const uint WS_POPUP = 0x80000000;
        private const uint WS_CHILD = 0x40000000;
        private const uint WS_VISIBLE = 0x10000000;
        private const uint WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
        private const uint WS_EX_NOACTIVATE = 0x08000000;
        private const uint WS_EX_TOOLWINDOW = 0x00000080;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint SWP_HIDEWINDOW = 0x0080;
        private const uint GW_HWNDPREV = 3;
        private const uint TME_LEAVE = 0x00000002;
        private const int GWL_STYLE = -16;
        private const int GWLP_USERDATA = -21;

        private enum HeightTier
        {
            Standard, // H >= 44
            Compact,  // 36 <= H < 44
            Mini,     // H < 36
        }

        private static readonly WndProcDelegate StaticSurfaceWndProc = SurfaceWndProc;
        private static readonly WndProcDelegate StaticWatcherWndProc = WatcherWndProc;
        private static readonly uint WM_TASKBARCREATED = RegisterWindowMessage("TaskbarCreated");
        private static bool _classesRegistered;
        private static readonly object _classLock = new object();

        private readonly MediaController _media;
        private readonly Func<TaskbarLayoutCoordinator.LayoutConfig> _getLayoutConfig;
        private readonly WinEventDelegate _winEventProc;

        private Thread _thread;
        private IntPtr _watcherHwnd;
        private IntPtr _trayWnd;
        private IntPtr _winEventHook;
        private volatile bool _stopping;
        private volatile bool _mediaEnabled;
        private volatile bool _lyricsEnabled;
        private volatile MediaControlsDisplayMode _controlsMode = MediaControlsDisplayMode.OnHover;
        private volatile bool _bilingualEnabled = true;
        private volatile LyricsScrollMode _scrollMode = LyricsScrollMode.Loop;
        private volatile LyricsScrollMode _mediaScrollMode = LyricsScrollMode.Loop;
        private int _dirtyPosted;
        private int _settingsPosted;
        private int _layoutPosted;

        private bool _isClassicalTaskbar;
        private bool _isLightTheme;
        private bool _animationsEnabled = true;
        private bool _animTimerRunning;
        private uint _animTimerIntervalMs;
        private bool _mediaNeedsAnim;
        private bool _lyricsNeedsAnim;
        private bool _taskbarHiddenOrFs;
        private bool _needReconnect;

        private SharedDevice _dev;
        private SurfaceSlot _mediaSlot;
        private SurfaceSlot _lyricsSlot;

        // ---- 媒體區互動與動畫狀態（Stopwatch 絕對時間） ----
        private string _coverKey = "";
        private byte[] _pendingCoverBytes;
        private bool _mediaHovered;
        private bool _mediaPressed;
        private int _hoverBtn = -1;   // 0=prev, 1=play, 2=next
        private int _pressedBtn = -1;
        private D2D_RECT_F _rcPrev, _rcPlay, _rcNext;

        private float _mediaHoverAlpha;
        private float _mediaHoverFrom;
        private float _mediaHoverTarget;
        private long _mediaHoverStartTicks;
        private int _mediaHoverDurationMs;

        private float _controlsReveal;
        private float _controlsFrom;
        private float _controlsTarget;
        private long _controlsStartTicks;
        private int _controlsDurationMs;
        private long _controlsHideDelayUntilTicks;
        private bool _controlsHidePending;

        // ---- 歌詞區換句、淡出與跑馬燈狀態（純顯示，不提供懸停或點擊開啟浮窗） ----
        private bool _lyricsFadedByCollision;

        private float _lyricSlotAlpha;
        private float _lyricSlotFrom;
        private float _lyricSlotTarget;
        private long _lyricSlotStartTicks;
        private int _lyricSlotDurationMs;

        private string _activeLyricKey = "";
        private string _activeLyricText = "";
        private string _activeLyricTrans = "";
        private int _activeLineDurationMs = 5000;
        private string _prevLyricText = "";
        private string _prevLyricTrans = "";
        private float _prevMainWidth;
        private float _prevTransWidth;
        private long _lineSwitchStartTicks;
        private bool _lineSwitching;

        private MarqueeClock _mainMarquee;
        private MarqueeClock _transMarquee;

        // ---- 媒體區曲名／歌手跑馬燈（各自獨立判斷溢出與循環捲動；與歌詞跑馬燈同源） ----
        private MarqueeClock _mediaTitleMarquee;
        private MarqueeClock _mediaArtistMarquee;
        private bool _mediaTitleOverflow;
        private bool _mediaArtistOverflow;
        private bool _mediaMarqueeMoving;
        private string _mediaMarqueeKey = "";
        private string _measuredMediaTitleText = "";
        private float _measuredMediaTitleWidth;
        private string _measuredMediaArtistText = "";
        private float _measuredMediaArtistWidth;
        private string _measuredMediaMiniText = "";
        private float _measuredMediaMiniWidth;

        private string _measuredMainText = "";
        private float _measuredMainWidth;
        private string _measuredTransText = "";
        private float _measuredTransWidth;
        private HeightTier _measuredTier = HeightTier.Standard;
        private bool _measuredBilingual;
        private readonly long _kaomojiOriginTicks = Stopwatch.GetTimestamp();
        private long _lyricPausedSinceTicks;
        private const double LyricPauseToIdleSec = 5.0;

        private struct MarqueeClock
        {
            public long OriginTicks;
            public long PausedAccumTicks;
            public long PauseStartedTicks;
            public bool IsPaused;
            public double LastOffsetDip;

            public void Reset(long nowTicks, bool isPlaying)
            {
                OriginTicks = nowTicks;
                PausedAccumTicks = 0;
                IsPaused = !isPlaying;
                PauseStartedTicks = isPlaying ? 0 : nowTicks;
                LastOffsetDip = 0;
            }

            public double Evaluate(long nowTicks, bool isPlaying, float textW, float slotW, int lineDurMs, LyricsScrollMode mode, out bool isMoving)
            {
                float overDip = textW - slotW;
                if (overDip <= 1f)
                {
                    LastOffsetDip = 0;
                    isMoving = false;
                    return 0;
                }

                if (!isPlaying)
                {
                    if (!IsPaused)
                    {
                        IsPaused = true;
                        PauseStartedTicks = nowTicks;
                    }
                    isMoving = false;
                    return LastOffsetDip;
                }

                if (IsPaused)
                {
                    IsPaused = false;
                    if (PauseStartedTicks > 0 && nowTicks > PauseStartedTicks)
                        PausedAccumTicks += (nowTicks - PauseStartedTicks);
                    PauseStartedTicks = 0;
                }

                double elapsedSec = Math.Max(0.0, (nowTicks - OriginTicks - PausedAccumTicks) / (double)Stopwatch.Frequency);
                double lineSec = Math.Max(0.8, lineDurMs / 1000.0);
                // 歌詞捲動更積極：縮短起始停頓並保留句尾閱讀緩衝，確保唱完前捲到底
                double startPauseSec = Math.Clamp(lineSec * 0.12, 0.15, 0.45);
                double endBufferSec = Math.Clamp(lineSec * 0.12, 0.15, 0.50);
                const double bouncePauseSec = 0.6;
                const double loopGapDip = 48.0;

                double availSec = Math.Max(0.35, lineSec - startPauseSec - endBufferSec);
                double speed = Math.Clamp(overDip / availSec, 48.0, 160.0);

                if (elapsedSec < startPauseSec)
                {
                    LastOffsetDip = 0;
                    isMoving = true; // 仍在捲動排程內，需等待起始停頓結束
                    return 0;
                }

                double t = elapsedSec - startPauseSec;
                isMoving = true;

                if (mode == LyricsScrollMode.Loop)
                {
                    double cycleDip = textW + loopGapDip;
                    LastOffsetDip = (t * speed) % cycleDip;
                    return LastOffsetDip;
                }
                else
                {
                    double travelSec = overDip / speed;
                    double halfCycle = travelSec + bouncePauseSec;
                    double fullCycle = halfCycle * 2.0;
                    double posInCycle = t % fullCycle;

                    if (posInCycle < travelSec)
                        LastOffsetDip = posInCycle * speed;
                    else if (posInCycle < halfCycle)
                        LastOffsetDip = overDip;
                    else if (posInCycle < halfCycle + travelSec)
                        LastOffsetDip = overDip - (posInCycle - halfCycle) * speed;
                    else
                        LastOffsetDip = 0;
                    return LastOffsetDip;
                }
            }

            public double EvaluateMedia(long nowTicks, bool isPlaying, float textW, float slotW, LyricsScrollMode mode, double speedDipPerSec, double startPauseSec, double loopGapDip, out bool isMoving, out bool isOverflow)
            {
                float overDip = textW - slotW;
                if (overDip <= 1f)
                {
                    // 放得下時重置起點，之後因懸停變窄而溢出時可乾淨從頭停頓再捲
                    Reset(nowTicks, isPlaying);
                    isMoving = false;
                    isOverflow = false;
                    return 0;
                }

                isOverflow = true;

                if (!isPlaying)
                {
                    if (!IsPaused)
                    {
                        IsPaused = true;
                        PauseStartedTicks = nowTicks;
                    }
                    isMoving = false;
                    return LastOffsetDip;
                }

                if (IsPaused)
                {
                    IsPaused = false;
                    if (PauseStartedTicks > 0 && nowTicks > PauseStartedTicks)
                        PausedAccumTicks += (nowTicks - PauseStartedTicks);
                    PauseStartedTicks = 0;
                }

                double elapsedSec = Math.Max(0.0, (nowTicks - OriginTicks - PausedAccumTicks) / (double)Stopwatch.Frequency);
                if (elapsedSec < startPauseSec)
                {
                    LastOffsetDip = 0;
                    isMoving = true;
                    return 0;
                }

                double t = elapsedSec - startPauseSec;
                isMoving = true;

                if (mode == LyricsScrollMode.Loop)
                {
                    double cycleDip = textW + loopGapDip;
                    LastOffsetDip = (t * speedDipPerSec) % cycleDip;
                    return LastOffsetDip;
                }
                else
                {
                    const double bouncePauseSec = 1.2;
                    double travelDip = overDip + 4.0;
                    double travelSec = travelDip / speedDipPerSec;
                    double halfCycle = travelSec + bouncePauseSec;
                    double fullCycle = halfCycle * 2.0;
                    double posInCycle = t % fullCycle;

                    if (posInCycle < travelSec)
                        LastOffsetDip = posInCycle * speedDipPerSec;
                    else if (posInCycle < halfCycle)
                        LastOffsetDip = travelDip;
                    else if (posInCycle < halfCycle + travelSec)
                        LastOffsetDip = travelDip - (posInCycle - halfCycle) * speedDipPerSec;
                    else
                        LastOffsetDip = 0;
                    return LastOffsetDip;
                }
            }
        }

        private sealed class SharedDevice
        {
            public IComObject<ID3D11Device> D3dDevice;
            public IDXGIDevice DxgiDevice;
            public IDXGIDevice1 DxgiDevice1;
            public IComObject<IDXGIFactory2> DxgiFactory;
            public IComObject<ID2D1Factory1> D2dFactory;
            public IComObject<ID2D1Device> D2dDevice;
            public IComObject<IDCompositionDevice> DComp;
            public IComObject<IDWriteFactory> DWriteFactory;
            public IDWriteRenderingParams TextRenderingParams;

            public IComObject<IDWriteTextFormat> TitleFormat;
            public IComObject<IDWriteTextFormat> ArtistFormat;
            public IComObject<IDWriteTextFormat> MiniBoldFormat;
            public IComObject<IDWriteTextFormat> MiniSubFormat;
            // 無省略號變體：供曲名／歌手超寬跑馬燈完整捲動
            public IComObject<IDWriteTextFormat> TitleScrollFormat;
            public IComObject<IDWriteTextFormat> ArtistScrollFormat;
            public IComObject<IDWriteTextFormat> MiniBoldScrollFormat;
            public IComObject<IDWriteTextFormat> MiniSubScrollFormat;
            public IComObject<IDWriteTextFormat> IdleTextFormat;
            public IComObject<IDWriteTextFormat> LyricSingleFormat;
            public IComObject<IDWriteTextFormat> LyricBiMainFormat;
            public IComObject<IDWriteTextFormat> LyricBiTransFormat;
            public IComObject<IDWriteTextFormat> IconGlyphFormat;
            public IComObject<IDWriteTextFormat> CoverGlyphFormat;

            public HeightTier FormatTier = (HeightTier)(-1);
            public bool FormatClassical;
            public bool DeviceLost;
        }

        private sealed class CachedTextStrip : IDisposable
        {
            public string Key = "";
            public IComObject<ID2D1Bitmap1> Bitmap;
            public float LogicalWidth;
            public float LogicalHeight;

            public void Dispose()
            {
                ReleaseCom(ref Bitmap);
                Key = "";
                LogicalWidth = 0f;
                LogicalHeight = 0f;
            }
        }

        private sealed class SurfaceSlot
        {
            public MediaBarSurfaceRole Role;
            public MediaTaskbarWindow Host;
            public IntPtr Hwnd;
            public GCHandle Handle;
            public bool TrackingLeave;

            public IComObject<IDXGISwapChain1> SwapChain;
            public IComObject<ID2D1DeviceContext> D2dContext;
            public IComObject<IDXGISurface> BackBufferSurface;
            public IComObject<ID2D1Bitmap1> BackBufferBitmap;
            public IDCompositionTarget DCompTarget;
            public IDCompositionVisual DCompVisual;

            public IComObject<ID2D1Brush> PrimaryBrush;
            public IComObject<ID2D1Brush> SecondaryBrush;
            public IComObject<ID2D1Brush> TertiaryBrush;
            public IComObject<ID2D1Brush> SubtleHoverBrush;
            public IComObject<ID2D1Brush> SubtlePressedBrush;
            public IComObject<ID2D1Brush> DividerBrush;
            public IComObject<ID2D1Brush> AnimHoverBrush;
            public IComObject<ID2D1Brush> BtnGlyphBrush;
            public IComObject<ID2D1Brush> LyricMainBrush;
            public IComObject<ID2D1Brush> LyricTransBrush;
            public IComObject<ID2D1Brush> LyricOldMainBrush;
            public IComObject<ID2D1Brush> LyricOldTransBrush;
            public IComObject<ID2D1Brush> BackdropBrush;

            public IComObject<ID2D1Bitmap1> CoverD2dBitmap;
            public CachedTextStrip MediaTitleStrip;
            public CachedTextStrip MediaArtistStrip;
            public CachedTextStrip LyricMainStrip;
            public CachedTextStrip LyricTransStrip;
            public IComObject<ID2D1LinearGradientBrush> EdgeFadeMask;
            public float EdgeFadeMaskLeftDip;
            public float EdgeFadeMaskWidthDip;
            public IComObject<ID2D1LinearGradientBrush> RightFadeMask;
            public float RightFadeMaskLeftDip;
            public float RightFadeMaskWidthDip;
            // 懸停底框的水平漸變透明度遮罩（兩緣漸隱、中段實色）
            public IComObject<ID2D1LinearGradientBrush> HoverGradientMask;
            public float HoverGradientMaskWidthDip;

            public uint Dpi = USER_DEFAULT_SCREEN_DPI;
            public int SwapWidthPx;
            public int SwapHeightPx;
            public int PhysicalWidth = 1;
            public int PhysicalHeight = 1;
            public float LogicalWidth = 1f;
            public float LogicalHeight = 1f;
            public float TaskbarHeightDip = 48f;
            public int LastPlaceLeft = int.MinValue;
            public int LastPlaceTop = int.MinValue;
            public bool WindowShown;
            public uint LastBackdropColor = 0xFFFFFFFF;
            public int LastRenderHash;
        }

        public Action<RECT, MediaFlyoutOpenMode> ToggleFlyoutRequested;
        public Action<int, int> RightClickRequested;

        public MediaTaskbarWindow(
            MediaController media,
            Func<TaskbarLayoutCoordinator.LayoutConfig> getLayoutConfig)
        {
            _media = media ?? throw new ArgumentNullException(nameof(media));
            _getLayoutConfig = getLayoutConfig ?? throw new ArgumentNullException(nameof(getLayoutConfig));
            _winEventProc = OnWinEvent;
        }

        public void UpdateSettings(
            bool mediaEnabled,
            bool lyricsEnabled,
            MediaControlsDisplayMode controlsMode,
            bool bilingualEnabled,
            LyricsScrollMode scrollMode,
            LyricsScrollMode mediaScrollMode = LyricsScrollMode.Loop)
        {
            _mediaEnabled = mediaEnabled;
            _lyricsEnabled = mediaEnabled && lyricsEnabled;
            _controlsMode = controlsMode;
            _bilingualEnabled = bilingualEnabled;
            _scrollMode = scrollMode;
            _mediaScrollMode = mediaScrollMode;

            if (!mediaEnabled)
            {
                Stop();
                return;
            }

            if (_thread == null || !_thread.IsAlive)
            {
                Start();
            }
            else
            {
                PostWatcherOnce(WM_APP_SETTINGS, ref _settingsPosted);
            }
        }

        public void RequestLayoutRefresh()
        {
            PostWatcherOnce(WM_APP_LAYOUT, ref _layoutPosted);
        }

        public void Start()
        {
            if (!_mediaEnabled) return;
            if (_thread != null && _thread.IsAlive) return;

            _stopping = false;
            _thread = new Thread(RunStaLoop)
            {
                IsBackground = true,
                Name = "MediaTaskbarOverlay",
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        public void Stop()
        {
            _stopping = true;
            var watcher = _watcherHwnd;
            if (watcher != IntPtr.Zero)
            {
                try { PostMessage(watcher, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); } catch { }
            }
            if (_thread != null && _thread.IsAlive && Thread.CurrentThread != _thread)
            {
                _thread.Join(1200);
            }
            _thread = null;
        }

        public void Dispose() => Stop();

        private void OnMediaSnapshotChanged(MediaSnapshot _) => PostWatcherOnce(WM_APP_DIRTY, ref _dirtyPosted);
        private void OnLyricsChanged(LyricsState _) => PostWatcherOnce(WM_APP_DIRTY, ref _dirtyPosted);

        private void PostWatcherOnce(uint msg, ref int flag)
        {
            var w = _watcherHwnd;
            if (w == IntPtr.Zero || _stopping) return;
            if (Interlocked.Exchange(ref flag, 1) == 0)
            {
                try { PostMessage(w, msg, IntPtr.Zero, IntPtr.Zero); }
                catch { Interlocked.Exchange(ref flag, 0); }
            }
        }

        private void RunStaLoop()
        {
            try
            {
                try { SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch { } // PerMonitorV2
                EnsureClassesRegistered();

                _media.SnapshotChanged += OnMediaSnapshotChanged;
                _media.LyricsChanged += OnLyricsChanged;

                try
                {
                    while (!_stopping && _mediaEnabled)
                    {
                        _trayWnd = FindWindow("Shell_TrayWnd", null);
                        if (_trayWnd == IntPtr.Zero)
                        {
                            Thread.Sleep(1000);
                            continue;
                        }

                        _needReconnect = false;
                        _isClassicalTaskbar = !TaskbarWindow.IsWindows11Taskbar(_trayWnd);
                        _isLightTheme = TaskbarLayoutCoordinator.IsTaskbarLightSurface();
                        _animationsEnabled = ReadClientAreaAnimation();

                        var hInst = GetModuleHandle(null);
                        var watcherHandle = GCHandle.Alloc(this);
                        _watcherHwnd = CreateWindowEx(
                            WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                            WatcherClassName,
                            "FluentMonitorMediaWatcher",
                            WS_POPUP,
                            0, 0, 0, 0,
                            IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

                        if (_watcherHwnd == IntPtr.Zero)
                        {
                            watcherHandle.Free();
                            Thread.Sleep(1500);
                            continue;
                        }
                        SetWindowLongPtr(_watcherHwnd, GWLP_USERDATA, GCHandle.ToIntPtr(watcherHandle));

                        _dev = new SharedDevice();
                        _mediaSlot = new SurfaceSlot { Role = MediaBarSurfaceRole.Media, Host = this };
                        _lyricsSlot = new SurfaceSlot { Role = MediaBarSurfaceRole.Lyrics, Host = this };

                        bool ok = false;
                        try
                        {
                            CreateSharedDevice(_dev);
                            if (CreateAndEmbedSurface(_mediaSlot, hInst) && CreateAndEmbedSurface(_lyricsSlot, hInst))
                            {
                                InstallTrayLocationHook(_trayWnd);
                                ResetAnimationState();
                                UpdateLayoutAndSurfaces(initial: true);
                                RenderSlot(_mediaSlot, force: true, Stopwatch.GetTimestamp());
                                RenderSlot(_lyricsSlot, force: true, Stopwatch.GetTimestamp());
                                SyncAnimationTimer();
                                ok = true;
                            }
                        }
                        catch (Exception initEx)
                        {
                            Logger.Warn($"MediaTaskbarWindow 初始化失敗: {initEx.Message}");
                        }

                        if (!ok)
                        {
                            TeardownSession();
                            if (_watcherHwnd != IntPtr.Zero) DestroyWindow(_watcherHwnd);
                            DrainQuitMessages();
                            _watcherHwnd = IntPtr.Zero;
                            watcherHandle.Free();
                            Thread.Sleep(1500);
                            continue;
                        }

                        PowerInterop.SetCoalescableTimerOrFallback(_watcherHwnd, (IntPtr)TimerIdLayout, 1000, 150);
                        Logger.Info($"MediaTaskbarWindow 共用裝置就緒（單 STA 雙 HWND，{_mediaSlot.Dpi}dpi）");

                        while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                        {
                            TranslateMessage(ref msg);
                            DispatchMessage(ref msg);
                        }

                        TeardownSession();
                        if (_watcherHwnd != IntPtr.Zero && IsWindow(_watcherHwnd))
                            DestroyWindow(_watcherHwnd);
                        DrainQuitMessages();
                        _watcherHwnd = IntPtr.Zero;
                        watcherHandle.Free();

                        if (!_stopping && _mediaEnabled)
                            Thread.Sleep(_needReconnect ? 400 : 1500);
                    }
                }
                finally
                {
                    _media.SnapshotChanged -= OnMediaSnapshotChanged;
                    _media.LyricsChanged -= OnLyricsChanged;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"MediaTaskbarWindow STA 異常: {ex.Message}");
            }
        }

        private void ResetAnimationState()
        {
            long now = Stopwatch.GetTimestamp();
            _coverKey = "";
            _pendingCoverBytes = null;
            _mediaHovered = false;
            _mediaPressed = false;
            _hoverBtn = -1;
            _pressedBtn = -1;
            _mediaHoverAlpha = _mediaHoverFrom = _mediaHoverTarget = 0f;
            _controlsReveal = _controlsFrom = _controlsTarget = _controlsMode == MediaControlsDisplayMode.Always ? 1f : 0f;
            _controlsHidePending = false;

            _lyricsFadedByCollision = false;
            _lyricSlotAlpha = _lyricSlotFrom = _lyricSlotTarget = 0f;
            _activeLyricKey = "";
            _activeLyricText = "";
            _activeLyricTrans = "";
            _prevLyricText = "";
            _prevLyricTrans = "";
            _lineSwitching = false;
            _mainMarquee.Reset(now, false);
            _transMarquee.Reset(now, false);
            ResetMediaMarquee(now);
        }

        private bool CreateAndEmbedSurface(SurfaceSlot slot, IntPtr hInst)
        {
            slot.Hwnd = CreateWindowEx(
                WS_EX_NOREDIRECTIONBITMAP | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
                SurfaceClassName,
                slot.Role == MediaBarSurfaceRole.Media ? "FluentMonitorMedia" : "FluentMonitorLyrics",
                WS_POPUP,
                0, 0, 16, 16,
                IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
            if (slot.Hwnd == IntPtr.Zero) return false;

            slot.Handle = GCHandle.Alloc(slot);
            SetWindowLongPtr(slot.Hwnd, GWLP_USERDATA, GCHandle.ToIntPtr(slot.Handle));

            for (int attempt = 0; attempt < 5 && !_stopping; attempt++)
            {
                uint style = (uint)GetWindowLongPtr(slot.Hwnd, GWL_STYLE);
                style = (style & ~WS_POPUP) | WS_CHILD | WS_VISIBLE;
                SetWindowLongPtr(slot.Hwnd, GWL_STYLE, (IntPtr)style);
                SetParent(slot.Hwnd, _trayWnd);
                if (GetAncestor(slot.Hwnd, 1 /*GA_PARENT*/) == _trayWnd)
                    return true;
                Thread.Sleep(250);
            }
            return false;
        }

        private void InstallTrayLocationHook(IntPtr trayWnd)
        {
            RemoveTrayLocationHook();
            if (trayWnd == IntPtr.Zero) return;
            uint tid = GetWindowThreadProcessId(trayWnd, out uint pid);
            if (pid == 0) return;
            _winEventHook = SetWinEventHook(
                EVENT_OBJECT_LOCATIONCHANGE,
                EVENT_OBJECT_LOCATIONCHANGE,
                IntPtr.Zero,
                _winEventProc,
                pid,
                tid,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        }

        private void RemoveTrayLocationHook()
        {
            if (_winEventHook != IntPtr.Zero)
            {
                try { UnhookWinEvent(_winEventHook); } catch { }
                _winEventHook = IntPtr.Zero;
            }
        }

        private void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint threadId, uint time)
        {
            if (hwnd == _trayWnd && idObject == 0 /*OBJID_WINDOW*/)
            {
                PostWatcherOnce(WM_APP_LAYOUT, ref _layoutPosted);
            }
        }

        private void TeardownSession()
        {
            RemoveTrayLocationHook();
            if (_watcherHwnd != IntPtr.Zero)
            {
                KillTimer(_watcherHwnd, (IntPtr)TimerIdAnim);
                KillTimer(_watcherHwnd, (IntPtr)TimerIdLayout);
                KillTimer(_watcherHwnd, (IntPtr)TimerIdLyricWake);
            }
            _animTimerRunning = false;

            DestroySurfaceSlot(_mediaSlot);
            DestroySurfaceSlot(_lyricsSlot);
            _mediaSlot = null;
            _lyricsSlot = null;

            ReleaseSharedDevice(_dev);
            _dev = null;
        }

        private static void DestroySurfaceSlot(SurfaceSlot slot)
        {
            if (slot == null) return;
            ReleaseSurfaceDeviceResources(slot);
            if (slot.Hwnd != IntPtr.Zero && IsWindow(slot.Hwnd))
            {
                SetWindowLongPtr(slot.Hwnd, GWLP_USERDATA, IntPtr.Zero);
                DestroyWindow(slot.Hwnd);
            }
            slot.Hwnd = IntPtr.Zero;
            if (slot.Handle.IsAllocated) slot.Handle.Free();
        }

        private static void DrainQuitMessages()
        {
            while (PeekMessage(out MSG m, IntPtr.Zero, 0x0012 /*WM_QUIT*/, 0x0012, 1 /*PM_REMOVE*/)) { }
        }

        private static void EnsureClassesRegistered()
        {
            lock (_classLock)
            {
                if (_classesRegistered) return;
                var hInst = GetModuleHandle(null);
                var wcSurf = new WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticSurfaceWndProc),
                    hInstance = hInst,
                    lpszClassName = SurfaceClassName,
                    hCursor = LoadCursor(IntPtr.Zero, (IntPtr)32512 /*IDC_ARROW*/),
                };
                RegisterClassEx(ref wcSurf);

                var wcWatch = new WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticWatcherWndProc),
                    hInstance = hInst,
                    lpszClassName = WatcherClassName,
                };
                RegisterClassEx(ref wcWatch);
                _classesRegistered = true;
            }
        }

        // ==================== Watcher WndProc（系統廣播、計時器、跨執行緒喚醒） ====================

        private static IntPtr WatcherWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                var ptr = GetWindowLongPtr(hwnd, GWLP_USERDATA);
                var self = ptr != IntPtr.Zero ? (MediaTaskbarWindow)GCHandle.FromIntPtr(ptr).Target : null;
                if (self != null)
                {
                    if (WM_TASKBARCREATED != 0 && msg == WM_TASKBARCREATED)
                    {
                        self._needReconnect = true;
                        PostQuitMessage(0);
                        return IntPtr.Zero;
                    }

                    switch (msg)
                    {
                        case WM_CLOSE:
                            PostQuitMessage(0);
                            return IntPtr.Zero;

                        case WM_SETTINGCHANGE:
                        {
                            string area = lParam != IntPtr.Zero ? Marshal.PtrToStringUni(lParam) : null;
                            if (string.Equals(area, "ImmersiveColorSet", StringComparison.OrdinalIgnoreCase))
                            {
                                self.RefreshSystemTheme();
                            }
                            self._animationsEnabled = ReadClientAreaAnimation();
                            if ((uint)wParam.ToInt64() == SPI_SETWORKAREA || string.IsNullOrEmpty(area))
                            {
                                self.UpdateLayoutAndSurfaces(initial: false);
                            }
                            self.RenderBothAndSyncTimer(force: true);
                            return IntPtr.Zero;
                        }

                        case WM_DISPLAYCHANGE:
                            self.UpdateLayoutAndSurfaces(initial: false);
                            self.RenderBothAndSyncTimer(force: true);
                            return IntPtr.Zero;

                        case WM_APP_DIRTY:
                            Interlocked.Exchange(ref self._dirtyPosted, 0);
                            self.RenderBothAndSyncTimer(force: false);
                            return IntPtr.Zero;

                        case WM_APP_SETTINGS:
                            Interlocked.Exchange(ref self._settingsPosted, 0);
                            self.ApplySettingsUpdate();
                            return IntPtr.Zero;

                        case WM_APP_LAYOUT:
                            Interlocked.Exchange(ref self._layoutPosted, 0);
                            self.UpdateLayoutAndSurfaces(initial: false);
                            self.RenderBothAndSyncTimer(force: false);
                            return IntPtr.Zero;

                        case WM_TIMER:
                        {
                            int id = wParam.ToInt32();
                            if (id == TimerIdAnim)
                            {
                                self.RenderAnimatedSlotsAndSyncTimer();
                            }
                            else if (id == TimerIdLyricWake)
                            {
                                KillTimer(hwnd, (IntPtr)TimerIdLyricWake);
                                self.RenderSlot(self._lyricsSlot, force: false, Stopwatch.GetTimestamp());
                                self.SyncAnimationTimer();
                            }
                            else if (id == TimerIdLayout)
                            {
                                self.OnLayoutHeartbeat();
                            }
                            return IntPtr.Zero;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("media-watcher-wndproc", $"MediaTaskbarWindow WatcherWndProc 例外: {ex.Message}");
            }
            return DefWindowProc(hwnd, msg, wParam, lParam);
        }

        // ==================== Surface WndProc（媒體 / 歌詞各自獨立 HWND 互動） ====================

        private static IntPtr SurfaceWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                var ptr = GetWindowLongPtr(hwnd, GWLP_USERDATA);
                var slot = ptr != IntPtr.Zero ? (SurfaceSlot)GCHandle.FromIntPtr(ptr).Target : null;
                if (slot?.Host != null)
                {
                    var host = slot.Host;
                    switch (msg)
                    {
                        case WM_MOUSEACTIVATE:
                            return (IntPtr)MA_NOACTIVATE;

                        case WM_DPICHANGED:
                            host.UpdateLayoutAndSurfaces(initial: false);
                            host.RenderBothAndSyncTimer(force: true);
                            return IntPtr.Zero;

                        case WM_MOUSEMOVE:
                        {
                            if (!slot.TrackingLeave)
                            {
                                var tme = new TRACKMOUSEEVENT
                                {
                                    cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
                                    dwFlags = TME_LEAVE,
                                    hwndTrack = hwnd,
                                };
                                TrackMouseEvent(ref tme);
                                slot.TrackingLeave = true;
                            }
                            int mx = (short)(lParam.ToInt64() & 0xFFFF);
                            int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                            float scale = slot.Dpi / (float)USER_DEFAULT_SCREEN_DPI;
                            host.OnSurfaceMouseMove(slot, mx / scale, my / scale);
                            return IntPtr.Zero;
                        }

                        case WM_MOUSELEAVE:
                            slot.TrackingLeave = false;
                            host.OnSurfaceMouseLeave(slot);
                            return IntPtr.Zero;

                        case WM_LBUTTONDOWN:
                        {
                            AllowSetForegroundWindow(ASFW_ANY);
                            int mx = (short)(lParam.ToInt64() & 0xFFFF);
                            int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                            float scale = slot.Dpi / (float)USER_DEFAULT_SCREEN_DPI;
                            host.OnSurfaceLeftDown(slot, mx / scale, my / scale);
                            return IntPtr.Zero;
                        }

                        case WM_LBUTTONUP:
                        {
                            int mx = (short)(lParam.ToInt64() & 0xFFFF);
                            int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                            float scale = slot.Dpi / (float)USER_DEFAULT_SCREEN_DPI;
                            host.OnSurfaceLeftUp(slot, mx / scale, my / scale);
                            return IntPtr.Zero;
                        }

                        case WM_CAPTURECHANGED:
                            host.ClearPressedState(slot);
                            return IntPtr.Zero;

                        case WM_RBUTTONUP:
                            if (GetCursorPos(out POINT pt))
                                host.RightClickRequested?.Invoke(pt.X, pt.Y);
                            return IntPtr.Zero;

                        case WM_DESTROY:
                        case WM_NCDESTROY:
                            return IntPtr.Zero;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("media-surf-wndproc", $"MediaTaskbarWindow SurfaceWndProc 例外: {ex.Message}");
            }
            return DefWindowProc(hwnd, msg, wParam, lParam);
        }

        private void OnLayoutHeartbeat()
        {
            if (_stopping || !_mediaEnabled
                || _trayWnd == IntPtr.Zero || !IsWindow(_trayWnd)
                || (_mediaSlot?.Hwnd != IntPtr.Zero && GetAncestor(_mediaSlot.Hwnd, 1) != _trayWnd)
                || (_lyricsSlot?.Hwnd != IntPtr.Zero && GetAncestor(_lyricsSlot.Hwnd, 1) != _trayWnd))
            {
                _needReconnect = true;
                PostQuitMessage(0);
                return;
            }

            if (_dev != null && _dev.DeviceLost)
                TryRecoverSharedDevice();

            RefreshSystemTheme();
            if (_isClassicalTaskbar)
            {
                SampleClassicalBackdrop(_mediaSlot);
                SampleClassicalBackdrop(_lyricsSlot);
            }

            UpdateLayoutAndSurfaces(initial: false);
            RenderBothAndSyncTimer(force: false);
        }

        private void ApplySettingsUpdate()
        {
            long now = Stopwatch.GetTimestamp();
            if (_controlsMode == MediaControlsDisplayMode.Always)
            {
                _controlsHidePending = false;
                StartControlsTransition(1f, 167, now);
            }
            else if (!_mediaHovered)
            {
                _controlsHidePending = false;
                StartControlsTransition(0f, 83, now);
            }

            _measuredMainText = "";
            _measuredTransText = "";
            if (_mediaSlot != null) _mediaSlot.LastRenderHash = 0;
            if (_lyricsSlot != null) _lyricsSlot.LastRenderHash = 0;

            UpdateLayoutAndSurfaces(initial: false);
            RenderBothAndSyncTimer(force: true);
        }

        private void RefreshSystemTheme()
        {
            bool light = TaskbarLayoutCoordinator.IsTaskbarLightSurface();
            if (light == _isLightTheme) return;
            _isLightTheme = light;
            if (_dev != null && !_dev.DeviceLost)
            {
                ApplyThemeBrushes(_mediaSlot, light);
                ApplyThemeBrushes(_lyricsSlot, light);
            }
            if (_mediaSlot != null) _mediaSlot.LastRenderHash = 0;
            if (_lyricsSlot != null) _lyricsSlot.LastRenderHash = 0;
        }

        // ==================== 指標互動（Hover / Pressed / Controls 167ms 入場 + 300ms 延遲離場） ====================

        private void OnSurfaceMouseMove(SurfaceSlot slot, float xDip, float yDip)
        {
            long now = Stopwatch.GetTimestamp();
            if (slot.Role == MediaBarSurfaceRole.Media)
            {
                bool wasHovered = _mediaHovered;
                int prevBtn = _hoverBtn;
                _mediaHovered = true;
                _controlsHidePending = false;

                if (!wasHovered)
                {
                    StartMediaHoverTransition(1f, 83, now);
                    if (_controlsMode == MediaControlsDisplayMode.OnHover && (_media.LatestSnapshot?.HasMedia == true))
                        StartControlsTransition(1f, 167, now);
                }

                if (_controlsReveal > 0.35f && (_media.LatestSnapshot?.HasMedia == true))
                {
                    _hoverBtn = Contains(_rcPrev, xDip, yDip) ? 0
                              : Contains(_rcPlay, xDip, yDip) ? 1
                              : Contains(_rcNext, xDip, yDip) ? 2 : -1;
                }
                else
                {
                    _hoverBtn = -1;
                }

                if (!wasHovered || prevBtn != _hoverBtn)
                {
                    RenderSlot(_mediaSlot, force: true, now);
                    SyncAnimationTimer();
                }
            }
            else
            {
                // 歌詞區僅作純粹顯示用途，不提供懸停按鈕高亮與左鍵點開浮窗
            }
        }

        private void OnSurfaceMouseLeave(SurfaceSlot slot)
        {
            long now = Stopwatch.GetTimestamp();
            if (slot.Role == MediaBarSurfaceRole.Media)
            {
                _mediaHovered = false;
                _mediaPressed = false;
                _hoverBtn = -1;
                _pressedBtn = -1;
                StartMediaHoverTransition(0f, 167, now);
                if (_controlsMode == MediaControlsDisplayMode.OnHover && _controlsReveal > 0.001f)
                {
                    // 移出先延遲 300 ms，再 opacity 1→0（83 ms）
                    int delayMs = _animationsEnabled ? 300 : 0;
                    if (delayMs == 0)
                    {
                        _controlsHidePending = false;
                        StartControlsTransition(0f, 0, now);
                    }
                    else
                    {
                        _controlsHidePending = true;
                        _controlsHideDelayUntilTicks = now + MsToTicks(delayMs);
                    }
                }
                RenderSlot(_mediaSlot, force: true, now);
                SyncAnimationTimer();
            }
        }

        private void OnSurfaceLeftDown(SurfaceSlot slot, float xDip, float yDip)
        {
            long now = Stopwatch.GetTimestamp();
            if (slot.Role == MediaBarSurfaceRole.Media)
            {
                _mediaPressed = true;
                _pressedBtn = (_controlsReveal > 0.35f && _media.LatestSnapshot?.HasMedia == true)
                    ? (Contains(_rcPrev, xDip, yDip) ? 0
                       : Contains(_rcPlay, xDip, yDip) ? 1
                       : Contains(_rcNext, xDip, yDip) ? 2 : -1)
                    : -1;
                RenderSlot(_mediaSlot, force: true, now);
            }
        }

        private void OnSurfaceLeftUp(SurfaceSlot slot, float xDip, float yDip)
        {
            long now = Stopwatch.GetTimestamp();
            if (slot.Role == MediaBarSurfaceRole.Media)
            {
                _mediaPressed = false;
                _pressedBtn = -1;
                RenderSlot(_mediaSlot, force: true, now);

                if (_controlsReveal > 0.35f && _media.LatestSnapshot?.HasMedia == true)
                {
                    if (Contains(_rcPrev, xDip, yDip)) { _media.PreviousTrack(); return; }
                    if (Contains(_rcPlay, xDip, yDip)) { _media.TogglePlayPause(); return; }
                    if (Contains(_rcNext, xDip, yDip)) { _media.NextTrack(); return; }
                }

                if (GetWindowRect(slot.Hwnd, out RECT ownRc))
                    ToggleFlyoutRequested?.Invoke(ownRc, MediaFlyoutOpenMode.Compact);
            }
        }

        private void ClearPressedState(SurfaceSlot slot)
        {
            long now = Stopwatch.GetTimestamp();
            if (slot.Role == MediaBarSurfaceRole.Media)
            {
                if (!_mediaPressed && _pressedBtn < 0) return;
                _mediaPressed = false;
                _pressedBtn = -1;
                RenderSlot(_mediaSlot, force: true, now);
            }
        }

        private void StartMediaHoverTransition(float target, int ms, long now)
        {
            _mediaHoverFrom = _mediaHoverAlpha;
            _mediaHoverTarget = target;
            _mediaHoverStartTicks = now;
            _mediaHoverDurationMs = _animationsEnabled ? ms : 0;
            if (_mediaHoverDurationMs == 0) _mediaHoverAlpha = target;
        }

        private void StartControlsTransition(float target, int ms, long now)
        {
            _controlsFrom = _controlsReveal;
            _controlsTarget = target;
            _controlsStartTicks = now;
            _controlsDurationMs = _animationsEnabled ? ms : 0;
            if (_controlsDurationMs == 0) _controlsReveal = target;
        }

        private void StartLyricSlotFade(float target, int ms, long now)
        {
            if (Math.Abs(_lyricSlotTarget - target) < 0.001f && _lyricSlotDurationMs > 0) return;
            _lyricSlotFrom = _lyricSlotAlpha;
            _lyricSlotTarget = target;
            _lyricSlotStartTicks = now;
            _lyricSlotDurationMs = _animationsEnabled ? ms : 0;
            if (_lyricSlotDurationMs == 0) _lyricSlotAlpha = target;
        }

        // ==================== 佈局、固定最大寬度 SwapChain 與無閃爍搬移 ====================

        private void UpdateLayoutAndSurfaces(bool initial)
        {
            if (_trayWnd == IntPtr.Zero || _dev == null || _mediaSlot == null || _lyricsSlot == null) return;

            var cfg = _getLayoutConfig();
            var sol = TaskbarLayoutCoordinator.Compute(_trayWnd, cfg);
            _taskbarHiddenOrFs = sol.Dpi == 0 || sol.TaskbarHiddenOrFullscreen;

            if (_taskbarHiddenOrFs)
            {
                HideSurface(_mediaSlot);
                HideSurface(_lyricsSlot);
                return;
            }

            HeightTier tier = ResolveHeightTier(sol.TaskbarHeightDip);
            EnsureTextFormats(_dev, tier, _isClassicalTaskbar);

            _lyricsFadedByCollision = sol.Lyrics.FadedByCollision;

            ApplyPlacementToSurface(_mediaSlot, sol.Media, sol.Dpi, sol.TaskbarHeightDip, _mediaEnabled, initial);
            ApplyPlacementToSurface(_lyricsSlot, sol.Lyrics, sol.Dpi, sol.TaskbarHeightDip, _lyricsEnabled, initial);
        }

        private void HideSurface(SurfaceSlot slot)
        {
            if (slot == null || slot.Hwnd == IntPtr.Zero) return;
            if (slot.WindowShown)
            {
                slot.WindowShown = false;
                SetWindowPos(slot.Hwnd, IntPtr.Zero, 0, 0, 1, 1, SWP_NOZORDER | SWP_NOACTIVATE | SWP_HIDEWINDOW);
            }
        }

        private void ApplyPlacementToSurface(
            SurfaceSlot slot,
            TaskbarLayoutCoordinator.SurfacePlacement place,
            uint dpi,
            float taskbarHeightDip,
            bool enabled,
            bool initial)
        {
            if (!enabled || !place.Visible)
            {
                HideSurface(slot);
                return;
            }

            float scale = dpi / (float)USER_DEFAULT_SCREEN_DPI;
            int targetW = Math.Max(2, place.WidthPx);
            int targetH = Math.Max(2, place.HeightPx);

            int maxDip = slot.Role == MediaBarSurfaceRole.Media
                ? TaskbarLayoutCoordinator.MaxMediaWidthDip
                : (TaskbarLayoutCoordinator.MaxLyricsWidthDip + (int)TaskbarLayoutCoordinator.LyricsPaddingHorizontalDip);
            int desiredSwapW = Math.Max(targetW, (int)Math.Ceiling(maxDip * scale));
            int desiredSwapH = targetH;

            bool needCreate = slot.SwapChain == null;
            bool needResizeSwap = !needCreate && (dpi != slot.Dpi || desiredSwapH != slot.SwapHeightPx || desiredSwapW > slot.SwapWidthPx);
            bool sizeChanged = targetW != slot.PhysicalWidth || targetH != slot.PhysicalHeight;
            bool posChanged = place.LeftPx != slot.LastPlaceLeft || place.TopPx != slot.LastPlaceTop || !slot.WindowShown;

            slot.Dpi = dpi;
            slot.PhysicalWidth = targetW;
            slot.PhysicalHeight = targetH;
            slot.LogicalWidth = targetW / scale;
            slot.LogicalHeight = targetH / scale;
            slot.TaskbarHeightDip = taskbarHeightDip;

            if (!_dev.DeviceLost)
            {
                if (needCreate)
                {
                    CreateSurfaceDeviceResources(_dev, slot, desiredSwapW, desiredSwapH, dpi);
                    ApplyThemeBrushes(slot, _isLightTheme);
                    if (slot.Role == MediaBarSurfaceRole.Media && _pendingCoverBytes != null && _pendingCoverBytes.Length > 0)
                        UploadCoverBitmap(slot, _pendingCoverBytes);
                    slot.LastRenderHash = 0;
                }
                else if (needResizeSwap)
                {
                    slot.D2dContext.Object.SetDpi(dpi, dpi);
                    ResizeSurfaceSwapChain(slot, desiredSwapW, desiredSwapH, dpi);
                    slot.LastRenderHash = 0;
                }
            }

            bool hiddenBySystem = slot.WindowShown && !IsWindowVisible(slot.Hwnd);
            bool buriedInZOrder = slot.WindowShown && !hiddenBySystem && IsBuriedBehindExplorerSibling(slot.Hwnd);

            if (initial || sizeChanged || posChanged || needResizeSwap || hiddenBySystem || buriedInZOrder)
            {
                bool wasShown = slot.WindowShown;
                // 關鍵防閃爍：先完成 Render → Present → DComp.Commit，再呼叫 SetWindowPos
                slot.LastRenderHash = 0;
                slot.WindowShown = true;
                RenderSlot(slot, force: true, Stopwatch.GetTimestamp());
                try { _dev.DComp?.Object?.Commit(); } catch { }

                slot.LastPlaceLeft = place.LeftPx;
                slot.LastPlaceTop = place.TopPx;
                bool keepZOrder = wasShown && !initial && !hiddenBySystem && !buriedInZOrder;
                uint flags = SWP_NOACTIVATE | SWP_SHOWWINDOW | (keepZOrder ? SWP_NOZORDER : 0u);
                SetWindowPos(slot.Hwnd, IntPtr.Zero, place.LeftPx, place.TopPx, targetW, targetH, flags);
            }
        }

        /// <summary>
        /// 檢查是否有任何非本程式之可見工作列兄弟視窗（例如 Win11 的 DesktopWindowContentBridge、Start、ReBarWindow32）
        /// 在全螢幕進出或開始功能表切換後被 Explorer 拉到本覆蓋層上方；忽略本程式自有的覆蓋層（FluentMonitor*）避免互搶 Z-order。
        /// </summary>
        private static bool IsBuriedBehindExplorerSibling(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            var sb = new System.Text.StringBuilder(64);
            int guard = 0;
            for (IntPtr prev = GetWindow(hwnd, GW_HWNDPREV); prev != IntPtr.Zero && guard < 32; prev = GetWindow(prev, GW_HWNDPREV), guard++)
            {
                if (!IsWindowVisible(prev)) continue;
                sb.Clear();
                int len = GetClassName(prev, sb, sb.Capacity);
                if (len > 0)
                {
                    string cls = sb.ToString(0, len);
                    if (cls.StartsWith("FluentMonitor", StringComparison.Ordinal))
                        continue;
                }
                return true;
            }
            return false;
        }

        // ==================== 繪製調度與 0 FPS 計時器管理 ====================

        private void RenderBothAndSyncTimer(bool force)
        {
            if (_taskbarHiddenOrFs || _dev == null || _dev.DeviceLost)
            {
                StopAnimTimer();
                return;
            }
            long now = Stopwatch.GetTimestamp();
            RenderSlot(_mediaSlot, force, now);
            RenderSlot(_lyricsSlot, force, now);
            SyncAnimationTimer();
        }

        private void RenderAnimatedSlotsAndSyncTimer()
        {
            if (_taskbarHiddenOrFs || _dev == null || _dev.DeviceLost)
            {
                StopAnimTimer();
                return;
            }
            long now = Stopwatch.GetTimestamp();
            if (_mediaNeedsAnim) RenderSlot(_mediaSlot, force: false, now);
            if (_lyricsNeedsAnim) RenderSlot(_lyricsSlot, force: false, now);
            SyncAnimationTimer();
        }

        private void RenderSlot(SurfaceSlot slot, bool force, long now)
        {
            if (slot == null || !slot.WindowShown || _dev == null || _dev.DeviceLost || slot.D2dContext == null)
                return;
            if (slot.Role == MediaBarSurfaceRole.Media)
                RenderMediaSlot(slot, force, now);
            else
                RenderLyricsSlot(slot, force, now);
        }

        private void SyncAnimationTimer()
        {
            if (_watcherHwnd == IntPtr.Zero) return;
            if (_taskbarHiddenOrFs || _dev == null || _dev.DeviceLost)
            {
                _mediaNeedsAnim = false;
                _lyricsNeedsAnim = false;
                StopAnimTimer();
                KillTimer(_watcherHwnd, (IntPtr)TimerIdLyricWake);
                return;
            }

            long now = Stopwatch.GetTimestamp();
            bool mediaShortAnim = false;
            bool mediaMarquee = false;
            bool lyricsShortAnim = false;
            bool lyricsMoving = false;

            if (_mediaSlot?.WindowShown == true)
            {
                if (IsTransitionActive(_mediaHoverAlpha, _mediaHoverTarget)) mediaShortAnim = true;
                if (IsTransitionActive(_controlsReveal, _controlsTarget)) mediaShortAnim = true;
                if (_controlsHidePending) mediaShortAnim = true;
                if (_mediaMarqueeMoving) mediaMarquee = true; // 曲名／歌手跑馬燈捲動中
            }

            int nextLineWakeMs = 0;
            if (_lyricsSlot?.WindowShown == true)
            {
                if (IsTransitionActive(_lyricSlotAlpha, _lyricSlotTarget)) lyricsShortAnim = true;
                if (_lineSwitching) lyricsShortAnim = true;

                var snap = _media.LatestSnapshot ?? MediaSnapshot.Empty;
                if (snap.HasMedia && snap.IsPlaying)
                {
                    var lyric = _media.GetCurrentLyricLine();
                    if (lyric.Status == LyricsStatus.Synced)
                    {
                        float slotW = Math.Max(10f, _lyricsSlot.LogicalWidth - TaskbarLayoutCoordinator.LyricsPaddingHorizontalDip);
                        bool hasBi = _bilingualEnabled && ResolveHeightTier(_lyricsSlot.TaskbarHeightDip) == HeightTier.Standard && !string.IsNullOrEmpty(_activeLyricTrans);
                        if (_lyricSlotAlpha > 0.01f && (_measuredMainWidth > slotW + 1f || (hasBi && _measuredTransWidth > slotW + 1f)))
                        {
                            lyricsMoving = true;
                        }
                        else if (lyric.RemainingMs > 0)
                        {
                            nextLineWakeMs = Math.Clamp(lyric.RemainingMs + 12, 40, 1000);
                        }
                        else
                        {
                            nextLineWakeMs = 400;
                        }
                    }
                }

                // 暫停中且尚未進入待機動畫：預約單次喚醒，在暫停滿 LyricPauseToIdleSec 秒時自動淡入待機顏文字
                if (!_lyricsFadedByCollision && snap.HasMedia && !snap.IsPlaying && _lyricPausedSinceTicks > 0 && _lyricSlotAlpha >= 0.995f)
                {
                    double remainMs = LyricPauseToIdleSec * 1000.0 - (now - _lyricPausedSinceTicks) * 1000.0 / Stopwatch.Frequency;
                    if (remainMs > 0.0)
                    {
                        int wakeMs = Math.Clamp((int)Math.Ceiling(remainMs) + 20, 40, 6000);
                        nextLineWakeMs = nextLineWakeMs > 0 ? Math.Min(nextLineWakeMs, wakeMs) : wakeMs;
                    }
                    else
                    {
                        nextLineWakeMs = 40;
                    }
                }

                // 空歌詞待機顏文字動畫：低頻喚醒（播放中 ~550ms、待機 ~850ms），不啟用高頻計時器
                if (_animationsEnabled && !_lyricsFadedByCollision && _lyricSlotAlpha < 0.995f)
                {
                    int kaomojiWakeMs = (snap.HasMedia && snap.IsPlaying) ? KaomojiPlayingFrameMs : KaomojiIdleFrameMs;
                    nextLineWakeMs = nextLineWakeMs > 0 ? Math.Min(nextLineWakeMs, kaomojiWakeMs) : kaomojiWakeMs;
                }
            }

            _mediaNeedsAnim = mediaShortAnim || mediaMarquee;
            _lyricsNeedsAnim = lyricsShortAnim || lyricsMoving;

            // 短過渡（懸停／控制鈕／換句 83–167ms）維持 60 FPS (16ms)；常態長距離跑馬燈降為 30 FPS (33ms) 砍半喚醒
            uint desiredInterval = (mediaShortAnim || lyricsShortAnim) ? 16u
                                 : (mediaMarquee || lyricsMoving) ? 33u : 0u;

            if (desiredInterval > 0u)
            {
                if (!_animTimerRunning || _animTimerIntervalMs != desiredInterval)
                {
                    SetTimer(_watcherHwnd, (IntPtr)TimerIdAnim, desiredInterval, IntPtr.Zero);
                    _animTimerRunning = true;
                    _animTimerIntervalMs = desiredInterval;
                }
                if (_lyricsNeedsAnim)
                    KillTimer(_watcherHwnd, (IntPtr)TimerIdLyricWake);
                else if (nextLineWakeMs > 0)
                    SetTimer(_watcherHwnd, (IntPtr)TimerIdLyricWake, (uint)nextLineWakeMs, IntPtr.Zero);
            }
            else
            {
                StopAnimTimer();
                if (!lyricsMoving && nextLineWakeMs > 0)
                    SetTimer(_watcherHwnd, (IntPtr)TimerIdLyricWake, (uint)nextLineWakeMs, IntPtr.Zero);
                else
                    KillTimer(_watcherHwnd, (IntPtr)TimerIdLyricWake);
            }
        }

        private void StopAnimTimer()
        {
            if (_animTimerRunning && _watcherHwnd != IntPtr.Zero)
            {
                KillTimer(_watcherHwnd, (IntPtr)TimerIdAnim);
                _animTimerRunning = false;
                _animTimerIntervalMs = 0u;
            }
        }

        private static bool IsTransitionActive(float cur, float target) => Math.Abs(cur - target) > 0.004f;

        // ==================== 媒體區繪製（第二部分像素級規格） ====================

        private void RenderMediaSlot(SurfaceSlot s, bool force, long now)
        {
            var snap = _media.LatestSnapshot ?? MediaSnapshot.Empty;
            float scale = s.Dpi / (float)USER_DEFAULT_SCREEN_DPI;
            HeightTier tier = ResolveHeightTier(s.TaskbarHeightDip);

            // 1. 推進 Hover 底框過渡（83ms 淡入 / 167ms 淡出 linear）
            if (AdvanceLinear(ref _mediaHoverAlpha, _mediaHoverFrom, _mediaHoverTarget, _mediaHoverStartTicks, _mediaHoverDurationMs, now))
                force = true;

            // 2. 推進 OnHover 控制鈕（移出先延遲 300ms 再 83ms 淡出；移入 167ms cubic-bezier(0,0,0,1)）
            if (!snap.HasMedia)
            {
                _controlsHidePending = false;
                if (_controlsReveal > 0.001f || _controlsTarget > 0.001f)
                {
                    _controlsReveal = _controlsFrom = _controlsTarget = 0f;
                    force = true;
                }
            }
            else
            {
                if (_controlsHidePending && now >= _controlsHideDelayUntilTicks)
                {
                    _controlsHidePending = false;
                    StartControlsTransition(0f, 83, now);
                    force = true;
                }

                if (_controlsMode == MediaControlsDisplayMode.Always && _controlsTarget < 0.99f)
                {
                    _controlsHidePending = false;
                    StartControlsTransition(1f, 0, now);
                }

                bool revealing = _controlsTarget > _controlsFrom;
                if (AdvanceEased(ref _controlsReveal, _controlsFrom, _controlsTarget, _controlsStartTicks, _controlsDurationMs, now, easeOut: revealing))
                    force = true;
            }

            // 3. 封面僅於 CoverArtKey 變動時上傳
            string snapCoverKey = snap.HasMedia ? (snap.CoverArtKey ?? "") : "";
            if (snapCoverKey != _coverKey)
            {
                _coverKey = snapCoverKey;
                _pendingCoverBytes = snap.HasMedia ? snap.CoverArtBytes : null;
                UploadCoverBitmap(s, _pendingCoverBytes);
                force = true;
            }

            // 4. 跑馬燈評估须在 hash 闸门之前：先算文字區寬度（與下方繪製區同一公式），
            //    再 EvaluateMediaMarquee 更新 _mediaMarqueeMoving／偏移，否则闸门会在偏移
            //    凍結於 0 時提前 return，捲動永遠無法起步（與歌詞槽 anyMoving 繞過同源）。
            float preW = s.LogicalWidth;
            float preCoverSz = tier == HeightTier.Standard ? 32f : tier == HeightTier.Compact ? 24f : 20f;
            float preTextLeft = 8f + preCoverSz + 8f;
            bool preShowControls = snap.HasMedia && _controlsReveal > 0.01f;
            float preTextAreaW = preShowControls
                ? Math.Max(16f, (preW - MediaCtrlRightPad - MediaCtrlW) - preTextLeft)
                : Math.Max(16f, preW - preTextLeft - 8f);
            EvaluateMediaMarquee(snap, tier, preTextAreaW, now);

            var hc = new HashCode();
            hc.Add(snap.HasMedia);
            hc.Add(snap.IsPlaying);
            hc.Add(snap.Title);
            hc.Add(snap.Artist);
            hc.Add(snap.SourceDisplayName);
            hc.Add(_coverKey);
            hc.Add(_mediaPressed);
            hc.Add(_hoverBtn);
            hc.Add(_pressedBtn);
            hc.Add((int)Math.Round(_mediaHoverAlpha * 255f));
            hc.Add((int)Math.Round(_controlsReveal * 255f));
            hc.Add(_isLightTheme);
            hc.Add(tier);
            hc.Add(s.PhysicalWidth);
            hc.Add(s.PhysicalHeight);
            hc.Add(s.LastBackdropColor);
            int stateHash = hc.ToHashCode();

            if (!force && !_mediaMarqueeMoving && stateHash == s.LastRenderHash) return;
            s.LastRenderHash = stateHash;

            // 預烘焙超寬跑馬燈文字條（切歌／主題／DPI 變動時光柵化一次，捲動每幀僅 DrawBitmap）
            if (snap.HasMedia && tier != HeightTier.Mini)
            {
                float preLh = tier == HeightTier.Standard ? 16f : 14f;
                string tText = snap.Title ?? "";
                string aText = string.IsNullOrEmpty(snap.Artist) ? (snap.SourceDisplayName ?? "") : snap.Artist;
                if (_mediaTitleOverflow && !string.IsNullOrEmpty(tText))
                    EnsureTextStrip(s, ref s.MediaTitleStrip, $"mt|{tText}|{(int)tier}|{_isLightTheme}|{s.Dpi}",
                        _dev.TitleScrollFormat, tText, _measuredMediaTitleWidth, preLh, s.PrimaryBrush, enableColorFont: false);
                if (_mediaArtistOverflow && !string.IsNullOrEmpty(aText))
                    EnsureTextStrip(s, ref s.MediaArtistStrip, $"ma|{aText}|{(int)tier}|{_isLightTheme}|{s.Dpi}",
                        _dev.ArtistScrollFormat, aText, _measuredMediaArtistWidth, preLh, s.SecondaryBrush, enableColorFont: false);
            }

            var ctx = s.D2dContext;
            float w = s.LogicalWidth;
            float h = s.LogicalHeight;

            ctx.BeginDraw();
            ctx.Clear();

            if (_isClassicalTaskbar && s.BackdropBrush != null)
                ctx.FillRectangle(new D2D_RECT_F { left = 0, top = 0, right = w, bottom = h }, s.BackdropBrush);

            // Hover / Pressed 框：寬 = 區塊寬、高 = H-8、上下各 4、圓角 4
            // 底框套水平漸變透明度遮罩（兩緣漸隱），讓懸停高亮帶漸層感、不那麼生硬地蓋滿整塊
            float frameTop = Math.Min(4f, Math.Max(0f, (h - 20f) / 2f));
            float frameBottom = h - frameTop;
            if ((_mediaHoverAlpha > 0.005f || _mediaPressed) && _hoverBtn < 0)
            {
                if (!_mediaPressed)
                    SetHoverAlphaBrush(s.AnimHoverBrush, _isLightTheme, _mediaHoverAlpha);

                var bgRounded = new D2D1_ROUNDED_RECT
                {
                    rect = new D2D_RECT_F { left = 0f, top = frameTop, right = w, bottom = frameBottom },
                    radiusX = 4f,
                    radiusY = 4f,
                };
                EnsureHoverGradientMask(s, w);
                using var bgGeom = _dev.D2dFactory.CreateRoundedRectangleGeometry(bgRounded);
                IntPtr bgGeomPtr = Marshal.GetComInterfaceForObject<ID2D1RoundedRectangleGeometry, ID2D1Geometry>(bgGeom.Object);
                IntPtr bgMaskPtr = s.HoverGradientMask != null
                    ? Marshal.GetComInterfaceForObject<ID2D1LinearGradientBrush, ID2D1Brush>(s.HoverGradientMask.Object)
                    : IntPtr.Zero;
                try
                {
                    var bgLayer = new D2D1_LAYER_PARAMETERS1
                    {
                        contentBounds = bgRounded.rect,
                        geometricMask = bgGeomPtr,
                        maskAntialiasMode = D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_PER_PRIMITIVE,
                        maskTransform = D2D_MATRIX_3X2_F.Identity(),
                        opacity = 1f,
                        opacityBrush = bgMaskPtr,
                        layerOptions = D2D1_LAYER_OPTIONS1.D2D1_LAYER_OPTIONS1_NONE,
                    };
                    ctx.Object.PushLayer(ref bgLayer, null);
                    ctx.FillRoundedRectangle(bgRounded, _mediaPressed ? s.SubtlePressedBrush : s.AnimHoverBrush);
                    ctx.Object.PopLayer();
                }
                finally
                {
                    if (bgMaskPtr != IntPtr.Zero) Marshal.Release(bgMaskPtr);
                    if (bgGeomPtr != IntPtr.Zero) Marshal.Release(bgGeomPtr);
                }
            }

            // 封面尺寸依高度分級：Standard 32 / Compact 24 / Mini 20
            float coverSz = tier == HeightTier.Standard ? 32f : tier == HeightTier.Compact ? 24f : 20f;
            float x = 8f;
            float artTop = SnapDip((h - coverSz) / 2f, scale);
            var artRc = new D2D_RECT_F { left = x, top = artTop, right = x + coverSz, bottom = artTop + coverSz };
            var artRound = new D2D1_ROUNDED_RECT { rect = artRc, radiusX = 4f, radiusY = 4f };

            if (snap.HasMedia && s.CoverD2dBitmap != null)
            {
                // 封面已於 UploadCoverBitmap 一次性預烘焙抗鋸齒圓角透明邊緣，免去每幀 CreateRoundedRectangleGeometry + PushLayer
                ctx.DrawBitmap(s.CoverD2dBitmap, 1f, D2D1_BITMAP_INTERPOLATION_MODE.D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, artRc);
                // 1 px 內描邊（Divider 色）
                var insetRc = new D2D1_ROUNDED_RECT
                {
                    rect = new D2D_RECT_F { left = artRc.left + 0.5f, top = artRc.top + 0.5f, right = artRc.right - 0.5f, bottom = artRc.bottom - 0.5f },
                    radiusX = 3.5f,
                    radiusY = 3.5f,
                };
                ctx.DrawRoundedRectangle(insetRc, s.DividerBrush, 1f);
            }
            else
            {
                // 無媒體或無封面佔位：Subtle Hover 填色、圓角 4、置中 E8D6 16px Tertiary
                ctx.FillRoundedRectangle(artRound, s.SubtleHoverBrush);
                DrawSingleText(ctx, _dev.DWriteFactory, _dev.CoverGlyphFormat, "\uE8D6", artRc, s.TertiaryBrush, scale);
                if (snap.HasMedia)
                {
                    var insetRc = new D2D1_ROUNDED_RECT
                    {
                        rect = new D2D_RECT_F { left = artRc.left + 0.5f, top = artRc.top + 0.5f, right = artRc.right - 0.5f, bottom = artRc.bottom - 0.5f },
                        radiusX = 3.5f,
                        radiusY = 3.5f,
                    };
                    ctx.DrawRoundedRectangle(insetRc, s.DividerBrush, 1f);
                }
            }

            float textLeft = x + coverSz + 8f;
            float baseTextW = Math.Max(16f, w - textLeft - 8f);

            // 控制鈕：各 24×26、gap 0、右 padding 4 → 總寬 72 DIP（較緊湊，避免過度壓縮歌名／歌手）
            bool showControls = snap.HasMedia && _controlsReveal > 0.01f;
            float textAreaW = showControls
                ? Math.Max(16f, (w - MediaCtrlRightPad - MediaCtrlW) - textLeft)
                : baseTextW;

            if (!snap.HasMedia)
            {
                // 無媒體：單行「未播放媒體」12px/400 Tertiary 垂直置中，控制鈕全隱藏
                var idleRc = new D2D_RECT_F { left = textLeft, top = 0f, right = textLeft + baseTextW, bottom = h };
                DrawSingleText(ctx, _dev.DWriteFactory, _dev.IdleTextFormat, Loc.T("media.idle"), idleRc, s.TertiaryBrush, scale);
                _rcPrev = _rcPlay = _rcNext = default;
            }
            else
            {
                string titleText = snap.Title ?? "";
                string artistText = string.IsNullOrEmpty(snap.Artist) ? (snap.SourceDisplayName ?? "") : snap.Artist;

                if (tier == HeightTier.Mini)
                {
                    if (_mediaTitleOverflow)
                    {
                        DrawMiniMediaMarquee(ctx, s, textLeft, textAreaW, h, titleText, artistText, showControls, scale);
                    }
                    else
                    {
                        var miniRc = new D2D_RECT_F { left = textLeft, top = 0f, right = textLeft + textAreaW, bottom = h };
                        WithMediaFadeLayer(ctx, s, miniRc, fadeLeft: false, fadeRight: showControls && textAreaW > 20f, () =>
                            DrawMiniMediaLine(ctx, s, textLeft, textAreaW, h, titleText, artistText, scale));
                    }
                }
                else
                {
                    // 標準級：16+16=32（與 32×32 封面上下緣對齊）；緊湊級：14+14=28
                    float titleLh = tier == HeightTier.Standard ? 16f : 14f;
                    float artistLh = tier == HeightTier.Standard ? 16f : 14f;

                    if (string.IsNullOrEmpty(artistText))
                    {
                        float singleTop = SnapDip((h - titleLh) / 2f, scale);
                        DrawMediaTextLine(ctx, s, textLeft, singleTop, textAreaW, titleLh, titleText,
                            _dev.TitleFormat, _dev.TitleScrollFormat, _measuredMediaTitleWidth,
                            _mediaTitleOverflow, (float)_mediaTitleMarquee.LastOffsetDip, showControls, s.PrimaryBrush, s.MediaTitleStrip, scale);
                    }
                    else
                    {
                        float totalH = titleLh + artistLh;
                        float topY = SnapDip((h - totalH) / 2f, scale);
                        DrawMediaTextLine(ctx, s, textLeft, topY, textAreaW, titleLh, titleText,
                            _dev.TitleFormat, _dev.TitleScrollFormat, _measuredMediaTitleWidth,
                            _mediaTitleOverflow, (float)_mediaTitleMarquee.LastOffsetDip, showControls, s.PrimaryBrush, s.MediaTitleStrip, scale);
                        DrawMediaTextLine(ctx, s, textLeft, topY + titleLh, textAreaW, artistLh, artistText,
                            _dev.ArtistFormat, _dev.ArtistScrollFormat, _measuredMediaArtistWidth,
                            _mediaArtistOverflow, (float)_mediaArtistMarquee.LastOffsetDip, showControls, s.SecondaryBrush, s.MediaArtistStrip, scale);
                    }
                }

                if (showControls)
                {
                    float slideX = (1f - _controlsReveal) * 4f; // translateX +4 → 0
                    float bx = w - MediaCtrlRightPad - MediaCtrlW + slideX;
                    float btnTop = SnapDip((h - MediaCtrlBtnH) / 2f, scale);
                    _rcPrev = new D2D_RECT_F { left = bx, top = btnTop, right = bx + MediaCtrlBtnW, bottom = btnTop + MediaCtrlBtnH };
                    _rcPlay = new D2D_RECT_F { left = bx + MediaCtrlBtnW, top = btnTop, right = bx + MediaCtrlBtnW * 2f, bottom = btnTop + MediaCtrlBtnH };
                    _rcNext = new D2D_RECT_F { left = bx + MediaCtrlBtnW * 2f, top = btnTop, right = bx + MediaCtrlBtnW * 3f, bottom = btnTop + MediaCtrlBtnH };

                    SetPrimaryAlphaBrush(s.BtnGlyphBrush, _isLightTheme, _controlsReveal);
                    DrawControlGlyph(ctx, s, _rcPrev, "\uE892", _hoverBtn == 0, _pressedBtn == 0, scale);
                    DrawControlGlyph(ctx, s, _rcPlay, snap.IsPlaying ? "\uE769" : "\uE768", _hoverBtn == 1, _pressedBtn == 1, scale);
                    DrawControlGlyph(ctx, s, _rcNext, "\uE893", _hoverBtn == 2, _pressedBtn == 2, scale);
                }
                else
                {
                    _rcPrev = _rcPlay = _rcNext = default;
                }
            }

            PresentSurface(s);
        }

        private void DrawMiniMediaLine(
            IComObject<ID2D1DeviceContext> ctx,
            SurfaceSlot s,
            float left,
            float width,
            float h,
            string title,
            string artist,
            float scale)
        {
            var fullRc = new D2D_RECT_F { left = left, top = 0f, right = left + width, bottom = h };
            if (string.IsNullOrEmpty(artist))
            {
                DrawSingleText(ctx, _dev.DWriteFactory, _dev.MiniBoldFormat, title, fullRc, s.PrimaryBrush, scale);
                return;
            }

            float titleW = MeasureWidth(_dev.DWriteFactory, _dev.MiniBoldFormat, title);
            if (titleW >= width - 12f)
            {
                DrawSingleText(ctx, _dev.DWriteFactory, _dev.MiniBoldFormat, title, fullRc, s.PrimaryBrush, scale);
                return;
            }

            var rcTitle = new D2D_RECT_F { left = left, top = 0f, right = left + Math.Min(width, titleW + 2f), bottom = h };
            var rcSub = new D2D_RECT_F { left = left + titleW, top = 0f, right = left + width, bottom = h };
            DrawSingleText(ctx, _dev.DWriteFactory, _dev.MiniBoldFormat, title, rcTitle, s.PrimaryBrush, scale);
            DrawSingleText(ctx, _dev.DWriteFactory, _dev.MiniSubFormat, " · " + artist, rcSub, s.SecondaryBrush, scale);
        }

        // ==================== 媒體區控制鈕規格與曲名／歌手跑馬燈 ====================
        // 超寬時各行獨立以固定速度水平捲動完整文字（無省略號截斷）；換曲重設、暫停凍結、
        // 播放循環捲動，懸停縮窄文字區時不打斷已在捲動的長標題。

        private const float MediaCtrlBtnW = 24f;
        private const float MediaCtrlBtnH = 26f;
        private const float MediaCtrlW = MediaCtrlBtnW * 3f; // 72 DIP
        private const float MediaCtrlRightPad = 4f;

        private const double MediaMarqueeSpeedDipPerSec = 36.0;  // 捲動速度
        private const double MediaMarqueeStartPauseSec = 1.5;    // 起始停頓
        private const double MediaMarqueeLoopGapDip = 48.0;      // 首尾間距

        private void ResetMediaMarquee(long nowTicks, bool isPlaying = false)
        {
            _mediaTitleMarquee.Reset(nowTicks, isPlaying);
            _mediaArtistMarquee.Reset(nowTicks, isPlaying);
            _mediaTitleOverflow = false;
            _mediaArtistOverflow = false;
            _mediaMarqueeMoving = false;
            _mediaMarqueeKey = "";
            _measuredMediaTitleText = null;
            _measuredMediaArtistText = null;
            _measuredMediaMiniText = null;
        }

        private void EvaluateMediaMarquee(MediaSnapshot snap, HeightTier tier, float textAreaW, long nowTicks)
        {
            string title = snap.HasMedia ? (snap.Title ?? "") : "";
            string artist = snap.HasMedia
                ? (string.IsNullOrEmpty(snap.Artist) ? (snap.SourceDisplayName ?? "") : snap.Artist)
                : "";

            // 僅於換曲、高度層級或捲動模式變動時重設（不含 textAreaW，避免懸停浮現控制鈕時把已捲動的文字拉回 0）
            LyricsScrollMode mediaMode = _mediaScrollMode;
            string key = snap.HasMedia ? $"{title}\u001f{artist}\u001f{(int)tier}\u001f{(int)mediaMode}" : "";
            if (key != _mediaMarqueeKey)
            {
                ResetMediaMarquee(nowTicks, snap.IsPlaying);
                _mediaMarqueeKey = key;
            }

            if (!snap.HasMedia || textAreaW <= 1f)
            {
                _mediaTitleOverflow = false;
                _mediaArtistOverflow = false;
                _mediaMarqueeMoving = false;
                return;
            }

            if (tier == HeightTier.Mini)
            {
                string miniSub = string.IsNullOrEmpty(artist) ? "" : " · " + artist;
                MeasureCached(_dev.DWriteFactory, _dev.MiniBoldScrollFormat, title, ref _measuredMediaTitleText, ref _measuredMediaTitleWidth);
                MeasureCached(_dev.DWriteFactory, _dev.MiniSubScrollFormat, miniSub, ref _measuredMediaMiniText, ref _measuredMediaMiniWidth);

                float miniW = _measuredMediaTitleWidth + _measuredMediaMiniWidth;
                _mediaTitleMarquee.EvaluateMedia(nowTicks, snap.IsPlaying, miniW, textAreaW, mediaMode,
                    MediaMarqueeSpeedDipPerSec, MediaMarqueeStartPauseSec, MediaMarqueeLoopGapDip,
                    out bool moving, out bool overflow);
                _mediaTitleOverflow = overflow;
                _mediaArtistOverflow = false;
                _mediaMarqueeMoving = moving;
            }
            else
            {
                MeasureCached(_dev.DWriteFactory, _dev.TitleScrollFormat, title, ref _measuredMediaTitleText, ref _measuredMediaTitleWidth);
                MeasureCached(_dev.DWriteFactory, _dev.ArtistScrollFormat, artist, ref _measuredMediaArtistText, ref _measuredMediaArtistWidth);

                _mediaTitleMarquee.EvaluateMedia(nowTicks, snap.IsPlaying, _measuredMediaTitleWidth, textAreaW, mediaMode,
                    MediaMarqueeSpeedDipPerSec, MediaMarqueeStartPauseSec, MediaMarqueeLoopGapDip,
                    out bool titleMoving, out bool titleOverflow);
                _mediaArtistMarquee.EvaluateMedia(nowTicks, snap.IsPlaying, _measuredMediaArtistWidth, textAreaW, mediaMode,
                    MediaMarqueeSpeedDipPerSec, MediaMarqueeStartPauseSec, MediaMarqueeLoopGapDip,
                    out bool artistMoving, out bool artistOverflow);

                _mediaTitleOverflow = titleOverflow;
                _mediaArtistOverflow = artistOverflow;
                _mediaMarqueeMoving = titleMoving || artistMoving;
            }
        }

        private void WithMediaFadeLayer(
            IComObject<ID2D1DeviceContext> ctx,
            SurfaceSlot s,
            D2D_RECT_F bounds,
            bool fadeLeft,
            bool fadeRight,
            Action draw)
        {
            float width = bounds.right - bounds.left;
            IntPtr maskPtr = IntPtr.Zero;
            if (width > 20f)
            {
                if (fadeLeft && fadeRight)
                {
                    EnsureEdgeFadeMask(s, bounds.left, width);
                    if (s.EdgeFadeMask != null)
                        maskPtr = Marshal.GetComInterfaceForObject<ID2D1LinearGradientBrush, ID2D1Brush>(s.EdgeFadeMask.Object);
                }
                else if (fadeRight)
                {
                    EnsureRightFadeMask(s, bounds.left, width);
                    if (s.RightFadeMask != null)
                        maskPtr = Marshal.GetComInterfaceForObject<ID2D1LinearGradientBrush, ID2D1Brush>(s.RightFadeMask.Object);
                }
            }

            try
            {
                if (maskPtr != IntPtr.Zero)
                {
                    var layerParams = new D2D1_LAYER_PARAMETERS1
                    {
                        contentBounds = bounds,
                        geometricMask = IntPtr.Zero,
                        maskAntialiasMode = D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_ALIASED,
                        maskTransform = D2D_MATRIX_3X2_F.Identity(),
                        opacity = 1f,
                        opacityBrush = maskPtr,
                        layerOptions = D2D1_LAYER_OPTIONS1.D2D1_LAYER_OPTIONS1_NONE,
                    };
                    ctx.Object.PushLayer(ref layerParams, null);
                }

                draw();

                if (maskPtr != IntPtr.Zero)
                    ctx.Object.PopLayer();
            }
            finally
            {
                if (maskPtr != IntPtr.Zero) Marshal.Release(maskPtr);
            }
        }

        private void DrawMediaTextLine(
            IComObject<ID2D1DeviceContext> ctx,
            SurfaceSlot s,
            float left,
            float top,
            float width,
            float lineH,
            string text,
            IComObject<IDWriteTextFormat> staticFormat,
            IComObject<IDWriteTextFormat> scrollFormat,
            float textW,
            bool overflow,
            float offset,
            bool showControls,
            IComObject<ID2D1Brush> brush,
            CachedTextStrip cachedStrip,
            float scale)
        {
            if (string.IsNullOrEmpty(text)) return;
            var bounds = new D2D_RECT_F { left = left, top = top, right = left + width, bottom = top + lineH };
            bool fadeLeft = overflow && offset > 0.5f;
            bool fadeRight = showControls || overflow;

            WithMediaFadeLayer(ctx, s, bounds, fadeLeft, fadeRight, () =>
            {
                if (!overflow)
                {
                    DrawSingleText(ctx, _dev.DWriteFactory, staticFormat, text, bounds, brush, scale);
                    return;
                }

                float snappedOff = SnapDip(offset, scale);
                ctx.Object.PushAxisAlignedClip(ref bounds, D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_ALIASED);
                try
                {
                    float cycleW = textW + (float)MediaMarqueeLoopGapDip;
                    int copies = _mediaScrollMode == LyricsScrollMode.Loop ? 2 : 1;
                    for (int copy = 0; copy < copies; copy++)
                    {
                        float x = left - snappedOff + copy * cycleW;
                        if (x > left + width || x + textW < left) continue;
                        if (cachedStrip?.Bitmap != null)
                        {
                            var dst = new D2D_RECT_F { left = x, top = top, right = x + cachedStrip.LogicalWidth, bottom = top + cachedStrip.LogicalHeight };
                            var src = new D2D_RECT_F { left = 0f, top = 0f, right = cachedStrip.LogicalWidth, bottom = cachedStrip.LogicalHeight };
                            ctx.DrawBitmap(cachedStrip.Bitmap, 1f, D2D1_BITMAP_INTERPOLATION_MODE.D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, dst, src);
                        }
                        else
                        {
                            DrawSingleText(ctx, _dev.DWriteFactory, scrollFormat, text,
                                new D2D_RECT_F { left = x, top = top, right = x + textW + 2f, bottom = top + lineH }, brush, scale);
                        }
                    }
                }
                finally
                {
                    ctx.Object.PopAxisAlignedClip();
                }
            });
        }

        private void DrawMiniMediaMarquee(
            IComObject<ID2D1DeviceContext> ctx,
            SurfaceSlot s,
            float left,
            float width,
            float h,
            string title,
            string artist,
            bool showControls,
            float scale)
        {
            float offset = (float)_mediaTitleMarquee.LastOffsetDip;
            var bounds = new D2D_RECT_F { left = left, top = 0f, right = left + width, bottom = h };
            WithMediaFadeLayer(ctx, s, bounds, fadeLeft: offset > 0.5f, fadeRight: true, () =>
            {
                ctx.Object.PushAxisAlignedClip(ref bounds, D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_ALIASED);
                try
                {
                    string miniSub = string.IsNullOrEmpty(artist) ? "" : " · " + artist;
                    float titleW = _measuredMediaTitleWidth;
                    float subW = _measuredMediaMiniWidth;
                    float cycleW = titleW + subW + (float)MediaMarqueeLoopGapDip;
                    float lineH = 12f;
                    float topY = SnapDip((h - lineH) / 2f, scale);

                    int copies = _mediaScrollMode == LyricsScrollMode.Loop ? 2 : 1;
                    for (int copy = 0; copy < copies; copy++)
                    {
                        float x = left - offset + copy * cycleW;
                        if (x > left + width || x + titleW + subW < left) continue;
                        DrawSingleText(ctx, _dev.DWriteFactory, _dev.MiniBoldScrollFormat, title,
                            new D2D_RECT_F { left = x, top = topY, right = x + titleW + 2f, bottom = topY + lineH }, s.PrimaryBrush, scale);
                        if (subW > 0)
                            DrawSingleText(ctx, _dev.DWriteFactory, _dev.MiniSubScrollFormat, miniSub,
                                new D2D_RECT_F { left = x + titleW, top = topY, right = x + titleW + subW + 2f, bottom = topY + lineH }, s.SecondaryBrush, scale);
                    }
                }
                finally
                {
                    ctx.Object.PopAxisAlignedClip();
                }
            });
        }

        // ==================== 歌詞區繪製（第二部分像素級規格） ====================

        private void RenderLyricsSlot(SurfaceSlot s, bool force, long now)
        {
            var snap = _media.LatestSnapshot ?? MediaSnapshot.Empty;
            var lyric = _media.GetCurrentLyricLine();
            float scale = s.Dpi / (float)USER_DEFAULT_SCREEN_DPI;
            HeightTier tier = ResolveHeightTier(s.TaskbarHeightDip);

            // 1. 判定歌詞可見性（無歌詞／純音樂／碰撞暫隱／暫停超過 5 秒 → 250ms 淡出歌詞並切入待機顏文字）
            bool pausedToIdle = false;
            if (snap.HasMedia && !snap.IsPlaying)
            {
                if (_lyricPausedSinceTicks == 0)
                    _lyricPausedSinceTicks = now;
                double pausedSec = (now - _lyricPausedSinceTicks) / (double)Stopwatch.Frequency;
                pausedToIdle = pausedSec >= LyricPauseToIdleSec;
            }
            else
            {
                _lyricPausedSinceTicks = 0;
            }

            string lyricText = (lyric.Text ?? "").Trim();
            bool allowBilingual = _bilingualEnabled && tier == HeightTier.Standard;
            string lyricTrans = allowBilingual ? (lyric.Translation ?? "").Trim() : "";
            bool hasVisibleLyric = !_lyricsFadedByCollision
                && snap.HasMedia
                && !pausedToIdle
                && lyric.Status == LyricsStatus.Synced
                && !lyric.IsFadedOut
                && lyricText.Length > 0;

            StartLyricSlotFade(hasVisibleLyric ? 1f : 0f, 250, now);
            if (AdvanceLinear(ref _lyricSlotAlpha, _lyricSlotFrom, _lyricSlotTarget, _lyricSlotStartTicks, _lyricSlotDurationMs, now))
                force = true;

            // 3. 換句過渡（舊句 83ms opacity 1→0, translateY 0→-4；新句 167ms opacity 0→1, translateY +4→0）
            string curKey = hasVisibleLyric ? $"{lyric.Index}:{lyricText}\u001f{lyricTrans}" : "";
            if (hasVisibleLyric && curKey != _activeLyricKey)
            {
                if (!string.IsNullOrEmpty(_activeLyricText))
                {
                    _prevLyricText = _activeLyricText;
                    _prevLyricTrans = _activeLyricTrans;
                    _prevMainWidth = _measuredMainWidth;
                    _prevTransWidth = _measuredTransWidth;
                }
                else
                {
                    _prevLyricText = "";
                    _prevLyricTrans = "";
                }

                _activeLyricKey = curKey;
                _activeLyricText = lyricText;
                _activeLyricTrans = lyricTrans;
                _activeLineDurationMs = lyric.LineDurationMs > 0 ? lyric.LineDurationMs : 5000;
                _lineSwitchStartTicks = now;
                _lineSwitching = _animationsEnabled;
                _mainMarquee.Reset(now, snap.IsPlaying);
                _transMarquee.Reset(now, snap.IsPlaying);
                force = true;
            }
            else if (!hasVisibleLyric && _lyricSlotAlpha <= 0.004f)
            {
                _activeLyricKey = "";
                _activeLyricText = "";
                _activeLyricTrans = "";
                _prevLyricText = "";
                _prevLyricTrans = "";
                _lineSwitching = false;
            }

            float w = s.LogicalWidth;
            float h = s.LogicalHeight;
            float slotW = Math.Max(10f, w - TaskbarLayoutCoordinator.LyricsPaddingHorizontalDip);
            bool hasBilingual = allowBilingual && _activeLyricTrans.Length > 0;

            if (_activeLyricText.Length > 0)
            {
                if (_measuredTier != tier || _measuredBilingual != hasBilingual)
                {
                    _measuredMainText = "";
                    _measuredTransText = "";
                    _measuredTier = tier;
                    _measuredBilingual = hasBilingual;
                }
                MeasureCached(_dev.DWriteFactory, hasBilingual ? _dev.LyricBiMainFormat : _dev.LyricSingleFormat, _activeLyricText, ref _measuredMainText, ref _measuredMainWidth);
                if (hasBilingual)
                    MeasureCached(_dev.DWriteFactory, _dev.LyricBiTransFormat, _activeLyricTrans, ref _measuredTransText, ref _measuredTransWidth);
                else
                    _measuredTransWidth = 0f;
            }

            double mainOffset = _mainMarquee.Evaluate(now, snap.IsPlaying && hasVisibleLyric, _measuredMainWidth, slotW, _activeLineDurationMs, _scrollMode, out bool mainMoving);
            bool transMoving = false;
            double transOffset = hasBilingual
                ? _transMarquee.Evaluate(now, snap.IsPlaying && hasVisibleLyric, _measuredTransWidth, slotW, _activeLineDurationMs, _scrollMode, out transMoving)
                : 0.0;
            bool anyMoving = mainMoving || transMoving;

            float oldAlpha = 0f, oldDy = 0f, newAlpha = 1f, newDy = 0f;
            if (_lineSwitching)
            {
                double elMs = (now - _lineSwitchStartTicks) * 1000.0 / Stopwatch.Frequency;
                if (elMs < 83.0)
                {
                    float tOld = (float)(elMs / 83.0);
                    float eOld = CubicBezier(0.7f, 0f, 1f, 0.5f, tOld);
                    oldAlpha = 1f - eOld;
                    oldDy = -4f * eOld;
                }
                if (elMs < 167.0)
                {
                    float tNew = (float)(elMs / 167.0);
                    float eNew = CubicBezier(0f, 0f, 0f, 1f, tNew);
                    newAlpha = eNew;
                    newDy = 4f * (1f - eNew);
                    force = true;
                }
                else
                {
                    _lineSwitching = false;
                    _prevLyricText = "";
                    _prevLyricTrans = "";
                    newAlpha = 1f;
                    newDy = 0f;
                    force = true;
                }
            }

            float idleAlpha = _lyricsFadedByCollision ? 0f : (1f - _lyricSlotAlpha);
            string kaomojiText = "";
            float kaomojiDy = 0f;
            if (idleAlpha > 0.005f)
                EvaluateIdleKaomoji(now, snap.HasMedia && snap.IsPlaying, out kaomojiText, out kaomojiDy);

            var hc = new HashCode();
            hc.Add(_activeLyricKey);
            hc.Add((int)Math.Round(_lyricSlotAlpha * 255f));
            hc.Add(_lineSwitching);
            hc.Add(kaomojiText);
            hc.Add((int)Math.Round(kaomojiDy * 4f));
            hc.Add(_isLightTheme);
            hc.Add(tier);
            hc.Add(s.PhysicalWidth);
            hc.Add(s.PhysicalHeight);
            hc.Add(s.LastBackdropColor);
            int stateHash = hc.ToHashCode();

            if (!force && !anyMoving && stateHash == s.LastRenderHash) return;
            s.LastRenderHash = stateHash;

            // 預烘焙超寬歌詞跑馬燈條（換句／主題／DPI 變動時光柵化一次，捲動每幀僅 DrawBitmap，並以 opacity 處理淡入淡出）
            if (_lyricSlotAlpha > 0.005f && newAlpha > 0.005f && _activeLyricText.Length > 0)
            {
                if (_measuredMainWidth > slotW - 1f)
                {
                    float mainH = hasBilingual ? 19f : 22f;
                    var mainFmt = hasBilingual ? _dev.LyricBiMainFormat : _dev.LyricSingleFormat;
                    EnsureTextStrip(s, ref s.LyricMainStrip, $"lm|{_activeLyricText}|{hasBilingual}|{(int)tier}|{_isLightTheme}|{s.Dpi}",
                        mainFmt, _activeLyricText, _measuredMainWidth, mainH, s.PrimaryBrush, enableColorFont: true);
                }
                if (hasBilingual && _measuredTransWidth > slotW - 1f && _activeLyricTrans.Length > 0)
                {
                    EnsureTextStrip(s, ref s.LyricTransStrip, $"lt|{_activeLyricTrans}|{(int)tier}|{_isLightTheme}|{s.Dpi}",
                        _dev.LyricBiTransFormat, _activeLyricTrans, _measuredTransWidth, 16f, s.SecondaryBrush, enableColorFont: true);
                }
            }

            var ctx = s.D2dContext;
            ctx.BeginDraw();
            ctx.Clear();

            if (_isClassicalTaskbar && s.BackdropBrush != null)
                ctx.FillRectangle(new D2D_RECT_F { left = 0, top = 0, right = w, bottom = h }, s.BackdropBrush);

            // 左右 padding 8 DIP
            float slotLeft = 8f;
            float slotRight = slotLeft + slotW;

            // 舊句退場（83ms, opacity 1→0, translateY 0→-4）
            if (_lyricSlotAlpha > 0.005f && oldAlpha > 0.005f && _prevLyricText.Length > 0)
            {
                float a = _lyricSlotAlpha * oldAlpha;
                SetLyricAlphaBrushes(s.LyricOldMainBrush, s.LyricOldTransBrush, _isLightTheme, a);
                bool prevBi = allowBilingual && _prevLyricTrans.Length > 0;
                DrawLyricBlock(ctx, s, slotLeft, slotRight, h, oldDy, _prevLyricText, _prevLyricTrans, _prevMainWidth, _prevTransWidth, 0.0, 0.0, prevBi, s.LyricOldMainBrush, s.LyricOldTransBrush, null, null, a, scale);
            }

            // 新句入場／常態（167ms, opacity 0→1, translateY +4→0）
            if (_lyricSlotAlpha > 0.005f && newAlpha > 0.005f && _activeLyricText.Length > 0)
            {
                float a = _lyricSlotAlpha * newAlpha;
                SetLyricAlphaBrushes(s.LyricMainBrush, s.LyricTransBrush, _isLightTheme, a);
                DrawLyricBlock(ctx, s, slotLeft, slotRight, h, newDy, _activeLyricText, _activeLyricTrans, _measuredMainWidth, _measuredTransWidth, mainOffset, transOffset, hasBilingual, s.LyricMainBrush, s.LyricTransBrush, s.LyricMainStrip, s.LyricTransStrip, a, scale);
            }

            // 空歌詞待機賣萌顏文字（與歌詞 250ms 交叉淡入淡出）
            if (idleAlpha > 0.005f && kaomojiText.Length > 0)
            {
                DrawIdleKaomoji(ctx, s, slotLeft, slotRight, h, kaomojiDy, kaomojiText, idleAlpha, tier, scale);
            }

            PresentSurface(s);
        }

        // ==================== 空歌詞顏文字賣萌待機動畫 ====================

        private const int KaomojiPlayingFrameMs = 550;
        private const int KaomojiIdleFrameMs = 850;

        private static readonly string[][] KaomojiPlayingScenes =
        {
            new[] { "♪ ( ˘ω˘ ) ♪", "♫ ~( ˘ω˘ )~ ♪", "♪ ( ˘ω˘ ) ♫", "♪ ~( ˘ω˘ )~ ♫" },
            new[] { "(｡･ω･｡) ♪", "(｡･ω<｡) ✧", "(｡･ω･｡) ♫", "(｡>ω<｡) ♪" },
            new[] { "d(･∀･)b ♪", "d(･∀･)b ♫", "d(>∀<)b ♪", "d(･∀･)b ♫" },
            new[] { "(=^･ω･^=) ♪", "(=^･ｪ･^=) ♫", "(=^>ω<^=) ♪", "(=^･ω･^=) ♫" },
            new[] { "( ´ ▽ ` )ﾉ ♪", "( ´ ▽ ` )ﾉ ♫", "( *´▽`* ) ♪", "( ´ ▽ ` )ﾉ ♫" },
        };

        private static readonly string[][] KaomojiIdleScenes =
        {
            new[] { "( ･ω･ )", "( ･ω･ )", "( -ω- )", "( ･ω･ )", "( ｡･ω･｡)", "( ･ω･ )" },
            new[] { "( ˘ω˘ ) z", "( ˘ω˘ ) zZ", "( ˘ω˘ ) zZz", "( ˘ω˘ ) zZ" },
            new[] { "(=´ω｀=)", "(=´ω｀=) .", "(=´ω｀=) ..", "(=´ω｀=) ..." },
            new[] { "|･ω･)", "|･ω･) ♪?", "|ω･)", "|･ω･)" },
        };

        private void EvaluateIdleKaomoji(long nowTicks, bool isPlaying, out string text, out float dy)
        {
            if (!_animationsEnabled)
            {
                text = isPlaying ? "♪ ( ˘ω˘ ) ♪" : "( ･ω･ )";
                dy = 0f;
                return;
            }

            var scenes = isPlaying ? KaomojiPlayingScenes : KaomojiIdleScenes;
            int frameMs = isPlaying ? KaomojiPlayingFrameMs : KaomojiIdleFrameMs;
            int framesPerScene = isPlaying ? 8 : 6;

            long elapsedMs = Math.Max(0L, (nowTicks - _kaomojiOriginTicks) * 1000L / Stopwatch.Frequency);
            long totalFrame = elapsedMs / frameMs;
            int sceneIdx = (int)((totalFrame / framesPerScene) % scenes.Length);
            var frames = scenes[sceneIdx];
            int frameIdx = (int)(totalFrame % frames.Length);

            text = frames[frameIdx];
            dy = isPlaying ? ((frameIdx % 2 == 1) ? -1f : 0f) : 0f;
        }

        private void DrawIdleKaomoji(
            IComObject<ID2D1DeviceContext> ctx,
            SurfaceSlot s,
            float slotLeft,
            float slotRight,
            float h,
            float dy,
            string text,
            float alpha,
            HeightTier tier,
            float scale)
        {
            float slotW = slotRight - slotLeft;
            if (slotW <= 8f) return;

            var fmt = tier == HeightTier.Standard ? _dev.LyricSingleFormat : _dev.LyricBiMainFormat;
            if (fmt == null) return;

            // 以次要色柔和呈現，字級與單行歌詞一致（15px／緊湊 13.5px）
            SetLyricAlphaBrushes(s.LyricOldMainBrush, s.LyricOldTransBrush, _isLightTheme, alpha);
            float textW = MeasureWidth(_dev.DWriteFactory, fmt, text);
            float lineH = tier == HeightTier.Standard ? 22f : 19f;
            float topY = SnapDip((h - lineH) / 2f + dy, scale);
            var slotRc = new D2D_RECT_F { left = slotLeft, top = topY, right = slotRight, bottom = topY + lineH };

            ctx.Object.PushAxisAlignedClip(ref slotRc, D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_ALIASED);
            try
            {
                using var layout = _dev.DWriteFactory.CreateTextLayout(fmt, text, text.Length, Math.Max(slotW, textW + 4f), lineH);
                layout.Object.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT.DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
                float cx = SnapDip(slotLeft + Math.Max(0f, (slotW - textW) / 2f), scale);
                ctx.Object.DrawTextLayout(new D2D_POINT_2F(cx, topY), layout.Object, s.LyricOldTransBrush.Object, D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_ENABLE_COLOR_FONT);
            }
            finally
            {
                ctx.Object.PopAxisAlignedClip();
            }
        }

        private void DrawLyricBlock(
            IComObject<ID2D1DeviceContext> ctx,
            SurfaceSlot s,
            float slotLeft,
            float slotRight,
            float h,
            float dy,
            string mainText,
            string transText,
            float mainW,
            float transW,
            double mainOff,
            double transOff,
            bool bilingual,
            IComObject<ID2D1Brush> mainBrush,
            IComObject<ID2D1Brush> transBrush,
            CachedTextStrip mainStrip,
            CachedTextStrip transStrip,
            float blockOpacity,
            float scale)
        {
            if (!bilingual)
            {
                // 單行 15px/600 lh22 垂直置中
                float y = SnapDip((h - 22f) / 2f + dy, scale);
                var rc = new D2D_RECT_F { left = slotLeft, top = y, right = slotRight, bottom = y + 22f };
                DrawLyricLineInSlot(ctx, s, _dev.LyricSingleFormat, mainText, mainW, rc, mainOff, mainBrush, mainStrip, blockOpacity, scale);
            }
            else
            {
                // 雙語（僅標準級）：高 35（19+16），頂端 y = (H - 35) / 2，清晰且不擁腫
                float y = SnapDip((h - 35f) / 2f + dy, scale);
                var rcMain = new D2D_RECT_F { left = slotLeft, top = y, right = slotRight, bottom = y + 19f };
                var rcTrans = new D2D_RECT_F { left = slotLeft, top = y + 19f, right = slotRight, bottom = y + 35f };
                DrawLyricLineInSlot(ctx, s, _dev.LyricBiMainFormat, mainText, mainW, rcMain, mainOff, mainBrush, mainStrip, blockOpacity, scale);
                DrawLyricLineInSlot(ctx, s, _dev.LyricBiTransFormat, transText, transW, rcTrans, transOff, transBrush, transStrip, blockOpacity, scale);
            }
        }

        private void DrawLyricLineInSlot(
            IComObject<ID2D1DeviceContext> ctx,
            SurfaceSlot s,
            IComObject<IDWriteTextFormat> format,
            string text,
            float textW,
            D2D_RECT_F slotRc,
            double marqueeOffsetDip,
            IComObject<ID2D1Brush> brush,
            CachedTextStrip cachedStrip,
            float stripOpacity,
            float scale)
        {
            float slotW = slotRc.right - slotRc.left;
            float slotH = slotRc.bottom - slotRc.top;
            if (slotW <= 1f || slotH <= 1f || format == null || brush == null) return;

            // 未溢出：水平置中，不套漸隱遮罩
            if (textW <= slotW - 1f)
            {
                ctx.Object.PushAxisAlignedClip(ref slotRc, D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_ALIASED);
                using var layout = _dev.DWriteFactory.CreateTextLayout(format, text, text.Length, Math.Max(slotW, textW + 4f), slotH);
                layout.Object.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT.DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
                float cx = SnapDip(slotRc.left + (slotW - textW) / 2f, scale);
                float cy = SnapDip(slotRc.top, scale);
                ctx.Object.DrawTextLayout(new D2D_POINT_2F(cx, cy), layout.Object, brush.Object, D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_ENABLE_COLOR_FONT);
                ctx.Object.PopAxisAlignedClip();
                return;
            }

            // 溢出：套兩側 16 DIP 漸隱遮罩（直接以目標座標建立漸變筆刷，因 D2D maskTransform 不影響 opacityBrush）
            EnsureEdgeFadeMask(s, slotRc.left, slotW);
            IntPtr maskPtr = s.EdgeFadeMask != null
                ? Marshal.GetComInterfaceForObject<ID2D1LinearGradientBrush, ID2D1Brush>(s.EdgeFadeMask.Object)
                : IntPtr.Zero;
            try
            {
                var layerParams = new D2D1_LAYER_PARAMETERS1
                {
                    contentBounds = slotRc,
                    geometricMask = IntPtr.Zero,
                    maskAntialiasMode = D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_ALIASED,
                    maskTransform = D2D_MATRIX_3X2_F.Identity(),
                    opacity = 1f,
                    opacityBrush = maskPtr,
                    layerOptions = D2D1_LAYER_OPTIONS1.D2D1_LAYER_OPTIONS1_NONE,
                };

                float drawX = slotRc.left - SnapDip((float)marqueeOffsetDip, scale);
                float drawY = SnapDip(slotRc.top, scale);
                ctx.Object.PushLayer(ref layerParams, null);
                if (cachedStrip?.Bitmap != null)
                {
                    float op = Math.Clamp(stripOpacity, 0f, 1f);
                    var src = new D2D_RECT_F { left = 0f, top = 0f, right = cachedStrip.LogicalWidth, bottom = cachedStrip.LogicalHeight };
                    if (drawX <= slotRc.right && drawX + cachedStrip.LogicalWidth >= slotRc.left)
                    {
                        var dst = new D2D_RECT_F { left = drawX, top = drawY, right = drawX + cachedStrip.LogicalWidth, bottom = drawY + cachedStrip.LogicalHeight };
                        ctx.DrawBitmap(cachedStrip.Bitmap, op, D2D1_BITMAP_INTERPOLATION_MODE.D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, dst, src);
                    }
                    if (_scrollMode == LyricsScrollMode.Loop)
                    {
                        float x2 = drawX + textW + 48f;
                        if (x2 <= slotRc.right && x2 + cachedStrip.LogicalWidth >= slotRc.left)
                        {
                            var dst2 = new D2D_RECT_F { left = x2, top = drawY, right = x2 + cachedStrip.LogicalWidth, bottom = drawY + cachedStrip.LogicalHeight };
                            ctx.DrawBitmap(cachedStrip.Bitmap, op, D2D1_BITMAP_INTERPOLATION_MODE.D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, dst2, src);
                        }
                    }
                }
                else
                {
                    using var layout = _dev.DWriteFactory.CreateTextLayout(format, text, text.Length, textW + 16f, slotH);
                    layout.Object.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT.DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
                    ctx.Object.DrawTextLayout(new D2D_POINT_2F(drawX, drawY), layout.Object, brush.Object, D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_ENABLE_COLOR_FONT);
                    if (_scrollMode == LyricsScrollMode.Loop)
                    {
                        float cycle = textW + 48f; // Loop 首尾間距 48 DIP
                        ctx.Object.DrawTextLayout(new D2D_POINT_2F(drawX + cycle, drawY), layout.Object, brush.Object, D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_ENABLE_COLOR_FONT);
                    }
                }
                ctx.Object.PopLayer();
            }
            finally
            {
                if (maskPtr != IntPtr.Zero) Marshal.Release(maskPtr);
            }
        }

        private void EnsureTextStrip(
            SurfaceSlot s,
            ref CachedTextStrip strip,
            string key,
            IComObject<IDWriteTextFormat> fmt,
            string text,
            float textW,
            float lineH,
            IComObject<ID2D1Brush> brush,
            bool enableColorFont)
        {
            if (strip != null && strip.Bitmap != null && string.Equals(strip.Key, key, StringComparison.Ordinal))
                return;

            strip?.Dispose();
            strip = null;
            if (s?.D2dContext == null || s.BackBufferBitmap == null || _dev?.DWriteFactory == null || fmt == null || brush == null || string.IsNullOrEmpty(text))
                return;

            float scale = s.Dpi / (float)USER_DEFAULT_SCREEN_DPI;
            float logicalW = Math.Max(4f, textW + 4f);
            float logicalH = Math.Max(4f, lineH);
            int pxW = (int)Math.Ceiling(logicalW * scale);
            int pxH = (int)Math.Ceiling(logicalH * scale);
            if (pxW <= 0 || pxH <= 0 || pxW > 4096 || pxH > 256)
                return;

            try
            {
                var props = new D2D1_BITMAP_PROPERTIES1
                {
                    pixelFormat = new D2D1_PIXEL_FORMAT
                    {
                        format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                        alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED,
                    },
                    dpiX = s.Dpi,
                    dpiY = s.Dpi,
                    bitmapOptions = D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_TARGET,
                };
                if (!s.D2dContext.Object.CreateBitmap(new D2D_SIZE_U((uint)pxW, (uint)pxH), IntPtr.Zero, 0, ref props, out ID2D1Bitmap1 rawBmp).IsSuccess || rawBmp == null)
                    return;

                var bmp = new ComObject<ID2D1Bitmap1>(rawBmp);
                try
                {
                    s.D2dContext.SetTarget(bmp);
                    s.D2dContext.BeginDraw();
                    s.D2dContext.Clear();
                    using (var layout = _dev.DWriteFactory.CreateTextLayout(fmt, text, text.Length, logicalW + 8f, logicalH))
                    {
                        layout.Object.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT.DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
                        var opts = enableColorFont
                            ? D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_ENABLE_COLOR_FONT
                            : D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_NONE;
                        s.D2dContext.Object.DrawTextLayout(new D2D_POINT_2F(0f, 0f), layout.Object, brush.Object, opts);
                    }
                    var endHr = s.D2dContext.Object.EndDraw(IntPtr.Zero, IntPtr.Zero);
                    s.D2dContext.SetTarget(s.BackBufferBitmap);
                    if (endHr.IsError)
                    {
                        bmp.Dispose();
                        return;
                    }
                    strip = new CachedTextStrip
                    {
                        Key = key,
                        Bitmap = bmp,
                        LogicalWidth = pxW / scale,
                        LogicalHeight = pxH / scale,
                    };
                }
                catch
                {
                    try { s.D2dContext.SetTarget(s.BackBufferBitmap); } catch { }
                    bmp.Dispose();
                }
            }
            catch { }
        }

        private void DrawControlGlyph(IComObject<ID2D1DeviceContext> ctx, SurfaceSlot s, D2D_RECT_F rc, string glyph, bool hovered, bool pressed, float scale)
        {
            if (pressed)
                ctx.FillRoundedRectangle(new D2D1_ROUNDED_RECT { rect = rc, radiusX = 4f, radiusY = 4f }, s.SubtlePressedBrush);
            else if (hovered)
                ctx.FillRoundedRectangle(new D2D1_ROUNDED_RECT { rect = rc, radiusX = 4f, radiusY = 4f }, s.SubtleHoverBrush);

            DrawSingleText(ctx, _dev.DWriteFactory, _dev.IconGlyphFormat, glyph, rc, s.BtnGlyphBrush, scale);
        }

        private static void DrawSingleText(
            IComObject<ID2D1DeviceContext> ctx,
            IComObject<IDWriteFactory> dwrite,
            IComObject<IDWriteTextFormat> format,
            string text,
            D2D_RECT_F rc,
            IComObject<ID2D1Brush> brush,
            float scale)
        {
            if (string.IsNullOrEmpty(text) || format == null || brush == null) return;
            float w = Math.Max(1f, rc.right - rc.left);
            float h = Math.Max(1f, rc.bottom - rc.top);
            ctx.Object.PushAxisAlignedClip(ref rc, D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_ALIASED);
            using (var layout = dwrite.CreateTextLayout(format, text, text.Length, w, h))
            {
                float px = SnapDip(rc.left, scale);
                float py = SnapDip(rc.top, scale);
                ctx.Object.DrawTextLayout(new D2D_POINT_2F(px, py), layout.Object, brush.Object, D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_CLIP);
            }
            ctx.Object.PopAxisAlignedClip();
        }

        private static float MeasureWidth(IComObject<IDWriteFactory> dwrite, IComObject<IDWriteTextFormat> format, string text)
        {
            if (string.IsNullOrEmpty(text) || dwrite == null || format == null) return 0f;
            try
            {
                using var layout = dwrite.CreateTextLayout(format, text, text.Length, 8192f, 64f);
                layout.Object.GetMetrics(out DWRITE_TEXT_METRICS m);
                return m.widthIncludingTrailingWhitespace;
            }
            catch { return text.Length * 8f; }
        }

        private static void MeasureCached(IComObject<IDWriteFactory> dwrite, IComObject<IDWriteTextFormat> format, string text, ref string cachedText, ref float cachedW)
        {
            if (string.Equals(text, cachedText, StringComparison.Ordinal)) return;
            cachedText = text;
            cachedW = MeasureWidth(dwrite, format, text);
        }

        private void PresentSurface(SurfaceSlot s)
        {
            var endHr = s.D2dContext.Object.EndDraw(IntPtr.Zero, IntPtr.Zero);
            if (IsDeviceLostHr(endHr)) { OnDeviceLost("EndDraw", endHr); return; }

            var presentHr = s.SwapChain.Object.Present(0, 0);
            if (IsDeviceLostHr(presentHr)) { OnDeviceLost("Present", presentHr); return; }
        }

        // ==================== 共用 Direct3D11 / Direct2D / DirectWrite / DComp 管線 ====================

        private static void CreateSharedDevice(SharedDevice dev)
        {
            dev.DWriteFactory = DWriteFunctions.DWriteCreateFactory(DWRITE_FACTORY_TYPE.DWRITE_FACTORY_TYPE_ISOLATED);
            try
            {
                dev.DWriteFactory.Object.CreateRenderingParams(out IDWriteRenderingParams defParams).ThrowOnError();
                try
                {
                    dev.DWriteFactory.Object.CreateCustomRenderingParams(
                        defParams.GetGamma(),
                        defParams.GetEnhancedContrast(),
                        0f,
                        DWRITE_PIXEL_GEOMETRY.DWRITE_PIXEL_GEOMETRY_FLAT,
                        DWRITE_RENDERING_MODE.DWRITE_RENDERING_MODE_NATURAL_SYMMETRIC,
                        out IDWriteRenderingParams customParams).ThrowOnError();
                    dev.TextRenderingParams = customParams;
                }
                finally
                {
                    if (defParams != null) Marshal.ReleaseComObject(defParams);
                }
            }
            catch { }

            IComObject<ID3D11DeviceContext> deviceContext = null;
            try
            {
                // 加上 PREVENT_INTERNAL_THREADING_OPTIMIZATIONS 禁止 WARP 建置 16 條背景光柵化執行緒，
                // 搭配離屏快取文字條與預烘焙圓角封面，30 FPS 下單緒同步貼圖耗時微乎其微。
                dev.D3dDevice = D3D11Functions.D3D11CreateDevice(
                    null,
                    D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP,
                    D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT
                        | D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_PREVENT_INTERNAL_THREADING_OPTIMIZATIONS,
                    out deviceContext);
            }
            catch
            {
                deviceContext?.Dispose();
                deviceContext = null;
                dev.D3dDevice = D3D11Functions.D3D11CreateDevice(
                    null,
                    D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE,
                    D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    out deviceContext);
            }
            finally
            {
                deviceContext?.Dispose();
            }

            dev.DxgiDevice = dev.D3dDevice.As<IDXGIDevice>();
            dev.DxgiDevice1 = dev.D3dDevice.As<IDXGIDevice1>();
            dev.DxgiFactory = DXGIFunctions.CreateDXGIFactory2<IDXGIFactory2>();
            dev.D2dFactory = D2D1Functions.D2D1CreateFactory1(D2D1_FACTORY_TYPE.D2D1_FACTORY_TYPE_SINGLE_THREADED);
            dev.D2dDevice = dev.D2dFactory.Object.CreateDevice<ID2D1Device>(dev.DxgiDevice);

            IntPtr dcompPtr = IntPtr.Zero;
            try
            {
                Functions.DCompositionCreateDevice(dev.DxgiDevice, typeof(IDCompositionDevice).GUID, out dcompPtr).ThrowOnError();
                dev.DComp = new ComObject<IDCompositionDevice>(
                    (IDCompositionDevice)Marshal.GetTypedObjectForIUnknown(dcompPtr, typeof(IDCompositionDevice)));
            }
            finally
            {
                if (dcompPtr != IntPtr.Zero) Marshal.Release(dcompPtr);
            }
        }

        private static void EnsureTextFormats(SharedDevice dev, HeightTier tier, bool isClassical)
        {
            if (dev.DWriteFactory == null) return;
            if (dev.FormatTier == tier && dev.FormatClassical == isClassical && dev.TitleFormat != null) return;

            ReleaseTextFormats(dev);
            string family = isClassical ? "Segoe UI" : "Segoe UI Variable Text";
            float artistSz = tier == HeightTier.Standard ? 12f : 11f;
            float coverIconSz = tier == HeightTier.Mini ? 14f : 16f;

            dev.TitleFormat = MakeTextFormat(dev.DWriteFactory, family, 12f, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING, ellipsis: true);
            dev.ArtistFormat = MakeTextFormat(dev.DWriteFactory, family, artistSz, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_REGULAR, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING, ellipsis: true);
            dev.MiniBoldFormat = MakeTextFormat(dev.DWriteFactory, family, 12f, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING, ellipsis: true);
            dev.MiniSubFormat = MakeTextFormat(dev.DWriteFactory, family, 12f, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_REGULAR, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING, ellipsis: true);
            // 跑馬燈變體：同字級但無省略號截斷，供完整曲名／歌手捲動
            dev.TitleScrollFormat = MakeTextFormat(dev.DWriteFactory, family, 12f, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING, ellipsis: false);
            dev.ArtistScrollFormat = MakeTextFormat(dev.DWriteFactory, family, artistSz, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_REGULAR, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING, ellipsis: false);
            dev.MiniBoldScrollFormat = MakeTextFormat(dev.DWriteFactory, family, 12f, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING, ellipsis: false);
            dev.MiniSubScrollFormat = MakeTextFormat(dev.DWriteFactory, family, 12f, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_REGULAR, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING, ellipsis: false);
            dev.IdleTextFormat = MakeTextFormat(dev.DWriteFactory, family, 12f, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_REGULAR, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING, ellipsis: true);
            dev.LyricSingleFormat = MakeTextFormat(dev.DWriteFactory, family, 15f, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING, ellipsis: false);
            dev.LyricBiMainFormat = MakeTextFormat(dev.DWriteFactory, family, 13.5f, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING, ellipsis: false);
            dev.LyricBiTransFormat = MakeTextFormat(dev.DWriteFactory, family, 12f, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_REGULAR, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING, ellipsis: false);
            dev.IconGlyphFormat = MakeTextFormat(dev.DWriteFactory, "Segoe Fluent Icons", 12f, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_REGULAR, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_CENTER, ellipsis: false);
            dev.CoverGlyphFormat = MakeTextFormat(dev.DWriteFactory, "Segoe Fluent Icons", coverIconSz, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_REGULAR, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_CENTER, ellipsis: false);

            dev.FormatTier = tier;
            dev.FormatClassical = isClassical;
        }

        private static IComObject<IDWriteTextFormat> MakeTextFormat(
            IComObject<IDWriteFactory> dwrite,
            string family,
            float sizeDip,
            DWRITE_FONT_WEIGHT weight,
            DWRITE_TEXT_ALIGNMENT align,
            bool ellipsis)
        {
            dwrite.Object.CreateTextFormat(
                family,
                null,
                weight,
                DWRITE_FONT_STYLE.DWRITE_FONT_STYLE_NORMAL,
                DWRITE_FONT_STRETCH.DWRITE_FONT_STRETCH_NORMAL,
                sizeDip,
                "",
                out IDWriteTextFormat raw).ThrowOnError();

            var fmt = new ComObject<IDWriteTextFormat>(raw);
            raw.SetTextAlignment(align);
            raw.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT.DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            raw.SetWordWrapping(DWRITE_WORD_WRAPPING.DWRITE_WORD_WRAPPING_NO_WRAP);

            if (ellipsis)
            {
                try
                {
                    dwrite.Object.CreateEllipsisTrimmingSign(raw, out IDWriteInlineObject sign).ThrowOnError();
                    var trim = new DWRITE_TRIMMING { granularity = DWRITE_TRIMMING_GRANULARITY.DWRITE_TRIMMING_GRANULARITY_CHARACTER };
                    raw.SetTrimming(ref trim, sign);
                    if (sign != null) Marshal.ReleaseComObject(sign);
                }
                catch { }
            }
            return fmt;
        }

        private static void CreateSurfaceDeviceResources(SharedDevice dev, SurfaceSlot s, int swapW, int swapH, uint dpi)
        {
            swapW = Math.Max(2, swapW);
            swapH = Math.Max(2, swapH);

            s.SwapChain = dev.DxgiFactory.Object.CreateSwapChainForComposition<IDXGISwapChain1>(dev.DxgiDevice1, new DXGI_SWAP_CHAIN_DESC1
            {
                Width = (uint)swapW,
                Height = (uint)swapH,
                Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                Stereo = false,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                BufferUsage = Constants.DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount = 2,
                Scaling = DXGI_SCALING.DXGI_SCALING_STRETCH,
                SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
                AlphaMode = DXGI_ALPHA_MODE.DXGI_ALPHA_MODE_PREMULTIPLIED,
                Flags = 0,
            });
            s.SwapWidthPx = swapW;
            s.SwapHeightPx = swapH;

            s.D2dContext = dev.D2dDevice.CreateDeviceContext<ID2D1DeviceContext>(D2D1_DEVICE_CONTEXT_OPTIONS.D2D1_DEVICE_CONTEXT_OPTIONS_NONE);
            s.D2dContext.Object.SetDpi(dpi, dpi);
            s.D2dContext.Object.SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE.D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
            if (dev.TextRenderingParams != null)
            {
                try { s.D2dContext.Object.SetTextRenderingParams(dev.TextRenderingParams); } catch { }
            }

            s.BackBufferSurface = s.SwapChain.GetBuffer<IDXGISurface>(0);
            s.BackBufferBitmap = s.D2dContext.CreateBitmapFromDxgiSurface<ID2D1Bitmap1>(s.BackBufferSurface, BitmapProps(dpi));
            s.D2dContext.SetTarget(s.BackBufferBitmap);

            s.PrimaryBrush = s.D2dContext.CreateSolidColorBrush(ColorF(1, 1, 1, 1));
            s.SecondaryBrush = s.D2dContext.CreateSolidColorBrush(ColorF(1, 1, 1, 0.786f));
            s.TertiaryBrush = s.D2dContext.CreateSolidColorBrush(ColorF(1, 1, 1, 0.544f));
            s.SubtleHoverBrush = s.D2dContext.CreateSolidColorBrush(ColorF(1, 1, 1, 0.0605f));
            s.SubtlePressedBrush = s.D2dContext.CreateSolidColorBrush(ColorF(1, 1, 1, 0.0419f));
            s.DividerBrush = s.D2dContext.CreateSolidColorBrush(ColorF(1, 1, 1, 0.0837f));
            s.AnimHoverBrush = s.D2dContext.CreateSolidColorBrush(ColorF(1, 1, 1, 0f));
            s.BtnGlyphBrush = s.D2dContext.CreateSolidColorBrush(ColorF(1, 1, 1, 1f));
            s.LyricMainBrush = s.D2dContext.CreateSolidColorBrush(ColorF(1, 1, 1, 1f));
            s.LyricTransBrush = s.D2dContext.CreateSolidColorBrush(ColorF(1, 1, 1, 0.786f));
            s.LyricOldMainBrush = s.D2dContext.CreateSolidColorBrush(ColorF(1, 1, 1, 1f));
            s.LyricOldTransBrush = s.D2dContext.CreateSolidColorBrush(ColorF(1, 1, 1, 0.786f));
            s.BackdropBrush = s.D2dContext.CreateSolidColorBrush(ColorF(0.12f, 0.12f, 0.12f, 1f));

            dev.DComp.Object.CreateTargetForHwnd(s.Hwnd, true, out var target).ThrowOnError();
            s.DCompTarget = target;
            dev.DComp.Object.CreateVisual(out var visual).ThrowOnError();
            s.DCompVisual = visual;
            visual.SetContent(s.SwapChain.Object).ThrowOnError();
            target.SetRoot(visual).ThrowOnError();
            dev.DComp.Object.Commit().ThrowOnError();
        }

        private void ResizeSurfaceSwapChain(SurfaceSlot s, int swapW, int swapH, uint dpi)
        {
            if (_dev.DeviceLost || s.SwapChain == null || s.D2dContext == null) return;
            s.D2dContext.SetTarget(null);
            ReleaseCom(ref s.BackBufferBitmap);
            ReleaseCom(ref s.BackBufferSurface);

            var hr = s.SwapChain.Object.ResizeBuffers(2, (uint)Math.Max(2, swapW), (uint)Math.Max(2, swapH), DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM, 0);
            if (IsDeviceLostHr(hr)) { OnDeviceLost("ResizeBuffers", hr); return; }
            hr.ThrowOnError();

            s.SwapWidthPx = swapW;
            s.SwapHeightPx = swapH;
            s.BackBufferSurface = s.SwapChain.GetBuffer<IDXGISurface>(0);
            s.BackBufferBitmap = s.D2dContext.CreateBitmapFromDxgiSurface<ID2D1Bitmap1>(s.BackBufferSurface, BitmapProps(dpi));
            s.D2dContext.SetTarget(s.BackBufferBitmap);
        }

        private static void EnsureEdgeFadeMask(SurfaceSlot s, float leftDip, float slotW)
        {
            if (s.D2dContext == null || slotW <= 1f) return;
            if (s.EdgeFadeMask != null
                && Math.Abs(s.EdgeFadeMaskLeftDip - leftDip) < 0.5f
                && Math.Abs(s.EdgeFadeMaskWidthDip - slotW) < 0.5f)
                return;

            ReleaseCom(ref s.EdgeFadeMask);
            float fadeL = Math.Clamp(10f, 4f, slotW * 0.2f);
            float fadeR = Math.Clamp(16f, 6f, slotW * 0.3f);
            float f0 = Math.Clamp(fadeL / slotW, 0.01f, 0.4f);
            float f1 = Math.Clamp(1f - fadeR / slotW, f0 + 0.05f, 0.99f);

            var stops = new[]
            {
                new D2D1_GRADIENT_STOP { position = 0f, color = ColorF(1f, 1f, 1f, 0f) },
                new D2D1_GRADIENT_STOP { position = f0, color = ColorF(1f, 1f, 1f, 1f) },
                new D2D1_GRADIENT_STOP { position = f1, color = ColorF(1f, 1f, 1f, 1f) },
                new D2D1_GRADIENT_STOP { position = 1f, color = ColorF(1f, 1f, 1f, 0f) },
            };

            s.D2dContext.Object.CreateGradientStopCollection(
                stops, stops.Length, D2D1_GAMMA.D2D1_GAMMA_2_2, D2D1_EXTEND_MODE.D2D1_EXTEND_MODE_CLAMP,
                out ID2D1GradientStopCollection stopCol).ThrowOnError();
            try
            {
                var props = new D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES
                {
                    startPoint = new D2D_POINT_2F(leftDip, 0f),
                    endPoint = new D2D_POINT_2F(leftDip + slotW, 0f),
                };
                s.D2dContext.Object.CreateLinearGradientBrush(ref props, IntPtr.Zero, stopCol, out ID2D1LinearGradientBrush brush).ThrowOnError();
                s.EdgeFadeMask = new ComObject<ID2D1LinearGradientBrush>(brush);
                s.EdgeFadeMaskLeftDip = leftDip;
                s.EdgeFadeMaskWidthDip = slotW;
            }
            finally
            {
                if (stopCol != null) Marshal.ReleaseComObject(stopCol);
            }
        }

        private static void EnsureRightFadeMask(SurfaceSlot s, float leftDip, float widthDip)
        {
            if (s.D2dContext == null || widthDip <= 1f) return;
            if (s.RightFadeMask != null
                && Math.Abs(s.RightFadeMaskLeftDip - leftDip) < 0.5f
                && Math.Abs(s.RightFadeMaskWidthDip - widthDip) < 0.5f)
                return;

            ReleaseCom(ref s.RightFadeMask);
            float fade = Math.Clamp(16f, 6f, widthDip * 0.35f);
            float fStart = Math.Clamp(1f - fade / widthDip, 0.1f, 0.99f);

            var stops = new[]
            {
                new D2D1_GRADIENT_STOP { position = 0f, color = ColorF(1f, 1f, 1f, 1f) },
                new D2D1_GRADIENT_STOP { position = fStart, color = ColorF(1f, 1f, 1f, 1f) },
                new D2D1_GRADIENT_STOP { position = 1f, color = ColorF(1f, 1f, 1f, 0f) },
            };

            s.D2dContext.Object.CreateGradientStopCollection(
                stops, stops.Length, D2D1_GAMMA.D2D1_GAMMA_2_2, D2D1_EXTEND_MODE.D2D1_EXTEND_MODE_CLAMP,
                out ID2D1GradientStopCollection stopCol).ThrowOnError();
            try
            {
                var props = new D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES
                {
                    startPoint = new D2D_POINT_2F(leftDip, 0f),
                    endPoint = new D2D_POINT_2F(leftDip + widthDip, 0f),
                };
                s.D2dContext.Object.CreateLinearGradientBrush(ref props, IntPtr.Zero, stopCol, out ID2D1LinearGradientBrush brush).ThrowOnError();
                s.RightFadeMask = new ComObject<ID2D1LinearGradientBrush>(brush);
                s.RightFadeMaskLeftDip = leftDip;
                s.RightFadeMaskWidthDip = widthDip;
            }
            finally
            {
                if (stopCol != null) Marshal.ReleaseComObject(stopCol);
            }
        }

        // 懸停底框的水平漸變透明度遮罩：兩緣漸隱、中段實色，讓 hover 高亮帶漸層感
        private static void EnsureHoverGradientMask(SurfaceSlot s, float widthDip)
        {
            if (s.D2dContext == null || widthDip <= 1f) return;
            if (s.HoverGradientMask != null && Math.Abs(s.HoverGradientMaskWidthDip - widthDip) < 0.5f) return;

            ReleaseCom(ref s.HoverGradientMask);
            float fade = Math.Clamp(widthDip * 0.18f, 12f, 48f);
            float f0 = Math.Clamp(fade / widthDip, 0.05f, 0.45f);
            float f1 = 1f - f0;

            var stops = new[]
            {
                new D2D1_GRADIENT_STOP { position = 0f, color = ColorF(1f, 1f, 1f, 0f) },
                new D2D1_GRADIENT_STOP { position = f0, color = ColorF(1f, 1f, 1f, 1f) },
                new D2D1_GRADIENT_STOP { position = f1, color = ColorF(1f, 1f, 1f, 1f) },
                new D2D1_GRADIENT_STOP { position = 1f, color = ColorF(1f, 1f, 1f, 0f) },
            };

            s.D2dContext.Object.CreateGradientStopCollection(
                stops, stops.Length, D2D1_GAMMA.D2D1_GAMMA_2_2, D2D1_EXTEND_MODE.D2D1_EXTEND_MODE_CLAMP,
                out ID2D1GradientStopCollection stopCol).ThrowOnError();
            try
            {
                var props = new D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES
                {
                    startPoint = new D2D_POINT_2F(0f, 0f),
                    endPoint = new D2D_POINT_2F(widthDip, 0f),
                };
                s.D2dContext.Object.CreateLinearGradientBrush(ref props, IntPtr.Zero, stopCol, out ID2D1LinearGradientBrush brush).ThrowOnError();
                s.HoverGradientMask = new ComObject<ID2D1LinearGradientBrush>(brush);
                s.HoverGradientMaskWidthDip = widthDip;
            }
            finally
            {
                if (stopCol != null) Marshal.ReleaseComObject(stopCol);
            }
        }

        private static void UploadCoverBitmap(SurfaceSlot s, byte[] bytes)
        {
            if (s == null) return;
            ReleaseCom(ref s.CoverD2dBitmap);
            s.MediaTitleStrip?.Dispose(); s.MediaTitleStrip = null;
            s.MediaArtistStrip?.Dispose(); s.MediaArtistStrip = null;
            s.LyricMainStrip?.Dispose(); s.LyricMainStrip = null;
            s.LyricTransStrip?.Dispose(); s.LyricTransStrip = null;
            if (s.D2dContext == null || bytes == null || bytes.Length == 0) return;

            try
            {
                using var ms = new MemoryStream(bytes);
                using var src = Image.FromStream(ms);
                const int sz = 96;
                using var scaled = new Bitmap(sz, sz, PixelFormat.Format32bppPArgb);
                using (var gs = Graphics.FromImage(scaled))
                {
                    gs.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    gs.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    gs.Clear(Color.Transparent);
                    float sc = Math.Max((float)sz / src.Width, (float)sz / src.Height);
                    float dw = src.Width * sc;
                    float dh = src.Height * sc;
                    gs.DrawImage(src, (sz - dw) / 2f, (sz - dh) / 2f, dw, dh);
                }

                // 一次性預烘焙抗鋸齒圓角（4 DIP / 32 DIP → 12px @ 96px），每幀只需單純 DrawBitmap
                using var bmp = new Bitmap(sz, sz, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp))
                using (var path = new System.Drawing.Drawing2D.GraphicsPath())
                using (var brush = new TextureBrush(scaled))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    g.Clear(Color.Transparent);
                    const float d = 24f; // 圓角半徑 12px × 2
                    path.AddArc(0f, 0f, d, d, 180f, 90f);
                    path.AddArc(sz - d, 0f, d, d, 270f, 90f);
                    path.AddArc(sz - d, sz - d, d, d, 0f, 90f);
                    path.AddArc(0f, sz - d, d, d, 90f, 90f);
                    path.CloseFigure();
                    g.FillPath(brush, path);
                }

                var rect = new Rectangle(0, 0, sz, sz);
                var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    var props = new D2D1_BITMAP_PROPERTIES1
                    {
                        pixelFormat = new D2D1_PIXEL_FORMAT
                        {
                            format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                            alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED,
                        },
                        dpiX = 96f,
                        dpiY = 96f,
                        bitmapOptions = D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_NONE,
                    };
                    var size = new D2D_SIZE_U((uint)sz, (uint)sz);
                    s.D2dContext.Object.CreateBitmap(size, data.Scan0, (uint)data.Stride, ref props, out ID2D1Bitmap1 d2dBmp).ThrowOnError();
                    s.CoverD2dBitmap = new ComObject<ID2D1Bitmap1>(d2dBmp);
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
            }
            catch { }
        }

        // ==================== Fluent 2 色彩 Token 與裝置遺失恢復 ====================

        private static void SetBrushColor(IComObject<ID2D1Brush> brush, _D3DCOLORVALUE color)
        {
            if (brush?.Object is ID2D1SolidColorBrush solid)
                solid.SetColor(color);
        }

        private static void ApplyThemeBrushes(SurfaceSlot s, bool light)
        {
            if (s?.PrimaryBrush == null) return;
            if (light)
            {
                SetBrushColor(s.PrimaryBrush, ColorF(0f, 0f, 0f, 0.894f));
                SetBrushColor(s.SecondaryBrush, ColorF(0f, 0f, 0f, 0.606f));
                SetBrushColor(s.TertiaryBrush, ColorF(0f, 0f, 0f, 0.446f));
                SetBrushColor(s.SubtleHoverBrush, ColorF(0f, 0f, 0f, 0.0373f));
                SetBrushColor(s.SubtlePressedBrush, ColorF(0f, 0f, 0f, 0.0241f));
                SetBrushColor(s.DividerBrush, ColorF(0f, 0f, 0f, 0.0578f));
                if (s.LastBackdropColor == 0xFFFFFFFF)
                    SetBrushColor(s.BackdropBrush, ColorF(0.95f, 0.95f, 0.95f, 1f));
            }
            else
            {
                SetBrushColor(s.PrimaryBrush, ColorF(1f, 1f, 1f, 1.0f));
                SetBrushColor(s.SecondaryBrush, ColorF(1f, 1f, 1f, 0.786f));
                SetBrushColor(s.TertiaryBrush, ColorF(1f, 1f, 1f, 0.544f));
                SetBrushColor(s.SubtleHoverBrush, ColorF(1f, 1f, 1f, 0.0605f));
                SetBrushColor(s.SubtlePressedBrush, ColorF(1f, 1f, 1f, 0.0419f));
                SetBrushColor(s.DividerBrush, ColorF(1f, 1f, 1f, 0.0837f));
                if (s.LastBackdropColor == 0xFFFFFFFF)
                    SetBrushColor(s.BackdropBrush, ColorF(0.12f, 0.12f, 0.12f, 1f));
            }
        }

        private static void SetHoverAlphaBrush(IComObject<ID2D1Brush> brush, bool light, float progress)
        {
            float baseA = light ? 0.0373f : 0.0605f;
            float rgb = light ? 0f : 1f;
            SetBrushColor(brush, ColorF(rgb, rgb, rgb, baseA * Math.Clamp(progress, 0f, 1f)));
        }

        private static void SetPrimaryAlphaBrush(IComObject<ID2D1Brush> brush, bool light, float alpha)
        {
            float rgb = light ? 0f : 1f;
            float baseA = light ? 0.894f : 1.0f;
            SetBrushColor(brush, ColorF(rgb, rgb, rgb, baseA * Math.Clamp(alpha, 0f, 1f)));
        }

        private static void SetLyricAlphaBrushes(IComObject<ID2D1Brush> mainBrush, IComObject<ID2D1Brush> transBrush, bool light, float alpha)
        {
            float a = Math.Clamp(alpha, 0f, 1f);
            float rgb = light ? 0f : 1f;
            SetBrushColor(mainBrush, ColorF(rgb, rgb, rgb, (light ? 0.894f : 1.0f) * a));
            SetBrushColor(transBrush, ColorF(rgb, rgb, rgb, (light ? 0.606f : 0.786f) * a));
        }

        private static bool IsDeviceLostHr(HRESULT hr)
        {
            int code = hr.Value;
            return code == unchecked((int)0x887A0005)
                || code == unchecked((int)0x887A0007)
                || code == unchecked((int)0x8899000C);
        }

        private void OnDeviceLost(string site, HRESULT hr)
        {
            if (_dev == null || _dev.DeviceLost) return;
            _dev.DeviceLost = true;
            Logger.Warn($"MediaTaskbarWindow 共用裝置遺失 ({site}, hr=0x{hr.Value:X8})，待下個週期統一重建");
            ReleaseSurfaceDeviceResources(_mediaSlot);
            ReleaseSurfaceDeviceResources(_lyricsSlot);
            ReleaseSharedGpuOnly(_dev);
        }

        private void TryRecoverSharedDevice()
        {
            if (_dev == null || !_dev.DeviceLost) return;
            try
            {
                ReleaseSurfaceDeviceResources(_mediaSlot);
                ReleaseSurfaceDeviceResources(_lyricsSlot);
                ReleaseSharedDevice(_dev);
                CreateSharedDevice(_dev);
                _dev.DeviceLost = false;
                UpdateLayoutAndSurfaces(initial: false);
                RenderBothAndSyncTimer(force: true);
                Logger.Info("MediaTaskbarWindow 共用 D3D/D2D 裝置已統一重建");
            }
            catch { }
        }

        private static void ReleaseSurfaceDeviceResources(SurfaceSlot s)
        {
            if (s == null) return;
            try { s.DCompVisual?.SetContent(null); } catch { }
            try { s.DCompTarget?.SetRoot(null); } catch { }
            try { if (s.DCompTarget != null) Marshal.FinalReleaseComObject(s.DCompTarget); } catch { }
            try { if (s.DCompVisual != null) Marshal.FinalReleaseComObject(s.DCompVisual); } catch { }
            s.DCompTarget = null;
            s.DCompVisual = null;

            try { s.D2dContext?.SetTarget(null); } catch { }
            ReleaseCom(ref s.EdgeFadeMask);
            s.EdgeFadeMaskLeftDip = 0f;
            s.EdgeFadeMaskWidthDip = 0f;
            ReleaseCom(ref s.RightFadeMask);
            s.RightFadeMaskLeftDip = 0f;
            s.RightFadeMaskWidthDip = 0f;
            ReleaseCom(ref s.HoverGradientMask);
            s.HoverGradientMaskWidthDip = 0f;
            ReleaseCom(ref s.CoverD2dBitmap);
            s.MediaTitleStrip?.Dispose(); s.MediaTitleStrip = null;
            s.MediaArtistStrip?.Dispose(); s.MediaArtistStrip = null;
            s.LyricMainStrip?.Dispose(); s.LyricMainStrip = null;
            s.LyricTransStrip?.Dispose(); s.LyricTransStrip = null;
            ReleaseCom(ref s.BackBufferBitmap);
            ReleaseCom(ref s.BackBufferSurface);
            ReleaseCom(ref s.PrimaryBrush);
            ReleaseCom(ref s.SecondaryBrush);
            ReleaseCom(ref s.TertiaryBrush);
            ReleaseCom(ref s.SubtleHoverBrush);
            ReleaseCom(ref s.SubtlePressedBrush);
            ReleaseCom(ref s.DividerBrush);
            ReleaseCom(ref s.AnimHoverBrush);
            ReleaseCom(ref s.BtnGlyphBrush);
            ReleaseCom(ref s.LyricMainBrush);
            ReleaseCom(ref s.LyricTransBrush);
            ReleaseCom(ref s.LyricOldMainBrush);
            ReleaseCom(ref s.LyricOldTransBrush);
            ReleaseCom(ref s.BackdropBrush);
            ReleaseCom(ref s.D2dContext);
            ReleaseCom(ref s.SwapChain);
            s.SwapWidthPx = 0;
            s.SwapHeightPx = 0;
        }

        private static void ReleaseSharedGpuOnly(SharedDevice dev)
        {
            if (dev == null) return;
            try { dev.DComp?.Object?.Commit(); } catch { }
            ReleaseCom(ref dev.DComp);
            ReleaseCom(ref dev.D2dDevice);
            ReleaseCom(ref dev.D2dFactory);
            ReleaseCom(ref dev.DxgiFactory);
            dev.DxgiDevice1 = null;
            dev.DxgiDevice = null;
            ReleaseCom(ref dev.D3dDevice);
        }

        private static void ReleaseTextFormats(SharedDevice dev)
        {
            ReleaseCom(ref dev.TitleFormat);
            ReleaseCom(ref dev.ArtistFormat);
            ReleaseCom(ref dev.MiniBoldFormat);
            ReleaseCom(ref dev.MiniSubFormat);
            ReleaseCom(ref dev.TitleScrollFormat);
            ReleaseCom(ref dev.ArtistScrollFormat);
            ReleaseCom(ref dev.MiniBoldScrollFormat);
            ReleaseCom(ref dev.MiniSubScrollFormat);
            ReleaseCom(ref dev.IdleTextFormat);
            ReleaseCom(ref dev.LyricSingleFormat);
            ReleaseCom(ref dev.LyricBiMainFormat);
            ReleaseCom(ref dev.LyricBiTransFormat);
            ReleaseCom(ref dev.IconGlyphFormat);
            ReleaseCom(ref dev.CoverGlyphFormat);
            dev.FormatTier = (HeightTier)(-1);
        }

        private static void ReleaseSharedDevice(SharedDevice dev)
        {
            if (dev == null) return;
            ReleaseSharedGpuOnly(dev);
            ReleaseTextFormats(dev);
            try { if (dev.TextRenderingParams != null) Marshal.ReleaseComObject(dev.TextRenderingParams); } catch { }
            dev.TextRenderingParams = null;
            ReleaseCom(ref dev.DWriteFactory);
        }

        private static void ReleaseCom<T>(ref IComObject<T> obj)
        {
            try { obj?.Dispose(); }
            catch { }
            finally { obj = null; }
        }

        private static void SampleClassicalBackdrop(SurfaceSlot s)
        {
            if (s == null || !s.WindowShown || s.BackdropBrush == null || s.Hwnd == IntPtr.Zero) return;
            if (!GetWindowRect(s.Hwnd, out RECT rc)) return;
            int x = Math.Max(0, rc.Left - 2);
            int y = (rc.Top + rc.Bottom) / 2;
            IntPtr dc = GetDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) return;
            uint c = GetPixel(dc, x, y);
            ReleaseDC(IntPtr.Zero, dc);
            if (c == 0xFFFFFFFF || c == s.LastBackdropColor) return;
            s.LastBackdropColor = c;
            SetBrushColor(s.BackdropBrush, ColorF((c & 0xFF) / 255f, ((c >> 8) & 0xFF) / 255f, ((c >> 16) & 0xFF) / 255f, 1f));
            s.LastRenderHash = 0;
        }

        // ==================== 數學、曲線、高度分級與輔助 ====================

        private static HeightTier ResolveHeightTier(float taskbarHeightDip)
        {
            if (taskbarHeightDip >= 44f) return HeightTier.Standard;
            if (taskbarHeightDip >= 36f) return HeightTier.Compact;
            return HeightTier.Mini;
        }

        private static float SnapDip(float dip, float scale) => (float)(Math.Round(dip * scale) / scale);

        private static long MsToTicks(int ms) => (long)(ms * Stopwatch.Frequency / 1000.0);

        private static bool AdvanceLinear(ref float cur, float from, float target, long startTicks, int durMs, long now)
        {
            if (Math.Abs(cur - target) < 0.001f) { cur = target; return false; }
            if (durMs <= 0) { cur = target; return true; }
            double t = Math.Clamp((now - startTicks) * 1000.0 / (Stopwatch.Frequency * durMs), 0.0, 1.0);
            cur = from + (target - from) * (float)t;
            if (t >= 1.0) cur = target;
            return true;
        }

        private static bool AdvanceEased(ref float cur, float from, float target, long startTicks, int durMs, long now, bool easeOut)
        {
            if (Math.Abs(cur - target) < 0.001f) { cur = target; return false; }
            if (durMs <= 0) { cur = target; return true; }
            float t = (float)Math.Clamp((now - startTicks) * 1000.0 / (Stopwatch.Frequency * durMs), 0.0, 1.0);
            float e = easeOut ? CubicBezier(0f, 0f, 0f, 1f, t) : t;
            cur = from + (target - from) * e;
            if (t >= 1f) cur = target;
            return true;
        }

        /// <summary>精確計算標準 CSS <c>cubic-bezier(x1, y1, x2, y2)</c>（牛頓迭代求參數 u）。</summary>
        private static float CubicBezier(float x1, float y1, float x2, float y2, float x)
        {
            if (x <= 0f) return 0f;
            if (x >= 1f) return 1f;
            float u = x;
            for (int i = 0; i < 6; i++)
            {
                float inv = 1f - u;
                float cx = 3f * inv * inv * u * x1 + 3f * inv * u * u * x2 + u * u * u;
                float dx = 3f * inv * inv * x1 + 6f * inv * u * (x2 - x1) + 3f * u * u * (1f - x2);
                if (Math.Abs(dx) < 1e-5f) break;
                u = Math.Clamp(u - (cx - x) / dx, 0f, 1f);
            }
            float iu = 1f - u;
            return 3f * iu * iu * u * y1 + 3f * iu * u * u * y2 + u * u * u;
        }

        private static bool ReadClientAreaAnimation()
        {
            try { return SystemParametersInfo(SPI_GETCLIENTAREAANIMATION, 0, out bool on, 0) ? on : true; }
            catch { return true; }
        }

        private static D2D1_BITMAP_PROPERTIES1 BitmapProps(uint dpi) => new D2D1_BITMAP_PROPERTIES1
        {
            pixelFormat = new D2D1_PIXEL_FORMAT
            {
                format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED,
            },
            dpiX = dpi,
            dpiY = dpi,
            bitmapOptions = D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
            colorContext = IntPtr.Zero,
        };

        private static _D3DCOLORVALUE ColorF(float r, float g, float b, float a) => new _D3DCOLORVALUE { r = r, g = g, b = b, a = a };
        private static bool Contains(D2D_RECT_F r, float x, float y) => x >= r.left && x <= r.right && y >= r.top && y <= r.bottom;

        // ---- Win32 P/Invoke ----
        private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
        [StructLayout(LayoutKind.Sequential)] private struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public IntPtr hwndTrack; public uint dwHoverTime; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize, style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground;
            public string lpszMenuName, lpszClassName;
            public IntPtr hIconSm;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string lpString);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr child, IntPtr parent);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
        [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint ms, IntPtr proc);
        [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hwnd, IntPtr id);
        [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
        [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
        [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr inst, IntPtr name);
        [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tme);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
        [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint dwProcessId);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
        [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hWinEventHook);
        [DllImport("user32.dll")] private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, out bool pvParam, uint fWinIni);
        [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int idx);
        [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int idx, IntPtr val);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr hdc, int x, int y);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
    }
}
