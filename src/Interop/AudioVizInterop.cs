using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using DirectN;
using Microsoft.Win32;

namespace FluentMonitor
{
    /// <summary>
    /// 原生音訊視覺化 Interop 層：
    /// <list type="bullet">
    /// <item>WASAPI 原生 <see cref="IAudioClientRaw"/>（直接傳遞 <c>IntPtr pFormat</c>，避開 <c>WAVEFORMATEXTENSIBLE</c> 40-byte 截斷陷阱）。</item>
    /// <item>Win11 原生 Process Loopback（<c>ActivateAudioInterfaceAsync</c> + <c>VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK</c> + <c>IAgileObject</c> 回呼）。</item>
    /// <item><see cref="IAudioMeterInformation"/> 與 <see cref="IPropertyStoreRaw"/>（讀取音訊端點友善名稱與每個軟體的即時峰值）。</item>
    /// <item>外部行程桌面 <c>WorkerW</c> 定位（相容 Win10、Win11 21H2–26H2 與 Wallpaper Engine）、全螢幕偵測與無干擾桌布擷取。</item>
    /// </list>
    /// </summary>
    internal static class AudioVizInterop
    {
        public const string VirtualAudioDeviceProcessLoopback = @"VAD\Process_Loopback";

        public static readonly Guid ClsidMMDeviceEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        public static readonly Guid IidIMMDeviceEnumerator = new Guid("A95664D2-9614-4F35-A746-DE8DB63617E6");
        public static readonly Guid IidIAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        public static readonly Guid IidIAudioCaptureClient = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
        public static readonly Guid IidIAudioSessionManager2 = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
        public static readonly Guid IidIAudioMeterInformation = new Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064");
        public static readonly Guid KsDataFormatSubtypeIeeeFloat = new Guid("00000003-0000-0010-8000-00AA00389B71");

        public const uint CLSCTX_ALL = 23;
        public const uint STGM_READ = 0;
        public const uint DEVICE_STATE_ACTIVE = 0x00000001;
        public const ushort WAVE_FORMAT_PCM = 1;
        public const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
        public const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

        public const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        public const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
        public const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
        public const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
        public const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

        public const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
        public const int AUDCLNT_E_SERVICE_NOT_RUNNING = unchecked((int)0x88890010);

        public static readonly PROPERTYKEY PkeyDeviceFriendlyName = new PROPERTYKEY
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 14,
        };

        // ==================== COM 介面定義 ====================

        /// <summary>
        /// 標記 COM 回呼物件為 Agile，讓 <c>ActivateAudioInterfaceAsync</c> 在任何執行緒安全回呼而不卡死。
        /// </summary>
        [ComImport]
        [Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAgileObject
        {
        }

        /// <summary>
        /// 原始 <c>IAudioClient</c> 介面：<c>Initialize</c> 接受 <c>IntPtr pFormat</c> 以完整傳遞 40-byte <c>WAVEFORMATEXTENSIBLE</c>。
        /// </summary>
        [ComImport]
        [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioClientRaw
        {
            [PreserveSig]
            int Initialize(
                int shareMode,
                uint streamFlags,
                long hnsBufferDuration,
                long hnsPeriodicity,
                IntPtr pFormat,
                IntPtr audioSessionGuid);

            [PreserveSig]
            int GetBufferSize(out uint numBufferFrames);

            [PreserveSig]
            int GetStreamLatency(out long phnsLatency);

            [PreserveSig]
            int GetCurrentPadding(out uint numPaddingFrames);

            [PreserveSig]
            int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);

            [PreserveSig]
            int GetMixFormat(out IntPtr ppDeviceFormat);

            [PreserveSig]
            int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

            [PreserveSig]
            int Start();

            [PreserveSig]
            int Stop();

            [PreserveSig]
            int Reset();

            [PreserveSig]
            int SetEventHandle(IntPtr eventHandle);

            [PreserveSig]
            int GetService([MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [ComImport]
        [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioMeterInformation
        {
            [PreserveSig]
            int GetPeakValue(out float pfPeak);

            [PreserveSig]
            int GetMeteringChannelCount(out uint pnChannelCount);

            [PreserveSig]
            int GetChannelsPeakValues(uint u32ChannelCount, [Out, MarshalAs(UnmanagedType.LPArray)] float[] afPeakValues);

            [PreserveSig]
            int QueryHardwareSupport(out uint pdwHardwareSupportMask);
        }

        [ComImport]
        [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IPropertyStoreRaw
        {
            [PreserveSig]
            int GetCount(out uint cProps);

            [PreserveSig]
            int GetAt(uint iProp, out PROPERTYKEY pkey);

            [PreserveSig]
            int GetValue(ref PROPERTYKEY key, out RawPropVariant pv);

            [PreserveSig]
            int SetValue(ref PROPERTYKEY key, ref RawPropVariant propvar);

            [PreserveSig]
            int Commit();
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        public struct RawPropVariant
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(2)] public ushort wReserved1;
            [FieldOffset(4)] public ushort wReserved2;
            [FieldOffset(6)] public ushort wReserved3;
            [FieldOffset(8)] public IntPtr ptrVal;     // VT_LPWSTR (31)
            [FieldOffset(8)] public uint blobSize;     // VT_BLOB (65): BLOB.cbSize
            [FieldOffset(16)] public IntPtr blobData;  // VT_BLOB (65): BLOB.pBlobData (x64 8-byte aligned)
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RawWaveFormatEx
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RawWaveFormatExtensible
        {
            public RawWaveFormatEx Format;
            public ushort wValidBitsPerSample;
            public uint dwChannelMask;
            public Guid SubFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RawProcessLoopbackActivationParams
        {
            public int ActivationType;       // 1 = AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            public uint TargetProcessId;
            public int ProcessLoopbackMode;  // 0 = INCLUDE_TARGET_PROCESS_TREE, 1 = EXCLUDE_TARGET_PROCESS_TREE
        }

        [DllImport("mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
        private static extern int ActivateAudioInterfaceAsync(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            ref RawPropVariant activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler,
            out IActivateAudioInterfaceAsyncOperation activationOperation);

        [DllImport("ole32.dll", ExactSpelling = true)]
        public static extern int PropVariantClear(ref RawPropVariant pvar);

        [ComVisible(true)]
        private sealed class ActivationCompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject, IDisposable
        {
            private readonly ManualResetEventSlim _done = new ManualResetEventSlim(false);
            public int ActivateHr { get; private set; } = unchecked((int)0x80004005);
            public IAudioClientRaw AudioClient { get; private set; }

            public HRESULT ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
            {
                try
                {
                    if (activateOperation != null)
                    {
                        activateOperation.GetActivateResult(out HRESULT hr, out object activated);
                        ActivateHr = hr.Value;
                        if (hr.IsSuccess && activated != null)
                        {
                            AudioClient = activated as IAudioClientRaw;
                            if (AudioClient == null && Marshal.IsComObject(activated))
                            {
                                IntPtr unk = Marshal.GetIUnknownForObject(activated);
                                try
                                {
                                    Guid iid = IidIAudioClient;
                                    if (Marshal.QueryInterface(unk, ref iid, out IntPtr ppv) == 0 && ppv != IntPtr.Zero)
                                    {
                                        try { AudioClient = (IAudioClientRaw)Marshal.GetUniqueObjectForIUnknown(ppv); }
                                        finally { Marshal.Release(ppv); }
                                    }
                                }
                                finally
                                {
                                    Marshal.Release(unk);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ActivateHr = ex.HResult;
                }
                finally
                {
                    _done.Set();
                }
                return HRESULTS.S_OK;
            }

            public bool Wait(int timeoutMs) => _done.Wait(timeoutMs);

            public void Dispose() => _done.Dispose();
        }

        /// <summary>
        /// 透過 Windows 11 原生 Process Loopback API 啟動針對特定行程樹的隔離音訊擷取用戶端。
        /// 舊版 Windows 10（&lt; Build 20348）會回傳失敗 HRESULT，由呼叫端自動降級為會話門控模式。
        /// </summary>
        public static bool TryActivateProcessLoopbackClient(
            uint targetPid,
            bool excludeTree,
            out IAudioClientRaw client,
            out int hrOut)
        {
            client = null;
            hrOut = 0;

            var actParams = new RawProcessLoopbackActivationParams
            {
                ActivationType = 1, // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
                TargetProcessId = targetPid,
                ProcessLoopbackMode = excludeTree ? 1 : 0,
            };

            int size = Marshal.SizeOf<RawProcessLoopbackActivationParams>();
            IntPtr blobMem = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(actParams, blobMem, false);
                var propVar = new RawPropVariant
                {
                    vt = 65, // VT_BLOB
                    blobSize = (uint)size,
                    blobData = blobMem,
                };

                using var handler = new ActivationCompletionHandler();
                IActivateAudioInterfaceAsyncOperation op = null;
                try
                {
                    int hr = ActivateAudioInterfaceAsync(
                        VirtualAudioDeviceProcessLoopback,
                        IidIAudioClient,
                        ref propVar,
                        handler,
                        out op);
                    if (hr < 0)
                    {
                        hrOut = hr;
                        return false;
                    }

                    if (!handler.Wait(1500))
                    {
                        hrOut = unchecked((int)0x800705B4); // ERROR_TIMEOUT
                        return false;
                    }

                    hrOut = handler.ActivateHr;
                    if (hrOut < 0 || handler.AudioClient == null)
                        return false;

                    client = handler.AudioClient;
                    return true;
                }
                finally
                {
                    if (op != null && Marshal.IsComObject(op))
                        Marshal.ReleaseComObject(op);
                }
            }
            catch (EntryPointNotFoundException)
            {
                hrOut = unchecked((int)0x80070032); // ERROR_NOT_SUPPORTED
                return false;
            }
            catch (Exception ex)
            {
                hrOut = ex.HResult;
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(blobMem);
            }
        }

        public static IMMDeviceEnumerator CreateDeviceEnumerator()
        {
            var type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            return type != null ? (IMMDeviceEnumerator)Activator.CreateInstance(type) : null;
        }

        public static string GetDeviceId(IMMDevice device)
        {
            if (device == null) return "";
            if (device.GetId(out IntPtr ptr).IsSuccess && ptr != IntPtr.Zero)
            {
                try { return Marshal.PtrToStringUni(ptr) ?? ""; }
                finally { Marshal.FreeCoTaskMem(ptr); }
            }
            return "";
        }

        public static string GetDeviceFriendlyName(IMMDevice device)
        {
            if (device == null) return "";
            if (!device.OpenPropertyStore(STGM_READ, out IntPtr storePtr).IsSuccess || storePtr == IntPtr.Zero)
                return "";

            IPropertyStoreRaw store = null;
            try
            {
                store = (IPropertyStoreRaw)Marshal.GetUniqueObjectForIUnknown(storePtr);
                var key = PkeyDeviceFriendlyName;
                if (store.GetValue(ref key, out RawPropVariant pv) >= 0)
                {
                    try
                    {
                        if (pv.vt == 31 && pv.ptrVal != IntPtr.Zero) // VT_LPWSTR
                            return Marshal.PtrToStringUni(pv.ptrVal) ?? "";
                    }
                    finally
                    {
                        PropVariantClear(ref pv);
                    }
                }
            }
            catch { }
            finally
            {
                if (store != null && Marshal.IsComObject(store))
                    Marshal.ReleaseComObject(store);
                Marshal.Release(storePtr);
            }
            return "";
        }

        public static bool TryActivateAudioClient(IMMDevice device, out IAudioClientRaw client)
        {
            client = null;
            if (device == null) return false;
            if (!device.Activate(IidIAudioClient, CLSCTX_ALL, null, out object obj).IsSuccess || obj == null)
                return false;

            client = obj as IAudioClientRaw;
            if (client != null) return true;

            IntPtr unk = Marshal.GetIUnknownForObject(obj);
            try
            {
                Guid iid = IidIAudioClient;
                if (Marshal.QueryInterface(unk, ref iid, out IntPtr ppv) == 0 && ppv != IntPtr.Zero)
                {
                    try
                    {
                        // 必須使用 GetUniqueObjectForIUnknown 建立獨立 RCW，否則會與 obj 共用同一個 RCW，
                        // 導致 finally 釋放 obj 時把回傳的 client 一起提早釋放（COM 雙重釋放 → coreclr 0x80131506）。
                        client = (IAudioClientRaw)Marshal.GetUniqueObjectForIUnknown(ppv);
                        return client != null;
                    }
                    finally { Marshal.Release(ppv); }
                }
            }
            finally
            {
                Marshal.Release(unk);
                if (Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj);
            }
            return false;
        }

        public static IAudioSessionManager2 TryActivateSessionManager(IMMDevice device)
        {
            if (device == null) return null;
            try
            {
                if (device.Activate(IidIAudioSessionManager2, CLSCTX_ALL, null, out object obj).IsSuccess && obj != null)
                {
                    return obj as IAudioSessionManager2;
                }
            }
            catch { }
            return null;
        }

        public static float TryGetSessionPeak(IAudioSessionControl session)
        {
            if (session == null) return 0f;
            try
            {
                if (session is IAudioMeterInformation meter)
                {
                    return meter.GetPeakValue(out float peak) >= 0 ? peak : 0f;
                }
                IntPtr unk = Marshal.GetIUnknownForObject(session);
                try
                {
                    Guid iid = IidIAudioMeterInformation;
                    if (Marshal.QueryInterface(unk, ref iid, out IntPtr ppv) == 0 && ppv != IntPtr.Zero)
                    {
                        try
                        {
                            // 必須使用 GetUniqueObjectForIUnknown，避免 ReleaseComObject(m) 扣減呼叫端 session 的 RCW 計數
                            var m = (IAudioMeterInformation)Marshal.GetUniqueObjectForIUnknown(ppv);
                            try
                            {
                                return m.GetPeakValue(out float p) >= 0 ? p : 0f;
                            }
                            finally
                            {
                                if (Marshal.IsComObject(m)) Marshal.ReleaseComObject(m);
                            }
                        }
                        finally { Marshal.Release(ppv); }
                    }
                }
                finally { Marshal.Release(unk); }
            }
            catch { }
            return 0f;
        }

        public static void ParseWaveFormat(IntPtr pwfx, out uint sampleRate, out uint channels, out bool isFloat, out ushort bitsPerSample)
        {
            var wf = Marshal.PtrToStructure<RawWaveFormatEx>(pwfx);
            sampleRate = wf.nSamplesPerSec;
            channels = wf.nChannels;
            bitsPerSample = wf.wBitsPerSample;
            if (wf.wFormatTag == WAVE_FORMAT_IEEE_FLOAT)
            {
                isFloat = true;
            }
            else if (wf.wFormatTag == WAVE_FORMAT_EXTENSIBLE && wf.cbSize >= 22)
            {
                var wfe = Marshal.PtrToStructure<RawWaveFormatExtensible>(pwfx);
                isFloat = wfe.SubFormat == KsDataFormatSubtypeIeeeFloat;
            }
            else
            {
                isFloat = false;
            }
        }

        // ==================== 父行程查詢（行程樹去重） ====================

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_BASIC_INFORMATION
        {
            public IntPtr ExitStatus;
            public IntPtr PebBaseAddress;
            public IntPtr AffinityMask;
            public IntPtr BasePriority;
            public UIntPtr UniqueProcessId;
            public UIntPtr InheritedFromUniqueProcessId;
        }

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(
            IntPtr processHandle,
            int processInformationClass,
            ref PROCESS_BASIC_INFORMATION processInformation,
            int processInformationLength,
            out int returnLength);

        public static uint TryGetParentPid(uint pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return 0;
            try
            {
                var pbi = new PROCESS_BASIC_INFORMATION();
                if (NtQueryInformationProcess(h, 0, ref pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) == 0)
                    return (uint)pbi.InheritedFromUniqueProcessId.ToUInt64();
            }
            catch { }
            finally { CloseHandle(h); }
            return 0;
        }

        public static string TryGetProcessExePath(uint pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return "";
            try
            {
                var sb = new StringBuilder(512);
                uint len = (uint)sb.Capacity;
                if (QueryFullProcessImageNameW(h, 0, sb, ref len))
                    return sb.ToString();
            }
            catch { }
            finally { CloseHandle(h); }
            return "";
        }

        // ==================== 桌面 WorkerW 定位（相容 Win10 / Win11 24H2-26H2 / Wallpaper Engine） ====================

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeoutW(
            IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam,
            uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern bool ScreenToClient(IntPtr hWnd, ref WindowInterop.POINT lpPoint);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, StringBuilder pvParam, uint fWinIni);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetColorizationColor(out uint pcrColorization, out bool pfOpaqueBlend);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint dwAttribute, out WindowInterop.RECT pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint dwAttribute, out int pvAttribute, int cbAttribute);

        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out int pquns);

        [DllImport("shcore.dll")]
        public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll")]
        private static extern bool BitBlt(IntPtr hdcDest, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, uint rop);

        [DllImport("gdi32.dll")]
        private static extern bool GdiFlush();

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        private const uint SMTO_NORMAL = 0x0000;
        private const uint SPI_GETDESKWALLPAPER = 0x0073;
        private const uint DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private const uint DWMWA_CLOAKED = 14;
        private const uint LWA_COLORKEY = 0x00000001;
        private const uint SRCCOPY = 0x00CC0020;
        public const uint LWA_ALPHA = 0x00000002;
        public const uint WS_EX_TRANSPARENT = 0x00000020;

        // 仿 Lively Wallpaper (WindowClassExclusions.cs)：不視為遮蔽桌面的 Shell／桌面殼層視窗類名
        private static readonly HashSet<string> OcclusionExcludedClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Progman",
            "WorkerW",
            "Shell_TrayWnd",
            "Shell_SecondaryTrayWnd",
            "NotifyIconOverflowWindow",
            "Windows.UI.Core.CoreWindow",
            "MultitaskingViewFrame",
            "XamlExplorerHostIslandWindow",
            "WindowsDashboard",
            "RainmeterMeterWindow",
            "_cls_desk_",
        };

        /// <summary>
        /// 尋找供桌面背景層嵌入的 <c>WorkerW</c>（或 <c>Progman</c>）。
        /// 優先復用現存 <c>WorkerW</c>，避免發送多餘 <c>0x052C</c> 造成 Wallpaper Engine 閃爍；
        /// 同時支援 Win11 24H2/26H2 的 <c>Progman</c> 子層 <c>WorkerW</c> 結構。
        /// </summary>
        public static IntPtr FindDesktopWorkerW(out IntPtr defViewSiblingInParent)
        {
            defViewSiblingInParent = IntPtr.Zero;
            IntPtr progman = WindowInterop.FindWindowW("Progman", null);
            if (progman == IntPtr.Zero) return IntPtr.Zero;

            // 1. 先檢查傳統頂層 WorkerW（SHELLDLL_DefView 之後的 WorkerW 兄弟）
            IntPtr workerW = ScanTopLevelWorkerW();
            if (workerW != IntPtr.Zero) return workerW;

            // 2. 檢查 Win11 24H2/26H2 Raised Desktop：Progman 同時擁有 SHELLDLL_DefView 與子 WorkerW
            IntPtr childDefView = WindowInterop.FindWindowExW(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            IntPtr childWorkerW = WindowInterop.FindWindowExW(progman, IntPtr.Zero, "WorkerW", null);
            if (childWorkerW != IntPtr.Zero)
            {
                // 若 Wallpaper Engine 已在 Progman 下建立子 WorkerW，掛載進 Progman 並排在 SHELLDLL_DefView 之後，
                // 或直接掛入 childWorkerW（若 childWorkerW 已被用作背景層，其上方的子視窗可顯示於動態桌布上且在圖示下方）。
                if (childDefView != IntPtr.Zero)
                {
                    defViewSiblingInParent = childDefView;
                    return progman;
                }
                return childWorkerW;
            }

            // 3. 兩者皆尚未拆分時才向 Progman 發送 0x052C（僅發送一次）
            SendMessageTimeoutW(progman, 0x052C, new IntPtr(0xD), IntPtr.Zero, SMTO_NORMAL, 1000, out _);
            SendMessageTimeoutW(progman, 0x052C, new IntPtr(0xD), new IntPtr(1), SMTO_NORMAL, 1000, out _);

            workerW = ScanTopLevelWorkerW();
            if (workerW != IntPtr.Zero) return workerW;

            childDefView = WindowInterop.FindWindowExW(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            childWorkerW = WindowInterop.FindWindowExW(progman, IntPtr.Zero, "WorkerW", null);
            if (childDefView != IntPtr.Zero)
            {
                defViewSiblingInParent = childDefView;
                return progman;
            }
            return childWorkerW != IntPtr.Zero ? childWorkerW : progman;
        }

        private static IntPtr ScanTopLevelWorkerW()
        {
            IntPtr found = IntPtr.Zero;
            EnumWindowsProc cb = (hwnd, _) =>
            {
                IntPtr defView = WindowInterop.FindWindowExW(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (defView != IntPtr.Zero)
                {
                    IntPtr nextWorker = WindowInterop.FindWindowExW(IntPtr.Zero, hwnd, "WorkerW", null);
                    if (nextWorker != IntPtr.Zero)
                    {
                        found = nextWorker;
                        return false;
                    }
                }
                return true;
            };
            EnumWindows(cb, IntPtr.Zero);
            GC.KeepAlive(cb);
            return found;
        }

        public static float GetMonitorDpiScale(IntPtr hMonitor)
        {
            if (hMonitor != IntPtr.Zero && GetDpiForMonitor(hMonitor, 0 /*MDT_EFFECTIVE_DPI*/, out uint dpiX, out _) == 0 && dpiX > 0)
                return dpiX / 96.0f;
            return 1.0f;
        }

        /// <summary>偵測指定顯示器上目前是否有獨佔全螢幕或無邊框全螢幕應用程式正在前景執行。</summary>
        public static bool IsFullscreenActiveOnMonitor(IntPtr targetMonitor)
        {
            if (targetMonitor == IntPtr.Zero) return false;

            IntPtr fg = WindowInterop.GetForegroundWindow();
            if (fg == IntPtr.Zero || !WindowInterop.IsWindowVisible(fg)) return false;

            var cls = new StringBuilder(128);
            if (WindowInterop.GetClassNameW(fg, cls, cls.Capacity) > 0)
            {
                string name = cls.ToString();
                if (string.Equals(name, "Progman", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "WorkerW", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            IntPtr fgMon = WindowInterop.MonitorFromWindow(fg, WindowInterop.MONITOR_DEFAULTTONEAREST);
            if (fgMon != targetMonitor) return false;

            if (SHQueryUserNotificationState(out int state) == 0)
            {
                // 3 = QUNS_RUNNING_D3D_FULL_SCREEN, 4 = QUNS_PRESENTATION_MODE
                if (state == 3 || state == 4) return true;
            }

            if (DwmGetWindowAttribute(fg, DWMWA_EXTENDED_FRAME_BOUNDS, out WindowInterop.RECT rc, Marshal.SizeOf<WindowInterop.RECT>()) != 0)
            {
                if (!WindowInterop.GetWindowRect(fg, out rc)) return false;
            }

            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            if (!WindowInterop.GetMonitorInfoW(targetMonitor, ref mi)) return false;

            return rc.left <= mi.rcMonitor.left
                && rc.top <= mi.rcMonitor.top
                && rc.right >= mi.rcMonitor.right
                && rc.bottom >= mi.rcMonitor.bottom;
        }

        /// <summary>
        /// 精準偵測桌面音樂條的螢幕矩形是否已被同螢幕之可見不透明頂層視窗完全遮蔽
        /// （仿 Lively Wallpaper 9 道過濾管線：含 <c>DWMWA_CLOAKED</c> 排除其他虛擬桌面、
        /// <c>DWMWA_EXTENDED_FRAME_BOUNDS</c> 扣除隱形陰影邊框、單窗快速命中與 16×4 網格多窗並集覆蓋）。
        /// </summary>
        public static bool IsRectOccludedOnMonitor(IntPtr targetMonitor, WindowInterop.RECT targetRect, IntPtr ownOverlayHwnd)
        {
            if (targetMonitor == IntPtr.Zero) return false;
            int rw = targetRect.right - targetRect.left;
            int rh = targetRect.bottom - targetRect.top;
            if (rw <= 2 || rh <= 2) return false;

            const int GridX = 16;
            const int GridY = 4;
            ulong coveredMask = 0UL; // 64 bit 剛好對應 16×4 = 64 個取樣點，零堆積配置
            bool fullyCovered = false;
            uint ownPid = WindowInterop.GetCurrentProcessId();
            var clsBuf = new StringBuilder(128);

            EnumWindowsProc cb = (hwnd, lParam) =>
            {
                if (hwnd == IntPtr.Zero || hwnd == ownOverlayHwnd) return true;
                if (!WindowInterop.IsWindowVisible(hwnd) || WindowInterop.IsIconic(hwnd)) return true;
                if (WindowInterop.GetAncestor(hwnd, WindowInterop.GA_ROOT) != hwnd) return true;

                // 排除自身行程的浮窗／選單
                WindowInterop.GetWindowThreadProcessId(hwnd, out uint wPid);
                if (wPid == ownPid) return true;

                // DWMWA_CLOAKED != 0：其他虛擬桌面、背景凍結 UWP 或隱藏 Shell 視窗
                if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;

                uint exStyle = (uint)WindowInterop.GetWindowLongPtr(hwnd, WindowInterop.GWL_EXSTYLE);
                if ((exStyle & WindowInterop.WS_EX_TOOLWINDOW) != 0) return true;
                if ((exStyle & WS_EX_TRANSPARENT) != 0) return true;
                if ((exStyle & WindowInterop.WS_EX_NOACTIVATE) != 0 && (exStyle & WindowInterop.WS_EX_APPWINDOW) == 0)
                    return true;

                // 若為 Layered 視窗，僅不透明（alpha >= 250 且無 colorkey 鏤空）才視為實心遮蔽
                if ((exStyle & WindowInterop.WS_EX_LAYERED) != 0)
                {
                    if (WindowInterop.GetLayeredWindowAttributes(hwnd, out uint _, out byte alpha, out uint lwaFlags))
                    {
                        if ((lwaFlags & LWA_COLORKEY) != 0) return true;
                        if ((lwaFlags & LWA_ALPHA) != 0 && alpha < 250) return true;
                    }
                    else
                    {
                        // UpdateLayeredWindow 管理的每像素透明視窗（桌寵／自繪浮層）不視為實心遮蔽
                        return true;
                    }
                }

                if (WindowInterop.GetWindowTextLengthW(hwnd) == 0) return true;

                clsBuf.Clear();
                if (WindowInterop.GetClassNameW(hwnd, clsBuf, clsBuf.Capacity) > 0
                    && OcclusionExcludedClasses.Contains(clsBuf.ToString()))
                {
                    return true;
                }

                if (WindowInterop.MonitorFromWindow(hwnd, WindowInterop.MONITOR_DEFAULTTONEAREST) != targetMonitor)
                    return true;

                if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out WindowInterop.RECT wrc, Marshal.SizeOf<WindowInterop.RECT>()) != 0)
                {
                    if (!WindowInterop.GetWindowRect(hwnd, out wrc)) return true;
                }

                // 與音樂條矩形完全無交集則跳過
                if (wrc.right <= targetRect.left || wrc.left >= targetRect.right
                    || wrc.bottom <= targetRect.top || wrc.top >= targetRect.bottom)
                {
                    return true;
                }

                // 快速路徑：單一可見實心視窗（含最大化視窗）完整覆蓋音樂條矩形
                if (wrc.left <= targetRect.left && wrc.top <= targetRect.top
                    && wrc.right >= targetRect.right && wrc.bottom >= targetRect.bottom)
                {
                    fullyCovered = true;
                    return false;
                }

                // 多視窗並集網格覆蓋（左右分割／多視窗拼貼蓋滿音樂條）
                for (int gy = 0; gy < GridY; gy++)
                {
                    int py = targetRect.top + (int)((gy + 0.5) * rh / GridY);
                    if (py < wrc.top || py >= wrc.bottom) continue;
                    for (int gx = 0; gx < GridX; gx++)
                    {
                        int bit = gy * GridX + gx;
                        if ((coveredMask & (1UL << bit)) != 0UL) continue;
                        int px = targetRect.left + (int)((gx + 0.5) * rw / GridX);
                        if (px >= wrc.left && px < wrc.right)
                            coveredMask |= (1UL << bit);
                    }
                }

                if (coveredMask == ulong.MaxValue)
                {
                    fullyCovered = true;
                    return false;
                }
                return true;
            };

            EnumWindows(cb, IntPtr.Zero);
            GC.KeepAlive(cb);
            return fullyCovered;
        }

        /// <summary>讀取目前 Windows 系統強調色（ARGB，Alpha=0xFF）。</summary>
        public static uint ReadWindowsAccentColorArgb()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
                if (key != null)
                {
                    if (key.GetValue("AccentColorMenu") is int abgrMenu)
                        return AbgrToArgb((uint)abgrMenu);
                    if (key.GetValue("AccentColor") is int abgr)
                        return AbgrToArgb((uint)abgr);
                }
            }
            catch { }

            try
            {
                if (DwmGetColorizationColor(out uint dwmCol, out _) == 0)
                    return 0xFF000000u | (dwmCol & 0x00FFFFFFu);
            }
            catch { }

            return 0xFF0078D4u;
        }

        private static uint AbgrToArgb(uint abgr)
        {
            uint r = abgr & 0xFFu;
            uint g = (abgr >> 8) & 0xFFu;
            uint b = (abgr >> 16) & 0xFFu;
            return 0xFF000000u | (r << 16) | (g << 8) | b;
        }

        public static long GetWallpaperLastWriteUtcTicks()
        {
            try
            {
                var sb = new StringBuilder(512);
                if (SystemParametersInfoW(SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0))
                {
                    string path = sb.ToString();
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                        return File.GetLastWriteTimeUtc(path).Ticks;
                }
            }
            catch { }
            return 0;
        }

        /// <summary>
        /// 擷取螢幕指定區域之 32bpp BGRA 像素（僅使用 <c>SRCCOPY</c>，刻意不含 <c>CAPTUREBLT</c> 以免干擾 Wallpaper Engine）。
        /// </summary>
        public static byte[] CaptureDesktopRegionBgra(int screenX, int screenY, int width, int height)
        {
            if (width <= 0 || height <= 0) return null;

            IntPtr hdcScreen = WindowInterop.GetDC(IntPtr.Zero);
            if (hdcScreen == IntPtr.Zero) return null;

            IntPtr hdcMem = IntPtr.Zero;
            IntPtr hBmp = IntPtr.Zero;
            IntPtr hOld = IntPtr.Zero;
            try
            {
                hdcMem = CreateCompatibleDC(hdcScreen);
                if (hdcMem == IntPtr.Zero) return null;

                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                        biWidth = width,
                        biHeight = -height, // top-down
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0, // BI_RGB
                    },
                };

                hBmp = CreateDIBSection(hdcMem, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
                if (hBmp == IntPtr.Zero || bits == IntPtr.Zero) return null;

                hOld = SelectObject(hdcMem, hBmp);
                if (!BitBlt(hdcMem, 0, 0, width, height, hdcScreen, screenX, screenY, SRCCOPY))
                    return null;

                GdiFlush();
                int byteLen = width * height * 4;
                var pixels = new byte[byteLen];
                Marshal.Copy(bits, pixels, 0, byteLen);
                for (int i = 3; i < byteLen; i += 4)
                    pixels[i] = 255;
                return pixels;
            }
            finally
            {
                if (hOld != IntPtr.Zero && hdcMem != IntPtr.Zero) SelectObject(hdcMem, hOld);
                if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
                if (hdcMem != IntPtr.Zero) DeleteDC(hdcMem);
                WindowInterop.ReleaseDC(IntPtr.Zero, hdcScreen);
            }
        }
    }
}
