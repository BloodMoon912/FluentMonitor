using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FluentMonitor
{
    /// <summary>
    /// 透過 Windows 官方 XAML Diagnostics API（<c>InitializeXamlDiagnosticsEx</c>）載入
    /// <c>FluentMonitor.TaskbarTap.dll</c> 至 <c>explorer.exe</c>，並以 Named Pipe 同步主工作列
    /// <c>StartButton.Margin.Right</c>，讓 Win11 XAML 引擎原生將開始按鈕右側的 App 圖示平順推開。
    /// <para>
    /// 設計準則（經 TranslucentTB ExplorerTAP 與 Windhawk 原始碼驗證）：
    /// 1. 零 Windhawk 依賴、零 PDB 符號下載，任何未安裝 Windhawk 的機器均可運作。
    /// 2. 嚴格與 Windhawk 相容：掛載前掃描 <c>explorer.exe</c> 模組，放行不佔用 XAML Diagnostics 的
    ///    Windhawk 模組（如 <c>taskbar-clock-customization</c>、<c>taskbar-icon-separators</c>），
    ///    若偵測到互斥的 XAML Diagnostics 消費者（<c>windows-11-taskbar-styler</c>、<c>ExplorerTAP</c>）
    ///    則主動避讓不破壞使用者現有樣式；且僅調整 <c>StartButton.Margin.Right</c>、完整保留 Left/Top/Bottom。
    /// 3. 每次呼叫 <c>InitializeXamlDiagnosticsEx</c> 必須使用全新執行緒（Windows.UI.Xaml.dll 每執行緒僅允許
    ///    初始化一次），並等待 <c>DesktopWindowContentBridge</c> 就緒後掃描 <c>VisualDiagConnection1..64</c>。
    /// 4. 程式退出或管線中斷時 TAP 端立即自動歸零還原；掛載後 30 秒內若偵測到 Explorer 重啟則立即熔斷。
    /// </para>
    /// </summary>
    internal sealed class TaskbarSpacerClient : IDisposable
    {
        private const string PipeName = "FluentMonitor.TaskbarSpacer.v6";
        private const string TapDllName = "FluentMonitor.TaskbarTap.dll";
        private static readonly Guid TapClsid = new Guid("e49a7b46-ad8f-4c27-e06d-8f1d6b9e4572");
        private const int HRESULT_ERROR_NOT_FOUND = unchecked((int)0x80070490);

        private readonly object _sync = new object();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private Thread _worker;
        private volatile bool _disposed;
        private double _desiredDip;
        private double _lastSentDip = double.NaN;
        private int _lastCount = -1;
        private uint _attachedExplorerPid;
        private uint _lastInjectedPid;
        private long _lastInjectTickMs;
        private bool _circuitBroken;
        private bool _scannedAllEndpoints;
        private NamedPipeClientStream _pipe;
        private StreamWriter _writer;
        private StreamReader _reader;
        private Action _onSpaceApplied;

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

                // 只有在真正需要推開（> 0）或已經建立連線需要歸零時才啟動背景執行緒
                if (clamped <= 0.0 && _pipe == null && _worker == null)
                    return;

                if (_worker == null)
                {
                    _worker = new Thread(WorkerLoop)
                    {
                        IsBackground = true,
                        Name = "TaskbarSpacerClient",
                    };
                    _worker.Start();
                }
            }
            _wake.Set();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_sync) { _desiredDip = 0.0; }
            _wake.Set();
            try { _worker?.Join(800); } catch { }
            ClosePipe();
            try { _wake.Dispose(); } catch { }
        }

        private void WorkerLoop()
        {
            while (true)
            {
                double target;
                bool exiting;
                lock (_sync)
                {
                    target = _desiredDip;
                    exiting = _disposed;
                }

                if (exiting)
                {
                    TrySendValue(0.0, logTransition: false, out _);
                    ClosePipe();
                    return;
                }

                if (_circuitBroken)
                {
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
                        Logger.Error($"TaskbarSpacer：偵測到掛載後 {sinceInject}ms 內 explorer.exe PID 變更（{_lastInjectedPid}→{explorerPid}），已啟動保護熔斷停止重掛");
                        continue;
                    }
                }
                if (explorerPid != 0 && _attachedExplorerPid != 0 && explorerPid != _attachedExplorerPid)
                {
                    ClosePipe();
                    _attachedExplorerPid = 0;
                    _lastSentDip = double.NaN;
                    _lastCount = -1;
                    _scannedAllEndpoints = false;
                }

                if (target > 0.5)
                {
                    if ((_pipe == null || !_pipe.IsConnected) && explorerPid != 0 && bridgeReady)
                    {
                        if (EnsureConnected(explorerPid))
                        {
                            _attachedExplorerPid = explorerPid;
                            _lastSentDip = double.NaN;
                        }
                    }

                    if (_pipe != null && _pipe.IsConnected)
                    {
                        bool changed = double.IsNaN(_lastSentDip) || Math.Abs(_lastSentDip - target) >= 0.25;
                        int prevCount = _lastCount;
                        if (TrySendValue(target, logTransition: changed, out int curCount))
                        {
                            _lastSentDip = target;
                            _lastCount = curCount;
                            if (prevCount > 0 && curCount == 0 && explorerPid != 0 && bridgeReady)
                            {
                                // Windows 11 因 DPI / 主題 / 螢幕熱插拔重建工作列 XAML 樹導致舊 StartButton 失效：自動重新探測
                                Logger.Info("TaskbarSpacer：StartButton 視覺節點已重建，重新掛載取得新節點");
                                _scannedAllEndpoints = false;
                                ProbeEndpointsOnFreshThreads(explorerPid, startSlot: 1);
                            }
                            else if (changed || (prevCount <= 0 && curCount > 0))
                            {
                                try { _onSpaceApplied?.Invoke(); } catch { }
                            }
                        }
                        else
                        {
                            ClosePipe();
                            _lastSentDip = double.NaN;
                            _lastCount = -1;
                        }
                    }
                }
                else if (_pipe != null && _pipe.IsConnected)
                {
                    if (double.IsNaN(_lastSentDip) || _lastSentDip > 0.25)
                    {
                        TrySendValue(0.0, logTransition: true, out _);
                        _lastSentDip = 0.0;
                        try { _onSpaceApplied?.Invoke(); } catch { }
                    }
                }

                int waitMs = (target > 0.5 && _pipe != null && _pipe.IsConnected && _lastCount == 0) ? 350 : 2000;
                _wake.WaitOne(waitMs);
            }
        }

        /// <summary>
        /// 檢查 explorer.exe 已載入的模組：
        /// - 記錄相容共存的 Windhawk 模組（如 taskbar-clock-customization、taskbar-icon-separators）。
        /// - 若偵測到互斥佔用 Windows.UI.Xaml XAML Diagnostics 通道的模組（windows-11-taskbar-styler /
        ///   TranslucentTB ExplorerTAP / ExplorerBlurMica），回傳衝突模組名並主動避讓，避免破壞使用者既有外掛。
        /// </summary>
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
                    Logger.Info($"TaskbarSpacer：偵測到相容 Windhawk 模組（{string.Join(", ", compatibleWhMods)}），可安全共存");
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"TaskbarSpacer 檢視 explorer 模組清單略過：{ex.Message}");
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
                    $"TaskbarSpacer：偵測到 {conflict} 正在使用 Windows XAML Diagnostics 通道；為避免衝突已主動停用自動讓位");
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

        /// <summary>
        /// 依 TranslucentTB / Windhawk 驗證規則：XAML Diagnostics 在每個呼叫執行緒僅能初始化一次，
        /// 因此每個 VisualDiagConnection 編號都必須開啟獨立的新執行緒呼叫 InitializeXamlDiagnosticsEx。
        /// </summary>
        private void ProbeEndpointsOnFreshThreads(uint explorerPid, int startSlot)
        {
            _scannedAllEndpoints = true;
            string srcTapPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, TapDllName);
            if (!File.Exists(srcTapPath))
            {
                Logger.WarnOnce("taskbar-tap-missing", $"找不到 {TapDllName}（預期路徑：{srcTapPath}），開始按鈕右側無法自動推開圖示");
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
                    Logger.Info($"TaskbarSpacer：已透過官方 XAML Diagnostics（{endpoint}）掛載至 explorer.exe (PID={explorerPid})");

                    if (_pipe == null || !_pipe.IsConnected)
                    {
                        for (int attempt = 0; attempt < 8 && !_disposed; attempt++)
                        {
                            Thread.Sleep(100);
                            if (TryConnectPipe(200)) break;
                        }
                    }

                    // 給背景 AdviseVisualTreeChange 一點時間在 UI 執行緒掃完工作列樹
                    for (int poll = 0; poll < 5 && !_disposed; poll++)
                    {
                        Thread.Sleep(120);
                        if (_pipe != null && _pipe.IsConnected && TryPing(out int count, out string reply))
                        {
                            if (count > 0)
                            {
                                Logger.Info($"TaskbarSpacer：於 {endpoint} 命中主工作列 StartButton（{reply}）");
                                return;
                            }
                            if (poll == 4)
                            {
                                Logger.Info($"TaskbarSpacer：{endpoint} 尚未回報 StartButton（{reply}），續探下一個端點");
                            }
                        }
                    }
                }
                else
                {
                    Logger.Debug($"TaskbarSpacer：{endpoint} 回傳 hr=0x{hr:X8}");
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
                _writer = new StreamWriter(pipe, new UTF8Encoding(false), 256, leaveOpen: true) { AutoFlush = true };
                _reader = new StreamReader(pipe, Encoding.UTF8, false, 256, leaveOpen: true);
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
            if (_pipe == null || !_pipe.IsConnected || _writer == null || _reader == null)
                return false;
            try
            {
                _writer.Write("PING\n");
                reply = _reader.ReadLine();
                count = ParseCount(reply);
                return reply != null && reply.StartsWith("OK", StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        private bool TrySendValue(double dip, bool logTransition, out int count)
        {
            count = 0;
            if (_pipe == null || !_pipe.IsConnected || _writer == null || _reader == null)
                return false;
            try
            {
                _writer.Write($"SET {dip:F1}\n");
                string reply = _reader.ReadLine();
                count = ParseCount(reply);
                if (logTransition || (_lastCount <= 0 && count > 0))
                {
                    Logger.Info($"TaskbarSpacer：StartButton 右側讓位設為 {dip:F0} DIP（TAP 回覆：{reply ?? "null"}）");
                }
                return reply != null && reply.StartsWith("OK", StringComparison.Ordinal);
            }
            catch (Exception ex)
            {
                Logger.Debug($"TaskbarSpacer 管線寫入失敗：{ex.Message}");
                return false;
            }
        }

        private static int ParseCount(string reply)
        {
            if (reply == null) return 0;
            int idx = reply.IndexOf("count=", StringComparison.Ordinal);
            if (idx < 0) return 0;
            int start = idx + 6;
            int end = start;
            while (end < reply.Length && char.IsDigit(reply[end])) end++;
            return (end > start && int.TryParse(reply.Substring(start, end - start), out int c)) ? c : 0;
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
