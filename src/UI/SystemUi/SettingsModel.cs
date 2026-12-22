using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// Everything the WinUI 3 设置 window needs: the current value of each setting, the callback that
    /// writes it back, and the live lists the pickers choose from.
    ///
    /// It mirrors the parameters of the old WPF <c>SettingsWindow</c> one-for-one — the window itself
    /// is replaced, the plumbing behind it is not — so <see cref="App.ShowSettings"/> fills this in the
    /// same order and with the same callbacks it used to pass to the constructor.
    ///
    /// Every callback runs on the UI thread (the WinUI content and the WPF window share it).
    /// </summary>
    internal sealed class SettingsModel
    {
        // ---------- 一般 ----------
        public bool AutoStart;
        public Action<bool> AutoStartChanged;

        public int IntervalMs;
        public Action<int> IntervalChanged;

        public bool AutoCheckUpdates;
        public Action<bool> AutoCheckUpdatesChanged;

        public int LanguageIndex;                    // 0 zh-CN, 1 zh-TW, 2 en
        public Action<int> LanguageChanged;

        public int FontScaleIndex;                   // 0 small, 1 normal, 2 large, 3 xlarge
        public Action<int> FontScaleChanged;

        // ---------- 外觀 → 主題與版面 ----------
        public int ThemeIndex;                       // 0 system, 1 light, 2 dark
        public Action<int> ThemeChanged;

        public bool OverlayOnLeft;
        public bool SnapToStart;
        public Action<bool, bool> PlacementChanged;

        public bool CompactLayout;
        public Action<bool> CompactLayoutChanged;

        public bool IconLabels;
        public Action<bool> IconLabelsChanged;

        public bool ShowSeparators;
        public Action<bool> ShowSeparatorsChanged;

        public IReadOnlyList<int> ItemOrder;
        public Action<IReadOnlyList<int>> ItemOrderChanged;

        // ---------- 外觀 → 任務列顯示 ----------
        public bool SnapToStartSupported;
        public IReadOnlyList<TaskbarDisplayInfo> Displays;
        public IReadOnlyList<TaskbarDisplaySelection> SelectedDisplays;
        public Action<IReadOnlyList<TaskbarDisplaySelection>> DisplaySelectionChanged;

        // ---------- 外觀 → 悬浮模式 ----------
        public bool FloatingMode;
        public Action<bool> FloatingChanged;
        public bool FloatingTopmost;
        public Action<bool> FloatingTopmostChanged;
        public bool FloatingAllowOutOfBounds;
        public Action<bool> FloatingAllowOutOfBoundsChanged;
        public bool FloatingEdgeHide;
        public Action<bool> FloatingEdgeHideChanged;
        public bool FloatingFullscreenHide;
        public Action<bool> FloatingFullscreenHideChanged;
        public double FloatingOpacity;
        public Action<double> FloatingOpacityChanged;

        // ---------- 快捷鍵與浮動模式恢復 ----------
        // 系統匣入口已移除（m04322 §1），這兩條快捷鍵與命令行參數就是卡片被藏起來之後唯一的路，
        // 所以它們在設定頁是可編輯的，且註冊失敗要把原因顯示出來而不是只寫日誌。
        public string HotkeySettingsOpen;
        public string HotkeyToggleFloating;
        /// <summary>Applies both chords; null on success, else a localised reason.</summary>
        public Func<string, string, string> HotkeyChanged;
        /// <summary>What registration actually did (null/empty when both are live).</summary>
        public Func<string> HotkeyStatus;
        public Action HotkeysReset;

        // ---------- 取樣項目 ----------
        public int SamplingMask;
        public Action<int, bool> SamplingChanged;
        public string MetricTitle(int slot) => TaskbarWindow.MetricTileName(slot);

        public bool MergeSamePath;
        public Action<bool> MergeSamePathChanged;

        public int DiskDisplayIndex;
        public int PickedDiskIndex;
        public IReadOnlyList<DiskInfo> Disks;
        public Action<int, int> DiskDisplayChanged;

        public int GpuDisplayIndex;
        public int PickedGpuIndex;
        public IReadOnlyList<GpuInfo> Gpus;
        public Action<int, int> GpuDisplayChanged;

        public int GpuContentIndex;
        public int PickedGpuTempIndex;
        public int GpuTempUnitIndex;
        public Action<int, int, bool> GpuTaskbarContentChanged;

        public string NetAdapterId;
        public string NetAdapterName;
        public IReadOnlyList<(string Id, string Label)> Adapters;
        public Action<string, string> NetAdapterChanged;

        public bool PublicIpLookup;
        public Action<bool> PublicIpLookupChanged;

        public bool ClashEnabled;
        public string ClashApiAddress;
        public string ClashApiSecret;
        public Action<bool, string, string> ClashApiChanged;

        // ---------- 媒體與歌詞 / 工作列空間佈局 ----------
        public bool MediaBarEnabled;
        public Action<bool> MediaBarEnabledChanged;
        public TaskbarAnchorZone MonitorZone;
        public Action<TaskbarAnchorZone> MonitorZoneChanged;
        public TaskbarAnchorZone MediaZone;
        public Action<TaskbarAnchorZone> MediaZoneChanged;
        public TaskbarAnchorZone LyricsZone;
        public Action<TaskbarAnchorZone> LyricsZoneChanged;
        public Action<string> ApplyLayoutPreset;
        public int MediaControlsModeIndex;           // 0 OnHover, 1 Always
        public Action<int> MediaControlsModeChanged;
        public int MediaBarWidth;
        public Action<int> MediaBarWidthChanged;
        public int MediaTitleScrollModeIndex;        // 0 Loop, 1 Bounce
        public Action<int> MediaTitleScrollModeChanged;
        public bool TaskbarAntiCollision;
        public Action<bool> TaskbarAntiCollisionChanged;
        public int MonitorOffsetPx;
        public Action<int> MonitorOffsetChanged;
        public int MediaOffsetPx;
        public Action<int> MediaOffsetChanged;
        public int LyricsOffsetPx;
        public Action<int> LyricsOffsetChanged;
        public Action ResetLayoutOffsets;
        public bool MediaLyricsEnabled;
        public Action<bool> MediaLyricsEnabledChanged;
        public bool MediaLyricsBilingual;
        public Action<bool> MediaLyricsBilingualChanged;
        public int MediaLyricsWidth;
        public Action<int> MediaLyricsWidthChanged;
        public int MediaLyricsScrollModeIndex;       // 0 Loop, 1 Bounce
        public Action<int> MediaLyricsScrollModeChanged;
        public string MediaLocalLyricsDir;
        public Action<string> MediaLocalLyricsDirChanged;
        public Func<string, string> BrowseMediaLyricsDir;
        public bool MediaLyricsOnline;
        public Action<bool> MediaLyricsOnlineChanged;
        public int MediaLyricsOffsetMs;
        public Action<int> MediaLyricsOffsetChanged;
        public Func<int> ClearLyricsCache;
        public IReadOnlyList<string> MediaLayoutOrder;
        public Action<IReadOnlyList<string>> MediaLayoutOrderChanged;
        public Func<bool> IsMusicBeeConnected;
        public Action<Action<bool>> SubscribeMusicBeeConnection;
        public Action<Action<bool>> UnsubscribeMusicBeeConnection;
        public Func<MusicBeePluginInstaller.InstallResult> InstallMusicBeePlugin;

        // ---------- 桌面音樂條（音訊視覺化） ----------
        public AudioVizConfig AudioViz;
        public Action<AudioVizConfig> AudioVizChanged;
        public Action AudioVizReset;
        public Action AudioVizRestartOverlay;
        public Func<IReadOnlyList<AudioEndpointInfo>> GetAudioEndpoints;
        public Func<IReadOnlyList<AudioAppSessionInfo>> GetAudioAppSessions;
        public Func<IReadOnlyList<AudioAppSessionInfo>> GetRunningAudioCandidateApps;

        // ---------- 工作列時鐘自訂 ----------
        public TaskbarClockConfig TaskbarClock;
        public Action<TaskbarClockConfig> TaskbarClockChanged;
        public Action TaskbarClockReset;

        // ---------- 工作列圖示分隔線 ----------
        public TaskbarSeparatorConfig TaskbarSeparators;
        public Action<TaskbarSeparatorConfig> TaskbarSeparatorsChanged;
        public Action TaskbarSeparatorsReset;
        public Func<Task<bool>> AddTaskbarSeparator;
        public Func<string, Task<bool>> RemoveTaskbarSeparator;
        public Func<Task> RemoveAllTaskbarSeparators;
        public Func<string, string> BrowseSeparatorIconFile;

        // ---------- 關於 ----------
        public Func<SystemSnapshot> SnapshotProvider;
        public Func<UpdateSnapshot> GetUpdateSnapshot;
        public Action CheckForUpdates;
        public Action DownloadAndInstallUpdate;
        public Action CancelUpdateDownload;
    }
}
