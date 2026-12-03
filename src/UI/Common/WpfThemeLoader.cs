using System.Runtime.CompilerServices;
using System.Windows;
using iNKORE.UI.WPF.Modern;
using iNKORE.UI.WPF.Modern.Common;
using iNKORE.UI.WPF.Modern.Controls;

namespace FluentMonitor
{
    /// <summary>
    /// Isolates every <c>iNKORE.UI.WPF.Modern</c> type reference from <see cref="App"/>'s startup
    /// path so an idle taskbar session never unpacks or initializes the WPF Fluent theme stack
    /// until an actual WPF window/dialog is about to open.
    /// </summary>
    internal static class WpfThemeLoader
    {
        internal static bool IsLoaded { get; private set; }

        /// <summary>
        /// Merges <see cref="ThemeResources"/> and <see cref="XamlControlsResources"/> into
        /// <see cref="Application.Resources"/> once and applies <paramref name="theme"/>. Disables
        /// <see cref="ShadowAssist.UseBitmapCache"/> before any window uses iNKORE templates (§48).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void EnsureLoaded(AppThemeSetting? theme)
        {
            if (!IsLoaded)
            {
                // Must be set before ANY iNKORE Window/Popup is created (UAC/lock-screen BitmapCache defect, §48).
                ShadowAssist.UseBitmapCache = false;

                var app = Application.Current;
                if (app != null)
                {
                    var merged = app.Resources.MergedDictionaries;
                    merged.Add(new ThemeResources());
                    merged.Add(new XamlControlsResources());
                }
                IsLoaded = true;
            }
            ApplyTheme(theme);
        }

        /// <summary>Updates iNKORE's application theme if the dictionaries are already loaded.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void ApplyTheme(AppThemeSetting? theme)
        {
            if (!IsLoaded) return;
            ThemeManager.Current.ApplicationTheme =
                theme == AppThemeSetting.Light ? ApplicationTheme.Light
                : theme == AppThemeSetting.Dark ? ApplicationTheme.Dark
                : (ApplicationTheme?)null;
        }
    }
}
