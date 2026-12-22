using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace FluentMonitor
{
    /// <summary>
    /// 工作列時鐘純本機日期／時間／多時區格式化器（零網路請求）：
    /// 使用 Win32 <c>GetTimeFormatEx</c> / <c>GetDateFormatEx</c> 完整相容
    /// <c>taskbar-clock-customization</c> 之格式語法、分號多格式、各格式獨立地區、
    /// 多時區、星期／週數（含 ISO 週數）／年內第幾天／ISO 8601 時區偏移與換行佔位符。
    /// </summary>
    internal static class TaskbarClockFormatter
    {
        private const uint TIME_NOSECONDS = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEMTIME
        {
            public ushort wYear;
            public ushort wMonth;
            public ushort wDayOfWeek;
            public ushort wDay;
            public ushort wHour;
            public ushort wMinute;
            public ushort wSecond;
            public ushort wMilliseconds;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetTimeFormatEx(
            string lpLocaleName,
            uint dwFlags,
            ref SYSTEMTIME lpTime,
            string lpFormat,
            StringBuilder lpTimeStr,
            int cchTime);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetDateFormatEx(
            string lpLocaleName,
            uint dwFlags,
            ref SYSTEMTIME lpDate,
            string lpFormat,
            StringBuilder lpDateStr,
            int cchDate,
            string lpCalendar);

        public static (string TopText, string BottomText, string TooltipText) FormatAll(TaskbarClockConfig cfg, DateTimeOffset nowLocal)
        {
            cfg ??= new TaskbarClockConfig();
            string top = string.Equals(cfg.TopLine?.Trim(), "-", StringComparison.Ordinal)
                ? ""
                : FormatLine(cfg.TopLine ?? "", cfg, nowLocal);
            string bottom = string.Equals(cfg.BottomLine?.Trim(), "-", StringComparison.Ordinal)
                ? ""
                : FormatLine(cfg.BottomLine ?? "", cfg, nowLocal);
            string tooltip = string.IsNullOrEmpty(cfg.TooltipLine)
                ? ""
                : FormatLine(cfg.TooltipLine, cfg, nowLocal);
            return (top, bottom, tooltip);
        }

        public static bool NeedsSecondPrecision(TaskbarClockConfig cfg)
        {
            if (cfg == null) return false;
            if (cfg.ShowSeconds) return true;
            return FormatContainsUnquotedChar(cfg.TimeFormat, 's');
        }

        public static string FormatLine(string template, TaskbarClockConfig cfg, DateTimeOffset nowLocal)
        {
            if (string.IsNullOrEmpty(template)) return "";

            string[] timeFormats = SplitSemicolon(cfg.TimeFormat);
            string[] dateFormats = SplitSemicolon(cfg.DateFormat);
            string[] dateLocales = SplitSemicolon(cfg.DateLocale);

            var sb = new StringBuilder(template.Length + 32);
            int i = 0;
            while (i < template.Length)
            {
                if (template[i] == '%')
                {
                    int close = template.IndexOf('%', i + 1);
                    if (close > i + 1)
                    {
                        string token = template.Substring(i + 1, close - i - 1);
                        if (TryResolveToken(token, cfg, nowLocal, timeFormats, dateFormats, dateLocales, out string value))
                        {
                            sb.Append(value);
                            i = close + 1;
                            continue;
                        }
                    }
                }
                sb.Append(template[i]);
                i++;
            }
            return sb.ToString();
        }

        private static bool TryResolveToken(
            string token,
            TaskbarClockConfig cfg,
            DateTimeOffset nowLocal,
            string[] timeFormats,
            string[] dateFormats,
            string[] dateLocales,
            out string value)
        {
            value = "";

            switch (token)
            {
                case "time":
                    value = FormatWin32Time(nowLocal.DateTime, timeFormats.Length > 0 ? timeFormats[0] : "", cfg.ShowSeconds);
                    return true;

                case "date":
                    value = FormatWin32Date(nowLocal.DateTime, dateFormats.Length > 0 ? dateFormats[0] : "", dateLocales.Length > 0 ? dateLocales[0] : "");
                    return true;

                case "weekday":
                    value = FormatWeekday(nowLocal.DateTime, cfg, dateLocales.Length > 0 ? dateLocales[0] : "");
                    return true;

                case "weekday_num":
                    value = ComputeWeekdayNumber(nowLocal.DateTime).ToString(CultureInfo.InvariantCulture);
                    return true;

                case "weeknum":
                    value = ComputeSystemWeekNumber(nowLocal.DateTime).ToString(CultureInfo.InvariantCulture);
                    return true;

                case "weeknum_iso":
                    value = ISOWeek.GetWeekOfYear(nowLocal.DateTime).ToString(CultureInfo.InvariantCulture);
                    return true;

                case "dayofyear":
                    value = nowLocal.DateTime.DayOfYear.ToString(CultureInfo.InvariantCulture);
                    return true;

                case "timezone":
                    value = FormatIsoTimezone(nowLocal.Offset);
                    return true;

                case "newline":
                case "n":
                    value = "\n";
                    return true;
            }

            // %time_tz<n>%, %date_tz<n>%, %weekday_tz<n>%
            if (TryParseIndexed(token, "time_tz", out int tzIdx))
            {
                value = TryConvertToTimeZone(nowLocal, cfg.TimeZones, tzIdx - 1, out DateTime dtTz)
                    ? FormatWin32Time(dtTz, timeFormats.Length > 0 ? timeFormats[0] : "", cfg.ShowSeconds)
                    : "-";
                return true;
            }
            if (TryParseIndexed(token, "date_tz", out tzIdx))
            {
                value = TryConvertToTimeZone(nowLocal, cfg.TimeZones, tzIdx - 1, out DateTime dtTz)
                    ? FormatWin32Date(dtTz, dateFormats.Length > 0 ? dateFormats[0] : "", dateLocales.Length > 0 ? dateLocales[0] : "")
                    : "-";
                return true;
            }
            if (TryParseIndexed(token, "weekday_tz", out tzIdx))
            {
                value = TryConvertToTimeZone(nowLocal, cfg.TimeZones, tzIdx - 1, out DateTime dtTz)
                    ? FormatWeekday(dtTz, cfg, dateLocales.Length > 0 ? dateLocales[0] : "")
                    : "-";
                return true;
            }

            // %time<n>% (n >= 2)
            if (TryParseIndexed(token, "time", out int fmtIdx))
            {
                int arrIdx = fmtIdx - 1;
                value = (fmtIdx >= 2 && arrIdx < timeFormats.Length)
                    ? FormatWin32Time(nowLocal.DateTime, timeFormats[arrIdx], cfg.ShowSeconds)
                    : "-";
                return true;
            }

            // %date<n>% (n >= 2)
            if (TryParseIndexed(token, "date", out fmtIdx))
            {
                int arrIdx = fmtIdx - 1;
                if (fmtIdx >= 2 && arrIdx < dateFormats.Length)
                {
                    string loc = arrIdx < dateLocales.Length ? dateLocales[arrIdx] : "";
                    value = FormatWin32Date(nowLocal.DateTime, dateFormats[arrIdx], loc);
                }
                else
                {
                    value = "-";
                }
                return true;
            }

            return false;
        }

        private static bool TryParseIndexed(string token, string prefix, out int number)
        {
            number = 0;
            if (!token.StartsWith(prefix, StringComparison.Ordinal) || token.Length <= prefix.Length)
                return false;
            string numPart = token.Substring(prefix.Length);
            for (int i = 0; i < numPart.Length; i++)
                if (!char.IsDigit(numPart[i])) return false;
            return int.TryParse(numPart, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number >= 1;
        }

        private static bool TryConvertToTimeZone(DateTimeOffset nowLocal, IReadOnlyList<string> timeZones, int index, out DateTime result)
        {
            result = nowLocal.DateTime;
            if (timeZones == null || index < 0 || index >= timeZones.Count) return false;
            string tzId = timeZones[index];
            if (string.IsNullOrWhiteSpace(tzId)) return false;
            try
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById(tzId);
                result = TimeZoneInfo.ConvertTime(nowLocal, tz).DateTime;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string FormatWin32Time(DateTime dt, string format, bool showSeconds)
        {
            var st = ToSystemTime(dt);
            string fmt = string.IsNullOrWhiteSpace(format) ? null : format;
            uint flags = (fmt == null && !showSeconds) ? TIME_NOSECONDS : 0u;

            var sb = new StringBuilder(128);
            int len = GetTimeFormatEx(null, flags, ref st, fmt, sb, sb.Capacity);
            if (len > 0) return sb.ToString();

            return showSeconds ? dt.ToString("T", CultureInfo.CurrentCulture) : dt.ToString("t", CultureInfo.CurrentCulture);
        }

        private static string FormatWin32Date(DateTime dt, string format, string locale)
        {
            var st = ToSystemTime(dt);
            string fmt = string.IsNullOrWhiteSpace(format) ? null : format;
            string loc = string.IsNullOrWhiteSpace(locale) ? null : locale.Trim();

            var sb = new StringBuilder(160);
            int len = GetDateFormatEx(loc, 0, ref st, fmt, sb, sb.Capacity, null);
            if (len > 0) return sb.ToString();

            if (loc != null)
            {
                sb.Clear();
                len = GetDateFormatEx(null, 0, ref st, fmt, sb, sb.Capacity, null);
                if (len > 0) return sb.ToString();
            }

            return dt.ToString("d", CultureInfo.CurrentCulture);
        }

        private static string FormatWeekday(DateTime dt, TaskbarClockConfig cfg, string locale)
        {
            if (cfg.WeekdayFormat == ClockWeekdayFormat.Custom)
            {
                string raw = cfg.WeekdayFormatCustom ?? TaskbarClockConfig.DefaultCustomWeekdays;
                string[] names = raw.Split(',');
                int idx = (int)dt.DayOfWeek; // Sunday = 0 .. Saturday = 6
                if (idx >= 0 && idx < names.Length)
                {
                    string custom = names[idx].Trim();
                    if (custom.Length > 0) return custom;
                }
            }

            string pic = cfg.WeekdayFormat == ClockWeekdayFormat.Abbreviated ? "ddd" : "dddd";
            return FormatWin32Date(dt, pic, locale);
        }

        private static int ComputeWeekdayNumber(DateTime dt)
        {
            int first = (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
            int day = (int)dt.DayOfWeek;
            return ((day - first + 7) % 7) + 1;
        }

        private static int ComputeSystemWeekNumber(DateTime dt)
        {
            var firstDay = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
            return CultureInfo.CurrentCulture.Calendar.GetWeekOfYear(dt, CalendarWeekRule.FirstDay, firstDay);
        }

        private static string FormatIsoTimezone(TimeSpan offset)
        {
            if (offset == TimeSpan.Zero) return "Z";
            char sign = offset < TimeSpan.Zero ? '-' : '+';
            TimeSpan abs = offset.Duration();
            return $"{sign}{abs.Hours:D2}:{abs.Minutes:D2}";
        }

        private static SYSTEMTIME ToSystemTime(DateTime dt) => new SYSTEMTIME
        {
            wYear = (ushort)dt.Year,
            wMonth = (ushort)dt.Month,
            wDayOfWeek = (ushort)dt.DayOfWeek,
            wDay = (ushort)dt.Day,
            wHour = (ushort)dt.Hour,
            wMinute = (ushort)dt.Minute,
            wSecond = (ushort)dt.Second,
            wMilliseconds = (ushort)dt.Millisecond,
        };

        private static string[] SplitSemicolon(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return Array.Empty<string>();
            var list = new List<string>();
            var cur = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c == '\'') inQuotes = !inQuotes;
                if (c == ';' && !inQuotes)
                {
                    list.Add(cur.ToString());
                    cur.Clear();
                }
                else
                {
                    cur.Append(c);
                }
            }
            list.Add(cur.ToString());
            return list.ToArray();
        }

        private static bool FormatContainsUnquotedChar(string fmt, char target)
        {
            if (string.IsNullOrEmpty(fmt)) return false;
            bool inQuotes = false;
            for (int i = 0; i < fmt.Length; i++)
            {
                char c = fmt[i];
                if (c == '\'') { inQuotes = !inQuotes; continue; }
                if (!inQuotes && c == target) return true;
            }
            return false;
        }
    }
}
