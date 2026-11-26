using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// The app's global hotkeys, registered on a hidden message window that lives on the WPF UI
    /// thread — the thread that owns every window the handlers touch, so a hotkey press is
    /// dispatched without a cross-thread hop.
    ///
    /// <para>Registration is per-process (RegisterHotKey), so a chord another program already owns
    /// fails with ERROR_HOTKEY_ALREADY_REGISTERED; that failure is kept in <see cref="Failures"/>
    /// and shown in the settings page instead of being replaced by a chord the user did not
    /// choose. A hotkey that cannot be registered costs nothing else: the tray icon and the
    /// taskbar menu stay the way back into the UI.</para>
    /// </summary>
    internal sealed class HotkeyService : IDisposable
    {
        // A private window class keeps the message window identifiable in window enumeration/logs.
        private const string ClassName = "FluentMonitorHotkeyHost";

        private readonly HwndSource _source;
        private readonly Dictionary<int, string> _registered = new Dictionary<int, string>();
        private readonly Dictionary<int, string> _failures = new Dictionary<int, string>();
        private bool _disposed;

        /// <summary>Raised on the UI thread with the registered id.</summary>
        internal event Action<int> Pressed;

        internal IntPtr Hwnd => _source == null ? IntPtr.Zero : _source.Handle;

        /// <summary>id → why the chord could not be registered (localised, for the settings page).</summary>
        internal IReadOnlyDictionary<int, string> Failures => _failures;

        internal HotkeyService()
        {
            var parameters = new HwndSourceParameters(ClassName)
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0,          // never shown: only WM_HOTKEY is read from it
                ExtendedWindowStyle = 0,
            };
            _source = new HwndSource(parameters);
            _source.AddHook(WndProc);
            Logger.Debug($"快捷鍵消息窗口已建立 hwnd=0x{_source.Handle.ToInt64():X}");
        }

        /// <summary>Registers one chord. Returns false (and fills <paramref name="error"/>) when the
        /// chord is unusable or already owned by another process.</summary>
        internal bool Register(int id, string label, HotkeyDefinition definition, out string error)
        {
            error = null;
            if (_disposed) { error = "disposed"; return false; }
            if (definition.IsEmpty) { error = "empty"; return false; }
            Unregister(id);

            // MOD_NOREPEAT: holding the chord must not fire the command dozens of times a second.
            if (!WindowInterop.RegisterHotKey(_source.Handle, id, definition.Modifiers | WindowInterop.MOD_NOREPEAT, definition.VirtualKey))
            {
                int code = Marshal.GetLastWin32Error();
                error = code == WindowInterop.ERROR_HOTKEY_ALREADY_REGISTERED
                    ? Loc.F("hotkey.conflict", definition.Format(), label)
                    : Loc.F("hotkey.failed", definition.Format(), code);
                _failures[id] = error;
                Logger.Warn(error);
                return false;
            }

            _registered[id] = definition.Format();
            _failures.Remove(id);
            Logger.Info($"快捷鍵已註冊：{label} = {definition.Format()}");
            return true;
        }

        /// <summary>Drops one registration (a re-register after the settings page changed it).</summary>
        internal void Unregister(int id)
        {
            if (_source == null) return;
            if (!_registered.ContainsKey(id)) return;
            if (!WindowInterop.UnregisterHotKey(_source.Handle, id))
                Logger.Warn($"快捷鍵註銷失敗 id={id}（繼續重註冊）");
            _registered.Remove(id);
        }

        /// <summary>Current chords, for the settings page: id → "Ctrl+Alt+Shift+S".</summary>
        internal IReadOnlyDictionary<int, string> Registered => _registered;

        internal void UnregisterAll()
        {
            foreach (int id in new List<int>(_registered.Keys)) Unregister(id);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg != WindowInterop.WM_HOTKEY) return IntPtr.Zero;
            int id = wParam.ToInt32();
            handled = true;
            if (!_registered.ContainsKey(id)) return IntPtr.Zero;
            try { Pressed?.Invoke(id); }
            catch (Exception ex) { Logger.Warn($"快捷鍵處理失敗 id={id}", ex); }
            return IntPtr.Zero;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            UnregisterAll();
            _source.RemoveHook(WndProc);
            _source.Dispose();
        }
    }
}
