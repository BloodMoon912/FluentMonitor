using System;
using System.Collections.Generic;
using System.Linq;

namespace FluentMonitor
{
    /// <summary>工作列圖示分隔線的不可變執行期設定。</summary>
    internal sealed class TaskbarSeparatorConfig
    {
        public const int DefaultWidth = 20;
        public const int DefaultBrightness = 168;
        public const int DefaultAlpha = 173;
        public const string IdentityPrefix = "FluentMonitorSeparator";
        public const string IdentityMarker = ".FMSEP8F3.";

        public bool Enabled { get; init; }
        public int Width { get; init; } = DefaultWidth;
        public int IconRotation { get; init; }
        public int IconBrightness { get; init; } = DefaultBrightness;
        public int IconAlpha { get; init; } = DefaultAlpha;
        public string CustomIconPath { get; init; } = "";
        public IReadOnlyList<string> SeparatorIds { get; init; } = Array.Empty<string>();

        public static TaskbarSeparatorConfig FromSettings(TaskbarSeparatorSettings s)
        {
            if (s == null) return new TaskbarSeparatorConfig();
            int rot = (s.IconRotation ?? 0) % 360;
            if (rot < 0) rot += 360;

            var ids = (s.SeparatorIds ?? new List<string>())
                .Where(IsValidStableId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(64)
                .ToArray();

            return new TaskbarSeparatorConfig
            {
                Enabled = s.Enabled == true,
                Width = Math.Clamp(s.Width ?? DefaultWidth, 4, 200),
                IconRotation = rot,
                IconBrightness = Math.Clamp(s.IconBrightness ?? DefaultBrightness, 0, 255),
                IconAlpha = Math.Clamp(s.IconAlpha ?? DefaultAlpha, 0, 255),
                CustomIconPath = NormalizePath(s.CustomIconPath),
                SeparatorIds = ids,
            };
        }

        public TaskbarSeparatorSettings ToSettings()
        {
            var idList = SeparatorIds != null && SeparatorIds.Count > 0 ? SeparatorIds.ToList() : null;
            bool allDefault = !Enabled
                && Width == DefaultWidth
                && IconRotation == 0
                && IconBrightness == DefaultBrightness
                && IconAlpha == DefaultAlpha
                && string.IsNullOrEmpty(CustomIconPath)
                && idList == null;
            if (allDefault) return null;

            return new TaskbarSeparatorSettings
            {
                Enabled = Enabled ? true : (bool?)null,
                Width = Width == DefaultWidth ? (int?)null : Width,
                IconRotation = IconRotation == 0 ? (int?)null : IconRotation,
                IconBrightness = IconBrightness == DefaultBrightness ? (int?)null : IconBrightness,
                IconAlpha = IconAlpha == DefaultAlpha ? (int?)null : IconAlpha,
                CustomIconPath = string.IsNullOrEmpty(CustomIconPath) ? null : CustomIconPath,
                SeparatorIds = idList,
            };
        }

        public TaskbarSeparatorConfig With(Action<TaskbarSeparatorSettings> mutate)
        {
            var s = ToSettings() ?? new TaskbarSeparatorSettings();
            mutate?.Invoke(s);
            return FromSettings(s);
        }

        public bool SameAppearance(TaskbarSeparatorConfig other)
        {
            if (other == null) return false;
            return IconRotation == other.IconRotation
                && IconBrightness == other.IconBrightness
                && IconAlpha == other.IconAlpha
                && string.Equals(CustomIconPath, other.CustomIconPath, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsValidStableId(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 64) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '-' || c == '_';
                if (!ok) return false;
            }
            return true;
        }

        public static string NormalizePath(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim();
            if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
                s = s.Substring(1, s.Length - 2).Trim();
            return s;
        }
    }
}
