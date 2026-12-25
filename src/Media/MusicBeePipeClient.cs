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
        private volatile bool _spectrumRequested;

        // 跨增量狀態包保留快取（只在連線中斷或收到新完整欄位時刷新）
        private byte[] _lastCoverBytes;
        private string _lastCoverKey = "";
        private string _lastArtworkPath = "";
        private IReadOnlyList<MediaQueueItem> _lastQueue = Array.Empty<MediaQueueItem>();
        private int _lastQueueTotal;
        private long _queueVersion;
        private string _lastEmbeddedLyrics = "";
        private string _lastTrackPath = "";

        // 可重用頻譜解碼緩衝區（零每幀堆積配置，對齊 MusicBee 4096-sample FFT 最大 4096 floats）
        private byte[] _spectrumByteBuf = new byte[4096 * 4];
        private float[] _spectrumFloatBuf = new float[4096];

        public bool IsConnected => _connected;
        public event Action<MediaSnapshot> SnapshotReceived;
        public event Action<float[], int, uint> SpectrumReceived;
        public event Action<float[], int, uint> PcmReceived;
        public event Action Connected;
        public event Action Disconnected;
        private int _pcmRxLogged;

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

        // 診斷計數（避免每幀洗版）
        private int _spectrumRxLogged;
        private int _stateRxLogged;

        public void SetSpectrumStreaming(bool enabled)
        {
            bool changed = _spectrumRequested != enabled;
            _spectrumRequested = enabled;
            if (changed && _connected)
            {
                // arg=2 請求 v1.5.0 零配置二進位 PCM 訊框；舊版 v1.4.0 外掛判斷 arg!=0 仍自動回退 JSON
                SendCommand("spectrum", enabled ? 2 : 0);
                Logger.Info($"MusicBeePipeClient 已傳送 spectrum={(enabled ? 2 : 0)}");
            }
        }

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

                    var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
                    lock (_writeSync) _writer = writer;
                    Connected?.Invoke();

                    // 連線後立即請求一次完整狀態、內嵌歌詞與播放清單
                    Interlocked.Exchange(ref _spectrumRxLogged, 0);
                    Interlocked.Exchange(ref _stateRxLogged, 0);
                    SendCommand("sync");
                    if (_spectrumRequested)
                    {
                        SendCommand("spectrum", 2);
                        Logger.Info("MusicBeePipeClient 連線後自動傳送 spectrum=2");
                    }

                    // 統一位元組緩衝讀取器：首字節 0x01 = v1.5.0 零配置二進位 PCM 訊框，
                    // 首字節 '{'（文字行）= JSON 控制／狀態包（完全向下相容 v1.4.0 外掛）。
                    byte[] rxBuf = new byte[65536];
                    int rxLen = 0;
                    while (!ct.IsCancellationRequested && pipe.IsConnected)
                    {
                        if (rxLen == rxBuf.Length)
                        {
                            if (rxBuf.Length >= 4 * 1024 * 1024)
                            {
                                rxLen = 0;
                                break;
                            }
                            Array.Resize(ref rxBuf, rxBuf.Length * 2);
                        }

                        int n = await pipe.ReadAsync(rxBuf, rxLen, rxBuf.Length - rxLen, ct).ConfigureAwait(false);
                        if (n <= 0) break;
                        rxLen += n;

                        int consumed = ProcessPipeBuffer(rxBuf, rxLen);
                        if (consumed > 0)
                        {
                            int remain = rxLen - consumed;
                            if (remain > 0) Buffer.BlockCopy(rxBuf, consumed, rxBuf, 0, remain);
                            rxLen = remain;
                        }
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

        private const byte BinaryPcmMagic = 0x01;
        private const int BinaryPcmHeaderBytes = 8;

        private int ProcessPipeBuffer(byte[] buf, int len)
        {
            int pos = 0;
            while (pos < len)
            {
                byte first = buf[pos];
                if (first == BinaryPcmMagic)
                {
                    if (len - pos < BinaryPcmHeaderBytes) break;
                    byte ver = buf[pos + 1];
                    int count = buf[pos + 2] | (buf[pos + 3] << 8);
                    uint sr = (uint)(buf[pos + 4] | (buf[pos + 5] << 8) | (buf[pos + 6] << 16) | (buf[pos + 7] << 24));
                    if (ver != 1 || count <= 0 || count > 8192)
                    {
                        pos++;
                        continue;
                    }
                    int frameBytes = BinaryPcmHeaderBytes + count * 4;
                    if (len - pos < frameBytes) break;

                    HandleBinaryPcmFrame(buf, pos + BinaryPcmHeaderBytes, count, sr);
                    pos += frameBytes;
                }
                else if (first == (byte)'\r' || first == (byte)'\n')
                {
                    pos++;
                }
                else
                {
                    int nl = Array.IndexOf(buf, (byte)'\n', pos, len - pos);
                    if (nl < 0) break;
                    int lineLen = nl - pos;
                    if (lineLen > 0 && buf[pos + lineLen - 1] == (byte)'\r') lineLen--;
                    if (lineLen > 0)
                    {
                        string line = Encoding.UTF8.GetString(buf, pos, lineLen);
                        HandleMessage(line);
                    }
                    pos = nl + 1;
                }
            }
            return pos;
        }

        private void HandleBinaryPcmFrame(byte[] buf, int payloadOffset, int count, uint sampleRate)
        {
            var handler = PcmReceived;
            if (handler == null || count <= 0) return;
            uint sr = Math.Clamp(sampleRate, 8000u, 384000u);
            if (count > _spectrumFloatBuf.Length)
                _spectrumFloatBuf = new float[Math.Max(count, _spectrumFloatBuf.Length * 2)];
            Buffer.BlockCopy(buf, payloadOffset, _spectrumFloatBuf, 0, count * 4);
            if (Interlocked.Exchange(ref _pcmRxLogged, 1) == 0)
                Logger.Info($"MusicBeePipeClient 收到首幀二進位 BASS PCM：samples={count} sr={sr}");
            handler(_spectrumFloatBuf, count, sr);
        }

        private void HandleMessage(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var tProp)) return;
                string msgType = tProp.GetString();
                if (msgType == "pcm")
                {
                    HandlePcmMessage(root);
                    return;
                }
                if (msgType == "spectrum")
                {
                    HandleSpectrumMessage(root);
                    return;
                }
                if (msgType == "spectrum_diag")
                {
                    Logger.Info($"MusicBee 外掛頻譜診斷 (v{GetStr(root, "ver")}): {GetStr(root, "msg")}");
                    return;
                }
                if (msgType != "state") return;

                bool hasMedia = root.TryGetProperty("hasMedia", out var hm) && hm.ValueKind == JsonValueKind.True;
                bool isPlaying = root.TryGetProperty("isPlaying", out var ip) && ip.ValueKind == JsonValueKind.True;
                string title = GetStr(root, "title");
                if (Interlocked.Exchange(ref _stateRxLogged, 1) == 0)
                {
                    string pv = GetStr(root, "pluginVer");
                    Logger.Info($"MusicBeePipeClient 收到首包狀態：pluginVer={(string.IsNullOrEmpty(pv) ? "(舊版無版本欄)" : pv)} hasMedia={hasMedia} isPlaying={isPlaying} len={json.Length}");
                }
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

        private void HandlePcmMessage(JsonElement root)
        {
            var handler = PcmReceived;
            if (handler == null) return;
            string b64 = GetStr(root, "d");
            if (string.IsNullOrEmpty(b64)) return;
            int declared = (int)GetLong(root, "n", 0);
            uint sr = (uint)Math.Clamp(GetLong(root, "sr", 44100), 8000, 384000);

            int maxBytes = (b64.Length * 3) / 4 + 4;
            if (maxBytes > _spectrumByteBuf.Length)
                _spectrumByteBuf = new byte[Math.Max(maxBytes, _spectrumByteBuf.Length * 2)];

            if (!Convert.TryFromBase64String(b64, _spectrumByteBuf, out int byteLen) || byteLen < 4)
                return;

            int count = byteLen / 4;
            if (declared > 0 && declared < count) count = declared;
            if (count > _spectrumFloatBuf.Length)
                _spectrumFloatBuf = new float[Math.Max(count, _spectrumFloatBuf.Length * 2)];

            Buffer.BlockCopy(_spectrumByteBuf, 0, _spectrumFloatBuf, 0, count * 4);
            if (Interlocked.Exchange(ref _pcmRxLogged, 1) == 0)
            {
                float pk = 0f;
                float sumSq = 0f;
                for (int i = 0; i < count; i++)
                {
                    float v = _spectrumFloatBuf[i];
                    float a = MathF.Abs(v);
                    if (a > pk) pk = a;
                    sumSq += v * v;
                }
                float rms = count > 0 ? MathF.Sqrt(sumSq / count) : 0f;
                Logger.Info($"MusicBeePipeClient 收到首幀 BASS PCM：samples={count} sr={sr} peak={pk:F4} rms={rms:F4}");
            }
            handler(_spectrumFloatBuf, count, sr);
        }

        private void HandleSpectrumMessage(JsonElement root)
        {
            var handler = SpectrumReceived;
            if (handler == null) return;
            string b64 = GetStr(root, "d");
            if (string.IsNullOrEmpty(b64)) return;
            int declaredBins = (int)GetLong(root, "n", 0);
            uint sr = (uint)Math.Clamp(GetLong(root, "sr", 44100), 8000, 384000);

            int maxBytes = (b64.Length * 3) / 4 + 4;
            if (maxBytes > _spectrumByteBuf.Length)
                _spectrumByteBuf = new byte[Math.Max(maxBytes, _spectrumByteBuf.Length * 2)];

            if (!Convert.TryFromBase64String(b64, _spectrumByteBuf, out int byteLen) || byteLen < 4)
                return;

            int count = byteLen / 4;
            if (declaredBins > 0 && declaredBins < count) count = declaredBins;
            if (count > _spectrumFloatBuf.Length)
                _spectrumFloatBuf = new float[Math.Max(count, _spectrumFloatBuf.Length * 2)];

            Buffer.BlockCopy(_spectrumByteBuf, 0, _spectrumFloatBuf, 0, count * 4);
            if (_spectrumRxLogged < 2)
            {
                float maxMag = 0f;
                int lastNz = -1;
                for (int i = 0; i < count; i++)
                {
                    float v = _spectrumFloatBuf[i];
                    if (v > 1e-7f) lastNz = i;
                    if (v > maxMag) maxMag = v;
                }
                if (_spectrumRxLogged == 0)
                {
                    _spectrumRxLogged = 1;
                    Logger.Info($"MusicBeePipeClient 收到首幀頻譜：bins={count} sr={sr} lastNz={lastNz} maxMag={maxMag:F6}");
                }
                else if (maxMag >= 0.005f)
                {
                    _spectrumRxLogged = 2;
                    int[] edges = { 0, 16, 64, 128, 256, 512, 1024, 2048, count };
                    var sb = new StringBuilder(128);
                    for (int s = 0; s < edges.Length - 1; s++)
                    {
                        int a = Math.Min(edges[s], count);
                        int b = Math.Min(edges[s + 1], count);
                        if (a >= b) break;
                        float segMax = 0f;
                        for (int i = a; i < b; i++)
                            if (_spectrumFloatBuf[i] > segMax) segMax = _spectrumFloatBuf[i];
                        sb.Append($" [{a}-{b - 1}]={segMax:F4}");
                    }
                    Logger.Info($"MusicBeePipeClient 頻譜分布：bins={count} sr={sr} lastNz={lastNz} maxMag={maxMag:F4}{sb}");
                }
            }
            handler(_spectrumFloatBuf, count, sr);
        }

        private static string GetStr(JsonElement el, string name) =>
            el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";

        private static long GetLong(JsonElement el, string name, long def = 0) =>
            el.TryGetProperty(name, out var p) && p.TryGetInt64(out long v) ? v : def;
    }
}
