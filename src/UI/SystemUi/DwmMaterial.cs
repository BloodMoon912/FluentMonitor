using System;
using System.Runtime.InteropServices;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// DWM window material for the WPF shells that host a WinUI island.
    ///
    /// The reference implementation this project follows (Salyts/Taskbar-Fluent-Media-Player) draws
    /// its settings window the same way: a native window whose material is the Windows 11 system
    /// backdrop — <c>DwmSetWindowAttribute(hwnd, 38 /*DWMWA_SYSTEMBACKDROP_TYPE*/, Mica)</c> plus
    /// immersive dark mode and a transparent client area, with the XAML island painting only the
    /// cards on top. WPF can do exactly that as long as nothing in the window is layered
    /// (<c>AllowsTransparency</c> would replace the DWM backdrop with a bitmap).
    /// </summary>
    internal static class DwmMaterial
    {
        // --- caption text removal (the reference hides its settings window's caption text) ---
        // TFMP HideTitleBarText 29078-29087 sets WTNCA_NODRAWCAPTION|WTNCA_NODRAWICON, so the caption
        // carries no text or icon and only the caption buttons remain. Its frame colour
        // (29093-29132 ApplyTitleBar) is applied by WinUiWindow through AppWindowTitleBar, which an
        // AppWindowTitleBar fill and a DWM caption attribute would otherwise fight over.
        private const int WTA_NONCLIENT = 1;
        private const int WTNCA_NODRAWCAPTION = 0x00000002;
        private const int WTNCA_NODRAWICON = 0x00000001;

        [StructLayout(LayoutKind.Sequential)]
        private struct WTA_OPTIONS
        {
            public int Flags;
            public int Mask;
        }

        [DllImport("uxtheme.dll")]
        private static extern int SetWindowThemeAttribute(IntPtr hwnd, int attribute, ref WTA_OPTIONS options, int size);

        /// <summary>
        /// Drops the caption text and the window icon, and lets the backdrop show through the frame.
        /// Keeps the caption buttons, exactly like the reference settings window. Never throws: on a
        /// build without uxtheme the window simply keeps its normal caption.
        /// </summary>
        internal static void HideCaptionText(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            try
            {
                var options = new WTA_OPTIONS
                {
                    Flags = WTNCA_NODRAWCAPTION | WTNCA_NODRAWICON,
                    Mask = WTNCA_NODRAWCAPTION | WTNCA_NODRAWICON,
                };

                SetWindowThemeAttribute(hwnd, WTA_NONCLIENT, ref options, Marshal.SizeOf(typeof(WTA_OPTIONS)));

                // The caption FILL is not set here: DWMWA_COLOR_NONE hands the frame back to the
                // system and this build paints it white, which is what the user saw. WinUiWindow
                // sets the fill through AppWindowTitleBar instead (the reference's windowColor).
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("dwm-caption", "隐藏标题栏文字失败", ex);
            }
        }

        /// <summary>
        /// Whether this system can paint a DWM backdrop at all (Windows 11 22000+). The settings surface
        /// uses it to decide between translucent cards over Mica and the solid fallback colours.
        /// </summary>
        internal static bool IsBackdropSupported =>
            Environment.OSVersion.Version.Build >= 22000;

        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
        private const int DWMSBT_MAINWINDOW = 2;      // Mica
        private const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic

        [StructLayout(LayoutKind.Sequential)]
        private struct MARGINS
        {
            public int Left;
            public int Right;
            public int Top;
            public int Bottom;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

        /// <summary>
        /// Applies Mica (or Acrylic) to a top-level HWND. Returns false when the OS refuses the
        /// backdrop — Windows 10 has no system backdrop at all, and the window then stays solid,
        /// which is the documented fallback rather than an error worth reporting.
        /// </summary>
        internal static bool Apply(IntPtr hwnd, bool lightTheme, bool acrylic = false)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                int dark = lightTheme ? 0 : 1;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

                // -1 margins: the whole client area is the material, so the island can paint cards
                // straight onto it.
                var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                int hrMargins = DwmExtendFrameIntoClientArea(hwnd, ref margins);

                int type = acrylic ? DWMSBT_TRANSIENTWINDOW : DWMSBT_MAINWINDOW;
                int hr = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref type, sizeof(int));
                if (hrMargins != 0)
                {
                    // 沒有玻璃區，DWM 就沒有地方畫材質——材質「設定成功」也沒有畫面。
                    Logger.WarnOnce("dwm-margins", $"扩展玻璃区失败 hr=0x{hrMargins:X8}（材质不会有画面）");
                }

                return hr == 0;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("dwm-material", "套用視窗材質失敗", ex);
                return false;
            }
        }

        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_BORDER_COLOR = 34;
        private const int DWMWCP_ROUND = 2;
        private const int DWMWA_COLOR_NONE = -2;  // 0xFFFFFFFE: "no border", not "black"

        // The hairline the user still saw after DWMWA_BORDER_COLOR= none: a window that keeps the
        // standard frame bits has a non-client area, and DWM paints a 1 px edge for it no matter
        // what colour the border attribute asks for. So the frame is removed twice over — the
        // window style loses WS_CAPTION/WS_THICKFRAME/WS_SYSMENU, and DWM is told not to render the
        // non-client area at all.
        private const int DWMWA_NCRENDERING_POLICY = 2;
        private const int DWMNCRP_DISABLED = 1;
        private const int GWL_STYLE = -16;
        private const long WS_THICKFRAME = 0x00040000L;
        private const long WS_SYSMENU = 0x00080000L;
        private const long WS_CAPTION = 0x00C00000L;   // WS_BORDER | WS_DLGFRAME

        /// <summary>
        /// Takes off the 1 px frame DWM draws around every top-level window (a light hairline in
        /// dark theme, the "white frame" a borderless popup must not have) and asks for the rounded
        /// corners the old WPF detail window declared with FluentWpfCore's WindowCorner="Round".
        /// SetBorderAndTitleBar(false,false) removes the caption and the resize frame, but not this
        /// border: it belongs to the window's own composition surface, not to the presenter.
        /// </summary>
        /// <returns>False when DWM refused — Windows 10 has no corner preference, and the border
        /// value is ignored there too; the window then keeps the flat square look it always had.</returns>
        internal static bool RemoveWindowBorder(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;

            // 這一步是使用者回報的「窗外還有一圈白線」的唯一現場，所以它不再只是「呼叫一次
            // DWM 就假設成功」：每個 DwmSetWindowAttribute 的 HRESULT 都留下來，套用完立刻用
            // DwmGetWindowAttribute 讀回 DWM 真正存下來的值，再據此決定回傳值。
            // 讀回值與 HRESULT 的意義（實測順序見 DetailWindowUi.ApplyWindowFrame 的呼叫處）：
            //   borderColor == DWMWA_COLOR_NONE(0xFFFFFFFE)  → DWM 接受了「沒有框顏色」；
            //   讀回 0x00000000 或 set 的 HRESULT != S_OK  → DWM 拒絕，視窗仍會畫出 1 px 描邊；
            //   cornerPreference == DWMWCP_ROUND(2)         → 圓角生效（Win10 會拒絕）。
            try
            {
                // ① 先拿掉標準框樣式（並用 SWP_FRAMECHANGED 讓 NC 區重算），
                // ② 再叫 DWM 不要渲染 NC 區，
                // ③ 最後才是原本的 DWMWA_BORDER_COLOR = NONE。
                // 每一步都留證據：使用者回報的白邊就是這三步其中一步沒生效。
                long styleBefore = StripStandardFrame(hwnd);
                int hrSetNcr = SetNoNcRendering(hwnd);
                Logger.Info(string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "視窗 NC 清理 hwnd=0x{0:X8} GWL_STYLE before=0x{1:X8} DWMWA_NCRENDERING_POLICY({2}) set=0x{3:X8} target=DWMNCRP_DISABLED({4})",
                    hwnd.ToInt64(), styleBefore & 0xFFFFFFFFL, DWMWA_NCRENDERING_POLICY,
                    hrSetNcr, DWMNCRP_DISABLED));

                int none = DWMWA_COLOR_NONE;
                int hrSetBorder = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref none, sizeof(int));

                int round = DWMWCP_ROUND;
                int hrSetCorner = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));

                int borderValue;
                int hrGetBorder = DwmGetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, out borderValue, sizeof(int));
                int cornerValue;
                int hrGetCorner = DwmGetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, out cornerValue, sizeof(int));

                bool borderRemoved = hrSetBorder == 0 && hrGetBorder == 0 && borderValue == DWMWA_COLOR_NONE;
                bool cornerRounded = hrSetCorner == 0 && hrGetCorner == 0 && cornerValue == DWMWCP_ROUND;

                string report = DescribeFrame(hwnd, borderValue, hrSetBorder, hrGetBorder, cornerValue, hrSetCorner, hrGetCorner);
                if (borderRemoved && cornerRounded)
                {
                    Logger.Info(report + " → 已生效");
                }
                else
                {
                    // 同一個 key 只留第一筆：這個方法會被 Activated 與 ShowColumn 各叫一次，
                    // 失敗時要看的是第一次的現場，不是重複的同一行。
                    Logger.WarnOnce("dwm-border-readback", report + " → DWM 未接受，窗外描邊可能仍在", null);
                }

                return borderRemoved;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("dwm-border", "移除視窗邊框失敗", ex);
                return false;
            }
        }

        /// <summary>
        /// 從 GWL_STYLE 拿掉 WS_CAPTION / WS_THICKFRAME / WS_SYSMENU，並用 SWP_FRAMECHANGED
        /// 要系統重算非客戶區。少了標準框，DWM 就沒有那 1 px 邊界可以畫。
        /// </summary>
        /// <returns>改動前的 style（讀不到回 0，呼叫處只把它寫進日誌）。</returns>
        private static long StripStandardFrame(IntPtr hwnd)
        {
            try
            {
                long style = WindowInterop.GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
                if (style == 0)
                {
                    return 0;
                }

                long next = style & ~(WS_CAPTION | WS_THICKFRAME | WS_SYSMENU);
                if (next != style)
                {
                    WindowInterop.SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(next));
                    WindowInterop.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                        WindowInterop.SWP_NOMOVE | WindowInterop.SWP_NOSIZE | WindowInterop.SWP_NOZORDER
                        | WindowInterop.SWP_NOACTIVATE | WindowInterop.SWP_FRAMECHANGED);
                }

                return style;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("dwm-style", "移除視窗標準框樣式失敗", ex);
                return 0;
            }
        }

        /// <summary>DWMNCRP_DISABLED: DWM 不渲染非客戶區，任何殘餘邊界都不會出現。</summary>
        /// <summary>
        /// The DWM frame attributes for a window whose surface is a COMPOSITOR MATERIAL (the detail
        /// popup's Mica). Only the attributes that cannot stop DWM from painting the material are
        /// touched: immersive dark mode, the rounded-corner preference, and
        /// <c>DWMWA_BORDER_COLOR = none</c>.
        ///
        /// <para>It deliberately does NOT go through <see cref="RemoveWindowBorder"/>: that one sets
        /// <c>DWMWA_NCRENDERING_POLICY = DWMNCRP_DISABLED</c>, i.e. "DWM must not render the
        /// non-client area" — the band a system backdrop is composited in. A window that wants Mica
        /// must keep non-client rendering enabled and get rid of its frame with
        /// <c>OverlappedPresenter.SetBorderAndTitleBar(false, false)</c> instead.</para>
        /// </summary>
        internal static void ApplyMaterialFrame(IntPtr hwnd, bool lightTheme)
        {
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            int dark = lightTheme ? 0 : 1;
            int hrDark = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            int none = DWMWA_COLOR_NONE;
            int hrBorder = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref none, sizeof(int));

            int round = 2;
            int hrCorner = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));

            int borderRead;
            int hrGetBorder = DwmGetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, out borderRead, sizeof(int));

            Logger.Debug(string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "详情浮窗材质边框 hwnd=0x{0:X8} dark=0x{1:X8} border=0x{2:X8} corner=0x{3:X8} borderRead=0x{4:X8} hrGet=0x{5:X8}（不碰 NCRENDERING）",
                hwnd.ToInt64(), hrDark, hrBorder, hrCorner, borderRead, hrGetBorder));
        }

        /// <returns>DwmSetWindowAttribute 的 HRESULT（0 = S_OK）。</returns>
        private static int SetNoNcRendering(IntPtr hwnd)
        {
            try
            {
                int policy = DWMNCRP_DISABLED;
                return DwmSetWindowAttribute(hwnd, DWMWA_NCRENDERING_POLICY, ref policy, sizeof(int));
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("dwm-ncrendering", "關閉非客戶區渲染失敗", ex);
                return -1;
            }
        }

        /// <summary>
        /// 把一次移除嘗試的兩個屬性（設定的 HRESULT + 讀回的值）排成一行日誌。呼叫處
        /// （<c>DetailWindowUi.ApplyWindowFrame</c>）也用它記錄「視窗顯示後重套」的同一組值，
        /// 因此報告裡的白框證據與程式寫進 log 的內容是同一份資料。
        /// </summary>
        internal static string DescribeFrame(IntPtr hwnd, int borderValue, int hrSetBorder, int hrGetBorder,
                                            int cornerValue, int hrSetCorner, int hrGetCorner)
        {
            return string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "視窗邊框 hwnd=0x{0:X8} DWMWA_BORDER_COLOR({1}) set=0x{2:X8} read=0x{3:X8} value=0x{4:X8} "
                + "DWMWA_WINDOW_CORNER_PREFERENCE({5}) set=0x{6:X8} read=0x{7:X8} value={8}",
                hwnd.ToInt64(), DWMWA_BORDER_COLOR, hrSetBorder, hrGetBorder, borderValue & unchecked((int)0xFFFFFFFF),
                DWMWA_WINDOW_CORNER_PREFERENCE, hrSetCorner, hrGetCorner, cornerValue);
        }

        /// <summary>
        /// 只讀：把目前的兩個 frame 屬性讀回來排成一行（不寫、不 log）。供呼叫處在「視窗顯示後」
        /// 重套之前記一筆現況，也讓報告能引用同一個格式的讀回值。
        /// </summary>
        internal static string ReadFrame(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return "視窗邊框 hwnd=0x0（尚未建立）";
            }

            try
            {
                int borderValue;
                int hrGetBorder = DwmGetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, out borderValue, sizeof(int));
                int cornerValue;
                int hrGetCorner = DwmGetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, out cornerValue, sizeof(int));

                return string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "視窗邊框現況 hwnd=0x{0:X8} borderColor=0x{1:X8}(read=0x{2:X8}) cornerPreference={3}(read=0x{4:X8})",
                    hwnd.ToInt64(), borderValue & unchecked((int)0xFFFFFFFF), hrGetBorder, cornerValue, hrGetCorner);
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("dwm-border-read", "讀取視窗邊框屬性失敗", ex);
                return "視窗邊框現況讀取失敗";
            }
        }
    }
}
