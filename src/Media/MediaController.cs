using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FluentMonitor
{
    /// <summary>
    /// 媒體與歌詞單一資料來源控制器（對齊 <see cref="SamplingController"/> 的單一真理來源架構）：
    /// - 支援自動選擇（MusicBee 播放優先 → SMTC 播放 → MusicBee → SMTC）與浮窗手動鎖定來源。
    /// - 曲目切換或 MusicBee 非同步回傳歌詞時自動驅動 <see cref="LyricsEngine"/>。
    /// - 向工作列覆蓋層與 WinUI 3 媒體飛出面板發布不可變快照。
    /// </summary>
    internal sealed class MediaController : IDisposable
    {
        private readonly object _sync = new object();
        private readonly MusicBeePipeClient _musicBee = new MusicBeePipeClient();
        private readonly SmtcMediaProvider _smtc = new SmtcMediaProvider();
        private readonly LyricsEngine _lyricsEngine = new LyricsEngine();

        private MediaSnapshot _musicBeeSnap = MediaSnapshot.Empty;
        private MediaSnapshot _smtcSnap = MediaSnapshot.Empty;
        private volatile MediaSnapshot _currentSnap = MediaSnapshot.Empty;
        private volatile LyricsState _currentLyrics = LyricsState.Empty;

        private string _pinnedSessionId; // null = 自動
        private string _localLyricsDir = "";
        private bool _lyricsOnline = true;
        private int _lyricsOffsetMs;
        private CancellationTokenSource _lyricsCts;
        private string _activeLyricsTrackKey = "";
        private string _lastAppliedEmbeddedLyrics = "";
        private string _hdCoverTrackKey = "";
        private byte[] _hdCoverBytes;
        private string _hdCoverResolvedForKey = "";
        private bool _flyoutVisible;
        private bool _started;

        public MediaSnapshot LatestSnapshot => _currentSnap;
        public LyricsState LatestLyrics => _currentLyrics;
        public bool IsMusicBeeConnected => _musicBee.IsConnected;
        public int LyricsOffsetMs => _lyricsOffsetMs;
        public string PinnedSessionId { get { lock (_sync) return _pinnedSessionId; } }

        public event Action<MediaSnapshot> SnapshotChanged;
        public event Action<LyricsState> LyricsChanged;
        public event Action<int> LyricsOffsetAdjustedFromUi;
        public event Action<bool> MusicBeeConnectionChanged;
        public event Action<float[], int, uint> MusicBeeSpectrumReceived;
        public event Action<float[], int, uint> MusicBeePcmReceived;

        public void SetMusicBeeSpectrumStreaming(bool enabled) => _musicBee.SetSpectrumStreaming(enabled);

        /// <summary>僅於媒體浮窗開啟時按需載入最高解析度本機封面；關閉後立即釋放 LOH 緩衝避免常駐佔用記憶體。</summary>
        public void SetFlyoutVisible(bool visible)
        {
            bool triggerResolve = false;
            lock (_sync)
            {
                if (_flyoutVisible == visible) return;
                _flyoutVisible = visible;
                if (!visible)
                {
                    _hdCoverBytes = null;
                    _hdCoverTrackKey = "";
                    _hdCoverResolvedForKey = "";
                }
                else
                {
                    triggerResolve = true;
                }
            }
            if (triggerResolve) RecomputeActiveSnapshot();
        }

        public MediaController()
        {
            _musicBee.Connected += () =>
            {
                MusicBeeConnectionChanged?.Invoke(true);
                RecomputeActiveSnapshot();
            };
            _musicBee.SnapshotReceived += snap =>
            {
                lock (_sync) _musicBeeSnap = snap ?? MediaSnapshot.Empty;
                RecomputeActiveSnapshot();
            };
            _musicBee.SpectrumReceived += (bins, count, sr) => MusicBeeSpectrumReceived?.Invoke(bins, count, sr);
            _musicBee.PcmReceived += (samples, count, sr) => MusicBeePcmReceived?.Invoke(samples, count, sr);
            _musicBee.Disconnected += () =>
            {
                lock (_sync) _musicBeeSnap = MediaSnapshot.Empty;
                MusicBeeConnectionChanged?.Invoke(false);
                RecomputeActiveSnapshot();
            };
            _smtc.SnapshotChanged += snap =>
            {
                lock (_sync) _smtcSnap = snap ?? MediaSnapshot.Empty;
                RecomputeActiveSnapshot();
            };
        }

        public void Start()
        {
            lock (_sync)
            {
                if (_started) return;
                _started = true;
            }
            _musicBee.Start();
            _smtc.Start();
        }

        public void Stop()
        {
            lock (_sync)
            {
                if (!_started) return;
                _started = false;
                try { _lyricsCts?.Cancel(); _lyricsCts?.Dispose(); } catch { }
                _lyricsCts = null;
            }
            _musicBee.Stop();
            _smtc.Stop();
        }

        public void Dispose() => Stop();

        public void UpdateSettings(string localLyricsDir, bool lyricsOnline, int lyricsOffsetMs)
        {
            bool changed;
            lock (_sync)
            {
                string norm = localLyricsDir ?? "";
                changed = !string.Equals(_localLyricsDir, norm, StringComparison.OrdinalIgnoreCase)
                       || _lyricsOnline != lyricsOnline;
                _localLyricsDir = norm;
                _lyricsOnline = lyricsOnline;
                _lyricsOffsetMs = Math.Clamp(lyricsOffsetMs, -2000, 2000);
            }
            if (changed)
            {
                _lyricsEngine.InvalidateIfConfigChanged(localLyricsDir, lyricsOnline);
                _activeLyricsTrackKey = "";
                TriggerLyricsResolve(_currentSnap, forceRefresh: false);
            }
        }

        public void AdjustLyricsOffset(int deltaMs, bool reset = false)
        {
            int next = reset ? 0 : Math.Clamp(_lyricsOffsetMs + deltaMs, -2000, 2000);
            _lyricsOffsetMs = next;
            LyricsOffsetAdjustedFromUi?.Invoke(next);
        }

        public void SelectSession(string sessionId)
        {
            string norm = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
            lock (_sync) _pinnedSessionId = norm;

            if (norm == null || string.Equals(norm, "musicbee", StringComparison.OrdinalIgnoreCase))
            {
                _smtc.SetPreferredSession(null);
            }
            else
            {
                _smtc.SetPreferredSession(norm);
            }
            RecomputeActiveSnapshot();
        }

        public void ForceRefreshLyrics()
        {
            var snap = _currentSnap;
            if (!snap.HasMedia) return;
            _lyricsEngine.RemoveFromMemoryCache(snap.TrackKey);
            TriggerLyricsResolve(snap, forceRefresh: true);
        }

        public int ClearLyricsCache()
        {
            int count = _lyricsEngine.ClearAllCaches();
            var snap = _currentSnap;
            if (snap.HasMedia)
                TriggerLyricsResolve(snap, forceRefresh: false);
            return count;
        }

        public ActiveLyricView GetCurrentLyricLine()
        {
            var snap = _currentSnap;
            if (!snap.HasMedia)
                return new ActiveLyricView { Status = LyricsStatus.None, Index = -1, Text = "", Translation = "", IsFadedOut = true };
            long posMs = snap.GetEstimatedPositionMs();
            return LyricsEngine.EvaluateCurrent(_currentLyrics, posMs, _lyricsOffsetMs);
        }

        public void TogglePlayPause()
        {
            if (_currentSnap.SourceKind == MediaSourceKind.MusicBee && _musicBee.IsConnected)
                _musicBee.SendCommand("playpause");
            else
                _ = _smtc.TogglePlayPauseAsync();
        }

        public void NextTrack()
        {
            if (_currentSnap.SourceKind == MediaSourceKind.MusicBee && _musicBee.IsConnected)
                _musicBee.SendCommand("next");
            else
                _ = _smtc.NextAsync();
        }

        public void PreviousTrack()
        {
            if (_currentSnap.SourceKind == MediaSourceKind.MusicBee && _musicBee.IsConnected)
                _musicBee.SendCommand("prev");
            else
                _ = _smtc.PreviousAsync();
        }

        public void SeekTo(long positionMs)
        {
            if (_currentSnap.SourceKind == MediaSourceKind.MusicBee && _musicBee.IsConnected)
                _musicBee.SendCommand("seek", Math.Max(0, positionMs));
            else
                _ = _smtc.SeekAsync(positionMs);
        }

        public void PlayQueueIndex(int index)
        {
            if (index >= 0 && _musicBee.IsConnected)
                _musicBee.SendCommand("playIndex", index);
        }

        /// <summary>向 MusicBee 主動請求同步最新的「正在播放」清單、曲目與封面狀態。</summary>
        public void RequestQueueSync()
        {
            if (_musicBee.IsConnected)
                _musicBee.SendCommand("sync");
        }

        private void RecomputeActiveSnapshot()
        {
            MediaSnapshot chosenBase;
            bool pinned;
            var sessions = new List<MediaSessionInfo>();

            lock (_sync)
            {
                bool mbConn = _musicBee.IsConnected;
                if (mbConn)
                {
                    sessions.Add(new MediaSessionInfo
                    {
                        Id = "musicbee",
                        DisplayName = "MusicBee",
                        Kind = MediaSourceKind.MusicBee,
                        IsPlaying = _musicBeeSnap.IsPlaying,
                        Title = _musicBeeSnap.Title,
                    });
                }

                foreach (var s in _smtc.AvailableSessions)
                {
                    // 當 MusicBee 外掛已連線時，隱藏重複的 MusicBee SMTC 項目，避免切換器出現兩個 MusicBee
                    if (mbConn && s.Id.IndexOf("musicbee", StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;
                    sessions.Add(s);
                }

                // 若手動鎖定的來源已經不在活躍清單內，自動回退為自動選擇
                if (_pinnedSessionId != null)
                {
                    bool stillExists = false;
                    foreach (var s in sessions)
                    {
                        if (string.Equals(s.Id, _pinnedSessionId, StringComparison.OrdinalIgnoreCase))
                        {
                            stillExists = true;
                            break;
                        }
                    }
                    if (!stillExists) _pinnedSessionId = null;
                }

                pinned = _pinnedSessionId != null;
                if (string.Equals(_pinnedSessionId, "musicbee", StringComparison.OrdinalIgnoreCase) && mbConn)
                {
                    chosenBase = _musicBeeSnap;
                }
                else if (_pinnedSessionId != null && _smtcSnap.HasMedia)
                {
                    chosenBase = _smtcSnap;
                }
                else if (_musicBeeSnap.HasMedia && (_musicBeeSnap.IsPlaying || !_smtcSnap.IsPlaying))
                {
                    chosenBase = _musicBeeSnap;
                }
                else if (_smtcSnap.HasMedia)
                {
                    chosenBase = _smtcSnap;
                }
                else
                {
                    chosenBase = _musicBeeSnap.HasMedia ? _musicBeeSnap : MediaSnapshot.Empty;
                }
            }

            byte[] effectiveCover = chosenBase.CoverArtBytes;
            string effectiveCoverKey = chosenBase.CoverArtKey ?? "";
            string trackKeyForCover = chosenBase.HasMedia && !string.IsNullOrWhiteSpace(chosenBase.Title)
                ? $"{chosenBase.Artist}\u001f{chosenBase.Title}\u001f{chosenBase.FilePath}"
                : "";
            bool needHdCoverResolve = false;
            lock (_sync)
            {
                // 切歌或無媒體時立即釋放上一首的高清封面緩衝，避免多 MB 位元組陣列滯留 LOH
                if (!string.Equals(_hdCoverTrackKey, trackKeyForCover, StringComparison.Ordinal))
                {
                    _hdCoverBytes = null;
                    _hdCoverTrackKey = "";
                }

                if (_flyoutVisible && !string.IsNullOrEmpty(trackKeyForCover))
                {
                    if (string.Equals(_hdCoverTrackKey, trackKeyForCover, StringComparison.Ordinal)
                        && _hdCoverBytes != null && _hdCoverBytes.Length > 0)
                    {
                        effectiveCover = _hdCoverBytes;
                        effectiveCoverKey = effectiveCoverKey + "|hd";
                    }
                    else if ((!string.IsNullOrEmpty(chosenBase.FilePath) || !string.IsNullOrEmpty(chosenBase.ArtworkPath))
                             && !string.Equals(_hdCoverResolvedForKey, trackKeyForCover, StringComparison.Ordinal))
                    {
                        _hdCoverResolvedForKey = trackKeyForCover;
                        needHdCoverResolve = true;
                    }
                }
            }

            var enriched = new MediaSnapshot
            {
                HasMedia = chosenBase.HasMedia,
                IsPlaying = chosenBase.IsPlaying,
                SourceKind = chosenBase.SourceKind,
                SessionId = chosenBase.SessionId,
                SourceApp = chosenBase.SourceApp,
                SourceDisplayName = string.IsNullOrEmpty(chosenBase.SourceDisplayName)
                    ? (chosenBase.SourceKind == MediaSourceKind.MusicBee ? "MusicBee" : SmtcMediaProvider.FormatAppDisplayName(chosenBase.SourceApp))
                    : chosenBase.SourceDisplayName,
                Title = chosenBase.Title,
                Artist = chosenBase.Artist,
                Album = chosenBase.Album,
                FilePath = chosenBase.FilePath,
                EmbeddedLyrics = chosenBase.EmbeddedLyrics,
                PositionMs = chosenBase.PositionMs,
                DurationMs = chosenBase.DurationMs,
                PositionTimestampTicks = chosenBase.PositionTimestampTicks,
                PositionTimestampUtc = chosenBase.PositionTimestampUtc,
                CoverArtBytes = effectiveCover,
                CoverArtKey = effectiveCoverKey,
                ArtworkPath = chosenBase.ArtworkPath,
                MusicBeeConnected = _musicBee.IsConnected,
                Queue = chosenBase.Queue,
                QueueIndex = chosenBase.QueueIndex,
                QueueTotal = chosenBase.QueueTotal,
                QueueVersion = chosenBase.QueueVersion,
                AvailableSessions = sessions,
                IsSessionPinned = pinned,
            };

            _currentSnap = enriched;
            SnapshotChanged?.Invoke(enriched);

            if (needHdCoverResolve)
            {
                string fp = chosenBase.FilePath;
                string ap = chosenBase.ArtworkPath;
                byte[] fb = chosenBase.CoverArtBytes;
                string keyCapture = trackKeyForCover;
                _ = Task.Run(() =>
                {
                    try
                    {
                        byte[] hd = LocalCoverArtReader.TryResolveHigherResCover(fp, ap, fb);
                        if (hd == null || hd.Length == 0) return;
                        lock (_sync)
                        {
                            if (!string.Equals(_hdCoverResolvedForKey, keyCapture, StringComparison.Ordinal))
                                return;
                            _hdCoverTrackKey = keyCapture;
                            _hdCoverBytes = hd;
                        }
                        RecomputeActiveSnapshot();
                    }
                    catch { }
                });
            }

            bool trackChanged = !string.Equals(enriched.TrackKey, _activeLyricsTrackKey, StringComparison.Ordinal);
            bool newMusicBeeLyrics = !trackChanged
                && !string.IsNullOrWhiteSpace(enriched.EmbeddedLyrics)
                && !string.Equals(enriched.EmbeddedLyrics, _lastAppliedEmbeddedLyrics, StringComparison.Ordinal)
                && _currentLyrics.Origin != LyricsOrigin.SidecarLrc
                && _currentLyrics.Origin != LyricsOrigin.EmbeddedTag;

            if (trackChanged || newMusicBeeLyrics)
            {
                _lastAppliedEmbeddedLyrics = enriched.EmbeddedLyrics ?? "";
                if (newMusicBeeLyrics)
                    _lyricsEngine.RemoveFromMemoryCache(enriched.TrackKey);
                TriggerLyricsResolve(enriched, forceRefresh: false);
            }
        }

        private void TriggerLyricsResolve(MediaSnapshot snap, bool forceRefresh)
        {
            CancellationTokenSource newCts;
            string localDir;
            bool allowOnline;
            string key = snap?.TrackKey ?? "";

            lock (_sync)
            {
                _activeLyricsTrackKey = key;
                try { _lyricsCts?.Cancel(); _lyricsCts?.Dispose(); } catch { }
                if (string.IsNullOrEmpty(key))
                {
                    _lyricsCts = null;
                    _currentLyrics = LyricsState.Empty;
                    LyricsChanged?.Invoke(LyricsState.Empty);
                    return;
                }

                if (!forceRefresh && _lyricsEngine.TryGetCached(key, out var cached))
                {
                    _lyricsCts = null;
                    _currentLyrics = cached;
                    LyricsChanged?.Invoke(cached);
                    return;
                }

                newCts = new CancellationTokenSource();
                _lyricsCts = newCts;
                localDir = _localLyricsDir;
                allowOnline = _lyricsOnline;
                _currentLyrics = new LyricsState { Key = key, Status = LyricsStatus.Loading, Origin = LyricsOrigin.None };
            }

            LyricsChanged?.Invoke(_currentLyrics);

            _ = Task.Run(async () =>
            {
                try
                {
                    // 切歌防抖 200ms（強制重新搜尋則立即執行）
                    if (!forceRefresh)
                        await Task.Delay(200, newCts.Token).ConfigureAwait(false);
                    var resolved = await _lyricsEngine.ResolveAsync(snap, localDir, allowOnline, forceRefresh, newCts.Token).ConfigureAwait(false);
                    if (newCts.Token.IsCancellationRequested) return;
                    if (!string.Equals(_activeLyricsTrackKey, key, StringComparison.Ordinal)) return;

                    _currentLyrics = resolved;
                    LyricsChanged?.Invoke(resolved);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Logger.Warn($"MediaController 歌詞解析例外: {ex.Message}");
                }
            });
        }
    }
}
