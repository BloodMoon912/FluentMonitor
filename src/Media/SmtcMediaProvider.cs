using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace FluentMonitor
{
    /// <summary>
    /// Windows SMTC（GlobalSystemMediaTransportControls）多工作階段媒體來源。
    /// 追蹤所有活躍媒體工作階段，支援使用者在浮窗手動切換來源，並美化 App 顯示名稱。
    /// </summary>
    internal sealed class SmtcMediaProvider : IDisposable
    {
        private readonly object _sync = new object();
        private GlobalSystemMediaTransportControlsSessionManager _manager;
        private GlobalSystemMediaTransportControlsSession _session;
        private CancellationTokenSource _cts;
        private string _preferredSessionId;
        private long _refreshSeq;
        private byte[] _lastCoverBytes;
        private string _lastCoverKey = "";
        private IReadOnlyList<MediaSessionInfo> _sessions = Array.Empty<MediaSessionInfo>();

        public event Action<MediaSnapshot> SnapshotChanged;

        public IReadOnlyList<MediaSessionInfo> AvailableSessions
        {
            get { lock (_sync) return _sessions; }
        }

        public void Start()
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
            _ = Task.Run(() => InitAsync(_cts.Token));
        }

        public void Stop()
        {
            var cts = Interlocked.Exchange(ref _cts, null);
            if (cts == null) return;
            try { cts.Cancel(); } catch { }
            DetachSession();
            if (_manager != null)
            {
                try { _manager.CurrentSessionChanged -= OnSessionsOrCurrentChanged; } catch { }
                try { _manager.SessionsChanged -= OnSessionsOrCurrentChanged; } catch { }
                _manager = null;
            }
            lock (_sync) _sessions = Array.Empty<MediaSessionInfo>();
            cts.Dispose();
        }

        public void Dispose() => Stop();

        public void SetPreferredSession(string sessionId)
        {
            lock (_sync)
            {
                _preferredSessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
            }
            SelectAndRefresh();
        }

        public async Task TogglePlayPauseAsync()
        {
            var s = _session;
            if (s == null) return;
            try { await s.TryTogglePlayPauseAsync(); } catch { }
        }

        public async Task NextAsync()
        {
            var s = _session;
            if (s == null) return;
            try { await s.TrySkipNextAsync(); } catch { }
        }

        public async Task PreviousAsync()
        {
            var s = _session;
            if (s == null) return;
            try { await s.TrySkipPreviousAsync(); } catch { }
        }

        public async Task SeekAsync(long positionMs)
        {
            var s = _session;
            if (s == null) return;
            try { await s.TryChangePlaybackPositionAsync(Math.Max(0, positionMs) * 10_000L); } catch { }
        }

        private async Task InitAsync(CancellationToken ct)
        {
            try
            {
                _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (ct.IsCancellationRequested) return;
                _manager.CurrentSessionChanged += OnSessionsOrCurrentChanged;
                _manager.SessionsChanged += OnSessionsOrCurrentChanged;
                SelectAndRefresh();
            }
            catch (Exception ex)
            {
                Logger.Warn($"SmtcMediaProvider 初始化失敗: {ex.Message}");
            }
        }

        private void OnSessionsOrCurrentChanged(GlobalSystemMediaTransportControlsSessionManager sender, object args)
        {
            SelectAndRefresh();
        }

        private void SelectAndRefresh()
        {
            var mgr = _manager;
            var cts = _cts;
            if (mgr == null || cts == null || cts.IsCancellationRequested) return;

            GlobalSystemMediaTransportControlsSession picked = null;
            var list = new List<MediaSessionInfo>();
            try
            {
                string preferred;
                lock (_sync) preferred = _preferredSessionId;

                var all = mgr.GetSessions();
                if (all != null)
                {
                    foreach (var s in all)
                    {
                        if (s == null) continue;
                        string id = s.SourceAppUserModelId ?? "";
                        bool playing = false;
                        try
                        {
                            var pb = s.GetPlaybackInfo();
                            playing = pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                        }
                        catch { }

                        list.Add(new MediaSessionInfo
                        {
                            Id = id,
                            DisplayName = FormatAppDisplayName(id),
                            Kind = MediaSourceKind.Smtc,
                            IsPlaying = playing,
                        });

                        if (preferred != null && string.Equals(id, preferred, StringComparison.OrdinalIgnoreCase))
                        {
                            picked = s;
                        }
                    }
                }

                if (picked == null)
                {
                    picked = mgr.GetCurrentSession();
                    if (picked == null && all != null && all.Count > 0)
                        picked = all[0];
                }
            }
            catch { }

            lock (_sync) _sessions = list;

            if (!ReferenceEquals(picked, _session))
                AttachSession(picked);

            _ = Task.Run(() => RefreshAsync(cts.Token));
        }

        private void AttachSession(GlobalSystemMediaTransportControlsSession session)
        {
            DetachSession();
            _session = session;
            if (_session != null)
            {
                _session.MediaPropertiesChanged += OnSessionUpdated;
                _session.PlaybackInfoChanged += OnSessionUpdated;
                _session.TimelinePropertiesChanged += OnSessionUpdated;
            }
        }

        private void DetachSession()
        {
            var s = _session;
            _session = null;
            if (s == null) return;
            try
            {
                s.MediaPropertiesChanged -= OnSessionUpdated;
                s.PlaybackInfoChanged -= OnSessionUpdated;
                s.TimelinePropertiesChanged -= OnSessionUpdated;
            }
            catch { }
        }

        private void OnSessionUpdated(GlobalSystemMediaTransportControlsSession sender, object args)
        {
            var cts = _cts;
            if (cts != null && !cts.IsCancellationRequested)
                _ = Task.Run(() => RefreshAsync(cts.Token));
        }

        public async Task RefreshAsync(CancellationToken ct)
        {
            long seq = Interlocked.Increment(ref _refreshSeq);
            var s = _session;
            if (s == null)
            {
                SnapshotChanged?.Invoke(MediaSnapshot.Empty);
                return;
            }

            try
            {
                var props = await s.TryGetMediaPropertiesAsync();
                if (ct.IsCancellationRequested || seq != Interlocked.Read(ref _refreshSeq)) return;

                var pb = s.GetPlaybackInfo();
                var tl = s.GetTimelineProperties();

                string aumid = s.SourceAppUserModelId ?? "";
                string displayName = FormatAppDisplayName(aumid);
                string title = props?.Title ?? "";
                string artist = props?.Artist ?? "";
                string album = props?.AlbumTitle ?? "";
                bool isPlaying = pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                long posMs = tl != null ? (long)tl.Position.TotalMilliseconds : 0;
                long durMs = tl != null ? (long)tl.EndTime.TotalMilliseconds : 0;
                DateTime stamp = tl != null && tl.LastUpdatedTime.Year > 2000
                    ? tl.LastUpdatedTime.UtcDateTime
                    : DateTime.UtcNow;
                long nowTicks = Stopwatch.GetTimestamp();
                long stampTicks = nowTicks;
                if (tl != null && tl.LastUpdatedTime.Year > 2000)
                {
                    double agoMs = (DateTime.UtcNow - stamp).TotalMilliseconds;
                    if (agoMs > 0 && agoMs < 86_400_000)
                    {
                        long deltaTicks = (long)Math.Round(agoMs * Stopwatch.Frequency / 1000.0);
                        stampTicks = Math.Max(1, nowTicks - deltaTicks);
                    }
                }

                string coverKey = $"{aumid}\u001f{artist}\u001f{title}\u001f{album}";
                byte[] coverBytes = _lastCoverBytes;
                if (coverKey != _lastCoverKey)
                {
                    _lastCoverKey = coverKey;
                    _lastCoverBytes = null;
                    coverBytes = null;
                    if (props?.Thumbnail != null)
                    {
                        try
                        {
                            using IRandomAccessStreamWithContentType stream = await props.Thumbnail.OpenReadAsync();
                            using var netStream = stream.AsStreamForRead();
                            using var ms = new MemoryStream();
                            await netStream.CopyToAsync(ms, ct).ConfigureAwait(false);
                            if (seq != Interlocked.Read(ref _refreshSeq)) return;
                            if (ms.Length > 0 && ms.Length <= 4 * 1024 * 1024)
                            {
                                coverBytes = ms.ToArray();
                                _lastCoverBytes = coverBytes;
                            }
                        }
                        catch { }
                    }
                }

                if (ct.IsCancellationRequested || seq != Interlocked.Read(ref _refreshSeq)) return;

                var snap = new MediaSnapshot
                {
                    HasMedia = !string.IsNullOrWhiteSpace(title),
                    IsPlaying = isPlaying,
                    SourceKind = MediaSourceKind.Smtc,
                    SessionId = aumid,
                    SourceApp = aumid,
                    SourceDisplayName = displayName,
                    Title = title,
                    Artist = artist,
                    Album = album,
                    PositionMs = Math.Max(0, posMs),
                    DurationMs = Math.Max(0, durMs),
                    PositionTimestampTicks = stampTicks,
                    PositionTimestampUtc = stamp,
                    CoverArtBytes = coverBytes,
                    CoverArtKey = coverKey,
                    MusicBeeConnected = false,
                };
                SnapshotChanged?.Invoke(snap);
            }
            catch { }
        }

        /// <summary>將 Windows SMTC 的 AppUserModelId 轉為友善可讀的播放器名稱。</summary>
        public static string FormatAppDisplayName(string aumid)
        {
            if (string.IsNullOrWhiteSpace(aumid)) return "Windows Media";
            string low = aumid.ToLowerInvariant();
            if (low.Contains("spotify")) return "Spotify";
            if (low.Contains("musicbee")) return "MusicBee";
            if (low.Contains("applemusic")) return "Apple Music";
            if (low.Contains("itunes")) return "iTunes";
            if (low.Contains("chrome")) return "Google Chrome";
            if (low.Contains("msedge") || low.Contains("microsoft.microsoftedge")) return "Microsoft Edge";
            if (low.Contains("firefox")) return "Firefox";
            if (low.Contains("brave")) return "Brave";
            if (low.Contains("opera")) return "Opera";
            if (low.Contains("vivaldi")) return "Vivaldi";
            if (low.Contains("zunemusic") || low.Contains("mediaplayer")) return "Media Player";
            if (low.Contains("foobar2000")) return "foobar2000";
            if (low.Contains("potplayer")) return "PotPlayer";
            if (low.Contains("vlc")) return "VLC";
            if (low.Contains("cloudmusic") || low.Contains("netease")) return "NetEase Music";
            if (low.Contains("qqmusic")) return "QQ Music";
            if (low.Contains("kugou")) return "KuGou";
            if (low.Contains("tidal")) return "TIDAL";
            if (low.Contains("youtube")) return "YouTube";
            if (low.Contains("discord")) return "Discord";

            // 通用化簡：去副檔名與 UWP PackageFamilyName 雜湊尾碼
            string clean = aumid.Trim();
            int bang = clean.IndexOf('!');
            if (bang > 0 && bang + 1 < clean.Length)
            {
                string afterBang = clean.Substring(bang + 1);
                if (!string.Equals(afterBang, "App", StringComparison.OrdinalIgnoreCase) && afterBang.Length <= 24)
                    return afterBang;
                clean = clean.Substring(0, bang);
            }
            int under = clean.IndexOf('_');
            if (under > 0) clean = clean.Substring(0, under);
            if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                clean = clean.Substring(0, clean.Length - 4);
            int lastDot = clean.LastIndexOf('.');
            if (lastDot >= 0 && lastDot + 1 < clean.Length)
                clean = clean.Substring(lastDot + 1);
            return string.IsNullOrWhiteSpace(clean) ? "Windows Media" : clean;
        }
    }
}
