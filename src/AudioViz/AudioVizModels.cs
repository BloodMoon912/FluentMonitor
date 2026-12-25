using System;
using System.Collections.Generic;
using System.Globalization;

namespace FluentMonitor
{
    /// <summary>桌面音樂條視覺風格（保留原版 6 種＋新增 7 種進階風格，共 13 種）。</summary>
    public enum AudioVizShape
    {
        Stereo,
        Mountain,
        Mirror,
        Wave,
        Breathe,
        Dots,
        PeakCaps,
        SegmentedLed,
        SmoothArea,
        Reflection,
        Radial,
        Capsule,
        Oscilloscope,
    }

    /// <summary>桌面音樂條色彩模式（保留原版 7 種＋新增垂直高度漸層與彩虹光譜，共 9 種）。</summary>
    public enum AudioVizColorMode
    {
        Solid,
        Gradient,
        ReactiveGradient,
        VerticalGradient,
        Rainbow,
        Accent,
        AlbumArt,
        DynamicAlbum,
        Acrylic,
    }

    /// <summary>頻譜均衡器預設。</summary>
    public enum AudioVizEqPreset
    {
        Default,
        Bass,
        Rock,
        Pop,
        Jazz,
        Electronic,
    }

    /// <summary>音樂條排列方向。</summary>
    public enum AudioVizOrientation
    {
        Horizontal,
        Vertical,
    }

    /// <summary>音樂條生長對齊錨點。</summary>
    public enum AudioVizAnchor
    {
        Bottom,
        Middle,
        Top,
    }

    /// <summary>音訊來源軟體過濾模式。</summary>
    public enum AudioVizFilterMode
    {
        /// <summary>全部系統聲音。</summary>
        All,
        /// <summary>僅指定白名單軟體（Win11 原生 Process Loopback 真・隔離擷取）。</summary>
        Whitelist,
        /// <summary>排除指定黑名單軟體。</summary>
        Blacklist,
        /// <summary>自動跟隨目前媒體播放器（MusicBee / SMTC 活躍來源）。</summary>
        FollowMediaPlayer,
    }

    /// <summary>自動增減益（AGC）動態模式。</summary>
    public enum AudioVizAgcMode
    {
        /// <summary>關閉自動增益（依實際音量＋靈敏度滑桿）。</summary>
        Off,
        /// <summary>柔和自然（平穩追蹤音量、保留較大原始動態）。</summary>
        Gentle,
        /// <summary>靈動活潑（預設：雙層 AGC＋軟壓縮保留 Headroom＋適度節拍瞬態）。</summary>
        Dynamic,
        /// <summary>節拍強化（更快的音量適應與鮮明鼓點瞬態衝擊）。</summary>
        Punchy,
    }

    /// <summary>長時間靜音或目標軟體無聲時的視覺行為。</summary>
    public enum AudioVizSilentBehavior
    {
        /// <summary>平緩淡出至完全隱藏，有聲音時立即淡入喚醒（預設）。</summary>
        FadeOut,
        /// <summary>維持靜止低矮條並降至省電幀率。</summary>
        IdleBars,
    }

    /// <summary>不可變 ARGB 色彩結構。</summary>
    internal readonly struct RgbaColor : IEquatable<RgbaColor>
    {
        public readonly byte A;
        public readonly byte R;
        public readonly byte G;
        public readonly byte B;

        public RgbaColor(byte a, byte r, byte g, byte b)
        {
            A = a;
            R = r;
            G = g;
            B = b;
        }

        public static RgbaColor FromArgb(uint argb) => new RgbaColor(
            (byte)((argb >> 24) & 0xFF),
            (byte)((argb >> 16) & 0xFF),
            (byte)((argb >> 8) & 0xFF),
            (byte)(argb & 0xFF));

        public uint ToArgb() => ((uint)A << 24) | ((uint)R << 16) | ((uint)G << 8) | B;

        public string ToHex() => $"#{A:X2}{R:X2}{G:X2}{B:X2}";

        public static bool TryParseHex(string text, out RgbaColor color)
        {
            color = default;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string s = text.Trim();
            if (s.StartsWith("#", StringComparison.Ordinal)) s = s.Substring(1);
            if (s.Length == 6 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            {
                color = new RgbaColor(255, (byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
                return true;
            }
            if (s.Length == 8 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint argb))
            {
                color = FromArgb(argb);
                return true;
            }
            return false;
        }

        public static RgbaColor ParseOrDefault(string text, RgbaColor fallback)
            => TryParseHex(text, out var c) ? c : fallback;

        public static RgbaColor Lerp(RgbaColor a, RgbaColor b, float t)
        {
            float k = Math.Clamp(t, 0f, 1f);
            return new RgbaColor(
                (byte)Math.Clamp((int)MathF.Round(a.A + (b.A - a.A) * k), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(a.R + (b.R - a.R) * k), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(a.G + (b.G - a.G) * k), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(a.B + (b.B - a.B) * k), 0, 255));
        }

        public static RgbaColor FromHsv(float hueDeg, float sat, float val, byte alpha = 255)
        {
            float h = ((hueDeg % 360f) + 360f) % 360f;
            float c = val * sat;
            float x = c * (1f - MathF.Abs((h / 60f) % 2f - 1f));
            float m = val - c;
            float r1, g1, b1;
            if (h < 60f) { r1 = c; g1 = x; b1 = 0f; }
            else if (h < 120f) { r1 = x; g1 = c; b1 = 0f; }
            else if (h < 180f) { r1 = 0f; g1 = c; b1 = x; }
            else if (h < 240f) { r1 = 0f; g1 = x; b1 = c; }
            else if (h < 300f) { r1 = x; g1 = 0f; b1 = c; }
            else { r1 = c; g1 = 0f; b1 = x; }
            return new RgbaColor(
                alpha,
                (byte)Math.Clamp((int)MathF.Round((r1 + m) * 255f), 0, 255),
                (byte)Math.Clamp((int)MathF.Round((g1 + m) * 255f), 0, 255),
                (byte)Math.Clamp((int)MathF.Round((b1 + m) * 255f), 0, 255));
        }

        public bool Equals(RgbaColor other) => A == other.A && R == other.R && G == other.G && B == other.B;
        public override bool Equals(object obj) => obj is RgbaColor other && Equals(other);
        public override int GetHashCode() => (int)ToArgb();
        public static bool operator ==(RgbaColor a, RgbaColor b) => a.Equals(b);
        public static bool operator !=(RgbaColor a, RgbaColor b) => !a.Equals(b);
    }

    /// <summary>支援單一圓角值（如 "6"）或四角獨立值（如 "10 10 0 0"：上左、上右、下右、下左）。</summary>
    internal readonly struct CornerRadii : IEquatable<CornerRadii>
    {
        public readonly float TL;
        public readonly float TR;
        public readonly float BR;
        public readonly float BL;

        public bool IsUniform => MathF.Abs(TL - TR) < 0.01f && MathF.Abs(TR - BR) < 0.01f && MathF.Abs(BR - BL) < 0.01f;

        public CornerRadii(float tl, float tr, float br, float bl)
        {
            TL = MathF.Max(0f, tl);
            TR = MathF.Max(0f, tr);
            BR = MathF.Max(0f, br);
            BL = MathF.Max(0f, bl);
        }

        public static CornerRadii Parse(string text, float fallback)
        {
            if (string.IsNullOrWhiteSpace(text)) return new CornerRadii(fallback, fallback, fallback, fallback);
            string[] parts = text.Trim().Split(new[] { ' ', ',', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1 && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float u))
                return new CornerRadii(u, u, u, u);
            if (parts.Length >= 4
                && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float tl)
                && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float tr)
                && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float br)
                && float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float bl))
            {
                return new CornerRadii(tl, tr, br, bl);
            }
            return new CornerRadii(fallback, fallback, fallback, fallback);
        }

        public bool Equals(CornerRadii other)
            => MathF.Abs(TL - other.TL) < 0.01f && MathF.Abs(TR - other.TR) < 0.01f
            && MathF.Abs(BR - other.BR) < 0.01f && MathF.Abs(BL - other.BL) < 0.01f;

        public override bool Equals(object obj) => obj is CornerRadii o && Equals(o);
        public override int GetHashCode() => HashCode.Combine(TL, TR, BR, BL);
    }

    internal sealed class AudioEndpointInfo
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public bool IsDefault { get; init; }
    }

    internal sealed class AudioAppSessionInfo
    {
        /// <summary>標準化可執行檔名（小寫，含 .exe，例如 "musicbee.exe"）。</summary>
        public string ProcessName { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public string ExePath { get; init; } = "";
        public bool IsActive { get; init; }
        public float PeakLevel { get; init; }
        public int InstanceCount { get; init; }
    }

    /// <summary>
    /// 桌面音樂條執行期完整設定快照（不可變，由 UI 執行緒建立後推送給控制器、音訊引擎與渲染執行緒）。
    /// </summary>
    internal sealed class AudioVizConfig
    {
        public static readonly RgbaColor DefaultBarColor = new RgbaColor(255, 255, 255, 255);
        public static readonly RgbaColor DefaultGrad1Color = new RgbaColor(255, 30, 215, 96);
        public static readonly RgbaColor DefaultGrad2Color = new RgbaColor(255, 0, 180, 255);
        public static readonly RgbaColor DefaultBgColor = new RgbaColor(0x60, 0, 0, 0);
        public static readonly RgbaColor DefaultBorderColor = new RgbaColor(0x40, 255, 255, 255);

        public bool Enabled { get; init; }
        public string MonitorId { get; init; } = "";
        public int HorizontalPosition { get; init; } = 50;
        public int VerticalPosition { get; init; } = 88;

        public string AudioDeviceId { get; init; } = "";
        public AudioVizFilterMode FilterMode { get; init; } = AudioVizFilterMode.All;
        public IReadOnlyList<string> FilterApps { get; init; } = Array.Empty<string>();

        public AudioVizAgcMode AgcMode { get; init; } = AudioVizAgcMode.Dynamic;
        public int AgcTargetLevel { get; init; } = 78;
        public int Sensitivity { get; init; } = 100;
        public AudioVizEqPreset EqPreset { get; init; } = AudioVizEqPreset.Default;

        public AudioVizShape Shape { get; init; } = AudioVizShape.Stereo;
        public AudioVizOrientation Orientation { get; init; } = AudioVizOrientation.Horizontal;
        public AudioVizAnchor VerticalAnchor { get; init; } = AudioVizAnchor.Bottom;
        public int BarCount { get; init; } = 32;
        public int BarWidth { get; init; } = 8;
        public int BarGap { get; init; } = 4;
        public int BarMaxSize { get; init; } = 140;
        public int BarIdleSize { get; init; } = 4;
        public string BarCornerRadiusText { get; init; } = "4";
        public CornerRadii BarCornerRadius { get; init; } = new CornerRadii(4f, 4f, 4f, 4f);

        public AudioVizColorMode ColorMode { get; init; } = AudioVizColorMode.Solid;
        public RgbaColor Color { get; init; } = DefaultBarColor;
        public RgbaColor GradientColor1 { get; init; } = DefaultGrad1Color;
        public RgbaColor GradientColor2 { get; init; } = DefaultGrad2Color;
        public bool GlowEnabled { get; init; }
        public int GlowIntensity { get; init; } = 8;

        public bool BackgroundEnabled { get; init; }
        public RgbaColor BackgroundColor { get; init; } = DefaultBgColor;
        public int BackgroundPadding { get; init; } = 20;
        public string BackgroundCornerRadiusText { get; init; } = "15";
        public CornerRadii BackgroundCornerRadius { get; init; } = new CornerRadii(15f, 15f, 15f, 15f);
        public int BackgroundBlur { get; init; }
        public int BackgroundBorderSize { get; init; }
        public RgbaColor BackgroundBorderColor { get; init; } = DefaultBorderColor;

        public int TargetFps { get; init; } = 60;
        public bool PauseOnFullscreen { get; init; } = true;
        public bool PauseWhenOccluded { get; init; } = true;
        public AudioVizSilentBehavior SilentBehavior { get; init; } = AudioVizSilentBehavior.FadeOut;
        public int PauseWhenSilentSeconds { get; init; } = 5;

        public bool NeedsMediaController => Enabled && (
            ColorMode == AudioVizColorMode.AlbumArt
            || ColorMode == AudioVizColorMode.DynamicAlbum
            || FilterMode == AudioVizFilterMode.FollowMediaPlayer);

        public HashSet<string> BuildFilterAppSet()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (FilterApps == null) return set;
            foreach (string raw in FilterApps)
            {
                string norm = NormalizeProcessName(raw);
                if (norm.Length > 0) set.Add(norm);
            }
            return set;
        }

        public static string NormalizeProcessName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim();
            int slash = Math.Max(s.LastIndexOf('\\'), s.LastIndexOf('/'));
            if (slash >= 0 && slash + 1 < s.Length) s = s.Substring(slash + 1);
            s = s.Trim();
            if (s.Length == 0) return "";
            if (!s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                s += ".exe";
            return s.ToLowerInvariant();
        }

        public static AudioVizConfig FromSettings(AudioVisualizerSettings s)
        {
            s ??= new AudioVisualizerSettings();
            var apps = new List<string>();
            if (s.FilterApps != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string a in s.FilterApps)
                {
                    string n = NormalizeProcessName(a);
                    if (n.Length > 0 && seen.Add(n)) apps.Add(n);
                }
            }

            string barRad = string.IsNullOrWhiteSpace(s.BarCornerRadius) ? "4" : s.BarCornerRadius.Trim();
            string bgRad = string.IsNullOrWhiteSpace(s.BackgroundCornerRadius) ? "15" : s.BackgroundCornerRadius.Trim();

            return new AudioVizConfig
            {
                Enabled = s.Enabled == true,
                MonitorId = s.MonitorId ?? "",
                HorizontalPosition = Math.Clamp(s.HorizontalPosition ?? 50, 0, 100),
                VerticalPosition = Math.Clamp(s.VerticalPosition ?? 88, 0, 100),

                AudioDeviceId = s.AudioDeviceId ?? "",
                FilterMode = s.FilterMode ?? AudioVizFilterMode.All,
                FilterApps = apps,

                AgcMode = s.AgcMode ?? AudioVizAgcMode.Dynamic,
                AgcTargetLevel = Math.Clamp(s.AgcTargetLevel ?? 78, 50, 95),
                Sensitivity = Math.Clamp(s.Sensitivity ?? 100, 10, 300),
                EqPreset = s.EqPreset ?? AudioVizEqPreset.Default,

                Shape = s.Shape ?? AudioVizShape.Stereo,
                Orientation = s.Orientation ?? AudioVizOrientation.Horizontal,
                VerticalAnchor = s.VerticalAnchor ?? AudioVizAnchor.Bottom,
                BarCount = Math.Clamp(s.BarCount ?? 32, 4, 256),
                BarWidth = Math.Clamp(s.BarWidth ?? 8, 1, 40),
                BarGap = Math.Clamp(s.BarGap ?? 4, 0, 30),
                BarMaxSize = Math.Clamp(s.BarMaxSize ?? 140, 20, 600),
                BarIdleSize = Math.Clamp(s.BarIdleSize ?? 4, 0, 40),
                BarCornerRadiusText = barRad,
                BarCornerRadius = CornerRadii.Parse(barRad, 4f),

                ColorMode = s.ColorMode ?? AudioVizColorMode.Solid,
                Color = RgbaColor.ParseOrDefault(s.Color, DefaultBarColor),
                GradientColor1 = RgbaColor.ParseOrDefault(s.GradientColor1, DefaultGrad1Color),
                GradientColor2 = RgbaColor.ParseOrDefault(s.GradientColor2, DefaultGrad2Color),
                GlowEnabled = s.GlowEnabled == true,
                GlowIntensity = Math.Clamp(s.GlowIntensity ?? 8, 1, 24),

                BackgroundEnabled = s.BackgroundEnabled == true,
                BackgroundColor = RgbaColor.ParseOrDefault(s.BackgroundColor, DefaultBgColor),
                BackgroundPadding = Math.Clamp(s.BackgroundPadding ?? 20, 0, 80),
                BackgroundCornerRadiusText = bgRad,
                BackgroundCornerRadius = CornerRadii.Parse(bgRad, 15f),
                BackgroundBlur = Math.Clamp(s.BackgroundBlur ?? 0, 0, 30),
                BackgroundBorderSize = Math.Clamp(s.BackgroundBorderSize ?? 0, 0, 12),
                BackgroundBorderColor = RgbaColor.ParseOrDefault(s.BackgroundBorderColor, DefaultBorderColor),

                TargetFps = Math.Clamp(s.TargetFps ?? 60, 15, 144),
                PauseOnFullscreen = s.PauseOnFullscreen != false,
                PauseWhenOccluded = s.PauseWhenOccluded != false,
                SilentBehavior = s.SilentBehavior ?? AudioVizSilentBehavior.FadeOut,
                PauseWhenSilentSeconds = Math.Clamp(s.PauseWhenSilentSeconds ?? 5, 0, 60),
            };
        }

        public AudioVisualizerSettings ToSettings()
        {
            var list = FilterApps != null && FilterApps.Count > 0 ? new List<string>(FilterApps) : null;
            return new AudioVisualizerSettings
            {
                Enabled = Enabled ? true : (bool?)null,
                MonitorId = string.IsNullOrEmpty(MonitorId) ? null : MonitorId,
                HorizontalPosition = HorizontalPosition == 50 ? (int?)null : HorizontalPosition,
                VerticalPosition = VerticalPosition == 88 ? (int?)null : VerticalPosition,

                AudioDeviceId = string.IsNullOrEmpty(AudioDeviceId) ? null : AudioDeviceId,
                FilterMode = FilterMode == AudioVizFilterMode.All ? (AudioVizFilterMode?)null : FilterMode,
                FilterApps = list,

                AgcMode = AgcMode == AudioVizAgcMode.Dynamic ? (AudioVizAgcMode?)null : AgcMode,
                AgcTargetLevel = AgcTargetLevel == 78 ? (int?)null : AgcTargetLevel,
                Sensitivity = Sensitivity == 100 ? (int?)null : Sensitivity,
                EqPreset = EqPreset == AudioVizEqPreset.Default ? (AudioVizEqPreset?)null : EqPreset,

                Shape = Shape == AudioVizShape.Stereo ? (AudioVizShape?)null : Shape,
                Orientation = Orientation == AudioVizOrientation.Horizontal ? (AudioVizOrientation?)null : Orientation,
                VerticalAnchor = VerticalAnchor == AudioVizAnchor.Bottom ? (AudioVizAnchor?)null : VerticalAnchor,
                BarCount = BarCount == 32 ? (int?)null : BarCount,
                BarWidth = BarWidth == 8 ? (int?)null : BarWidth,
                BarGap = BarGap == 4 ? (int?)null : BarGap,
                BarMaxSize = BarMaxSize == 140 ? (int?)null : BarMaxSize,
                BarIdleSize = BarIdleSize == 4 ? (int?)null : BarIdleSize,
                BarCornerRadius = BarCornerRadiusText == "4" ? null : BarCornerRadiusText,

                ColorMode = ColorMode == AudioVizColorMode.Solid ? (AudioVizColorMode?)null : ColorMode,
                Color = Color == DefaultBarColor ? null : Color.ToHex(),
                GradientColor1 = GradientColor1 == DefaultGrad1Color ? null : GradientColor1.ToHex(),
                GradientColor2 = GradientColor2 == DefaultGrad2Color ? null : GradientColor2.ToHex(),
                GlowEnabled = GlowEnabled ? true : (bool?)null,
                GlowIntensity = GlowIntensity == 8 ? (int?)null : GlowIntensity,

                BackgroundEnabled = BackgroundEnabled ? true : (bool?)null,
                BackgroundColor = BackgroundColor == DefaultBgColor ? null : BackgroundColor.ToHex(),
                BackgroundPadding = BackgroundPadding == 20 ? (int?)null : BackgroundPadding,
                BackgroundCornerRadius = BackgroundCornerRadiusText == "15" ? null : BackgroundCornerRadiusText,
                BackgroundBlur = BackgroundBlur == 0 ? (int?)null : BackgroundBlur,
                BackgroundBorderSize = BackgroundBorderSize == 0 ? (int?)null : BackgroundBorderSize,
                BackgroundBorderColor = BackgroundBorderColor == DefaultBorderColor ? null : BackgroundBorderColor.ToHex(),

                TargetFps = TargetFps == 60 ? (int?)null : TargetFps,
                PauseOnFullscreen = PauseOnFullscreen ? (bool?)null : false,
                PauseWhenOccluded = PauseWhenOccluded ? (bool?)null : false,
                SilentBehavior = SilentBehavior == AudioVizSilentBehavior.FadeOut ? (AudioVizSilentBehavior?)null : SilentBehavior,
                PauseWhenSilentSeconds = PauseWhenSilentSeconds == 5 ? (int?)null : PauseWhenSilentSeconds,
            };
        }

        public AudioVizConfig With(Action<AudioVisualizerSettings> mutate)
        {
            var s = ToSettings();
            mutate?.Invoke(s);
            return FromSettings(s);
        }

        public bool SameCaptureTarget(AudioVizConfig other)
        {
            if (other == null) return false;
            if (!string.Equals(AudioDeviceId, other.AudioDeviceId, StringComparison.OrdinalIgnoreCase)) return false;
            if (FilterMode != other.FilterMode) return false;
            if (FilterApps.Count != other.FilterApps.Count) return false;
            for (int i = 0; i < FilterApps.Count; i++)
            {
                if (!string.Equals(FilterApps[i], other.FilterApps[i], StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        public bool SameGeometry(AudioVizConfig other)
        {
            if (other == null) return false;
            return string.Equals(MonitorId, other.MonitorId, StringComparison.OrdinalIgnoreCase)
                && HorizontalPosition == other.HorizontalPosition
                && VerticalPosition == other.VerticalPosition
                && Orientation == other.Orientation
                && Shape == other.Shape
                && BarCount == other.BarCount
                && BarWidth == other.BarWidth
                && BarGap == other.BarGap
                && BarMaxSize == other.BarMaxSize
                && BackgroundEnabled == other.BackgroundEnabled
                && BackgroundPadding == other.BackgroundPadding
                && GlowEnabled == other.GlowEnabled
                && GlowIntensity == other.GlowIntensity;
        }
    }
}
