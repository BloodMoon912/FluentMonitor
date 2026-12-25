using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using DirectN;
using Microsoft.Win32;

namespace FluentMonitor
{
    /// <summary>
    /// 純桌面背景層音訊視覺化視窗（專用 STA 執行緒＋獨立節拍器）：
    /// <list type="bullet">
    /// <item>透過 <see cref="AudioVizInterop.FindDesktopWorkerW"/> 嵌入桌面背景層（位於桌面圖示與所有普通視窗後方，完全點擊穿透且相容 Wallpaper Engine）。</item>
    /// <item>使用 Direct3D 11 硬體加速（失敗自動回退單執行緒 WARP，避免 60 FPS 高斯光暈佔用多核 CPU 與推高電源用量）＋ Direct2D 1.1 ＋ DirectComposition <c>Present(0, 0)</c> 非阻塞呈現。</item>
    /// <item>支援多顯示器穩定 ID、全螢幕與視窗矩形遮蔽防抖暫停（仿 Lively Wallpaper＋鎖定畫面即停）、靜音平緩淡出零喚醒休眠、桌布變更重抓模糊與 Explorer 重啟自動復原。</item>
    /// </list>
    /// </summary>
    internal sealed class DesktopAudioVisualizerWindow : IDisposable
    {
        private const string OverlayClassName = "FluentMonitorDesktopAudioVizOverlay";
        private const string WatcherClassName = "FluentMonitorDesktopAudioVizWatcher";

        private const uint WM_PAINT = 0x000F;
        private const uint WM_ERASEBKGND = 0x0014;
        private const uint WM_SETTINGCHANGE = 0x001A;
        private const uint WM_WINDOWPOSCHANGED = 0x0047;
        private const uint WM_DISPLAYCHANGE = 0x007E;
        private const uint WM_NCHITTEST = 0x0084;
        private const uint WM_DWMCOLORIZATIONCOLORCHANGED = 0x0320;
        private const uint WM_APP_RENDER = 0x8010;
        private const uint WM_APP_CONFIG = 0x8011;
        private const uint WM_APP_STOP = 0x8012;
        private const uint WM_APP_RESTART = 0x8013;
        private const uint WM_APP_SESSION_LOCK = 0x8014;

        private const int GWL_STYLE = -16;
        private const uint WS_CLIPSIBLINGS = 0x04000000;
        private const uint SWP_NOREDRAW = 0x0008;
        private static readonly IntPtr HTTRANSPARENT = new IntPtr(-1);

        private const int TimerIdHealthAndFullscreen = 1;
        private const int TimerIdWallpaperRefresh = 2;

        // 行程生命週期靜態委派，防止 WndProc Thunk 被 GC 回收（gotchas §2）
        private static readonly WindowInterop.WndProc StaticOverlayWndProc = OverlayWndProc;
        private static readonly WindowInterop.WndProc StaticWatcherWndProc = WatcherWndProc;
        private static readonly uint WM_TASKBARCREATED = RegisterWindowMessageW("TaskbarCreated");
        private static readonly object _classLock = new object();
        private static bool _classesRegistered;

        private readonly AudioSpectrumAnalyzer _analyzer;
        private readonly AlbumColorExtractor _albumColors;
        private readonly Action<bool> _onFullscreenPauseChanged;
        private readonly AudioVizRenderer _renderer = new AudioVizRenderer();
        private readonly object _cfgLock = new object();
        private readonly AutoResetEvent _pacerWake = new AutoResetEvent(false);

        private AudioVizConfig _config = new AudioVizConfig();
        private Thread _staThread;
        private Thread _pacerThread;
        private volatile bool _stopping;
        private volatile bool _fullscreenPaused;
        private volatile bool _sessionLocked;
        private int _renderPending;
        private int _configPending;
        private IntPtr _watcherHwnd;
        private IntPtr _overlayHwnd;
        private IntPtr _workerWHwnd;
        private IntPtr _defViewSibling;
        private SessionSwitchEventHandler _sessionSwitchHandler;

        // 裝置資源（僅由 STA 執行緒建立、使用與釋放）
        private IComObject<ID3D11Device> _d3dDevice;
        private IDXGIDevice _dxgiDevice;
        private IDXGIDevice1 _dxgiDevice1;
        private IComObject<IDXGIFactory2> _dxgiFactory;
        private IComObject<ID2D1Factory1> _d2dFactory;
        private IComObject<ID2D1Device> _d2dDevice;
        private IComObject<IDXGISwapChain1> _swapChain;
        private IComObject<ID2D1DeviceContext> _d2dContext;
        private IComObject<IDXGISurface> _backBufferSurface;
        private IComObject<ID2D1Bitmap1> _backBufferBitmap;
        private IComObject<IDCompositionDevice> _dcompDevice;
        private IDCompositionTarget _dcompTarget;
        private IDCompositionVisual _dcompVisual;

        // 幾何與執行期狀態
        private OverlayGeometry _geo;
        private int _swapWidth;
        private int _swapHeight;
        private bool _suppressWpResize;
        private uint _accentColorArgb = 0xFF0078D4u;
        private long _lastWallpaperTicks;
        private long _lastFrameQpc;
        private long _originQpc = Stopwatch.GetTimestamp();
        private float _visibilityAlpha = 1f;
        private volatile bool _clearedToTransparent;
        private int _fsConsecutiveHits;
        private string _pauseReason = "";
        private bool _needReconnect;
        private bool _fastReconnect;
        private string _restartReason;
        private bool _loggedFirstVisibleFrame;

        private struct OverlayGeometry
        {
            public IntPtr MonitorHandle;
            public int ScreenX;
            public int ScreenY;
            public int Width;
            public int Height;
            public float ContentLeft;
            public float ContentTop;
            public float ContentWidth;
            public float ContentHeight;
            public float DpiScale;
        }

        public DesktopAudioVisualizerWindow(
            AudioSpectrumAnalyzer analyzer,
            AlbumColorExtractor albumColors,
            Action<bool> onFullscreenPauseChanged)
        {
            _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
            _albumColors = albumColors ?? throw new ArgumentNullException(nameof(albumColors));
            _onFullscreenPauseChanged = onFullscreenPauseChanged;
        }

        public void NotifyAudioActivity()
        {
            if (!_stopping && !_fullscreenPaused && !_sessionLocked)
                _pacerWake.Set();
        }

        public void UpdateConfig(AudioVizConfig config)
        {
            if (config == null) return;
            lock (_cfgLock) _config = config;
            _pacerWake.Set();
            IntPtr w = _watcherHwnd;
            if (w != IntPtr.Zero && !_stopping && Interlocked.CompareExchange(ref _configPending, 1, 0) == 0)
            {
                if (!WindowInterop.PostMessageW(w, WM_APP_CONFIG, IntPtr.Zero, IntPtr.Zero))
                    Interlocked.Exchange(ref _configPending, 0);
            }
        }

        /// <summary>
        /// 僅單獨重啟桌面音樂條覆蓋層視窗與 DirectComposition 管線（保留主程式與音訊擷取執行緒不中斷），
        /// 以徹底重建透明表面。
        /// </summary>
        public void RequestRestart(string reason = null)
        {
            IntPtr w = _watcherHwnd;
            if (w == IntPtr.Zero || _stopping) return;
            lock (_cfgLock) _restartReason = reason ?? "手動重啟";
            WindowInterop.PostMessageW(w, WM_APP_RESTART, IntPtr.Zero, IntPtr.Zero);
        }

        public void Start(AudioVizConfig config)
        {
            lock (_cfgLock) _config = config ?? new AudioVizConfig();
            if (_staThread != null && _staThread.IsAlive)
            {
                UpdateConfig(config);
                return;
            }

            _stopping = false;
            _fullscreenPaused = false;
            _sessionLocked = false;
            SubscribeSessionSwitch();
            _staThread = new Thread(RunStaLoop)
            {
                IsBackground = true,
                Name = "DesktopAudioVisualizer",
            };
            _staThread.SetApartmentState(ApartmentState.STA);
            _staThread.Start();
        }

        public void Stop()
        {
            _stopping = true;
            _pacerWake.Set();
            UnsubscribeSessionSwitch();
            StopPacerThread();
            IntPtr w = _watcherHwnd;
            if (w != IntPtr.Zero)
            {
                try { WindowInterop.PostMessageW(w, WM_APP_STOP, IntPtr.Zero, IntPtr.Zero); } catch { }
            }
            var t = _staThread;
            _staThread = null;
            if (t != null && t.IsAlive && Thread.CurrentThread != t)
            {
                t.Join(2000);
            }
            _fullscreenPaused = false;
            _sessionLocked = false;
        }

        private void SubscribeSessionSwitch()
        {
            if (_sessionSwitchHandler != null) return;
            _sessionSwitchHandler = (s, e) =>
            {
                if (e.Reason == SessionSwitchReason.SessionLock || e.Reason == SessionSwitchReason.RemoteDisconnect)
                {
                    _sessionLocked = true;
                    IntPtr w = _watcherHwnd;
                    if (w != IntPtr.Zero) WindowInterop.PostMessageW(w, WM_APP_SESSION_LOCK, new IntPtr(1), IntPtr.Zero);
                }
                else if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.RemoteConnect)
                {
                    _sessionLocked = false;
                    IntPtr w = _watcherHwnd;
                    if (w != IntPtr.Zero) WindowInterop.PostMessageW(w, WM_APP_SESSION_LOCK, IntPtr.Zero, IntPtr.Zero);
                }
            };
            try { SystemEvents.SessionSwitch += _sessionSwitchHandler; } catch { }
        }

        private void UnsubscribeSessionSwitch()
        {
            var h = _sessionSwitchHandler;
            _sessionSwitchHandler = null;
            if (h != null)
            {
                try { SystemEvents.SessionSwitch -= h; } catch { }
            }
        }

        public void Dispose() => Stop();

        // ==================== STA 主迴圈（含 Explorer 重啟自動重建） ====================

        private void RunStaLoop()
        {
            try
            {
                try { WindowInterop.SetThreadDpiAwarenessContext(WindowInterop.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); } catch { }
                EnsureClassesRegistered();

                while (!_stopping)
                {
                    _needReconnect = false;
                    _fastReconnect = false;
                    _loggedFirstVisibleFrame = false;
                    Interlocked.Exchange(ref _configPending, 0);
                    _accentColorArgb = AudioVizInterop.ReadWindowsAccentColorArgb();
                    _lastWallpaperTicks = AudioVizInterop.GetWallpaperLastWriteUtcTicks();
                    _originQpc = Stopwatch.GetTimestamp();
                    _lastFrameQpc = _originQpc;
                    _fsConsecutiveHits = 0;

                    IntPtr hInst = WindowInterop.GetModuleHandleW(null);
                    GCHandle selfHandle = GCHandle.Alloc(this);
                    IntPtr selfPtr = GCHandle.ToIntPtr(selfHandle);

                    try
                    {
                        _watcherHwnd = WindowInterop.CreateWindowExW(
                            WindowInterop.WS_EX_TOOLWINDOW | WindowInterop.WS_EX_NOACTIVATE,
                            WatcherClassName,
                            "FluentMonitorAudioVizWatcher",
                            WindowInterop.WS_POPUP,
                            0, 0, 0, 0,
                            IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
                        if (_watcherHwnd == IntPtr.Zero)
                        {
                            Thread.Sleep(1500);
                            continue;
                        }
                        WindowInterop.SetWindowLongPtr(_watcherHwnd, WindowInterop.GWLP_USERDATA, selfPtr);

                        _workerWHwnd = AudioVizInterop.FindDesktopWorkerW(out _defViewSibling);
                        if (_workerWHwnd == IntPtr.Zero)
                        {
                            Logger.WarnOnce("audioviz-no-workerw", "找不到桌面 WorkerW，稍後重試嵌入桌面音樂條");
                            DestroyWatcher();
                            Thread.Sleep(1500);
                            continue;
                        }

                        AudioVizConfig cfg = SnapshotConfig();
                        _geo = ComputeGeometry(cfg);

                        // 採用與工作列覆蓋層相同的純 DirectComposition 無重定向表面架構（gotchas §45、§77）：
                        // 先以 WS_POPUP + WS_EX_NOREDIRECTIONBITMAP（不可見）建立，再切為 WS_CHILD 並 SetParent 嵌入桌面層。
                        // 嚴禁使用 WS_EX_LAYERED + SetLayeredWindowAttributes(255) 卻缺 WS_EX_NOREDIRECTIONBITMAP，
                        // 否則調整設定觸發 SetWindowPos 縮放時，DWM 會把零填滿的 GDI 重定向表面以不透明黑底疊在視覺樹後方。
                        _overlayHwnd = WindowInterop.CreateWindowExW(
                            WindowInterop.WS_EX_NOREDIRECTIONBITMAP
                            | AudioVizInterop.WS_EX_TRANSPARENT
                            | WindowInterop.WS_EX_NOACTIVATE
                            | WindowInterop.WS_EX_TOOLWINDOW,
                            OverlayClassName,
                            "FluentMonitorDesktopAudioViz",
                            WindowInterop.WS_POPUP,
                            _geo.ScreenX, _geo.ScreenY, _geo.Width, _geo.Height,
                            IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

                        if (_overlayHwnd == IntPtr.Zero)
                        {
                            Logger.Warn($"建立桌面音樂條覆蓋視窗失敗 (err={Marshal.GetLastWin32Error()})");
                            DestroyWatcher();
                            Thread.Sleep(1500);
                            continue;
                        }

                        WindowInterop.SetWindowLongPtr(_overlayHwnd, WindowInterop.GWLP_USERDATA, selfPtr);

                        // 跨執行緒 SetParent 嵌入桌面層（5×250ms 重試＋GA_PARENT 核驗，避免孤立頂層窗殘留）
                        bool embedded = false;
                        for (int attempt = 0; attempt < 5 && !_stopping; attempt++)
                        {
                            uint style = (uint)WindowInterop.GetWindowLongPtr(_overlayHwnd, GWL_STYLE);
                            style = (style & ~WindowInterop.WS_POPUP) | WindowInterop.WS_CHILD | WS_CLIPSIBLINGS;
                            WindowInterop.SetWindowLongPtr(_overlayHwnd, GWL_STYLE, (IntPtr)style);
                            WindowInterop.SetParent(_overlayHwnd, _workerWHwnd);
                            if (WindowInterop.GetAncestor(_overlayHwnd, WindowInterop.GA_PARENT) == _workerWHwnd)
                            {
                                embedded = true;
                                break;
                            }
                            Thread.Sleep(250);
                        }

                        if (!embedded)
                        {
                            Logger.Warn($"桌面音樂條嵌入 WorkerW 失敗 (err={Marshal.GetLastWin32Error()})，銷毀本輪視窗並重試");
                            TeardownSession();
                            Thread.Sleep(1000);
                            continue;
                        }

                        var pt = new WindowInterop.POINT { x = _geo.ScreenX, y = _geo.ScreenY };
                        AudioVizInterop.ScreenToClient(_workerWHwnd, ref pt);
                        _suppressWpResize = true;
                        try
                        {
                            IntPtr insertAfter = (_defViewSibling != IntPtr.Zero && WindowInterop.IsWindow(_defViewSibling))
                                ? _defViewSibling
                                : IntPtr.Zero;
                            uint zFlag = insertAfter != IntPtr.Zero ? 0u : WindowInterop.SWP_NOZORDER;
                            WindowInterop.SetWindowPos(
                                _overlayHwnd, insertAfter,
                                pt.x, pt.y, _geo.Width, _geo.Height,
                                zFlag | WindowInterop.SWP_NOACTIVATE | SWP_NOREDRAW);
                        }
                        finally { _suppressWpResize = false; }

                        if (!CreateDeviceAndSwapChain(_geo.Width, _geo.Height))
                        {
                            Logger.Warn("桌面音樂條 D3D11/D2D1/DirectComposition 初始化失敗，稍後重試");
                            TeardownSession();
                            Thread.Sleep(2000);
                            continue;
                        }

                        RefreshWallpaperBlurIfNeeded(cfg);
                        _visibilityAlpha = cfg.SilentBehavior == AudioVizSilentBehavior.FadeOut ? 0f : 1f;
                        _clearedToTransparent = false;
                        _renderer.ResetAnimationState();

                        // 啟動時先檢查一次全螢幕／遮蔽／鎖屏狀態並先繪製首幀透明表面，再顯示視窗
                        if (EvaluatePauseReason(cfg, out string initPauseReason))
                        {
                            SetFullscreenPaused(true, initPauseReason);
                        }
                        else
                        {
                            SetFullscreenPaused(false, "");
                            RenderOnce();
                        }

                        WindowInterop.ShowWindow(_overlayHwnd, WindowInterop.SW_SHOWNOACTIVATE);
                        EnsureZOrderBehindDesktopIcons();
                        try { _dcompDevice?.Object?.Commit(); } catch { }

                        PowerInterop.SetCoalescableTimerOrFallback(_watcherHwnd, (IntPtr)TimerIdHealthAndFullscreen, 500, 100);
                        StartPacerThread();
                        Logger.Info($"桌面音樂條已就緒：{_geo.Width}x{_geo.Height} @({_geo.ScreenX},{_geo.ScreenY}) dpi={_geo.DpiScale:F2} (NoRedirectionBitmap)");

                        while (WindowInterop.GetMessageW(out WindowInterop.MSG msg, IntPtr.Zero, 0, 0) > 0)
                        {
                            WindowInterop.TranslateMessage(ref msg);
                            WindowInterop.DispatchMessageW(ref msg);
                        }

                        StopPacerThread();
                        TeardownSession();
                    }
                    finally
                    {
                        DrainQuitMessages();
                        if (selfHandle.IsAllocated) selfHandle.Free();
                    }

                    if (!_stopping)
                        Thread.Sleep(_fastReconnect ? 60 : (_needReconnect ? 500 : 1500));
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"DesktopAudioVisualizer STA 執行緒異常: {ex.Message}");
            }
            finally
            {
                StopPacerThread();
                TeardownSession();
            }
        }

        // ==================== 高精度幀率節拍執行緒 ====================

        private void StartPacerThread()
        {
            StopPacerThread();
            _renderPending = 0;
            _pacerThread = new Thread(PacerThreadLoop)
            {
                IsBackground = true,
                Name = "AudioVizRenderPacer",
            };
            _pacerThread.Start();
        }

        private void StopPacerThread()
        {
            var pt = _pacerThread;
            _pacerThread = null;
            _pacerWake.Set();
            if (pt != null && pt.IsAlive && Thread.CurrentThread != pt)
            {
                pt.Join(500);
            }
            Interlocked.Exchange(ref _renderPending, 0);
        }

        private void PacerThreadLoop()
        {
            long lastTickMs = 0;
            while (!_stopping && _pacerThread == Thread.CurrentThread)
            {
                IntPtr overlay = _overlayHwnd;
                if (overlay == IntPtr.Zero || _fullscreenPaused || _sessionLocked)
                {
                    lastTickMs = 0;
                    _pacerWake.WaitOne(500);
                    continue;
                }

                AudioVizConfig cfg = SnapshotConfig();
                int fps = Math.Clamp(cfg.TargetFps, 15, 144);
                int intervalMs = Math.Max(6, (int)Math.Round(1000.0 / fps));

                // 靜音省電判定：FadeOut 完全透明隱藏時直接阻塞等待音訊喚醒（真正 0 FPS）；
                // IdleBars 或尚未淡完則維持平滑更新／200ms 省電間隔，不再每 20ms 空轉喚醒。
                _analyzer.CopySnapshot(null, null, out float peak, out long lastAudible);
                long nowMs = Environment.TickCount64;
                bool silentLong = cfg.PauseWhenSilentSeconds > 0
                    && peak <= 0.002f
                    && (lastAudible == 0 || nowMs - lastAudible > cfg.PauseWhenSilentSeconds * 1000L);

                if (silentLong && cfg.SilentBehavior == AudioVizSilentBehavior.FadeOut && _clearedToTransparent && _visibilityAlpha <= 0.002f)
                {
                    lastTickMs = 0;
                    _pacerWake.WaitOne(1000);
                    continue;
                }

                if (silentLong && (cfg.SilentBehavior == AudioVizSilentBehavior.IdleBars || _visibilityAlpha <= 0.002f))
                {
                    intervalMs = 200;
                }

                if (lastTickMs != 0 && (nowMs - lastTickMs) < intervalMs)
                {
                    int remain = (int)(intervalMs - (nowMs - lastTickMs));
                    if (remain > 0) _pacerWake.WaitOne(remain);
                    continue;
                }
                lastTickMs = nowMs;

                if (Interlocked.CompareExchange(ref _renderPending, 1, 0) == 0)
                {
                    if (!WindowInterop.PostMessageW(overlay, WM_APP_RENDER, IntPtr.Zero, IntPtr.Zero))
                        Interlocked.Exchange(ref _renderPending, 0);
                }
            }
        }

        // ==================== WndProc（絕不讓例外逃出） ====================

        private static IntPtr WatcherWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                IntPtr ptr = WindowInterop.GetWindowLongPtr(hwnd, WindowInterop.GWLP_USERDATA);
                var self = ptr != IntPtr.Zero ? GCHandle.FromIntPtr(ptr).Target as DesktopAudioVisualizerWindow : null;
                if (self != null)
                {
                    if (WM_TASKBARCREATED != 0 && msg == WM_TASKBARCREATED)
                    {
                        self._needReconnect = true;
                        WindowInterop.PostQuitMessage(0);
                        return IntPtr.Zero;
                    }

                    switch (msg)
                    {
                        case WM_APP_STOP:
                        case WindowInterop.WM_CLOSE:
                            WindowInterop.PostQuitMessage(0);
                            return IntPtr.Zero;

                        case WM_APP_CONFIG:
                            Interlocked.Exchange(ref self._configPending, 0);
                            self.ApplyConfigOnSta();
                            return IntPtr.Zero;

                        case WM_APP_RESTART:
                        {
                            string reason;
                            lock (self._cfgLock) reason = self._restartReason ?? "手動重啟";
                            self.RequestStandaloneOverlayRestart(reason);
                            return IntPtr.Zero;
                        }

                        case WM_APP_SESSION_LOCK:
                        {
                            bool locked = wParam != IntPtr.Zero;
                            if (locked)
                                self.SetFullscreenPaused(true, "鎖定畫面");
                            else
                                self.OnHealthAndFullscreenTick();
                            return IntPtr.Zero;
                        }

                        case WM_DISPLAYCHANGE:
                            self.HandleDisplayOrGeometryChange(refreshWallpaper: true);
                            return IntPtr.Zero;

                        case WM_SETTINGCHANGE:
                            self._accentColorArgb = AudioVizInterop.ReadWindowsAccentColorArgb();
                            self.CheckWallpaperChanged();
                            return IntPtr.Zero;

                        case WM_DWMCOLORIZATIONCOLORCHANGED:
                            self._accentColorArgb = AudioVizInterop.ReadWindowsAccentColorArgb();
                            return IntPtr.Zero;

                        case WindowInterop.WM_TIMER:
                            int id = wParam.ToInt32();
                            if (id == TimerIdHealthAndFullscreen)
                                self.OnHealthAndFullscreenTick();
                            else if (id == TimerIdWallpaperRefresh)
                            {
                                WindowInterop.KillTimer(hwnd, (IntPtr)TimerIdWallpaperRefresh);
                                self.RefreshWallpaperBlurIfNeeded(self.SnapshotConfig());
                            }
                            return IntPtr.Zero;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("audioviz-watcher-wndproc", $"桌面音樂條 WatcherWndProc 例外: {ex.Message}");
            }
            return WindowInterop.DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        private static IntPtr OverlayWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                IntPtr ptr = WindowInterop.GetWindowLongPtr(hwnd, WindowInterop.GWLP_USERDATA);
                var self = ptr != IntPtr.Zero ? GCHandle.FromIntPtr(ptr).Target as DesktopAudioVisualizerWindow : null;
                if (self != null)
                {
                    switch (msg)
                    {
                        case WindowInterop.WM_MOUSEACTIVATE:
                            return (IntPtr)WindowInterop.MA_NOACTIVATE;

                        case WM_NCHITTEST:
                            return HTTRANSPARENT;

                        case WM_ERASEBKGND:
                            return (IntPtr)1;

                        case WM_PAINT:
                            ValidateRect(hwnd, IntPtr.Zero);
                            return IntPtr.Zero;

                        case WM_APP_RENDER:
                            Interlocked.Exchange(ref self._renderPending, 0);
                            if (!self._stopping && !self._fullscreenPaused)
                                self.RenderOnce();
                            return IntPtr.Zero;

                        case WM_WINDOWPOSCHANGED:
                        {
                            var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                            if (!self._suppressWpResize
                                && (wp.flags & WindowInterop.SWP_NOSIZE) == 0
                                && !self._stopping
                                && wp.cx > 0 && wp.cy > 0
                                && (wp.cx != self._swapWidth || wp.cy != self._swapHeight))
                            {
                                if (self.ResizeSwapChainInPlace(wp.cx, wp.cy))
                                {
                                    if (!self._fullscreenPaused) self.RenderOnce();
                                    else self.ClearOverlayTransparent();
                                }
                                else
                                {
                                    self.RequestStandaloneOverlayRestart("WM_WINDOWPOSCHANGED 縮放失敗");
                                }
                            }
                            break;
                        }

                        case WindowInterop.WM_DESTROY:
                        case WindowInterop.WM_NCDESTROY:
                            if (!self._stopping)
                            {
                                self._needReconnect = true;
                                WindowInterop.PostQuitMessage(0);
                            }
                            return IntPtr.Zero;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("audioviz-overlay-wndproc", $"桌面音樂條 OverlayWndProc 例外: {ex.Message}");
            }
            return WindowInterop.DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x;
            public int y;
            public int cx;
            public int cy;
            public uint flags;
        }

        // ==================== 定期巡檢、設定熱更新與幾何計算 ====================

        private bool EvaluatePauseReason(AudioVizConfig cfg, out string reason)
        {
            if (_sessionLocked)
            {
                reason = "鎖定畫面";
                return true;
            }
            if (cfg.PauseOnFullscreen && AudioVizInterop.IsFullscreenActiveOnMonitor(_geo.MonitorHandle))
            {
                reason = "全螢幕應用";
                return true;
            }
            if (cfg.PauseWhenOccluded && _geo.Width > 0 && _geo.Height > 0)
            {
                var visRect = new WindowInterop.RECT
                {
                    left = _geo.ScreenX + (int)MathF.Floor(_geo.ContentLeft),
                    top = _geo.ScreenY + (int)MathF.Floor(_geo.ContentTop),
                    right = _geo.ScreenX + (int)MathF.Ceiling(_geo.ContentLeft + _geo.ContentWidth),
                    bottom = _geo.ScreenY + (int)MathF.Ceiling(_geo.ContentTop + _geo.ContentHeight),
                };
                if (AudioVizInterop.IsRectOccludedOnMonitor(_geo.MonitorHandle, visRect, _overlayHwnd))
                {
                    reason = "視窗遮擋桌面";
                    return true;
                }
            }
            reason = "";
            return false;
        }

        private void OnHealthAndFullscreenTick()
        {
            if (_stopping) return;

            // 檢查桌面父視窗、覆蓋視窗存活與嵌入不變量（Explorer 重啟、WorkerW 銷毀或父子關係脫離時自動單獨重啟）
            if (_workerWHwnd == IntPtr.Zero || !WindowInterop.IsWindow(_workerWHwnd)
                || _overlayHwnd == IntPtr.Zero || !WindowInterop.IsWindow(_overlayHwnd)
                || WindowInterop.GetAncestor(_overlayHwnd, WindowInterop.GA_PARENT) != _workerWHwnd)
            {
                _needReconnect = true;
                WindowInterop.PostQuitMessage(0);
                return;
            }
            EnsureZOrderBehindDesktopIcons();

            AudioVizConfig cfg = SnapshotConfig();
            if (EvaluatePauseReason(cfg, out string reason))
            {
                // 鎖定畫面立即暫停；全螢幕與遮蔽採連續 2 次命中（~1.0s）防抖
                if (_sessionLocked || ++_fsConsecutiveHits >= 2)
                    SetFullscreenPaused(true, reason);
            }
            else
            {
                _fsConsecutiveHits = 0;
                SetFullscreenPaused(false, "");
            }
        }

        private void SetFullscreenPaused(bool paused, string reason = "")
        {
            if (_fullscreenPaused == paused) return;
            _fullscreenPaused = paused;
            _pauseReason = paused ? reason : "";
            Logger.Info(paused ? $"桌面音樂條：偵測到{reason}，自動暫停" : "桌面音樂條：恢復桌面可見，恢復渲染");
            try { _onFullscreenPauseChanged?.Invoke(paused); } catch { }

            if (paused)
            {
                ClearOverlayTransparent();
                _renderer.ReleaseTransientOffscreenResources();
            }
            else
            {
                _lastFrameQpc = Stopwatch.GetTimestamp();
                _pacerWake.Set();
                RenderOnce();
            }
        }

        private void RequestStandaloneOverlayRestart(string reason)
        {
            if (_stopping || _needReconnect) return;
            Logger.Info($"桌面音樂條單獨重啟覆蓋層（原因：{reason}）");
            _fastReconnect = true;
            _needReconnect = true;
            WindowInterop.PostQuitMessage(0);
        }

        private void ApplyConfigOnSta()
        {
            AudioVizConfig cfg = SnapshotConfig();
            bool handledRenderOrRestart = HandleDisplayOrGeometryChange(refreshWallpaper: cfg.BackgroundEnabled && cfg.BackgroundBlur > 0);
            if (_needReconnect) return;
            if (!cfg.PauseOnFullscreen && !cfg.PauseWhenOccluded && !_sessionLocked && _fullscreenPaused)
                SetFullscreenPaused(false, "");
            if (!handledRenderOrRestart && !_fullscreenPaused)
                RenderOnce();
        }

        /// <returns>若已觸發單獨重啟或已在本次幾何調整中完成重繪，回傳 <c>true</c>。</returns>
        private bool HandleDisplayOrGeometryChange(bool refreshWallpaper)
        {
            if (_overlayHwnd == IntPtr.Zero || _workerWHwnd == IntPtr.Zero) return false;
            AudioVizConfig cfg = SnapshotConfig();
            OverlayGeometry prevGeo = _geo;
            OverlayGeometry nextGeo = ComputeGeometry(cfg);

            bool monitorChanged = prevGeo.MonitorHandle != IntPtr.Zero && nextGeo.MonitorHandle != prevGeo.MonitorHandle;
            bool dpiChanged = prevGeo.DpiScale > 0f && MathF.Abs(nextGeo.DpiScale - prevGeo.DpiScale) > 0.01f;
            bool sizeChanged = nextGeo.Width != prevGeo.Width || nextGeo.Height != prevGeo.Height
                || nextGeo.Width != _swapWidth || nextGeo.Height != _swapHeight;
            bool posChanged = nextGeo.ScreenX != prevGeo.ScreenX || nextGeo.ScreenY != prevGeo.ScreenY;
            _geo = nextGeo;

            // 跨顯示器或 DPI 變更時直接單獨重啟覆蓋層視窗，確保全新透明表面與正確 DPI 合成
            if (monitorChanged || dpiChanged)
            {
                RequestStandaloneOverlayRestart(monitorChanged ? "切換目標顯示器" : "顯示器 DPI 變更");
                return true;
            }

            bool rendered = false;
            if (sizeChanged)
            {
                if (!ResizeSwapChainInPlace(_geo.Width, _geo.Height))
                {
                    RequestStandaloneOverlayRestart($"SwapChain 縮放失敗 ({prevGeo.Width}x{prevGeo.Height}→{_geo.Width}x{_geo.Height})");
                    return true;
                }
            }

            if (refreshWallpaper && cfg.BackgroundEnabled && cfg.BackgroundBlur > 0)
            {
                RefreshWallpaperBlurIfNeeded(cfg);
            }
            else if (!cfg.BackgroundEnabled || cfg.BackgroundBlur <= 0)
            {
                _renderer.SetWallpaperBlurSource(_d2dContext?.Object, null, 0, 0, 0, _geo.DpiScale);
            }

            if (sizeChanged)
            {
                // 先以新尺寸完成一幀透明繪製並 Present，再同步套用視窗邊界與 Commit，避免縮放殘影或黑閃
                if (!_fullscreenPaused) RenderOnce();
                else ClearOverlayTransparent();
                if (_needReconnect) return true;
                rendered = true;
            }

            if (sizeChanged || posChanged)
            {
                var pt = new WindowInterop.POINT { x = _geo.ScreenX, y = _geo.ScreenY };
                AudioVizInterop.ScreenToClient(_workerWHwnd, ref pt);
                uint swpFlags = WindowInterop.SWP_NOZORDER | WindowInterop.SWP_NOACTIVATE | SWP_NOREDRAW;
                if (!sizeChanged) swpFlags |= WindowInterop.SWP_NOSIZE;
                if (!posChanged) swpFlags |= WindowInterop.SWP_NOMOVE;

                _suppressWpResize = true;
                try
                {
                    WindowInterop.SetWindowPos(_overlayHwnd, IntPtr.Zero, pt.x, pt.y, _geo.Width, _geo.Height, swpFlags);
                }
                finally { _suppressWpResize = false; }

                EnsureZOrderBehindDesktopIcons();
                try { _dcompDevice?.Object?.Commit(); } catch { }
            }

            return rendered;
        }

        private void CheckWallpaperChanged()
        {
            AudioVizConfig cfg = SnapshotConfig();
            if (!cfg.BackgroundEnabled || cfg.BackgroundBlur <= 0 || _watcherHwnd == IntPtr.Zero) return;
            long ticks = AudioVizInterop.GetWallpaperLastWriteUtcTicks();
            if (ticks != 0 && ticks != _lastWallpaperTicks)
            {
                _lastWallpaperTicks = ticks;
                WindowInterop.SetTimer(_watcherHwnd, (IntPtr)TimerIdWallpaperRefresh, 1200, IntPtr.Zero);
            }
        }

        private void RefreshWallpaperBlurIfNeeded(AudioVizConfig cfg)
        {
            if (_d2dContext == null) return;
            if (!cfg.BackgroundEnabled || cfg.BackgroundBlur <= 0)
            {
                _renderer.SetWallpaperBlurSource(_d2dContext.Object, null, 0, 0, 0, _geo.DpiScale);
                return;
            }
            // 先清空本覆蓋層再抓取桌布，避免把自己截進去
            ClearOverlayTransparent();
            byte[] bgra = AudioVizInterop.CaptureDesktopRegionBgra(_geo.ScreenX, _geo.ScreenY, _geo.Width, _geo.Height);
            _lastWallpaperTicks = AudioVizInterop.GetWallpaperLastWriteUtcTicks();
            _renderer.SetWallpaperBlurSource(_d2dContext.Object, bgra, _geo.Width, _geo.Height, cfg.BackgroundBlur, _geo.DpiScale);
        }

        private void EnsureZOrderBehindDesktopIcons()
        {
            if (_overlayHwnd == IntPtr.Zero || _defViewSibling == IntPtr.Zero) return;
            if (!WindowInterop.IsWindow(_defViewSibling)) return;
            WindowInterop.SetWindowPos(
                _overlayHwnd, _defViewSibling, 0, 0, 0, 0,
                WindowInterop.SWP_NOMOVE | WindowInterop.SWP_NOSIZE | WindowInterop.SWP_NOACTIVATE);
        }

        private OverlayGeometry ComputeGeometry(AudioVizConfig cfg)
        {
            TaskbarDisplayInfo disp = !string.IsNullOrWhiteSpace(cfg.MonitorId)
                ? TaskbarDisplayCatalog.FindDisplay(cfg.MonitorId)
                : null;
            disp ??= TaskbarDisplayCatalog.GetPrimaryDisplay();

            IntPtr hMon = disp?.MonitorHandle ?? IntPtr.Zero;
            if (hMon == IntPtr.Zero)
            {
                var origin = new WindowInterop.POINT { x = 0, y = 0 };
                hMon = WindowInterop.MonitorFromPoint(origin, WindowInterop.MONITOR_DEFAULTTONEAREST);
            }

            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            if (!WindowInterop.GetMonitorInfoW(hMon, ref mi))
            {
                mi.rcWork = new WindowInterop.RECT { left = 0, top = 0, right = 1920, bottom = 1040 };
            }

            float dpi = AudioVizInterop.GetMonitorDpiScale(hMon);
            int barCount = Math.Clamp(cfg.BarCount, 4, 256);
            float barW = cfg.BarWidth * dpi;
            float barGap = cfg.BarGap * dpi;
            float maxSize = cfg.BarMaxSize * dpi;
            bool horizontal = cfg.Orientation == AudioVizOrientation.Horizontal;

            float contentW, contentH;
            if (cfg.Shape == AudioVizShape.Radial)
            {
                // 環形風格固定使用正方形邊界，以最大高度×2（上限 720 DIP）讓圓環舒展
                float side = MathF.Min(720f * dpi, MathF.Max(120f * dpi, maxSize * 1.9f));
                contentW = side;
                contentH = side;
            }
            else
            {
                float barsSpan = barCount * barW + (barCount - 1) * barGap;
                contentW = horizontal ? barsSpan : maxSize;
                contentH = horizontal ? maxSize : barsSpan;
            }

            float bgPad = cfg.BackgroundEnabled ? cfg.BackgroundPadding * dpi : 0f;
            float glowPad = cfg.GlowEnabled ? MathF.Ceiling(cfg.GlowIntensity * 2.4f * dpi) : 0f;
            float outerPad = bgPad + glowPad;

            float workW = MathF.Max(1f, mi.rcWork.right - mi.rcWork.left);
            float workH = MathF.Max(1f, mi.rcWork.bottom - mi.rcWork.top);
            float blockX = mi.rcWork.left + (workW - contentW) * (cfg.HorizontalPosition / 100f);
            float blockY = mi.rcWork.top + (workH - contentH) * (cfg.VerticalPosition / 100f);

            int screenX = (int)MathF.Floor(blockX - outerPad);
            int screenY = (int)MathF.Floor(blockY - outerPad);
            int totalW = Math.Clamp((int)MathF.Ceiling(contentW + outerPad * 2f), 8, 7680);
            int totalH = Math.Clamp((int)MathF.Ceiling(contentH + outerPad * 2f), 8, 4320);

            return new OverlayGeometry
            {
                MonitorHandle = hMon,
                ScreenX = screenX,
                ScreenY = screenY,
                Width = totalW,
                Height = totalH,
                ContentLeft = blockX - screenX,
                ContentTop = blockY - screenY,
                ContentWidth = contentW,
                ContentHeight = contentH,
                DpiScale = dpi,
            };
        }

        // ==================== 繪製單幀與靜音淡出邏輯 ====================

        private void RenderOnce()
        {
            if (_stopping || _d2dContext == null || _swapChain == null || _backBufferBitmap == null) return;
            try
            {
                RenderOnceCore();
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("audioviz-render-once", $"桌面音樂條繪製異常: {ex.Message}", ex);
            }
        }

        private void RenderOnceCore()
        {
            long nowQpc = Stopwatch.GetTimestamp();
            float dt = _lastFrameQpc > 0 ? (float)((nowQpc - _lastFrameQpc) / (double)Stopwatch.Frequency) : 1f / 60f;
            dt = Math.Clamp(dt, 0.001f, 0.08f);
            _lastFrameQpc = nowQpc;
            float timeSec = (float)((nowQpc - _originQpc) / (double)Stopwatch.Frequency);

            AudioVizConfig cfg = SnapshotConfig();

            // 計算靜音平滑淡出透明度
            _analyzer.CopySnapshot(null, null, out float peak, out long lastAudibleMs);
            if (cfg.SilentBehavior == AudioVizSilentBehavior.FadeOut)
            {
                long nowMs = Environment.TickCount64;
                long quietDelayMs = Math.Max(1200L, cfg.PauseWhenSilentSeconds * 1000L);
                bool shouldShow = peak > 0.008f || (lastAudibleMs > 0 && (nowMs - lastAudibleMs) < quietDelayMs);
                float targetAlpha = shouldShow ? 1f : 0f;
                float rate = shouldShow ? 12.0f : 2.6f; // 喚醒極快 (~150ms)、淡出優雅 (~650ms)
                _visibilityAlpha += (targetAlpha - _visibilityAlpha) * (1f - MathF.Exp(-dt * rate));
                if (MathF.Abs(_visibilityAlpha - targetAlpha) < 0.005f) _visibilityAlpha = targetAlpha;

                if (_visibilityAlpha <= 0.002f)
                {
                    if (!_clearedToTransparent)
                    {
                        ClearOverlayTransparent();
                        _renderer.ReleaseTransientOffscreenResources();
                    }
                    return;
                }
            }
            else
            {
                _visibilityAlpha = 1f;
            }

            _clearedToTransparent = false;
            if (!_loggedFirstVisibleFrame && _visibilityAlpha > 0.01f)
            {
                _loggedFirstVisibleFrame = true;
                Logger.Info($"桌面音樂條首幀已繪製：peak={peak:F4} alpha={_visibilityAlpha:F2} shape={cfg.Shape} color={cfg.ColorMode} size={_geo.Width}x{_geo.Height}");
            }
            var dc = _d2dContext.Object;
            _renderer.PrepareFrameResources(dc, _geo.Width, _geo.Height, cfg, _geo.DpiScale);
            dc.SetTarget(_backBufferBitmap.Object);
            dc.BeginDraw();
            dc.Clear(new _D3DCOLORVALUE { r = 0f, g = 0f, b = 0f, a = 0f });

            _renderer.RenderFrame(
                _d2dFactory.Object,
                dc,
                _backBufferBitmap.Object,
                _geo.Width,
                _geo.Height,
                _geo.ContentLeft,
                _geo.ContentTop,
                _geo.ContentWidth,
                _geo.ContentHeight,
                _geo.DpiScale,
                dt,
                timeSec,
                _visibilityAlpha,
                cfg,
                _analyzer,
                _accentColorArgb,
                _albumColors.Primary,
                _albumColors.Secondary);

            HRESULT hrEnd = dc.EndDraw(IntPtr.Zero, IntPtr.Zero);
            if (hrEnd.IsError)
            {
                Logger.Warn($"桌面音樂條 EndDraw 失敗 (hr=0x{hrEnd.Value:X8})，單獨重啟覆蓋層");
                RequestStandaloneOverlayRestart($"EndDraw 失敗 0x{hrEnd.Value:X8}");
                return;
            }

            // 非阻塞 Present(0, 0) 避免與 Wallpaper Engine 爭奪 DWM 同步（原版關鍵相容設計）
            HRESULT hrPres = _swapChain.Object.Present(0, 0);
            if (hrPres.IsError)
            {
                Logger.Warn($"桌面音樂條 Present 失敗 (hr=0x{hrPres.Value:X8})，單獨重啟覆蓋層");
                RequestStandaloneOverlayRestart($"Present 失敗 0x{hrPres.Value:X8}");
            }
        }

        private void ClearOverlayTransparent()
        {
            if (_d2dContext == null || _swapChain == null || _backBufferBitmap == null) return;
            try
            {
                var dc = _d2dContext.Object;
                dc.SetTarget(_backBufferBitmap.Object);
                dc.BeginDraw();
                dc.Clear(new _D3DCOLORVALUE { r = 0f, g = 0f, b = 0f, a = 0f });
                if (dc.EndDraw(IntPtr.Zero, IntPtr.Zero).IsSuccess)
                    _swapChain.Object.Present(0, 0);
                _clearedToTransparent = true;
            }
            catch { }
        }

        // ==================== Direct3D 11 / Direct2D / DirectComposition 生命週期 ====================

        private bool CreateDeviceAndSwapChain(int width, int height)
        {
            try
            {
                width = Math.Max(2, width);
                height = Math.Max(2, height);

                IComObject<ID3D11DeviceContext> devCtx = null;
                string driverUsed = "HARDWARE";
                try
                {
                    // 60 FPS＋霓虹光暈屬於 GPU 固定功能單元擅長負載（Microsoft WARP Guide）：
                    // 改以硬體 D3D11 優先，將 60 FPS 高斯模糊與大量圓角光柵化自 CPU WARP 卸載至 GPU，
                    // 關閉音樂條時即刻釋放裝置維持零常駐；僅於無硬體裝置時回退無執行緒池 WARP。
                    _d3dDevice = D3D11Functions.D3D11CreateDevice(
                        null,
                        D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE,
                        D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                        out devCtx);
                }
                catch
                {
                    devCtx?.Dispose();
                    devCtx = null;
                    driverUsed = "WARP";
                    _d3dDevice = D3D11Functions.D3D11CreateDevice(
                        null,
                        D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP,
                        D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT
                            | D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_PREVENT_INTERNAL_THREADING_OPTIMIZATIONS,
                        out devCtx);
                }
                finally
                {
                    devCtx?.Dispose();
                }
                Logger.Info($"桌面音樂條 D3D11 裝置已建立（驅動={driverUsed}）");

                _dxgiDevice = _d3dDevice.As<IDXGIDevice>();
                _dxgiDevice1 = _d3dDevice.As<IDXGIDevice1>();
                _dxgiFactory = DXGIFunctions.CreateDXGIFactory2<IDXGIFactory2>();
                _d2dFactory = D2D1Functions.D2D1CreateFactory1(D2D1_FACTORY_TYPE.D2D1_FACTORY_TYPE_SINGLE_THREADED);
                _d2dDevice = _d2dFactory.Object.CreateDevice<ID2D1Device>(_dxgiDevice);

                IntPtr dcompPtr = IntPtr.Zero;
                try
                {
                    Functions.DCompositionCreateDevice(_dxgiDevice, typeof(IDCompositionDevice).GUID, out dcompPtr).ThrowOnError();
                    _dcompDevice = new ComObject<IDCompositionDevice>(
                        (IDCompositionDevice)Marshal.GetTypedObjectForIUnknown(dcompPtr, typeof(IDCompositionDevice)));
                }
                finally
                {
                    if (dcompPtr != IntPtr.Zero) Marshal.Release(dcompPtr);
                }

                return CreateSwapChainTarget(width, height);
            }
            catch (Exception ex)
            {
                Logger.Warn($"桌面音樂條 D3D/D2D 建立失敗: {ex.Message}");
                ReleaseAllDeviceResources();
                return false;
            }
        }

        private bool CreateSwapChainTarget(int width, int height)
        {
            if (_dxgiFactory == null || _dxgiDevice1 == null || _d2dDevice == null || _dcompDevice == null || _overlayHwnd == IntPtr.Zero)
                return false;

            _swapChain = _dxgiFactory.Object.CreateSwapChainForComposition<IDXGISwapChain1>(_dxgiDevice1, new DXGI_SWAP_CHAIN_DESC1
            {
                Width = (uint)Math.Max(2, width),
                Height = (uint)Math.Max(2, height),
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

            _d2dContext = _d2dDevice.CreateDeviceContext<ID2D1DeviceContext>(D2D1_DEVICE_CONTEXT_OPTIONS.D2D1_DEVICE_CONTEXT_OPTIONS_NONE);
            _d2dContext.Object.SetDpi(96f, 96f); // 座標已由 Geometry 乘過 dpiScale（實體像素空間）

            _backBufferSurface = _swapChain.GetBuffer<IDXGISurface>(0);
            var bmpProps = new D2D1_BITMAP_PROPERTIES1
            {
                pixelFormat = new D2D1_PIXEL_FORMAT
                {
                    format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                    alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED,
                },
                dpiX = 96f,
                dpiY = 96f,
                bitmapOptions = D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
            };
            _backBufferBitmap = _d2dContext.CreateBitmapFromDxgiSurface<ID2D1Bitmap1>(_backBufferSurface, bmpProps);
            _d2dContext.SetTarget(_backBufferBitmap);

            _dcompDevice.Object.CreateTargetForHwnd(_overlayHwnd, true, out _dcompTarget).ThrowOnError();
            _dcompDevice.Object.CreateVisual(out _dcompVisual).ThrowOnError();
            _dcompVisual.SetContent(_swapChain.Object).ThrowOnError();
            _dcompTarget.SetRoot(_dcompVisual).ThrowOnError();
            _dcompDevice.Object.Commit().ThrowOnError();

            _swapWidth = Math.Max(2, width);
            _swapHeight = Math.Max(2, height);
            _renderer.EnsureDeviceResources(_d2dFactory.Object, _d2dContext.Object);
            return true;
        }

        private bool ResizeSwapChainInPlace(int width, int height)
        {
            if (_swapChain == null || _d2dContext == null)
                return false;

            int targetW = Math.Max(2, width);
            int targetH = Math.Max(2, height);
            if (targetW == _swapWidth && targetH == _swapHeight && _backBufferBitmap != null)
                return true;

            try
            {
                // gotchas §32：ResizeBuffers 前必須先 Flush 並解綁釋放所有 BackBuffer 包裝
                try { _d2dContext.Object.Flush(IntPtr.Zero, IntPtr.Zero); } catch { }
                _d2dContext.Object.SetTarget(null);
                ReleaseCom(ref _backBufferBitmap);
                ReleaseCom(ref _backBufferSurface);

                HRESULT hr = _swapChain.Object.ResizeBuffers(
                    2, (uint)targetW, (uint)targetH,
                    DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM, 0);
                if (hr.IsError)
                {
                    Logger.Warn($"桌面音樂條 ResizeBuffers({targetW}x{targetH}) 失敗 (hr=0x{hr.Value:X8})");
                    return false;
                }

                _backBufferSurface = _swapChain.GetBuffer<IDXGISurface>(0);
                var bmpProps = new D2D1_BITMAP_PROPERTIES1
                {
                    pixelFormat = new D2D1_PIXEL_FORMAT
                    {
                        format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                        alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED,
                    },
                    dpiX = 96f,
                    dpiY = 96f,
                    bitmapOptions = D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
                };
                _backBufferBitmap = _d2dContext.CreateBitmapFromDxgiSurface<ID2D1Bitmap1>(_backBufferSurface, bmpProps);
                _d2dContext.SetTarget(_backBufferBitmap);
                _swapWidth = targetW;
                _swapHeight = targetH;
                _clearedToTransparent = false;
                try { _dcompDevice?.Object?.Commit(); } catch { }
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn($"桌面音樂條原地縮放例外 ({targetW}x{targetH}): {ex.Message}");
                return false;
            }
        }

        private void ReleaseAllDeviceResources()
        {
            _renderer.ReleaseDeviceResources();
            try { _dcompVisual?.SetContent(null); } catch { }
            try { _dcompTarget?.SetRoot(null); } catch { }
            try { _dcompDevice?.Object?.Commit(); } catch { }
            ReleaseFinalCom(ref _dcompTarget);
            ReleaseFinalCom(ref _dcompVisual);
            ReleaseCom(ref _dcompDevice);

            try { _d2dContext?.Object?.Flush(IntPtr.Zero, IntPtr.Zero); } catch { }
            try { _d2dContext?.Object?.SetTarget(null); } catch { }
            ReleaseCom(ref _backBufferBitmap);
            ReleaseCom(ref _backBufferSurface);
            ReleaseCom(ref _d2dContext);
            ReleaseCom(ref _swapChain);
            ReleaseCom(ref _d2dDevice);
            ReleaseCom(ref _d2dFactory);
            ReleaseCom(ref _dxgiFactory);
            _dxgiDevice1 = null;
            _dxgiDevice = null;
            ReleaseCom(ref _d3dDevice);
            _swapWidth = 0;
            _swapHeight = 0;
        }

        private void TeardownSession()
        {
            if (_watcherHwnd != IntPtr.Zero)
            {
                try
                {
                    WindowInterop.KillTimer(_watcherHwnd, (IntPtr)TimerIdHealthAndFullscreen);
                    WindowInterop.KillTimer(_watcherHwnd, (IntPtr)TimerIdWallpaperRefresh);
                }
                catch { }
            }

            ReleaseAllDeviceResources();

            if (_overlayHwnd != IntPtr.Zero && WindowInterop.IsWindow(_overlayHwnd))
            {
                WindowInterop.SetWindowLongPtr(_overlayHwnd, WindowInterop.GWLP_USERDATA, IntPtr.Zero);
                WindowInterop.DestroyWindow(_overlayHwnd);
            }
            _overlayHwnd = IntPtr.Zero;
            _workerWHwnd = IntPtr.Zero;
            _defViewSibling = IntPtr.Zero;

            DestroyWatcher();
        }

        private void DestroyWatcher()
        {
            if (_watcherHwnd != IntPtr.Zero && WindowInterop.IsWindow(_watcherHwnd))
            {
                WindowInterop.SetWindowLongPtr(_watcherHwnd, WindowInterop.GWLP_USERDATA, IntPtr.Zero);
                WindowInterop.DestroyWindow(_watcherHwnd);
            }
            _watcherHwnd = IntPtr.Zero;
        }

        private AudioVizConfig SnapshotConfig()
        {
            lock (_cfgLock) return _config;
        }

        private static void EnsureClassesRegistered()
        {
            lock (_classLock)
            {
                if (_classesRegistered) return;
                IntPtr hInst = WindowInterop.GetModuleHandleW(null);
                var wcOverlay = new WindowInterop.WNDCLASSW
                {
                    lpfnWndProc = StaticOverlayWndProc,
                    hInstance = hInst,
                    lpszClassName = OverlayClassName,
                };
                WindowInterop.RegisterClassW(ref wcOverlay);

                var wcWatcher = new WindowInterop.WNDCLASSW
                {
                    lpfnWndProc = StaticWatcherWndProc,
                    hInstance = hInst,
                    lpszClassName = WatcherClassName,
                };
                WindowInterop.RegisterClassW(ref wcWatcher);
                _classesRegistered = true;
            }
        }

        private static void DrainQuitMessages()
        {
            while (WindowInterop.PeekMessageW(out _, IntPtr.Zero, 0x0012, 0x0012, WindowInterop.PM_REMOVE)) { }
        }

        private static void ReleaseCom<T>(ref IComObject<T> com)
        {
            if (com != null)
            {
                try { com.Dispose(); } catch { }
                com = null;
            }
        }

        private static void ReleaseFinalCom<T>(ref T com) where T : class
        {
            if (com != null)
            {
                try
                {
                    if (Marshal.IsComObject(com)) Marshal.FinalReleaseComObject(com);
                }
                catch { }
                com = null;
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessageW(string lpString);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool ValidateRect(IntPtr hWnd, IntPtr lpRect);
    }
}
