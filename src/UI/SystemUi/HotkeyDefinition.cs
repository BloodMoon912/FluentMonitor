using System;
using System.Collections.Generic;
using System.Text;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// One global hotkey: the chord a settings value spells ("Ctrl+Alt+Shift+S") turned into the
    /// arguments <see cref="WindowInterop.RegisterHotKey"/> needs, and back again for display.
    ///
    /// <para>The stored form is a single string, so a hand-edited settings.yaml stays readable and
    /// there is no schema for an ordered list of modifiers. Parsing is strict on purpose: an
    /// unparsable chord is reported (and that hotkey is skipped) rather than quietly replaced,
    /// because a hotkey the user did not choose is worse than a missing one — the tray icon is the
    /// remaining way into the UI.</para>
    ///
    /// <para>A chord must carry at least one of Ctrl / Alt / Shift / Win: RegisterHotKey happily
    /// swallows a bare letter globally, which would break typing in every other program.</para>
    /// </summary>
    internal readonly struct HotkeyDefinition
    {
        /// <summary>设置 → 通用 → 快捷键 → 打开设置.</summary>
        internal const string DefaultSettingsOpen = "Ctrl+Alt+Shift+S";

        /// <summary>设置 → 通用 → 快捷键 → 切换悬浮模式.</summary>
        internal const string DefaultToggleFloating = "Ctrl+Alt+Shift+F";

        private readonly uint _modifiers;
        private readonly int _virtualKey;

        private HotkeyDefinition(uint modifiers, int virtualKey)
        {
            _modifiers = modifiers;
            _virtualKey = virtualKey;
        }

        /// <summary>MOD_* flags without <c>MOD_NOREPEAT</c> (the service adds that).</summary>
        internal uint Modifiers => _modifiers;

        /// <summary>Virtual-key code of the non-modifier key.</summary>
        internal int VirtualKey => _virtualKey;

        /// <summary>True for the default value (no key) — nothing to register.</summary>
        internal bool IsEmpty => _virtualKey == 0;

        internal static readonly HotkeyDefinition Empty = default;

        /// <summary>Parses one settings value. <paramref name="error"/> is a human-readable reason
        /// (already localised by the caller, not here) when the value cannot be used.</summary>
        internal static bool TryParse(string text, out HotkeyDefinition definition, out string error)
        {
            definition = Empty;
            error = null;
            if (string.IsNullOrWhiteSpace(text)) { error = "empty"; return false; }

            uint modifiers = 0;
            int key = 0;
            string keyName = null;
            foreach (string raw in text.Split('+'))
            {
                string part = raw.Trim();
                if (part.Length == 0) { error = "empty-segment"; return false; }
                switch (part.ToLowerInvariant())
                {
                    case "ctrl":
                    case "control": modifiers |= WindowInterop.MOD_CONTROL; continue;
                    case "alt": modifiers |= WindowInterop.MOD_ALT; continue;
                    case "shift": modifiers |= WindowInterop.MOD_SHIFT; continue;
                    case "win":
                    case "windows": modifiers |= WindowInterop.MOD_WIN; continue;
                }
                if (keyName != null) { error = "two-keys"; return false; }   // Ctrl+A+B
                keyName = part;
            }

            if (keyName == null) { error = "no-key"; return false; }
            if (modifiers == 0) { error = "no-modifier"; return false; }
            if (!TryParseKey(keyName, out key)) { error = "unknown-key:" + keyName; return false; }

            definition = new HotkeyDefinition(modifiers, key);
            return true;
        }

        /// <summary>Localised text for a <see cref="TryParse"/> error code ("no-key",
        /// "unknown-key:Q", ...), for the settings page.</summary>
        internal static string DescribeError(string code)
        {
            if (string.IsNullOrEmpty(code)) return string.Empty;
            const string unknownPrefix = "unknown-key:";
            if (code.StartsWith(unknownPrefix, StringComparison.Ordinal))
                return Loc.F("settings.hotkeys.err.unknown-key", code.Substring(unknownPrefix.Length));
            string text = Loc.T("settings.hotkeys.err." + code);
            // Loc.T returns the id itself when the key is missing; fall back to the code so a new
            // error variant stays readable instead of printing "settings.hotkeys.err.xyz".
            return text == "settings.hotkeys.err." + code ? code : text;
        }

        /// <summary>Parses <paramref name="text"/> or falls back to <paramref name="fallback"/>; the
        /// reason is handed back so the caller can log it once.</summary>
        internal static HotkeyDefinition ParseOrFallback(string text, string fallback, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(text))
            {
                // No stored value: the built-in default is a compile-time constant, so this succeeds.
                TryParse(fallback, out HotkeyDefinition built, out _);
                return built;
            }
            if (TryParse(text, out HotkeyDefinition parsed, out error)) return parsed;
            TryParse(fallback, out HotkeyDefinition def, out _);
            return def;
        }

        /// <summary>Canonical spelling: Ctrl, Alt, Shift, Win in that order, then the key.</summary>
        internal string Format()
        {
            if (IsEmpty) return string.Empty;
            var sb = new StringBuilder();
            if ((_modifiers & WindowInterop.MOD_CONTROL) != 0) sb.Append("Ctrl+");
            if ((_modifiers & WindowInterop.MOD_ALT) != 0) sb.Append("Alt+");
            if ((_modifiers & WindowInterop.MOD_SHIFT) != 0) sb.Append("Shift+");
            if ((_modifiers & WindowInterop.MOD_WIN) != 0) sb.Append("Win+");
            sb.Append(KeyName(_virtualKey));
            return sb.ToString();
        }

        public override string ToString() => Format();

        // ---------- key names ----------
        private static readonly Dictionary<string, int> Names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            { "Backspace", 0x08 }, { "Tab", 0x09 }, { "Enter", 0x0D }, { "Return", 0x0D },
            { "Esc", 0x1B }, { "Escape", 0x1B }, { "Space", 0x20 },
            { "PageUp", 0x21 }, { "PgUp", 0x21 }, { "PageDown", 0x22 }, { "PgDn", 0x22 },
            { "End", 0x23 }, { "Home", 0x24 },
            { "Left", 0x25 }, { "Up", 0x26 }, { "Right", 0x27 }, { "Down", 0x28 },
            { "PrintScreen", 0x2C }, { "PrtSc", 0x2C }, { "Insert", 0x2D }, { "Ins", 0x2D },
            { "Delete", 0x2E }, { "Del", 0x2E }, { "Pause", 0x13 },
            { "-", 0xBD }, { "=", 0xBB }, { "[", 0xDB }, { "]", 0xDD }, { ";", 0xBA },
            { "'", 0xDE }, { ",", 0xBC }, { ".", 0xBE }, { "/", 0xBF }, { "\\", 0xDC },
            { "`", 0xC0 },
        };

        private static bool TryParseKey(string name, out int virtualKey)
        {
            virtualKey = 0;
            if (Names.TryGetValue(name, out virtualKey)) return true;
            if (name.Length == 1)
            {
                char c = char.ToUpperInvariant(name[0]);
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) { virtualKey = c; return true; }
                return false;
            }
            // F1..F24
            if (name[0] == 'F' || name[0] == 'f')
            {
                if (int.TryParse(name.Substring(1), out int n) && n >= 1 && n <= 24)
                {
                    virtualKey = 0x6F + n;   // VK_F1 = 0x70
                    return true;
                }
            }
            return false;
        }

        private static string KeyName(int virtualKey)
        {
            if ((virtualKey >= 0x30 && virtualKey <= 0x39) || (virtualKey >= 0x41 && virtualKey <= 0x5A))
                return ((char)virtualKey).ToString();
            if (virtualKey >= 0x70 && virtualKey <= 0x87) return "F" + (virtualKey - 0x6F);
            foreach (KeyValuePair<string, int> pair in Names)
                if (pair.Value == virtualKey && pair.Key.Length > 1) return pair.Key;
            foreach (KeyValuePair<string, int> pair in Names)
                if (pair.Value == virtualKey) return pair.Key;
            return "0x" + virtualKey.ToString("X2");
        }
    }
}
