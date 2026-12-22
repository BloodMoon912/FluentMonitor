using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FluentMonitor
{
    /// <summary>
    /// 透過 Windows 官方 XAML Diagnostics API（<c>InitializeXamlDiagnosticsEx</c>）載入
    /// <c>FluentMonitor.TaskbarTap.dll</c> 至 <c>explorer.exe</c>，並以單一 Named Pipe（v7）同步驅動三項 Win11 工作列擴充：
    /// <list type="number">
    /// <item>主工作列 <c>StartButton.Margin.Right</c> 原生讓位（RightOfStart）。</item>
    /// <item>工作列時鐘自訂（<c>SystemTray.DateTimeIconContent</c> 文字、字體樣式與工具提示）。</item>
    /// <item>工作列圖示分隔線（行程內 <c>IPinManagerInterop3</c> 釘選管理與 <c>Taskbar.TaskListButton</c> 窄寬／無 Hover 樣式）。</item>
    /// </list>
    /// <para>
    /// 當三項功能皆未啟用時不啟動背景執行緒、不掛載 TAP（零常駐開銷）；退出或斷線時自動還原開始按鈕讓位與原版時鐘，
    /// 但保留已釘選的圖示分隔線位置以跨重啟維持使用者拖曳排序。
    /// </para>
    /// </summary>
    internal sealed class TaskbarSpacerClient : IDisposable
    {
        private const string PipeName = "FluentMonitor.TaskbarTap.v7";
        private const string TapDllName = "FluentMonitor.TaskbarTap.dll";
        private static readonly Guid TapClsid = new Guid("e49a7b46-ad8f-4c27-e06d-8f1d6b9e4572");
        private const int HRESULT_ERROR_NOT_FOUND = unchecked((int)0x80070490);

        private sealed class PendingCommand
        {
            public string WireLine;
            public TaskCompletionSource<int> Tcs;
        }

        private readonly object _sync = new object();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly Queue<PendingCommand> _commandQueue = new Queue<PendingCommand>();
        private Thread _worker;
        private volatile bool _disposed;

        // Desired state (guarded by _sync)
        private double _desiredDip;
        private bool _clockEnabled;
        private string _clockPayloadB64;
        private int _clockDesiredVersion;
        private bool _sepEnabled;
        private double _sepWidthDip = 20.0;
        private string _sepRemoveLabel = "Remove separator";
        private int _sepDesiredVersion;
        private bool _sepRefreshRequested;

        // Applied state (worker thread only)
        private double _lastSentDip = double.NaN;
        private int _lastSentClockVersion = -1;
        private bool _lastSentClockEnabled;
        private int _lastSentSepVersion = -1;
        private bool _lastSentSepEnabled;
        private int _lastCount = -1;
        private int _lastClockNodes;
        private int _lastSepButtons;
        private long _lastSepPeriodicRefreshMs;
        private uint _attachedExplorerPid;
        private uint _lastInjectedPid;
        private long _lastInjectTickMs;
        private bool _circuitBroken;
        private bool _scannedAllEndpoints;
        private NamedPipeClientStream _pipe;
        private StreamWriter _writer;
        private StreamReader _reader;
        private readonly Action _onSpaceApplied;

        public event Action<string> SeparatorRemoveRequested;

        public bool IsConnected => _pipe != null && _pipe.IsConnected;
        public int LastClockNodeCount => _lastClockNodes;
        public int LastSeparatorButtonCount => _lastSepButtons;

        public TaskbarSpacerClient(Action onSpaceApplied = null)
        {
            _onSpaceApplied = onSpaceApplied;
        }

        public void SetRightOfStartWidthDip(double widthDip)
        {
            if (_disposed) return;
            double clamped = widthDip <= 0.5 ? 0.0 : Math.Clamp(Math.Ceiling(widthDip), 0.0, 900.0);

            lock (_sync)
            {
                if (Math.Abs(_desiredDip - clamped) < 0.25 && _worker != null)
                    return;
                _desiredDip = clamped;
                if (!ShouldKeepWorkerAliveLocked()) return;
                EnsureWorkerStartedLocked();
            }
            _wake.Set();
        }

        public void SetClockPayload(string base64Payload)
        {
            if (_disposed || string.IsNullOrEmpty(base64Payload)) return;
            lock (_sync)
            {
                if (_clockEnabled && string.Equals(_clockPayloadB64, base64Payload, StringComparison.Ordinal))
                    return;
                _clockEnabled = true;
                _clockPayloadB64 = base64Payload;
                _clockDesiredVersion++;
                EnsureWorkerStartedLocked();
            }
            _wake.Set();
        }

        public void ClearClock()
        {
            if (_disposed) return;
            lock (_sync)
            {
                if (!_clockEnabled && _worker == null) return;
                _clockEnabled = false;
                _clockPayloadB64 = null;
                _clockDesiredVersion++;
                if (!ShouldKeepWorkerAliveLocked()) return;
                EnsureWorkerStartedLocked();
            }
            _wake.Set();
        }

        public void SetSeparatorConfig(bool enabled, double widthDip, string removeMenuLabel)
        {
            if (_disposed) return;
            double w = Math.Clamp(widthDip, 1.0, 1000.0);
            string lbl = string.IsNullOrWhiteSpace(removeMenuLabel) ? "Remove separator" : removeMenuLabel.Trim();
            lock (_sync)
            {
                if (!enabled && !_sepEnabled && _worker == null) return;
                _sepEnabled = enabled;
                _sepWidthDip = w;
                _sepRemoveLabel = lbl;
                _sepDesiredVersion++;
                if (!ShouldKeepWorkerAliveLocked()) return;
                EnsureWorkerStartedLocked();
            }
            _wake.Set();
        }

        public void RequestSeparatorRefresh()
        {
            if (_disposed) return;
            lock (_sync)
            {
                if (!_sepEnabled && !_clockEnabled) return;
                _sepRefreshRequested = true;
                EnsureWorkerStartedLocked();
            }
            _wake.Set();
        }

        public Task<int> PinSeparatorAsync(string shortcutPath)
        {
            if (_disposed || string.IsNullOrWhiteSpace(shortcutPath))
                return Task.FromResult(unchecked((int)0x80070057));
            string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(shortcutPath));
            return EnqueueTapCommandAsync("SEP_PIN " + b64);
        }

        public Task<int> UnpinSeparatorAsync(string shortcutPath)
        {
            if (_disposed || string.IsNullOrWhiteSpace(shortcutPath))
                return Task.FromResult(unchecked((int)0x80070057));
            string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(shortcutPath));
            return EnqueueTapCommandAsync("SEP_UNPIN " + b64);
        }

        public Task<int> MoveSeparatorAsync(string shortcutPath, int targetIndex)
        {
            if (_disposed || string.IsNullOrWhiteSpace(shortcutPath) || targetIndex < 0)
                return Task.FromResult(unchecked((int)0x80070057));
            string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(shortcutPath));
            return EnqueueTapCommandAsync($"SEP_MOVE {targetIndex} {b64}");
        }

        private Task<int> EnqueueTapCommandAsync(string wireLine)
        {
            var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_sync)
            {
                if (_disposed)
                {
                    tcs.TrySetResult(unchecked((int)0x80004005));
                    return tcs.Task;
                }
                _commandQueue.Enqueue(new PendingCommand { WireLine = wireLine, Tcs = tcs });
                EnsureWorkerStartedLocked();
            }
            _wake.Set();
            return tcs.Task;
        }

        private bool ShouldKeepWorkerAliveLocked()
            => _desiredDip > 0.5 || _clockEnabled || _sepEnabled || _commandQueue.Count > 0 || _pipe != null || _worker != null;

        private void EnsureWorkerStartedLocked()
        {
            if (_worker != null) return;
            _worker = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "TaskbarTapClient",
            };
            _worker.Start();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            List<PendingCommand> pending = null;
            lock (_sync)
            {
                _desiredDip = 0.0;
                _clockEnabled = false;
                _sepEnabled = false;
                if (_commandQueue.Count > 0)
                {
                    pending = new List<PendingCommand>(_commandQueue);
                    _commandQueue.Clear();
                }
            }
            if (pending != null)
            {
                foreach (var cmd in pending)
                    cmd.Tcs.TrySetResult(unchecked((int)0x80004004));
            }
            _wake.Set();
            try { _worker?.Join(1000); } catch { }
            ClosePipe();
            try { _wake.Dispose(); } catch { }
        }

        private void WorkerLoop()
        {
            while (true)
            {
                double targetDip;
                bool clockOn;
                string clockB64;
                int clockVer;
                bool sepOn;
                double sepW;
                string sepLabel;
                int sepVer;
                bool wantRefresh;
                bool hasCmds;
                bool exiting;

                lock (_sync)
                {
                    targetDip = _desiredDip;
                    clockOn = _clockEnabled;
                    clockB64 = _clockPayloadB64;
                    clockVer = _clockDesiredVersion;
                    sepOn = _sepEnabled;
                    sepW = _sepWidthDip;
                    sepLabel = _sepRemoveLabel;
                    sepVer = _sepDesiredVersion;
                    wantRefresh = _sepRefreshRequested;
                    _sepRefreshRequested = false;
                    hasCmds = _commandQueue.Count > 0;
                    exiting = _disposed;
                }

                if (exiting)
                {
                    if (_pipe != null && _pipe.IsConnected)
                    {
                        TrySendValue(0.0, logTransition: false, out _);
                        TrySendRawCommand("CLOCK_OFF", out _);
                    }
                    ClosePipe();
                    return;
                }

                if (_circuitBroken)
                {
                    FailAllQueuedCommands(unchecked((int)0x80004005));
                    _wake.WaitOne(5000);
                    continue;
                }

                uint explorerPid = GetPrimaryTaskbarExplorerPid(out bool bridgeReady);
                if (explorerPid != 0 && _lastInjectedPid != 0 && explorerPid != _lastInjectedPid)
                {
                    long sinceInject = Environment.TickCount64 - _lastInjectTickMs;
                    if (sinceInject >= 0 && sinceInject < 30_000)
                    {
                        _circuitBroken = true;
                        ClosePipe();
                        FailAllQueuedCommands(unchecked((int)0x80004005));
                        Logger.Error($"TaskbarTap：偵測到掛載後 {sinceInject}ms 內 explorer.exe PID 變更（{_lastInjectedPid}→{explorerPid}），已啟動保護熔斷停止重掛");
                        continue;
                    }
                }
                if (explorerPid != 0 && _attachedExplorerPid != 0 && explorerPid != _attachedExplorerPid)
                {
                    ClosePipe();
                    _attachedExplorerPid = 0;
                    ResetAppliedState();
                    _scannedAllEndpoints = false;
                }

                bool needTap = targetDip > 0.5 || clockOn || sepOn || hasCmds;

                if (needTap && (_pipe == null || !_pipe.IsConnected) && explorerPid != 0 && bridgeReady)
                {
                    if (EnsureConnected(explorerPid))
                    {
                        _attachedExplorerPid = explorerPid;
                        ResetAppliedState();
                    }
                    else if (hasCmds)
                    {
                        FailAllQueuedCommands(unchecked((int)0x80070490));
                    }
                }

                if (_pipe != null && _pipe.IsConnected)
                {
                    bool ok = true;

                    // 1. Spacer (StartButton.Margin.Right)
                    if (targetDip > 0.5)
                    {
                        bool changed = double.IsNaN(_lastSentDip) || Math.Abs(_lastSentDip - targetDip) >= 0.25;
                        int prevCount = _lastCount;
                        if (TrySendValue(targetDip, logTransition: changed, out int curCount))
                        {
                            _lastSentDip = targetDip;
                            _lastCount = curCount;
                            if (prevCount > 0 && curCount == 0 && explorerPid != 0 && bridgeReady)
                            {
                                Logger.Info("TaskbarTap：StartButton 視覺節點已重建，重新掛載取得新節點");
                                _scannedAllEndpoints = false;
                                ProbeEndpointsOnFreshThreads(explorerPid, startSlot: 1);
                            }
                            else if (changed || (prevCount <= 0 && curCount > 0))
                            {
                                try { _onSpaceApplied?.Invoke(); } catch { }
                            }
                        }
                        else ok = false;
                    }
                    else if (double.IsNaN(_lastSentDip) || _lastSentDip > 0.25)
                    {
                        if (TrySendValue(0.0, logTransition: !double.IsNaN(_lastSentDip), out _))
                        {
                            _lastSentDip = 0.0;
                            try { _onSpaceApplied?.Invoke(); } catch { }
                        }
                        else ok = false;
                    }

                    // 2. Clock customization
                    if (ok && (clockVer != _lastSentClockVersion || clockOn != _lastSentClockEnabled))
                    {
                        if (clockOn && !string.IsNullOrEmpty(clockB64))
                        {
                            ok = TrySendRawCommand("CLOCK_APPLY " + clockB64, out string reply);
                            if (ok)
                            {
                                _lastSentClockVersion = clockVer;
                                _lastSentClockEnabled = true;
                                ParseTelemetryAndEmitRemoved(reply);
                            }
                        }
                        else if (_lastSentClockEnabled || _lastSentClockVersion >= 0)
                        {
                            ok = TrySendRawCommand("CLOCK_OFF", out string reply);
                            if (ok)
                            {
                                _lastSentClockVersion = clockVer;
                                _lastSentClockEnabled = false;
                                ParseTelemetryAndEmitRemoved(reply);
                            }
                        }
                        else
                        {
                            _lastSentClockVersion = clockVer;
                            _lastSentClockEnabled = false;
                        }
                    }

                    // 3. Separator styling config
                    if (ok && (sepVer != _lastSentSepVersion || sepOn != _lastSentSepEnabled))
                    {
                        string lblB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(sepLabel ?? "Remove separator"));
                        string line = FormattableString.Invariant($"SEP_CONFIG {(sepOn ? 1 : 0)} {sepW:F1} {lblB64}");
                        ok = TrySendRawCommand(line, out string reply);
                        if (ok)
                        {
                            _lastSentSepVersion = sepVer;
                            _lastSentSepEnabled = sepOn;
                            ParseTelemetryAndEmitRemoved(reply);
                        }
                    }

                    // 4. Queued imperative commands (SEP_PIN / SEP_UNPIN / SEP_MOVE)
                    while (ok)
                    {
                        PendingCommand cmd = null;
                        lock (_sync)
                        {
                            if (_commandQueue.Count > 0) cmd = _commandQueue.Dequeue();
                        }
                        if (cmd == null) break;

                        if (TrySendRawCommand(cmd.WireLine, out string reply))
                        {
                            int hr = ParseHrHex(reply);
                            ParseTelemetryAndEmitRemoved(reply);
                            cmd.Tcs.TrySetResult(hr);
                        }
                        else
                        {
                            ok = false;
                            cmd.Tcs.TrySetResult(unchecked((int)0x80004005));
                        }
                    }

                    // 5. Explicit or periodic refresh (restyles recycled TaskListButtons + drains right-click removals)
                    long nowMs = Environment.TickCount64;
                    bool periodicDue = sepOn && (nowMs - _lastSepPeriodicRefreshMs >= 1500);
                    bool clockRetryDue = clockOn && _lastClockNodes == 0 && (nowMs - _lastSepPeriodicRefreshMs >= 1500);
                    if (ok && (wantRefresh || periodicDue || clockRetryDue))
                    {
                        _lastSepPeriodicRefreshMs = nowMs;
                        if (TrySendRawCommand("SEP_REFRESH", out string reply))
                            ParseTelemetryAndEmitRemoved(reply);
                        else
                            ok = false;
                    }

                    if (!ok)
                    {
                        ClosePipe();
                        ResetAppliedState();
                    }
                }

                int waitMs = (targetDip > 0.5 && _pipe != null && _pipe.IsConnected && _lastCount == 0) ? 350
                    : (sepOn || (clockOn && _lastClockNodes == 0)) ? 1000
                    : 2000;
                _wake.WaitOne(waitMs);
            }
        }

        private void ResetAppliedState()
        {
            _lastSentDip = double.NaN;
            _lastSentClockVersion = -1;
            _lastSentClockEnabled = false;
            _lastSentSepVersion = -1;
            _lastSentSepEnabled = false;
            _lastCount = -1;
            _lastClockNodes = 0;
            _lastSepButtons = 0;
        }

        private void FailAllQueuedCommands(int hr)
        {
            List<PendingCommand> list = null;
            lock (_sync)
            {
                if (_commandQueue.Count > 0)
                {
                    list = new List<PendingCommand>(_commandQueue);
                    _commandQueue.Clear();
                }
            }
            if (list != null)
            {
                foreach (var c in list) c.Tcs.TrySetResult(hr);
            }
        }

        private static bool HasConflictingXamlDiagnosticsConsumer(uint explorerPid, out string conflictingModule)
        {
            conflictingModule = null;
            try
            {
                using var proc = Process.GetProcessById((int)explorerPid);
                var compatibleWhMods = new List<string>();
                foreach (ProcessModule mod in proc.Modules)
                {
                    string name = mod.ModuleName ?? "";
                    string path = mod.FileName ?? "";

                    if (name.IndexOf("windows-11-taskbar-styler", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("ExplorerTAP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("ExplorerBlurMica", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        conflictingModule = name;
                        return true;
                    }

                    if (path.IndexOf("Windhawk", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        compatibleWhMods.Add(name);
                    }
                }

                if (compatibleWhMods.Count > 0)
                {
                    Logger.Info($"TaskbarTap：偵測到 Windhawk 模組（{string.Join(", ", compatibleWhMods)}），若同時啟用同名時鐘／分隔線模組請擇一使用");
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"TaskbarTap 檢視 explorer 模組清單略過：{ex.Message}");
            }
            return false;
        }

        private bool EnsureConnected(uint explorerPid)
        {
            if (TryConnectPipe(250))
            {
                if (_lastCount <= 0 && !_scannedAllEndpoints && explorerPid != 0)
                    ProbeEndpointsOnFreshThreads(explorerPid, startSlot: 1);
                return true;
            }

            if (explorerPid == 0)
                return false;

            if (HasConflictingXamlDiagnosticsConsumer(explorerPid, out string conflict))
            {
                Logger.WarnOnce("taskbar-tap-conflict-" + conflict,
                    $"TaskbarTap：偵測到 {conflict} 正在使用 Windows XAML Diagnostics 通道；為避免衝突已主動停用 TAP 掛載");
                _scannedAllEndpoints = true;
                return false;
            }

            ProbeEndpointsOnFreshThreads(explorerPid, startSlot: 1);

            if (_pipe != null && _pipe.IsConnected)
                return true;

            for (int attempt = 0; attempt < 6 && !_disposed; attempt++)
            {
                Thread.Sleep(120);
                if (TryConnectPipe(250))
                    return true;
            }

            return false;
        }

        private void ProbeEndpointsOnFreshThreads(uint explorerPid, int startSlot)
        {
            _scannedAllEndpoints = true;
            string srcTapPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, TapDllName);
            if (!File.Exists(srcTapPath))
            {
                Logger.WarnOnce("taskbar-tap-missing", $"找不到 {TapDllName}（預期路徑：{srcTapPath}），Win11 工作列原生擴充（讓位／時鐘／分隔線）無法掛載");
                return;
            }
            string tapPath = StageShadowCopy(srcTapPath);

            int attachedSlots = 0;
            int lastHr = 0;

            for (int slot = startSlot; slot <= 64 && !_disposed; slot++)
            {
                string endpoint = "VisualDiagConnection" + slot;
                int hr = CallInitializeXamlDiagnosticsOnFreshThread(endpoint, explorerPid, tapPath);
                lastHr = hr;

                if (hr == HRESULT_ERROR_NOT_FOUND)
                    continue;

                if (hr == 0)
                {
                    attachedSlots++;
                    _lastInjectedPid = explorerPid;
                    _lastInjectTickMs = Environment.TickCount64;
                    Logger.Info($"TaskbarTap：已透過官方 XAML Diagnostics（{endpoint}）掛載至 explorer.exe (PID={explorerPid})");

                    if (_pipe == null || !_pipe.IsConnected)
                    {
                        for (int attempt = 0; attempt < 8 && !_disposed; attempt++)
                        {
                            Thread.Sleep(100);
                            if (TryConnectPipe(200)) break;
                        }
                    }

                    for (int poll = 0; poll < 5 && !_disposed; poll++)
                    {
                        Thread.Sleep(120);
                        if (_pipe != null && _pipe.IsConnected && TryPing(out int count, out string reply))
                        {
                            ParseTelemetryAndEmitRemoved(reply);
                            if (count > 0 || _lastClockNodes > 0)
                            {
                                Logger.Info($"TaskbarTap：於 {endpoint} 命中主工作列樹（{reply}）");
                                return;
                            }
                            if (poll == 4)
                            {
                                Logger.Info($"TaskbarTap：{endpoint} 尚未回報工作列節點（{reply}），續探下一個端點");
                            }
                        }
                    }
                }
                else
                {
                    Logger.Debug($"TaskbarTap：{endpoint} 回傳 hr=0x{hr:X8}");
                }
            }

            if (attachedSlots == 0)
            {
                Logger.WarnOnce("taskbar-tap-init-hr", $"InitializeXamlDiagnosticsEx 未能掛載至 explorer.exe（最後 hr=0x{lastHr:X8}）");
            }
        }

        private static int CallInitializeXamlDiagnosticsOnFreshThread(string endpoint, uint explorerPid, string tapPath)
        {
            int hr = unchecked((int)0x80004005);
            Exception caught = null;
            var t = new Thread(() =>
            {
                try
                {
                    hr = InitializeXamlDiagnosticsEx(endpoint, explorerPid, null, tapPath, TapClsid, null);
                }
                catch (Exception ex)
                {
                    caught = ex;
                }
            })
            {
                IsBackground = true,
                Name = "XamlDiagInit-" + endpoint,
            };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            t.Join(4000);
            if (caught != null)
            {
                Logger.WarnOnce("taskbar-tap-init-ex", "呼叫 InitializeXamlDiagnosticsEx 失敗", caught);
            }
            return hr;
        }

        private bool TryConnectPipe(int timeoutMs)
        {
            NamedPipeClientStream pipe = null;
            try
            {
                pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None);
                pipe.Connect(timeoutMs);
                _pipe = pipe;
                _writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
                _reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
                return true;
            }
            catch
            {
                try { pipe?.Dispose(); } catch { }
                return false;
            }
        }

        private bool TryPing(out int count, out string reply)
        {
            count = 0;
            reply = null;
            if (!TrySendRawCommand("PING", out reply)) return false;
            count = ParseIntField(reply, "count=");
            return true;
        }

        private bool TrySendValue(double dip, bool logTransition, out int count)
        {
            count = 0;
            if (!TrySendRawCommand(FormattableString.Invariant($"SET {dip:F1}"), out string reply))
                return false;
            count = ParseIntField(reply, "count=");
            ParseTelemetryAndEmitRemoved(reply);
            if (logTransition || (_lastCount <= 0 && count > 0))
            {
                Logger.Info($"TaskbarTap：StartButton 右側讓位設為 {dip:F0} DIP（TAP 回覆：{reply ?? "null"}）");
            }
            return true;
        }

        private bool TrySendRawCommand(string line, out string reply)
        {
            reply = null;
            if (_pipe == null || !_pipe.IsConnected || _writer == null || _reader == null)
                return false;
            try
            {
                _writer.Write(line);
                _writer.Write('\n');
                reply = _reader.ReadLine();
                return reply != null && reply.StartsWith("OK", StringComparison.Ordinal);
            }
            catch (Exception ex)
            {
                Logger.Debug($"TaskbarTap 管線寫入失敗：{ex.Message}");
                return false;
            }
        }

        private void ParseTelemetryAndEmitRemoved(string reply)
        {
            if (string.IsNullOrEmpty(reply)) return;
            int clocks = ParseIntField(reply, "clocks=", -1);
            if (clocks >= 0) _lastClockNodes = clocks;
            int seps = ParseIntField(reply, "seps=", -1);
            if (seps >= 0) _lastSepButtons = seps;

            int rStart = reply.IndexOf("removed=[", StringComparison.Ordinal);
            if (rStart < 0) return;
            rStart += 9;
            int rEnd = reply.IndexOf(']', rStart);
            if (rEnd <= rStart) return;
            string csv = reply.Substring(rStart, rEnd - rStart);
            foreach (string rawId in csv.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                string id = rawId.Trim();
                if (id.Length > 0)
                {
                    try { SeparatorRemoveRequested?.Invoke(id); } catch { }
                }
            }
        }

        private static int ParseIntField(string reply, string key, int fallback = 0)
        {
            if (reply == null) return fallback;
            int idx = reply.IndexOf(key, StringComparison.Ordinal);
            if (idx < 0) return fallback;
            int start = idx + key.Length;
            int end = start;
            if (end < reply.Length && reply[end] == '-') end++;
            while (end < reply.Length && char.IsDigit(reply[end])) end++;
            return (end > start && int.TryParse(reply.Substring(start, end - start), out int v)) ? v : fallback;
        }

        private static int ParseHrHex(string reply)
        {
            if (reply == null) return unchecked((int)0x80004005);
            int idx = reply.IndexOf("hr=0x", StringComparison.Ordinal);
            if (idx < 0) return 0;
            int start = idx + 5;
            int end = start;
            while (end < reply.Length && Uri.IsHexDigit(reply[end])) end++;
            if (end > start && uint.TryParse(reply.Substring(start, end - start), System.Globalization.NumberStyles.HexNumber, null, out uint u))
                return unchecked((int)u);
            return unchecked((int)0x80004005);
        }

        private void ClosePipe()
        {
            try { _writer?.Dispose(); } catch { }
            try { _reader?.Dispose(); } catch { }
            try { _pipe?.Dispose(); } catch { }
            _writer = null;
            _reader = null;
            _pipe = null;
        }

        private static string StageShadowCopy(string srcPath)
        {
            try
            {
                var fi = new FileInfo(srcPath);
                string tapDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cache", "tap");
                Directory.CreateDirectory(tapDir);

                foreach (var old in Directory.GetFiles(tapDir, "FluentMonitor.TaskbarTap.*.dll"))
                {
                    try { File.Delete(old); } catch { }
                }

                string staged = Path.Combine(tapDir, $"FluentMonitor.TaskbarTap.{fi.Length}_{fi.LastWriteTimeUtc.Ticks:X}.dll");
                if (!File.Exists(staged))
                {
                    File.Copy(srcPath, staged, overwrite: true);
                }
                return staged;
            }
            catch
            {
                return srcPath;
            }
        }

        private static uint GetPrimaryTaskbarExplorerPid(out bool desktopBridgeReady)
        {
            desktopBridgeReady = false;
            IntPtr tray = FindWindowW("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return 0;
            GetWindowThreadProcessId(tray, out uint pid);
            IntPtr bridge = FindWindowExW(tray, IntPtr.Zero, "Windows.UI.Composition.DesktopWindowContentBridge", null);
            desktopBridgeReady = bridge != IntPtr.Zero;
            return pid;
        }

        [DllImport("Windows.UI.Xaml.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int InitializeXamlDiagnosticsEx(
            string endPointName,
            uint pid,
            string wszDllXamlDiagnostics,
            string wszTAPDllName,
            Guid tapClsid,
            string wszInitializationData);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowW(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowExW(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string lpszWindow);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    }
}
