using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Microsoft.UI.Xaml.Hosting;
using WUX = Microsoft.UI.Xaml;
using WUXC = Microsoft.UI.Xaml.Controls;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// The XAML island the taskbar's right-click <see cref="WUXC.MenuFlyout"/> lives in: a plain WPF
    /// <see cref="HwndSource"/> whose client area is owned by a
    /// <see cref="DesktopWindowXamlSource"/>. <see cref="SystemMenu"/> builds the framework's own menu
    /// into it and shows it here; this class only owns the window, its bounds and its anchoring.
    ///
    /// <para>Why an island at all: the menu has to be the framework's own <c>MenuFlyout</c> (native
    /// rows, icons, keyboard and light dismiss), and a flyout needs a XAML root to be shown in. The
    /// island is a 1×1 anchor at the cursor; the flyout is NOT constrained to it, because its
    /// 語言 / 字體大小 submenus open beside the parent menu and an island the size of the parent would
    /// clip them. The price is the flyout's own acrylic (microsoft-ui-xaml#9521), which no window on
    /// this machine paints anyway — even 设置's Mica window reads flat #202020.</para>
    ///
    /// <para>Everything here is physical pixels; the XAML inside the island scales itself with the
    /// HWND's DPI. Two hard rules from the rest of the file set apply: the island may only be created
    /// after <see cref="WinUi.EnsureStarted"/> (the thread's single Application + XAML core), and it must
    /// be created on the WPF UI thread, because that is the thread the WinUI core was started on.</para>
    ///
    /// <para>Only one island exists per process (<see cref="SystemMenu"/> keeps it); the window is never
    /// destroyed between openings — it is parked hidden, which is one <c>ShowWindow</c> instead of a new
    /// XAML tree and a new HwndSource per right-click.</para>
    /// </summary>
    internal sealed class MenuHost : IDisposable
    {
        // WS_POPUP | WS_CLIPCHILDREN | WS_CLIPSIBLINGS: a borderless top-level window. The styles are
        // spelled out here because WindowInterop only carries the ones its own windows need.
        private const int WsPopup = unchecked((int)WindowInterop.WS_POPUP);
        private const int WsClipChildren = 0x02000000;
        private const int WsClipSiblings = 0x04000000;

        private HwndSource _source;
        private DesktopWindowXamlSource _island;
        private WUXC.Grid _root;
        private WUXC.Border _anchor;
        private IntPtr _hwnd;
        private int _left;
        private int _top;
        private int _width = 1;
        private int _height = 1;
        private bool _visible;
        private readonly string _className;

        /// <summary>Creates a host for one island. The class name is the HWND's window class, so two
        /// islands (the menu's and the detail popup's) stay apart in window enumeration and logs.
        /// The window itself is only created by <see cref="EnsureCreated"/>.</summary>
        internal MenuHost(string className = "FluentMonitorMenuIsland")
        {
            _className = className;
        }

        internal IntPtr Hwnd => _hwnd;

        /// <summary>The island window lost activation. A surface that uses the island as its real
        /// window (not just as an anchor) treats this as click-outside.</summary>
        internal event Action Deactivated;

        /// <summary>The 1×1 element inside the island that the flyout is anchored to.</summary>
        internal WUX.FrameworkElement Anchor => _anchor;

        internal int WidthPx => _width;
        internal int HeightPx => _height;

        /// <summary>
        /// Creates the island (once) on the calling thread. Must run on the WPF UI thread and after
        /// <see cref="WinUi.EnsureStarted"/>; the initial bounds are 1×1 at the cursor.
        /// </summary>
        internal void EnsureCreated(int cursorX, int cursorY)
        {
            if (_source != null) return;

            WinUi.EnsureStarted();

            var parameters = new HwndSourceParameters(_className)
            {
                WindowStyle = WsPopup | WsClipChildren | WsClipSiblings,
                // Tool window: no Alt+Tab entry and no taskbar button for a surface that lives for
                // ~2 s at a time. It is NOT WS_EX_NOACTIVATE — the menu has to take the keyboard
                // (Escape, arrow keys) while it is open, which is also how Windows' own menus behave.
                ExtendedWindowStyle = unchecked((int)WindowInterop.WS_EX_TOOLWINDOW),
                PositionX = cursorX,
                PositionY = cursorY,
                Width = 1,
                Height = 1,
            };
            _source = new HwndSource(parameters);

            // WPF still needs a visual root; it stays empty (and, once the flyout is measured, is
            // completely covered by the flyout's own popup window).
            _source.RootVisual = new System.Windows.Controls.Border
            {
                Background = System.Windows.Media.Brushes.Black,
            };

            _hwnd = _source.Handle;

            // WM_ACTIVATE(WA_INACTIVE): the island is a real popup window for the detail flyout, so
            // "the user clicked somewhere else" arrives here — the exact signal Window.Deactivated
            // used to give. MenuFlyout does not need it (its own light dismiss + the menu's input
            // poll cover that case), so the handler only forwards the message.
            _source.AddHook(OnWindowMessage);

            _island = new DesktopWindowXamlSource();
            // WinUI 3 takes a WindowId, not an HWND: the island is bound to the WPF window handle.
            _island.Initialize(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd));

            _root = new WUXC.Grid();

            _anchor = new WUXC.Border
            {
                Width = 1,
                Height = 1,
                HorizontalAlignment = WUX.HorizontalAlignment.Left,
                VerticalAlignment = WUX.VerticalAlignment.Top,
                IsHitTestVisible = false,
            };
            _root.Children.Add(_anchor);
            _island.Content = _root;

            // Windows 11 rounds and outlines every top-level popup; on this surface that would be a
            // second frame around the flyout's own border, in the wrong radius. (Probe: this call also
            // disables DWM non-client rendering, which is suspected of blanking the whole window.)
            DwmMaterial.RemoveWindowBorder(_hwnd);

            Logger.Info($"岛已创建：{_className}（WPF 宿主 + DesktopWindowXamlSource，hwnd=0x{_hwnd.ToInt64():X}，"
                        + "1x1 锚点 → 弹出层不约束于岛）");
        }

        /// <summary>The island's DPI scale (1.0 at 96 DPI); read from the HWND, so it is per-monitor.</summary>
        internal double DpiScale()
        {
            if (_hwnd == IntPtr.Zero) return 1.0;
            uint dpi = WindowInterop.GetDpiForWindow(_hwnd);
            return dpi <= 96u ? 1.0 : dpi / 96.0;
        }

        /// <summary>
        /// Puts the island's bottom-left corner at the cursor, growing up and to the right, and keeps
        /// it inside the cursor's monitor work area. The menu is the same rectangle because the anchor
        /// sits at the island's bottom-left (see <see cref="SetAnchorBottomLeft"/>).
        /// </summary>
        internal void FitToCursor(int cursorX, int cursorY, int widthPx, int heightPx, out bool fitted)
        {
            int width = Math.Max(1, widthPx);
            int height = Math.Max(1, heightPx);

            var point = new WindowInterop.POINT { x = cursorX, y = cursorY };
            IntPtr monitor = WindowInterop.MonitorFromPoint(point, WindowInterop.MONITOR_DEFAULTTONEAREST);
            var info = new WindowInterop.MONITORINFO
            {
                cbSize = (uint)Marshal.SizeOf<WindowInterop.MONITORINFO>(),
            };
            bool hasMonitor = WindowInterop.GetMonitorInfoW(monitor, ref info);
            if (!hasMonitor) info.rcWork = new WindowInterop.RECT { left = 0, top = 0, right = 0, bottom = 0 };

            int left = cursorX;
            int top = cursorY - height;
            fitted = true;

            if (hasMonitor)
            {
                int workWidth = info.rcWork.right - info.rcWork.left;
                int workHeight = info.rcWork.bottom - info.rcWork.top;
                if (left + width > info.rcWork.right) left = info.rcWork.right - width;
                if (left < info.rcWork.left) left = info.rcWork.left;
                if (top < info.rcWork.top)
                {
                    // Not enough room above the cursor: the island is clipped to the work area, and
                    // the flyout has to squeeze into it (logged, so a squeezed menu is not a mystery).
                    top = info.rcWork.top;
                    int clipped = info.rcWork.bottom - top;
                    if (clipped < height)
                    {
                        height = Math.Max(1, clipped);
                        fitted = false;
                    }
                }
                if (height > workHeight) { height = workHeight; fitted = false; }
                if (width > workWidth) { width = workWidth; fitted = false; }
            }

            SetBounds(left, top, width, height);
        }

        /// <summary>
        /// Puts the island at an exact screen rectangle — used right after the flyout has been
        /// measured, so the island ends up the menu's own size at the menu's own position.
        /// </summary>
        internal void FitToRect(int left, int top, int widthPx, int heightPx) =>
            SetBounds(left, top, Math.Max(1, widthPx), Math.Max(1, heightPx));

        /// <summary>Anchors the popup to the island's TOP-left corner — the pairing a flyout that is
        /// the size of the island itself needs (the programmer's popup, not the menu).</summary>
        internal void SetAnchorTopLeft()
        {
            if (_anchor == null) return;
            _anchor.Margin = new WUX.Thickness(0);
        }

        /// <summary>Anchors the flyout to the island's bottom-left corner (it opens upwards).</summary>
        internal void SetAnchorBottomLeft()
        {
            if (_anchor == null) return;
            double dpi = DpiScale();
            // 末尾减半像素:讓選單底邊正好壓在島的底邊上,不多出一條宿主視窗的縫。
            _anchor.Margin = new WUX.Thickness(0, Math.Max(0, _height / dpi - 0.5), 0, 0);
        }

        /// <summary>Shows the island without activating it (the menu activates it when it opens).</summary>
        internal void ShowWindow()
        {
            if (_hwnd == IntPtr.Zero || _visible) return;
            WindowInterop.ShowWindow(_hwnd, WindowInterop.SW_SHOWNOACTIVATE);
            _visible = true;

            // Topmost: the menu and the detail popup are popped from an elevated taskbar and must sit
            // over whatever is in front (this machine regularly runs a borderless fullscreen game, and
            // a plain popup would open behind it). No activation: the caller decides about focus.
            WindowInterop.SetWindowPos(_hwnd, WindowInterop.HWND_TOPMOST, 0, 0, 0, 0,
                WindowInterop.SWP_NOMOVE | WindowInterop.SWP_NOSIZE | WindowInterop.SWP_NOACTIVATE);
        }

        internal void HideWindow()
        {
            if (_hwnd == IntPtr.Zero || !_visible) return;
            WindowInterop.ShowWindow(_hwnd, WindowInterop.SW_HIDE);
            _visible = false;
        }

        /// <summary>Whether a screen point (physical pixels) is inside the island.</summary>
        internal bool ContainsPoint(int x, int y) =>
            x >= _left && y >= _top && x < _left + _width && y < _top + _height;

        /// <summary>
        /// Gives the island the foreground so the flyout receives the keyboard. An elevated process
        /// cannot just call <c>SetForegroundWindow</c> — it is refused while another app owns the
        /// foreground (logged as 未能取得前景) — so the island attaches to the foreground thread for
        /// the length of the call, which is the documented route for a tool window of an elevated
        /// process. Returns false when even that is refused; the menu then works with the mouse only.
        /// </summary>
        internal bool TryTakeFocus()
        {
            if (_hwnd == IntPtr.Zero) return false;
            if (WindowInterop.SetForegroundWindow(_hwnd)) return true;

            IntPtr foreground = WindowInterop.GetForegroundWindow();
            if (foreground == IntPtr.Zero) return false;

            uint foregroundThread = WindowInterop.GetWindowThreadProcessId(foreground, out _);
            uint selfThread = WindowInterop.GetCurrentThreadId();
            if (foregroundThread == 0 || foregroundThread == selfThread) return false;
            if (!WindowInterop.AttachThreadInput(selfThread, foregroundThread, true)) return false;
            try
            {
                return WindowInterop.SetForegroundWindow(_hwnd);
            }
            finally
            {
                WindowInterop.AttachThreadInput(selfThread, foregroundThread, false);
            }
        }

        private IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_ACTIVATE = 0x0006;
            const int WA_INACTIVE = 0;

            if (msg == WM_ACTIVATE && (wParam.ToInt64() & 0xFFFF) == WA_INACTIVE)
            {
                try { Deactivated?.Invoke(); }
                catch (Exception ex) { Logger.WarnOnce("island-deactivated", "岛失活回调失败", ex); }
            }

            return IntPtr.Zero;
        }

        private void SetBounds(int left, int top, int widthPx, int heightPx)
        {
            _left = left;
            _top = top;
            _width = Math.Max(1, widthPx);
            _height = Math.Max(1, heightPx);

            WindowInterop.SetWindowPos(_hwnd, IntPtr.Zero, _left, _top, _width, _height,
                WindowInterop.SWP_NOZORDER | WindowInterop.SWP_NOACTIVATE);

            // The island's content has to follow the host's client area; the site bridge is the only
            // thing holding the two together.
            try
            {
                _island.SiteBridge.MoveAndResize(new Windows.Graphics.RectInt32(0, 0, _width, _height));
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("menu-island-resize", "右键菜单岛同步大小失败（选单可能被裁）", ex);
            }
        }

        public void Dispose()
        {
            HideWindow();
            try { _island?.Dispose(); }
            catch (Exception ex) { Logger.WarnOnce("menu-island-dispose", "释放右键菜单岛失败", ex); }
            _island = null;
            try { _source?.Dispose(); }
            catch (Exception ex) { Logger.WarnOnce("menu-island-dispose-window", "释放右键菜单宿主窗口失败", ex); }
            _source = null;
            _hwnd = IntPtr.Zero;
        }
    }
}