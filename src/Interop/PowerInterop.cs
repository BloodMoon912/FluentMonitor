using System;
using System.Runtime.InteropServices;

namespace FluentMonitor
{
    /// <summary>
    /// Windows 10/11 省電排程與計時器合併底層封裝（Win32 Thread EcoQoS + Coalescable Timer）：
    /// <list type="bullet">
    /// <item><b>執行緒級 EcoQoS</b>（<c>SetThreadInformation(ThreadPowerThrottling)</c>）：
    /// 僅套用於非互動背景執行緒（採樣器、網路輪詢、Clash 輪詢），插電與電池下皆永遠選用高能效頻率／E-core，
    /// 絕不套用於前景 UI、WinUI 3、60 FPS 視覺化或 WASAPI 音訊擷取執行緒（避免卡頓與音訊斷裂）。</item>
    /// <item><b>計時器合併</b>（<c>SetCoalescableTimer</c>）：容許系統於指定容差內將多支程式的喚醒對齊，
    /// 延長 CPU 深層 C-state 停留時間；舊版系統自動退回標準 <c>SetTimer</c>。</item>
    /// </list>
    /// </summary>
    internal static class PowerInterop
    {
        private const int ThreadPowerThrottling = 3;
        private const uint THREAD_POWER_THROTTLING_CURRENT_VERSION = 1;
        private const uint THREAD_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

        public const uint TIMERV_DEFAULT_COALESCING = 0x00000000;

        [StructLayout(LayoutKind.Sequential)]
        private struct THREAD_POWER_THROTTLING_STATE
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr GetCurrentThread();

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool SetThreadInformation(
            IntPtr hThread,
            int threadInformationClass,
            ref THREAD_POWER_THROTTLING_STATE threadInformation,
            uint threadInformationSize);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr SetCoalescableTimer(
            IntPtr hWnd,
            IntPtr nIDEvent,
            uint uElapse,
            IntPtr lpTimerFunc,
            uint uToleranceDelay);

        /// <summary>
        /// 為目前背景執行緒啟用或停用 Windows 11 執行緒級 EcoQoS（<c>THREAD_POWER_THROTTLING_EXECUTION_SPEED</c>）。
        /// 在不支援的系統上安全靜默忽略，絕不拋出例外。
        /// </summary>
        public static bool SetCurrentThreadEcoQoS(bool enable)
        {
            try
            {
                var state = new THREAD_POWER_THROTTLING_STATE
                {
                    Version = THREAD_POWER_THROTTLING_CURRENT_VERSION,
                    ControlMask = THREAD_POWER_THROTTLING_EXECUTION_SPEED,
                    StateMask = enable ? THREAD_POWER_THROTTLING_EXECUTION_SPEED : 0u,
                };
                return SetThreadInformation(
                    GetCurrentThread(),
                    ThreadPowerThrottling,
                    ref state,
                    (uint)Marshal.SizeOf<THREAD_POWER_THROTTLING_STATE>());
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 建立可合併計時器（<c>SetCoalescableTimer</c>），失敗或系統不支援時自動回退至 <see cref="WindowInterop.SetTimer"/>。
        /// </summary>
        public static IntPtr SetCoalescableTimerOrFallback(IntPtr hwnd, IntPtr id, uint elapseMs, uint toleranceMs)
        {
            try
            {
                IntPtr res = SetCoalescableTimer(hwnd, id, elapseMs, IntPtr.Zero, toleranceMs);
                if (res != IntPtr.Zero) return res;
            }
            catch
            {
                // Pre-Win8 or API unavailable — fall through to standard SetTimer
            }
            return WindowInterop.SetTimer(hwnd, id, elapseMs, IntPtr.Zero);
        }
    }
}
