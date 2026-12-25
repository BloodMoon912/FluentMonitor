using System;
using System.Collections.Generic;
using System.IO;

namespace FluentMonitor
{
    /// <summary>
    /// 桌面音訊視覺化（音樂條）單一協調控制器（對齊 <see cref="MediaController"/> / <see cref="SamplingController"/>）：
    /// <list type="bullet">
    /// <item>關閉狀態下零執行緒、零 WASAPI、零 D3D/D2D 常駐。</item>
    /// <item>統一接線 <see cref="AudioCaptureEngine"/>、<see cref="AudioSpectrumAnalyzer"/>、<see cref="AlbumColorExtractor"/> 與 <see cref="DesktopAudioVisualizerWindow"/>。</item>
    /// <item>串接 <see cref="MediaController"/>：自動同步專輯封面主／副色與「自動跟隨目前媒體播放器」目標行程名稱。</item>
    /// </list>
    /// </summary>
    internal sealed class AudioVisualizerController : IDisposable
    {
        private readonly MediaController _media;
        private readonly AudioSpectrumAnalyzer _analyzer = new AudioSpectrumAnalyzer();
        private readonly AlbumColorExtractor _albumColors = new AlbumColorExtractor();
        private readonly AudioCaptureEngine _capture;
        private readonly DesktopAudioVisualizerWindow _window;
        private readonly object _lock = new object();

        private AudioVizConfig _config = new AudioVizConfig();
        private bool _active;
        private bool _fullscreenPaused;
        private bool _disposed;

        public AudioVizConfig CurrentConfig
        {
            get { lock (_lock) return _config; }
        }

        public bool IsActive
        {
            get { lock (_lock) return _active; }
        }

        public AudioVisualizerController(MediaController media)
        {
            _media = media;
            _capture = new AudioCaptureEngine(_analyzer);
            _window = new DesktopAudioVisualizerWindow(_analyzer, _albumColors, OnFullscreenPauseChanged);
            _analyzer.AudioActivity += _window.NotifyAudioActivity;
            _capture.ExternalMusicBeeStreamRequested += OnExternalMusicBeeStreamRequested;

            if (_media != null)
            {
                _media.SnapshotChanged += OnMediaSnapshotChanged;
                _media.MusicBeeSpectrumReceived += OnMusicBeeSpectrumReceived;
                _media.MusicBeePcmReceived += OnMusicBeePcmReceived;
            }
        }

        public void ApplyConfig(AudioVizConfig config)
        {
            config ??= new AudioVizConfig();
            bool shouldRun;
            bool wasActive;
            lock (_lock)
            {
                if (_disposed) return;
                _config = config;
                wasActive = _active;
                shouldRun = config.Enabled;
                _active = shouldRun;
                if (!shouldRun) _fullscreenPaused = false;
            }

            _capture.UpdateConfig(config);

            if (!shouldRun)
            {
                _media?.SetMusicBeeSpectrumStreaming(false);
                if (wasActive)
                {
                    _window.Stop();
                    _capture.Stop();
                    Logger.Info("桌面音樂條已停用並釋放全部音訊與繪圖資源");
                }
                return;
            }

            // 同步目前媒體封面與活躍播放器行程
            if (_media != null)
                SyncFromMediaSnapshot(_media.LatestSnapshot);

            if (!wasActive)
            {
                Logger.Info($"啟動桌面音樂條（風格={config.Shape}，色彩={config.ColorMode}，過濾={config.FilterMode}，AGC={config.AgcMode}）");
                _capture.Start();
                _window.Start(config);
            }
            else
            {
                _window.UpdateConfig(config);
                if (!_fullscreenPaused)
                {
                    _capture.Start();
                }
            }
        }

        public IReadOnlyList<AudioEndpointInfo> GetRenderDevices()
            => AudioCaptureEngine.EnumerateRenderDevices();

        public IReadOnlyList<AudioAppSessionInfo> GetAudioAppSessions()
            => AudioCaptureEngine.EnumerateAudioAppSessions(CurrentConfig.AudioDeviceId);

        public IReadOnlyList<AudioAppSessionInfo> GetRunningCandidateApps()
            => AudioCaptureEngine.EnumerateRunningCandidateApps();

        /// <summary>僅單獨重啟桌面音樂條覆蓋層視窗與渲染管線，不重啟主程式或中斷音訊擷取。</summary>
        public void RestartOverlay()
        {
            bool active;
            lock (_lock) active = _active && !_disposed;
            if (!active) return;
            _window.RequestRestart("使用者手動重啟");
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                _active = false;
            }
            _analyzer.AudioActivity -= _window.NotifyAudioActivity;
            _capture.ExternalMusicBeeStreamRequested -= OnExternalMusicBeeStreamRequested;
            if (_media != null)
            {
                try { _media.SetMusicBeeSpectrumStreaming(false); } catch { }
                try { _media.SnapshotChanged -= OnMediaSnapshotChanged; } catch { }
                try { _media.MusicBeeSpectrumReceived -= OnMusicBeeSpectrumReceived; } catch { }
                try { _media.MusicBeePcmReceived -= OnMusicBeePcmReceived; } catch { }
            }
            _window.Dispose();
            _capture.Dispose();
        }

        private void OnFullscreenPauseChanged(bool paused)
        {
            bool shouldCapture;
            lock (_lock)
            {
                _fullscreenPaused = paused;
                shouldCapture = _active && !paused && !_disposed;
            }
            if (!shouldCapture) _media?.SetMusicBeeSpectrumStreaming(false);
            if (shouldCapture) _capture.Start();
            else _capture.Stop();
        }

        private void OnExternalMusicBeeStreamRequested(bool need)
        {
            bool allowed;
            lock (_lock) allowed = need && _active && !_fullscreenPaused && !_disposed;
            _media?.SetMusicBeeSpectrumStreaming(allowed);
        }

        private void OnMusicBeeSpectrumReceived(float[] bins, int count, uint sampleRate)
        {
            _capture.PushExternalMusicBeeSpectrum(bins, count, sampleRate);
        }

        private void OnMusicBeePcmReceived(float[] samples, int count, uint sampleRate)
        {
            _capture.PushExternalMusicBeePcm(samples, count, sampleRate);
        }

        private void OnMediaSnapshotChanged(MediaSnapshot snap)
        {
            bool active;
            lock (_lock) active = _active && !_disposed;
            if (!active) return;
            SyncFromMediaSnapshot(snap);
        }

        private void SyncFromMediaSnapshot(MediaSnapshot snap)
        {
            if (snap == null) return;
            AudioVizColorMode colorMode;
            lock (_lock) colorMode = _config.ColorMode;
            if (colorMode == AudioVizColorMode.AlbumArt || colorMode == AudioVizColorMode.DynamicAlbum)
                _albumColors.UpdateFromSnapshot(snap);

            string proc = ResolveMediaProcessName(snap);
            _capture.UpdateFollowedMediaProcess(proc, snap.HasMedia && snap.IsPlaying);
        }

        /// <summary>將 <see cref="MediaSnapshot"/> 的來源資訊對應至實際可執行檔名（供「跟隨目前媒體播放器」使用）。</summary>
        private string ResolveMediaProcessName(MediaSnapshot snap)
        {
            if (snap == null || !snap.HasMedia) return "";
            if (snap.SourceKind == MediaSourceKind.MusicBee)
                return "musicbee.exe";

            string raw = (snap.SourceApp ?? "").Trim();
            if (raw.Length == 0) return "";

            // 1. 直接就是 .exe 路徑或名稱
            if (raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return AudioVizConfig.NormalizeProcessName(raw);

            // 2. 常見 AUMID / UWP 媒體播放器對照
            string low = raw.ToLowerInvariant();
            if (low.Contains("spotify")) return "spotify.exe";
            if (low.Contains("applemusic")) return "applemusic.exe";
            if (low.Contains("musicbee")) return "musicbee.exe";
            if (low.Contains("foobar2000")) return "foobar2000.exe";
            if (low.Contains("cloudmusic")) return "cloudmusic.exe";
            if (low.Contains("qqmusic")) return "qqmusic.exe";
            if (low.Contains("kugou")) return "kugou.exe";
            if (low.Contains("chrome")) return "chrome.exe";
            if (low.Contains("msedge") || low.Contains("edge")) return "msedge.exe";
            if (low.Contains("firefox")) return "firefox.exe";
            if (low.Contains("brave")) return "brave.exe";
            if (low.Contains("opera")) return "opera.exe";
            if (low.Contains("vivaldi")) return "vivaldi.exe";
            if (low.Contains("vlc")) return "vlc.exe";
            if (low.Contains("potplayer")) return "potplayermini64.exe";
            if (low.Contains("tidal")) return "tidal.exe";
            if (low.Contains("aimp")) return "aimp.exe";
            if (low.Contains("zunemusic") || low.Contains("microsoft.media.player")) return "microsoft.media.player.exe";

            // 3. 動態比對目前活躍的 WASAPI 音訊會話
            try
            {
                var sessions = AudioCaptureEngine.EnumerateAudioAppSessions(CurrentConfig.AudioDeviceId);
                string dispLow = (snap.SourceDisplayName ?? "").ToLowerInvariant();
                foreach (var s in sessions)
                {
                    string stem = Path.GetFileNameWithoutExtension(s.ProcessName).ToLowerInvariant();
                    if (stem.Length >= 3 && (low.Contains(stem) || (dispLow.Length >= 3 && dispLow.Contains(stem))))
                        return s.ProcessName;
                }
                // 若 SMTC 正播放且僅有一個活躍出聲程式，直接採用
                AudioAppSessionInfo singleActive = null;
                int activeCount = 0;
                foreach (var s in sessions)
                {
                    if (s.IsActive)
                    {
                        singleActive = s;
                        activeCount++;
                    }
                }
                if (activeCount == 1 && singleActive != null)
                    return singleActive.ProcessName;
            }
            catch { }

            return "";
        }
    }
}
