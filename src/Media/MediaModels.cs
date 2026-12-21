using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace FluentMonitor
{
    /// <summary>工作列三元件（系統監控／媒體／歌詞）各自獨立的停靠區域（settings.yaml <c>monitorZone</c> / <c>mediaZone</c> / <c>lyricsZone</c>）。</summary>
    public enum TaskbarAnchorZone
    {
        /// <summary>工作列最左側（自動避開 Widgets 小工具按鈕）。</summary>
        LeftEdge,
        /// <summary>Win11 置中「開始」按鈕左側（左對齊工作列自動優雅回退至系統匣左側）。</summary>
        LeftOfStart,
        /// <summary>「開始」按鈕右側（實測 Start 按鈕右緣，置中與左對齊工作列皆可使用）。</summary>
        RightOfStart,
        /// <summary>Win11 置中工作列圖示群組右側，與開始按鈕左側對稱（左對齊工作列自動優雅回退至系統匣左側）。</summary>
        RightOfIcons,
        /// <summary>右側系統托盤／時鐘左側。</summary>
        LeftOfTray,
    }

    /// <summary>工作列媒體區播放按鈕顯示模式（settings.yaml <c>mediaControlsMode</c>）。</summary>
    public enum MediaControlsDisplayMode
    {
        /// <summary>平時極簡僅顯示封面＋歌名／歌手，滑鼠移入平滑浮現播放控制鈕（零寬度跳動）。</summary>
        OnHover,
        /// <summary>常駐顯示上一首／播放暫停／下一首控制鈕。</summary>
        Always,
    }

    /// <summary>工作列獨立媒體覆蓋視窗所負責的單一表面角色。</summary>
    public enum MediaBarSurfaceRole
    {
        Media,
        Lyrics,
    }

    /// <summary>舊版媒體條擺放設定（僅供 settings.yaml 向下相容遷移）。</summary>
    public enum MediaPlacementMode
    {
        Integrated,
        SeparateOpposite,
        Hidden,
    }

    /// <summary>歌詞超寬時的水平捲動模式（settings.yaml <c>mediaLyricsScrollMode</c>）。</summary>
    public enum LyricsScrollMode
    {
        /// <summary>無縫循環捲動（首尾銜接）。</summary>
        Loop,
        /// <summary>來回捲動。</summary>
        Bounce,
    }

    public enum MediaSourceKind
    {
        None,
        Smtc,
        MusicBee,
    }

    public enum LyricsStatus
    {
        None,
        Loading,
        Synced,
        Plain,
        Instrumental,
        NotFound,
    }

    /// <summary>歌詞實際取得來源，供浮窗歌詞工具列顯示與除錯。</summary>
    public enum LyricsOrigin
    {
        None,
        SidecarLrc,
        EmbeddedTag,
        MusicBee,
        DiskCache,
        Lrclib,
    }

    /// <summary>點擊工作列媒體／歌詞區時開啟浮窗的情境模式。</summary>
    public enum MediaFlyoutOpenMode
    {
        /// <summary>點擊媒體區：預設緊湊 Mini Player（或關閉）。</summary>
        Compact,
        /// <summary>點擊歌詞區：直接展開同步歌詞抽屜。</summary>
        LyricsDrawer,
    }

    public sealed class MediaSessionInfo
    {
        public string Id { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public MediaSourceKind Kind { get; init; } = MediaSourceKind.None;
        public bool IsPlaying { get; init; }
        public string Title { get; init; } = "";
    }

    public sealed class MediaQueueItem
    {
        public int Index { get; init; }
        public string Title { get; init; } = "";
        public string Artist { get; init; } = "";
        public string Album { get; init; } = "";
        public int DurationMs { get; init; }
        public string FilePath { get; init; } = "";
    }

    public sealed class LyricLine
    {
        public int Ms { get; init; }
        public string Text { get; init; } = "";
        /// <summary>同時間戳（≤100ms）配對出的雙語翻譯副行；無翻譯時為空字串。</summary>
        public string Translation { get; init; } = "";
    }

    public sealed class LyricsState
    {
        public static readonly LyricsState Empty = new LyricsState();

        public string Key { get; init; } = "";
        public LyricsStatus Status { get; init; } = LyricsStatus.None;
        public LyricsOrigin Origin { get; init; } = LyricsOrigin.None;
        public IReadOnlyList<LyricLine> Lines { get; init; } = Array.Empty<LyricLine>();
        public string Plain { get; init; } = "";
        public bool IsLocal { get; init; }
    }

    public readonly struct ActiveLyricView
    {
        public LyricsStatus Status { get; init; }
        public int Index { get; init; }
        public string Text { get; init; }
        public string Translation { get; init; }
        public int RemainingMs { get; init; }
        public int LineDurationMs { get; init; }
        public bool IsFadedOut { get; init; }
    }

    public sealed class MediaSnapshot
    {
        public static readonly MediaSnapshot Empty = new MediaSnapshot();

        public bool HasMedia { get; init; }
        public bool IsPlaying { get; init; }
        public MediaSourceKind SourceKind { get; init; } = MediaSourceKind.None;
        public string SessionId { get; init; } = "";
        public string SourceApp { get; init; } = "";
        public string SourceDisplayName { get; init; } = "";
        public string Title { get; init; } = "";
        public string Artist { get; init; } = "";
        public string Album { get; init; } = "";
        /// <summary>MusicBee 外掛回傳的精準本機檔案路徑；SMTC 來源時為空字串。</summary>
        public string FilePath { get; init; } = "";
        /// <summary>MusicBee 外掛透過 <c>NowPlaying_GetLyrics</c> 直接回傳的歌詞內容（可為空）。</summary>
        public string EmbeddedLyrics { get; init; } = "";
        public long PositionMs { get; init; }
        public long DurationMs { get; init; }
        public long PositionTimestampTicks { get; init; }
        public DateTime PositionTimestampUtc { get; init; } = DateTime.UtcNow;
        public byte[] CoverArtBytes { get; init; }
        public string CoverArtKey { get; init; } = "";
        /// <summary>MusicBee 回傳的原始高清封面檔案路徑（若有）。</summary>
        public string ArtworkPath { get; init; } = "";
        public bool MusicBeeConnected { get; init; }
        public IReadOnlyList<MediaQueueItem> Queue { get; init; } = Array.Empty<MediaQueueItem>();
        public int QueueIndex { get; init; } = -1;
        public int QueueTotal { get; init; }
        public long QueueVersion { get; init; }
        public IReadOnlyList<MediaSessionInfo> AvailableSessions { get; init; } = Array.Empty<MediaSessionInfo>();
        public bool IsSessionPinned { get; init; }

        public string TrackKey => HasMedia && !string.IsNullOrWhiteSpace(Title)
            ? $"{Artist}\u001f{Title}\u001f{FilePath}"
            : "";

        /// <summary>
        /// 以單調時鐘（<see cref="Stopwatch.GetTimestamp"/>）推估目前播放毫秒數，不受 NTP 校時跳變影響，無 300s 凍結上限。
        /// </summary>
        public long GetEstimatedPositionMs()
        {
            if (!HasMedia) return 0;
            long pos = PositionMs;
            if (IsPlaying && PositionTimestampTicks > 0)
            {
                long deltaTicks = Stopwatch.GetTimestamp() - PositionTimestampTicks;
                if (deltaTicks > 0)
                {
                    pos += (long)(deltaTicks * 1000.0 / Stopwatch.Frequency);
                }
            }
            if (DurationMs > 0 && pos > DurationMs) pos = DurationMs;
            return Math.Max(0, pos);
        }

        public long GetEstimatedPositionMs(DateTime _) => GetEstimatedPositionMs();
    }
}
