using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace FluentMonitor
{
    public enum ClockTooltipMode
    {
        Append = 0,
        Replace = 1,
    }

    public enum ClockWeekdayFormat
    {
        Full = 0,        // dddd
        Abbreviated = 1, // ddd
        Custom = 2,      // comma-separated Sun..Sat
    }

    /// <summary>工作列時鐘單行（上行或下行）的 Win11 XAML 字體與排版樣式。</summary>
    internal sealed class ClockTextStyleConfig
    {
        public bool Hidden { get; init; }
        public string TextColor { get; init; } = "";
        public string TextAlignment { get; init; } = "";
        public int FontSize { get; init; }
        public string FontFamily { get; init; } = "";
        public string FontWeight { get; init; } = "";
        public string FontStyle { get; init; } = "";
        public string FontStretch { get; init; } = "";
        public int CharacterSpacing { get; init; }
        public int LineHeight { get; init; }

        public static ClockTextStyleConfig FromSettings(ClockTextStyleSettings s)
        {
            if (s == null) return new ClockTextStyleConfig();
            return new ClockTextStyleConfig
            {
                Hidden = s.Hidden == true,
                TextColor = (s.TextColor ?? "").Trim(),
                TextAlignment = (s.TextAlignment ?? "").Trim(),
                FontSize = Math.Clamp(s.FontSize ?? 0, 0, 72),
                FontFamily = (s.FontFamily ?? "").Trim(),
                FontWeight = (s.FontWeight ?? "").Trim(),
                FontStyle = (s.FontStyle ?? "").Trim(),
                FontStretch = (s.FontStretch ?? "").Trim(),
                CharacterSpacing = Math.Clamp(s.CharacterSpacing ?? 0, -500, 1000),
                LineHeight = Math.Clamp(s.LineHeight ?? 0, 0, 96),
            };
        }

        public bool IsDefault()
            => !Hidden
            && string.IsNullOrEmpty(TextColor)
            && string.IsNullOrEmpty(TextAlignment)
            && FontSize == 0
            && string.IsNullOrEmpty(FontFamily)
            && string.IsNullOrEmpty(FontWeight)
            && string.IsNullOrEmpty(FontStyle)
            && string.IsNullOrEmpty(FontStretch)
            && CharacterSpacing == 0
            && LineHeight == 0;

        public ClockTextStyleSettings ToSettings()
        {
            if (IsDefault()) return null;
            return new ClockTextStyleSettings
            {
                Hidden = Hidden ? true : (bool?)null,
                TextColor = string.IsNullOrEmpty(TextColor) ? null : TextColor,
                TextAlignment = string.IsNullOrEmpty(TextAlignment) ? null : TextAlignment,
                FontSize = FontSize == 0 ? (int?)null : FontSize,
                FontFamily = string.IsNullOrEmpty(FontFamily) ? null : FontFamily,
                FontWeight = string.IsNullOrEmpty(FontWeight) ? null : FontWeight,
                FontStyle = string.IsNullOrEmpty(FontStyle) ? null : FontStyle,
                FontStretch = string.IsNullOrEmpty(FontStretch) ? null : FontStretch,
                CharacterSpacing = CharacterSpacing == 0 ? (int?)null : CharacterSpacing,
                LineHeight = LineHeight == 0 ? (int?)null : LineHeight,
            };
        }

        public ClockTextStyleConfig With(Action<ClockTextStyleSettings> mutate)
        {
            var s = ToSettings() ?? new ClockTextStyleSettings();
            mutate?.Invoke(s);
            return FromSettings(s);
        }
    }

    /// <summary>工作列時鐘自訂的不可變執行期設定（純本機日期／時間／多時區／排版與字體樣式）。</summary>
    internal sealed class TaskbarClockConfig
    {
        public const string DefaultTopLine = "%time%";
        public const string DefaultBottomLine = "%date%";
        public const string DefaultCustomWeekdays = "Sun, Mon, Tue, Wed, Thu, Fri, Sat";

        public bool Enabled { get; init; }
        public bool ShowSeconds { get; init; }
        public string TimeFormat { get; init; } = "";
        public string DateFormat { get; init; } = "";
        public string DateLocale { get; init; } = "";
        public ClockWeekdayFormat WeekdayFormat { get; init; } = ClockWeekdayFormat.Full;
        public string WeekdayFormatCustom { get; init; } = DefaultCustomWeekdays;
        public string TopLine { get; init; } = DefaultTopLine;
        public string BottomLine { get; init; } = DefaultBottomLine;
        public string TooltipLine { get; init; } = "";
        public ClockTooltipMode TooltipLineMode { get; init; } = ClockTooltipMode.Append;
        public IReadOnlyList<string> TimeZones { get; init; } = Array.Empty<string>();
        public int MaxWidth { get; init; }
        public int TextSpacing { get; init; }
        public ClockTextStyleConfig TopStyle { get; init; } = new ClockTextStyleConfig();
        public ClockTextStyleConfig BottomStyle { get; init; } = new ClockTextStyleConfig();

        public static TaskbarClockConfig FromSettings(TaskbarClockSettings s)
        {
            if (s == null) return new TaskbarClockConfig();
            var tzs = (s.TimeZones ?? new List<string>())
                .Where(z => !string.IsNullOrWhiteSpace(z))
                .Select(z => z.Trim())
                .ToArray();

            return new TaskbarClockConfig
            {
                Enabled = s.Enabled == true,
                ShowSeconds = s.ShowSeconds == true,
                TimeFormat = s.TimeFormat ?? "",
                DateFormat = s.DateFormat ?? "",
                DateLocale = s.DateLocale ?? "",
                WeekdayFormat = s.WeekdayFormat ?? ClockWeekdayFormat.Full,
                WeekdayFormatCustom = string.IsNullOrWhiteSpace(s.WeekdayFormatCustom) ? DefaultCustomWeekdays : s.WeekdayFormatCustom,
                TopLine = s.TopLine ?? DefaultTopLine,
                BottomLine = s.BottomLine ?? DefaultBottomLine,
                TooltipLine = s.TooltipLine ?? "",
                TooltipLineMode = s.TooltipLineMode ?? ClockTooltipMode.Append,
                TimeZones = tzs,
                MaxWidth = Math.Clamp(s.MaxWidth ?? 0, 0, 800),
                TextSpacing = Math.Clamp(s.TextSpacing ?? 0, -24, 32),
                TopStyle = ClockTextStyleConfig.FromSettings(s.TopStyle),
                BottomStyle = ClockTextStyleConfig.FromSettings(s.BottomStyle),
            };
        }

        public TaskbarClockSettings ToSettings()
        {
            var topSt = TopStyle?.ToSettings();
            var botSt = BottomStyle?.ToSettings();
            var tzList = TimeZones != null && TimeZones.Count > 0 ? TimeZones.ToList() : null;

            bool allDefault = !Enabled
                && !ShowSeconds
                && string.IsNullOrEmpty(TimeFormat)
                && string.IsNullOrEmpty(DateFormat)
                && string.IsNullOrEmpty(DateLocale)
                && WeekdayFormat == ClockWeekdayFormat.Full
                && string.Equals(WeekdayFormatCustom, DefaultCustomWeekdays, StringComparison.Ordinal)
                && string.Equals(TopLine, DefaultTopLine, StringComparison.Ordinal)
                && string.Equals(BottomLine, DefaultBottomLine, StringComparison.Ordinal)
                && string.IsNullOrEmpty(TooltipLine)
                && TooltipLineMode == ClockTooltipMode.Append
                && tzList == null
                && MaxWidth == 0
                && TextSpacing == 0
                && topSt == null
                && botSt == null;
            if (allDefault) return null;

            return new TaskbarClockSettings
            {
                Enabled = Enabled ? true : (bool?)null,
                ShowSeconds = ShowSeconds ? true : (bool?)null,
                TimeFormat = string.IsNullOrEmpty(TimeFormat) ? null : TimeFormat,
                DateFormat = string.IsNullOrEmpty(DateFormat) ? null : DateFormat,
                DateLocale = string.IsNullOrEmpty(DateLocale) ? null : DateLocale,
                WeekdayFormat = WeekdayFormat == ClockWeekdayFormat.Full ? (ClockWeekdayFormat?)null : WeekdayFormat,
                WeekdayFormatCustom = string.Equals(WeekdayFormatCustom, DefaultCustomWeekdays, StringComparison.Ordinal) ? null : WeekdayFormatCustom,
                TopLine = string.Equals(TopLine, DefaultTopLine, StringComparison.Ordinal) ? null : TopLine,
                BottomLine = string.Equals(BottomLine, DefaultBottomLine, StringComparison.Ordinal) ? null : BottomLine,
                TooltipLine = string.IsNullOrEmpty(TooltipLine) ? null : TooltipLine,
                TooltipLineMode = TooltipLineMode == ClockTooltipMode.Append ? (ClockTooltipMode?)null : TooltipLineMode,
                TimeZones = tzList,
                MaxWidth = MaxWidth == 0 ? (int?)null : MaxWidth,
                TextSpacing = TextSpacing == 0 ? (int?)null : TextSpacing,
                TopStyle = topSt,
                BottomStyle = botSt,
            };
        }

        public TaskbarClockConfig With(Action<TaskbarClockSettings> mutate)
        {
            var s = ToSettings() ?? new TaskbarClockSettings();
            mutate?.Invoke(s);
            return FromSettings(s);
        }

        /// <summary>將格式化結果與樣式序列化為 TAP v7 29 欄 Tab 分隔 Base64 負載。</summary>
        public string EncodeTapPayloadBase64(string topText, string bottomText, string tooltipText)
        {
            bool useDefaultTop = string.Equals(TopLine?.Trim(), "-", StringComparison.Ordinal);
            bool useDefaultBottom = string.Equals(BottomLine?.Trim(), "-", StringComparison.Ordinal);
            bool hasTooltip = !string.IsNullOrEmpty(TooltipLine) && !string.IsNullOrEmpty(tooltipText);

            var sb = new StringBuilder(512);
            sb.Append(useDefaultTop ? "1" : "0").Append('\t');
            sb.Append(EscapeField(topText)).Append('\t');
            sb.Append(useDefaultBottom ? "1" : "0").Append('\t');
            sb.Append(EscapeField(bottomText)).Append('\t');
            sb.Append(hasTooltip ? "1" : "0").Append('\t');
            sb.Append(TooltipLineMode == ClockTooltipMode.Replace ? "1" : "0").Append('\t');
            sb.Append(EscapeField(tooltipText)).Append('\t');
            sb.Append(MaxWidth).Append('\t');
            sb.Append(TextSpacing);

            AppendStyle(sb, TopStyle ?? new ClockTextStyleConfig());
            AppendStyle(sb, BottomStyle ?? new ClockTextStyleConfig());

            return Convert.ToBase64String(Encoding.UTF8.GetBytes(sb.ToString()));
        }

        private static void AppendStyle(StringBuilder sb, ClockTextStyleConfig st)
        {
            sb.Append('\t').Append(st.Hidden ? "1" : "0");
            sb.Append('\t').Append(EscapeField(st.TextColor));
            sb.Append('\t').Append(EscapeField(st.TextAlignment));
            sb.Append('\t').Append(st.FontSize);
            sb.Append('\t').Append(EscapeField(st.FontFamily));
            sb.Append('\t').Append(EscapeField(st.FontWeight));
            sb.Append('\t').Append(EscapeField(st.FontStyle));
            sb.Append('\t').Append(EscapeField(st.FontStretch));
            sb.Append('\t').Append(st.CharacterSpacing);
            sb.Append('\t').Append(st.LineHeight);
        }

        private static string EscapeField(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (c == '\\') sb.Append("\\\\");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
