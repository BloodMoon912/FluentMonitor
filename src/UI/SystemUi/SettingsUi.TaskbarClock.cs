using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Color = Windows.UI.Color;
using WUX = Microsoft.UI.Xaml;
using WUXC = Microsoft.UI.Xaml.Controls;
using WUXM = Microsoft.UI.Xaml.Media;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// 「工作列時鐘」獨立設定分頁：
    /// 純本機日期／時間／星期／週數／多時區格式化與 Win11 原生工作列時鐘字體排版樣式，
    /// 關閉時零計時器與零 TAP 負擔。
    /// </summary>
    internal static partial class SettingsUi
    {
        private static readonly string[] ClockAlignmentValues = { "", "Left", "Center", "Right", "Justify" };
        private static readonly string[] ClockAlignmentKeys =
        {
            "settings.clock.style.default",
            "settings.clock.style.align.left",
            "settings.clock.style.align.center",
            "settings.clock.style.align.right",
            "settings.clock.style.align.justify",
        };

        private static readonly string[] ClockFontWeightValues =
        {
            "", "Thin", "ExtraLight", "Light", "SemiLight", "Normal",
            "Medium", "SemiBold", "Bold", "ExtraBold", "Black", "ExtraBlack",
        };

        private static readonly string[] ClockFontStyleValues = { "", "Normal", "Oblique", "Italic" };
        private static readonly string[] ClockFontStyleKeys =
        {
            "settings.clock.style.default",
            "settings.clock.style.font-style.normal",
            "settings.clock.style.font-style.oblique",
            "settings.clock.style.font-style.italic",
        };

        private static readonly string[] ClockFontStretchValues =
        {
            "", "UltraCondensed", "ExtraCondensed", "Condensed", "SemiCondensed",
            "Normal", "SemiExpanded", "Expanded", "ExtraExpanded", "UltraExpanded",
        };

        private static UIElement BuildTaskbarClockPage(SettingsModel m)
        {
            var panel = PagePanel("settings.nav.clock");
            TaskbarClockConfig cfg = m.TaskbarClock ?? new TaskbarClockConfig();

            WUXC.StackPanel bodyHost = null;
            WUXC.TextBlock previewTopText = null;
            WUXC.TextBlock previewBottomText = null;
            WUXC.TextBlock previewTooltipText = null;

            void RefreshPreview(TaskbarClockConfig c)
            {
                if (previewTopText == null || previewBottomText == null || previewTooltipText == null) return;
                var (top, bottom, tooltip) = TaskbarClockFormatter.FormatAll(c, DateTimeOffset.Now);

                bool topSys = string.Equals(c.TopLine?.Trim(), "-", StringComparison.Ordinal);
                bool botSys = string.Equals(c.BottomLine?.Trim(), "-", StringComparison.Ordinal);

                previewTopText.Visibility = c.TopStyle.Hidden ? WUX.Visibility.Collapsed : WUX.Visibility.Visible;
                previewTopText.Text = topSys ? Loc.T("settings.clock.preview.system-default") : (string.IsNullOrEmpty(top) ? " " : top);
                previewTopText.Opacity = topSys ? 0.65 : 1.0;

                previewBottomText.Visibility = c.BottomStyle.Hidden ? WUX.Visibility.Collapsed : WUX.Visibility.Visible;
                previewBottomText.Text = botSys ? Loc.T("settings.clock.preview.system-default") : (string.IsNullOrEmpty(bottom) ? " " : bottom);
                previewBottomText.Opacity = botSys ? 0.65 : 1.0;

                if (!string.IsNullOrWhiteSpace(c.TooltipLine) && !string.IsNullOrEmpty(tooltip))
                {
                    string modeTag = c.TooltipLineMode == ClockTooltipMode.Replace
                        ? Loc.T("settings.clock.tooltip-mode.replace")
                        : Loc.T("settings.clock.tooltip-mode.append");
                    previewTooltipText.Text = $"{Loc.T("settings.clock.preview.tooltip-prefix")} ({modeTag})：{tooltip}";
                    previewTooltipText.Visibility = WUX.Visibility.Visible;
                }
                else
                {
                    previewTooltipText.Visibility = WUX.Visibility.Collapsed;
                }
            }

            void Commit(Action<TaskbarClockSettings> mutate, bool rebuildPage = false)
            {
                TaskbarClockConfig current = m.TaskbarClock ?? new TaskbarClockConfig();
                TaskbarClockConfig next = current.With(mutate);
                m.TaskbarClock = next;
                m.TaskbarClockChanged?.Invoke(next);
                RefreshPreview(next);
                if (rebuildPage) RenderPage(_page, animate: false);
            }

            void RefreshEnabledVisual()
            {
                bool on = m.TaskbarClock?.Enabled == true;
                if (bodyHost != null)
                {
                    bodyHost.IsHitTestVisible = on;
                    bodyHost.Opacity = on ? 1.0 : FluentStyle.BodyOffOpacity;
                }
            }

            // ==================== 1. 總開關與即時預覽 ====================
            panel.Children.Add(Section("settings.clock.section.general"));

            var generalRows = new List<UIElement>
            {
                Row("settings.clock.enabled.title", "settings.clock.enabled.desc",
                    Switch(cfg.Enabled, on =>
                    {
                        Commit(s => s.Enabled = on ? true : (bool?)null);
                        RefreshEnabledVisual();
                    })),
            };

            if (!TaskbarWindow.IsWin11OrLater)
            {
                var warn = FluentStyle.Secondary(Loc.T("settings.clock.win11-only"));
                warn.Margin = new Thickness(4, 2, 4, 8);
                generalRows.Add(warn);
            }

            panel.Children.Add(Card(Rows(generalRows.ToArray())));

            bodyHost = new WUXC.StackPanel { Spacing = 0 };

            // 即時預覽框
            var previewClockStack = new WUXC.StackPanel
            {
                Spacing = 2,
                HorizontalAlignment = WUX.HorizontalAlignment.Right,
                VerticalAlignment = WUX.VerticalAlignment.Center,
            };
            previewTopText = new WUXC.TextBlock
            {
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextAlignment = WUX.TextAlignment.Right,
                TextWrapping = WUX.TextWrapping.Wrap,
            };
            previewBottomText = new WUXC.TextBlock
            {
                FontSize = 12,
                TextAlignment = WUX.TextAlignment.Right,
                TextWrapping = WUX.TextWrapping.Wrap,
            };
            previewClockStack.Children.Add(previewTopText);
            previewClockStack.Children.Add(previewBottomText);

            var previewPill = new WUXC.Border
            {
                CornerRadius = new CornerRadius(FluentStyle.ControlRadius),
                Background = FluentStyle.InsetBackground(),
                BorderBrush = FluentStyle.CardStroke(),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 8, 14, 8),
                MinWidth = 140,
                HorizontalAlignment = WUX.HorizontalAlignment.Right,
                Child = previewClockStack,
            };

            var previewWrap = new WUXC.StackPanel { Spacing = 6, Margin = new Thickness(4, 4, 4, 6) };
            previewWrap.Children.Add(RowRaw(Loc.T("settings.clock.preview.title"), Loc.T("settings.clock.preview.desc"), previewPill));
            previewTooltipText = FluentStyle.Secondary("");
            previewTooltipText.Margin = new Thickness(4, 0, 4, 2);
            previewTooltipText.TextWrapping = WUX.TextWrapping.Wrap;
            previewWrap.Children.Add(previewTooltipText);
            bodyHost.Children.Add(Card(previewWrap));

            // ==================== 2. 格式與顯示內容 ====================
            bodyHost.Children.Add(Section("settings.clock.section.format"));
            bodyHost.Children.Add(BuildClockFormatCard(m, cfg, Commit, RefreshPreview));

            // 支援語法速查（預設收合）
            string cheatKey = "settings.clock.tokens.title|settings.clock.tokens.desc";
            _expanderOpen.TryAdd(cheatKey, false);
            var tokenText = new WUXC.TextBlock
            {
                Text = Loc.T("settings.clock.tokens.body"),
                FontFamily = new WUXM.FontFamily("Consolas, Segoe UI"),
                FontSize = 12,
                TextWrapping = WUX.TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Margin = new Thickness(4, 6, 4, 10),
                Foreground = FluentStyle.Secondary("").Foreground,
            };
            bodyHost.Children.Add(ExpanderCard(
                "settings.clock.tokens.title",
                "settings.clock.tokens.desc",
                master: null,
                body: BodyRows(tokenText),
                on: false,
                dimWhenOff: false));

            // ==================== 3. 額外時區 ====================
            bodyHost.Children.Add(Section("settings.clock.section.timezones"));
            bodyHost.Children.Add(BuildClockTimeZonesCard(m, cfg, Commit));

            // ==================== 4. 排版尺寸 ====================
            bodyHost.Children.Add(Section("settings.clock.section.layout"));
            bodyHost.Children.Add(Card(Rows(
                Row("settings.clock.max-width.title", "settings.clock.max-width.desc",
                    SliderWithValue(cfg.MaxWidth, 0, 800, 10, " px",
                        v => Commit(s => s.MaxWidth = v == 0 ? (int?)null : v, false))),
                Row("settings.clock.text-spacing.title", "settings.clock.text-spacing.desc",
                    SliderWithValue(cfg.TextSpacing, -24, 32, 1, " px",
                        v => Commit(s => s.TextSpacing = v == 0 ? (int?)null : v, false))))));

            // ==================== 5. 字體與色彩樣式 ====================
            bodyHost.Children.Add(Section("settings.clock.section.style"));
            bodyHost.Children.Add(BuildClockStyleCard(
                "settings.clock.style.top.title",
                "settings.clock.style.top.desc",
                cfg.TopStyle,
                mutateStyle => Commit(s =>
                {
                    var cur = ClockTextStyleConfig.FromSettings(s.TopStyle);
                    s.TopStyle = cur.With(mutateStyle).ToSettings();
                }, false)));

            bodyHost.Children.Add(BuildClockStyleCard(
                "settings.clock.style.bottom.title",
                "settings.clock.style.bottom.desc",
                cfg.BottomStyle,
                mutateStyle => Commit(s =>
                {
                    var cur = ClockTextStyleConfig.FromSettings(s.BottomStyle);
                    s.BottomStyle = cur.With(mutateStyle).ToSettings();
                }, false)));

            // ==================== 6. 重置 ====================
            bodyHost.Children.Add(Section("settings.clock.section.reset"));
            var resetBtn = FluentStyle.TextButton(Loc.T("settings.clock.reset.btn"));
            FluentStyle.StyleButton(resetBtn, ButtonLook.Standard);
            resetBtn.Click += (s, e) =>
            {
                bool wasOn = m.TaskbarClock?.Enabled == true;
                m.TaskbarClock = new TaskbarClockConfig().With(x => x.Enabled = wasOn ? true : (bool?)null);
                m.TaskbarClockReset?.Invoke();
                RenderPage(_page, animate: false);
            };
            bodyHost.Children.Add(Card(Row("settings.clock.reset.title", "settings.clock.reset.desc", resetBtn)));

            panel.Children.Add(bodyHost);
            RefreshPreview(cfg);
            RefreshEnabledVisual();
            return panel;
        }

        private static UIElement BuildClockFormatCard(
            SettingsModel m,
            TaskbarClockConfig cfg,
            Action<Action<TaskbarClockSettings>, bool> commit,
            Action<TaskbarClockConfig> refreshPreview)
        {
            var rows = new List<UIElement>();

            rows.Add(Row("settings.clock.show-seconds.title", "settings.clock.show-seconds.desc",
                Switch(cfg.ShowSeconds, on => commit(s => s.ShowSeconds = on ? true : (bool?)null, false))));

            rows.Add(Row("settings.clock.top-line.title", "settings.clock.top-line.desc",
                MakeClockTextBox(cfg.TopLine, "%time%",
                    onPreview: text => refreshPreview((m.TaskbarClock ?? cfg).With(s => s.TopLine = text)),
                    onCommit: text => commit(s => s.TopLine = string.Equals(text, TaskbarClockConfig.DefaultTopLine, StringComparison.Ordinal) ? null : text, false))));

            rows.Add(Row("settings.clock.bottom-line.title", "settings.clock.bottom-line.desc",
                MakeClockTextBox(cfg.BottomLine, "%date%",
                    onPreview: text => refreshPreview((m.TaskbarClock ?? cfg).With(s => s.BottomLine = text)),
                    onCommit: text => commit(s => s.BottomLine = string.Equals(text, TaskbarClockConfig.DefaultBottomLine, StringComparison.Ordinal) ? null : text, false))));

            rows.Add(Row("settings.clock.time-format.title", "settings.clock.time-format.desc",
                MakeClockTextBox(cfg.TimeFormat, "HH:mm:ss",
                    onPreview: text => refreshPreview((m.TaskbarClock ?? cfg).With(s => s.TimeFormat = string.IsNullOrEmpty(text) ? null : text)),
                    onCommit: text => commit(s => s.TimeFormat = string.IsNullOrEmpty(text) ? null : text, false))));

            rows.Add(Row("settings.clock.date-format.title", "settings.clock.date-format.desc",
                MakeClockTextBox(cfg.DateFormat, "yyyy/MM/dd",
                    onPreview: text => refreshPreview((m.TaskbarClock ?? cfg).With(s => s.DateFormat = string.IsNullOrEmpty(text) ? null : text)),
                    onCommit: text => commit(s => s.DateFormat = string.IsNullOrEmpty(text) ? null : text, false))));

            rows.Add(Row("settings.clock.date-locale.title", "settings.clock.date-locale.desc",
                MakeClockTextBox(cfg.DateLocale, "zh-TW / en-US",
                    onPreview: text => refreshPreview((m.TaskbarClock ?? cfg).With(s => s.DateLocale = string.IsNullOrWhiteSpace(text) ? null : text.Trim())),
                    onCommit: text => commit(s => s.DateLocale = string.IsNullOrWhiteSpace(text) ? null : text.Trim(), false))));

            rows.Add(Row("settings.clock.weekday-format.title", "settings.clock.weekday-format.desc",
                Combo(
                    new[]
                    {
                        "settings.clock.weekday-format.full",
                        "settings.clock.weekday-format.abbr",
                        "settings.clock.weekday-format.custom",
                    },
                    (int)cfg.WeekdayFormat,
                    idx => commit(s => s.WeekdayFormat = idx == 0 ? (ClockWeekdayFormat?)null : (ClockWeekdayFormat)idx, true))));

            if (cfg.WeekdayFormat == ClockWeekdayFormat.Custom)
            {
                rows.Add(Row("settings.clock.weekday-custom.title", "settings.clock.weekday-custom.desc",
                    MakeClockTextBox(cfg.WeekdayFormatCustom, TaskbarClockConfig.DefaultCustomWeekdays,
                        onPreview: text => refreshPreview((m.TaskbarClock ?? cfg).With(s => s.WeekdayFormatCustom = text)),
                        onCommit: text => commit(s => s.WeekdayFormatCustom = string.IsNullOrWhiteSpace(text) || string.Equals(text, TaskbarClockConfig.DefaultCustomWeekdays, StringComparison.Ordinal) ? null : text, false))));
            }

            rows.Add(Row("settings.clock.tooltip-line.title", "settings.clock.tooltip-line.desc",
                MakeClockTextBox(cfg.TooltipLine, "%weekday%, %date% (W%weeknum_iso%)",
                    onPreview: text => refreshPreview((m.TaskbarClock ?? cfg).With(s => s.TooltipLine = string.IsNullOrEmpty(text) ? null : text)),
                    onCommit: text => commit(s => s.TooltipLine = string.IsNullOrEmpty(text) ? null : text, false))));

            rows.Add(Row("settings.clock.tooltip-mode.title", "settings.clock.tooltip-mode.desc",
                Combo(
                    new[] { "settings.clock.tooltip-mode.append", "settings.clock.tooltip-mode.replace" },
                    (int)cfg.TooltipLineMode,
                    idx => commit(s => s.TooltipLineMode = idx == 0 ? (ClockTooltipMode?)null : ClockTooltipMode.Replace, false))));

            return Card(Rows(rows.ToArray()));
        }

        private static UIElement BuildClockTimeZonesCard(
            SettingsModel m,
            TaskbarClockConfig cfg,
            Action<Action<TaskbarClockSettings>, bool> commit)
        {
            var container = new WUXC.StackPanel { Spacing = 8, Margin = new Thickness(4, 6, 4, 8) };

            var desc = FluentStyle.Secondary(Loc.T("settings.clock.timezones.desc"));
            desc.TextWrapping = WUX.TextWrapping.Wrap;
            container.Children.Add(desc);

            // 挑選系統時區列
            var addRow = new WUXC.Grid { ColumnSpacing = 8 };
            addRow.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
            addRow.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = WUX.GridLength.Auto });

            var sysZones = TimeZoneInfo.GetSystemTimeZones();
            var tzCombo = new WUXC.ComboBox
            {
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
                PlaceholderText = Loc.T("settings.clock.timezones.pick-placeholder"),
            };
            FluentStyle.StyleComboBox(tzCombo);
            foreach (var tz in sysZones)
            {
                tzCombo.Items.Add(new WUXC.ComboBoxItem
                {
                    Content = tz.DisplayName,
                    Tag = tz.Id,
                });
            }
            if (tzCombo.Items.Count > 0) tzCombo.SelectedIndex = 0;
            WUXC.Grid.SetColumn(tzCombo, 0);
            addRow.Children.Add(tzCombo);

            var addBtn = FluentStyle.TextButton(Loc.T("settings.clock.timezones.add"));
            FluentStyle.StyleButton(addBtn, ButtonLook.Standard);
            addBtn.Click += (s, e) =>
            {
                if (tzCombo.SelectedItem is not WUXC.ComboBoxItem item || item.Tag is not string tzId || string.IsNullOrWhiteSpace(tzId))
                    return;
                commit(st =>
                {
                    var next = new List<string>(st.TimeZones ?? new List<string>()) { tzId };
                    st.TimeZones = next;
                }, true);
            };
            WUXC.Grid.SetColumn(addBtn, 1);
            addRow.Children.Add(addBtn);
            container.Children.Add(addRow);

            // 已新增時區列表
            var listHost = new WUXC.StackPanel { Spacing = 4 };
            var listFrame = new WUXC.Border
            {
                CornerRadius = new CornerRadius(FluentStyle.ControlRadius),
                Background = FluentStyle.InsetBackground(),
                BorderBrush = FluentStyle.CardStroke(),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 6, 8, 6),
                Child = listHost,
            };

            if (cfg.TimeZones.Count == 0)
            {
                var empty = FluentStyle.Secondary(Loc.T("settings.clock.timezones.empty"));
                empty.Margin = new Thickness(4);
                listHost.Children.Add(empty);
            }
            else
            {
                for (int i = 0; i < cfg.TimeZones.Count; i++)
                {
                    int idx = i;
                    string tzId = cfg.TimeZones[i];
                    string display = tzId;
                    try { display = TimeZoneInfo.FindSystemTimeZoneById(tzId).DisplayName; } catch { }

                    var rowGrid = new WUXC.Grid { ColumnSpacing = 8, Padding = new Thickness(4, 3, 4, 3) };
                    rowGrid.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
                    rowGrid.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = WUX.GridLength.Auto });

                    var textCol = new WUXC.StackPanel { Spacing = 2, VerticalAlignment = WUX.VerticalAlignment.Center };
                    textCol.Children.Add(new WUXC.TextBlock
                    {
                        Text = $"%time_tz{idx + 1}%  ·  %date_tz{idx + 1}%  ·  %weekday_tz{idx + 1}%",
                        FontFamily = new WUXM.FontFamily("Consolas, Segoe UI"),
                        FontSize = 12,
                        FontWeight = FontWeights.SemiBold,
                    });
                    textCol.Children.Add(FluentStyle.Secondary(display));
                    WUXC.Grid.SetColumn(textCol, 0);
                    rowGrid.Children.Add(textCol);

                    var rmBtn = GlyphButton("\uE711", () =>
                    {
                        commit(st =>
                        {
                            var next = new List<string>(st.TimeZones ?? new List<string>());
                            if (idx >= 0 && idx < next.Count) next.RemoveAt(idx);
                            st.TimeZones = next.Count > 0 ? next : null;
                        }, true);
                    });
                    WUX.Automation.AutomationProperties.SetName(rmBtn, Loc.T("settings.clock.timezones.remove"));
                    WUXC.Grid.SetColumn(rmBtn, 1);
                    rowGrid.Children.Add(rmBtn);

                    listHost.Children.Add(rowGrid);
                }
            }

            container.Children.Add(listFrame);
            return Card(container);
        }

        private static UIElement BuildClockStyleCard(
            string titleId,
            string descId,
            ClockTextStyleConfig style,
            Action<Action<ClockTextStyleSettings>> mutateStyle)
        {
            style ??= new ClockTextStyleConfig();
            string key = titleId + "|" + (descId ?? "");
            _expanderOpen.TryAdd(key, false);

            int alignIdx = Array.FindIndex(ClockAlignmentValues, v => string.Equals(v, style.TextAlignment, StringComparison.OrdinalIgnoreCase));
            if (alignIdx < 0) alignIdx = 0;

            int weightIdx = Array.FindIndex(ClockFontWeightValues, v => string.Equals(v, style.FontWeight, StringComparison.OrdinalIgnoreCase));
            if (weightIdx < 0) weightIdx = 0;
            var weightLabels = ClockFontWeightValues
                .Select(v => string.IsNullOrEmpty(v) ? Loc.T("settings.clock.style.default") : v)
                .ToArray();

            int styleIdx = Array.FindIndex(ClockFontStyleValues, v => string.Equals(v, style.FontStyle, StringComparison.OrdinalIgnoreCase));
            if (styleIdx < 0) styleIdx = 0;

            int stretchIdx = Array.FindIndex(ClockFontStretchValues, v => string.Equals(v, style.FontStretch, StringComparison.OrdinalIgnoreCase));
            if (stretchIdx < 0) stretchIdx = 0;
            var stretchLabels = ClockFontStretchValues
                .Select(v => string.IsNullOrEmpty(v) ? Loc.T("settings.clock.style.default") : v)
                .ToArray();

            var body = BodyRows(
                Row("settings.clock.style.hidden.title", null,
                    Switch(style.Hidden, on => mutateStyle(s => s.Hidden = on ? true : (bool?)null))),
                Row("settings.clock.style.color.title", "settings.clock.style.color.desc",
                    MakeOptionalColorPickerControl(style.TextColor, hex => mutateStyle(s => s.TextColor = string.IsNullOrEmpty(hex) ? null : hex))),
                Row("settings.clock.style.align.title", null,
                    Combo(ClockAlignmentKeys, alignIdx, i =>
                    {
                        string v = ClockAlignmentValues[Math.Clamp(i, 0, ClockAlignmentValues.Length - 1)];
                        mutateStyle(s => s.TextAlignment = string.IsNullOrEmpty(v) ? null : v);
                    })),
                Row("settings.clock.style.font-size.title", "settings.clock.style.zero-default",
                    SliderWithValue(style.FontSize, 0, 72, 1, " px", v => mutateStyle(s => s.FontSize = v == 0 ? (int?)null : v))),
                Row("settings.clock.style.font-family.title", null,
                    MakeClockTextBox(style.FontFamily, "Segoe UI Variable", null,
                        text => mutateStyle(s => s.FontFamily = string.IsNullOrWhiteSpace(text) ? null : text.Trim()))),
                Row("settings.clock.style.font-weight.title", null,
                    Combo(weightLabels, weightIdx, i =>
                    {
                        string v = ClockFontWeightValues[Math.Clamp(i, 0, ClockFontWeightValues.Length - 1)];
                        mutateStyle(s => s.FontWeight = string.IsNullOrEmpty(v) ? null : v);
                    })),
                Row("settings.clock.style.font-style.title", null,
                    Combo(ClockFontStyleKeys, styleIdx, i =>
                    {
                        string v = ClockFontStyleValues[Math.Clamp(i, 0, ClockFontStyleValues.Length - 1)];
                        mutateStyle(s => s.FontStyle = string.IsNullOrEmpty(v) ? null : v);
                    })),
                Row("settings.clock.style.font-stretch.title", null,
                    Combo(stretchLabels, stretchIdx, i =>
                    {
                        string v = ClockFontStretchValues[Math.Clamp(i, 0, ClockFontStretchValues.Length - 1)];
                        mutateStyle(s => s.FontStretch = string.IsNullOrEmpty(v) ? null : v);
                    })),
                Row("settings.clock.style.char-spacing.title", null,
                    SliderWithValue(style.CharacterSpacing, -500, 1000, 10, "", v => mutateStyle(s => s.CharacterSpacing = v == 0 ? (int?)null : v))),
                Row("settings.clock.style.line-height.title", "settings.clock.style.zero-default",
                    SliderWithValue(style.LineHeight, 0, 96, 1, " px", v => mutateStyle(s => s.LineHeight = v == 0 ? (int?)null : v))));

            return ExpanderCard(titleId, descId, master: null, body: body, on: false, dimWhenOff: false);
        }

        private static WUXC.TextBox MakeClockTextBox(
            string initial,
            string placeholder,
            Action<string> onPreview,
            Action<string> onCommit)
        {
            var tb = new WUXC.TextBox
            {
                Text = initial ?? "",
                PlaceholderText = placeholder ?? "",
                MinWidth = 180,
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
            };
            FluentStyle.StyleTextBox(tb);
            if (onPreview != null)
            {
                tb.TextChanged += (s, e) => onPreview(tb.Text ?? "");
            }
            tb.LostFocus += (s, e) => onCommit?.Invoke(tb.Text ?? "");
            tb.KeyDown += (s, e) =>
            {
                if (e.Key == Windows.System.VirtualKey.Enter)
                {
                    onCommit?.Invoke(tb.Text ?? "");
                    e.Handled = true;
                }
            };
            return tb;
        }

        private static FrameworkElement MakeOptionalColorPickerControl(string initialHex, Action<string> onChanged)
        {
            bool syncing = false;
            bool hasColor = RgbaColor.TryParseHex(initialHex, out RgbaColor parsed);
            RgbaColor current = hasColor ? parsed : new RgbaColor(255, 255, 255, 255);

            var swatch = new WUXC.Border
            {
                Width = 28,
                Height = 20,
                CornerRadius = new CornerRadius(FluentStyle.ControlRadius),
                Background = hasColor
                    ? new WUXM.SolidColorBrush(Color.FromArgb(current.A, current.R, current.G, current.B))
                    : new WUXM.SolidColorBrush(Colors.Transparent),
                BorderBrush = FluentStyle.CardStroke(),
                BorderThickness = new Thickness(1),
            };

            var picker = new WUXC.ColorPicker
            {
                IsAlphaEnabled = true,
                IsAlphaSliderVisible = true,
                IsHexInputVisible = true,
                ColorSpectrumShape = WUXC.ColorSpectrumShape.Ring,
                Color = Color.FromArgb(current.A, current.R, current.G, current.B),
            };

            var flyout = new WUXC.Flyout { Content = picker };
            var swatchBtn = new WUXC.Button
            {
                Content = swatch,
                Padding = new Thickness(4),
                MinWidth = 0,
                Height = FluentStyle.ControlHeight,
                Flyout = flyout,
            };
            FluentStyle.StyleButton(swatchBtn, ButtonLook.Standard);

            var hexBox = new WUXC.TextBox
            {
                Text = hasColor ? current.ToHex() : (initialHex ?? ""),
                PlaceholderText = Loc.T("settings.clock.style.default"),
                Width = 110,
                VerticalAlignment = WUX.VerticalAlignment.Center,
            };
            FluentStyle.StyleTextBox(hexBox);

            var clearBtn = FluentStyle.TextButton(Loc.T("settings.clock.style.clear"));
            FluentStyle.StyleButton(clearBtn, ButtonLook.Subtle);

            picker.ColorChanged += (s, e) =>
            {
                if (syncing) return;
                syncing = true;
                try
                {
                    Color c = e.NewColor;
                    current = new RgbaColor(c.A, c.R, c.G, c.B);
                    swatch.Background = new WUXM.SolidColorBrush(c);
                    string hex = current.ToHex();
                    hexBox.Text = hex;
                    onChanged?.Invoke(hex);
                }
                finally { syncing = false; }
            };

            void CommitHex()
            {
                if (syncing) return;
                string raw = (hexBox.Text ?? "").Trim();
                if (raw.Length == 0)
                {
                    syncing = true;
                    try
                    {
                        swatch.Background = new WUXM.SolidColorBrush(Colors.Transparent);
                        onChanged?.Invoke("");
                    }
                    finally { syncing = false; }
                    return;
                }

                if (RgbaColor.TryParseHex(raw, out RgbaColor p))
                {
                    syncing = true;
                    try
                    {
                        current = p;
                        Color wc = Color.FromArgb(p.A, p.R, p.G, p.B);
                        swatch.Background = new WUXM.SolidColorBrush(wc);
                        picker.Color = wc;
                        string hex = p.ToHex();
                        hexBox.Text = hex;
                        onChanged?.Invoke(hex);
                    }
                    finally { syncing = false; }
                }
                else
                {
                    // 允許 XAML 命名色彩（如 White / Cyan / Gold），直接送給 XamlBindingHelper 解析
                    onChanged?.Invoke(raw);
                }
            }

            hexBox.LostFocus += (s, e) => CommitHex();
            hexBox.KeyDown += (s, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { CommitHex(); e.Handled = true; } };
            clearBtn.Click += (s, e) =>
            {
                syncing = true;
                try
                {
                    hexBox.Text = "";
                    swatch.Background = new WUXM.SolidColorBrush(Colors.Transparent);
                    onChanged?.Invoke("");
                }
                finally { syncing = false; }
            };

            var panel = new WUXC.StackPanel
            {
                Orientation = WUXC.Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = WUX.VerticalAlignment.Center,
                HorizontalAlignment = WUX.HorizontalAlignment.Right,
            };
            panel.Children.Add(swatchBtn);
            panel.Children.Add(hexBox);
            panel.Children.Add(clearBtn);
            return panel;
        }

        internal static void SyncTaskbarClock(TaskbarClockConfig cfg)
        {
            if (_model == null || cfg == null) return;
            _model.TaskbarClock = cfg;
        }
    }
}
