using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using DirectN;

namespace FluentMonitor
{
    /// <summary>
    /// 多模式 WASAPI 音訊擷取引擎（專用 MTA 執行緒）：
    /// <list type="bullet">
    /// <item><b>All</b>：擷取選定（或系統預設）播放端點完整系統混音。</item>
    /// <item><b>Whitelist / FollowMediaPlayer</b>：在 Win11 優先透過原生 <c>VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK</c>
    /// 對所有符合名單的根行程樹建立獨立隔離擷取並即時混音，徹底過濾遊戲與系統提示音。</item>
    /// <item><b>Blacklist</b>：單一排除目標時使用原生 <c>EXCLUDE_TARGET_PROCESS_TREE</c>；多目標時對非黑名單活躍會話以 <c>INCLUDE</c> 並行隔離混音。</item>
    /// <item><b>自動降級</b>：若舊版系統不支援 Process Loopback，自動降級為裝置 Loopback + <c>IAudioSessionManager2</c> / <c>IAudioMeterInformation</c> 峰值門控。</item>
    /// </list>
    /// </summary>
    internal sealed class AudioCaptureEngine : IDisposable
    {
        private const int MaxProcessStreams = 8;
        private const int ReconcileIntervalMs = 3000;
        private const int ReconcileEmptyIntervalMs = 1000;
        private const long ExternalFftStaleMs = 260;
        private const long WasapiGraceMs = 220;
        private const long ExclusiveFallbackDelayMs = 600;

        private readonly AudioSpectrumAnalyzer _analyzer;
        private readonly object _stateLock = new object();
        private readonly object _extFftLock = new object();
        private readonly ManualResetEvent _stopEvent = new ManualResetEvent(false);
        private readonly AutoResetEvent _wakeEvent = new AutoResetEvent(false);

        private Thread _thread;
        private volatile bool _running;
        private volatile bool _deviceChanged;
        private volatile bool _configChanged;
        private volatile bool _processLoopbackUnsupported;

        private AudioVizConfig _config = new AudioVizConfig();
        private volatile string _followedMediaApp = "";
        private volatile bool _followedMediaPlaying;
        private volatile bool _extMusicBeeDemanded;

        /// <summary>僅於 MusicBee 正在播放但 WASAPI Loopback 無聲（獨佔模式／ASIO）時通知控制器開啟橋接 PCM 推流。</summary>
        public event Action<bool> ExternalMusicBeeStreamRequested;

        // MusicBee 獨佔模式（WASAPI Exclusive / ASIO）即時 FFT 後備緩衝
        private float[] _extFftBuf = new float[1024];
        private float[] _extFftWork = new float[1024];
        private int _extFftCount;
        private uint _extFftSampleRate = 44100;
        private long _extFftReceivedMs;
        private long _extFftSeq;
        private long _extFftConsumedSeq;

        // 來自 MusicBee BASS 混音器的直接 32-bit 浮點 PCM FIFO 緩衝（與非獨佔 WASAPI Loopback 走完全相同管線）
        private readonly object _extPcmLock = new object();
        private float[] _extPcmQueue = new float[16384];
        private float[] _extPcmWork = new float[16384];
        private int _extPcmCount;
        private uint _extPcmSampleRate = 44100;
        private long _extPcmReceivedMs;
        private int _extPcmConsumeLogged;

        public AudioSpectrumAnalyzer Analyzer => _analyzer;

        public AudioCaptureEngine(AudioSpectrumAnalyzer analyzer)
        {
            _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
        }

        public void UpdateConfig(AudioVizConfig config)
        {
            if (config == null) return;
            bool captureChanged;
            lock (_stateLock)
            {
                captureChanged = !_config.SameCaptureTarget(config);
                _config = config;
            }
            _analyzer.UpdateParams(config.AgcMode, config.AgcTargetLevel, config.Sensitivity, config.EqPreset);
            _analyzer.SetTargetFps(config.TargetFps);
            if (captureChanged)
            {
                _configChanged = true;
                _wakeEvent.Set();
            }
        }

        public void UpdateFollowedMediaProcess(string processName, bool isPlaying = false)
        {
            string norm = AudioVizConfig.NormalizeProcessName(processName);
            bool procChanged = !string.Equals(_followedMediaApp, norm, StringComparison.OrdinalIgnoreCase);
            bool playChanged = _followedMediaPlaying != isPlaying;
            if (procChanged)
            {
                _followedMediaApp = norm;
                _configChanged = true;
                Logger.Info($"AudioCaptureEngine 跟隨目標變更：{(string.IsNullOrEmpty(norm) ? "(無)" : norm)}");
            }
            if (playChanged)
                _followedMediaPlaying = isPlaying;
            if (procChanged || playChanged)
                _wakeEvent.Set();
        }

        /// <summary>接收來自 MusicBee 橋接外掛的直接 BASS 單聲道浮點 PCM 取樣（WASAPI 獨佔／ASIO 優先路徑）。</summary>
        public void PushExternalMusicBeePcm(float[] samples, int count, uint sampleRate)
        {
            if (!_running || samples == null || count <= 0) return;
            uint sr = sampleRate >= 8000 ? sampleRate : 44100;
            lock (_extPcmLock)
            {
                if (sr != _extPcmSampleRate)
                {
                    _extPcmCount = 0;
                    _extPcmSampleRate = sr;
                }
                // 避免極端堆積造成延遲：最多保留 16384 取樣（約 0.37 秒）
                const int maxQueue = 16384;
                if (count >= maxQueue)
                {
                    Array.Copy(samples, count - maxQueue, _extPcmQueue, 0, maxQueue);
                    _extPcmCount = maxQueue;
                }
                else
                {
                    int overflow = (_extPcmCount + count) - maxQueue;
                    if (overflow > 0)
                    {
                        int keep = _extPcmCount - overflow;
                        if (keep > 0) Array.Copy(_extPcmQueue, overflow, _extPcmQueue, 0, keep);
                        _extPcmCount = Math.Max(0, keep);
                    }
                    Array.Copy(samples, 0, _extPcmQueue, _extPcmCount, count);
                    _extPcmCount += count;
                }
                _extPcmReceivedMs = Environment.TickCount64;
            }
            _wakeEvent.Set();
        }

        /// <summary>接收來自 MusicBee 橋接外掛的即時 FFT 幅度譜（備援路徑）。</summary>
        public void PushExternalMusicBeeSpectrum(float[] magnitudes, int count, uint sampleRate)
        {
            if (!_running || magnitudes == null || count < 32) return;
            lock (_extFftLock)
            {
                if (count > _extFftBuf.Length)
                    _extFftBuf = new float[Math.Max(count, _extFftBuf.Length * 2)];
                Array.Copy(magnitudes, 0, _extFftBuf, 0, count);
                _extFftCount = count;
                _extFftSampleRate = sampleRate >= 8000 ? sampleRate : 44100;
                _extFftReceivedMs = Environment.TickCount64;
                _extFftSeq++;
            }
            _wakeEvent.Set();
        }

        public void Start()
        {
            if (_running) return;
            _running = true;
            _stopEvent.Reset();
            _wakeEvent.Set();
            _thread = new Thread(CaptureThreadMain)
            {
                IsBackground = true,
                Name = "AudioVizCapture",
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        public void Stop()
        {
            _running = false;
            _stopEvent.Set();
            _wakeEvent.Set();
            var t = _thread;
            _thread = null;
            if (t != null && t.IsAlive && Thread.CurrentThread != t)
            {
                t.Join(2000);
            }
            SetExternalMusicBeeDemand(false);
            lock (_extFftLock)
            {
                _extFftCount = 0;
                _extFftReceivedMs = 0;
                _extFftSeq = 0;
                _extFftConsumedSeq = 0;
            }
            lock (_extPcmLock)
            {
                _extPcmCount = 0;
                _extPcmReceivedMs = 0;
            }
            Interlocked.Exchange(ref _extFftConsumeLogged, 0);
            Interlocked.Exchange(ref _extPcmConsumeLogged, 0);
            _analyzer.Reset();
        }

        public void Dispose() => Stop();

        // ==================== 設定頁用的靜態列舉工具 ====================

        public static List<AudioEndpointInfo> EnumerateRenderDevices()
        {
            var result = new List<AudioEndpointInfo>();
            IMMDeviceEnumerator enumerator = null;
            IMMDeviceCollection collection = null;
            IMMDevice defaultDev = null;
            try
            {
                enumerator = AudioVizInterop.CreateDeviceEnumerator();
                if (enumerator == null) return result;

                string defaultId = "";
                if (enumerator.GetDefaultAudioEndpoint(
                    __MIDL___MIDL_itf_mmdeviceapi_0000_0000_0001.eRender,
                    __MIDL___MIDL_itf_mmdeviceapi_0000_0000_0002.eConsole,
                    out defaultDev).IsSuccess && defaultDev != null)
                {
                    defaultId = AudioVizInterop.GetDeviceId(defaultDev);
                }

                if (enumerator.EnumAudioEndpoints(
                    __MIDL___MIDL_itf_mmdeviceapi_0000_0000_0001.eRender,
                    AudioVizInterop.DEVICE_STATE_ACTIVE,
                    out collection).IsSuccess && collection != null)
                {
                    collection.GetCount(out uint count);
                    for (uint i = 0; i < count; i++)
                    {
                        if (!collection.Item(i, out IMMDevice dev).IsSuccess || dev == null) continue;
                        try
                        {
                            string id = AudioVizInterop.GetDeviceId(dev);
                            string name = AudioVizInterop.GetDeviceFriendlyName(dev);
                            if (string.IsNullOrWhiteSpace(name)) name = id;
                            result.Add(new AudioEndpointInfo
                            {
                                Id = id,
                                Name = name,
                                IsDefault = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase),
                            });
                        }
                        finally { ReleaseCom(dev); }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("audioviz-enum-dev", "列舉音訊輸出裝置失敗", ex);
            }
            finally
            {
                ReleaseCom(defaultDev);
                ReleaseCom(collection);
                ReleaseCom(enumerator);
            }

            result.Sort((a, b) =>
            {
                if (a.IsDefault != b.IsDefault) return a.IsDefault ? -1 : 1;
                return StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name);
            });
            return result;
        }

        /// <summary>列舉目前音訊裝置上所有正在或曾經建立音訊會話的應用程式（含即時音量峰值與程式名稱）。</summary>
        public static List<AudioAppSessionInfo> EnumerateAudioAppSessions(string deviceId = null)
        {
            var byExe = new Dictionary<string, (string Display, string ExePath, bool Active, float Peak, HashSet<uint> Pids)>(StringComparer.OrdinalIgnoreCase);
            IMMDeviceEnumerator enumerator = null;
            IMMDevice dev = null;
            IAudioSessionManager2 mgr = null;
            IAudioSessionEnumerator sessionEnum = null;
            try
            {
                enumerator = AudioVizInterop.CreateDeviceEnumerator();
                if (enumerator == null) return new List<AudioAppSessionInfo>();

                dev = ResolveRenderDevice(enumerator, deviceId);
                if (dev == null) return new List<AudioAppSessionInfo>();

                mgr = AudioVizInterop.TryActivateSessionManager(dev);
                if (mgr == null) return new List<AudioAppSessionInfo>();

                if (!mgr.GetSessionEnumerator(out sessionEnum).IsSuccess || sessionEnum == null)
                    return new List<AudioAppSessionInfo>();

                sessionEnum.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    if (!sessionEnum.GetSession(i, out IAudioSessionControl ctrl).IsSuccess || ctrl == null) continue;
                    try
                    {
                        var ctrl2 = ctrl as IAudioSessionControl2;
                        if (ctrl2 == null) continue;
                        if (ctrl2.IsSystemSoundsSession() == HRESULTS.S_OK) continue;
                        if (!ctrl2.GetProcessId(out uint pid).IsSuccess || pid == 0) continue;

                        string exePath = AudioVizInterop.TryGetProcessExePath(pid);
                        string procName = !string.IsNullOrEmpty(exePath)
                            ? AudioVizConfig.NormalizeProcessName(exePath)
                            : TryGetProcessNameByPid(pid);
                        if (string.IsNullOrEmpty(procName)) continue;

                        ctrl.GetState(out _AudioSessionState state);
                        float peak = AudioVizInterop.TryGetSessionPeak(ctrl);
                        bool active = state == _AudioSessionState.AudioSessionStateActive && peak > 0.0005f;

                        string display = FriendlyDisplayName(exePath, procName);
                        if (byExe.TryGetValue(procName, out var existing))
                        {
                            existing.Pids.Add(pid);
                            byExe[procName] = (
                                string.IsNullOrEmpty(existing.Display) ? display : existing.Display,
                                string.IsNullOrEmpty(existing.ExePath) ? exePath : existing.ExePath,
                                existing.Active || active,
                                MathF.Max(existing.Peak, peak),
                                existing.Pids);
                        }
                        else
                        {
                            byExe[procName] = (display, exePath, active, peak, new HashSet<uint> { pid });
                        }
                    }
                    finally { ReleaseCom(ctrl); }
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("audioviz-enum-sessions", "列舉音訊工作階段失敗", ex);
            }
            finally
            {
                ReleaseCom(sessionEnum);
                ReleaseCom(mgr);
                ReleaseCom(dev);
                ReleaseCom(enumerator);
            }

            var list = new List<AudioAppSessionInfo>(byExe.Count);
            foreach (var kv in byExe)
            {
                list.Add(new AudioAppSessionInfo
                {
                    ProcessName = kv.Key,
                    DisplayName = kv.Value.Display,
                    ExePath = kv.Value.ExePath,
                    IsActive = kv.Value.Active,
                    PeakLevel = kv.Value.Peak,
                    InstanceCount = kv.Value.Pids.Count,
                });
            }
            list.Sort((a, b) =>
            {
                if (a.IsActive != b.IsActive) return a.IsActive ? -1 : 1;
                int cmp = b.PeakLevel.CompareTo(a.PeakLevel);
                if (cmp != 0) return cmp;
                return StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName);
            });
            return list;
        }

        /// <summary>列舉目前具有視窗的執行中桌面應用程式，供使用者手動加入白／黑名單。</summary>
        public static List<AudioAppSessionInfo> EnumerateRunningCandidateApps()
        {
            var map = new Dictionary<string, (string Display, string ExePath)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        if (p.Id <= 4) continue;
                        if (p.MainWindowHandle == IntPtr.Zero) continue;
                        string exePath = AudioVizInterop.TryGetProcessExePath((uint)p.Id);
                        string procName = AudioVizConfig.NormalizeProcessName(!string.IsNullOrEmpty(exePath) ? exePath : p.ProcessName);
                        if (string.IsNullOrEmpty(procName) || map.ContainsKey(procName)) continue;
                        map[procName] = (FriendlyDisplayName(exePath, procName), exePath);
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }

            var list = new List<AudioAppSessionInfo>(map.Count);
            foreach (var kv in map)
            {
                list.Add(new AudioAppSessionInfo
                {
                    ProcessName = kv.Key,
                    DisplayName = kv.Value.Display,
                    ExePath = kv.Value.ExePath,
                });
            }
            list.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName));
            return list;
        }

        // ==================== 內部串流包裝 ====================

        private sealed class LoopbackStream : IDisposable
        {
            public uint TargetRootPid;
            public bool ExcludeTree;
            public bool IsProcessLoopback;
            public AudioVizInterop.IAudioClientRaw Client;
            public IAudioCaptureClient Capture;
            public AutoResetEvent DataReadyEvent;
            public uint SampleRate = 48000;
            public uint Channels = 2;
            public bool IsFloat = true;
            public ushort BitsPerSample = 32;
            public bool Invalidated;

            public void Dispose()
            {
                try { Client?.Stop(); } catch { }
                ReleaseCom(Capture);
                ReleaseCom(Client);
                Capture = null;
                Client = null;
                try { DataReadyEvent?.Dispose(); } catch { }
                DataReadyEvent = null;
            }
        }

        [ComVisible(true)]
        private sealed class EndpointNotificationClient : IMMNotificationClient
        {
            private readonly AudioCaptureEngine _owner;
            public EndpointNotificationClient(AudioCaptureEngine owner) => _owner = owner;

            public HRESULT OnDefaultDeviceChanged(__MIDL___MIDL_itf_mmdeviceapi_0000_0000_0001 flow, __MIDL___MIDL_itf_mmdeviceapi_0000_0000_0002 role, string pwstrDefaultDeviceId)
            {
                if (flow == __MIDL___MIDL_itf_mmdeviceapi_0000_0000_0001.eRender)
                {
                    _owner._deviceChanged = true;
                    _owner._wakeEvent.Set();
                }
                return HRESULTS.S_OK;
            }

            public HRESULT OnDeviceAdded(string pwstrDeviceId) { _owner._deviceChanged = true; _owner._wakeEvent.Set(); return HRESULTS.S_OK; }
            public HRESULT OnDeviceRemoved(string pwstrDeviceId) { _owner._deviceChanged = true; _owner._wakeEvent.Set(); return HRESULTS.S_OK; }
            public HRESULT OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState) { _owner._deviceChanged = true; _owner._wakeEvent.Set(); return HRESULTS.S_OK; }
            public HRESULT OnPropertyValueChanged(string pwstrDeviceId, PROPERTYKEY key) => HRESULTS.S_OK;
        }

        private void SetExternalMusicBeeDemand(bool need)
        {
            if (_extMusicBeeDemanded == need) return;
            _extMusicBeeDemanded = need;
            try { ExternalMusicBeeStreamRequested?.Invoke(need); } catch { }
        }

        // ==================== 擷取主迴圈（事件驅動 WASAPI + 獨佔模式按需 MusicBee 接手） ====================

        private void CaptureThreadMain()
        {
            IMMDeviceEnumerator enumerator = null;
            EndpointNotificationClient notifyClient = null;
            bool notifyRegistered = false;

            var streams = new List<LoopbackStream>(MaxProcessStreams);
            bool usingSessionGateFallback = false;
            long lastReconcileMs = 0;
            long lastSampleTickMs = Environment.TickCount64;
            long lastWasapiAudibleMs = 0;
            long musicBeePlayingNoWasapiSinceMs = 0;
            float[] mixBuf = new float[8192];
            float[] streamTmp = new float[8192];
            WaitHandle[] waitHandles = new WaitHandle[] { _stopEvent, _wakeEvent };

            try
            {
                enumerator = AudioVizInterop.CreateDeviceEnumerator();
                if (enumerator == null)
                {
                    Logger.Warn("AudioCaptureEngine 無法建立 IMMDeviceEnumerator");
                    return;
                }

                notifyClient = new EndpointNotificationClient(this);
                notifyRegistered = enumerator.RegisterEndpointNotificationCallback(notifyClient).IsSuccess;

                _configChanged = true;
                _deviceChanged = false;

                while (_running)
                {
                    AudioVizConfig cfg;
                    lock (_stateLock) cfg = _config;

                    long nowMs = Environment.TickCount64;
                    bool forceReconcile = _deviceChanged || _configChanged;
                    int reconcileGap = streams.Count == 0 ? ReconcileEmptyIntervalMs : ReconcileIntervalMs;
                    bool needPeriodicReconcile = cfg.FilterMode != AudioVizFilterMode.All
                        && (nowMs - lastReconcileMs >= reconcileGap);

                    // 檢查是否有任何串流回報失效
                    for (int i = 0; i < streams.Count; i++)
                    {
                        if (streams[i].Invalidated) { forceReconcile = true; break; }
                    }

                    if (forceReconcile || needPeriodicReconcile || (cfg.FilterMode == AudioVizFilterMode.All && streams.Count == 0 && nowMs - lastReconcileMs >= ReconcileEmptyIntervalMs))
                    {
                        _deviceChanged = false;
                        _configChanged = false;
                        lastReconcileMs = nowMs;

                        ReconcileStreams(enumerator, cfg, streams, forceReconcile, ref usingSessionGateFallback);
                        if (streams.Count > 0)
                            _analyzer.ConfigureSampleRate(streams[0].SampleRate);

                        waitHandles = BuildWaitHandles(streams);
                    }

                    // 降級模式：檢查白/黑名單軟體的音訊會話即時峰值門控
                    bool gateOpen = true;
                    if (streams.Count > 0 && usingSessionGateFallback && cfg.FilterMode != AudioVizFilterMode.All)
                    {
                        gateOpen = EvaluateSessionGate(enumerator, cfg);
                    }

                    int maxFramesRead = 0;
                    for (int sIdx = 0; sIdx < streams.Count; sIdx++)
                    {
                        var st = streams[sIdx];
                        int frames = DrainStreamMono(st, ref streamTmp);
                        if (frames <= 0) continue;

                        if (frames > mixBuf.Length) Array.Resize(ref mixBuf, frames * 2);
                        if (maxFramesRead == 0)
                        {
                            Array.Copy(streamTmp, 0, mixBuf, 0, frames);
                            maxFramesRead = frames;
                        }
                        else
                        {
                            int overlap = Math.Min(maxFramesRead, frames);
                            for (int i = 0; i < overlap; i++)
                                mixBuf[i] += streamTmp[i];
                            if (frames > maxFramesRead)
                            {
                                Array.Copy(streamTmp, maxFramesRead, mixBuf, maxFramesRead, frames - maxFramesRead);
                                maxFramesRead = frames;
                            }
                        }
                    }

                    long afterMs = Environment.TickCount64;
                    float dtSec = Math.Clamp((afterMs - lastSampleTickMs) / 1000f, 0.004f, 0.1f);
                    lastSampleTickMs = afterMs;

                    bool wasapiAudible = false;
                    if (maxFramesRead > 0 && gateOpen)
                    {
                        for (int i = 0; i < maxFramesRead; i += 4)
                        {
                            if (MathF.Abs(mixBuf[i]) > 0.00045f) { wasapiAudible = true; break; }
                        }
                        if (wasapiAudible) lastWasapiAudibleMs = afterMs;
                    }

                    bool wasapiActive = wasapiAudible || (lastWasapiAudibleMs > 0 && (afterMs - lastWasapiAudibleMs) < WasapiGraceMs);

                    // 獨佔模式（WASAPI Exclusive / ASIO）自動判斷：
                    // 僅當 MusicBee 正在播放且原生 WASAPI Loopback 連續無聲 ≥ 600ms 時才開啟外掛推流；
                    // 非獨佔模式下原生 Process Loopback 已正常有聲，絕不重複推流浪費 MusicBee CPU 與 Pipe I/O。
                    bool mbCanFallback = IsMusicBeeAllowedByFilter(cfg) && _followedMediaPlaying;
                    if (!mbCanFallback || wasapiActive)
                    {
                        musicBeePlayingNoWasapiSinceMs = 0;
                        SetExternalMusicBeeDemand(false);
                    }
                    else
                    {
                        if (musicBeePlayingNoWasapiSinceMs == 0)
                            musicBeePlayingNoWasapiSinceMs = afterMs;
                        if (afterMs - musicBeePlayingNoWasapiSinceMs >= ExclusiveFallbackDelayMs)
                            SetExternalMusicBeeDemand(true);
                    }

                    bool consumedExternal = false;
                    if (maxFramesRead > 0 && gateOpen && wasapiActive)
                    {
                        if (streams.Count > 1)
                        {
                            for (int i = 0; i < maxFramesRead; i++)
                                mixBuf[i] = Math.Clamp(mixBuf[i], -1.5f, 1.5f);
                        }
                        _analyzer.PushMonoSamples(mixBuf, maxFramesRead);
                    }
                    else if (TryConsumeExternalMusicBeeFft(cfg, afterMs, dtSec))
                    {
                        consumedExternal = true;
                    }
                    else
                    {
                        _analyzer.DecayOnSilence(dtSec);
                    }

                    // 決定下一次等待模式：全串流皆為事件驅動時被動等 OS 通知（靜音 0% CPU），
                    // 外部 MusicBee PCM 也透過 _wakeEvent 即時喚醒，徹底淘汰 Thread.Sleep(8) 125 Hz 空轉。
                    int waitMs = ComputeWaitTimeoutMs(cfg, streams, lastReconcileMs, afterMs, wasapiActive, consumedExternal, mbCanFallback);
                    WaitHandle.WaitAny(waitHandles, waitMs);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"AudioCaptureEngine 執行緒例外: {ex.Message}");
            }
            finally
            {
                SetExternalMusicBeeDemand(false);
                ClearStreams(streams);
                if (notifyRegistered && enumerator != null && notifyClient != null)
                {
                    try { enumerator.UnregisterEndpointNotificationCallback(notifyClient); } catch { }
                }
                ReleaseCom(enumerator);
            }
        }

        private WaitHandle[] BuildWaitHandles(List<LoopbackStream> streams)
        {
            var list = new List<WaitHandle>(2 + streams.Count) { _stopEvent, _wakeEvent };
            for (int i = 0; i < streams.Count; i++)
            {
                if (streams[i].DataReadyEvent != null)
                    list.Add(streams[i].DataReadyEvent);
            }
            return list.ToArray();
        }

        private int ComputeWaitTimeoutMs(
            AudioVizConfig cfg,
            List<LoopbackStream> streams,
            long lastReconcileMs,
            long nowMs,
            bool wasapiActive,
            bool consumedExternal,
            bool mbCanFallback)
        {
            _analyzer.CopySnapshot(null, null, out float peak, out _);
            bool stillDecaying = peak > 0.0008f;

            bool allEventDriven = streams.Count > 0;
            for (int i = 0; i < streams.Count; i++)
            {
                if (streams[i].DataReadyEvent == null) { allEventDriven = false; break; }
            }

            if (consumedExternal)
            {
                // 外部 MusicBee PCM 由 PushExternalMusicBeePcm 觸發 _wakeEvent 即時喚醒；35ms 逾時用於停播衰減
                return 35;
            }

            if (streams.Count == 0)
            {
                if (stillDecaying) return 25;
                if (mbCanFallback && !_extMusicBeeDemanded) return 150;
                int gap = ReconcileEmptyIntervalMs - (int)Math.Max(0, nowMs - lastReconcileMs);
                return Math.Clamp(gap, 50, ReconcileEmptyIntervalMs);
            }

            if (!allEventDriven)
            {
                // 舊驅動不支援 EVENTCALLBACK 的相容回退：活躍 12ms、靜止 80ms
                return (wasapiActive || stillDecaying) ? 12 : 80;
            }

            // 事件驅動模式：活躍或餘韻衰減中給 25ms 逾時處理靜音衰減（有音訊時 OS 會在 ~10ms 內立刻喚醒）
            if (wasapiActive || stillDecaying)
                return 25;

            if (mbCanFallback && !_extMusicBeeDemanded)
                return 150;

            // 完全靜音且已歸零：FilterMode.All 下可無限等待 OS 音訊事件（真正 0% CPU、0 喚醒）
            if (cfg.FilterMode == AudioVizFilterMode.All)
                return Timeout.Infinite;

            int untilReconcile = ReconcileIntervalMs - (int)Math.Max(0, nowMs - lastReconcileMs);
            return Math.Clamp(untilReconcile, 100, ReconcileIntervalMs);
        }

        private bool IsMusicBeeAllowedByFilter(AudioVizConfig cfg)
        {
            if (cfg == null) return false;
            switch (cfg.FilterMode)
            {
                case AudioVizFilterMode.All:
                    return true;
                case AudioVizFilterMode.FollowMediaPlayer:
                    return string.Equals(_followedMediaApp, "musicbee.exe", StringComparison.OrdinalIgnoreCase);
                case AudioVizFilterMode.Whitelist:
                    return cfg.BuildFilterAppSet().Contains("musicbee.exe");
                case AudioVizFilterMode.Blacklist:
                    return !cfg.BuildFilterAppSet().Contains("musicbee.exe");
                default:
                    return false;
            }
        }

        private int _extFftConsumeLogged;

        private bool TryConsumeExternalMusicBeeFft(AudioVizConfig cfg, long nowMs, float dtSec)
        {
            if (!IsMusicBeeAllowedByFilter(cfg)) return false;

            // 優先路徑：消費 MusicBee BASS 混音器直接擷取的原始 PCM（與非獨佔模式走完全相同的 FFT／AGC／示波器管線）
            int pcmCount = 0;
            uint pcmSr = 44100;
            bool pcmFresh = false;
            lock (_extPcmLock)
            {
                if (_extPcmReceivedMs > 0 && (nowMs - _extPcmReceivedMs) <= ExternalFftStaleMs)
                {
                    pcmFresh = true;
                    if (_extPcmCount > 0)
                    {
                        pcmCount = _extPcmCount;
                        pcmSr = _extPcmSampleRate;
                        if (pcmCount > _extPcmWork.Length)
                            _extPcmWork = new float[Math.Max(pcmCount, _extPcmWork.Length * 2)];
                        Array.Copy(_extPcmQueue, 0, _extPcmWork, 0, pcmCount);
                        _extPcmCount = 0;
                    }
                }
            }
            if (pcmFresh)
            {
                if (pcmCount > 0)
                {
                    if (Interlocked.Exchange(ref _extPcmConsumeLogged, 1) == 0)
                        Logger.Info($"AudioCaptureEngine 已接手 MusicBee BASS 原始 PCM：samples={pcmCount} sr={pcmSr} filter={cfg.FilterMode} followed={_followedMediaApp}");
                    _analyzer.ConfigureSampleRate(pcmSr);
                    _analyzer.PushMonoSamples(_extPcmWork, pcmCount);
                }
                return true;
            }

            // 備援路徑：MusicBee 官方 2048-bin 頻譜 API
            int count;
            uint sr;
            bool hasNew;
            lock (_extFftLock)
            {
                if (_extFftCount < 32 || (nowMs - _extFftReceivedMs) > ExternalFftStaleMs)
                    return false;
                hasNew = _extFftSeq != _extFftConsumedSeq;
                if (!hasNew) return true;
                count = _extFftCount;
                sr = _extFftSampleRate;
                if (count > _extFftWork.Length)
                    _extFftWork = new float[Math.Max(count, _extFftWork.Length * 2)];
                Array.Copy(_extFftBuf, 0, _extFftWork, 0, count);
                _extFftConsumedSeq = _extFftSeq;
            }
            if (Interlocked.Exchange(ref _extFftConsumeLogged, 1) == 0)
                Logger.Info($"AudioCaptureEngine 已接手 MusicBee 備援頻譜 API：bins={count} sr={sr} filter={cfg.FilterMode} followed={_followedMediaApp}");
            _analyzer.PushExternalFftMagnitudes(_extFftWork, count, sr, dtSec);
            return true;
        }

        private void ReconcileStreams(
            IMMDeviceEnumerator enumerator,
            AudioVizConfig cfg,
            List<LoopbackStream> streams,
            bool forceRebuild,
            ref bool usingSessionGateFallback)
        {
            // 模式 A：全部系統聲音，或系統不支援 Process Loopback 時的降級模式
            if (cfg.FilterMode == AudioVizFilterMode.All || _processLoopbackUnsupported)
            {
                usingSessionGateFallback = cfg.FilterMode != AudioVizFilterMode.All && _processLoopbackUnsupported;
                bool alreadyDevice = streams.Count == 1 && !streams[0].IsProcessLoopback && !streams[0].Invalidated;
                if (!forceRebuild && alreadyDevice) return;

                ClearStreams(streams);
                var devStream = TryOpenDeviceLoopback(enumerator, cfg.AudioDeviceId);
                if (devStream != null) streams.Add(devStream);
                return;
            }

            usingSessionGateFallback = false;

            // 計算本次要追蹤的目標行程模式與根 PID 清單
            var desired = ResolveDesiredProcessTargets(enumerator, cfg);
            if (desired.UseDeviceLoopback)
            {
                // 例如黑名單為空 → 等同全部聲音
                bool alreadyDevice = streams.Count == 1 && !streams[0].IsProcessLoopback && !streams[0].Invalidated;
                if (!forceRebuild && alreadyDevice) return;
                ClearStreams(streams);
                var devStream = TryOpenDeviceLoopback(enumerator, cfg.AudioDeviceId);
                if (devStream != null) streams.Add(devStream);
                return;
            }

            // 若原本是裝置 Loopback，先清空切換至 Process Loopback
            if (forceRebuild || (streams.Count > 0 && !streams[0].IsProcessLoopback))
            {
                ClearStreams(streams);
            }

            // 移除不再需要或已失效的 Process Loopback 串流
            for (int i = streams.Count - 1; i >= 0; i--)
            {
                var st = streams[i];
                bool keep = !st.Invalidated
                    && st.IsProcessLoopback
                    && st.ExcludeTree == desired.ExcludeMode
                    && desired.RootPids.Contains(st.TargetRootPid);
                if (!keep)
                {
                    st.Dispose();
                    streams.RemoveAt(i);
                }
            }

            // 為新增的目標根 PID 開啟 Process Loopback 串流
            foreach (uint pid in desired.RootPids)
            {
                if (streams.Count >= MaxProcessStreams) break;
                bool exists = false;
                for (int i = 0; i < streams.Count; i++)
                {
                    if (streams[i].TargetRootPid == pid && streams[i].ExcludeTree == desired.ExcludeMode)
                    {
                        exists = true;
                        break;
                    }
                }
                if (exists) continue;

                var procStream = TryOpenProcessLoopback(pid, desired.ExcludeMode, out int hr);
                Logger.Info($"AudioCaptureEngine 開啟 ProcessLoopback：pid={pid} exclude={desired.ExcludeMode} ok={procStream != null} hr=0x{hr:X8}");
                if (procStream != null)
                {
                    streams.Add(procStream);
                }
                else if (IsUnsupportedProcessLoopbackHr(hr))
                {
                    _processLoopbackUnsupported = true;
                    usingSessionGateFallback = true;
                    Logger.WarnOnce("audioviz-procloop-unsupported",
                        $"系統不支援 Win11 Process Loopback (hr=0x{hr:X8})，已自動降級為音訊會話門控模式");
                    ClearStreams(streams);
                    var devStream = TryOpenDeviceLoopback(enumerator, cfg.AudioDeviceId);
                    if (devStream != null) streams.Add(devStream);
                    return;
                }
            }
        }

        private readonly struct ProcessTargetPlan
        {
            public bool UseDeviceLoopback { get; init; }
            public bool ExcludeMode { get; init; }
            public HashSet<uint> RootPids { get; init; }
        }

        private ProcessTargetPlan ResolveDesiredProcessTargets(IMMDeviceEnumerator enumerator, AudioVizConfig cfg)
        {
            var empty = new HashSet<uint>();
            if (cfg.FilterMode == AudioVizFilterMode.FollowMediaPlayer)
            {
                string followed = _followedMediaApp;
                if (string.IsNullOrEmpty(followed))
                    return new ProcessTargetPlan { RootPids = empty };
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { followed };
                return new ProcessTargetPlan { RootPids = FindMatchingRootPids(enumerator, cfg.AudioDeviceId, names, includeMatches: true) };
            }

            var filterSet = cfg.BuildFilterAppSet();
            if (cfg.FilterMode == AudioVizFilterMode.Whitelist)
            {
                if (filterSet.Count == 0)
                    return new ProcessTargetPlan { RootPids = empty };
                return new ProcessTargetPlan { RootPids = FindMatchingRootPids(enumerator, cfg.AudioDeviceId, filterSet, includeMatches: true) };
            }

            // Blacklist
            if (filterSet.Count == 0)
                return new ProcessTargetPlan { UseDeviceLoopback = true, RootPids = empty };

            var excludedRoots = FindMatchingRootPids(enumerator, cfg.AudioDeviceId, filterSet, includeMatches: true);
            if (excludedRoots.Count == 0)
            {
                // 黑名單中的軟體目前皆未執行 → 直接錄全系統
                return new ProcessTargetPlan { UseDeviceLoopback = true, RootPids = empty };
            }
            if (excludedRoots.Count == 1)
            {
                // 單一根行程排除：直接使用 Windows 原生 EXCLUDE_TARGET_PROCESS_TREE，最精準零漏音
                return new ProcessTargetPlan { ExcludeMode = true, RootPids = excludedRoots };
            }

            // 多個黑名單根行程：改抓所有「非黑名單」的活躍音訊會話根行程
            var allowedRoots = FindMatchingRootPids(enumerator, cfg.AudioDeviceId, filterSet, includeMatches: false);
            return new ProcessTargetPlan { ExcludeMode = false, RootPids = allowedRoots };
        }

        private static HashSet<uint> FindMatchingRootPids(
            IMMDeviceEnumerator enumerator,
            string deviceId,
            HashSet<string> targetExeNames,
            bool includeMatches)
        {
            var rawPids = new HashSet<uint>();

            // 1. 先從 WASAPI Audio Sessions 找正在／曾經發聲的行程（效率高且精準涵蓋音訊子行程）
            IMMDevice dev = null;
            IAudioSessionManager2 mgr = null;
            IAudioSessionEnumerator sessionEnum = null;
            try
            {
                dev = ResolveRenderDevice(enumerator, deviceId);
                mgr = AudioVizInterop.TryActivateSessionManager(dev);
                if (mgr != null && mgr.GetSessionEnumerator(out sessionEnum).IsSuccess && sessionEnum != null)
                {
                    sessionEnum.GetCount(out int count);
                    for (int i = 0; i < count; i++)
                    {
                        if (!sessionEnum.GetSession(i, out IAudioSessionControl ctrl).IsSuccess || ctrl == null) continue;
                        try
                        {
                            if (ctrl is not IAudioSessionControl2 ctrl2) continue;
                            if (ctrl2.IsSystemSoundsSession() == HRESULTS.S_OK) continue;
                            if (!ctrl2.GetProcessId(out uint pid).IsSuccess || pid == 0) continue;

                            string exe = GetNormalizedExeName(pid);
                            if (string.IsNullOrEmpty(exe)) continue;
                            bool match = targetExeNames.Contains(exe);
                            if (includeMatches ? match : !match)
                                rawPids.Add(pid);
                        }
                        finally { ReleaseCom(ctrl); }
                    }
                }
            }
            catch { }
            finally
            {
                ReleaseCom(sessionEnum);
                ReleaseCom(mgr);
                ReleaseCom(dev);
            }

            // 2. 白名單／跟隨媒體時，額外檢查符合名稱的執行中行程（讓剛啟動尚未播歌的軟體也能即時接軌）
            if (includeMatches && rawPids.Count == 0 && targetExeNames.Count > 0)
            {
                try
                {
                    foreach (string exe in targetExeNames)
                    {
                        string shortName = Path.GetFileNameWithoutExtension(exe);
                        if (string.IsNullOrEmpty(shortName)) continue;
                        var procs = Process.GetProcessesByName(shortName);
                        foreach (var p in procs)
                        {
                            try { rawPids.Add((uint)p.Id); }
                            finally { p.Dispose(); }
                        }
                    }
                }
                catch { }
            }

            return DeduplicateToTreeRoots(rawPids);
        }

        /// <summary>
        /// 行程樹去重：若集合中同時存在父行程與子行程，僅保留最上層祖先 PID，
        /// 因為 <c>PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE</c> 已自動包含所有子行程。
        /// </summary>
        private static HashSet<uint> DeduplicateToTreeRoots(HashSet<uint> pids)
        {
            if (pids.Count <= 1) return pids;
            var parentCache = new Dictionary<uint, uint>();
            uint ParentOf(uint p)
            {
                if (!parentCache.TryGetValue(p, out uint pp))
                {
                    pp = AudioVizInterop.TryGetParentPid(p);
                    parentCache[p] = pp;
                }
                return pp;
            }

            var roots = new HashSet<uint>();
            foreach (uint pid in pids)
            {
                bool hasAncestorInSet = false;
                uint cur = pid;
                for (int depth = 0; depth < 8; depth++)
                {
                    uint parent = ParentOf(cur);
                    if (parent == 0 || parent == cur) break;
                    if (pids.Contains(parent))
                    {
                        hasAncestorInSet = true;
                        break;
                    }
                    cur = parent;
                }
                if (!hasAncestorInSet) roots.Add(pid);
            }
            return roots;
        }

        private bool EvaluateSessionGate(IMMDeviceEnumerator enumerator, AudioVizConfig cfg)
        {
            HashSet<string> targets;
            bool isBlacklist = cfg.FilterMode == AudioVizFilterMode.Blacklist;
            if (cfg.FilterMode == AudioVizFilterMode.FollowMediaPlayer)
            {
                string f = _followedMediaApp;
                if (string.IsNullOrEmpty(f)) return false;
                targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { f };
            }
            else
            {
                targets = cfg.BuildFilterAppSet();
                if (!isBlacklist && targets.Count == 0) return false;
                if (isBlacklist && targets.Count == 0) return true;
            }

            IMMDevice dev = null;
            IAudioSessionManager2 mgr = null;
            IAudioSessionEnumerator sessionEnum = null;
            try
            {
                dev = ResolveRenderDevice(enumerator, cfg.AudioDeviceId);
                mgr = AudioVizInterop.TryActivateSessionManager(dev);
                if (mgr == null || !mgr.GetSessionEnumerator(out sessionEnum).IsSuccess || sessionEnum == null)
                    return false;

                sessionEnum.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    if (!sessionEnum.GetSession(i, out IAudioSessionControl ctrl).IsSuccess || ctrl == null) continue;
                    try
                    {
                        if (ctrl is not IAudioSessionControl2 ctrl2) continue;
                        if (ctrl2.IsSystemSoundsSession() == HRESULTS.S_OK) continue;
                        if (!ctrl2.GetProcessId(out uint pid).IsSuccess || pid == 0) continue;

                        ctrl.GetState(out _AudioSessionState state);
                        if (state != _AudioSessionState.AudioSessionStateActive) continue;

                        float peak = AudioVizInterop.TryGetSessionPeak(ctrl);
                        if (peak <= 0.0005f) continue;

                        string exe = GetNormalizedExeName(pid);
                        bool inList = targets.Contains(exe);
                        if (isBlacklist ? !inList : inList) return true;
                    }
                    finally { ReleaseCom(ctrl); }
                }
            }
            catch { }
            finally
            {
                ReleaseCom(sessionEnum);
                ReleaseCom(mgr);
                ReleaseCom(dev);
            }
            return false;
        }

        private static LoopbackStream TryOpenDeviceLoopback(IMMDeviceEnumerator enumerator, string deviceId)
        {
            IMMDevice dev = null;
            AudioVizInterop.IAudioClientRaw client = null;
            IntPtr pwfx = IntPtr.Zero;
            try
            {
                dev = ResolveRenderDevice(enumerator, deviceId);
                if (dev == null) return null;

                if (!AudioVizInterop.TryActivateAudioClient(dev, out client) || client == null)
                    return null;

                if (client.GetMixFormat(out pwfx) < 0 || pwfx == IntPtr.Zero)
                    return null;

                AudioVizInterop.ParseWaveFormat(pwfx, out uint sr, out uint ch, out bool isFloat, out ushort bps);

                // 優先啟用官方 EVENTCALLBACK 事件驅動（Win10 1703+/Win11 支援，靜音 0% CPU），失敗自動退回輪詢
                AutoResetEvent dataEvent = null;
                int hr = client.Initialize(
                    0, // AUDCLNT_SHAREMODE_SHARED
                    AudioVizInterop.AUDCLNT_STREAMFLAGS_LOOPBACK | AudioVizInterop.AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
                    200_000, // 20 ms
                    0,
                    pwfx,
                    IntPtr.Zero);
                if (hr >= 0)
                {
                    dataEvent = new AutoResetEvent(false);
                    if (client.SetEventHandle(dataEvent.SafeWaitHandle.DangerousGetHandle()) < 0)
                    {
                        dataEvent.Dispose();
                        dataEvent = null;
                        ReleaseCom(client);
                        client = null;
                        if (!AudioVizInterop.TryActivateAudioClient(dev, out client) || client == null)
                            return null;
                        hr = client.Initialize(0, AudioVizInterop.AUDCLNT_STREAMFLAGS_LOOPBACK, 200_000, 0, pwfx, IntPtr.Zero);
                    }
                }
                else
                {
                    hr = client.Initialize(
                        0, // AUDCLNT_SHAREMODE_SHARED
                        AudioVizInterop.AUDCLNT_STREAMFLAGS_LOOPBACK,
                        200_000, // 20 ms
                        0,
                        pwfx,
                        IntPtr.Zero);
                }
                if (hr < 0)
                {
                    dataEvent?.Dispose();
                    ReleaseCom(client);
                    return null;
                }

                if (client.GetService(AudioVizInterop.IidIAudioCaptureClient, out object capObj) < 0 || capObj is not IAudioCaptureClient cap)
                {
                    dataEvent?.Dispose();
                    ReleaseCom(client);
                    return null;
                }

                if (client.Start() < 0)
                {
                    dataEvent?.Dispose();
                    ReleaseCom(cap);
                    ReleaseCom(client);
                    return null;
                }

                return new LoopbackStream
                {
                    IsProcessLoopback = false,
                    Client = client,
                    Capture = cap,
                    DataReadyEvent = dataEvent,
                    SampleRate = sr,
                    Channels = ch,
                    IsFloat = isFloat,
                    BitsPerSample = bps,
                };
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("audioviz-open-device", $"開啟裝置 Loopback 失敗: {ex.Message}");
                ReleaseCom(client);
                return null;
            }
            finally
            {
                if (pwfx != IntPtr.Zero) Marshal.FreeCoTaskMem(pwfx);
                ReleaseCom(dev);
            }
        }

        private static LoopbackStream TryOpenProcessLoopback(uint rootPid, bool excludeTree, out int hrOut)
        {
            hrOut = 0;
            if (!AudioVizInterop.TryActivateProcessLoopbackClient(rootPid, excludeTree, out var client, out hrOut) || client == null)
                return null;

            // Process Loopback 虛擬裝置不實作 GetMixFormat，必須由呼叫端指定標準 IEEE Float 格式
            const uint sr = 48000;
            const ushort ch = 2;
            const ushort bps = 32;
            var wfx = new AudioVizInterop.RawWaveFormatEx
            {
                wFormatTag = AudioVizInterop.WAVE_FORMAT_IEEE_FLOAT,
                nChannels = ch,
                nSamplesPerSec = sr,
                wBitsPerSample = bps,
                nBlockAlign = (ushort)(ch * (bps / 8)),
                nAvgBytesPerSec = sr * ch * (bps / 8),
                cbSize = 0,
            };

            IntPtr pwfx = Marshal.AllocHGlobal(Marshal.SizeOf<AudioVizInterop.RawWaveFormatEx>());
            AutoResetEvent dataEvent = null;
            try
            {
                Marshal.StructureToPtr(wfx, pwfx, false);
                // 官方 ApplicationLoopback 標準：優先帶 EVENTCALLBACK（靜音 0% CPU），依序回退
                uint[] flagAttempts =
                {
                    AudioVizInterop.AUDCLNT_STREAMFLAGS_LOOPBACK | AudioVizInterop.AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AudioVizInterop.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AudioVizInterop.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                    AudioVizInterop.AUDCLNT_STREAMFLAGS_LOOPBACK | AudioVizInterop.AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
                    AudioVizInterop.AUDCLNT_STREAMFLAGS_LOOPBACK | AudioVizInterop.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AudioVizInterop.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                    AudioVizInterop.AUDCLNT_STREAMFLAGS_LOOPBACK,
                };
                int hr = unchecked((int)0x80004005);
                bool usedEvent = false;
                for (int a = 0; a < flagAttempts.Length; a++)
                {
                    hr = client.Initialize(0, flagAttempts[a], 200_000, 0, pwfx, IntPtr.Zero);
                    if (hr >= 0)
                    {
                        usedEvent = (flagAttempts[a] & AudioVizInterop.AUDCLNT_STREAMFLAGS_EVENTCALLBACK) != 0;
                        break;
                    }
                }
                if (hr < 0)
                {
                    hrOut = hr;
                    ReleaseCom(client);
                    return null;
                }

                if (usedEvent)
                {
                    dataEvent = new AutoResetEvent(false);
                    if (client.SetEventHandle(dataEvent.SafeWaitHandle.DangerousGetHandle()) < 0)
                    {
                        dataEvent.Dispose();
                        dataEvent = null;
                    }
                }

                hr = client.GetService(AudioVizInterop.IidIAudioCaptureClient, out object capObj);
                if (hr < 0 || capObj is not IAudioCaptureClient cap)
                {
                    dataEvent?.Dispose();
                    hrOut = hr;
                    ReleaseCom(client);
                    return null;
                }

                hr = client.Start();
                if (hr < 0)
                {
                    dataEvent?.Dispose();
                    hrOut = hr;
                    ReleaseCom(cap);
                    ReleaseCom(client);
                    return null;
                }

                return new LoopbackStream
                {
                    TargetRootPid = rootPid,
                    ExcludeTree = excludeTree,
                    IsProcessLoopback = true,
                    Client = client,
                    Capture = cap,
                    DataReadyEvent = dataEvent,
                    SampleRate = sr,
                    Channels = ch,
                    IsFloat = true,
                    BitsPerSample = bps,
                };
            }
            catch (Exception ex)
            {
                dataEvent?.Dispose();
                hrOut = ex.HResult;
                ReleaseCom(client);
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(pwfx);
            }
        }

        private static byte[] _rawAudioScratch = new byte[65536];
        private static float[] _floatScratch = new float[16384];
        private static short[] _shortScratch = new short[16384];
        private static int[] _intScratch = new int[16384];

        private static int DrainStreamMono(LoopbackStream st, ref float[] dst)
        {
            if (st?.Capture == null || st.Invalidated) return 0;
            int totalFrames = 0;

            HRESULT hr = st.Capture.GetNextPacketSize(out uint packetSize);
            if (hr.Value == AudioVizInterop.AUDCLNT_E_DEVICE_INVALIDATED || hr.Value == AudioVizInterop.AUDCLNT_E_SERVICE_NOT_RUNNING)
            {
                st.Invalidated = true;
                return 0;
            }
            if (hr.IsError || packetSize == 0) return 0;

            int guard = 0;
            while (packetSize > 0 && guard++ < 16)
            {
                HRESULT hrBuf = st.Capture.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint flags, IntPtr.Zero, IntPtr.Zero);
                if (hrBuf.Value == AudioVizInterop.AUDCLNT_E_DEVICE_INVALIDATED || hrBuf.Value == AudioVizInterop.AUDCLNT_E_SERVICE_NOT_RUNNING)
                {
                    st.Invalidated = true;
                    break;
                }
                if (hrBuf.IsError) break;

                try
                {
                    if (numFrames > 0)
                    {
                        int frameCount = (int)numFrames;
                        int needed = totalFrames + frameCount;
                        if (needed > dst.Length) Array.Resize(ref dst, Math.Max(needed, dst.Length * 2));

                        bool silent = (flags & AudioVizInterop.AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero;
                        if (silent)
                        {
                            Array.Clear(dst, totalFrames, frameCount);
                        }
                        else
                        {
                            int ch = (int)Math.Max(1u, st.Channels);
                            float invCh = 1f / ch;
                            int sampleCount = frameCount * ch;
                            if (st.IsFloat)
                            {
                                if (sampleCount > _floatScratch.Length) Array.Resize(ref _floatScratch, sampleCount * 2);
                                Marshal.Copy(dataPtr, _floatScratch, 0, sampleCount);
                                for (int f = 0; f < frameCount; f++)
                                {
                                    float sum = 0f;
                                    int baseIdx = f * ch;
                                    for (int c = 0; c < ch; c++) sum += _floatScratch[baseIdx + c];
                                    dst[totalFrames + f] = sum * invCh;
                                }
                            }
                            else if (st.BitsPerSample == 16)
                            {
                                if (sampleCount > _shortScratch.Length) Array.Resize(ref _shortScratch, sampleCount * 2);
                                Marshal.Copy(dataPtr, _shortScratch, 0, sampleCount);
                                for (int f = 0; f < frameCount; f++)
                                {
                                    float sum = 0f;
                                    int baseIdx = f * ch;
                                    for (int c = 0; c < ch; c++) sum += _shortScratch[baseIdx + c] / 32768f;
                                    dst[totalFrames + f] = sum * invCh;
                                }
                            }
                            else if (st.BitsPerSample == 32)
                            {
                                if (sampleCount > _intScratch.Length) Array.Resize(ref _intScratch, sampleCount * 2);
                                Marshal.Copy(dataPtr, _intScratch, 0, sampleCount);
                                for (int f = 0; f < frameCount; f++)
                                {
                                    float sum = 0f;
                                    int baseIdx = f * ch;
                                    for (int c = 0; c < ch; c++) sum += _intScratch[baseIdx + c] / 2147483648f;
                                    dst[totalFrames + f] = sum * invCh;
                                }
                            }
                            else if (st.BitsPerSample == 24)
                            {
                                int byteCount = sampleCount * 3;
                                if (byteCount > _rawAudioScratch.Length) Array.Resize(ref _rawAudioScratch, byteCount * 2);
                                Marshal.Copy(dataPtr, _rawAudioScratch, 0, byteCount);
                                for (int f = 0; f < frameCount; f++)
                                {
                                    float sum = 0f;
                                    int baseIdx = f * ch * 3;
                                    for (int c = 0; c < ch; c++)
                                    {
                                        int o = baseIdx + c * 3;
                                        int v = _rawAudioScratch[o] | (_rawAudioScratch[o + 1] << 8) | ((sbyte)_rawAudioScratch[o + 2] << 16);
                                        sum += v / 8388608f;
                                    }
                                    dst[totalFrames + f] = sum * invCh;
                                }
                            }
                            else
                            {
                                Array.Clear(dst, totalFrames, frameCount);
                            }
                        }
                        totalFrames += frameCount;
                    }
                }
                finally
                {
                    st.Capture.ReleaseBuffer(numFrames);
                }

                hr = st.Capture.GetNextPacketSize(out packetSize);
                if (hr.Value == AudioVizInterop.AUDCLNT_E_DEVICE_INVALIDATED || hr.Value == AudioVizInterop.AUDCLNT_E_SERVICE_NOT_RUNNING)
                {
                    st.Invalidated = true;
                    break;
                }
                if (hr.IsError) break;
            }

            return totalFrames;
        }

        private static bool IsUnsupportedProcessLoopbackHr(int hr)
        {
            return hr == unchecked((int)0x80070057) // E_INVALIDARG (Win10 < 20348)
                || hr == unchecked((int)0x80070032) // ERROR_NOT_SUPPORTED
                || hr == unchecked((int)0x80004001) // E_NOTIMPL
                || hr == unchecked((int)0x80004002); // E_NOINTERFACE
        }

        private static IMMDevice ResolveRenderDevice(IMMDeviceEnumerator enumerator, string deviceIdOrName)
        {
            if (enumerator == null) return null;
            if (!string.IsNullOrWhiteSpace(deviceIdOrName) && !string.Equals(deviceIdOrName, "Default", StringComparison.OrdinalIgnoreCase))
            {
                if (enumerator.GetDevice(deviceIdOrName, out IMMDevice byId).IsSuccess && byId != null)
                {
                    if (byId.GetState(out uint state).IsSuccess && state == AudioVizInterop.DEVICE_STATE_ACTIVE)
                        return byId;
                    ReleaseCom(byId);
                }

                // 同時容錯比對友善名稱
                if (enumerator.EnumAudioEndpoints(
                    __MIDL___MIDL_itf_mmdeviceapi_0000_0000_0001.eRender,
                    AudioVizInterop.DEVICE_STATE_ACTIVE,
                    out IMMDeviceCollection col).IsSuccess && col != null)
                {
                    try
                    {
                        col.GetCount(out uint count);
                        for (uint i = 0; i < count; i++)
                        {
                            if (!col.Item(i, out IMMDevice d).IsSuccess || d == null) continue;
                            string name = AudioVizInterop.GetDeviceFriendlyName(d);
                            if (string.Equals(name, deviceIdOrName, StringComparison.OrdinalIgnoreCase))
                                return d;
                            ReleaseCom(d);
                        }
                    }
                    finally { ReleaseCom(col); }
                }
            }

            if (enumerator.GetDefaultAudioEndpoint(
                __MIDL___MIDL_itf_mmdeviceapi_0000_0000_0001.eRender,
                __MIDL___MIDL_itf_mmdeviceapi_0000_0000_0002.eConsole,
                out IMMDevice def).IsSuccess)
            {
                return def;
            }
            return null;
        }

        private static string GetNormalizedExeName(uint pid)
        {
            string exePath = AudioVizInterop.TryGetProcessExePath(pid);
            if (!string.IsNullOrEmpty(exePath))
                return AudioVizConfig.NormalizeProcessName(exePath);
            return TryGetProcessNameByPid(pid);
        }

        private static string TryGetProcessNameByPid(uint pid)
        {
            try
            {
                using var p = Process.GetProcessById((int)pid);
                return AudioVizConfig.NormalizeProcessName(p.ProcessName);
            }
            catch { return ""; }
        }

        private static string FriendlyDisplayName(string exePath, string procName)
        {
            if (!string.IsNullOrEmpty(exePath))
            {
                string desc = FileDescriptionResolver.Resolve(exePath);
                if (!string.IsNullOrWhiteSpace(desc)) return desc.Trim();
            }
            string stem = Path.GetFileNameWithoutExtension(procName);
            if (string.IsNullOrEmpty(stem)) return procName;
            return char.ToUpperInvariant(stem[0]) + stem.Substring(1);
        }

        private static void ClearStreams(List<LoopbackStream> streams)
        {
            for (int i = 0; i < streams.Count; i++)
                streams[i]?.Dispose();
            streams.Clear();
        }

        private static void ReleaseCom(object obj)
        {
            if (obj != null && Marshal.IsComObject(obj))
            {
                try { Marshal.ReleaseComObject(obj); } catch { }
            }
        }
    }
}
