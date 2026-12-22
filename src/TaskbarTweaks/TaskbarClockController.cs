using System;
using System.Threading;
using Microsoft.Win32;

namespace FluentMonitor
{
    /// <summary>
    /// 工作列時鐘自訂協調器：
    /// 關閉時零計時器、零背景執行緒；開啟時依是否顯示秒數自動對齊整秒／整分節拍，
    /// 並透過 <see cref="TaskbarSpacerClient"/> 統一 TAP v7 管道即時推送至 Win11 工作列時鐘。
    /// </summary>
    internal sealed class TaskbarClockController : IDisposable
    {
        private readonly TaskbarSpacerClient _tap;
        private readonly object _lock = new object();

        private TaskbarClockConfig _config = new TaskbarClockConfig();
        private Timer _timer;
        private bool _active;
        private bool _disposed;
        private string _lastSentPayload;

        public TaskbarClockConfig CurrentConfig
        {
            get { lock (_lock) return _config; }
        }

        public TaskbarClockController(TaskbarSpacerClient tap)
        {
            _tap = tap ?? throw new ArgumentNullException(nameof(tap));
        }

        public void ApplyConfig(TaskbarClockConfig config)
        {
            config ??= new TaskbarClockConfig();
            bool turnOn;
            bool wasActive;

            lock (_lock)
            {
                if (_disposed) return;
                wasActive = _active;
                _config = config;
                turnOn = config.Enabled;
                _active = turnOn;
                _lastSentPayload = null;
            }

            if (!turnOn)
            {
                StopTimerAndEvents();
                if (wasActive)
                {
                    _tap.ClearClock();
                    Logger.Info("工作列時鐘自訂已停用並還原系統預設");
                }
                return;
            }

            if (!wasActive)
            {
                try { SystemEvents.TimeChanged += OnSystemTimeChanged; } catch { }
                Logger.Info("工作列時鐘自訂已啟用");
            }

            PushNowAndReschedule();
        }

        public void Dispose()
        {
            bool wasActive;
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                wasActive = _active;
                _active = false;
            }
            StopTimerAndEvents();
            if (wasActive)
            {
                try { _tap.ClearClock(); } catch { }
            }
        }

        private void StopTimerAndEvents()
        {
            try { SystemEvents.TimeChanged -= OnSystemTimeChanged; } catch { }
            Timer t;
            lock (_lock)
            {
                t = _timer;
                _timer = null;
            }
            try { t?.Dispose(); } catch { }
        }

        private void OnSystemTimeChanged(object sender, EventArgs e)
        {
            PushNowAndReschedule();
        }

        private void OnTimerTick(object state)
        {
            PushNowAndReschedule();
        }

        private void PushNowAndReschedule()
        {
            TaskbarClockConfig cfg;
            lock (_lock)
            {
                if (!_active || _disposed) return;
                cfg = _config;
            }

            DateTimeOffset now = DateTimeOffset.Now;
            var (top, bottom, tooltip) = TaskbarClockFormatter.FormatAll(cfg, now);
            string payloadB64 = cfg.EncodeTapPayloadBase64(top, bottom, tooltip);

            bool shouldSend;
            lock (_lock)
            {
                if (!_active || _disposed) return;
                shouldSend = !string.Equals(_lastSentPayload, payloadB64, StringComparison.Ordinal);
                if (shouldSend) _lastSentPayload = payloadB64;
            }

            if (shouldSend)
            {
                _tap.SetClockPayload(payloadB64);
            }

            int delayMs = ComputeNextDelayMs(now, TaskbarClockFormatter.NeedsSecondPrecision(cfg));
            lock (_lock)
            {
                if (!_active || _disposed) return;
                if (_timer == null)
                    _timer = new Timer(OnTimerTick, null, delayMs, Timeout.Infinite);
                else
                    _timer.Change(delayMs, Timeout.Infinite);
            }
        }

        private static int ComputeNextDelayMs(DateTimeOffset now, bool perSecond)
        {
            if (perSecond)
                return Math.Clamp(1000 - now.Millisecond + 18, 50, 1200);
            int remSec = 60 - now.Second;
            return Math.Clamp(remSec * 1000 - now.Millisecond + 30, 200, 61_000);
        }
    }
}
