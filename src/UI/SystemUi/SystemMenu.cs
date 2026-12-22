using System;
using System.Collections.Generic;
using System.Text;
using System.Windows.Threading;
using Microsoft.UI.Xaml.Controls;
using WUXP = Microsoft.UI.Xaml.Controls.Primitives;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// The icon of a menu row, named by MEANING rather than by glyph: the WinUI 3 <see cref="Symbol"/>
    /// set is what we can rely on without shipping a font, and its names are the mapping's business
    /// (see <see cref="SystemMenu.GlyphOf"/>). Keeping this enum framework-free also keeps callers
    /// (App) from having to reference Microsoft.UI.Xaml just to describe a menu.
    /// </summary>
    internal enum MenuGlyph
    {
        None,
        Floating,
        Topmost,
        EdgeHide,
        FullScreenHide,
        Compact,
        IconLabels,
        Language,
        FontSize,
        History,
        Media,
        Lyrics,
        AudioViz,
        TaskbarClock,
        Separator,
        Update,
        Settings,
        Exit,
    }

    /// <summary>One row of the taskbar menu, described independently of any UI framework.</summary>
    internal sealed class MenuEntry
    {
        internal string Text = string.Empty;
        internal bool IsSeparator;
        internal bool Checkable;
        internal bool IsChecked;
        internal bool Enabled = true;
        internal Action<bool> Invoke;
        internal List<MenuEntry> Children;
        internal MenuGlyph Glyph;

        internal static MenuEntry Separator() => new MenuEntry { IsSeparator = true, Text = "-" };

        internal static MenuEntry Action(MenuGlyph glyph, string text, Action invoke) =>
            new MenuEntry { Glyph = glyph, Text = text, Invoke = _ => invoke() };

        internal static MenuEntry Toggle(MenuGlyph glyph, string text, bool isChecked, Action<bool> invoke) =>
            new MenuEntry { Glyph = glyph, Text = text, Checkable = true, IsChecked = isChecked, Invoke = invoke };

        internal static MenuEntry Sub(MenuGlyph glyph, string text, params MenuEntry[] children) =>
            new MenuEntry { Glyph = glyph, Text = text, Children = new List<MenuEntry>(children) };

        internal MenuEntry WithEnabled(bool enabled)
        {
            Enabled = enabled;
            return this;
        }
    }

    /// <summary>
    /// The taskbar's right-click menu: the content model (this file) + the framework's own
    /// <see cref="MenuFlyout"/>, hosted in a XAML island (<see cref="MenuHost"/>). <see cref="App"/>
    /// builds the entry list from live state on every right-click and hands it here, so there is no
    /// cached menu to rebuild when the language, the font size or a switch changes.
    ///
    /// <para>The row vocabulary is the reference implementation's own (TFMP
    /// <c>ShowMediaContextMenu</c>, 10334-10556, and <c>MakeActionContextMenuItem</c>, 10234-10265):
    /// a 12 px glyph in the icon slot of every row, a tick in that slot for a checked toggle, a
    /// chevron plus a nested list for a submenu, and a 1 px rule between groups. Glyphs are mapped to
    /// <see cref="Symbol"/> members so the code points stay bit-identical to a <c>SymbolIcon</c>.</para>
    ///
    /// <para><b>Why the island has to be the size of the menu.</b> A flyout shown with
    /// <c>ShouldConstrainToRootBounds = false</c> leaves its island, and outside it WinUI switches the
    /// menu's own acrylic off, leaving the opaque fallback tint (microsoft-ui-xaml#9521) — that is
    /// exactly the "背景沒有 Mica" report this surface spent three rewrites on. The old anchor island
    /// was 24×24, so the flyout could only live outside it. This one is not: the flyout is shown
    /// <em>inside</em> the island with the default <c>ShouldConstrainToRootBounds</c>, which is the one
    /// arrangement where the framework still paints the menu material itself.</para>
    ///
    /// <para>Its size is and can only be the menu's own size, so it is measured: an unconstrained
    /// first show (1×1 island, one frame) reports the flyout's real pixel rect through
    /// <see cref="FindMenuPopup"/>, and the island is then fitted to exactly that rect and the menu
    /// re-shown in the same screen rectangle. The measurement is cached per content shape, so only the
    /// first open after a layout or language change pays for it; later opens are a single show. The
    /// cache is what keeps the island from being a visible box around the menu: the flyout's popup
    /// covers the island's own (unpainted) client area exactly.</para>
    ///
    /// <para>Three surface directions were tried before this one and are closed; do not retry them:
    /// ① a hand-rolled <c>AcrylicBrush</c> on the flyout presenter (falls back to its opaque
    /// <c>FallbackColor</c>); ② <c>FlyoutBase.SystemBackdrop</c> (the setter succeeds, logs success,
    /// and the menu stays opaque — microsoft-ui-xaml #10087); ③ a real WinUI window with
    /// <c>DesktopAcrylicBackdrop</c> plus a screenshot blurred behind it (wheels reinvented, and this
    /// machine's DWM paints no material for any window — see gotchas §53.4).</para>
    /// </summary>
    internal sealed class SystemMenu : IDisposable
    {
        /// <summary>The reference's menu icon size (TFMP <c>g_settings.buttonIconSize</c> default).</summary>
        internal const double MenuIconSize = 12;

        /// <summary>The check mark drawn in the icon slot of a checked toggle (Segoe Fluent Icons).</summary>
        private const string GlyphCheck = "\uE73E";

        // How often the open menu samples key/mouse state for the cases the WinEvent hook cannot see
        // (Esc, and a click on one of OUR windows, which does not move the foreground). 80 ms could
        // swallow a click that starts and ends inside one tick; 16 ms is one frame and costs four
        // GetAsyncKeyState calls. The "clicked another application" case does NOT depend on this
        // poll at all any more - see the foreground WinEvent hook below.
        private const int DismissPollMs = 16;

        // The island is only an anchor: the flyout is NOT constrained to it, so the menu decides its
        // own size and the 語言 / 字體大小 submenus can fly out beside it.
        private const int AnchorSizePx = 1;

        // ShowAt on an anchor the framework has not realised yet is a silent no-op: no exception,
        // no Closed event, no menu. Re-issuing ShowAt on a short timer is the only reliable signal
        // (FlyoutBase.IsOpen is), and 8 x 40 ms is well under a human's second click.
        private const int OpenRetryMs = 40;
        private const int MaxOpenAttempts = 8;

        private readonly MenuHost _host = new MenuHost();
        private MenuFlyout _flyout;
        private DispatcherTimer _dismissTimer;
        private DispatcherTimer _openTimer;
        private int _openAttempts;
        private bool _open;
        private bool _buttonsUp;

        // A second right-click while the menu is open used to be DROPPED ("if (_showPending) return").
        // The newest request now wins: Show bumps _requestId, keeps the request as pending, closes what
        // is on screen and re-opens on the next dispatcher turn from that pending slot, so a burst of
        // clicks settles on the last one instead of losing any. Every deferred callback carries the id
        // it was scheduled for, so a stale one can never touch the menu that opened after it.
        private int _requestId;
        private int _openRequestId;
        private int _retryRequestId;
        private bool _reopenPending;
        private IReadOnlyList<MenuEntry> _pendingEntries;
        private int _pendingX;
        private int _pendingY;
        private Dispatcher _uiDispatcher;

        // A burst of requests must produce exactly ONE deferred open (that open reads the pending
        // slot, which the newest request has already overwritten). Without this guard three clicks
        // in one dispatcher turn queued three opens and ShowAt ran three times on the same anchor.
        private bool _deferScheduled;

        // Which windows are "the menu". WinUI draws every flyout and submenu in its own popup window,
        // and its class name is not a contract, so the menu takes a BASELINE of this process's
        // top-level windows right before ShowAt and treats anything that appears afterwards as its
        // own - regardless of class or DPI. The class check stays as a second, cheap signal.
        private HashSet<IntPtr> _menuWindows = new HashSet<IntPtr>();
        private HashSet<IntPtr> _baselineWindows = new HashSet<IntPtr>();
        private bool _noMenuWindowLogged;
        private IntPtr _foregroundHook;
        private WindowInterop.WinEventDelegate _foregroundHandler;

        internal bool IsHosted => _open;

        /// <summary>Opens the menu at a screen point (physical pixels), above the cursor.</summary>
        internal void Show(IReadOnlyList<MenuEntry> entries, int physicalX, int physicalY)
        {
            if (entries == null || entries.Count == 0)
            {
                Hide();
                return;
            }

            // Every request is recorded; a newer one overwrites the pending slot instead of being
            // ignored, and the deferred open always reads that slot (latest wins, nothing dropped).
            _pendingEntries = entries;
            _pendingX = physicalX;
            _pendingY = physicalY;
            _requestId++;

            if (_open)
            {
                // The framework tears the previous flyout down asynchronously, so ShowAt in this
                // dispatcher turn is a silent no-op. Close now, open on the next turn.
                _reopenPending = true;
                Hide();
            }

            if (_reopenPending)
            {
                if (_deferScheduled) return;   // one deferred open serves the whole burst
                _deferScheduled = true;
                _uiDispatcher ??= Dispatcher.CurrentDispatcher;
                _uiDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(OpenPending));
                return;
            }

            Open(entries, physicalX, physicalY);
        }

        /// <summary>Opens whatever the newest request asked for (see <see cref="Show"/>).</summary>
        private void OpenPending()
        {
            _reopenPending = false;
            _deferScheduled = false;
            IReadOnlyList<MenuEntry> entries = _pendingEntries;
            if (entries == null) return;
            Open(entries, _pendingX, _pendingY);
        }


        /// <summary>Actually builds and shows the menu. Always called from <see cref="Show"/>.</summary>
        private void Open(IReadOnlyList<MenuEntry> entries, int physicalX, int physicalY)
        {
            try
            {
                _host.EnsureCreated(physicalX, physicalY);

                // The island stays a 1×1 anchor and the flyout is FREE to leave it: the 語言 /
                // 字體大小 submenus open beside the parent menu, and an island sized to the parent
                // would clip them. WinUI then owns the menu's geometry (nothing to measure), at the
                // cost of the flyout's own acrylic (microsoft-ui-xaml#9521) — which this machine does
                // not paint anyway, even for 设置's Mica window (flat #202020).
                _host.FitToCursor(physicalX, physicalY, AnchorSizePx, AnchorSizePx, out _);
                _host.SetAnchorBottomLeft();

                Build(entries, constrain: false);

                // Everything that makes "which window is the menu" answerable is taken right before
                // the popups exist, and the request this menu belongs to is frozen here.
                _openRequestId = _requestId;
                _uiDispatcher ??= Dispatcher.CurrentDispatcher;
                _baselineWindows = OurTopLevels();
                _menuWindows.Clear();
                _noMenuWindowLogged = false;

                _host.ShowWindow();
                _flyout.ShowAt(_host.Anchor);
                _open = true;
                TryTakeFocus();
                StartDismissPoll();
                if (!_flyout.IsOpen) StartOpenRetry();   // anchor not realised yet — see OpenRetryMs

                Logger.Debug($"右键菜单已打开：{entries.Count} 项 @({physicalX},{physicalY}) 材质=岛内原生 MenuFlyout（自由弹出，子菜单可飞出）");
            }
            catch (Exception ex)
            {
                Logger.Error("右键菜单打开失败", ex);
                Hide();
            }
        }

        internal void Hide()
        {
            bool wasOpen = _open;
            _open = false;
            _dismissTimer?.Stop();
            _openTimer?.Stop();
            RemoveForegroundHook();
            _menuWindows.Clear();

            try { _flyout?.Hide(); }
            catch (Exception ex) { Logger.WarnOnce("menu-hide", "关闭右键菜单失败", ex); }

            _host.HideWindow();
            if (wasOpen) Logger.Debug("右键菜单已关闭");
        }

        public void Dispose()
        {
            Hide();
            RemoveForegroundHook();
            _foregroundHandler = null;
            _host.Dispose();
        }

        // ---- flyout ---------------------------------------------------------------------------

        /// <summary>
        /// Builds the framework menu for this open. A fresh flyout per open is intentional: the entry
        /// list carries live state (toggles, enabled rows, translated labels), so reusing one would
        /// need a matching rebuild anyway.
        /// </summary>
        private void Build(IReadOnlyList<MenuEntry> entries, bool constrain)
        {
            var flyout = new MenuFlyout
            {
                Placement = WUXP.FlyoutPlacementMode.Top,
                ShouldConstrainToRootBounds = constrain,
            };
            Append(flyout.Items, entries);

            // Bound to THIS flyout: WinUI tears the previous menu down asynchronously, so its Closed
            // callback arrived after the next menu had opened and closed it - a burst of clicks ended
            // with the newest menu vanishing on its own.
            flyout.Closed += (sender, args) => OnFlyoutClosed(flyout);
            _flyout = flyout;
        }

        private void Append(IList<MenuFlyoutItemBase> items, IReadOnlyList<MenuEntry> entries)
        {
            foreach (MenuEntry entry in entries)
            {
                if (entry.IsSeparator)
                {
                    items.Add(new MenuFlyoutSeparator());
                    continue;
                }

                if (entry.Children != null && entry.Children.Count > 0)
                {
                    var submenu = new MenuFlyoutSubItem { Text = entry.Text, Icon = IconFor(entry) };
                    Append(submenu.Items, entry.Children);
                    items.Add(submenu);
                    continue;
                }

                var item = new MenuFlyoutItem
                {
                    Text = entry.Text,
                    Icon = IconFor(entry),
                    IsEnabled = entry.Enabled,
                };
                MenuEntry captured = entry;
                item.Click += (sender, args) => InvokeItem(captured);
                items.Add(item);
            }
        }

        /// <summary>
        /// The row's icon: the tick for a CHECKED toggle, its own glyph otherwise, and nothing for a
        /// glyph-less row (the text then keeps the icon slot's indentation because WinUI reserves it).
        /// </summary>
        private static IconElement IconFor(MenuEntry entry)
        {
            string glyph = entry.Checkable && entry.IsChecked ? GlyphCheck : GlyphOf(entry.Glyph);
            return glyph == null ? null : new FontIcon { Glyph = glyph, FontSize = MenuIconSize };
        }

        /// <summary>
        /// A row was clicked: close the menu first, then run the callback on the next dispatcher turn.
        /// Closing first matters — the callback opens a window, switches the language or shuts the app
        /// down, and a still-open menu would be light-dismissed by that same focus change halfway
        /// through the work.
        /// </summary>
        private void InvokeItem(MenuEntry entry)
        {
            bool next = !entry.IsChecked;
            Action<bool> callback = entry.Invoke;
            string label = entry.Text;
            Hide();
            Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() =>
                Run(label, () => callback?.Invoke(next))));
        }

        private void OnFlyoutClosed(MenuFlyout source)
        {
            // Only the menu on screen may end this session. A stale flyout's Closed used to run
            // Hide() and pull the NEW menu down with it (快速连按 → 新菜单自己消失).
            if (!ReferenceEquals(source, _flyout))
            {
                Logger.Debug("右键菜单：忽略旧菜单的关闭回调");
                return;
            }

            if (!_open) return;
            _open = false;
            _dismissTimer?.Stop();
            _openTimer?.Stop();
            RemoveForegroundHook();
            _menuWindows.Clear();
            _host.HideWindow();
            Logger.Debug("右键菜单已关闭（light dismiss）");
        }

        /// <summary>
        /// The menu takes the keyboard while it is open (Escape, arrows, submenu keys), which is what a
        /// Windows menu does. The island asks WinUI's host window for the foreground through the
        /// attach-thread route; a refusal only costs the keyboard, never the mouse — and Esc still
        /// closes the menu, because the dismiss poll reads the key globally.
        /// </summary>
        private void TryTakeFocus()
        {
            if (!_host.TryTakeFocus())
            {
                Logger.WarnOnce("menu-focus", "右键菜单未能取得前景（菜单内的 Esc/方向键可能无效；Esc 仍可关闭菜单）");
            }
        }

        // ---- sizing ---------------------------------------------------------------------------


        // ---- light dismiss ---------------------------------------------------------------------

        /// <summary>
        /// Arms light dismiss. Three signals, because no single one covers this window:
        /// the foreground WinEvent (a fast click into another application, delivered immediately),
        /// this poll (Esc, and a click on one of OUR windows, which does not move the foreground),
        /// and WinUI's own light dismiss for everything that reaches the popups.
        /// The press that opened the menu may still be held, so the poll arms itself only once every
        /// button is up and the opening right-click never counts as a click outside.
        /// </summary>
        private void StartDismissPoll()
        {
            _dismissTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(DismissPollMs) };
            _dismissTimer.Tick -= OnDismissTick;
            _dismissTimer.Tick += OnDismissTick;
            _buttonsUp = false;
            _dismissTimer.Start();
            InstallForegroundHook();
        }

        /// <summary>
        /// Re-issues ShowAt until the flyout reports itself open. WinUI creates the menu in a
        /// popup window of its own and refuses silently while the island's XAML anchor is still
        /// being realised — the menu then simply never appears (this is the same failure that hid
        /// the detail flyout; see docs/gotchas.md §56).
        /// </summary>
        private void StartOpenRetry()
        {
            _openAttempts = 0;
            // The retry belongs to the menu that just opened: a timer left over from an earlier
            // request must not push ShowAt into a newer one.
            _retryRequestId = _openRequestId;
            _openTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(OpenRetryMs) };
            _openTimer.Tick -= OnOpenRetryTick;
            _openTimer.Tick += OnOpenRetryTick;
            _openTimer.Start();
        }

        private void OnOpenRetryTick(object sender, EventArgs e)
        {
            if (!_open || _flyout == null || _openRequestId != _retryRequestId)
            {
                _openTimer?.Stop();
                return;
            }

            if (_flyout.IsOpen)
            {
                _openTimer?.Stop();
                return;
            }

            _openAttempts++;
            if (_openAttempts > MaxOpenAttempts)
            {
                _openTimer?.Stop();
                Logger.Warn($"右键菜单打开失败：{MaxOpenAttempts} 次重试后仍未打开（岛 {_host.WidthPx}x{_host.HeightPx}px）");
                Hide();
                return;
            }

            try
            {
                _flyout.ShowAt(_host.Anchor);
                if (_flyout.IsOpen) Logger.Debug($"右键菜单第 {_openAttempts} 次重试后打开");
            }
            catch (Exception ex)
            {
                Logger.Warn("右键菜单重试打开失败", ex);
            }
        }

        private void OnDismissTick(object sender, EventArgs e)
        {
            if (!_open)
            {
                _dismissTimer?.Stop();
                return;
            }

            if (_host.Hwnd == IntPtr.Zero) return;

            // 前景判定在這台機器上行不通：提權的工具視窗拿不到前景（SetForegroundWindow 被拒），
            // 所以使用者一放開原來的視窗，前景就是「別人」——實測開選單 87 ms 後就被判成點到別處。
            // 改成看真實輸入：任何滑鼠鍵的「按下瞬間」或 Esc，且落點在島外，才算點到外面。
            if (Down(WindowInterop.VK_ESCAPE))
            {
                Logger.Debug("右键菜单因 Esc 而关闭");
                Hide();
                return;
            }

            bool anyDown = Down(WindowInterop.VK_LBUTTON) ||
                           Down(WindowInterop.VK_RBUTTON) ||
                           Down(WindowInterop.VK_MBUTTON);

            if (!anyDown)
            {
                // Every button is up: the next press is a real click, not the one that opened the menu.
                _buttonsUp = true;
                return;
            }

            if (!_buttonsUp) return;   // the opening press (or a press already handled) is still held
            _buttonsUp = false;        // consume this press; wait for the release before the next one

            if (!WindowInterop.GetCursorPos(out var cursor)) return;
            if (IsOverMenuSurface(cursor.x, cursor.y)) return;   // a row or submenu click; WinUI closes the flyout

            Logger.Debug($"右键菜单因外部点击而关闭：点击 ({cursor.x},{cursor.y})");
            Hide();
        }

        /// <summary>
        /// Whether a screen point belongs to the menu itself - the island anchor, the main flyout's
        /// popup, or any submenu's popup.
        ///
        /// The island is a 1x1 anchor and the flyout is deliberately unconstrained, so the menu is
        /// drawn by WinUI popup windows that belong to this process but are NOT the island
        /// (<c>_host.ContainsPoint</c> only ever covered the 1x1 anchor and therefore reported every
        /// row click as a click outside).
        ///
        /// The tests run in this order on purpose: island, then the owner chain, then the class, then
        /// the popup windows that appeared since this menu opened. The owner relation comes before any
        /// class name because a class name is not a contract - if WinUI ever renames or re-parents its
        /// popup site, the baseline diff still recognises the menu, so a row click is never mistaken
        /// for a click outside. Anything of another process is always outside.
        /// </summary>
        private bool IsOverMenuSurface(int screenX, int screenY)
        {
            if (_host.Hwnd == IntPtr.Zero) return false;
            if (_host.ContainsPoint(screenX, screenY)) return true;

            // Submenus are created lazily, so the set is refreshed while the menu is up.
            RefreshMenuWindows();

            var point = new WindowInterop.POINT { x = screenX, y = screenY };
            IntPtr hit = WindowInterop.WindowFromPoint(point);
            if (hit == IntPtr.Zero)
            {
                Logger.Debug($"右键菜单：({screenX},{screenY}) 处没有窗口");
                return false;
            }

            IntPtr root = WindowInterop.GetAncestor(hit, WindowInterop.GA_ROOT);
            if (root == IntPtr.Zero) root = hit;

            // A popup can be a CHILD of the island's window; GA_ROOT is then the island's top-level
            // and the baseline diff never sees the popup at all (measured: menuWindows=0). Walking
            // the parent chain owners that case without trusting a class name.
            if (InsideAncestor(_host.Hwnd, hit)) return true;
            if (OwnedBy(_host.Hwnd, root)) return true;
            if (_menuWindows.Contains(root)) return true;
            if (string.Equals(WindowInterop.ClassOf(root), PopupSiteClass, StringComparison.Ordinal)) return true;

            uint pid;
            WindowInterop.GetWindowThreadProcessId(root, out pid);
            // Someone else's window: the menu must close (and the click must reach that app).
            if (pid != WindowInterop.GetCurrentProcessId()) return false;

            // Our own process, but not the menu: the taskbar overlay, the detail window, the settings
            // window, or the island. Logged with pid and class so a WinUI change shows up in the log
            // instead of turning into a guess about why the menu closed.
            Logger.Debug("右键菜单：命中本进程非菜单窗口 hwnd=0x" + root.ToInt64().ToString("X") +
                " pid=" + pid + " class=" + WindowInterop.ClassOf(root));
            return false;
        }

        /// <summary>Whether the window is the island itself or a descendant of it (popup child windows).</summary>
        private static bool InsideAncestor(IntPtr ancestor, IntPtr window)
        {
            IntPtr walk = window;
            for (int depth = 0; depth < 8 && walk != IntPtr.Zero; depth++)
            {
                if (walk == ancestor) return true;
                IntPtr parent = WindowInterop.GetAncestor(walk, WindowInterop.GA_PARENT);
                if (parent == walk) break;
                walk = parent;
            }
            return false;
        }

        /// <summary>The window and its owner chain (WinUI popup sites are ownerless; our windows are not).</summary>
        private static bool OwnedBy(IntPtr expected, IntPtr window)
        {
            IntPtr walk = window;
            for (int depth = 0; depth < 8 && walk != IntPtr.Zero; depth++)
            {
                if (walk == expected) return true;
                walk = WindowInterop.GetWindow(walk, WindowInterop.GW_OWNER);
            }
            return false;
        }

        /// <summary>Top-level windows of this process right now (popups included).</summary>
        private static HashSet<IntPtr> OurTopLevels()
        {
            var set = new HashSet<IntPtr>();
            uint pid = WindowInterop.GetCurrentProcessId();
            try
            {
                WindowInterop.EnumWindows((hwnd, _) =>
                {
                    uint owner;
                    WindowInterop.GetWindowThreadProcessId(hwnd, out owner);
                    if (owner == pid) set.Add(hwnd);
                    return true;
                }, IntPtr.Zero);
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("menu-enum", "右键菜单：枚举本进程窗口失败", ex);
            }
            return set;
        }

        /// <summary>Windows that appeared since this menu opened: its flyout popup and its submenus.</summary>
        private void RefreshMenuWindows()
        {
            HashSet<IntPtr> current = OurTopLevels();
            foreach (IntPtr hwnd in current)
            {
                if (_baselineWindows.Contains(hwnd)) continue;

                // A zero-sized window is not a surface anyone can click: MSCTFIME UI and the IME
                // candidate frames appear here too and must not count as "the menu".
                WindowInterop.RECT rect;
                if (!WindowInterop.GetWindowRect(hwnd, out rect)) continue;
                if (rect.right - rect.left <= 0 || rect.bottom - rect.top <= 0) continue;

                if (_menuWindows.Add(hwnd))
                {
                    string cls = WindowInterop.ClassOf(hwnd);
                    Logger.Debug("右键菜单：发现菜单窗口 hwnd=0x" + hwnd.ToInt64().ToString("X") +
                        " class=" + cls +
                        " rect=" + rect.left + "," + rect.top + "," + rect.right + "," + rect.bottom);

                    // Measured 2026-11-26: the flyout popup is a separate top-level window that is NOT
                    // in the topmost band, so it opened BEHIND the always-on-top detail window and
                    // WindowFromPoint answered with the detail window - a click into the visible menu
                    // then hit the detail window and counted as "outside". The island itself is
                    // already topmost; the popup has to be raised the same way.
                    if (string.Equals(cls, PopupSiteClass, StringComparison.Ordinal) &&
                        WindowInterop.SetWindowPos(hwnd, WindowInterop.HWND_TOPMOST, 0, 0, 0, 0,
                            WindowInterop.SWP_NOMOVE | WindowInterop.SWP_NOSIZE | WindowInterop.SWP_NOACTIVATE))
                    {
                        Logger.Debug("右键菜单：弹出窗口已提到最前层 hwnd=0x" + hwnd.ToInt64().ToString("X"));
                    }
                }
            }

            // Measured on this machine (2026-11-26): the flyout's popup IS a top-level window of this
            // process (GA_ROOT == the window WindowFromPoint returns) but EnumWindows did not list it
            // here, so the baseline diff found nothing. Logged once per open, with the count, so a
            // WinUI change shows up as evidence instead of a silent fallback to the class name.
            if (_open && _menuWindows.Count == 0 && !_noMenuWindowLogged)
            {
                _noMenuWindowLogged = true;
                Logger.Debug("右键菜单：本进程顶层窗口 " + current.Count +
                    " 个，未发现新的弹出窗口，命中判断改由所有者链/父子链/类名承担");
            }
        }

        /// <summary>
        /// A click into another application moves the foreground there, and this event is delivered
        /// at once rather than on the next poll tick - that is what closes the menu on a click that
        /// starts and ends between two samples. A WH_MOUSE_LL hook would also see clicks on our own
        /// windows, but a low-level hook in an elevated process is input the whole desktop waits on.
        /// </summary>
        private void InstallForegroundHook()
        {
            if (_foregroundHook != IntPtr.Zero) return;
            try
            {
                _foregroundHandler ??= OnForegroundChanged;
                _foregroundHook = WindowInterop.SetWinEventHook(
                    WindowInterop.EVENT_SYSTEM_FOREGROUND, WindowInterop.EVENT_SYSTEM_FOREGROUND,
                    IntPtr.Zero, _foregroundHandler, 0, 0, WindowInterop.WINEVENT_OUTOFCONTEXT);
                if (_foregroundHook == IntPtr.Zero)
                {
                    Logger.Warn("右键菜单：无法订阅前台变更事件，外部点击只能依赖输入轮询");
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("menu-winevent", "右键菜单：订阅前台变更事件失败", ex);
            }
        }

        private void RemoveForegroundHook()
        {
            if (_foregroundHook == IntPtr.Zero) return;
            try { WindowInterop.UnhookWinEvent(_foregroundHook); }
            catch (Exception ex) { Logger.WarnOnce("menu-winevent-unhook", "右键菜单：解除前台变更订阅失败", ex); }
            _foregroundHook = IntPtr.Zero;
        }

        private void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint thread, uint time)
        {
            if (!_open || hwnd == IntPtr.Zero || _uiDispatcher == null) return;

            uint pid;
            WindowInterop.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == WindowInterop.GetCurrentProcessId()) return;   // one of our own windows

            try
            {
                _uiDispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
                {
                    if (!_open) return;
                    Logger.Debug("右键菜单因前台切换到其它程序而关闭");
                    Hide();
                }));
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("menu-winevent-cb", "右键菜单：前台变更回调失败", ex);
            }
        }

        /// <summary>WinUI's own popup window class - every flyout and submenu gets one (not a contract).</summary>
        private const string PopupSiteClass = "Microsoft.UI.Content.PopupWindowSiteBridge";

        /// <summary>Whether a key or mouse button is held right now (global state, no hook needed).</summary>
        private static bool Down(int virtualKey) => (WindowInterop.GetAsyncKeyState(virtualKey) & 0x8000) != 0;

        // ---- helpers ---------------------------------------------------------------------------

        /// <summary>
        /// The row's icon glyph, by meaning. <see cref="Symbol"/>'s members ARE the Segoe Fluent
        /// Icons code points, so casting keeps the glyph bit-identical to what a SymbolIcon would
        /// draw (Floating→DockBottom, Topmost→Flag, EdgeHide→DockLeft, FullScreenHide→FullScreen,
        /// Compact→TwoBars, Language→Globe, FontSize→FontSize, History→Clock, Settings→Setting,
        /// Exit→Cancel). None yields null.
        /// </summary>
        internal static string GlyphOf(MenuGlyph glyph)
        {
            if (glyph == MenuGlyph.Media) return "\uE8D6";
            if (glyph == MenuGlyph.Lyrics) return "\uE8D2";
            if (glyph == MenuGlyph.AudioViz) return "\uE9E9";
            if (glyph == MenuGlyph.TaskbarClock) return "\uE823";
            if (glyph == MenuGlyph.Separator) return "\uE76F";
            if (glyph == MenuGlyph.IconLabels) return "\uE8A9";
            Symbol? symbol = SymbolOf(glyph);
            return symbol.HasValue ? char.ConvertFromUtf32((int)symbol.Value) : null;
        }

        private static Symbol? SymbolOf(MenuGlyph glyph) => glyph switch
        {
            MenuGlyph.Floating => Symbol.DockBottom,
            MenuGlyph.Topmost => Symbol.Flag,
            MenuGlyph.EdgeHide => Symbol.DockLeft,
            MenuGlyph.FullScreenHide => Symbol.FullScreen,
            MenuGlyph.Compact => Symbol.TwoBars,
            MenuGlyph.Language => Symbol.Globe,
            MenuGlyph.FontSize => Symbol.FontSize,
            MenuGlyph.History => Symbol.Clock,
            MenuGlyph.Update => Symbol.Download,
            MenuGlyph.Settings => Symbol.Setting,
            MenuGlyph.Exit => Symbol.Cancel,
            _ => (Symbol?)null,
        };

        /// <summary>
        /// Menu callbacks run UI work (open a window, switch language, shut down). A throw inside a
        /// menu click would surface as an unhandled XAML exception, so each one is logged instead.
        /// </summary>
        internal static void Run(string label, Action body)
        {
            try
            {
                body();
            }
            catch (Exception ex)
            {
                Logger.Error($"菜单项执行失败：{label}", ex);
            }
        }
    }
}