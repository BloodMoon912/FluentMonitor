using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Windows.UI.ViewManagement;

namespace FluentMonitor
{
    /// <summary>
    /// 主螢幕水平工作列三元件（系統監控／媒體播放器／同步歌詞）的單一空間佈局與智慧防碰撞引擎。
    /// <para>
    /// 統一處理：
    /// 1. 左翼（<see cref="TaskbarAnchorZone.LeftEdge"/>、<see cref="TaskbarAnchorZone.LeftOfStart"/>）與右翼（<see cref="TaskbarAnchorZone.LeftOfTray"/>）空間預算；
    /// 2. 即時探測 Win11 <c>Start</c> 按鈕、<c>TrayNotifyWnd</c> 與 Widgets 保留區邊界；
    /// 3. 同區多元件依序緊鄰排開並計算主監控列左右保留邊距（零重疊）；
    /// 4. 智慧防碰撞：開太多視窗壓縮空位時優先平滑收窄歌詞寬度（極端不足時暫隱歌詞），絕不壓蓋置中圖示。
    /// </para>
    /// </summary>
    internal static class TaskbarLayoutCoordinator
    {
        public const float ZoneGapDip = 4f;
        public const int MinMediaWidthDip = 160;
        public const int MaxMediaWidthDip = 340;
        public const int DefaultMediaWidthHoverDip = 210;
        public const int DefaultMediaWidthAlwaysDip = 272;
        public const int MinLyricsWidthDip = 120;
        public const int MaxLyricsWidthDip = 480;
        public const int DefaultLyricsWidthDip = 240;
        public const float LyricsPaddingHorizontalDip = 16f;
        public const float CollisionHysteresisDip = 24f;
        public const int CollisionDebounceMs = 300;
        public const float CollisionQuantizeStepDip = 8f;
        public const int MinOffsetDip = -200;
        public const int MaxOffsetDip = 200;

        // 防碰撞遲滯＋防抖狀態（保護跨執行緒呼叫）
        private static readonly object _collisionLock = new object();
        private static bool _colInitialized;
        private static float _colLastDesiredOuterDip;
        private static bool _colFaded;
        private static float _colOuterWidthDip;
        private static bool? _colPendingFaded;
        private static long _colPendingFadedTicks;
        private static float _colPendingWidthDip;
        private static long _colPendingWidthTicks;

        public const string PresetBalancedLeftMedia = "balanced-left-media";
        public const string PresetBalancedLeftMonitor = "balanced-left-monitor";
        public const string PresetAllLeft = "all-left";
        public const string PresetAllRight = "all-right";

        public static readonly string[] DefaultLayoutOrder = { "media", "lyrics", "monitor" };

        public sealed class LayoutConfig
        {
            public bool MonitorDocked { get; init; } = true;
            public TaskbarAnchorZone MonitorZone { get; init; } = TaskbarAnchorZone.LeftOfTray;
            public int MonitorOffsetDip { get; init; }
            public float MonitorActualWidthDip { get; init; } = 400f;
            public MediaTaskbarWindow.RECT? MonitorScreenRect { get; init; }

            public bool MediaEnabled { get; init; } = true;
            public TaskbarAnchorZone MediaZone { get; init; } = TaskbarAnchorZone.LeftEdge;
            public int MediaWidthDip { get; init; } = DefaultMediaWidthHoverDip;
            public int MediaOffsetDip { get; init; }

            public bool LyricsEnabled { get; init; } = true;
            public TaskbarAnchorZone LyricsZone { get; init; } = TaskbarAnchorZone.LeftEdge;
            public int LyricsWidthDip { get; init; } = DefaultLyricsWidthDip;
            public int LyricsOffsetDip { get; init; }

            public bool AntiCollision { get; init; } = true;
            public string[] Order { get; init; } = DefaultLayoutOrder;
        }

        public readonly struct SurfacePlacement
        {
            public bool Visible { get; init; }
            public bool HiddenByCollision { get; init; }
            public bool FadedByCollision { get; init; }
            public int LeftPx { get; init; }
            public int TopPx { get; init; }
            public int WidthPx { get; init; }
            public int HeightPx { get; init; }
            public float EffectiveWidthDip { get; init; }
        }

        public readonly struct LayoutSolution
        {
            public SurfacePlacement Media { get; init; }
            public SurfacePlacement Lyrics { get; init; }
            public uint Dpi { get; init; }
            public float TaskbarHeightDip { get; init; }
            public bool TaskbarHiddenOrFullscreen { get; init; }
        }

        public static string[] NormalizeOrder(IEnumerable<string> raw)
        {
            var list = new List<string>(3);
            if (raw != null)
            {
                foreach (var s in raw)
                {
                    string k = (s ?? "").Trim().ToLowerInvariant();
                    if ((k == "monitor" || k == "media" || k == "lyrics") && !list.Contains(k))
                        list.Add(k);
                }
            }
            foreach (var def in DefaultLayoutOrder)
                if (!list.Contains(def)) list.Add(def);
            return list.ToArray();
        }

        public static bool IsLeftWing(TaskbarAnchorZone zone) =>
            zone == TaskbarAnchorZone.LeftEdge || zone == TaskbarAnchorZone.LeftOfStart;

        public static TaskbarAnchorZone MonitorZoneFromFlags(bool onLeft, bool snapToStart, bool snapRightOfIcons = false) =>
            onLeft
                ? (snapToStart ? TaskbarAnchorZone.LeftOfStart : TaskbarAnchorZone.LeftEdge)
                : (snapRightOfIcons ? TaskbarAnchorZone.RightOfIcons : TaskbarAnchorZone.LeftOfTray);

        public static void FlagsFromMonitorZone(TaskbarAnchorZone zone, out bool onLeft, out bool snapToStart)
        {
            FlagsFromMonitorZone(zone, out onLeft, out snapToStart, out _);
        }

        public static void FlagsFromMonitorZone(TaskbarAnchorZone zone, out bool onLeft, out bool snapToStart, out bool snapRightOfIcons)
        {
            switch (zone)
            {
                case TaskbarAnchorZone.LeftEdge:
                    onLeft = true;
                    snapToStart = false;
                    snapRightOfIcons = false;
                    break;
                case TaskbarAnchorZone.LeftOfStart:
                    onLeft = true;
                    snapToStart = true;
                    snapRightOfIcons = false;
                    break;
                case TaskbarAnchorZone.RightOfIcons:
                    onLeft = false;
                    snapToStart = false;
                    snapRightOfIcons = true;
                    break;
                default:
                    onLeft = false;
                    snapToStart = false;
                    snapRightOfIcons = false;
                    break;
            }
        }

        /// <summary>偵測目前三元件停靠設定符合哪一組內建範本（不符合則回傳空字串）。</summary>
        public static string DetectActivePreset(
            TaskbarAnchorZone monitorZone,
            bool mediaEnabled,
            TaskbarAnchorZone mediaZone,
            TaskbarAnchorZone lyricsZone)
        {
            if (!mediaEnabled) return "";
            if (monitorZone == TaskbarAnchorZone.LeftOfTray && mediaZone == TaskbarAnchorZone.LeftEdge && lyricsZone == TaskbarAnchorZone.LeftEdge)
                return PresetBalancedLeftMedia;
            if (monitorZone == TaskbarAnchorZone.LeftEdge && mediaZone == TaskbarAnchorZone.LeftOfTray && lyricsZone == TaskbarAnchorZone.LeftOfTray)
                return PresetBalancedLeftMonitor;
            if (monitorZone == TaskbarAnchorZone.LeftEdge && mediaZone == TaskbarAnchorZone.LeftEdge && lyricsZone == TaskbarAnchorZone.LeftEdge)
                return PresetAllLeft;
            if (monitorZone == TaskbarAnchorZone.LeftOfTray && mediaZone == TaskbarAnchorZone.LeftOfTray && lyricsZone == TaskbarAnchorZone.LeftOfTray)
                return PresetAllRight;
            return "";
        }

        /// <summary>計算主螢幕 <see cref="TaskbarWindow"/> 應在左右預留多少 DIP（僅計同區相鄰元件）。</summary>
        public static void ComputeMonitorReserve(
            LayoutConfig cfg,
            bool taskbarCentered,
            out int reserveLeftDip,
            out int reserveRightDip,
            out int offsetDip)
        {
            reserveLeftDip = 0;
            reserveRightDip = 0;
            offsetDip = Math.Clamp(cfg.MonitorOffsetDip, MinOffsetDip, MaxOffsetDip);
            if (!cfg.MonitorDocked || !cfg.MediaEnabled) return;

            var monZone = EffectiveZone(cfg.MonitorZone, taskbarCentered);
            var mediaZone = EffectiveZone(cfg.MediaZone, taskbarCentered);
            var lyricsZone = EffectiveZone(cfg.LyricsZone, taskbarCentered);
            var order = NormalizeOrder(cfg.Order);

            var sameZone = new List<(string Key, float WidthDip)>(3);
            foreach (var key in order)
            {
                if (key == "monitor")
                    sameZone.Add(("monitor", 0f));
                else if (key == "media" && mediaZone == monZone)
                    sameZone.Add(("media", Math.Clamp(cfg.MediaWidthDip, MinMediaWidthDip, MaxMediaWidthDip)));
                else if (key == "lyrics" && cfg.LyricsEnabled && lyricsZone == monZone)
                    sameZone.Add(("lyrics", Math.Clamp(cfg.LyricsWidthDip, MinLyricsWidthDip, MaxLyricsWidthDip) + LyricsPaddingHorizontalDip));
            }

            int monIdx = sameZone.FindIndex(x => x.Key == "monitor");
            if (monIdx < 0) return;

            float leftW = 0f;
            int leftCnt = 0;
            float rightW = 0f;
            int rightCnt = 0;
            for (int i = 0; i < sameZone.Count; i++)
            {
                if (i < monIdx) { leftW += sameZone[i].WidthDip; leftCnt++; }
                else if (i > monIdx) { rightW += sameZone[i].WidthDip; rightCnt++; }
            }

            if (leftCnt > 0)
                reserveLeftDip = (int)Math.Ceiling(leftW + ZoneGapDip * leftCnt);
            if (rightCnt > 0)
                reserveRightDip = (int)Math.Ceiling(rightW + ZoneGapDip * rightCnt);
        }

        /// <summary>計算所有停靠於「開始按鈕右側（RightOfStart）」之已啟用元件的總保留寬度 DIP（供 XAML TAP 動態設定 StartButton.Margin.Right）。</summary>
        public static double ComputeRightOfStartSpacerDip(LayoutConfig cfg)
        {
            if (cfg == null) return 0.0;
            double total = 0.0;
            int count = 0;

            if (cfg.MonitorDocked && cfg.MonitorZone == TaskbarAnchorZone.RightOfStart)
            {
                double monW = cfg.MonitorActualWidthDip;
                if (cfg.MonitorScreenRect.HasValue)
                {
                    var mr = cfg.MonitorScreenRect.Value;
                    uint dpi = 96;
                    IntPtr tray = FindWindowW("Shell_TrayWnd", null);
                    if (tray != IntPtr.Zero) { uint d = GetDpiForWindow(tray); if (d > 0) dpi = d; }
                    double measured = (mr.Right - mr.Left) * 96.0 / dpi;
                    if (measured > 10.0) monW = measured;
                }
                if (monW > 1.0) { total += monW; count++; }
            }
            if (cfg.MediaEnabled && cfg.MediaZone == TaskbarAnchorZone.RightOfStart)
            {
                total += Math.Clamp(cfg.MediaWidthDip, MinMediaWidthDip, MaxMediaWidthDip);
                count++;
            }
            if (cfg.MediaEnabled && cfg.LyricsEnabled && cfg.LyricsZone == TaskbarAnchorZone.RightOfStart)
            {
                total += Math.Clamp(cfg.LyricsWidthDip, MinLyricsWidthDip, MaxLyricsWidthDip) + LyricsPaddingHorizontalDip;
                count++;
            }

            if (count == 0) return 0.0;
            // 元件總寬 + 元件間距 + 左右呼吸留白（左 4 DIP + 右 4 DIP）
            return total + (count - 1) * ZoneGapDip + 8.0;
        }

        /// <summary>即時探測主螢幕工作列幾何並解出媒體與歌詞兩個獨立視窗的精確螢幕相對座標。</summary>
        public static LayoutSolution Compute(IntPtr trayWnd, LayoutConfig cfg)
        {
            if (trayWnd == IntPtr.Zero || cfg == null || !GetWindowRect(trayWnd, out MediaTaskbarWindow.RECT trayRc))
                return default;

            int trayW = trayRc.Right - trayRc.Left;
            int trayH = trayRc.Bottom - trayRc.Top;
            if (trayW <= 0 || trayH <= 0 || trayW < trayH)
                return default; // 垂直工作列由呼叫端縮至 1x1

            uint dpi = GetDpiForWindow(trayWnd);
            if (dpi == 0) dpi = 96;
            float scale = dpi / 96f;
            float trayWDip = trayW / scale;

            ComputeHorizontalBand(trayWnd, trayRc, out int bandH, out int bandY);
            float taskbarHDip = bandH / scale;
            bool hiddenOrFs = IsTaskbarHiddenOrFullscreen(trayWnd, trayRc);
            int targetHPx = Math.Max(24, bandH);
            int topPx = bandY;

            bool centered = IsTaskbarCenterAligned();
            bool widgetsShown = IsWidgetsButtonShown();
            float widgetsReserveDip = widgetsShown ? ProbeWidgetsReserveDip(trayWnd, trayRc.Left, scale) : 0f;

            // 探測 Start、TaskList（ReBarWindow32）與 TrayNotifyWnd 實時座標
            bool hasStart = TryFindStartRectRel(trayWnd, trayRc.Left, out int startLeftPx, out int startRightPx);
            bool hasTray = TryFindTrayNotifyLeftRel(trayWnd, trayRc.Left, out int trayLeftPx);
            bool hasTaskList = TryFindTaskListRectRel(trayWnd, trayRc.Left, out int taskListLeftPx, out int taskListRightPx);

            float trayLeftDip = hasTray
                ? Math.Max(4f, trayLeftPx / scale - 6f)
                : trayWDip - 120f;

            float leftWingStartDip;
            float leftWingEndDip;
            float rightOfStartDip;
            float rightOfStartEndDip;
            float rightWingStartDip;

            if (centered)
            {
                leftWingStartDip = 4f + widgetsReserveDip;
                leftWingEndDip = hasStart
                    ? Math.Max(leftWingStartDip, startLeftPx / scale - 6f)
                    : trayWDip * 0.42f;

                rightOfStartDip = hasStart
                    ? Math.Min(trayLeftDip, startRightPx / scale + 4f)
                    : Math.Min(trayLeftDip, leftWingEndDip + 48f);
                rightOfStartEndDip = trayLeftDip;

                // 優先使用實測 ReBarWindow32 右緣（消除對稱估算 ~87px 偏右空隙）；無實測才回退對稱計算
                if (hasTaskList && taskListRightPx > startRightPx && taskListRightPx < trayLeftPx)
                {
                    rightWingStartDip = taskListRightPx / scale + 6f;
                }
                else
                {
                    rightWingStartDip = hasStart
                        ? Math.Max(trayWDip * 0.5f, trayWDip - (startLeftPx / scale)) + 8f
                        : trayWDip * 0.58f;
                }
                rightWingStartDip = Math.Min(rightWingStartDip, trayLeftDip);
            }
            else
            {
                // TaskbarAl=0（靠左對齊）：停用 LeftOfStart 與 RightOfIcons；LeftEdge 改為「最後一個工作列按鈕右緣 + 8 DIP」
                float afterTasksDip = hasTaskList
                    ? Math.Max(4f, taskListRightPx / scale + 8f)
                    : Math.Min(trayLeftDip, Math.Max(220f, trayWDip * 0.45f));
                leftWingStartDip = Math.Min(afterTasksDip, trayLeftDip);
                leftWingEndDip = trayLeftDip;
                rightOfStartDip = hasStart
                    ? Math.Min(trayLeftDip, startRightPx / scale + 4f)
                    : Math.Min(trayLeftDip, 56f);
                rightOfStartEndDip = trayLeftDip;
                rightWingStartDip = leftWingStartDip;
            }

            float leftWingAvailDip = Math.Max(0f, leftWingEndDip - leftWingStartDip);
            float rightOfStartAvailDip = Math.Max(0f, rightOfStartEndDip - rightOfStartDip);
            float rightWingAvailDip = Math.Max(0f, trayLeftDip - rightWingStartDip);

            // 決定各元件有效區域
            var monZone = EffectiveZone(cfg.MonitorZone, centered);
            var mediaZone = EffectiveZone(cfg.MediaZone, centered);
            var lyricsZone = EffectiveZone(cfg.LyricsZone, centered);

            float monWDip = 0f;
            float monLeftDip = 0f;
            float monRightDip = 0f;
            bool hasMonRect = cfg.MonitorDocked && cfg.MonitorScreenRect.HasValue;
            if (hasMonRect)
            {
                var mr = cfg.MonitorScreenRect.Value;
                monLeftDip = (mr.Left - trayRc.Left) / scale;
                monRightDip = (mr.Right - trayRc.Left) / scale;
                monWDip = Math.Max(1f, monRightDip - monLeftDip);
            }
            else if (cfg.MonitorDocked)
            {
                monWDip = Math.Max(0f, cfg.MonitorActualWidthDip);
            }

            bool mediaActive = cfg.MediaEnabled;
            bool lyricsActive = cfg.MediaEnabled && cfg.LyricsEnabled;
            float mediaWDip = mediaActive ? Math.Clamp(cfg.MediaWidthDip, MinMediaWidthDip, MaxMediaWidthDip) : 0f;
            float lyricsDesiredOuterDip = lyricsActive ? (Math.Clamp(cfg.LyricsWidthDip, MinLyricsWidthDip, MaxLyricsWidthDip) + LyricsPaddingHorizontalDip) : 0f;

            // ==================== 智慧防碰撞：24 DIP 遲滯 ＋ 300 ms 防抖 ＋ 8 DIP 量化 ＋ 保留槽位淡出 ====================
            float effectiveLyricsOuterDip = lyricsDesiredOuterDip;
            bool lyricsFadedByCollision = false;
            if (lyricsActive && cfg.AntiCollision)
            {
                int ZoneBucket(TaskbarAnchorZone z) =>
                    IsLeftWing(z) ? 0 : z == TaskbarAnchorZone.RightOfStart ? 1 : 2;
                int lyricsBucket = ZoneBucket(lyricsZone);
                float wingAvail = lyricsBucket == 0 ? leftWingAvailDip
                    : lyricsBucket == 1 ? rightOfStartAvailDip
                    : rightWingAvailDip;

                float otherW = 0f;
                int otherCount = 0;
                if (cfg.MonitorDocked && ZoneBucket(monZone) == lyricsBucket)
                {
                    otherW += monWDip;
                    otherCount++;
                }
                if (mediaActive && ZoneBucket(mediaZone) == lyricsBucket)
                {
                    otherW += mediaWDip;
                    otherCount++;
                }

                float gapAllowance = otherCount * ZoneGapDip + 4f;
                float availForLyrics = wingAvail - otherW - gapAllowance;
                float minLyricsOuter = MinLyricsWidthDip + LyricsPaddingHorizontalDip;

                ApplyCollisionHysteresis(
                    availForLyrics,
                    minLyricsOuter,
                    lyricsDesiredOuterDip,
                    out effectiveLyricsOuterDip,
                    out lyricsFadedByCollision);
            }
            else if (lyricsActive)
            {
                lock (_collisionLock)
                {
                    _colInitialized = true;
                    _colLastDesiredOuterDip = lyricsDesiredOuterDip;
                    _colFaded = false;
                    _colOuterWidthDip = lyricsDesiredOuterDip;
                    _colPendingFaded = null;
                    _colPendingWidthTicks = 0;
                }
            }

            // ==================== 各區依序算出左座標（DIP） ====================
            var order = NormalizeOrder(cfg.Order);
            var posByKey = new Dictionary<string, (float LeftDip, float WidthDip)>(3);

            // 每個區獨立計算（即使歌詞因碰撞淡出仍保留槽位寬度，遵守零跳動紅線）
            LayoutZoneGroup(
                TaskbarAnchorZone.LeftEdge, order, cfg.MonitorDocked, monZone, monWDip, hasMonRect, monLeftDip, monRightDip,
                mediaActive, mediaZone, mediaWDip,
                lyricsActive, lyricsZone, effectiveLyricsOuterDip,
                anchorStartDip: leftWingStartDip, anchorEndDip: leftWingEndDip, alignRight: false, posByKey);

            // LeftOfStart 右貼齊 leftWingEndDip，且不壓過 LeftEdge 已排出的最右緣
            float leftEdgeMaxRight = leftWingStartDip;
            foreach (var kv in posByKey)
                leftEdgeMaxRight = Math.Max(leftEdgeMaxRight, kv.Value.LeftDip + kv.Value.WidthDip + ZoneGapDip);

            LayoutZoneGroup(
                TaskbarAnchorZone.LeftOfStart, order, cfg.MonitorDocked, monZone, monWDip, hasMonRect, monLeftDip, monRightDip,
                mediaActive, mediaZone, mediaWDip,
                lyricsActive, lyricsZone, effectiveLyricsOuterDip,
                anchorStartDip: leftEdgeMaxRight, anchorEndDip: leftWingEndDip, alignRight: true, posByKey);

            // RightOfStart 左貼齊 Start 按鈕右緣（由 FluentMonitor.TaskbarTap.dll 原生推開 App 圖示）
            LayoutZoneGroup(
                TaskbarAnchorZone.RightOfStart, order, cfg.MonitorDocked, monZone, monWDip, hasMonRect, monLeftDip, monRightDip,
                mediaActive, mediaZone, mediaWDip,
                lyricsActive, lyricsZone, effectiveLyricsOuterDip,
                anchorStartDip: rightOfStartDip, anchorEndDip: rightOfStartEndDip, alignRight: false, posByKey);

            // RightOfIcons 左貼齊 rightWingStartDip（緊貼中央圖示群組右側，與 LeftOfStart 左右對稱）
            LayoutZoneGroup(
                TaskbarAnchorZone.RightOfIcons, order, cfg.MonitorDocked, monZone, monWDip, hasMonRect, monLeftDip, monRightDip,
                mediaActive, mediaZone, mediaWDip,
                lyricsActive, lyricsZone, effectiveLyricsOuterDip,
                anchorStartDip: rightWingStartDip, anchorEndDip: trayLeftDip, alignRight: false, posByKey);

            // LeftOfTray 右貼齊 trayLeftDip，且不壓過 RightOfStart / RightOfIcons 已排出的最右緣
            float rightIconsMaxRight = rightWingStartDip;
            foreach (var kv in posByKey)
            {
                var kZone = kv.Key == "monitor" ? monZone : kv.Key == "media" ? mediaZone : lyricsZone;
                if (kZone == TaskbarAnchorZone.RightOfIcons || kZone == TaskbarAnchorZone.RightOfStart)
                    rightIconsMaxRight = Math.Max(rightIconsMaxRight, kv.Value.LeftDip + kv.Value.WidthDip + ZoneGapDip);
            }

            LayoutZoneGroup(
                TaskbarAnchorZone.LeftOfTray, order, cfg.MonitorDocked, monZone, monWDip, hasMonRect, monLeftDip, monRightDip,
                mediaActive, mediaZone, mediaWDip,
                lyricsActive, lyricsZone, effectiveLyricsOuterDip,
                anchorStartDip: rightIconsMaxRight, anchorEndDip: trayLeftDip, alignRight: true, posByKey);

            SurfacePlacement mediaPlace = default;
            if (mediaActive && posByKey.TryGetValue("media", out var mp))
            {
                float finalLeftDip = mp.LeftDip + Math.Clamp(cfg.MediaOffsetDip, MinOffsetDip, MaxOffsetDip);
                int wPx = Math.Max(1, (int)Math.Ceiling(mp.WidthDip * scale));
                int lPx = Math.Clamp((int)Math.Round(finalLeftDip * scale), 4, Math.Max(4, trayW - wPx - 4));
                mediaPlace = new SurfacePlacement
                {
                    Visible = true,
                    LeftPx = lPx,
                    TopPx = topPx,
                    WidthPx = wPx,
                    HeightPx = targetHPx,
                    EffectiveWidthDip = mp.WidthDip,
                };
            }

            SurfacePlacement lyricsPlace = default;
            if (lyricsActive && posByKey.TryGetValue("lyrics", out var lp))
            {
                float finalLeftDip = lp.LeftDip + Math.Clamp(cfg.LyricsOffsetDip, MinOffsetDip, MaxOffsetDip);
                int wPx = Math.Max(1, (int)Math.Ceiling(lp.WidthDip * scale));
                int lPx = Math.Clamp((int)Math.Round(finalLeftDip * scale), 4, Math.Max(4, trayW - wPx - 4));
                lyricsPlace = new SurfacePlacement
                {
                    Visible = true,
                    HiddenByCollision = lyricsFadedByCollision,
                    FadedByCollision = lyricsFadedByCollision,
                    LeftPx = lPx,
                    TopPx = topPx,
                    WidthPx = wPx,
                    HeightPx = targetHPx,
                    EffectiveWidthDip = lp.WidthDip,
                };
            }

            return new LayoutSolution
            {
                Media = mediaPlace,
                Lyrics = lyricsPlace,
                Dpi = dpi,
                TaskbarHeightDip = taskbarHDip,
                TaskbarHiddenOrFullscreen = hiddenOrFs,
            };
        }

        private static void ApplyCollisionHysteresis(
            float availForLyrics,
            float minLyricsOuter,
            float desiredOuter,
            out float effectiveOuter,
            out bool faded)
        {
            long now = Stopwatch.GetTimestamp();
            long debounceTicks = (long)(CollisionDebounceMs * Stopwatch.Frequency / 1000.0);

            lock (_collisionLock)
            {
                bool desiredChanged = !_colInitialized || Math.Abs(_colLastDesiredOuterDip - desiredOuter) > 0.5f;
                if (desiredChanged)
                {
                    _colInitialized = true;
                    _colLastDesiredOuterDip = desiredOuter;
                    _colFaded = availForLyrics < minLyricsOuter;
                    float initW = _colFaded ? minLyricsOuter : QuantizeWidth(availForLyrics, minLyricsOuter, desiredOuter);
                    _colOuterWidthDip = initW;
                    _colPendingFaded = null;
                    _colPendingWidthTicks = 0;
                    effectiveOuter = _colOuterWidthDip;
                    faded = _colFaded;
                    return;
                }

                // 1. 淡出狀態（24 DIP 遲滯 ＋ 300ms 防抖）
                bool wantFaded = _colFaded
                    ? (availForLyrics < minLyricsOuter + CollisionHysteresisDip)
                    : (availForLyrics < minLyricsOuter);

                if (wantFaded != _colFaded)
                {
                    if (_colPendingFaded != wantFaded)
                    {
                        _colPendingFaded = wantFaded;
                        _colPendingFadedTicks = now;
                    }
                    else if (now - _colPendingFadedTicks >= debounceTicks)
                    {
                        _colFaded = wantFaded;
                        _colPendingFaded = null;
                    }
                }
                else
                {
                    _colPendingFaded = null;
                }

                // 2. 有效寬度（8 DIP 量化 ＋ 24 DIP 恢復遲滯 ＋ 300ms 防抖）
                float targetW;
                if (_colFaded)
                {
                    // 淡出時保持目前槽位寬度（至少 minLyricsOuter），避免擠動相鄰區塊
                    targetW = Math.Max(minLyricsOuter, _colOuterWidthDip);
                }
                else
                {
                    float candidate = QuantizeWidth(availForLyrics, minLyricsOuter, desiredOuter);
                    if (candidate < _colOuterWidthDip)
                    {
                        targetW = candidate;
                    }
                    else if (candidate > _colOuterWidthDip)
                    {
                        // 必須多出至少 24 DIP 才允許恢復變寬（避免臨界反覆抖動）
                        targetW = availForLyrics >= _colOuterWidthDip + CollisionHysteresisDip
                            ? candidate
                            : _colOuterWidthDip;
                    }
                    else
                    {
                        targetW = _colOuterWidthDip;
                    }
                }

                if (Math.Abs(targetW - _colOuterWidthDip) >= 0.5f)
                {
                    if (_colPendingWidthTicks == 0 || Math.Abs(_colPendingWidthDip - targetW) >= 0.5f)
                    {
                        _colPendingWidthDip = targetW;
                        _colPendingWidthTicks = now;
                    }
                    else if (now - _colPendingWidthTicks >= debounceTicks)
                    {
                        _colOuterWidthDip = targetW;
                        _colPendingWidthTicks = 0;
                    }
                }
                else
                {
                    _colPendingWidthTicks = 0;
                }

                effectiveOuter = Math.Clamp(_colOuterWidthDip, minLyricsOuter, desiredOuter);
                faded = _colFaded;
            }
        }

        private static float QuantizeWidth(float avail, float minOuter, float maxOuter)
        {
            if (avail >= maxOuter) return maxOuter;
            float clamped = Math.Clamp(avail, minOuter, maxOuter);
            float steps = (float)Math.Floor((clamped - minOuter) / CollisionQuantizeStepDip);
            return Math.Clamp(minOuter + Math.Max(0f, steps) * CollisionQuantizeStepDip, minOuter, maxOuter);
        }

        private static void LayoutZoneGroup(
            TaskbarAnchorZone zone,
            string[] order,
            bool monitorDocked,
            TaskbarAnchorZone monZone,
            float monWDip,
            bool hasMonRect,
            float monLeftDip,
            float monRightDip,
            bool mediaActive,
            TaskbarAnchorZone mediaZone,
            float mediaWDip,
            bool lyricsActive,
            TaskbarAnchorZone lyricsZone,
            float lyricsOuterWDip,
            float anchorStartDip,
            float anchorEndDip,
            bool alignRight,
            Dictionary<string, (float LeftDip, float WidthDip)> output)
        {
            var items = new List<(string Key, float WidthDip)>(3);
            foreach (string key in order)
            {
                if (key == "monitor" && monitorDocked && monZone == zone)
                    items.Add(("monitor", monWDip));
                else if (key == "media" && mediaActive && mediaZone == zone)
                    items.Add(("media", mediaWDip));
                else if (key == "lyrics" && lyricsActive && lyricsZone == zone && lyricsOuterWDip > 1f)
                    items.Add(("lyrics", lyricsOuterWDip));
            }
            if (items.Count == 0) return;

            int monIdx = items.FindIndex(x => x.Key == "monitor");
            if (monIdx >= 0 && hasMonRect)
            {
                // 同區有實機監控列：直接以監控列真實左右緣為基準向兩側緊貼排開（像素級零漂移）
                output["monitor"] = (monLeftDip, monWDip);
                float curLeft = monLeftDip;
                for (int i = monIdx - 1; i >= 0; i--)
                {
                    curLeft -= items[i].WidthDip + ZoneGapDip;
                    output[items[i].Key] = (curLeft, items[i].WidthDip);
                }
                float curRight = monRightDip;
                for (int i = monIdx + 1; i < items.Count; i++)
                {
                    curRight += ZoneGapDip;
                    output[items[i].Key] = (curRight, items[i].WidthDip);
                    curRight += items[i].WidthDip;
                }
                return;
            }

            float totalW = 0f;
            for (int i = 0; i < items.Count; i++)
            {
                totalW += items[i].WidthDip;
                if (i > 0) totalW += ZoneGapDip;
            }

            float cur = alignRight
                ? Math.Max(anchorStartDip, anchorEndDip - totalW)
                : anchorStartDip;
            foreach (var item in items)
            {
                output[item.Key] = (cur, item.WidthDip);
                cur += item.WidthDip + ZoneGapDip;
            }
        }

        public static TaskbarAnchorZone EffectiveZone(TaskbarAnchorZone zone, bool taskbarCentered)
        {
            if (!taskbarCentered && (zone == TaskbarAnchorZone.LeftOfStart || zone == TaskbarAnchorZone.RightOfIcons))
                return TaskbarAnchorZone.LeftOfTray;
            return zone;
        }

        /// <summary>
        /// 讀取工作列底色是否為淺色（嚴格依照系統工作列本身，絕不跟隨 AppSettings.Theme）：
        /// <c>ColorPrevalence=1</c> 時以系統 Accent 相對亮度 <c>L &gt; 0.5</c> 決定；否則讀 <c>SystemUsesLightTheme</c>。
        /// </summary>
        public static bool IsTaskbarLightSurface()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                int prevalence = key?.GetValue("ColorPrevalence") is int cp ? cp : 0;
                if (prevalence != 0)
                {
                    var ui = new UISettings();
                    var col = ui.GetColorValue(UIColorType.Accent);
                    double luma = ComputeRelativeLuminance(col.R, col.G, col.B);
                    return luma > 0.5;
                }
                return key?.GetValue("SystemUsesLightTheme") is int v && v != 0;
            }
            catch
            {
                return false;
            }
        }

        private static double ComputeRelativeLuminance(byte r, byte g, byte b)
        {
            static double Lin(byte c)
            {
                double s = c / 255.0;
                return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Lin(r) + 0.7152 * Lin(g) + 0.0722 * Lin(b);
        }

        /// <summary>偵測工作列是否因自動隱藏滑出螢幕，或系統正處於全螢幕獨佔／忙碌狀態。</summary>
        public static bool IsTaskbarHiddenOrFullscreen(IntPtr trayWnd)
        {
            if (trayWnd == IntPtr.Zero || !GetWindowRect(trayWnd, out MediaTaskbarWindow.RECT rc))
                return true;
            return IsTaskbarHiddenOrFullscreen(trayWnd, rc);
        }

        private static bool IsTaskbarHiddenOrFullscreen(IntPtr trayWnd, MediaTaskbarWindow.RECT trayRc)
        {
            IntPtr mon = WindowInterop.MonitorFromWindow(trayWnd, WindowInterop.MONITOR_DEFAULTTONEAREST);
            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            if (mon != IntPtr.Zero && WindowInterop.GetMonitorInfoW(mon, ref mi))
            {
                int interTop = Math.Max(trayRc.Top, mi.rcMonitor.top);
                int interBottom = Math.Min(trayRc.Bottom, mi.rcMonitor.bottom);
                if (interBottom - interTop < 2)
                    return true;
            }

            try
            {
                if (SHQueryUserNotificationState(out int state) == 0)
                {
                    // QUNS_BUSY = 2, QUNS_RUNNING_D3D_FULL_SCREEN = 3
                    if (state == 2 || state == 3)
                        return true;
                }
            }
            catch { }

            return false;
        }

        private static float ProbeWidgetsReserveDip(IntPtr trayWnd, int trayScreenLeft, float scale)
        {
            IntPtr w = FindWindowEx(trayWnd, IntPtr.Zero, "DynamicContent2", null);
            if (w != IntPtr.Zero && GetWindowRect(w, out MediaTaskbarWindow.RECT rc) && rc.Right > rc.Left)
            {
                float rightDip = (rc.Right - trayScreenLeft) / scale;
                if (rightDip > 24f && rightDip < 320f)
                    return rightDip + 6f;
            }
            return 160f;
        }

        private static bool TryFindTaskListRectRel(IntPtr trayWnd, int trayScreenLeft, out int leftRelPx, out int rightRelPx)
        {
            leftRelPx = 0;
            rightRelPx = 0;
            IntPtr rebar = FindWindowEx(trayWnd, IntPtr.Zero, "ReBarWindow32", null);
            if (rebar == IntPtr.Zero) return false;
            IntPtr taskSw = FindWindowEx(rebar, IntPtr.Zero, "MSTaskSwWClass", null);
            IntPtr taskList = taskSw != IntPtr.Zero
                ? FindWindowEx(taskSw, IntPtr.Zero, "MSTaskListWClass", null)
                : IntPtr.Zero;
            IntPtr target = taskList != IntPtr.Zero ? taskList : rebar;
            if (GetWindowRect(target, out MediaTaskbarWindow.RECT rc) && rc.Right > rc.Left)
            {
                leftRelPx = rc.Left - trayScreenLeft;
                rightRelPx = rc.Right - trayScreenLeft;
                return rightRelPx > 0;
            }
            return false;
        }

        public static bool IsTaskbarCenterAligned()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
                if (key?.GetValue("TaskbarAl") is int v) return v != 0;
            }
            catch { }
            return true;
        }

        public static bool IsWidgetsButtonShown()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
                if (key?.GetValue("TaskbarDa") is int v) return v != 0;
            }
            catch { }
            return false;
        }

        private static bool TryFindStartRectRel(IntPtr trayWnd, int trayScreenLeft, out int leftRelPx, out int rightRelPx)
        {
            leftRelPx = 0;
            rightRelPx = 0;
            IntPtr start = FindWindowEx(trayWnd, IntPtr.Zero, "Start", null);
            if (start != IntPtr.Zero && GetWindowRect(start, out MediaTaskbarWindow.RECT rc) && rc.Right > rc.Left)
            {
                leftRelPx = rc.Left - trayScreenLeft;
                int startW = rc.Right - rc.Left;
                int startH = Math.Max(32, rc.Bottom - rc.Top);
                // 若 StartButton.Margin.Right 被計入 Start HWND 的右緣，以實際按鈕寬度（≈高度）推算按鈕本體右緣
                int effectiveRight = startW > startH + 12 ? (rc.Left + startH) : rc.Right;
                rightRelPx = effectiveRight - trayScreenLeft;
                return rightRelPx > 0;
            }
            return false;
        }

        private static bool TryFindTrayNotifyLeftRel(IntPtr trayWnd, int trayScreenLeft, out int leftRelPx)
        {
            leftRelPx = 0;
            IntPtr notify = FindWindowEx(trayWnd, IntPtr.Zero, "TrayNotifyWnd", null);
            if (notify != IntPtr.Zero && GetWindowRect(notify, out MediaTaskbarWindow.RECT rc) && rc.Right > rc.Left)
            {
                leftRelPx = rc.Left - trayScreenLeft;
                return leftRelPx > 0;
            }
            return false;
        }

        private static void ComputeHorizontalBand(IntPtr taskbar, MediaTaskbarWindow.RECT taskbarRect, out int height, out int yOffset)
        {
            height = taskbarRect.Bottom - taskbarRect.Top;
            yOffset = 0;
            IntPtr mon = WindowInterop.MonitorFromWindow(taskbar, WindowInterop.MONITOR_DEFAULTTONEAREST);
            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            if (mon == IntPtr.Zero || !WindowInterop.GetMonitorInfoW(mon, ref mi)) return;
            int bandTop = Math.Max(mi.rcWork.bottom, taskbarRect.Top);
            int bandBottom = Math.Min(mi.rcMonitor.bottom, taskbarRect.Bottom);
            int vis = bandBottom - bandTop;
            if (vis > 0 && vis < height)
            {
                height = vis;
                yOffset = bandTop - taskbarRect.Top;
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out MediaTaskbarWindow.RECT rect);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int pquns);
    }
}
