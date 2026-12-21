using System;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinUIWindow = Microsoft.UI.Xaml.Window;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// The detail popup's host: a REAL WinUI 3 <see cref="WinUIWindow"/> with a Mica backdrop, not a
    /// flyout in a XAML island. Mica is the material the platform paints for a top-level window and a
    /// flyout presenter is a different surface with its own fallback fill, so the popup has to own an
    /// HWND. Non-client rendering is deliberately left ENABLED — DwmMaterial.RemoveWindowBorder turns
    /// it off, which is a sure way to get a flat window instead of a material.
    ///
    /// <para>The window follows the sequence the settings window uses (that one composites reliably):
    /// extend the content into the title bar, set the content, resize the client area, activate, and
    /// only THEN drop the frame. Making the window borderless before it has composited once leaves an
    /// empty client area on this platform build.</para>
    ///
    /// <para>Click-outside dismissal is our own: the app is elevated and never owns the foreground, so
    /// WinUI's Activated/Deactivated pair misfires (the menu had exactly that bug and closed itself
    /// 87 ms after opening). The poll looks at real input instead — Esc, or a mouse press whose hit
    /// test does not resolve to this window.</para>
    /// </summary>
    internal sealed class DetailWindowHost : IDisposable
    {
        private const int DismissPollMs = 80;
        private const double OpenAnimMs = 230.0;
        private const double OpenFadeMs = 110.0;
        private const double CloseAnimMs = 155.0;
        private const double SlideDip = 36.0;

        private enum AnimMode { None, Opening, Closing }

        private WinUIWindow _window;
        private IntPtr _hwnd;
        private DispatcherTimer _dismissTimer;
        private DispatcherTimer _animTimer;
        private AnimMode _animMode;
        private long _animStartTicks;
        private int _animFrameLeft;
        private int _animStartFrameTop;
        private int _animTargetFrameTop;
        private double _animStartOpacity = 1.0;
        private Action _pendingOnHidden;
        private bool _pinned;
        private bool _suppressDismiss;
        private bool _buttonsUp;
        private bool _visible;
        private bool _borderless;
        private bool _disposed;
        private MicaSurface _surface;
        private FrameworkElement _content;

        internal IntPtr Hwnd => _hwnd;

        /// <summary>Whether the surface is really a compositor material (Mica) — the caller paints an
        /// opaque Fluent surface instead when it is not.</summary>
        internal bool HasMaterial { get; private set; }

        /// <summary>
        /// Raised when the material's real state changes (attached, refused, or torn down). The value
        /// of <see cref="HasMaterial"/> read right after SystemBackdrop is set is only a guess: the
        /// controller attaches later on the compositor thread (2026-11-26 review 3.1).
        /// </summary>
        internal event Action<bool> MaterialChanged;

        internal bool IsOpen { get; private set; }
        internal bool IsClosing => _animMode == AnimMode.Closing;
        internal long LastLightDismissTicks { get; private set; }

        internal bool WasRecentlyLightDismissed(int windowMs = 350)
            => LastLightDismissTicks > 0
               && (System.Diagnostics.Stopwatch.GetTimestamp() - LastLightDismissTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency < windowMs;

        internal event Action Dismissed;
        internal event Action Closed;

        internal void EnsureCreated(FrameworkElement content)
        {
            if (_window != null || _disposed)
            {
                return;
            }

            Bench.InstanceTracker.Created("DetailWindowHost");

            // Must run before the first WinUI object on this thread (RPC_E_WRONG_THREAD otherwise).
            WinUi.EnsureStarted();

            _window = new WinUIWindow { Title = "FluentMonitorDetail" };

            try
            {
                // The settings window extends its content into the caption band and renders; a window
                // that keeps the frame here comes up with an empty client area instead.
                _window.ExtendsContentIntoTitleBar = true;
                _window.Content = content;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-content", "详情浮窗设置内容失败", ex);
            }

            _content = content;

            // The backdrop is created here, but the material's state is NOT decided here: setting
            // SystemBackdrop only schedules the attach, and OnTargetConnected runs later (possibly
            // never). HasMaterial starts as false and every real transition is reported through
            // MaterialChanged, which is what the caller repaints on.
            // The watch starts here, not in Show(): every open builds a new DetailWindowUi and so a
            // new window, and the material reports itself painted while that window is still being
            // created, i.e. before Show() runs. Measurement only.
            _showWatch = System.Diagnostics.Stopwatch.StartNew();
            AttachMaterial();

            _hwnd = Win32Interop.GetWindowFromWindowId(_window.AppWindow.Id);
            DwmMaterial.ApplyMaterialFrame(_hwnd, FluentStyle.IsLight);

            _window.Closed += OnWindowClosed;

            Logger.Info(string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "详情浮窗已创建：WinUI 窗口 hwnd=0x{0:X8}、材质={1}（状态：{2}）",
                _hwnd.ToInt64(),
                HasMaterial ? "Mica" : "不透明 Fluent 表面（无材质）",
                _surface != null ? _surface.State : "无"));
        }

        // Stage 5.2 (black flash): how long Show() takes until the material reports itself painted.
        // The in-tree opaque layer already covers that gap; this measures how wide it is, per open,
        // so the bench can report a median instead of an opinion. Measurement only — nothing keys
        // behaviour off these two fields.
        private System.Diagnostics.Stopwatch _showWatch;
        private bool _showBecameVisible;

        /// <summary>Attach a Mica controller to the window, creating the surface it reports through.
        /// Only called while the window is meant to be on screen: an attached controller holds a
        /// compositor target and its own device buffers for as long as it stays attached, and this
        /// popup spends most of the day hidden.</summary>
        /// <summary>Re-applies the DWM frame colour after a theme switch: the caption and frame keep
        /// the colour they were created with, and the popup is the only surface that re-themes while
        /// it is on screen (round-4 task 2).</summary>
        internal void ApplyThemeToFrame(bool light)
        {
            if (_disposed || _window == null || _hwnd == IntPtr.Zero)
            {
                return;
            }

            try
            {
                DwmMaterial.ApplyMaterialFrame(_hwnd, light);
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-frame-theme", "详情浮窗边框配色更新失败", ex);
            }
        }

        private void AttachMaterial()
        {
            if (_window == null || _disposed)
            {
                return;
            }


            if (_surface != null)
            {
                return;
            }

            if (Bench.BenchSwitches.SuppressMica)
            {
                HasMaterial = false;
                return;
            }

            _surface = new MicaSurface { ThemeSource = _content };
            Bench.InstanceTracker.Created("MicaSurface");
            _surface.PaintedChanged += OnSurfacePaintedChanged;
            HasMaterial = false;

            try
            {
                _window.SystemBackdrop = _surface;
                HasMaterial = _surface.Painted;
                Logger.Info("详情浮窗：已设置 SystemBackdrop = MicaSurface（材质是否可用由 OnTargetConnected 回报）");
            }
            catch (Exception ex)
            {
                HasMaterial = false;
                Logger.WarnOnce("detail-mica", "此系统不支持 Mica 背景，详情浮窗改用不透明 Fluent 表面", ex);
            }
        }

        /// <summary>Detach the controller while the window is hidden (SystemBackdrop = null runs
        /// MicaSurface.OnTargetDisconnected, which disposes the controller). The PaintedChanged
        /// handler is removed FIRST, so the teardown does not report Painted=false and repaint the
        /// content of a window nobody can see: the layer in the tree stays as it is, and the next
        /// attach corrects it if attaching fails where it previously succeeded.</summary>
        private void DetachMaterial()
        {

            if (_surface == null)
            {
                return;
            }

            _surface.PaintedChanged -= OnSurfacePaintedChanged;
            _surface.ThemeSource = null;

            try
            {
                if (_window != null)
                {
                    _window.SystemBackdrop = null;
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-mica-detach", "释放详情浮窗的 Mica 控制器失败", ex);
            }

            _surface.ThemeSource = null;
            Bench.InstanceTracker.Released("MicaSurface");
            Bench.InstanceTracker.Track("MicaSurface", _surface);
            _surface = null;
            HasMaterial = false;
        }

        /// <summary>Places the window and shows it (physical pixels). Called on every open and on
        /// every column switch: one window, re-anchored.</summary>
        internal void Show(int left, int top, int widthPx, int heightPx)
        {
            if (_disposed || _window == null || _hwnd == IntPtr.Zero)
            {
                return;
            }

            bool wasClosing = _animMode == AnimMode.Closing;
            StopAnim(invokePendingHidden: false);
            _showBecameVisible = false;

            // Re-attach before the window is shown: Hide() released it, and doing it here means the
            // first composited frame already has the material instead of a frame of fallback colour.
            // If attaching fails this time, OnMaterialChanged switches the tree to the opaque layer.
            if (_surface == null)
            {
                AttachMaterial();
            }

            _suppressDismiss = true;
            try
            {
                bool animateOpen = (!_visible || wasClosing) && FluentStyle.MotionOn;
                int slidePx = animateOpen ? GetSlidePx() : 0;

                // ResizeClient is DPI-aware (the settings window renders with it), and the position
                // has to be applied to the CLIENT rect: with the border kept, AppWindow.Move places
                // the OUTER frame, which would push the surface right by the border width and hang it
                // over the taskbar by the bottom border (measured 2026-11-26: client landed at
                // x=16 for a requested x=8, bottom 1423 for a taskbar top of 1392).
                ResizeClient(new SizeInt32(Math.Max(1, widthPx), Math.Max(1, heightPx)));
                PlaceClient(left, top + slidePx);

                if (!_visible)
                {
                    if (animateOpen && _content != null)
                        _content.Opacity = 0;
                    else if (_content != null)
                        _content.Opacity = 1;

                    _visible = true;
                    _showBecameVisible = true;
                    // WinUI needs one real activation for the window to composite its content; it
                    // does not have to keep the focus (the poll owns dismissal, not activation).
                    try { _window.Activate(); }
                    catch (Exception ex) { Logger.WarnOnce("detail-activate", "激活详情浮窗失败", ex); }
                    ForceForeground(_hwnd);
                    ApplyBorderless();

                    WindowInterop.SetWindowPos(_hwnd, WindowInterop.HWND_TOPMOST, 0, 0, 0, 0,
                        WindowInterop.SWP_NOMOVE | WindowInterop.SWP_NOSIZE | WindowInterop.SWP_NOACTIVATE);
                    Logger.Info(string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "详情浮窗前台：hwnd=0x{0:X8} 前台=0x{1:X8} 命中={2}",
                        _hwnd.ToInt64(), WindowInterop.GetForegroundWindow().ToInt64(),
                        WindowInterop.GetForegroundWindow() == _hwnd));
                }
                else if (!animateOpen && _content != null)
                {
                    _content.Opacity = 1;
                }

                if (animateOpen)
                {
                    ComputeFrameOrigin(left, top, out int frameLeft, out int targetFrameTop);
                    int startFrameTop = targetFrameTop + slidePx;
                    MoveFrameFast(frameLeft, startFrameTop);
                    StartWindowAnim(AnimMode.Opening, frameLeft, startFrameTop, targetFrameTop, null);
                }

                IsOpen = true;
                if (_pinned) _dismissTimer?.Stop();
                else StartDismissPoll();
            }
            finally
            {
                _suppressDismiss = false;
            }
        }

        /// <summary>
        /// ResizeClient, then verifies what the window actually got. With the frame kept,
        /// AppWindow.ResizeClient(w, h) comes back one caption band taller than asked (measured
        /// 2026-11-26: asked 420x896, client read back 420x927), which pushed the popup 31 px under
        /// the taskbar. The correction is measured, not hard-coded, so it survives DPI and theme
        /// changes; a single pass is enough because the error is the frame, not the content.
        /// </summary>
        private void ResizeClient(SizeInt32 requested)
        {
            try
            {
                _window.AppWindow.ResizeClient(requested);
                WindowInterop.RECT client;
                if (!WindowInterop.GetClientRect(_hwnd, out client))
                {
                    return;
                }

                int width = client.right - client.left;
                int height = client.bottom - client.top;
                if (width == requested.Width && height == requested.Height)
                {
                    return;
                }

                var corrected = new SizeInt32(
                    Math.Max(1, requested.Width - (width - requested.Width)),
                    Math.Max(1, requested.Height - (height - requested.Height)));
                Logger.Debug("详情浮窗尺寸修正：请求 " + requested.Width + "x" + requested.Height
                    + "，实得 " + width + "x" + height + "，改按 " + corrected.Width + "x" + corrected.Height);
                _window.AppWindow.ResizeClient(corrected);
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-resize-client", "调整详情浮窗客户区失败", ex);
            }
        }

        /// <summary>
        /// Moves the window so its CLIENT area (not its frame) starts at the given screen point. The
        /// frame offsets come from the window itself instead of a guessed border width, so this keeps
        /// working across DPI scales and themes.
        /// </summary>
        private void PlaceClient(int left, int top)
        {
            try
            {
                WindowInterop.RECT frame;
                if (!WindowInterop.GetWindowRect(_hwnd, out frame))
                {
                    _window.AppWindow.Move(new PointInt32(left, top));
                    return;
                }

                var origin = new WindowInterop.POINT { x = 0, y = 0 };
                if (!WindowInterop.ClientToScreen(_hwnd, ref origin))
                {
                    _window.AppWindow.Move(new PointInt32(left, top));
                    return;
                }

                _window.AppWindow.Move(new PointInt32(
                    left - (origin.x - frame.left),
                    top - (origin.y - frame.top)));
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-place", "定位详情浮窗失败", ex);
            }
        }

        /// <summary>Keeps the frame, drops the caption buttons, once, after the first composite.</summary>
        private void ApplyBorderless()
        {
            if (_borderless)
            {
                return;
            }

            _borderless = true;
            try
            {
                if (_window.AppWindow.Presenter is OverlappedPresenter presenter)
                {
                    // Keep the border: DWM only rounds the corners, draws the 1 px highlight edge
                    // and the drop shadow for a window that still has one. Dropping both (false,
                    // false) left a square, edgeless rectangle that reads as "not a Windows window"
                    // next to native ones (2026-11-26 review, visual comparison against Settings).
                    presenter.SetBorderAndTitleBar(true, false);
                    presenter.IsAlwaysOnTop = true;
                    presenter.IsResizable = false;
                    presenter.IsMaximizable = false;
                    presenter.IsMinimizable = false;
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-frame", "详情浮窗去边框失败", ex);
            }
        }

        internal void SetPinned(bool pinned)
        {
            _pinned = pinned;
            if (pinned)
            {
                _dismissTimer?.Stop();
                return;
            }

            if (IsOpen) StartDismissPoll();
        }

        internal void BringToFront()
        {
            if (_disposed || _hwnd == IntPtr.Zero || !_visible)
            {
                return;
            }

            try
            {
                WindowInterop.SetWindowPos(_hwnd, WindowInterop.HWND_TOPMOST, 0, 0, 0, 0,
                    WindowInterop.SWP_NOMOVE | WindowInterop.SWP_NOSIZE | WindowInterop.SWP_NOACTIVATE);
                _window?.Activate();
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-front", "详情浮窗置前失败", ex);
            }
        }

        internal void Hide(bool animate = true, Action onHidden = null)
        {
            IsOpen = false;
            _dismissTimer?.Stop();

            if (_disposed || _hwnd == IntPtr.Zero || !_visible)
            {
                StopAnim(invokePendingHidden: false);
                DetachMaterial();
                try { onHidden?.Invoke(); } catch { }
                return;
            }

            if (!animate || !FluentStyle.MotionOn)
            {
                FinishHideNow(onHidden);
                return;
            }

            // 若已在收起動畫中（例如 Dismiss() 觸發後 Park() 再次呼叫 Hide），不重頭滑動，只掛上收尾回呼
            if (_animMode == AnimMode.Closing)
            {
                if (onHidden != null)
                {
                    var prev = _pendingOnHidden;
                    _pendingOnHidden = prev == null ? onHidden : () => { prev(); onHidden(); };
                }
                return;
            }

            // 像開始選單一樣由當前位置平滑向下收起並淡出，完成後再真正隱藏並釋放材質
            StopAnim(invokePendingHidden: false);
            int slidePx = GetSlidePx();
            if (WindowInterop.GetWindowRect(_hwnd, out WindowInterop.RECT frame))
            {
                StartWindowAnim(AnimMode.Closing, frame.left, frame.top, frame.top + slidePx, onHidden);
            }
            else
            {
                FinishHideNow(onHidden);
            }
        }

        private void FinishHideNow(Action onHidden)
        {
            StopAnim(invokePendingHidden: false);
            if (_hwnd != IntPtr.Zero && _visible)
            {
                WindowInterop.ShowWindow(_hwnd, WindowInterop.SW_HIDE);
                _visible = false;
            }
            if (_content != null) _content.Opacity = 1;

            // Nothing is visible any more: give the compositor target and the controller's buffers back
            // instead of keeping them for a hidden window. Show() attaches a fresh surface.
            DetachMaterial();
            try { onHidden?.Invoke(); } catch { }
        }

        private int GetSlidePx()
        {
            uint dpi = 96;
            try { if (_hwnd != IntPtr.Zero) dpi = WindowInterop.GetDpiForWindow(_hwnd); } catch { }
            if (dpi < 48) dpi = 96;
            return Math.Max(12, (int)Math.Round(SlideDip * (dpi / 96.0)));
        }

        private void ComputeFrameOrigin(int clientLeft, int clientTop, out int frameLeft, out int frameTop)
        {
            frameLeft = clientLeft;
            frameTop = clientTop;
            try
            {
                if (WindowInterop.GetWindowRect(_hwnd, out WindowInterop.RECT frame))
                {
                    var origin = new WindowInterop.POINT { x = 0, y = 0 };
                    if (WindowInterop.ClientToScreen(_hwnd, ref origin))
                    {
                        frameLeft = clientLeft - (origin.x - frame.left);
                        frameTop = clientTop - (origin.y - frame.top);
                    }
                }
            }
            catch { }
        }

        private void MoveFrameFast(int frameLeft, int frameTop)
        {
            if (_hwnd == IntPtr.Zero) return;
            try
            {
                WindowInterop.SetWindowPos(_hwnd, IntPtr.Zero, frameLeft, frameTop, 0, 0,
                    WindowInterop.SWP_NOSIZE | WindowInterop.SWP_NOZORDER | WindowInterop.SWP_NOACTIVATE);
            }
            catch { }
        }

        private void StartWindowAnim(AnimMode mode, int frameLeft, int startFrameTop, int targetFrameTop, Action onHidden)
        {
            _animMode = mode;
            _animStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            _animFrameLeft = frameLeft;
            _animStartFrameTop = startFrameTop;
            _animTargetFrameTop = targetFrameTop;
            _animStartOpacity = _content != null ? _content.Opacity : 1.0;
            _pendingOnHidden = onHidden;

            if (_animTimer == null)
            {
                _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(12) };
                _animTimer.Tick += OnAnimTick;
            }
            _animTimer.Start();
        }

        private void StopAnim(bool invokePendingHidden)
        {
            _animTimer?.Stop();
            _animMode = AnimMode.None;
            var cb = _pendingOnHidden;
            _pendingOnHidden = null;
            if (invokePendingHidden && cb != null)
            {
                try { cb(); } catch { }
            }
        }

        private void OnAnimTick(object sender, object e)
        {
            if (_disposed || _hwnd == IntPtr.Zero || _animMode == AnimMode.None)
            {
                StopAnim(invokePendingHidden: false);
                return;
            }

            double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _animStartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            if (_animMode == AnimMode.Opening)
            {
                double t = Math.Clamp(elapsedMs / OpenAnimMs, 0.0, 1.0);
                double ease = 1.0 - Math.Pow(1.0 - t, 4.0); // Strong ease-out（開始選單向上彈出感）
                int curTop = (int)Math.Round(_animStartFrameTop + (_animTargetFrameTop - _animStartFrameTop) * ease);
                MoveFrameFast(_animFrameLeft, curTop);

                if (_content != null)
                    _content.Opacity = Math.Clamp(elapsedMs / OpenFadeMs, 0.0, 1.0);

                if (t >= 1.0)
                {
                    MoveFrameFast(_animFrameLeft, _animTargetFrameTop);
                    if (_content != null) _content.Opacity = 1.0;
                    StopAnim(invokePendingHidden: false);
                }
            }
            else if (_animMode == AnimMode.Closing)
            {
                double t = Math.Clamp(elapsedMs / CloseAnimMs, 0.0, 1.0);
                double ease = t * t * t; // Cubic ease-in（開始選單向下收起感）
                int curTop = (int)Math.Round(_animStartFrameTop + (_animTargetFrameTop - _animStartFrameTop) * ease);
                MoveFrameFast(_animFrameLeft, curTop);

                if (_content != null)
                    _content.Opacity = Math.Max(0.0, _animStartOpacity * (1.0 - Math.Pow(t, 1.4)));

                if (t >= 1.0)
                {
                    var cb = _pendingOnHidden;
                    _pendingOnHidden = null;
                    FinishHideNow(cb);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            IsOpen = false;
            StopAnim(invokePendingHidden: false);
            _animTimer = null;
            _dismissTimer?.Stop();
            _dismissTimer = null;

            DetachMaterial();

            var window = _window;
            _window = null;
            _visible = false;

            if (window == null)
            {
                return;
            }

            // Weak references for the end-of-run census: once the host is disposed the window and
            // its surface must be collectable, or the residue that survives is native, not managed.
            Bench.InstanceTracker.Track("WinUIWindow", window);

            try
            {
                window.Closed -= OnWindowClosed;
                window.Close();
            }
            catch (Exception ex)
            {
                Logger.Warn("关闭详情浮窗失败", ex);
            }

            _hwnd = IntPtr.Zero;
            Bench.InstanceTracker.Released("DetailWindowHost");
            Bench.InstanceTracker.Track("DetailWindowHost", this);
        }

        /// <summary>
        /// The material's real verdict, from the surface itself. Updates <see cref="HasMaterial"/> and
        /// forwards it, so the caller can repaint its root (material visible vs opaque fallback).
        /// </summary>
        private void OnSurfacePaintedChanged(MicaSurface surface, bool painted)
        {
            if (_disposed)
            {
                return;
            }

            HasMaterial = painted;

            if (painted && _showWatch != null)
            {
                _showWatch.Stop();
                Logger.Info(string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "详情浮窗 建窗→PaintedChanged(true)={0:F1}ms（Painted 早于窗口可见：{1}）",
                    _showWatch.Elapsed.TotalMilliseconds,
                    _showBecameVisible ? "否" : "是"));
                _showWatch = null;
            }

            Logger.Info(painted
                ? "详情浮窗材质：Painted=true（Mica 控制器已附着），根背景可切为透明"
                : "详情浮窗材质：Painted=false（" + (surface != null ? surface.State : "surface 已释放")
                  + "）→ 启用不透明 Fluent 表面回退");

            try
            {
                MaterialChanged?.Invoke(painted);
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-material-event", "详情浮窗材质状态回调失败", ex);
            }
        }


        /// <summary>Best-effort foreground hand-off for an elevated process: plain
        /// SetForegroundWindow is refused, so the calling thread temporarily attaches to the
        /// current foreground thread and tries again.</summary>
        private static void ForceForeground(IntPtr hwnd)
        {
            try
            {
                if (WindowInterop.GetForegroundWindow() == hwnd) return;
                if (WindowInterop.SetForegroundWindow(hwnd)) return;

                IntPtr fg = WindowInterop.GetForegroundWindow();
                if (fg == IntPtr.Zero) return;
                uint fgThread = WindowInterop.GetWindowThreadProcessId(fg, out _);
                uint ownThread = WindowInterop.GetCurrentThreadId();
                if (fgThread == 0 || fgThread == ownThread) return;

                if (WindowInterop.AttachThreadInput(ownThread, fgThread, true))
                {
                    try
                    {
                        WindowInterop.SetForegroundWindow(hwnd);
                    }
                    finally
                    {
                        WindowInterop.AttachThreadInput(ownThread, fgThread, false);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-foreground", "详情浮窗取前台失败", ex);
            }
        }

        // ---------- light dismiss ----------

        private void StartDismissPoll()
        {
            _dismissTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(DismissPollMs) };
            _dismissTimer.Tick -= OnDismissTick;
            _dismissTimer.Tick += OnDismissTick;
            _buttonsUp = false;
            _dismissTimer.Start();
        }

        private void OnDismissTick(object sender, object e)
        {
            if (_disposed || !IsOpen || _window == null)
            {
                _dismissTimer?.Stop();
                return;
            }

            if (_pinned || _suppressDismiss)
            {
                return;
            }

            if ((WindowInterop.GetAsyncKeyState(WindowInterop.VK_ESCAPE) & 0x8000) != 0)
            {
                Logger.Debug("详情浮窗因 Esc 而关闭");
                Dismiss();
                return;
            }

            bool anyDown = (WindowInterop.GetAsyncKeyState(WindowInterop.VK_LBUTTON) & 0x8000) != 0
                        || (WindowInterop.GetAsyncKeyState(WindowInterop.VK_RBUTTON) & 0x8000) != 0
                        || (WindowInterop.GetAsyncKeyState(WindowInterop.VK_MBUTTON) & 0x8000) != 0;

            if (!anyDown)
            {
                // Every button is up: the next press is a real click, not the one that opened us.
                _buttonsUp = true;
                return;
            }

            if (!_buttonsUp) return;   // the opening click (or an already handled one) is still held
            _buttonsUp = false;        // consume this press

            if (!WindowInterop.GetCursorPos(out var cursor)) return;
            if (IsOverSelf(cursor.x, cursor.y)) return;

            Logger.Debug($"详情浮窗因外部点击而关闭：点击 ({cursor.x},{cursor.y})");
            Dismiss();
        }

        /// <summary>Whether a screen point lands on this window (children included — a WinUI window
        /// composites its content, so the root handle is the window itself).</summary>
        private bool IsOverSelf(int screenX, int screenY)
        {
            if (_hwnd == IntPtr.Zero) return false;

            var point = new WindowInterop.POINT { x = screenX, y = screenY };
            IntPtr hit = WindowInterop.WindowFromPoint(point);
            if (hit == IntPtr.Zero) return false;

            IntPtr root = WindowInterop.GetAncestor(hit, WindowInterop.GA_ROOT);
            if (root == IntPtr.Zero) root = hit;
            return root == _hwnd;
        }

        private void Dismiss()
        {
            if (_disposed) return;

            LastLightDismissTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            IsOpen = false;
            _dismissTimer?.Stop();
            Hide();
            try { Dismissed?.Invoke(); }
            catch (Exception ex) { Logger.Error("详情浮窗关闭回调失败", ex); }
        }

        private void OnWindowClosed(object sender, WindowEventArgs args)
        {
            _dismissTimer?.Stop();
            if (_surface != null)
            {
                _surface.ThemeSource = null;
                _surface.PaintedChanged -= OnSurfacePaintedChanged;
                _surface = null;
            }

            IsOpen = false;
            _visible = false;
            _hwnd = IntPtr.Zero;
            _window = null;
            try { Closed?.Invoke(); }
            catch (Exception ex) { Logger.Error("详情浮窗关闭回调失败", ex); }
        }
    }
}