using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace MusicBeePlugin
{
    /// <summary>
    /// 輕量 MusicBee 外掛（mb_FluentMonitorBridge.dll）：
    /// 透過 Named Pipe (\\.\pipe\FluentMonitor.MusicBee.v1) 零開埠即時推送：
    /// - 當前曲目資訊、精準本機檔案路徑、封面縮圖、內嵌／下載歌詞、毫秒進度與播放狀態
    /// - 以當前曲目為中心視窗化切片的「正在播放」清單（Now Playing Queue，支援大型清單）
    /// 並接收來自 FluentMonitor 的播放/暫停/上下首/進度跳轉/清單跳播指令。
    /// </summary>
    public partial class Plugin
    {
        private const string PipeName = "FluentMonitor.MusicBee.v1";
        private const int MaxQueueWindow = 200;
        private MusicBeeApiInterface _mbApi;
        private PluginInfo _about = new PluginInfo();

        private readonly object _clientSync = new object();
        private volatile bool _stopping;
        private Thread _serverThread;
        private Timer _posTimer;
        private NamedPipeServerStream _activePipe;
        private StreamWriter _activeWriter;
        private string _lastCoverKey = "";
        private string _lastQueueFingerprint = "";
        private int _timerTickCount;

        public PluginInfo Initialise(IntPtr apiInterfacePtr)
        {
            _mbApi = (MusicBeeApiInterface)Marshal.PtrToStructure(apiInterfacePtr, typeof(MusicBeeApiInterface));
            _about.PluginInfoVersion = PluginInfoVersion;
            _about.Name = "FluentMonitor Bridge";
            _about.Description = "Named Pipe bridge pushing Now Playing track, file path, cover, lyrics and playlist queue to FluentMonitor.";
            _about.Author = "FluentMonitor";
            _about.TargetApplication = "";
            _about.Type = PluginType.General;
            _about.VersionMajor = 1;
            _about.VersionMinor = 2;
            _about.Revision = 1;
            _about.MinInterfaceVersion = MinInterfaceVersion;
            _about.MinApiRevision = MinApiRevision;
            _about.ReceiveNotifications = (ReceiveNotificationFlags.PlayerEvents | ReceiveNotificationFlags.TagEvents | ReceiveNotificationFlags.DownloadEvents);
            _about.ConfigurationPanelHeight = 0;

            _stopping = false;
            _serverThread = new Thread(PipeServerLoop) { IsBackground = true, Name = "FluentMonitorBridgePipe" };
            _serverThread.Start();

            // 播放中每 500ms 校正一次毫秒進度；每 1.5s 以 O(1) 指紋偵測「正在播放」清單變動並自動同步
            _posTimer = new Timer(_ =>
            {
                if (_stopping || _activeWriter == null) return;
                try
                {
                    bool queueChanged = false;
                    if (++_timerTickCount % 3 == 0)
                    {
                        string fp = ComputeQueueFingerprint();
                        if (fp != _lastQueueFingerprint)
                        {
                            _lastQueueFingerprint = fp;
                            queueChanged = true;
                        }
                    }

                    if (queueChanged)
                    {
                        PushState(includeCover: false, includeQueue: true, includeLyrics: false);
                    }
                    else if (_mbApi.Player_GetPlayState() == PlayState.Playing)
                    {
                        PushState(includeCover: false, includeQueue: false, includeLyrics: false);
                    }
                }
                catch { }
            }, null, 1000, 500);

            return _about;
        }

        public bool Configure(IntPtr panelHandle) => false;

        public void SaveSettings() { }

        public void Close(PluginCloseReason reason)
        {
            _stopping = true;
            try { _posTimer?.Dispose(); } catch { }
            _posTimer = null;
            lock (_clientSync)
            {
                try { _activeWriter?.Dispose(); } catch { }
                _activeWriter = null;
                try { _activePipe?.Dispose(); } catch { }
                _activePipe = null;
            }
        }

        public void Uninstall() { }

        public void ReceiveNotification(string sourceFileUrl, NotificationType type)
        {
            if (_stopping) return;
            switch (type)
            {
                case NotificationType.PluginStartup:
                case NotificationType.TrackChanged:
                    PushState(includeCover: true, includeQueue: true, includeLyrics: true);
                    break;
                case NotificationType.NowPlayingListChanged:
                case NotificationType.NowPlayingListEnded:
                case NotificationType.AutoDjStarted:
                case NotificationType.AutoDjStopped:
                    _lastQueueFingerprint = ComputeQueueFingerprint();
                    PushState(includeCover: false, includeQueue: true, includeLyrics: false);
                    break;
                case NotificationType.NowPlayingArtworkReady:
                    PushState(includeCover: true, includeQueue: false, includeLyrics: false);
                    break;
                case NotificationType.NowPlayingLyricsReady:
                    PushState(includeCover: false, includeQueue: false, includeLyrics: true);
                    break;
                case NotificationType.PlayStateChanged:
                    PushState(includeCover: false, includeQueue: false, includeLyrics: false);
                    break;
            }
        }

        private void PipeServerLoop()
        {
            while (!_stopping)
            {
                NamedPipeServerStream pipe = null;
                try
                {
                    // 允許一般權限的 MusicBee 與系統管理員權限的 FluentMonitor 互通
                    var ps = new PipeSecurity();
                    ps.AddAccessRule(new PipeAccessRule(
                        new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                        PipeAccessRights.ReadWrite,
                        AccessControlType.Allow));
                    ps.AddAccessRule(new PipeAccessRule(
                        new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                        PipeAccessRights.FullControl,
                        AccessControlType.Allow));

                    pipe = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        4096,
                        65536,
                        ps);

                    lock (_clientSync) _activePipe = pipe;

                    var ar = pipe.BeginWaitForConnection(null, null);
                    while (!_stopping && !ar.AsyncWaitHandle.WaitOne(250)) { }
                    if (_stopping) break;
                    pipe.EndWaitForConnection(ar);

                    var writer = new StreamWriter(pipe, new UTF8Encoding(false), 16384, leaveOpen: true) { AutoFlush = true };
                    lock (_clientSync) _activeWriter = writer;

                    _lastCoverKey = "";
                    PushState(includeCover: true, includeQueue: true, includeLyrics: true);

                    using (var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true))
                    {
                        while (!_stopping && pipe.IsConnected)
                        {
                            string line = reader.ReadLine();
                            if (line == null) break;
                            HandleCommand(line);
                        }
                    }
                }
                catch
                {
                    if (!_stopping) Thread.Sleep(500);
                }
                finally
                {
                    lock (_clientSync)
                    {
                        try { _activeWriter?.Dispose(); } catch { }
                        _activeWriter = null;
                        if (ReferenceEquals(_activePipe, pipe)) _activePipe = null;
                    }
                    try { pipe?.Dispose(); } catch { }
                }
            }
        }

        private void HandleCommand(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            string cmd = ExtractJsonString(line, "cmd");
            long arg = ExtractJsonLong(line, "arg");
            try
            {
                switch (cmd)
                {
                    case "sync":
                        _lastCoverKey = "";
                        _lastQueueFingerprint = ComputeQueueFingerprint();
                        PushState(includeCover: true, includeQueue: true, includeLyrics: true);
                        break;
                    case "syncQueue":
                        _lastQueueFingerprint = ComputeQueueFingerprint();
                        PushState(includeCover: false, includeQueue: true, includeLyrics: false);
                        break;
                    case "playpause":
                        _mbApi.Player_PlayPause();
                        PushState(includeCover: false, includeQueue: false, includeLyrics: false);
                        break;
                    case "next":
                        _mbApi.Player_PlayNextTrack();
                        break;
                    case "prev":
                        _mbApi.Player_PlayPreviousTrack();
                        break;
                    case "seek":
                        _mbApi.Player_SetPosition((int)Math.Max(0, arg));
                        PushState(includeCover: false, includeQueue: false, includeLyrics: false);
                        break;
                    case "playIndex":
                        if (arg >= 0)
                        {
                            string fileUrl = _mbApi.NowPlayingList_GetListFileUrl != null
                                ? _mbApi.NowPlayingList_GetListFileUrl((int)arg)
                                : null;
                            if (!string.IsNullOrEmpty(fileUrl))
                            {
                                _mbApi.NowPlayingList_PlayNow(fileUrl);
                                _lastQueueFingerprint = ComputeQueueFingerprint();
                                PushState(includeCover: true, includeQueue: true, includeLyrics: true);
                            }
                        }
                        break;
                }
            }
            catch { }
        }

        private string ComputeQueueFingerprint()
        {
            try
            {
                int cur = _mbApi.NowPlayingList_GetCurrentIndex();
                string u0 = _mbApi.NowPlayingList_GetListFileUrl != null ? (_mbApi.NowPlayingList_GetListFileUrl(0) ?? "") : "";
                string uc = (cur >= 0 && _mbApi.NowPlayingList_GetListFileUrl != null) ? (_mbApi.NowPlayingList_GetListFileUrl(cur) ?? "") : "";
                string un = (cur >= 0 && _mbApi.NowPlayingList_GetListFileUrl != null) ? (_mbApi.NowPlayingList_GetListFileUrl(cur + 1) ?? "") : "";
                return cur + "|" + u0 + "|" + uc + "|" + un;
            }
            catch { return ""; }
        }

        private string TryGetArtworkPath()
        {
            try
            {
                if (_mbApi.NowPlaying_GetArtworkUrl != null)
                {
                    string u = _mbApi.NowPlaying_GetArtworkUrl();
                    if (!string.IsNullOrEmpty(u) && File.Exists(u)) return u;
                }
                if (_mbApi.NowPlaying_GetDownloadedArtworkUrl != null)
                {
                    string u = _mbApi.NowPlaying_GetDownloadedArtworkUrl();
                    if (!string.IsNullOrEmpty(u) && File.Exists(u)) return u;
                }
            }
            catch { }
            return "";
        }

        private string ReadMusicBeeLyrics()
        {
            try
            {
                if (_mbApi.NowPlaying_GetLyrics != null)
                {
                    string lyr = _mbApi.NowPlaying_GetLyrics();
                    if (!string.IsNullOrWhiteSpace(lyr)) return lyr;
                }
                if (_mbApi.NowPlaying_GetDownloadedLyrics != null)
                {
                    string dl = _mbApi.NowPlaying_GetDownloadedLyrics();
                    if (!string.IsNullOrWhiteSpace(dl)) return dl;
                }
            }
            catch { }
            return "";
        }

        private void PushState(bool includeCover, bool includeQueue, bool includeLyrics)
        {
            StreamWriter writer;
            lock (_clientSync) writer = _activeWriter;
            if (writer == null) return;

            try
            {
                var playState = _mbApi.Player_GetPlayState();
                string fileUrl = _mbApi.NowPlaying_GetFileUrl() ?? "";
                bool hasMedia = !string.IsNullOrEmpty(fileUrl) && playState != PlayState.Undefined;
                bool isPlaying = playState == PlayState.Playing;

                string title = hasMedia ? (_mbApi.NowPlaying_GetFileTag(MetaDataType.TrackTitle) ?? "") : "";
                if (hasMedia && string.IsNullOrEmpty(title)) title = Path.GetFileNameWithoutExtension(fileUrl) ?? "";
                string artist = hasMedia ? (_mbApi.NowPlaying_GetFileTag(MetaDataType.Artist) ?? "") : "";
                string album = hasMedia ? (_mbApi.NowPlaying_GetFileTag(MetaDataType.Album) ?? "") : "";
                int posMs = hasMedia ? Math.Max(0, _mbApi.Player_GetPosition()) : 0;
                int durMs = hasMedia ? Math.Max(0, _mbApi.NowPlaying_GetDuration()) : 0;
                int queueIdx = hasMedia ? _mbApi.NowPlayingList_GetCurrentIndex() : -1;

                string coverKey = hasMedia ? (album + "|" + artist + "|" + fileUrl) : "";
                string coverB64 = "";
                string artworkPath = "";
                if (hasMedia && (includeCover || coverKey != _lastCoverKey))
                {
                    artworkPath = TryGetArtworkPath();
                    string art = _mbApi.NowPlaying_GetArtwork();
                    if (!string.IsNullOrEmpty(art))
                    {
                        coverB64 = art;
                        _lastCoverKey = coverKey;
                    }
                    else if (!string.IsNullOrEmpty(artworkPath))
                    {
                        _lastCoverKey = coverKey;
                    }
                }

                string embeddedLyrics = hasMedia && includeLyrics ? ReadMusicBeeLyrics() : "";

                var sb = new StringBuilder(includeQueue ? 8192 : 512);
                sb.Append("{\"type\":\"state\"");
                sb.Append(",\"hasMedia\":").Append(hasMedia ? "true" : "false");
                sb.Append(",\"isPlaying\":").Append(isPlaying ? "true" : "false");
                sb.Append(",\"title\":\"").Append(EscapeJson(title)).Append('"');
                sb.Append(",\"artist\":\"").Append(EscapeJson(artist)).Append('"');
                sb.Append(",\"album\":\"").Append(EscapeJson(album)).Append('"');
                sb.Append(",\"filePath\":\"").Append(EscapeJson(fileUrl)).Append('"');
                sb.Append(",\"positionMs\":").Append(posMs);
                sb.Append(",\"durationMs\":").Append(durMs);
                sb.Append(",\"queueIndex\":").Append(queueIdx);
                sb.Append(",\"coverKey\":\"").Append(EscapeJson(coverKey)).Append('"');
                sb.Append(",\"hasQueue\":").Append(includeQueue ? "true" : "false");
                sb.Append(",\"hasLyrics\":").Append(includeLyrics ? "true" : "false");

                if (!string.IsNullOrEmpty(coverB64))
                    sb.Append(",\"coverBase64\":\"").Append(EscapeJson(coverB64)).Append('"');

                if (!string.IsNullOrEmpty(artworkPath))
                    sb.Append(",\"artworkPath\":\"").Append(EscapeJson(artworkPath)).Append('"');

                if (includeLyrics)
                    sb.Append(",\"embeddedLyrics\":\"").Append(EscapeJson(embeddedLyrics)).Append('"');

                if (includeQueue)
                {
                    string[] files = null;
                    int total = 0;
                    sb.Append(",\"queue\":[");
                    bool ok = false;
                    // 優先使用 NowPlayingList_GetListFileUrl(i) 依序讀取真正的即時「正在播放」清單順序
                    // （與 NowPlayingList_GetCurrentIndex() 100% 一致；NowPlayingList_QueryFilesEx("") 在部分版本會回傳未依即時佇列排序的清單）
                    if (_mbApi.NowPlayingList_GetListFileUrl != null)
                    {
                        try
                        {
                            int maxScan = Math.Max(4000, queueIdx + MaxQueueWindow + 50);
                            var list = new System.Collections.Generic.List<string>(256);
                            for (int idx = 0; idx < maxScan; idx++)
                            {
                                string u = _mbApi.NowPlayingList_GetListFileUrl(idx);
                                if (string.IsNullOrEmpty(u)) break;
                                list.Add(u);
                            }
                            if (list.Count > 0)
                            {
                                files = list.ToArray();
                                ok = true;
                            }
                        }
                        catch { ok = false; }
                    }
                    if (!ok)
                    {
                        try { ok = _mbApi.NowPlayingList_QueryFilesEx != null && _mbApi.NowPlayingList_QueryFilesEx("", out files) && files != null; } catch { ok = false; }
                    }

                    if (ok && files != null)
                    {
                        total = files.Length;
                        int start = 0;
                        if (total > MaxQueueWindow && queueIdx >= 0)
                        {
                            start = Math.Max(0, Math.Min(queueIdx - 50, total - MaxQueueWindow));
                        }
                        int end = Math.Min(total, start + MaxQueueWindow);
                        for (int i = start; i < end; i++)
                        {
                            if (i > start) sb.Append(',');
                            string f = files[i] ?? "";
                            string qt = _mbApi.NowPlayingList_GetFileTag != null ? _mbApi.NowPlayingList_GetFileTag(i, MetaDataType.TrackTitle) : null;
                            if (string.IsNullOrEmpty(qt)) qt = _mbApi.Library_GetFileTag(f, MetaDataType.TrackTitle);
                            if (string.IsNullOrEmpty(qt)) qt = Path.GetFileNameWithoutExtension(f) ?? "";
                            string qa = _mbApi.NowPlayingList_GetFileTag != null ? _mbApi.NowPlayingList_GetFileTag(i, MetaDataType.Artist) : null;
                            if (string.IsNullOrEmpty(qa)) qa = _mbApi.Library_GetFileTag(f, MetaDataType.Artist) ?? "";
                            string qal = _mbApi.NowPlayingList_GetFileTag != null ? _mbApi.NowPlayingList_GetFileTag(i, MetaDataType.Album) : null;
                            if (string.IsNullOrEmpty(qal)) qal = _mbApi.Library_GetFileTag(f, MetaDataType.Album) ?? "";
                            sb.Append("{\"index\":").Append(i)
                              .Append(",\"title\":\"").Append(EscapeJson(qt)).Append('"')
                              .Append(",\"artist\":\"").Append(EscapeJson(qa)).Append('"')
                              .Append(",\"album\":\"").Append(EscapeJson(qal)).Append('"')
                              .Append(",\"filePath\":\"").Append(EscapeJson(f)).Append("\"}");
                        }
                    }
                    sb.Append(']');
                    sb.Append(",\"queueTotal\":").Append(total);
                }

                sb.Append('}');

                lock (_clientSync)
                {
                    _activeWriter?.WriteLine(sb.ToString());
                }
            }
            catch { }
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.AppendFormat("\\u{0:x4}", (int)c);
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private static string ExtractJsonString(string json, string key)
        {
            string token = "\"" + key + "\":\"";
            int idx = json.IndexOf(token, StringComparison.Ordinal);
            if (idx < 0) return "";
            int start = idx + token.Length;
            int end = json.IndexOf('"', start);
            return end > start ? json.Substring(start, end - start) : "";
        }

        private static long ExtractJsonLong(string json, string key)
        {
            string token = "\"" + key + "\":";
            int idx = json.IndexOf(token, StringComparison.Ordinal);
            if (idx < 0) return 0;
            int start = idx + token.Length;
            while (start < json.Length && json[start] == ' ') start++;
            int end = start;
            if (end < json.Length && json[end] == '-') end++;
            while (end < json.Length && char.IsDigit(json[end])) end++;
            long v;
            return long.TryParse(json.Substring(start, end - start), out v) ? v : 0;
        }
    }
}
