using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FluentMonitor
{
    /// <summary>
    /// 輕量 MusicBee Named Pipe 客戶端（<c>\\.\pipe\FluentMonitor.MusicBee.v1</c>）。
    /// 零開埠、低延遲；未執行 MusicBee 時以溫和退避等待，幾乎零 CPU/RAM 佔用。
    /// 具備增量快取：500ms 進度校正包不含 <c>queue</c>／<c>embeddedLyrics</c> 時自動保留上次完整狀態，
    /// 絕不會清空播放清單。
    /// </summary>
    internal sealed class MusicBeePipeClient : IDisposable
    {
        public const string PipeName = "FluentMonitor.MusicBee.v1";

        private readonly object _writeSync = new object();
        private CancellationTokenSource _cts;
        private Task _loopTask;
        private StreamWriter _writer;
        private volatile bool _connected;

        // 跨增量狀態包保留快取（只在連線中斷或收到新完整欄位時刷新）
        private byte[] _lastCoverBytes;
        private string _lastCoverKey = "";
        private string _lastArtworkPath = "";
        private IReadOnlyList<MediaQueueItem> _lastQueue = Array.Empty<MediaQueueItem>();
        private int _lastQueueTotal;
        private long _queueVersion;
        private string _lastEmbeddedLyrics = "";
        private string _lastTrackPath = "";

        public bool IsConnected => _connected;
        public event Action<MediaSnapshot> SnapshotReceived;
        public event Action Connected;
        public event Action Disconnected;

        public void Start()
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
            _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
        }

        public void Stop()
        {
            var cts = Interlocked.Exchange(ref _cts, null);
            if (cts == null) return;
            try { cts.Cancel(); } catch { }
            lock (_writeSync)
            {
                try { _writer?.Dispose(); } catch { }
                _writer = null;
            }
            _connected = false;
            ResetCachedState();
            try { _loopTask?.Wait(800); } catch { }
            cts.Dispose();
        }

        public void Dispose() => Stop();

        public void SendCommand(string cmd, long arg = 0)
        {
            if (!_connected) return;
            string line = JsonSerializer.Serialize(new { cmd, arg });
            lock (_writeSync)
            {
                try
                {
                    _writer?.WriteLine(line);
                    _writer?.Flush();
                }
                catch { }
            }
        }

        private void ResetCachedState()
        {
            _lastCoverBytes = null;
            _lastCoverKey = "";
            _lastArtworkPath = "";
            _lastQueue = Array.Empty<MediaQueueItem>();
            _lastQueueTotal = 0;
            Interlocked.Increment(ref _queueVersion);
            _lastEmbeddedLyrics = "";
            _lastTrackPath = "";
        }

        private async Task RunLoopAsync(CancellationToken ct)
        {
            int backoffMs = 1500;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                    await pipe.ConnectAsync(1200, ct).ConfigureAwait(false);
                    backoffMs = 1500;
                    ResetCachedState();
                    _connected = true;
                    Logger.Info("MusicBeePipeClient 已連線至 MusicBee 外掛");

                    using var reader = new StreamReader(pipe, Encoding.UTF8, false, 8192, leaveOpen: true);
                    var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
                    lock (_writeSync) _writer = writer;
                    Connected?.Invoke();

                    // 連線後立即請求一次完整狀態、內嵌歌詞與播放清單
                    SendCommand("sync");

                    while (!ct.IsCancellationRequested && pipe.IsConnected)
                    {
                        string line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        if (line == null) break;
                        if (line.Length == 0) continue;
                        HandleMessage(line);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (TimeoutException)
                {
                    // MusicBee 未啟動，靜默等待
                }
                catch (Exception ex)
                {
                    if (_connected) Logger.Warn($"MusicBeePipeClient 中斷: {ex.Message}");
                }
                finally
                {
                    bool wasConnected = _connected;
                    _connected = false;
                    lock (_writeSync)
                    {
                        try { _writer?.Dispose(); } catch { }
                        _writer = null;
                    }
                    ResetCachedState();
                    if (wasConnected) Disconnected?.Invoke();
                }

                try { await Task.Delay(backoffMs, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                backoffMs = Math.Min(backoffMs + 500, 4000);
            }
        }

        private void HandleMessage(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var tProp) || tProp.GetString() != "state") return;

                bool hasMedia = root.TryGetProperty("hasMedia", out var hm) && hm.ValueKind == JsonValueKind.True;
                bool isPlaying = root.TryGetProperty("isPlaying", out var ip) && ip.ValueKind == JsonValueKind.True;
                string title = GetStr(root, "title");
                string artist = GetStr(root, "artist");
                string album = GetStr(root, "album");
                string filePath = GetStr(root, "filePath");
                long posMs = GetLong(root, "positionMs");
                long durMs = GetLong(root, "durationMs");
                int queueIndex = (int)GetLong(root, "queueIndex", -1);
                string coverKey = GetStr(root, "coverKey");
                string coverB64 = GetStr(root, "coverBase64");
                string artworkPath = GetStr(root, "artworkPath");
                if (!string.IsNullOrEmpty(artworkPath))
                    _lastArtworkPath = artworkPath;
                else if (string.IsNullOrEmpty(coverKey) || coverKey != _lastCoverKey)
                    _lastArtworkPath = "";

                byte[] coverBytes = _lastCoverBytes;
                if (!string.IsNullOrEmpty(coverB64))
                {
                    try
                    {
                        coverBytes = Convert.FromBase64String(coverB64);
                        _lastCoverBytes = coverBytes;
                        _lastCoverKey = coverKey;
                    }
                    catch { }
                }
                else if (string.IsNullOrEmpty(coverKey))
                {
                    coverBytes = null;
                    _lastCoverBytes = null;
                    _lastCoverKey = "";
                }
                else if (coverKey != _lastCoverKey)
                {
                    coverBytes = null;
                }

                // 僅在狀態包含 queue 陣列（或顯式 hasQueue=true）時更新清單；純進度推送保留既有清單
                bool hasQueueProp = root.TryGetProperty("queue", out var qArr) && qArr.ValueKind == JsonValueKind.Array;
                bool hasQueueFlag = !root.TryGetProperty("hasQueue", out var hq) || hq.ValueKind == JsonValueKind.True;
                if (hasQueueProp && hasQueueFlag)
                {
                    var queue = new List<MediaQueueItem>();
                    int idx = 0;
                    foreach (var el in qArr.EnumerateArray())
                    {
                        queue.Add(new MediaQueueItem
                        {
                            Index = (int)GetLong(el, "index", idx),
                            Title = GetStr(el, "title"),
                            Artist = GetStr(el, "artist"),
                            Album = GetStr(el, "album"),
                            DurationMs = (int)GetLong(el, "durationMs"),
                            FilePath = GetStr(el, "filePath"),
                        });
                        idx++;
                    }
                    _lastQueue = queue;
                    _lastQueueTotal = (int)GetLong(root, "queueTotal", queue.Count);
                    Interlocked.Increment(ref _queueVersion);
                }

                // 內嵌歌詞增量保留：切歌時清舊值，僅當 hasLyrics=true 時刷新
                if (!string.Equals(filePath, _lastTrackPath, StringComparison.OrdinalIgnoreCase))
                {
                    _lastTrackPath = filePath;
                    _lastEmbeddedLyrics = "";
                }
                if (root.TryGetProperty("hasLyrics", out var hl) && hl.ValueKind == JsonValueKind.True)
                {
                    _lastEmbeddedLyrics = GetStr(root, "embeddedLyrics");
                }

                var snap = new MediaSnapshot
                {
                    HasMedia = hasMedia,
                    IsPlaying = isPlaying,
                    SourceKind = MediaSourceKind.MusicBee,
                    SessionId = "musicbee",
                    SourceApp = "MusicBee",
                    SourceDisplayName = "MusicBee",
                    Title = title,
                    Artist = artist,
                    Album = album,
                    FilePath = filePath,
                    EmbeddedLyrics = _lastEmbeddedLyrics,
                    PositionMs = posMs,
                    DurationMs = durMs,
                    PositionTimestampTicks = Stopwatch.GetTimestamp(),
                    PositionTimestampUtc = DateTime.UtcNow,
                    CoverArtBytes = coverBytes,
                    CoverArtKey = coverKey,
                    ArtworkPath = _lastArtworkPath,
                    MusicBeeConnected = true,
                    Queue = _lastQueue,
                    QueueIndex = queueIndex,
                    QueueTotal = Math.Max(_lastQueueTotal, _lastQueue.Count),
                    QueueVersion = Volatile.Read(ref _queueVersion),
                };
                SnapshotReceived?.Invoke(snap);
            }
            catch (Exception ex)
            {
                Logger.Warn($"MusicBeePipeClient 解析訊息失敗: {ex.Message}");
            }
        }

        private static string GetStr(JsonElement el, string name) =>
            el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";

        private static long GetLong(JsonElement el, string name, long def = 0) =>
            el.TryGetProperty(name, out var p) && p.TryGetInt64(out long v) ? v : def;
    }
}
