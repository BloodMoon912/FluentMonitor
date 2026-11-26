using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace FluentMonitor
{
    /// <summary>
    /// The Windows-wide appearance switches this app FOLLOWS instead of inventing its own.
    ///
    /// Two of them decide whether the app may animate at all, so they are read live at every
    /// human-paced moment (a menu opening, a page switch) rather than cached: the user can flip
    /// the switch while we run, and a stale cache would animate against their wish.
    ///
    /// * 动画效果 — 设置 → 辅助功能 → 视觉效果 → 动画效果 (<c>SPI_GETCLIENTAREAANIMATION</c>).
    ///   This is the "reduce motion" contract: when it is OFF the app must not animate, only
    ///   jump to the end state. The reference project this behaviour comes from
    ///   (Salyts/Taskbar-Fluent-Media-Player) has the same rule in its <c>MotionOn()</c>, which
    ///   ANDs the system answer with its own switch; we have no per-app switch, so the system
    ///   answer alone decides (<see cref="Motion"/>).
    /// * 透明效果 — 设置 → 个性化 → 颜色 → 透明效果 (<c>HKCU\…\Themes\Personalize\EnableTransparency</c>).
    ///   Acrylic/Mica are DWM materials, not ours to force, but the settings page surfaces this
    ///   state so "the window looks solid" is explained rather than mystery.
    ///
    /// Nothing here writes to Windows: the switches belong to the user, so the settings page
    /// shows them read-only and offers a button that opens the real Windows page
    /// (<see cref="Open"/>), which is also what the reference project falls back to when a
    /// registry write is not honoured.
    /// </summary>
    internal static class SystemEffects
    {
        private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SystemParametersInfo(uint action, uint param, out bool value, uint winIni);

        /// <summary>Whether Windows allows animation (动画效果 ON).</summary>
        public static bool AnimationsEnabled
        {
            get
            {
                try
                {
                    // The API answers FALSE when it cannot (or the switch is off); treat a failed
                    // call as "animations are fine" — refusing to animate because of an API hiccup
                    // would look like a broken popup.
                    return !SystemParametersInfo(SPI_GETCLIENTAREAANIMATION, 0, out bool on, 0) || on;
                }
                catch
                {
                    return true;
                }
            }
        }

        /// <summary>Whether the Windows "透明效果" switch is on (absent value = on).</summary>
        public static bool TransparencyEnabled
        {
            get
            {
                try
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    {
                        object value = key?.GetValue("EnableTransparency");
                        return !(value is int i) || i != 0;
                    }
                }
                catch
                {
                    return true;
                }
            }
        }

        /// <summary>设置 → 辅助功能 → 视觉效果 (holds 动画效果).</summary>
        public const string AnimationSettingsUri = "ms-settings:easeofaccess-visualeffects";

        /// <summary>设置 → 个性化 → 颜色 (holds 透明效果).</summary>
        public const string TransparencySettingsUri = "ms-settings:personalization-colors";

        /// <summary>Open a Windows settings page through the shell.</summary>
        public static void Open(string uri)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = uri, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("open-system-settings", "打开系统设置页失败：" + uri, ex);
            }
        }
    }
}
