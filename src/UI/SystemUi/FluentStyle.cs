using System;
using System.Collections.Generic;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;
using WUX = Microsoft.UI.Xaml;
using WUXC = Microsoft.UI.Xaml.Controls;
using WUXM = Microsoft.UI.Xaml.Media;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>Which of the reference's two button looks to apply.</summary>
    internal enum ButtonLook
    {
        /// <summary>Filled control: 1 px stroke whose bottom edge is a slightly stronger line (<c>strokeEdge</c>).</summary>
        Standard,

        /// <summary>Transparent until hovered (<c>subtleHover</c>) — navigation items and row buttons.</summary>
        Subtle,
    }

    /// <summary>
    /// The reference's <c>FluentColors</c> record: the nine colours every WinUI surface in
    /// Taskbar-Fluent-Media-Player is painted from.
    /// </summary>
    internal struct FluentPalette
    {
        internal Color Stroke;
        internal Color StrokeEdge;
        internal Color StrongStroke;
        internal Color Fill;
        internal Color FillHover;
        internal Color FillPressed;
        internal Color SubtleHover;
        internal Color SubtlePressed;
        internal Color InputFocus;
    }

    /// <summary>
    /// The visual language of github.com/Salyts/Taskbar-Fluent-Media-Player
    /// (<c>taskbar-fluent-media-player.wh.cpp</c>, MIT), ported to WinUI 3 and made the single
    /// source every WinUI surface in this app draws from: the 设置 window, its cards and rows,
    /// the detail popups, and the taskbar's right-click menu.
    ///
    /// The mapping is one-to-one with the reference functions so a value can always be traced
    /// back to its origin:
    ///
    /// <list type="table">
    /// <item><description><c>Fluent()</c> — <see cref="Palette"/></description></item>
    /// <item><description><c>WindowBackground()</c> / <c>InsetBackground()</c> — <see cref="WindowBackground"/>, <see cref="InsetBackground"/></description></item>
    /// <item><description><c>AccentBrush()</c> / <c>ShadeColor()</c> / <c>ContrastColor()</c> — <see cref="Accent"/>, <see cref="Shade"/>, <see cref="Contrast"/></description></item>
    /// <item><description><c>BottomEdgeBrush()</c> — <see cref="BottomEdge"/></description></item>
    /// <item><description><c>MakeCard()</c> / <c>MakeRow()</c> — <see cref="Card"/>, <see cref="AddRow"/></description></item>
    /// <item><description><c>StyleButton()</c> / <c>StyleAccentButton()</c> / <c>StyleTextBox()</c> / <c>MakeIconButton()</c> — same names here</description></item>
    /// <item><description><c>MotionOn()</c> / <c>StrongEaseOut()</c> / <c>MotionDuration()</c> — <see cref="MotionOn"/>, <see cref="StrongEaseOut"/>, <see cref="MotionMs"/></description></item>
    /// </list>
    ///
    /// Two deliberate deviations, both documented in <c>docs/gotchas.md</c> §53.5:
    ///  * the reference draws its buttons from a XAML template it loads itself; this port does the
    ///    same, but keeps a lightweight-styling fallback in case the template cannot be parsed
    ///    inside a WPF-hosted XAML island;
    ///  * a card's accent button cannot use the reference's composition-only hover, so the
    ///    pointer states drive the control's Background instead.
    /// </summary>
    internal static class FluentStyle
    {
        // =====================================================================================
        // Metrics — the reference's constants, kept by name so a diff against it is mechanical.
        // =====================================================================================

        // Settings shell: 240 px navigation column, 4/12/4 pane padding (xs::BuildShell).
        internal const double NavPaneWidth = 240;
        internal const double NavStep = 40;
        internal const double NavItemHeight = 36;
        internal const double NavPillWidth = 3;
        internal const double NavPillHeight = 16;
        internal const double NavIconSize = 16;
        internal const double NavIconSpacing = 14;
        internal const double NavItemPadLeft = 14;
        internal const double NavItemPadRight = 12;
        internal const double NavItemMarginV = 2;

        // Page: 28/16/28/28 panel margin, 28 pt SemiBold title, 14 pt SemiBold section headers.
        internal static readonly Thickness PageMargin = new Thickness(28, 16, 28, 28);
        internal const double PageTitleSize = 28;
        internal static readonly Thickness PageTitleMargin = new Thickness(0, 4, 0, 14);
        internal const double SectionSize = 14;
        internal static readonly Thickness SectionMargin = new Thickness(2, 24, 0, 8);

        // Cards and rows.
        internal const double CardRadius = 8;
        internal const double RowMinHeight = 44;
        internal static readonly Thickness CardPadding = new Thickness(14, 4, 14, 4);
        internal static readonly Thickness CardMargin = new Thickness(0, 0, 0, 4);
        internal static readonly Thickness RowPadding = new Thickness(4, 6, 4, 6);

        // Controls.
        internal const double ControlRadius = 4;
        internal const double ControlHeight = 32;
        internal const double IconButtonSize = 32;
        internal const double IconSize = 14;
        internal const double SecondarySize = 12;
        internal const double SecondaryOpacity = 0.6;
        internal const double CaptionSize = 11;
        internal const double CaptionOpacity = 0.55;

        // Disabled / collapsed body opacity (page off, expander closed).
        internal const double BodyOffOpacity = 0.45;

        // Scroll edge fade (28 one-pixel bands, smoothstep).
        internal const double ScrollFadeHeight = 28;

        // The reference's dropdown flyouts use radius 8 / padding 4 / MinWidth 0 (MakeDropdown's
        // FlyoutPresenterStyle, TFMP 24966-24973), but its right-click menu — the only flyout this app
        // shows — is left entirely to the framework, so those metrics are deliberately not carried
        // here: SystemMenu styles nothing. See docs/fluent-style.md.

        // Mini player / detail popup (13240-14000).
        internal const double MiniRadius = 6;
        internal const double MiniPadding = 16;
        internal const double MiniTitleSize = 16;
        internal const double MiniArtistSize = 13;
        internal const double MiniCaptionSize = 11;
        internal const double MiniRowHeight = 48;
        internal const double MiniButtonSize = 35;

        // Start Menu–style flyout shell shared by DetailWindowUi and MediaFlyoutHost.
        internal const int FlyoutGapDip = 12;
        internal const double FlyoutCornerRadius = 8;
        internal const double FlyoutCardRadius = 8;
        internal const double FlyoutRowRadius = 5;
        internal const double FlyoutFooterHeight = 44;

        // Motion (23951-24057).
        internal const int PageFadeOutMs = 90;
        internal const int ExpanderBodyMs = 180;
        internal const int ExpanderSlideMs = 220;
        internal const int ExpanderChevronMs = 200;
        internal const int PressInMs = 100;
        internal const int PressOutMs = 160;
        internal const int MenuOpenMs = 250;
        internal const int MenuOpenBounceMs = 420;

        private const string IconFontFamily = "Segoe Fluent Icons, Segoe MDL2 Assets";

        // =====================================================================================
        // Theme state
        // =====================================================================================

        private static bool _themeKnown;
        private static bool _light;
        private static bool _backdrop;

        /// <summary>Current system theme, read once per surface build through <see cref="SetTheme"/>.</summary>
        internal static bool IsLight
        {
            get
            {
                EnsureTheme();
                return _light;
            }
        }

        /// <summary>Declares the theme the surface is about to be built for.</summary>
        internal static void SetTheme(bool light, bool backdrop)
        {
            if (_themeKnown && _light == light && _backdrop == backdrop) return;

            // A first read is not a change: only surfaces that were already built have something
            // to redo (round-4 task 2).
            bool hadTheme = _themeKnown;
            _light = light;
            _backdrop = backdrop;
            _themeKnown = true;
            RefreshSystemAccent();
            // Templates bake the palette's colours into their visual states (the reference caches
            // one template per [light][look] for the same reason), so a theme change retires them.
            _buttonTemplates.Clear();
            _buttonTemplatesFailed.Clear();
            _fadeSupported = true;
            _reportedTemplatePath = false;

            if (!hadTheme)
                return;

            try
            {
                ThemeChanged?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("fluent-theme-event", "主题变更回调失败", ex);
            }
        }

        /// <summary>Raised when the palette actually changed — never on the first read. Only surfaces
        /// that opt in listen: the detail popup does, the taskbar overlay deliberately does not, so a
        /// running overlay keeps the behaviour it had before this event existed (round-4 task 2).</summary>
        internal static event Action ThemeChanged;

        /// <summary>Re-reads the system theme and returns true when it differs from the theme in use.
        /// A popup is built fresh on every click, so it calls this before building to avoid inheriting
        /// the theme the process read at startup. The value is process-wide: anything built after this
        /// call uses the new theme too, which is why only the popup's own window calls it.</summary>
        internal static bool RefreshThemeFromSystem()
        {
            EnsureTheme();
            bool light = ReadLightTheme();
            Color prevAccent = AccentColor;
            RefreshSystemAccent();
            bool accentChanged = AccentColor != prevAccent;
            if (light == _light && !accentChanged)
            {
                return false;
            }

            if (light != _light)
            {
                SetTheme(light, DwmMaterial.IsBackdropSupported);
            }
            else
            {
                _buttonTemplates.Clear();
                _buttonTemplatesFailed.Clear();
                try { ThemeChanged?.Invoke(); } catch { }
            }
            return true;
        }

        /// <summary>Reads the system theme from the registry (the same key the app's other
        /// surfaces use) and the Mica availability from <see cref="DwmMaterial"/>.</summary>
        internal static void RefreshTheme()
        {
            SetTheme(ReadLightTheme(), DwmMaterial.IsBackdropSupported);
        }

        internal static bool ReadLightTheme()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                           @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    return key?.GetValue("AppsUseLightTheme") is int v && v != 0;
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("fluent-theme", "读取系统主题失败", ex);
                return false;
            }
        }

        private static void EnsureTheme()
        {
            if (!_themeKnown) RefreshTheme();
        }

        /// <summary>The reference's icons are always Segoe Fluent Icons, with MDL2 as the fallback.</summary>
        internal static FontFamily IconFont => new FontFamily(IconFontFamily);

        internal static FontIcon Icon(string glyph, double size = IconSize) => new FontIcon
        {
            Glyph = glyph,
            FontSize = size,
            FontFamily = IconFont,
        };

        // =====================================================================================
        // Colour — Fluent() (24514), AccentBrush()/ShadeColor()/ContrastColor(), WindowBackground()
        // =====================================================================================

        /// <summary>Fallback accent only if Windows UISettings is unavailable.</summary>
        internal static readonly Color DefaultAccent = Color.FromArgb(0xFF, 0x66, 0xCF, 0xFD);

        private static Color? _accentOverride;
        private static Color? _systemAccentDark;
        private static Color? _systemAccentLight;
        private static Color? _systemAccentBase;
        private static bool _systemAccentRead;

        /// <summary>Re-reads Windows system Accent colors (Dark: AccentLight2, Light: AccentDark1).</summary>
        internal static void RefreshSystemAccent()
        {
            try
            {
                var ui = new UISettings();
                _systemAccentBase = ui.GetColorValue(UIColorType.Accent);
                _systemAccentDark = ui.GetColorValue(UIColorType.AccentLight2);
                _systemAccentLight = ui.GetColorValue(UIColorType.AccentDark1);
                _systemAccentRead = true;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("fluent-accent", "读取系统强调色失败，回退默认强调色", ex);
                _systemAccentBase = null;
                _systemAccentDark = null;
                _systemAccentLight = null;
                _systemAccentRead = true;
            }
        }

        internal static bool TryGetSystemBaseAccent(out Color color)
        {
            if (!_systemAccentRead) RefreshSystemAccent();
            if (_systemAccentBase.HasValue)
            {
                color = _systemAccentBase.Value;
                return true;
            }
            color = DefaultAccent;
            return false;
        }

        /// <summary>
        /// Lets a surface re-accent the whole visual language; normally null so Windows system Accent is used.
        /// </summary>
        internal static void SetAccent(Color? color) => _accentOverride = color;

        internal static Color AccentColor
        {
            get
            {
                EnsureTheme();
                if (_accentOverride.HasValue) return _accentOverride.Value;
                if (!_systemAccentRead) RefreshSystemAccent();
                Color? sys = _light ? _systemAccentLight : _systemAccentDark;
                return sys ?? DefaultAccent;
            }
        }

        internal static Color WarningColor
        {
            get
            {
                EnsureTheme();
                return _light
                    ? Color.FromArgb(0xFF, 0x9D, 0x5D, 0x00)
                    : Color.FromArgb(0xFF, 0xFC, 0xE1, 0x00);
            }
        }

        internal static Color CriticalColor
        {
            get
            {
                EnsureTheme();
                return _light
                    ? Color.FromArgb(0xFF, 0xC4, 0x2B, 0x1C)
                    : Color.FromArgb(0xFF, 0xFF, 0x99, 0xA4);
            }
        }

        internal static Color AccentIconContrast()
        {
            EnsureTheme();
            return _light
                ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0xFF, 0x00, 0x00, 0x00);
        }

        internal static WUXM.Brush AccentWithOpacity(double opacity)
        {
            var c = AccentColor;
            byte a = (byte)Math.Clamp((int)Math.Round(opacity * 255.0), 0, 255);
            return new WUXM.SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B));
        }

        /// <summary><c>ShadeColor</c>: delta &gt; 0 lightens toward white, delta &lt; 0 darkens toward black.</summary>
        internal static Color Shade(Color c, double delta)
        {
            if (delta > 0)
            {
                return Color.FromArgb(c.A,
                    (byte)Math.Round(c.R + (255 - c.R) * delta),
                    (byte)Math.Round(c.G + (255 - c.G) * delta),
                    (byte)Math.Round(c.B + (255 - c.B) * delta));
            }

            double k = 1.0 + delta;
            return Color.FromArgb(c.A,
                (byte)Math.Round(c.R * k),
                (byte)Math.Round(c.G * k),
                (byte)Math.Round(c.B * k));
        }

        /// <summary><c>ContrastColor</c>: black or white, whichever the accent needs on top of it.
        /// Uses the sRGB luminance the reference approximates.</summary>
        internal static Color Contrast(Color c)
        {
            double luma = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
            return luma > 0.55 ? Color.FromArgb(0xFF, 0x10, 0x10, 0x10) : Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
        }

        internal static WUXM.Brush Accent()
        {
            var c = AccentColor;
            return new WUXM.SolidColorBrush(Color.FromArgb(0xFF, c.R, c.G, c.B));
        }

        internal static WUXM.Brush AccentHover() => new WUXM.SolidColorBrush(Shade(AccentColor, -0.12));

        internal static WUXM.Brush AccentPressed() => new WUXM.SolidColorBrush(Shade(AccentColor, -0.24));

        /// <summary><c>Fluent()</c>: the nine-colour palette for the current theme.</summary>
        internal static FluentPalette Palette
        {
            get
            {
                EnsureTheme();
                if (_light)
                {
                    return new FluentPalette
                    {
                        Stroke = Color.FromArgb(0x0F, 0, 0, 0),
                        StrokeEdge = Color.FromArgb(0x29, 0, 0, 0),
                        StrongStroke = Color.FromArgb(0x72, 0, 0, 0),
                        Fill = Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF),
                        FillHover = Color.FromArgb(0x80, 0xF9, 0xF9, 0xF9),
                        FillPressed = Color.FromArgb(0x4D, 0xF9, 0xF9, 0xF9),
                        SubtleHover = Color.FromArgb(0x0A, 0, 0, 0),
                        SubtlePressed = Color.FromArgb(0x06, 0, 0, 0),
                        InputFocus = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
                    };
                }

                return new FluentPalette
                {
                    Stroke = Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF),
                    StrokeEdge = Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF),
                    StrongStroke = Color.FromArgb(0x8B, 0xFF, 0xFF, 0xFF),
                    Fill = Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF),
                    FillHover = Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF),
                    FillPressed = Color.FromArgb(0x08, 0xFF, 0xFF, 0xFF),
                    SubtleHover = Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF),
                    SubtlePressed = Color.FromArgb(0x0B, 0xFF, 0xFF, 0xFF),
                    InputFocus = Color.FromArgb(0xFF, 0x1F, 0x1F, 0x1F),
                };
            }
        }

        /// <summary><c>WindowBackground()</c>: solid #F3F3F3 / #202020, because a real WinUI window
        /// already shows its own Mica backdrop behind the transparent root.</summary>
        internal static WUXM.Brush WindowBackground()
        {
            EnsureTheme();
            return _light
                ? new WUXM.SolidColorBrush(Color.FromArgb(0xFF, 0xF3, 0xF3, 0xF3))
                : new WUXM.SolidColorBrush(Color.FromArgb(0xFF, 0x20, 0x20, 0x20));
        }

        /// <summary><c>InsetBackground()</c>: the slightly raised strip inside a window (menu bar,
        /// instrument panel) — translucent over Mica, solid without it.</summary>
        internal static WUXM.Brush InsetBackground()
        {
            EnsureTheme();
            if (_light)
            {
                return _backdrop
                    ? new WUXM.SolidColorBrush(Color.FromArgb(0x66, 0xF3, 0xF3, 0xF3))
                    : new WUXM.SolidColorBrush(Color.FromArgb(0xFF, 0xF3, 0xF3, 0xF3));
            }

            return _backdrop
                ? new WUXM.SolidColorBrush(Color.FromArgb(0x33, 0, 0, 0))
                : new WUXM.SolidColorBrush(Color.FromArgb(0xFF, 0x22, 0x22, 0x22));
        }

        /// <summary><c>MakeCard()</c> fill: translucent white over Mica, #FBFBFB / #2B2B2B without.</summary>
        internal static WUXM.Brush CardFill()
        {
            EnsureTheme();
            if (_light)
            {
                return _backdrop
                    ? new WUXM.SolidColorBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF))
                    : new WUXM.SolidColorBrush(Color.FromArgb(0xFF, 0xFB, 0xFB, 0xFB));
            }

            return _backdrop
                ? new WUXM.SolidColorBrush(Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF))
                : new WUXM.SolidColorBrush(Color.FromArgb(0xFF, 0x2B, 0x2B, 0x2B));
        }

        internal static WUXM.Brush CardStroke()
        {
            EnsureTheme();
            return _light
                ? new WUXM.SolidColorBrush(Color.FromArgb(20, 0, 0, 0))
                : new WUXM.SolidColorBrush(Color.FromArgb(24, 0xFF, 0xFF, 0xFF));
        }

        /// <summary>The 1 px rule the reference inserts between rows of a card.</summary>
        internal static WUXM.Brush RowSeparator()
        {
            EnsureTheme();
            return _light
                ? new WUXM.SolidColorBrush(Color.FromArgb(14, 0, 0, 0))
                : new WUXM.SolidColorBrush(Color.FromArgb(18, 0xFF, 0xFF, 0xFF));
        }

        internal static WUXM.Brush PrimaryText()
        {
            EnsureTheme();
            return _light
                ? new WUXM.SolidColorBrush(Color.FromArgb(0xE4, 0, 0, 0))
                : new WUXM.SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
        }

        internal static WUXM.Brush SecondaryText()
        {
            EnsureTheme();
            return _light
                ? new WUXM.SolidColorBrush(Color.FromArgb(0x9B, 0, 0, 0))
                : new WUXM.SolidColorBrush(Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF));
        }

        internal static WUXM.Brush TertiaryText()
        {
            EnsureTheme();
            return _light
                ? new WUXM.SolidColorBrush(Color.FromArgb(0x72, 0, 0, 0))
                : new WUXM.SolidColorBrush(Color.FromArgb(0x8B, 0xFF, 0xFF, 0xFF));
        }

        internal static WUXM.Brush DisabledText()
        {
            EnsureTheme();
            return _light
                ? new WUXM.SolidColorBrush(Color.FromArgb(0x5C, 0, 0, 0))
                : new WUXM.SolidColorBrush(Color.FromArgb(0x5D, 0xFF, 0xFF, 0xFF));
        }

        internal static Color DividerColor()
        {
            EnsureTheme();
            return _light
                ? Color.FromArgb(0x0F, 0, 0, 0)
                : Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF);
        }

        internal static WUXM.Brush DividerBrush() => new WUXM.SolidColorBrush(DividerColor());

        internal static WUXM.Brush SubtleHoverBrush() => new WUXM.SolidColorBrush(Palette.SubtleHover);

        internal static WUXM.Brush SubtlePressedBrush() => new WUXM.SolidColorBrush(Palette.SubtlePressed);

        // =====================================================================================
        // Start Menu–style flyout brushes & shared chrome factories
        // =====================================================================================

        /// <summary>1 px luminous neutral hairline border around Start Menu–style flyouts (avoids
        /// Windows accent-colour frame tinting while matching Start Menu &amp; Phone Link edges).</summary>
        internal static WUXM.Brush StartMenuFrameBorder()
        {
            EnsureTheme();
            return _light
                ? new WUXM.SolidColorBrush(Color.FromArgb(0x1C, 0x00, 0x00, 0x00))
                : new WUXM.SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
        }

        /// <summary>Translucent section-card surface over Desktop Acrylic, or slightly elevated
        /// solid surface when transparency/backdrop is unavailable.</summary>
        internal static WUXM.Brush StartMenuCardFill(bool painted)
        {
            EnsureTheme();
            if (_light)
            {
                return painted
                    ? new WUXM.SolidColorBrush(Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF))
                    : new WUXM.SolidColorBrush(Color.FromArgb(0xFF, 0xFB, 0xFB, 0xFB));
            }

            return painted
                ? new WUXM.SolidColorBrush(Color.FromArgb(0x0E, 0xFF, 0xFF, 0xFF))
                : new WUXM.SolidColorBrush(Color.FromArgb(0xFF, 0x2B, 0x2B, 0x2B));
        }

        /// <summary>1 px subtle stroke framing an inner Start Menu section card.</summary>
        internal static WUXM.Brush StartMenuCardStroke()
        {
            EnsureTheme();
            return _light
                ? new WUXM.SolidColorBrush(Color.FromArgb(0x12, 0x00, 0x00, 0x00))
                : new WUXM.SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
        }

        /// <summary>Darker translucent Start Menu bottom footer strip (~21% black over dark
        /// Desktop Acrylic, ~4% black over light Desktop Acrylic).</summary>
        internal static WUXM.Brush StartMenuFooterFill(bool painted)
        {
            EnsureTheme();
            if (_light)
            {
                return painted
                    ? new WUXM.SolidColorBrush(Color.FromArgb(0x0B, 0x00, 0x00, 0x00))
                    : new WUXM.SolidColorBrush(Color.FromArgb(0xFF, 0xEA, 0xEA, 0xEA));
            }

            return painted
                ? new WUXM.SolidColorBrush(Color.FromArgb(0x36, 0x00, 0x00, 0x00))
                : new WUXM.SolidColorBrush(Color.FromArgb(0xFF, 0x1A, 0x1A, 0x1A));
        }

        /// <summary>1 px hairline divider separating the Start Menu footer bar from body content.</summary>
        internal static WUXM.Brush StartMenuFooterDivider()
        {
            EnsureTheme();
            return _light
                ? new WUXM.SolidColorBrush(Color.FromArgb(0x12, 0x00, 0x00, 0x00))
                : new WUXM.SolidColorBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
        }

        /// <summary>Soft accent pill tint indicating an active pinned state in the footer bar.</summary>
        internal static WUXM.Brush StartMenuPinActiveFill()
        {
            EnsureTheme();
            return AccentWithOpacity(_light ? 0.16 : 0.22);
        }

        /// <summary>
        /// Backing surface layer for a Desktop Acrylic flyout: completely transparent when the
        /// compositor backdrop is attached (letting OS Start Menu Acrylic shine through cleanly), or
        /// the in-tree <c>SolidBackgroundFillColorBaseBrush</c> when unavailable so the window is
        /// never pure black (gotchas §57).
        /// </summary>
        internal static Border CreateFlyoutFallbackLayer(bool light, bool painted)
        {
            if (painted)
            {
                return new Border
                {
                    Background = new WUXM.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    IsHitTestVisible = false,
                };
            }

            try
            {
                string xaml =
                    "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'"
                    + " RequestedTheme='" + (light ? "Light" : "Dark") + "'"
                    + " Background='{ThemeResource SolidBackgroundFillColorBaseBrush}'"
                    + " IsHitTestVisible='False' />";
                if (XamlReader.Load(xaml) is Border border)
                {
                    return border;
                }
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("flyout-fallback-layer", "读取浮窗不透明回退层画刷失败", ex);
            }

            return new Border
            {
                Background = WindowBackground(),
                IsHitTestVisible = false,
            };
        }

        /// <summary>Top Z-order 1 px rounded hairline frame matching Windows 11 Start Menu.</summary>
        internal static Border CreateFlyoutFrameOverlay() => new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(FlyoutCornerRadius),
            BorderBrush = StartMenuFrameBorder(),
            IsHitTestVisible = false,
        };

        /// <summary>Standard Start Menu–style translucent rounded section card.</summary>
        internal static Border CreateFlyoutSectionCard(UIElement child, Thickness padding, bool painted = true) => new Border
        {
            Background = StartMenuCardFill(painted),
            BorderBrush = StartMenuCardStroke(),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(FlyoutCardRadius),
            Padding = padding,
            Child = child,
        };

        /// <summary>Standard 44 DIP Start Menu bottom footer bar (left status/source, right actions).</summary>
        internal static Border CreateFlyoutFooterBar(FrameworkElement leftContent, FrameworkElement rightContent, bool painted = true)
        {
            var grid = new Grid
            {
                Background = new WUXM.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (leftContent != null)
            {
                leftContent.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(leftContent, 0);
                grid.Children.Add(leftContent);
            }

            if (rightContent != null)
            {
                rightContent.VerticalAlignment = VerticalAlignment.Center;
                rightContent.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetColumn(rightContent, 1);
                grid.Children.Add(rightContent);
            }

            return new Border
            {
                Height = FlyoutFooterHeight,
                Background = StartMenuFooterFill(painted),
                BorderBrush = StartMenuFooterDivider(),
                BorderThickness = new Thickness(0, 1, 0, 0),
                CornerRadius = new CornerRadius(0, 0, FlyoutCornerRadius, FlyoutCornerRadius),
                Padding = new Thickness(14, 0, 12, 0),
                Child = grid,
            };
        }

        /// <summary>32×32 rounded subtle icon button for the Start Menu flyout footer action row.</summary>
        internal static Button MakeFlyoutFooterIconButton(string glyph, string tooltip, Action onClick, out FontIcon icon)
        {
            icon = Icon(glyph, IconSize);
            var button = new Button
            {
                Content = icon,
                Width = IconButtonSize,
                Height = IconButtonSize,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            StyleButton(button, ButtonLook.Subtle);
            button.CornerRadius = new CornerRadius(MiniRadius);
            if (!string.IsNullOrEmpty(tooltip))
            {
                ToolTipService.SetToolTip(button, tooltip);
                WUX.Automation.AutomationProperties.SetName(button, tooltip);
            }

            if (onClick != null)
            {
                button.Click += (s, e) => onClick();
            }

            return button;
        }

        /// <summary>Whether a pointer event originated inside an interactive control (button/slider),
        /// used to let empty header/footer space initiate pinned window dragging without stealing clicks.</summary>
        internal static bool IsInteractiveControl(DependencyObject source, DependencyObject stopAt)
        {
            DependencyObject current = source;
            while (current != null && !ReferenceEquals(current, stopAt))
            {
                if (current is WUXC.Primitives.ButtonBase || current is Slider)
                {
                    return true;
                }

                current = VisualTreeHelper.GetParent(current);
            }

            return false;
        }

        /// <summary>
        /// <c>BottomEdgeBrush(edge, rest, edgePx)</c>: a one-pixel "shadow" line under a control.
        /// The gradient runs bottom-to-top (a ScaleY = -1 transform) so the first stop lands on the
        /// bottom edge, which is what gives Fluent's buttons their hand-drawn bottom weight.
        /// </summary>
        internal static WUXM.Brush BottomEdge(Color edge, Color rest, double edgePx = 1.0)
        {
            var brush = new WUXM.LinearGradientBrush
            {
                MappingMode = WUXM.BrushMappingMode.Absolute,
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, edgePx),
                RelativeTransform = new WUXM.ScaleTransform { ScaleY = -1, CenterY = 0.5 },
            };
            var edgeStop = new WUXM.GradientStop { Color = edge, Offset = 1 };
            var restStop = new WUXM.GradientStop { Color = rest, Offset = 1 };
            brush.GradientStops.Add(edgeStop);
            brush.GradientStops.Add(restStop);
            return brush;
        }

        /// <summary>A solid brush straight from the palette.</summary>
        internal static WUXM.Brush Solid(Color c) => new WUXM.SolidColorBrush(c);

        // =====================================================================================
        // Text
        // =====================================================================================

        internal static TextBlock PageTitle(string text) => new TextBlock
        {
            Text = text,
            FontSize = PageTitleSize,
            FontWeight = FontWeights.SemiBold,
            Margin = PageTitleMargin,
            TextWrapping = TextWrapping.Wrap,
        };

        internal static TextBlock SectionHeader(string text) => new TextBlock
        {
            Text = text,
            FontSize = SectionSize,
            FontWeight = FontWeights.SemiBold,
            Margin = SectionMargin,
            TextWrapping = TextWrapping.Wrap,
        };

        internal static TextBlock Body(string text) => new TextBlock
        {
            Text = text,
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap,
        };

        internal static TextBlock Secondary(string text, double size = SecondarySize) => new TextBlock
        {
            Text = text,
            FontSize = size,
            Opacity = SecondaryOpacity,
            TextWrapping = TextWrapping.Wrap,
        };

        internal static TextBlock Caption(string text) => new TextBlock
        {
            Text = text,
            FontSize = CaptionSize,
            Opacity = CaptionOpacity,
            TextWrapping = TextWrapping.Wrap,
        };

        // =====================================================================================
        // Containers — MakeCard(), MakeRow(), the row separator
        // =====================================================================================

        /// <summary><c>MakeCard()</c>: 8 px radius, 1 px stroke, 14/4 padding, 4 px bottom margin.</summary>
        internal static Border Card(params UIElement[] children)
        {
            var panel = new WUXC.StackPanel { Spacing = 0 };
            if (children != null)
            {
                foreach (UIElement child in children)
                {
                    if (child != null) panel.Children.Add(child);
                }
            }

            return new Border
            {
                Background = CardFill(),
                BorderBrush = CardStroke(),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(CardRadius),
                Padding = CardPadding,
                Margin = CardMargin,
                Child = panel,
            };
        }

        /// <summary>A card with its own radius — the detail popup uses the mini player's 6 px.</summary>
        internal static Border InsetCard(double radius, Thickness padding, params UIElement[] children)
        {
            var panel = new WUXC.StackPanel { Spacing = 0 };
            if (children != null)
            {
                foreach (UIElement child in children)
                {
                    if (child != null) panel.Children.Add(child);
                }
            }

            return new Border
            {
                Background = CardFill(),
                BorderBrush = CardStroke(),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(radius),
                Padding = padding,
                Child = panel,
            };
        }

        /// <summary><c>MakeRow()</c>: two equal columns, 44 px minimum height, 4/6 padding. The label
        /// column is returned as a host so a caller can append a 12 px description under the label.</summary>
        internal static Grid Row(string label, out WUXC.StackPanel labelHost)
        {
            var grid = new Grid { MinHeight = RowMinHeight, Padding = RowPadding };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            labelHost = new WUXC.StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            labelHost.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(labelHost, 0);
            grid.Children.Add(labelHost);
            return grid;
        }

        /// <summary>Adds the reference's two-column row to a card panel and returns the right-hand
        /// column's host (so a caller can keep a reference to a value TextBlock).</summary>
        internal static WUXC.StackPanel AddRow(WUXC.StackPanel panel, string label, string description, FrameworkElement control, bool stretch = false)
        {
            Grid grid = Row(label, out WUXC.StackPanel left);
            if (!string.IsNullOrEmpty(description))
            {
                left.Children.Add(new TextBlock
                {
                    Text = description,
                    FontSize = SecondarySize,
                    Opacity = SecondaryOpacity,
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            var right = new WUXC.StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = stretch ? HorizontalAlignment.Stretch : HorizontalAlignment.Right,
                Spacing = 0,
            };
            if (control != null)
            {
                control.VerticalAlignment = VerticalAlignment.Center;
                if (stretch) control.HorizontalAlignment = HorizontalAlignment.Stretch;
                right.Children.Add(control);
            }

            Grid.SetColumn(right, 1);
            grid.Children.Add(right);
            panel.Children.Add(grid);
            return right;
        }

        /// <summary>Adds a label/value row and returns the value TextBlock for per-tick updates.</summary>
        internal static TextBlock AddTextRow(WUXC.StackPanel panel, string label, string value, string description = null)
        {
            var text = new TextBlock
            {
                Text = value,
                TextAlignment = TextAlignment.Right,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            AddRow(panel, label, description, text, stretch: true);
            return text;
        }

        /// <summary>The reference's 1 px rule between rows of the same card.</summary>
        internal static Border Separator() => new Border
        {
            Height = 1,
            Background = RowSeparator(),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        // =====================================================================================
        // Buttons — StyleButton(), StyleAccentButton(), MakeIconButton()
        // =====================================================================================

        // The reference's button template, verbatim in shape (taskbar-fluent-media-player.wh.cpp
        // StyleButton(), line 24591): a transparent Grid carries the CommonStates, the Border binds
        // the Button's own Background/BorderBrush/BorderThickness/CornerRadius, and the pressed state
        // strengthens the stroke and drops the content to 0.79 while Disabled drops it to 0.36.
        // HOVER / PRESSED / PRESSEDEDGE / FADE are replaced per theme before the XAML is loaded,
        // exactly as the reference substitutes them.
        private const string ButtonTemplateXaml =
            "<ControlTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"" +
            " xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" TargetType=\"Button\">" +
            "<Grid Background=\"Transparent\">" +
            "<VisualStateManager.VisualStateGroups><VisualStateGroup x:Name=\"CommonStates\">" +
            "<VisualState x:Name=\"Normal\"/>" +
            "<VisualState x:Name=\"PointerOver\"><VisualState.Setters><Setter Target=\"Bd.Background\" Value=\"HOVER\"/>" +
            "</VisualState.Setters></VisualState>" +
            "<VisualState x:Name=\"Pressed\"><VisualState.Setters><Setter Target=\"Bd.Background\" Value=\"PRESSED\"/>" +
            "PRESSEDEDGE<Setter Target=\"Cp.Opacity\" Value=\"0.79\"/></VisualState.Setters></VisualState>" +
            "<VisualState x:Name=\"Disabled\"><VisualState.Setters><Setter Target=\"Cp.Opacity\" Value=\"0.36\"/>" +
            "</VisualState.Setters></VisualState>" +
            "</VisualStateGroup></VisualStateManager.VisualStateGroups>" +
            "<Border x:Name=\"Bd\" Background=\"{TemplateBinding Background}\" BorderBrush=\"{TemplateBinding BorderBrush}\" " +
            "BorderThickness=\"{TemplateBinding BorderThickness}\" CornerRadius=\"{TemplateBinding CornerRadius}\">FADE" +
            "<ContentPresenter x:Name=\"Cp\" Margin=\"{TemplateBinding Padding}\" " +
            "HorizontalAlignment=\"{TemplateBinding HorizontalContentAlignment}\" " +
            "VerticalAlignment=\"{TemplateBinding VerticalContentAlignment}\" " +
            "Foreground=\"{TemplateBinding Foreground}\"/>" +
            "</Border></Grid></ControlTemplate>";

        private static readonly Dictionary<string, ControlTemplate> _buttonTemplates =
            new Dictionary<string, ControlTemplate>();

        private static readonly HashSet<string> _buttonTemplatesFailed = new HashSet<string>();

        /// <summary>Whether <c>Border.BackgroundTransition</c> (the reference's <c>FADE</c>) parsed.
        /// WinUI 3 does not expose it on every element, so the first failure drops it for good.</summary>
        private static bool _fadeSupported = true;

        /// <summary>Which code path the button look ended up on — logged once.</summary>
        private static bool _reportedTemplatePath;

        /// <summary>The reference's <c>XamlColor()</c>: a colour as <c>#AARRGGBB</c> for a template.</summary>
        private static string XamlColor(Color c) =>
            "#" + c.A.ToString("X2") + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");

        /// <summary>The reference's <c>BrushFadeXaml()</c>: an 83 ms background transition, or nothing
        /// when the person's animations are off.</summary>
        private static string BrushFadeXaml() =>
            MotionOn
                ? "<Border.BackgroundTransition><BrushTransition Duration=\"0:0:0.083\"/></Border.BackgroundTransition>"
                : string.Empty;

        /// <summary>
        /// Builds both button templates once, at startup, and reports in the log what actually
        /// loaded — the only honest way to know the reference's XAML survives a WinUI 3 build
        /// without a person having to open a window first.
        /// </summary>
        internal static void Preflight()
        {
            EnsureTheme();
            var p = Palette;
            ControlTemplate standard = GetButtonTemplate(false, p.FillHover, p.FillPressed, p.Stroke);
            ControlTemplate subtle = GetButtonTemplate(true, p.SubtleHover, p.SubtlePressed, p.Stroke);
            Logger.Info(
                "FluentStyle：按鈕模板預檢 標準=" + (standard != null) +
                " 輕量=" + (subtle != null) +
                " 背景漸變FADE=" + _fadeSupported +
                " 主題=" + (IsLight ? "light" : "dark"));
        }

        private static ControlTemplate LoadTemplate(string xaml)
        {
            try
            {
                return (ControlTemplate)XamlReader.Load(xaml);
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("fluent-template", "FluentStyle：模板 XAML 載入失敗", ex);
                return null;
            }
        }

        /// <summary><c>StyleButton(b, ButtonLook)</c>: 4 px radius, 1 px bottom-weighted stroke,
        /// hover/pressed from the palette, 0.79 content opacity while pressed, 0.36 while disabled.</summary>
        internal static void StyleButton(Button b, ButtonLook look = ButtonLook.Standard)
        {
            if (b == null) return;

            var p = Palette;
            bool subtle = look == ButtonLook.Subtle;
            Color fill = subtle ? Color.FromArgb(0, 0, 0, 0) : p.Fill;
            Color hover = subtle ? p.SubtleHover : p.FillHover;
            Color pressed = subtle ? p.SubtlePressed : p.FillPressed;

            b.UseSystemFocusVisuals = true;
            b.CornerRadius = new CornerRadius(ControlRadius);
            if (subtle)
            {
                b.Background = new WUXM.SolidColorBrush(fill);
                b.BorderThickness = new Thickness(0);
            }
            else
            {
                b.Background = new WUXM.SolidColorBrush(p.Fill);
                b.BorderBrush = BottomEdge(p.StrokeEdge, p.Stroke);
                b.BorderThickness = new Thickness(1);
            }

            ControlTemplate template = GetButtonTemplate(subtle, hover, pressed, p.Stroke);
            if (template != null)
            {
                b.Template = template;
                return;
            }

            // Fallback: WinUI's own template, re-pointed at the same colours through the documented
            // lightweight-styling resource keys.
            ApplyButtonResources(b, fill, hover, pressed, look);
        }

        private static ControlTemplate GetButtonTemplate(bool subtle, Color hover, Color pressed, Color stroke)
        {
            string key = (IsLight ? "light" : "dark") + (subtle ? "-subtle" : "-standard");
            if (_buttonTemplates.TryGetValue(key, out ControlTemplate cached)) return cached;
            if (_buttonTemplatesFailed.Contains(key)) return null;

            string xaml = FillButtonTemplate(hover, pressed, stroke, subtle, MotionOn ? BrushFadeXaml() : string.Empty);
            ControlTemplate template = LoadTemplate(xaml);
            if (template == null && _fadeSupported)
            {
                // Retry without the background fade before giving up on the reference template.
                _fadeSupported = false;
                template = LoadTemplate(FillButtonTemplate(hover, pressed, stroke, subtle, string.Empty));
            }

            if (template == null)
            {
                _buttonTemplatesFailed.Add(key);
                if (!_reportedTemplatePath)
                {
                    _reportedTemplatePath = true;
                    Logger.WarnOnce("fluent-button-template",
                        "FluentStyle：按钮模板载入失败，改用 WinUI 内建模板 + 轻量样式（按下时的 0.79 内容透明度无法复刻）");
                }

                return null;
            }

            _buttonTemplates[key] = template;
            if (!_reportedTemplatePath)
            {
                _reportedTemplatePath = true;
                Logger.Info("FluentStyle：按钮模板已由 XamlReader 载入（按下 0.79 / 停用 0.36 / 83ms 背景过渡，与参考实现同构）");
            }

            return template;
        }

        private static string FillButtonTemplate(Color hover, Color pressed, Color stroke, bool subtle, string fade)
        {
            return ButtonTemplateXaml
                .Replace("HOVER", XamlColor(hover))
                .Replace("PRESSEDEDGE",
                    subtle ? string.Empty : "<Setter Target=\"Bd.BorderBrush\" Value=\"" + XamlColor(stroke) + "\"/>")
                .Replace("PRESSED", XamlColor(pressed))
                .Replace("FADE", fade);
        }

        // ---- The reference's button feedback: a word or a check mark for a moment --------------

        /// <summary><c>SetButtonLabel(b, text)</c>: a button's text wraps instead of clipping, because
        /// translations run long.</summary>
        internal static void SetButtonLabel(Button b, string text)
        {
            if (b == null) return;
            if (b.Content is TextBlock label)
            {
                label.Text = text;
                return;
            }

            b.Content = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
            };
        }

        /// <summary><c>FlashCheckMark(icon)</c>: an icon button says it worked with a check mark,
        /// then shows its glyph again 1.5 s later.</summary>
        internal static void FlashCheckMark(FontIcon icon)
        {
            if (icon == null) return;
            string glyph = icon.Glyph;
            icon.Glyph = "\uE73E";
            var back = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(1500),
            };
            back.Tick += (s, e) =>
            {
                back.Stop();
                icon.Glyph = glyph;
            };
            back.Start();
        }

        /// <summary><c>FlashButtonLabel(b, flash, label)</c>: says what a button just did, then shows
        /// its label again 1.5 s later (icon buttons flash a check mark).</summary>
        internal static void FlashButtonLabel(Button b, string flash, string label)
        {
            if (b == null) return;
            if (b.Content is FontIcon icon)
            {
                FlashCheckMark(icon);
                return;
            }

            SetButtonLabel(b, flash);
            var back = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(1500),
            };
            back.Tick += (s, e) =>
            {
                back.Stop();
                SetButtonLabel(b, label);
            };
            back.Start();
        }

        /// <summary><c>EntranceTransitions(fromY)</c>: the staggered slide-in a page's cards get.</summary>
        internal static void StaggerIn(Panel panel, double fromY = 24)
        {
            if (panel == null || !MotionOn) return;
            var transitions = new TransitionCollection();
            transitions.Add(new EntranceThemeTransition
            {
                IsStaggeringEnabled = true,
                FromVerticalOffset = fromY,
            });
            panel.ChildrenTransitions = transitions;
        }

        private static void ApplyButtonResources(Button b, Color fill, Color hover, Color pressed, ButtonLook look)
        {
            var p = Palette;
            b.Resources["ButtonBackground"] = new WUXM.SolidColorBrush(fill);
            b.Resources["ButtonBackgroundPointerOver"] = new WUXM.SolidColorBrush(hover);
            b.Resources["ButtonBackgroundPressed"] = new WUXM.SolidColorBrush(pressed);
            b.Resources["ButtonBackgroundDisabled"] = new WUXM.SolidColorBrush(fill);
            b.Resources["ButtonBorderBrush"] = BottomEdge(p.StrokeEdge, p.Stroke);
            b.Resources["ButtonBorderBrushPointerOver"] = BottomEdge(p.StrokeEdge, p.Stroke);
            b.Resources["ButtonBorderBrushPressed"] = BottomEdge(p.Stroke, p.Stroke);
            b.Resources["ButtonBorderBrushDisabled"] = new WUXM.SolidColorBrush(p.Stroke);
            b.Resources["ButtonBorderThemeThickness"] = look == ButtonLook.Subtle ? new Thickness(0) : new Thickness(1);
            b.Resources["ControlCornerRadius"] = new CornerRadius(ControlRadius);
            b.Resources["ButtonPadding"] = new Thickness(11, 6, 11, 7);
        }

        /// <summary>A standard-look button with the reference's 11/6/11/7 padding and wrapping label.</summary>
        internal static Button TextButton(string text, ButtonLook look = ButtonLook.Standard)
        {
            var b = new Button
            {
                Padding = new Thickness(11, 6, 11, 7),
                MinHeight = ControlHeight,
                VerticalAlignment = VerticalAlignment.Center,
                Content = new TextBlock
                {
                    Text = text,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                },
            };
            StyleButton(b, look);
            return b;
        }

        /// <summary><c>StyleAccentButton(b)</c>: accent fill, contrasting foreground, 4 px radius,
        /// and the reference's 0.97 press scale.</summary>
        internal static Button AccentButton(string text)
        {
            var p = AccentColor;
            var b = new Button
            {
                Padding = new Thickness(11, 6, 11, 7),
                MinHeight = ControlHeight,
                CornerRadius = new CornerRadius(ControlRadius),
                Content = new TextBlock
                {
                    Text = text,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                },
            };

            b.Background = Accent();
            b.Foreground = new WUXM.SolidColorBrush(Contrast(p));
            b.BorderThickness = new Thickness(0);
            b.Resources["ButtonBackground"] = Accent();
            b.Resources["ButtonBackgroundPointerOver"] = AccentHover();
            b.Resources["ButtonBackgroundPressed"] = AccentPressed();
            b.Resources["ButtonBackgroundDisabled"] = new WUXM.SolidColorBrush(Shade(p, -0.06));
            b.Resources["ButtonForegroundPointerOver"] = new WUXM.SolidColorBrush(Contrast(p));
            b.Resources["ButtonForegroundPressed"] = new WUXM.SolidColorBrush(Contrast(p));
            b.Resources["ControlCornerRadius"] = new CornerRadius(ControlRadius);

            // Press scale: RenderTransformOrigin centre, 0.97 in / 1.0 out.
            b.RenderTransformOrigin = new Point(0.5, 0.5);
            var scale = new WUXM.ScaleTransform();
            b.RenderTransform = scale;
            b.PointerPressed += (s, e) => AnimateScale(scale, 0.97, PressInMs);
            b.PointerReleased += (s, e) => AnimateScale(scale, 1.0, PressOutMs);
            b.PointerExited += (s, e) => AnimateScale(scale, 1.0, PressOutMs);
            b.PointerCaptureLost += (s, e) => AnimateScale(scale, 1.0, PressOutMs);
            return b;
        }

        /// <summary><c>MakeIconButton(glyph, name)</c>: a 32 px square glyph button with a tooltip and
        /// an automation name (the reference sets both).</summary>
        internal static Button IconButton(string glyph, string tooltip, bool square = true)
        {
            var b = new Button
            {
                Content = Icon(glyph, IconSize),
                Padding = new Thickness(0),
                MinWidth = square ? IconButtonSize : 0,
                Height = IconButtonSize,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            StyleButton(b, ButtonLook.Standard);
            if (!string.IsNullOrEmpty(tooltip))
            {
                ToolTipService.SetToolTip(b, tooltip);
                WUX.Automation.AutomationProperties.SetName(b, tooltip);
            }

            return b;
        }

        // =====================================================================================
        // Text boxes, toggles, pickers — StyleTextBox() and the accent resource overrides
        // =====================================================================================

        /// <summary><c>StyleTextBox(tb, multiline)</c>, expressed through WinUI's lightweight styling
        /// because the reference's own TextBox template exists only inside its XAML window.</summary>
        internal static void StyleTextBox(TextBox tb, bool multiline = false)
        {
            if (tb == null) return;
            var p = Palette;
            tb.MinHeight = ControlHeight;
            tb.CornerRadius = new CornerRadius(ControlRadius);
            tb.SelectionHighlightColor = new WUXM.SolidColorBrush(AccentColor);

            tb.Resources["TextControlBackground"] = new WUXM.SolidColorBrush(p.Fill);
            tb.Resources["TextControlBackgroundPointerOver"] = new WUXM.SolidColorBrush(p.FillHover);
            tb.Resources["TextControlBackgroundFocused"] = new WUXM.SolidColorBrush(p.InputFocus);
            tb.Resources["TextControlBorderBrush"] = BottomEdge(p.StrongStroke, p.Stroke);
            tb.Resources["TextControlBorderBrushPointerOver"] = BottomEdge(p.StrongStroke, p.Stroke);
            tb.Resources["TextControlBorderBrushFocused"] = BottomEdge(AccentColor, p.Stroke, 2.0);
            tb.Resources["TextControlBorderThemeThickness"] = new Thickness(1);
            tb.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(1, 1, 1, 2);
            tb.Resources["TextControlThemePadding"] = multiline
                ? new Thickness(10, 6, 8, 6)
                : new Thickness(10, 0, 8, 0);
            tb.Resources["ControlCornerRadius"] = new CornerRadius(ControlRadius);
        }

        /// <summary>The reference re-points every "on" state of a toggle at the accent colour;
        /// WinUI 3 reaches the same brushes through these keys.</summary>
        internal static void StyleToggleSwitch(ToggleSwitch toggle)
        {
            if (toggle == null) return;
            Color accent = AccentColor;
            var on = new WUXM.SolidColorBrush(Color.FromArgb(0xFF, accent.R, accent.G, accent.B));
            var onHover = AccentHover();
            var onPressed = AccentPressed();
            toggle.Resources["ToggleSwitchFillOn"] = on;
            toggle.Resources["ToggleSwitchFillOnPointerOver"] = onHover;
            toggle.Resources["ToggleSwitchFillOnPressed"] = onPressed;
            toggle.Resources["ToggleSwitchStrokeOn"] = on;
            toggle.Resources["ToggleSwitchStrokeOnPointerOver"] = onHover;
            toggle.Resources["ToggleSwitchStrokeOnPressed"] = onPressed;
            toggle.Resources["ToggleSwitchKnobFillOn"] = new WUXM.SolidColorBrush(Contrast(accent));
            toggle.Resources["ToggleSwitchKnobFillOnPointerOver"] = new WUXM.SolidColorBrush(Contrast(accent));
            toggle.Resources["ToggleSwitchKnobFillOnPressed"] = new WUXM.SolidColorBrush(Contrast(accent));
        }

        /// <summary>
        /// <c>StylePasswordBox(pb)</c>: a password field is the same input box as
        /// <see cref="StyleTextBox"/> — WinUI's PasswordBox draws itself from the shared
        /// TextControl* keys, so pointing those at the palette is enough and no template is
        /// replaced. Used by the Clash secret field.
        /// </summary>
        internal static void StylePasswordBox(PasswordBox pb)
        {
            if (pb == null) return;
            var p = Palette;
            pb.MinHeight = ControlHeight;
            pb.CornerRadius = new CornerRadius(ControlRadius);

            pb.Resources["TextControlBackground"] = new WUXM.SolidColorBrush(p.Fill);
            pb.Resources["TextControlBackgroundPointerOver"] = new WUXM.SolidColorBrush(p.FillHover);
            pb.Resources["TextControlBackgroundFocused"] = new WUXM.SolidColorBrush(p.InputFocus);
            pb.Resources["TextControlBorderBrush"] = BottomEdge(p.StrongStroke, p.Stroke);
            pb.Resources["TextControlBorderBrushPointerOver"] = BottomEdge(p.StrongStroke, p.Stroke);
            pb.Resources["TextControlBorderBrushFocused"] = BottomEdge(AccentColor, p.Stroke, 2.0);
            pb.Resources["TextControlBorderThemeThickness"] = new Thickness(1);
            pb.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(1, 1, 1, 2);
            pb.Resources["TextControlThemePadding"] = new Thickness(10, 0, 8, 0);
            pb.Resources["ControlCornerRadius"] = new CornerRadius(ControlRadius);
        }

        /// <summary>
        /// <c>StyleComboBox(cb)</c>: the reference draws its own dropdown (TFMP 24966-24973 for the
        /// panel, the row height and the surface), and its closed box is the same filled input as a
        /// text box. WinUI's ComboBox template binds Background/BorderBrush/BorderThickness and the
        /// ComboBox* keys, so the closed box can be matched without replacing the template — the
        /// popup keeps the framework's own acrylic panel, which is what the reference's context menu
        /// does too.
        /// </summary>
        internal static void StyleComboBox(ComboBox cb)
        {
            if (cb == null) return;
            var p = Palette;
            cb.MinHeight = ControlHeight;
            cb.CornerRadius = new CornerRadius(ControlRadius);
            cb.Background = new WUXM.SolidColorBrush(p.Fill);
            cb.BorderBrush = BottomEdge(p.StrongStroke, p.Stroke);
            cb.BorderThickness = new Thickness(1);

            cb.Resources["ComboBoxBackground"] = new WUXM.SolidColorBrush(p.Fill);
            cb.Resources["ComboBoxBackgroundPointerOver"] = new WUXM.SolidColorBrush(p.FillHover);
            cb.Resources["ComboBoxBackgroundPressed"] = new WUXM.SolidColorBrush(p.FillPressed);
            cb.Resources["ComboBoxBackgroundFocused"] = new WUXM.SolidColorBrush(p.InputFocus);
            cb.Resources["ComboBoxBorderBrush"] = BottomEdge(p.StrongStroke, p.Stroke);
            cb.Resources["ComboBoxBorderBrushPointerOver"] = BottomEdge(p.StrongStroke, p.Stroke);
            cb.Resources["ComboBoxBorderBrushPressed"] = BottomEdge(p.StrongStroke, p.Stroke);
            cb.Resources["ComboBoxBorderBrushFocused"] = BottomEdge(AccentColor, p.Stroke, 2.0);
            cb.Resources["ControlCornerRadius"] = new CornerRadius(ControlRadius);
        }

        /// <summary>Re-points the accent-derived theme resources inside a surface's root, so that
        /// controls this app does not style by hand (checkboxes, sliders, the selected row of a
        /// list) still land on the same accent as everything else.</summary>
        internal static void ApplyAccentResources(ResourceDictionary resources)
        {
            if (resources == null) return;
            Color accent = AccentColor;
            resources["SystemAccentColor"] = accent;
            resources["SystemAccentColorLight1"] = Shade(accent, 0.1);
            resources["SystemAccentColorLight2"] = Shade(accent, 0.2);
            resources["SystemAccentColorLight3"] = Shade(accent, 0.3);
            resources["SystemAccentColorDark1"] = Shade(accent, -0.1);
            resources["SystemAccentColorDark2"] = Shade(accent, -0.2);
            resources["SystemAccentColorDark3"] = Shade(accent, -0.3);
            resources["AccentFillColorDefaultBrush"] = Accent();
            resources["AccentFillColorSecondaryBrush"] = AccentHover();
            resources["AccentFillColorTertiaryBrush"] = AccentPressed();
            resources["SystemControlHighlightAccentBrush"] = Accent();
            resources["SystemControlBackgroundAccentBrush"] = Accent();
            resources["TextOnAccentFillColorPrimaryBrush"] = new WUXM.SolidColorBrush(Contrast(accent));
        }

        // =====================================================================================
        // Motion — MotionOn(), StrongEaseOut(), MotionDuration(), Animate()
        // =====================================================================================

        // Storyboards must stay reachable until they finish, or the GC can collect them mid-run.
        private static readonly List<Storyboard> _running = new List<Storyboard>();

        /// <summary><c>MotionOn()</c>: the system's 动画效果 switch decides, live, per call.</summary>
        internal static bool MotionOn => SystemEffects.AnimationsEnabled;

        /// <summary><c>MotionDuration(ms)</c>: 0 when motion is off, which makes every storyboard a
        /// no-op that lands on its final value.</summary>
        internal static int MotionMs(int ms) => MotionOn ? ms : 0;

        /// <summary>
        /// CubicEase / EaseIn — the reference's nav pill stretches into its new position on this
        /// curve for 110 ms before the settle takes over (TFMP 28539-28654).
        /// </summary>
        internal static EasingFunctionBase CubicEaseIn()
        {
            return new CubicEase { EasingMode = EasingMode.EaseIn };
        }

        /// <summary>
        /// ExponentialEase exponent 4 / EaseOut — the pill's settle, exactly the reference's curve
        /// (TFMP 28556-28563). StrongEaseOut() is exponent 5 and belongs to the page entrances.
        /// </summary>
        internal static EasingFunctionBase SettleEase()
        {
            return new ExponentialEase { Exponent = 4.0, EasingMode = EasingMode.EaseOut };
        }

        /// <summary><c>StrongEaseOut()</c>: ExponentialEase(Exponent 5, EaseOut) — page entrances.
        /// The nav pill settles on <see cref="SettleEase"/> (exponent 4) instead.</summary>
        internal static EasingFunctionBase StrongEaseOut() => new ExponentialEase
        {
            Exponent = 5.0,
            EasingMode = EasingMode.EaseOut,
        };

        /// <summary>CubicEase(EaseInOut) — the reference uses it for colour transitions.</summary>
        internal static EasingFunctionBase SoftEase() => new CubicEase { EasingMode = EasingMode.EaseInOut };

        /// <summary><c>BackEase(Amplitude 0.35, EaseOut)</c> — the mini player's bouncy opening.</summary>
        internal static EasingFunctionBase BounceEase() => new BackEase
        {
            Amplitude = 0.35,
            EasingMode = EasingMode.EaseOut,
        };

        /// <summary><c>CircleEase(EaseOut)</c> — the non-bouncy opening.</summary>
        internal static EasingFunctionBase CircleEaseOut() => new CircleEase { EasingMode = EasingMode.EaseOut };

        /// <summary><c>AnimateTo(target, property, to, ms, from)</c>. The property is a storyboard
        /// path ("Opacity", "Translation", "(UIElement.RenderTransform).(TranslateTransform.Y)" …).</summary>
        internal static void AnimateTo(DependencyObject target, string property, double to, int ms, double? from = null,
            EasingFunctionBase ease = null, Action completed = null)
        {
            if (target == null) return;
            int duration = MotionMs(ms);
            var animation = new DoubleAnimation
            {
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(Math.Max(0, duration))),
                EnableDependentAnimation = true,
            };
            if (from.HasValue) animation.From = from.Value;
            if (ease != null) animation.EasingFunction = ease;

            var storyboard = new Storyboard { FillBehavior = FillBehavior.Stop };
            Storyboard.SetTarget(storyboard, target);
            Storyboard.SetTargetProperty(storyboard, property);
            storyboard.Children.Add(animation);
            Run(storyboard, completed);
        }

        /// <summary>Fade an element in from <paramref name="fromOpacity"/> to 1.</summary>
        internal static void FadeIn(FrameworkElement target, int ms = 180, double fromOpacity = 0, Action completed = null)
        {
            if (target == null) return;
            target.Opacity = 1;
            if (!MotionOn)
            {
                completed?.Invoke();
                return;
            }

            AnimateTo(target, "Opacity", 1, ms, fromOpacity, StrongEaseOut(), completed);
        }

        /// <summary>
        /// The mini player's opening: the content slides in from off the animation's edge with a
        /// BackEase bounce (420 ms) or a CircleEase settle (250 ms).
        /// </summary>
        internal static void SlideIn(FrameworkElement target, bool horizontal, double offset, bool bounce)
        {
            if (target == null) return;
            target.Opacity = 1;
            var translate = new TranslateTransform();
            target.RenderTransform = translate;
            if (!MotionOn) return;

            int ms = bounce ? MenuOpenBounceMs : MenuOpenMs;
            var ease = bounce ? BounceEase() : CircleEaseOut();
            AnimateTo(translate, horizontal ? "X" : "Y", 0, ms, offset, ease);
        }

        private static void AnimateScale(ScaleTransform scale, double to, int ms)
        {
            if (scale == null) return;
            AnimateTo(scale, "ScaleX", to, ms, null, StrongEaseOut());
            AnimateTo(scale, "ScaleY", to, ms, null, StrongEaseOut());
        }

        private static void Run(Storyboard storyboard, Action completed)
        {
            storyboard.Completed += (s, e) =>
            {
                try
                {
                    completed?.Invoke();
                }
                catch (Exception ex)
                {
                    Logger.WarnOnce("fluent-motion", "动效完成回调失败", ex);
                }
                finally
                {
                    _running.Remove(storyboard);
                }
            };
            _running.Add(storyboard);
            try
            {
                storyboard.Begin();
            }
            catch (Exception ex)
            {
                _running.Remove(storyboard);
                Logger.WarnOnce("fluent-motion", "动效播放失败", ex);
            }
        }

        // =====================================================================================
        // Small helpers
        // =====================================================================================

        /// <summary>Finds a template child by its <c>x:Name</c>.</summary>
        internal static T FindChild<T>(DependencyObject root, string name) where T : FrameworkElement
        {
            if (root == null) return null;
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is T typed && (name == null || typed.Name == name)) return typed;
                T deeper = FindChild<T>(child, name);
                if (deeper != null) return deeper;
            }

            return null;
        }
    }
}
