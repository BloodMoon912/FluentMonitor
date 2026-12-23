using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FluentMonitor
{
    /// <summary>
    /// 歌詞引擎：
    /// 1. 優先順序：同目錄 <c>.lrc</c> → FLAC/MP3 檔案內嵌 → MusicBee <c>NowPlaying_GetLyrics()</c>
    ///    → 本機資料夾遞迴比對 → 輕量磁碟快取（<c>cache/lyrics/</c>）→ LRCLIB（<c>/api/get</c> 精準匹配 → <c>/api/search</c> 後備）。
    /// 2. 支援 LRC <c>[offset:+/-ms]</c> 標籤與雙語同步歌詞（同時間戳 ≤100ms 合併為主行＋副行翻譯）。
    /// 3. 純音樂／製作人資訊過濾與尾句逾時淡出（Tail Timeout 7–12s）。
    /// </summary>
    internal sealed class LyricsEngine
    {
        private const int MaxDiskCacheFiles = 300;
        private static readonly Regex LrcTimeRegex = new Regex(@"\[(\d+):(\d+(?:[.:]\d+)?)\]", RegexOptions.Compiled);
        private static readonly Regex LrcOffsetRegex = new Regex(@"\[offset\s*:\s*([+-]?\d+)\s*\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // 常見 LRC 開頭製作人員 / 純音樂提示行（中/日/英）
        private static readonly Regex CreditLineRegex = new Regex(
            @"^\s*(?:" +
            @"(?:作\s*[詞词曲]|填\s*[詞词]|[編编]\s*曲|演\s*唱|歌\s*手|原\s*唱|翻\s*唱|和\s*[聲声]|混\s*音|母\s*[帶带]|錄\s*音|录\s*音|[製制]\s*作\s*人?|[監监]\s*[製制]|出品|發行|发行|曲\s*名|歌\s*名|[專专][輯辑]|OP|SP|Lyricist|Lyrics\s*by|Composer|Composed\s*by|Arranged\s*by|Arranger|Vocal|Artist|Produced\s*by|Producer|Mixing|Mastering)\s*[:：\-—]" +
            @"|(?:[純纯]音[樂乐](?:[，,\s]*[請请]欣[賞赏])?)" +
            @"|(?:Instrumental(?:\s*track)?)" +
            @"|(?:此歌曲[為为][沒没]有填[詞词]的[純纯]音[樂乐])" +
            @")",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly string[] TitleJunkTokens =
        {
            "official", "video", "audio", "lyric", "visuali", "remaster", "explicit",
            "feat", "ft.", "hd", "4k", "mv", "m/v", "live",
        };

        private static string DiskCacheDir => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cache", "lyrics");

        private readonly object _cacheSync = new object();
        private readonly Dictionary<string, LyricsState> _cache = new Dictionary<string, LyricsState>(StringComparer.Ordinal);
        private readonly object _diskLruSync = new object();
        private readonly LinkedList<string> _diskLruOrder = new LinkedList<string>();
        private readonly Dictionary<string, LinkedListNode<string>> _diskLruMap = new Dictionary<string, LinkedListNode<string>>(StringComparer.OrdinalIgnoreCase);
        private bool _diskLruInitialized;
        private string _lastLocalDir = "";
        private bool _lastOnline = true;

        public void InvalidateIfConfigChanged(string localDir, bool allowOnline)
        {
            string normDir = localDir ?? "";
            lock (_cacheSync)
            {
                if (!string.Equals(_lastLocalDir, normDir, StringComparison.OrdinalIgnoreCase) || _lastOnline != allowOnline)
                {
                    _lastLocalDir = normDir;
                    _lastOnline = allowOnline;
                    _cache.Clear();
                }
            }
        }

        public bool TryGetCached(string key, out LyricsState state)
        {
            lock (_cacheSync) return _cache.TryGetValue(key, out state);
        }

        public void RemoveFromMemoryCache(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            lock (_cacheSync) _cache.Remove(key);
        }

        public int ClearAllCaches()
        {
            lock (_cacheSync) _cache.Clear();
            lock (_diskLruSync)
            {
                _diskLruOrder.Clear();
                _diskLruMap.Clear();
                _diskLruInitialized = true;
            }
            int deleted = 0;
            try
            {
                string dir = DiskCacheDir;
                if (Directory.Exists(dir))
                {
                    foreach (string file in Directory.EnumerateFiles(dir, "*.json"))
                    {
                        try { File.Delete(file); deleted++; } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"清除歌詞磁碟快取失敗: {ex.Message}");
            }
            return deleted;
        }

        public async Task<LyricsState> ResolveAsync(MediaSnapshot snap, string localDir, bool allowOnline, bool forceRefresh, CancellationToken ct)
        {
            if (snap == null || !snap.HasMedia || string.IsNullOrWhiteSpace(snap.Title))
                return LyricsState.Empty;

            string key = snap.TrackKey;
            InvalidateIfConfigChanged(localDir, allowOnline);
            if (!forceRefresh && TryGetCached(key, out var cached)) return cached;

            LyricsState resolved = null;

            // 1. 精準檔案路徑（MusicBee 提供）→ 同目錄 .lrc → FLAC/MP3 內嵌標籤
            if (!string.IsNullOrWhiteSpace(snap.FilePath))
            {
                var hit = LocalLyricsReader.ReadForAudioFile(snap.FilePath);
                if (hit.Found)
                    resolved = BuildStateFromRaw(key, hit.RawText, isLocal: true, origin: hit.Origin);
            }

            // 2. MusicBee 外掛直接回傳的歌詞（支援 M4A/OGG/OPUS/WAV 與 MusicBee 下載歌詞）
            if (resolved == null && !string.IsNullOrWhiteSpace(snap.EmbeddedLyrics))
            {
                resolved = BuildStateFromRaw(key, snap.EmbeddedLyrics, isLocal: true, origin: LyricsOrigin.MusicBee);
            }

            // 3. 設定的本機音樂資料夾遞迴比對（SMTC 或無路徑時後備，同時支援 .lrc/.flac/.mp3）
            if (resolved == null && !string.IsNullOrWhiteSpace(localDir))
            {
                var hit = LocalLyricsReader.FindLyricsInDirectory(localDir, snap.Title, snap.Artist, ct);
                if (hit.Found)
                    resolved = BuildStateFromRaw(key, hit.RawText, isLocal: true, origin: hit.Origin);
            }

            if (ct.IsCancellationRequested) return LyricsState.Empty;

            // 4. 本機磁碟快取（LRCLIB 線上結果快取；強制重新搜尋時略過）
            string cacheId = BuildDiskCacheId(snap.Artist, snap.Title, snap.Album);
            if (resolved == null && !forceRefresh)
            {
                resolved = TryLoadFromDiskCache(key, cacheId);
            }

            // 5. LRCLIB 線上查詢（/api/get 精準匹配 → /api/search 後備）
            if (resolved == null)
            {
                if (allowOnline)
                {
                    resolved = await FetchFromLrclibAsync(key, snap.Title, snap.Artist, snap.Album, snap.DurationMs / 1000.0, ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested && resolved != null
                        && (resolved.Status == LyricsStatus.Synced || resolved.Status == LyricsStatus.Plain || resolved.Status == LyricsStatus.Instrumental))
                    {
                        SaveToDiskCache(cacheId, resolved);
                    }
                }
                else
                {
                    resolved = new LyricsState { Key = key, Status = LyricsStatus.NotFound, Origin = LyricsOrigin.None };
                }
            }

            resolved ??= new LyricsState { Key = key, Status = LyricsStatus.NotFound, Origin = LyricsOrigin.None };

            if (!ct.IsCancellationRequested && resolved.Status != LyricsStatus.Loading)
            {
                lock (_cacheSync)
                {
                    if (_cache.Count >= 24) _cache.Clear();
                    _cache[key] = resolved;
                }
            }
            return resolved;
        }

        public static LyricsState BuildStateFromRaw(string key, string rawText, bool isLocal, LyricsOrigin origin)
        {
            var allLines = ParseLrc(rawText);
            if (allLines.Count > 0)
            {
                if (IsCreditOnlyOrInstrumental(allLines))
                {
                    return new LyricsState
                    {
                        Key = key,
                        Status = LyricsStatus.Instrumental,
                        Origin = origin,
                        IsLocal = isLocal,
                    };
                }

                return new LyricsState
                {
                    Key = key,
                    Status = LyricsStatus.Synced,
                    Origin = origin,
                    Lines = allLines,
                    IsLocal = isLocal,
                };
            }

            string trimmed = (rawText ?? "").Trim();
            if (trimmed.Length == 0)
                return new LyricsState { Key = key, Status = LyricsStatus.NotFound, Origin = origin, IsLocal = isLocal };

            var plainLines = trimmed.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int nonCredit = 0;
            foreach (var pl in plainLines)
            {
                if (!IsMetadataOrCreditLine(pl)) nonCredit++;
            }
            if (nonCredit == 0)
            {
                return new LyricsState
                {
                    Key = key,
                    Status = LyricsStatus.Instrumental,
                    Origin = origin,
                    IsLocal = isLocal,
                };
            }

            return new LyricsState
            {
                Key = key,
                Status = LyricsStatus.Plain,
                Origin = origin,
                Plain = trimmed,
                IsLocal = isLocal,
            };
        }

        /// <summary>
        /// 計算當前毫秒對應的顯示歌詞（含雙語翻譯行與「尾句逾時淡出」防卡最後一句）。
        /// </summary>
        public static ActiveLyricView EvaluateCurrent(LyricsState state, long positionMs, int offsetMs)
        {
            if (state == null || state.Status == LyricsStatus.None)
                return new ActiveLyricView { Status = LyricsStatus.None, Index = -1, Text = "", Translation = "", IsFadedOut = true };

            if (state.Status == LyricsStatus.Loading)
                return new ActiveLyricView { Status = LyricsStatus.Loading, Index = -1, Text = "", Translation = "", IsFadedOut = true };

            if (state.Status == LyricsStatus.Instrumental)
                return new ActiveLyricView { Status = LyricsStatus.Instrumental, Index = -1, Text = "", Translation = "", IsFadedOut = true };

            if (state.Status != LyricsStatus.Synced || state.Lines.Count == 0)
                return new ActiveLyricView { Status = state.Status, Index = -1, Text = "", Translation = "", IsFadedOut = true };

            long ms = positionMs + offsetMs; // 正值 offsetMs 表示歌詞提前顯示
            int idx = FindLineIndex(state.Lines, ms);
            if (idx < 0)
                return new ActiveLyricView { Status = LyricsStatus.Synced, Index = -1, Text = "", Translation = "", RemainingMs = (int)Math.Max(0, state.Lines[0].Ms - ms), IsFadedOut = true };

            var cur = state.Lines[idx];
            bool isLast = idx == state.Lines.Count - 1;
            int nextMs = isLast ? int.MaxValue : state.Lines[idx + 1].Ms;
            int remaining = isLast ? 0 : (int)Math.Max(0, nextMs - ms);

            long elapsedInLine = ms - cur.Ms;
            int holdLimitMs = Math.Clamp(cur.Text.Length * 350, 7000, 12000);
            int lineDurationMs = isLast ? holdLimitMs : Math.Max(1000, nextMs - cur.Ms);
            if (isLast && elapsedInLine > holdLimitMs)
            {
                return new ActiveLyricView
                {
                    Status = LyricsStatus.Synced,
                    Index = idx,
                    Text = "",
                    Translation = "",
                    RemainingMs = 0,
                    LineDurationMs = lineDurationMs,
                    IsFadedOut = true,
                };
            }

            if (string.IsNullOrWhiteSpace(cur.Text))
            {
                return new ActiveLyricView
                {
                    Status = LyricsStatus.Synced,
                    Index = idx,
                    Text = "",
                    Translation = "",
                    RemainingMs = remaining,
                    LineDurationMs = lineDurationMs,
                    IsFadedOut = true,
                };
            }

            return new ActiveLyricView
            {
                Status = LyricsStatus.Synced,
                Index = idx,
                Text = cur.Text,
                Translation = cur.Translation ?? "",
                RemainingMs = remaining,
                LineDurationMs = lineDurationMs,
                IsFadedOut = false,
            };
        }

        public static List<LyricLine> ParseLrc(string lrc)
        {
            var rawEntries = new List<(int Ms, int Order, string Text)>();
            if (string.IsNullOrWhiteSpace(lrc)) return new List<LyricLine>();

            int fileOffsetMs = 0;
            var offsetMatch = LrcOffsetRegex.Match(lrc);
            if (offsetMatch.Success && int.TryParse(offsetMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedOff))
            {
                fileOffsetMs = Math.Clamp(parsedOff, -30_000, 30_000);
            }

            int seq = 0;
            var lines = lrc.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawLine in lines)
            {
                var matches = LrcTimeRegex.Matches(rawLine);
                if (matches.Count == 0) continue;

                int lastEnd = matches[matches.Count - 1].Index + matches[matches.Count - 1].Length;
                string text = rawLine.Substring(lastEnd).Trim();

                foreach (Match m in matches)
                {
                    if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mm))
                        continue;
                    string secRaw = m.Groups[2].Value.Replace(':', '.');
                    if (!double.TryParse(secRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out double ss))
                        continue;
                    int ms = Math.Max(0, (int)Math.Round((mm * 60.0 + ss) * 1000.0) - fileOffsetMs);
                    rawEntries.Add((ms, seq++, text));
                }
            }

            if (rawEntries.Count == 0) return new List<LyricLine>();

            // 穩定排序（時間戳相同時保留檔案原始先後：通常第一行原文、第二行翻譯）
            rawEntries.Sort((a, b) =>
            {
                int cmp = a.Ms.CompareTo(b.Ms);
                return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
            });

            // 合併雙語行：僅時間戳完全相等時合併，或 ≤10ms 且兩行主要文字系統（CJK/Kana/Hangul/Latin）不同時合併
            var merged = new List<LyricLine>(rawEntries.Count);
            int i = 0;
            while (i < rawEntries.Count)
            {
                var cur = rawEntries[i];
                string primary = cur.Text;
                string trans = "";
                int j = i + 1;

                while (j < rawEntries.Count)
                {
                    int diffMs = Math.Abs(rawEntries[j].Ms - cur.Ms);
                    if (diffMs > 10) break;

                    string nextTxt = rawEntries[j].Text;
                    if (diffMs > 0 && !string.IsNullOrWhiteSpace(primary) && !string.IsNullOrWhiteSpace(nextTxt))
                    {
                        var s1 = DetectPrimaryScript(primary);
                        var s2 = DetectPrimaryScript(nextTxt);
                        if (s1 == ScriptKind.Unknown || s2 == ScriptKind.Unknown || s1 == s2)
                            break;
                    }

                    if (!string.IsNullOrWhiteSpace(nextTxt))
                    {
                        if (string.IsNullOrWhiteSpace(primary))
                        {
                            primary = nextTxt;
                        }
                        else if (string.IsNullOrWhiteSpace(trans)
                            && !string.Equals(nextTxt, primary, StringComparison.OrdinalIgnoreCase))
                        {
                            trans = nextTxt;
                        }
                    }
                    j++;
                }

                merged.Add(new LyricLine { Ms = cur.Ms, Text = primary, Translation = trans });
                i = j;
            }

            return merged;
        }

        private enum ScriptKind { Unknown, Cjk, Kana, Hangul, Latin }

        private static ScriptKind DetectPrimaryScript(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return ScriptKind.Unknown;
            int cjk = 0, kana = 0, hangul = 0, latin = 0;
            foreach (char ch in text)
            {
                if ((ch >= '\u3040' && ch <= '\u309F') || (ch >= '\u30A0' && ch <= '\u30FF') || (ch >= '\u31F0' && ch <= '\u31FF'))
                    kana++;
                else if ((ch >= '\uAC00' && ch <= '\uD7AF') || (ch >= '\u1100' && ch <= '\u11FF') || (ch >= '\u3130' && ch <= '\u318F'))
                    hangul++;
                else if ((ch >= '\u4E00' && ch <= '\u9FFF') || (ch >= '\u3400' && ch <= '\u4DBF') || (ch >= '\uF900' && ch <= '\uFAFF'))
                    cjk++;
                else if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '\u00C0' && ch <= '\u024F'))
                    latin++;
            }

            if (kana > 0 && kana + cjk >= latin && kana + cjk >= hangul) return ScriptKind.Kana;
            int max = Math.Max(Math.Max(cjk, hangul), latin);
            if (max == 0) return ScriptKind.Unknown;
            if (hangul == max) return ScriptKind.Hangul;
            if (cjk == max) return ScriptKind.Cjk;
            return ScriptKind.Latin;
        }

        private static bool IsMetadataOrCreditLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return true;
            string t = text.Trim();
            if (t == "♪" || t == "♫" || t == "..." || t == "-") return true;
            return CreditLineRegex.IsMatch(t);
        }

        private static bool IsCreditOnlyOrInstrumental(List<LyricLine> lines)
        {
            int nonEmpty = 0;
            int realLyric = 0;
            int maxRealMs = 0;

            foreach (var l in lines)
            {
                if (string.IsNullOrWhiteSpace(l.Text)) continue;
                nonEmpty++;
                if (!IsMetadataOrCreditLine(l.Text))
                {
                    realLyric++;
                    if (l.Ms > maxRealMs) maxRealMs = l.Ms;
                }
            }

            if (nonEmpty == 0) return true;
            if (realLyric == 0) return true;
            if (realLyric <= 2 && maxRealMs <= 15_000 && lines.Count <= 8) return true;
            return false;
        }

        private static int FindLineIndex(IReadOnlyList<LyricLine> lines, long ms)
        {
            int lo = 0, hi = lines.Count - 1, ans = -1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (lines[mid].Ms <= ms) { ans = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return ans;
        }

        // ---------- 輕量磁碟快取（cache/lyrics/） ----------

        private static string BuildDiskCacheId(string artist, string title, string album)
        {
            string norm = $"{(artist ?? "").Trim().ToLowerInvariant()}\u001f{(title ?? "").Trim().ToLowerInvariant()}\u001f{(album ?? "").Trim().ToLowerInvariant()}";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(norm));
            return Convert.ToHexString(hash).Substring(0, 24).ToLowerInvariant();
        }

        private LyricsState TryLoadFromDiskCache(string key, string cacheId)
        {
            try
            {
                string dir = DiskCacheDir;
                string path = Path.Combine(dir, cacheId + ".json");
                if (!File.Exists(path)) return null;
                string json = File.ReadAllText(path, Encoding.UTF8);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                int statusInt = root.TryGetProperty("status", out var sProp) && sProp.TryGetInt32(out int sv) ? sv : 0;
                var status = (LyricsStatus)statusInt;
                if (status == LyricsStatus.Instrumental)
                {
                    TouchDiskLru(dir, cacheId);
                    return new LyricsState { Key = key, Status = LyricsStatus.Instrumental, Origin = LyricsOrigin.DiskCache, IsLocal = false };
                }

                if (status == LyricsStatus.Synced && root.TryGetProperty("lines", out var lArr) && lArr.ValueKind == JsonValueKind.Array)
                {
                    var list = new List<LyricLine>();
                    foreach (var el in lArr.EnumerateArray())
                    {
                        int ms = el.TryGetProperty("ms", out var mp) && mp.TryGetInt32(out int mv) ? mv : 0;
                        string text = el.TryGetProperty("text", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() ?? "" : "";
                        string trans = el.TryGetProperty("trans", out var trp) && trp.ValueKind == JsonValueKind.String ? trp.GetString() ?? "" : "";
                        list.Add(new LyricLine { Ms = ms, Text = text, Translation = trans });
                    }
                    if (list.Count > 0)
                    {
                        TouchDiskLru(dir, cacheId);
                        return new LyricsState { Key = key, Status = LyricsStatus.Synced, Origin = LyricsOrigin.DiskCache, Lines = list, IsLocal = false };
                    }
                }

                if (status == LyricsStatus.Plain && root.TryGetProperty("plain", out var pProp) && pProp.ValueKind == JsonValueKind.String)
                {
                    string plain = pProp.GetString() ?? "";
                    if (!string.IsNullOrWhiteSpace(plain))
                    {
                        TouchDiskLru(dir, cacheId);
                        return new LyricsState { Key = key, Status = LyricsStatus.Plain, Origin = LyricsOrigin.DiskCache, Plain = plain, IsLocal = false };
                    }
                }
            }
            catch { }
            return null;
        }

        private void SaveToDiskCache(string cacheId, LyricsState state)
        {
            try
            {
                string dir = DiskCacheDir;
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, cacheId + ".json");
                var linesDto = new List<object>(state.Lines.Count);
                foreach (var l in state.Lines)
                    linesDto.Add(new { ms = l.Ms, text = l.Text, trans = l.Translation });

                string json = JsonSerializer.Serialize(new
                {
                    status = (int)state.Status,
                    plain = state.Plain ?? "",
                    lines = linesDto,
                });
                File.WriteAllText(path, json, new UTF8Encoding(false));
                TouchDiskLruAndEvict(dir, cacheId);
            }
            catch { }
        }

        private void EnsureDiskLruInitializedLocked(string dir)
        {
            if (_diskLruInitialized) return;
            _diskLruInitialized = true;
            try
            {
                if (!Directory.Exists(dir)) return;
                var files = new DirectoryInfo(dir).GetFiles("*.json");
                Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                foreach (var fi in files)
                {
                    string id = Path.GetFileNameWithoutExtension(fi.Name);
                    if (string.IsNullOrEmpty(id) || _diskLruMap.ContainsKey(id)) continue;
                    var node = _diskLruOrder.AddLast(id);
                    _diskLruMap[id] = node;
                }
            }
            catch { }
        }

        private void TouchDiskLru(string dir, string cacheId)
        {
            lock (_diskLruSync)
            {
                EnsureDiskLruInitializedLocked(dir);
                if (_diskLruMap.TryGetValue(cacheId, out var existing))
                {
                    _diskLruOrder.Remove(existing);
                    _diskLruOrder.AddLast(existing);
                }
                else
                {
                    var node = _diskLruOrder.AddLast(cacheId);
                    _diskLruMap[cacheId] = node;
                }
            }
        }

        private void TouchDiskLruAndEvict(string dir, string cacheId)
        {
            List<string> evictIds = null;
            lock (_diskLruSync)
            {
                EnsureDiskLruInitializedLocked(dir);
                if (_diskLruMap.TryGetValue(cacheId, out var existing))
                {
                    _diskLruOrder.Remove(existing);
                    _diskLruOrder.AddLast(existing);
                }
                else
                {
                    var node = _diskLruOrder.AddLast(cacheId);
                    _diskLruMap[cacheId] = node;
                }

                while (_diskLruOrder.Count > MaxDiskCacheFiles)
                {
                    var oldest = _diskLruOrder.First;
                    if (oldest == null) break;
                    string id = oldest.Value;
                    _diskLruOrder.RemoveFirst();
                    _diskLruMap.Remove(id);
                    evictIds ??= new List<string>(2);
                    evictIds.Add(id);
                }
            }

            if (evictIds != null)
            {
                foreach (string id in evictIds)
                {
                    try
                    {
                        string p = Path.Combine(dir, id + ".json");
                        if (File.Exists(p)) File.Delete(p);
                    }
                    catch { }
                }
            }
        }

        // ---------- LRCLIB 線上查詢（/api/get 精準 → /api/search 後備） ----------

        private static async Task<LyricsState> FetchFromLrclibAsync(
            string key, string title, string artistRaw, string albumRaw, double durationSec, CancellationToken ct)
        {
            string artist = artistRaw ?? "";
            if (artist.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
                artist = artist.Substring(0, artist.Length - 8).Trim();
            string cleanTitle = CleanTrackTitle(title);
            string album = (albumRaw ?? "").Trim();

            // 按需短生命週期 HttpClient（遵循 FluentMonitor 零常駐原則）
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("FluentMonitor/1.1");

            // 1. 優先 /api/get 精準查詢（具備歌手與時長時命中率最高）
            if (!string.IsNullOrWhiteSpace(cleanTitle) && !string.IsNullOrWhiteSpace(artist) && durationSec >= 5)
            {
                try
                {
                    var q = new StringBuilder();
                    q.Append("track_name=").Append(Uri.EscapeDataString(cleanTitle));
                    q.Append("&artist_name=").Append(Uri.EscapeDataString(artist));
                    if (!string.IsNullOrWhiteSpace(album))
                        q.Append("&album_name=").Append(Uri.EscapeDataString(album));
                    q.Append("&duration=").Append((int)Math.Round(durationSec));

                    var ubGet = new UriBuilder("https", "lrclib.net", 443, "/api/get") { Query = q.ToString() };
                    using var resp = await http.GetAsync(ubGet.Uri, ct).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode)
                    {
                        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        var exact = ParseSingleLrclibObject(key, json);
                        if (exact != null && exact.Status != LyricsStatus.NotFound)
                            return exact;
                    }
                }
                catch (OperationCanceledException) { return LyricsState.Empty; }
                catch { }
            }

            // 2. 後備 /api/search 模糊查詢
            var queries = new List<(string Track, string By)>();
            if (!string.IsNullOrWhiteSpace(artist)) queries.Add((cleanTitle, artist));
            int dash = cleanTitle.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0) queries.Add((cleanTitle.Substring(dash + 3), cleanTitle.Substring(0, dash)));
            queries.Add((cleanTitle, ""));

            foreach (var (track, by) in queries)
            {
                if (ct.IsCancellationRequested) return LyricsState.Empty;
                if (string.IsNullOrWhiteSpace(track)) continue;

                var ub = new UriBuilder("https", "lrclib.net", 443, "/api/search")
                {
                    Query = string.IsNullOrWhiteSpace(by)
                        ? $"track_name={Uri.EscapeDataString(track)}"
                        : $"track_name={Uri.EscapeDataString(track)}&artist_name={Uri.EscapeDataString(by)}"
                };

                try
                {
                    using var resp = await http.GetAsync(ub.Uri, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) continue;
                    string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    var picked = ParseAndPickLrclib(key, json, durationSec);
                    if (picked != null && picked.Status != LyricsStatus.NotFound) return picked;
                }
                catch (OperationCanceledException) { return LyricsState.Empty; }
                catch (Exception ex)
                {
                    Logger.Warn($"LRCLIB 查詢失敗: {ex.Message}");
                }
            }

            return new LyricsState { Key = key, Status = LyricsStatus.NotFound, Origin = LyricsOrigin.None };
        }

        private static LyricsState ParseSingleLrclibObject(string key, string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
                return BuildFromLrclibElement(key, doc.RootElement);
            }
            catch { return null; }
        }

        private static LyricsState ParseAndPickLrclib(string key, string json, double durationSec)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

                JsonElement? best = null;
                double bestScore = double.MaxValue;

                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    string synced = el.TryGetProperty("syncedLyrics", out var sProp) && sProp.ValueKind == JsonValueKind.String ? sProp.GetString() : null;
                    string plain = el.TryGetProperty("plainLyrics", out var pProp) && pProp.ValueKind == JsonValueKind.String ? pProp.GetString() : null;
                    bool inst = el.TryGetProperty("instrumental", out var iProp) && iProp.ValueKind == JsonValueKind.True;
                    if (string.IsNullOrWhiteSpace(synced) && string.IsNullOrWhiteSpace(plain) && !inst) continue;

                    double dur = el.TryGetProperty("duration", out var dProp) && dProp.TryGetDouble(out double dv) ? dv : 0;
                    double diff = (durationSec > 0 && dur > 0) ? Math.Abs(dur - durationSec) : 0;
                    if (durationSec > 0 && dur > 0 && diff > 20) continue;

                    double score = diff + (string.IsNullOrWhiteSpace(synced) ? 30 : 0) + (inst ? 60 : 0);
                    if (score < bestScore) { bestScore = score; best = el; }
                }

                if (best == null) return null;
                return BuildFromLrclibElement(key, best.Value);
            }
            catch (Exception ex)
            {
                Logger.Warn($"LRCLIB JSON 解析失敗: {ex.Message}");
            }
            return null;
        }

        private static LyricsState BuildFromLrclibElement(string key, JsonElement b)
        {
            if (b.TryGetProperty("instrumental", out var ip) && ip.ValueKind == JsonValueKind.True)
                return new LyricsState { Key = key, Status = LyricsStatus.Instrumental, Origin = LyricsOrigin.Lrclib };

            string bestSynced = b.TryGetProperty("syncedLyrics", out var sp) && sp.ValueKind == JsonValueKind.String ? sp.GetString() : null;
            if (!string.IsNullOrWhiteSpace(bestSynced))
                return BuildStateFromRaw(key, bestSynced, isLocal: false, origin: LyricsOrigin.Lrclib);

            string bestPlain = b.TryGetProperty("plainLyrics", out var pp) && pp.ValueKind == JsonValueKind.String ? pp.GetString() : null;
            if (!string.IsNullOrWhiteSpace(bestPlain))
                return BuildStateFromRaw(key, bestPlain, isLocal: false, origin: LyricsOrigin.Lrclib);

            return null;
        }

        public static string CleanTrackTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return "";
            string t = title;
            int from = 0;
            while (from < t.Length)
            {
                int open = t.IndexOfAny(new[] { '(', '[' }, from);
                if (open < 0) break;
                char closeCh = t[open] == '(' ? ')' : ']';
                int close = t.IndexOf(closeCh, open);
                if (close < 0) break;
                string inside = t.Substring(open + 1, close - open - 1).ToLowerInvariant();
                bool junk = false;
                foreach (var j in TitleJunkTokens)
                {
                    if (inside.Contains(j, StringComparison.Ordinal)) { junk = true; break; }
                }
                if (junk) t = t.Remove(open, close - open + 1);
                else from = close + 1;
            }
            while (t.Contains("  ", StringComparison.Ordinal)) t = t.Replace("  ", " ", StringComparison.Ordinal);
            return t.Trim();
        }

        public static string LeadArtist(string artist)
        {
            if (string.IsNullOrWhiteSpace(artist)) return "";
            string[] cuts = { ",", " & ", " feat", " ft.", " x ", ";", " and " };
            string a = artist;
            foreach (var c in cuts)
            {
                int idx = a.IndexOf(c, StringComparison.OrdinalIgnoreCase);
                if (idx > 0) a = a.Substring(0, idx);
            }
            return a.Trim();
        }
    }
}
