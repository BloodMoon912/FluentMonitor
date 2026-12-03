using System;
using System.IO;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WUXM = Microsoft.UI.Xaml.Media;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// A real WinUI 3 window, used for the settings surface.
    ///
    /// Why not a WPF <see cref="System.Windows.Window"/>: WPF fills its client area with its own
    /// surface, so a DWM backdrop (Mica) applied to that HWND sits *underneath* an opaque WPF
    /// surface and never shows. A WinUI 3 <see cref="Window"/> owns its composition, so
    /// <see cref="MicaBackdrop"/> and the WinUI title bar work the way they do in Windows Settings
    /// — which is exactly what the reference project (Salyts/Taskbar-Fluent-Media-Player) ends up
    /// with after hosting its XAML in a native top-level window.
    ///
    /// The app keeps its WPF windows; this one is created on the same UI thread, sharing the
    /// DispatcherQueue that <see cref="WinUi.EnsureStarted"/> installed.
    /// </summary>
    internal sealed class WinUiWindow : IDisposable
    {
        /// <summary>The caption band the content is extended into (same height the system uses at 96 DPI).</summary>
        private const double TitleBandDip = 32.0;

        private Window _window;
        private Action _onClosed;
        private IntPtr _hwnd;
        private MicaSurface _surface;

        internal bool IsOpen => _window != null;

        /// <summary>The native HWND (0 before the window exists or after it closed).</summary>
        internal IntPtr Hwnd => _hwnd;

        /// <summary>
        /// Brings an already open window back to the front. Returns false when there is no window to
        /// bring back, so the caller can build a new one instead of silently doing nothing.
        ///
        /// Activate() alone is not enough here: a window the user minimised comes back as an icon, a
        /// window hidden behind the topmost overlay stays behind it, and a window owned by an elevated
        /// process does not get the foreground without a hand-off (gotcha §7). So: unhide, restore,
        /// raise, activate, and only then claim the foreground.
        /// </summary>
        internal bool Activate()
        {
            var window = _window;
            if (window == null) return false;

            try
            {
                if (_hwnd == IntPtr.Zero)
                {
                    try { _hwnd = Win32Interop.GetWindowFromWindowId(window.AppWindow.Id); }
                    catch (Exception ex) { Logger.WarnOnce("winui-hwnd", "读取设置窗口句柄失败", ex); }
                }

                Reveal(_hwnd);
                window.Activate();
                Foreground(_hwnd);
                return true;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("winui-activate", "激活设置窗口失败", ex);
                return false;
            }
        }

        /// <summary>
        /// Paints the window's own root for the material's state: transparent so the Mica shows, or
        /// the opaque Fluent surface so a window whose controller never attached is not black.
        /// </summary>
        private void ApplySurfaceBackground(bool painted, string when)
        {
            var window = _window;
            if (window == null)
            {
                return;
            }

            try
            {
                var fill = painted
                    ? new SolidColorBrush(Colors.Transparent)
                    : FluentStyle.WindowBackground();
                switch (window.Content)
                {
                    case Panel panel: panel.Background = fill; break;
                    case Control control: control.Background = fill; break;
                    case Border border: border.Background = fill; break;
                }

                if (painted)
                {
                    Logger.Info("设置窗口根背景：材质已就绪（" + when + "）→ 透明，Mica 可见");
                }
                else
                {
                    Logger.Warn("设置窗口根背景：材质不可用（" + when + "，原因："
                        + (_surface != null ? _surface.State : "无 surface")
                        + "）→ 不透明 Fluent 表面");
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("winui-root-material", "设置窗口根背景切换失败", ex);
            }
        }

        private void OnSurfacePaintedChanged(MicaSurface surface, bool painted)
        {
            var window = _window;
            if (window == null)
            {
                return;
            }

            try
            {
                // The event may arrive on the compositor thread: hop to the window's UI thread first.
                window.DispatcherQueue?.TryEnqueue(
                    () => ApplySurfaceBackground(painted, "OnTargetConnected/OnTargetDisconnected"));
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("winui-surface-event", "设置窗口材质状态回调失败", ex);
            }
        }

        /// <summary>Un-hides and un-minimises the window, then raises it above a topmost overlay.</summary>
        private static void Reveal(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !WindowInterop.IsWindow(hwnd)) return;

            if (!WindowInterop.IsWindowVisible(hwnd))
                WindowInterop.ShowWindow(hwnd, WindowInterop.SW_SHOW);
            if (WindowInterop.IsIconic(hwnd))
                WindowInterop.ShowWindow(hwnd, WindowInterop.SW_RESTORE);

            WindowInterop.SetWindowPos(hwnd, WindowInterop.HWND_TOP, 0, 0, 0, 0,
                WindowInterop.SWP_NOMOVE | WindowInterop.SWP_NOSIZE | WindowInterop.SWP_NOACTIVATE);
        }

        /// <summary>
        /// Claims the foreground for a window. SetForegroundWindow is refused while another process
        /// owns the foreground, so attach to that thread for the duration of the call — the same
        /// hand-off MenuHost.TryTakeFocus uses for the menu island.
        /// </summary>
        private static void Foreground(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            if (WindowInterop.SetForegroundWindow(hwnd)) return;

            IntPtr foreground = WindowInterop.GetForegroundWindow();
            if (foreground == hwnd) return;

            uint foregroundThread = foreground == IntPtr.Zero
                ? 0
                : WindowInterop.GetWindowThreadProcessId(foreground, out _);
            uint ownThread = WindowInterop.GetCurrentThreadId();
            bool attached = foregroundThread != 0 && foregroundThread != ownThread &&
                            WindowInterop.AttachThreadInput(ownThread, foregroundThread, true);
            try
            {
                WindowInterop.SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached) WindowInterop.AttachThreadInput(ownThread, foregroundThread, false);
            }
        }

        /// <summary>
        /// Creates and shows the window with the given XAML content. <paramref name="onClosed"/> runs
        /// after WinUI has closed it (the caller usually drops its reference there).
        /// </summary>
        internal void Show(string title, UIElement content, int clientWidth, int clientHeight,
            string backdropPreference = null, Action onClosed = null)
        {
            WinUi.EnsureStarted();
            Logger.Info("设置窗口：XAML 核心就绪");

            _onClosed = onClosed;
            _window = new Window { Title = title };

            // TFMP's settings window has no caption strip: the material runs from the very top edge
            // down and only the three caption buttons sit on it (TFMP 29078-29152). Painting the
            // AppWindowTitleBar transparent is NOT enough on its own — WinUI keeps the caption as a
            // separate band it paints itself, which is the light bar that kept coming back. So the
            // content is extended INTO the title bar: XAML then owns that band, the backdrop shows
            // through it, and a 32 DIP transparent strip at the top of the tree is the drag region.
            int titleBand = 0;
            try
            {
                _window.ExtendsContentIntoTitleBar = true;
                if (_window.ExtendsContentIntoTitleBar)
                {
                    titleBand = (int)Math.Round(TitleBandDip);
                }
            }
            catch (Exception ex)
            {
                // Older Windows App SDK: the window keeps the system caption. Nothing else in the
                // window depends on this, so it degrades to the previous look instead of failing.
                Logger.WarnOnce("winui-extend-titlebar", "内容延伸至标题栏失败，保留系统标题列", ex);
                titleBand = 0;
            }

            if (titleBand > 0)
            {
                var shell = new Grid();
                shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(titleBand) });
                shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

                var dragBand = new Grid
                {
                    Height = titleBand,
                    Background = new SolidColorBrush(Colors.Transparent),
                };

                // Top-left corner of the window gets its own mark, in the place a normal title bar
                // would put the app icon — DWM's caption icon is switched off by
                // DwmMaterial.HideCaptionText, so without this the corner is blank (the request was
                // "在左上角加一個設定圖示"). It is a drag surface, not a button, like the rest of the
                // band.
                FrameworkElement mark = null;
                try
                {
                    // The real Windows Settings icon (%WINDIR%\ImmersiveControlPanel\SystemSettings.exe),
                    // not a Segoe glyph: the request was "設定頁上的圖標用系統設定圖標". The bridge turns a
                    // process icon into a WinUI ImageSource (it is what the process list uses).
                    string settingsExe = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                        "ImmersiveControlPanel", "SystemSettings.exe");
                    WUXM.ImageSource icon = DetailProcessIconBridge.Resolve(settingsExe);
                    if (icon != null)
                    {
                        mark = new Image
                        {
                            Source = icon,
                            Width = 16,
                            Height = 16,
                            Stretch = Stretch.Uniform,
                        };
                    }
                }
                catch (Exception ex)
                {
                    Logger.WarnOnce("winui-title-mark", "读取系统设置图标失败，改用齿轮字形", ex);
                }

                if (mark == null)
                {
                    var glyph = FluentStyle.Icon("\uE713", 16);
                    glyph.Opacity = 0.9;
                    mark = glyph;
                }

                mark.Margin = new Thickness(16, 0, 0, 0);
                mark.VerticalAlignment = VerticalAlignment.Center;
                mark.HorizontalAlignment = HorizontalAlignment.Left;
                dragBand.Children.Add(mark);
                Grid.SetRow(dragBand, 0);
                shell.Children.Add(dragBand);

                // Grid.SetRow takes a FrameworkElement and the caller hands us a UIElement, so the
                // content goes into a one-cell host grid instead of being cast.
                var host = new Grid();
                host.Children.Add(content);
                Grid.SetRow(host, 1);
                shell.Children.Add(host);

                _window.Content = shell;
                _window.SetTitleBar(dragBand);
            }
            else
            {
                _window.Content = content;
            }

            // Mica is the Windows 11 material; on Windows 10 there is no backdrop to set, so the
            // window keeps its plain background (the caller's content already carries its own).
            // Setting SystemBackdrop only SCHEDULES the attach: the real verdict arrives later on
            // PaintedChanged, which is what decides between the material and the opaque fallback
            // (2026-11-26 review 3.1: reading Painted here was a race the old code lost).
            _surface = new MicaSurface();
            _surface.PaintedChanged -= OnSurfacePaintedChanged;
            _surface.PaintedChanged += OnSurfacePaintedChanged;
            try
            {
                _window.SystemBackdrop = _surface;
                Logger.Info("设置窗口：已设置 SystemBackdrop = MicaSurface（材质是否可用由 OnTargetConnected 回报）");
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("winui-backdrop", "此系统不支持 Mica 背景，改用纯色", ex);
            }

            ApplySurfaceBackground(_surface.Painted, "创建时");

            var appWindow = _window.AppWindow;
            if (appWindow != null)
            {
                try
                {
                    // The caller's height is the CONTENT height; the extended caption band sits
                    // above it, so the window grows by exactly that band.
                    appWindow.ResizeClient(new SizeInt32(clientWidth, clientHeight + titleBand));
                }
                catch (Exception ex)
                {
                    Logger.WarnOnce("winui-resize", "调整 WinUI 窗口大小失败", ex);
                }
            }

            // The reference's settings window is ONE continuous material: its caption has no text, no
            // icon and no fill of its own, so the Mica runs from the very top edge down (TFMP
            // 29078-29152 — HideTitleBarText + ApplyMica). WinUI already paints the caption with the
            // system backdrop, so the only work is to stop anything covering it: every caption colour
            // is explicitly transparent and the immersive dark-mode attribute keeps the caption
            // icons on the same side as the surface. An earlier revision filled the frame with the
            // reference's windowColor (243 243 243 / 32 32 32) instead, which reads as "the title bar
            // is not Mica" — the person said exactly that.
            try
            {
                var bar = appWindow.TitleBar;
                var ink = FluentStyle.IsLight
                    ? Windows.UI.Color.FromArgb(255, 0, 0, 0)
                    : Windows.UI.Color.FromArgb(255, 255, 255, 255);
                var inkDim = FluentStyle.IsLight
                    ? Windows.UI.Color.FromArgb(255, 90, 90, 90)
                    : Windows.UI.Color.FromArgb(255, 170, 170, 170);
                var hover = FluentStyle.IsLight
                    ? Windows.UI.Color.FromArgb(30, 0, 0, 0)
                    : Windows.UI.Color.FromArgb(30, 255, 255, 255);
                var down = FluentStyle.IsLight
                    ? Windows.UI.Color.FromArgb(46, 0, 0, 0)
                    : Windows.UI.Color.FromArgb(46, 255, 255, 255);

                bar.BackgroundColor = Colors.Transparent;
                bar.InactiveBackgroundColor = Colors.Transparent;
                bar.ForegroundColor = ink;
                bar.InactiveForegroundColor = inkDim;
                bar.ButtonBackgroundColor = Colors.Transparent;
                bar.ButtonInactiveBackgroundColor = Colors.Transparent;
                bar.ButtonForegroundColor = ink;
                bar.ButtonInactiveForegroundColor = inkDim;
                bar.ButtonHoverBackgroundColor = hover;
                bar.ButtonHoverForegroundColor = ink;
                bar.ButtonPressedBackgroundColor = down;
                bar.ButtonPressedForegroundColor = ink;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("winui-titlebar", "设置窗口标题栏颜色失败", ex);
            }

            // The reference settings window has no caption text or icon at all: its material runs
            // straight into the frame and only the caption buttons sit on top (TFMP 29078-29132).
            // Do the same here, after the window exists — the HWND is what the theme attribute needs.
            try
            {
                var hwnd = Win32Interop.GetWindowFromWindowId(_window.AppWindow.Id);
                DwmMaterial.HideCaptionText(hwnd);
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("winui-caption", "隐藏 WinUI 窗口标题文字失败", ex);
            }

            _window.Closed += (s, e) =>
            {
                if (_surface != null)
                {
                    _surface.ThemeSource = null;
                    _surface.PaintedChanged -= OnSurfacePaintedChanged;
                    _surface = null;
                }

                _window = null;
                _hwnd = IntPtr.Zero;
                var callback = _onClosed;
                _onClosed = null;
                try
                {
                    callback?.Invoke();
                }
                catch (Exception ex)
                {
                    Logger.Error("WinUI 窗口关闭回调失败", ex);
                }
            };

            // The click that opened 设置 came from the menu's popup; this process is elevated and does
            // not own the foreground, so the window is created, activated, and then explicitly raised.
            try { _hwnd = Win32Interop.GetWindowFromWindowId(_window.AppWindow.Id); }
            catch (Exception ex) { Logger.WarnOnce("winui-hwnd", "读取设置窗口句柄失败", ex); }
            bool activated = Activate();
            // One line per stage: the settings window failing to appear must leave evidence of HOW far
            // it got (built, shown, activated, visible), not just "nothing happened".
            Logger.Info("设置窗口：Activate=" + activated
                + " hwnd=0x" + _hwnd.ToInt64().ToString("X")
                + " visible=" + WindowInterop.IsWindowVisible(_hwnd)
                + " 前台=0x" + WindowInterop.GetForegroundWindow().ToInt64().ToString("X"));
        }

        public void Dispose()
        {
            if (_surface != null)
            {
                _surface.ThemeSource = null;
                _surface.PaintedChanged -= OnSurfacePaintedChanged;
                _surface = null;
            }

            var window = _window;
            _window = null;
            _onClosed = null;
            if (window == null) return;
            try { window.SystemBackdrop = null; } catch { }
            try
            {
                window.Close();
            }
            catch (Exception ex)
            {
                Logger.Warn("关闭 WinUI 窗口失败", ex);
            }
        }
    }
}
