using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI;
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
    /// 「桌面音樂條（音訊視覺化）」獨立設定分頁，所有元件皆復用 <see cref="FluentStyle"/> 令牌與 <see cref="SettingsUi"/> 建構輔助。
    /// </summary>
    internal static partial class SettingsUi
    {
        private static readonly int[] AudioVizFpsOptions = { 30, 60, 90, 120, 144 };

        private static UIElement BuildAudioVizPage(SettingsModel m)
        {
            var panel = PagePanel("settings.nav.audioviz");
            AudioVizConfig cfg = m.AudioViz ?? new AudioVizConfig();

            void Commit(Action<AudioVisualizerSettings> mutate, bool rebuildPage = false)
            {
                AudioVizConfig current = m.AudioViz ?? new AudioVizConfig();
                AudioVizConfig next = current.With(mutate);
                m.AudioViz = next;
                m.AudioVizChanged?.Invoke(next);
                if (rebuildPage) RenderPage(_page, animate: false);
            }

            WUXC.StackPanel bodyHost = null;

            void RefreshEnabledVisual()
            {
                bool on = (m.AudioViz?.Enabled ?? false);
                if (bodyHost != null)
                {
                    bodyHost.IsHitTestVisible = on;
                    bodyHost.Opacity = on ? 1.0 : FluentStyle.BodyOffOpacity;
                }
            }

            // ==================== 1. 總開關 ====================
            panel.Children.Add(Section("settings.audioviz.section.general"));
            panel.Children.Add(Card(
                Row("settings.audioviz.enabled.title", "settings.audioviz.enabled.desc",
                    Switch(cfg.Enabled, on =>
                    {
                        Commit(s => s.Enabled = on ? true : (bool?)null);
                        RefreshEnabledVisual();
                    }))));

            bodyHost = new WUXC.StackPanel { Spacing = 0 };

            // ==================== 2. 音訊來源與觸發軟體 ====================
            bodyHost.Children.Add(Section("settings.audioviz.section.audio"));
            bodyHost.Children.Add(BuildAudioSourceCard(m, cfg, Commit));

            // ==================== 3. 自動增減益（AGC）與頻譜動態 ====================
            bodyHost.Children.Add(Section("settings.audioviz.section.agc"));
            bodyHost.Children.Add(BuildAudioAgcCard(cfg, Commit));

            // ==================== 4. 音樂條風格與幾何 ====================
            bodyHost.Children.Add(Section("settings.audioviz.section.style"));
            bodyHost.Children.Add(BuildAudioStyleCard(cfg, Commit));

            // ==================== 5. 色彩與霓虹發光 ====================
            bodyHost.Children.Add(Section("settings.audioviz.section.color"));
            bodyHost.Children.Add(BuildAudioColorCard(cfg, Commit));

            // ==================== 6. 顯示器與桌面位置 ====================
            bodyHost.Children.Add(Section("settings.audioviz.section.position"));
            bodyHost.Children.Add(BuildAudioPositionCard(m, cfg, Commit));

            // ==================== 7. 背景面板（可折疊） ====================
            bodyHost.Children.Add(Section("settings.audioviz.section.background"));
            bodyHost.Children.Add(BuildAudioBackgroundCard(cfg, Commit));

            // ==================== 8. 效能、靜音行為與重置 ====================
            bodyHost.Children.Add(Section("settings.audioviz.section.performance"));
            bodyHost.Children.Add(BuildAudioPerformanceCard(m, cfg, Commit));

            panel.Children.Add(bodyHost);
            RefreshEnabledVisual();
            return panel;
        }

        // -------------------- 音訊來源與觸發軟體卡片 --------------------

        private static UIElement BuildAudioSourceCard(
            SettingsModel m,
            AudioVizConfig cfg,
            Action<Action<AudioVisualizerSettings>, bool> commit)
        {
            var rows = new List<UIElement>();

            // 音訊輸出裝置下拉選單
            var endpoints = m.GetAudioEndpoints?.Invoke() ?? Array.Empty<AudioEndpointInfo>();
            var devLabels = new List<string> { Loc.T("settings.audioviz.device.default") };
            var devIds = new List<string> { "" };
            int selectedDev = 0;
            for (int i = 0; i < endpoints.Count; i++)
            {
                var ep = endpoints[i];
                devLabels.Add(ep.IsDefault ? $"{ep.Name} {Loc.T("settings.audioviz.device.default-tag")}" : ep.Name);
                devIds.Add(ep.Id);
                if (!string.IsNullOrEmpty(cfg.AudioDeviceId)
                    && (string.Equals(ep.Id, cfg.AudioDeviceId, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ep.Name, cfg.AudioDeviceId, StringComparison.OrdinalIgnoreCase)))
                {
                    selectedDev = i + 1;
                }
            }
            if (!string.IsNullOrEmpty(cfg.AudioDeviceId) && selectedDev == 0)
            {
                devLabels.Add($"{cfg.AudioDeviceId} {Loc.T("settings.appearance.displays.disconnected")}");
                devIds.Add(cfg.AudioDeviceId);
                selectedDev = devLabels.Count - 1;
            }

            rows.Add(Row("settings.audioviz.device.title", "settings.audioviz.device.desc",
                Combo(devLabels.ToArray(), selectedDev, idx =>
                {
                    string id = idx > 0 && idx < devIds.Count ? devIds[idx] : null;
                    commit(s => s.AudioDeviceId = id, false);
                })));

            // 觸發來源篩選模式
            rows.Add(Row("settings.audioviz.filter.mode.title", "settings.audioviz.filter.mode.desc",
                Combo(
                    new[]
                    {
                        "settings.audioviz.filter.mode.all",
                        "settings.audioviz.filter.mode.whitelist",
                        "settings.audioviz.filter.mode.blacklist",
                        "settings.audioviz.filter.mode.follow-media",
                    },
                    (int)cfg.FilterMode,
                    idx => commit(s => s.FilterMode = idx == 0 ? (AudioVizFilterMode?)null : (AudioVizFilterMode)idx, true))));

            if (cfg.FilterMode == AudioVizFilterMode.FollowMediaPlayer)
            {
                var info = FluentStyle.Secondary(Loc.T("settings.audioviz.filter.follow-hint"));
                info.Margin = new Thickness(4, 2, 4, 8);
                rows.Add(info);
            }
            else if (cfg.FilterMode == AudioVizFilterMode.Whitelist || cfg.FilterMode == AudioVizFilterMode.Blacklist)
            {
                rows.Add(BuildFilterAppPickerSection(m, cfg, commit));
            }

            return Card(Rows(rows.ToArray()));
        }

        private static UIElement BuildFilterAppPickerSection(
            SettingsModel m,
            AudioVizConfig cfg,
            Action<Action<AudioVisualizerSettings>, bool> commit)
        {
            var container = new WUXC.StackPanel { Spacing = 8, Margin = new Thickness(4, 6, 4, 8) };

            // 標題列＋重新整理按鈕
            var header = new WUXC.Grid();
            header.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
            header.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = WUX.GridLength.Auto });

            string listTitleKey = cfg.FilterMode == AudioVizFilterMode.Whitelist
                ? "settings.audioviz.filter.apps.whitelist-title"
                : "settings.audioviz.filter.apps.blacklist-title";
            var titleBlock = new WUXC.StackPanel { Spacing = 2 };
            titleBlock.Children.Add(new WUXC.TextBlock { Text = Loc.T(listTitleKey), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            titleBlock.Children.Add(FluentStyle.Secondary(Loc.T("settings.audioviz.filter.apps.desc")));
            WUXC.Grid.SetColumn(titleBlock, 0);
            header.Children.Add(titleBlock);

            var refreshBtn = FluentStyle.TextButton(Loc.T("settings.audioviz.filter.apps.refresh"));
            FluentStyle.StyleButton(refreshBtn, ButtonLook.Standard);
            refreshBtn.VerticalAlignment = WUX.VerticalAlignment.Center;
            WUXC.Grid.SetColumn(refreshBtn, 1);
            header.Children.Add(refreshBtn);
            container.Children.Add(header);

            // 動態音訊軟體勾選列表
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
            container.Children.Add(listFrame);

            void ToggleApp(string procName, bool include)
            {
                string norm = AudioVizConfig.NormalizeProcessName(procName);
                if (norm.Length == 0) return;
                commit(s =>
                {
                    var next = new List<string>(s.FilterApps ?? new List<string>());
                    next.RemoveAll(x => string.Equals(x, norm, StringComparison.OrdinalIgnoreCase));
                    if (include) next.Add(norm);
                    s.FilterApps = next.Count > 0 ? next : null;
                }, false);
            }

            void PopulateSessionRows()
            {
                listHost.Children.Clear();
                var selectedSet = (m.AudioViz ?? cfg).BuildFilterAppSet();
                var sessions = m.GetAudioAppSessions?.Invoke() ?? Array.Empty<AudioAppSessionInfo>();
                var rendered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var app in sessions)
                {
                    if (string.IsNullOrEmpty(app.ProcessName) || !rendered.Add(app.ProcessName)) continue;
                    bool isChecked = selectedSet.Contains(app.ProcessName);
                    listHost.Children.Add(MakeFilterAppRow(
                        app.DisplayName,
                        app.ProcessName,
                        app.IsActive,
                        isChecked,
                        on => ToggleApp(app.ProcessName, on)));
                }

                // 保留已儲存但目前無音訊會話的軟體，避免取消勾選困難
                foreach (string saved in selectedSet.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    if (!rendered.Add(saved)) continue;
                    listHost.Children.Add(MakeFilterAppRow(
                        saved,
                        Loc.T("settings.audioviz.filter.apps.not-playing"),
                        isActive: false,
                        isChecked: true,
                        on =>
                        {
                            ToggleApp(saved, on);
                            if (!on) PopulateSessionRows();
                        }));
                }

                if (listHost.Children.Count == 0)
                {
                    var empty = FluentStyle.Secondary(Loc.T("settings.audioviz.filter.apps.empty"));
                    empty.Margin = new Thickness(4, 4, 4, 4);
                    listHost.Children.Add(empty);
                }
            }

            refreshBtn.Click += (s, e) => PopulateSessionRows();
            PopulateSessionRows();

            // 底部快速新增：從執行中視窗程式挑選 或 手動輸入 exe 名稱
            var addRow = new WUXC.Grid { ColumnSpacing = 8 };
            addRow.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
            addRow.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
            addRow.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = WUX.GridLength.Auto });

            var runningApps = m.GetRunningAudioCandidateApps?.Invoke() ?? Array.Empty<AudioAppSessionInfo>();
            var pickCombo = new WUXC.ComboBox
            {
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
                PlaceholderText = Loc.T("settings.audioviz.filter.apps.pick-running"),
            };
            FluentStyle.StyleComboBox(pickCombo);
            foreach (var app in runningApps)
            {
                pickCombo.Items.Add(new WUXC.ComboBoxItem
                {
                    Content = $"{app.DisplayName} ({app.ProcessName})",
                    Tag = app.ProcessName,
                });
            }
            pickCombo.SelectionChanged += (s, e) =>
            {
                if (pickCombo.SelectedItem is WUXC.ComboBoxItem item && item.Tag is string pn && pn.Length > 0)
                {
                    ToggleApp(pn, true);
                    PopulateSessionRows();
                    pickCombo.SelectedIndex = -1;
                }
            };
            WUXC.Grid.SetColumn(pickCombo, 0);
            addRow.Children.Add(pickCombo);

            var customBox = new WUXC.TextBox
            {
                PlaceholderText = Loc.T("settings.audioviz.filter.apps.custom-placeholder"),
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
            };
            FluentStyle.StyleTextBox(customBox);
            WUXC.Grid.SetColumn(customBox, 1);
            addRow.Children.Add(customBox);

            var addBtn = FluentStyle.TextButton(Loc.T("settings.audioviz.filter.apps.add"));
            FluentStyle.StyleButton(addBtn, ButtonLook.Standard);
            void CommitCustom()
            {
                string raw = (customBox.Text ?? "").Trim();
                if (raw.Length == 0) return;
                ToggleApp(raw, true);
                customBox.Text = "";
                PopulateSessionRows();
            }
            addBtn.Click += (s, e) => CommitCustom();
            customBox.KeyDown += (s, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { CommitCustom(); e.Handled = true; } };
            WUXC.Grid.SetColumn(addBtn, 2);
            addRow.Children.Add(addBtn);

            container.Children.Add(addRow);
            return container;
        }

        private static UIElement MakeFilterAppRow(string title, string sub, bool isActive, bool isChecked, Action<bool> onChanged)
        {
            var grid = new WUXC.Grid { ColumnSpacing = 8, Padding = new Thickness(4, 2, 4, 2) };
            grid.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = WUX.GridLength.Auto });
            grid.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = WUX.GridLength.Auto });

            var cb = new WUXC.CheckBox { IsChecked = isChecked, MinWidth = 0, VerticalAlignment = WUX.VerticalAlignment.Center };
            cb.Checked += (s, e) => onChanged?.Invoke(true);
            cb.Unchecked += (s, e) => onChanged?.Invoke(false);
            WUXC.Grid.SetColumn(cb, 0);
            grid.Children.Add(cb);

            var labelStack = new WUXC.StackPanel { Orientation = WUXC.Orientation.Horizontal, Spacing = 8, VerticalAlignment = WUX.VerticalAlignment.Center };
            labelStack.Children.Add(new WUXC.TextBlock { Text = title, VerticalAlignment = WUX.VerticalAlignment.Center });
            if (!string.Equals(title, sub, StringComparison.OrdinalIgnoreCase))
            {
                var subTb = FluentStyle.Secondary(sub);
                subTb.VerticalAlignment = WUX.VerticalAlignment.Center;
                labelStack.Children.Add(subTb);
            }
            WUXC.Grid.SetColumn(labelStack, 1);
            grid.Children.Add(labelStack);

            if (isActive)
            {
                var badge = new WUXC.TextBlock
                {
                    Text = Loc.T("settings.audioviz.filter.apps.playing"),
                    FontSize = FluentStyle.SecondarySize,
                    Foreground = ThemeBrush("SystemFillColorSuccessBrush"),
                    VerticalAlignment = WUX.VerticalAlignment.Center,
                };
                WUXC.Grid.SetColumn(badge, 2);
                grid.Children.Add(badge);
            }

            return grid;
        }

        // -------------------- 自動增減益（AGC）與 EQ 卡片 --------------------

        private static UIElement BuildAudioAgcCard(
            AudioVizConfig cfg,
            Action<Action<AudioVisualizerSettings>, bool> commit)
        {
            WUXC.Grid targetRow = null;

            var agcCombo = Combo(
                new[]
                {
                    "settings.audioviz.agc.mode.off",
                    "settings.audioviz.agc.mode.gentle",
                    "settings.audioviz.agc.mode.dynamic",
                    "settings.audioviz.agc.mode.punchy",
                },
                (int)cfg.AgcMode,
                idx =>
                {
                    var mode = (AudioVizAgcMode)idx;
                    commit(s => s.AgcMode = mode == AudioVizAgcMode.Dynamic ? (AudioVizAgcMode?)null : mode, false);
                    if (targetRow != null)
                    {
                        bool on = mode != AudioVizAgcMode.Off;
                        targetRow.Opacity = on ? 1.0 : FluentStyle.BodyOffOpacity;
                        targetRow.IsHitTestVisible = on;
                    }
                });

            targetRow = Row("settings.audioviz.agc.target.title", "settings.audioviz.agc.target.desc",
                SliderWithValue(cfg.AgcTargetLevel, 50, 95, 1, "%",
                    v => commit(s => s.AgcTargetLevel = v == 78 ? (int?)null : v, false)),
                gated: cfg.AgcMode == AudioVizAgcMode.Off);

            var sensRow = Row("settings.audioviz.sensitivity.title", "settings.audioviz.sensitivity.desc",
                SliderWithValue(cfg.Sensitivity, 10, 300, 5, "%",
                    v => commit(s => s.Sensitivity = v == 100 ? (int?)null : v, false)));

            var eqRow = Row("settings.audioviz.eq.title", null,
                Combo(
                    new[]
                    {
                        "settings.audioviz.eq.default",
                        "settings.audioviz.eq.bass",
                        "settings.audioviz.eq.rock",
                        "settings.audioviz.eq.pop",
                        "settings.audioviz.eq.jazz",
                        "settings.audioviz.eq.electronic",
                    },
                    (int)cfg.EqPreset,
                    idx => commit(s => s.EqPreset = idx == 0 ? (AudioVizEqPreset?)null : (AudioVizEqPreset)idx, false)));

            return Card(Rows(
                Row("settings.audioviz.agc.mode.title", "settings.audioviz.agc.mode.desc", agcCombo),
                targetRow,
                sensRow,
                eqRow));
        }

        // -------------------- 13 種音樂條風格與幾何卡片 --------------------

        private static UIElement BuildAudioStyleCard(
            AudioVizConfig cfg,
            Action<Action<AudioVisualizerSettings>, bool> commit)
        {
            var shapeCombo = Combo(
                new[]
                {
                    "settings.audioviz.shape.stereo",
                    "settings.audioviz.shape.mountain",
                    "settings.audioviz.shape.mirror",
                    "settings.audioviz.shape.wave",
                    "settings.audioviz.shape.breathe",
                    "settings.audioviz.shape.dots",
                    "settings.audioviz.shape.peak-caps",
                    "settings.audioviz.shape.segmented-led",
                    "settings.audioviz.shape.smooth-area",
                    "settings.audioviz.shape.reflection",
                    "settings.audioviz.shape.radial",
                    "settings.audioviz.shape.capsule",
                    "settings.audioviz.shape.oscilloscope",
                },
                (int)cfg.Shape,
                idx => commit(s => s.Shape = idx == 0 ? (AudioVizShape?)null : (AudioVizShape)idx, false));

            var orientCombo = Combo(
                new[] { "settings.audioviz.orientation.horizontal", "settings.audioviz.orientation.vertical" },
                (int)cfg.Orientation,
                idx => commit(s => s.Orientation = idx == 0 ? (AudioVizOrientation?)null : AudioVizOrientation.Vertical, false));

            var anchorCombo = Combo(
                new[] { "settings.audioviz.anchor.bottom", "settings.audioviz.anchor.middle", "settings.audioviz.anchor.top" },
                (int)cfg.VerticalAnchor,
                idx => commit(s => s.VerticalAnchor = idx == 0 ? (AudioVizAnchor?)null : (AudioVizAnchor)idx, false));

            var radiusBox = new WUXC.TextBox
            {
                Text = cfg.BarCornerRadiusText,
                MinWidth = 140,
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
            };
            FluentStyle.StyleTextBox(radiusBox);
            void CommitRadius()
            {
                string t = (radiusBox.Text ?? "").Trim();
                if (t.Length == 0) t = "4";
                commit(s => s.BarCornerRadius = t == "4" ? null : t, false);
            }
            radiusBox.LostFocus += (s, e) => CommitRadius();
            radiusBox.KeyDown += (s, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { CommitRadius(); e.Handled = true; } };

            return Card(Rows(
                Row("settings.audioviz.shape.title", "settings.audioviz.shape.desc", shapeCombo),
                Row("settings.audioviz.orientation.title", null, orientCombo),
                Row("settings.audioviz.anchor.title", null, anchorCombo),
                Row("settings.audioviz.bar-count.title", null,
                    SliderWithValue(cfg.BarCount, 4, 256, 2, "", v => commit(s => s.BarCount = v == 32 ? (int?)null : v, false))),
                Row("settings.audioviz.bar-width.title", null,
                    SliderWithValue(cfg.BarWidth, 1, 40, 1, " px", v => commit(s => s.BarWidth = v == 8 ? (int?)null : v, false))),
                Row("settings.audioviz.bar-gap.title", null,
                    SliderWithValue(cfg.BarGap, 0, 30, 1, " px", v => commit(s => s.BarGap = v == 4 ? (int?)null : v, false))),
                Row("settings.audioviz.bar-max.title", null,
                    SliderWithValue(cfg.BarMaxSize, 20, 600, 5, " px", v => commit(s => s.BarMaxSize = v == 140 ? (int?)null : v, false))),
                Row("settings.audioviz.bar-idle.title", null,
                    SliderWithValue(cfg.BarIdleSize, 0, 40, 1, " px", v => commit(s => s.BarIdleSize = v == 4 ? (int?)null : v, false))),
                Row("settings.audioviz.bar-radius.title", "settings.audioviz.radius.desc", radiusBox)));
        }

        // -------------------- 色彩模式與霓虹發光卡片 --------------------

        private static UIElement BuildAudioColorCard(
            AudioVizConfig cfg,
            Action<Action<AudioVisualizerSettings>, bool> commit)
        {
            var rows = new List<UIElement>();

            rows.Add(Row("settings.audioviz.color-mode.title", null,
                Combo(
                    new[]
                    {
                        "settings.audioviz.color-mode.solid",
                        "settings.audioviz.color-mode.gradient",
                        "settings.audioviz.color-mode.reactive-gradient",
                        "settings.audioviz.color-mode.vertical-gradient",
                        "settings.audioviz.color-mode.rainbow",
                        "settings.audioviz.color-mode.accent",
                        "settings.audioviz.color-mode.album-art",
                        "settings.audioviz.color-mode.dynamic-album",
                        "settings.audioviz.color-mode.acrylic",
                    },
                    (int)cfg.ColorMode,
                    idx => commit(s => s.ColorMode = idx == 0 ? (AudioVizColorMode?)null : (AudioVizColorMode)idx, true))));

            if (cfg.ColorMode == AudioVizColorMode.Solid || cfg.ColorMode == AudioVizColorMode.Acrylic)
            {
                rows.Add(Row("settings.audioviz.color.primary.title", null,
                    MakeColorPickerControl(cfg.Color, c => commit(s => s.Color = c == AudioVizConfig.DefaultBarColor ? null : c.ToHex(), false))));
            }
            else if (cfg.ColorMode == AudioVizColorMode.Gradient
                || cfg.ColorMode == AudioVizColorMode.ReactiveGradient
                || cfg.ColorMode == AudioVizColorMode.VerticalGradient)
            {
                rows.Add(Row("settings.audioviz.color.grad1.title", null,
                    MakeColorPickerControl(cfg.GradientColor1, c => commit(s => s.GradientColor1 = c == AudioVizConfig.DefaultGrad1Color ? null : c.ToHex(), false))));
                rows.Add(Row("settings.audioviz.color.grad2.title", null,
                    MakeColorPickerControl(cfg.GradientColor2, c => commit(s => s.GradientColor2 = c == AudioVizConfig.DefaultGrad2Color ? null : c.ToHex(), false))));
            }
            else
            {
                var autoHint = FluentStyle.Secondary(Loc.T("settings.audioviz.color.auto-hint"));
                autoHint.Margin = new Thickness(4, 2, 4, 6);
                rows.Add(autoHint);
            }

            WUXC.Grid glowStrengthRow = null;
            rows.Add(Row("settings.audioviz.glow.title", "settings.audioviz.glow.desc",
                Switch(cfg.GlowEnabled, on =>
                {
                    commit(s => s.GlowEnabled = on ? true : (bool?)null, false);
                    if (glowStrengthRow != null)
                    {
                        glowStrengthRow.Opacity = on ? 1.0 : FluentStyle.BodyOffOpacity;
                        glowStrengthRow.IsHitTestVisible = on;
                    }
                })));

            glowStrengthRow = Row("settings.audioviz.glow-intensity.title", null,
                SliderWithValue(cfg.GlowIntensity, 1, 24, 1, " px",
                    v => commit(s => s.GlowIntensity = v == 8 ? (int?)null : v, false)),
                gated: !cfg.GlowEnabled);
            rows.Add(glowStrengthRow);

            return Card(Rows(rows.ToArray()));
        }

        // -------------------- 顯示器與桌面位置卡片 --------------------

        private static UIElement BuildAudioPositionCard(
            SettingsModel m,
            AudioVizConfig cfg,
            Action<Action<AudioVisualizerSettings>, bool> commit)
        {
            var displays = m.Displays ?? Array.Empty<TaskbarDisplayInfo>();
            var names = new List<string> { Loc.T("settings.audioviz.monitor.primary") };
            var ids = new List<string> { "" };
            int sel = 0;
            for (int i = 0; i < displays.Count; i++)
            {
                var d = displays[i];
                names.Add(d.IsPrimary ? $"{d.Name} {Loc.T("settings.appearance.displays.primary")}" : d.Name);
                ids.Add(d.Id ?? "");
                if (!string.IsNullOrEmpty(cfg.MonitorId) && string.Equals(d.Id, cfg.MonitorId, StringComparison.OrdinalIgnoreCase))
                    sel = i + 1;
            }
            if (!string.IsNullOrEmpty(cfg.MonitorId) && sel == 0)
            {
                names.Add($"{cfg.MonitorId} {Loc.T("settings.appearance.displays.disconnected")}");
                ids.Add(cfg.MonitorId);
                sel = names.Count - 1;
            }

            return Card(Rows(
                Row("settings.audioviz.monitor.title", null,
                    Combo(names.ToArray(), sel, idx =>
                    {
                        string id = idx > 0 && idx < ids.Count ? ids[idx] : null;
                        commit(s => s.MonitorId = string.IsNullOrEmpty(id) ? null : id, false);
                    })),
                Row("settings.audioviz.pos-x.title", null,
                    SliderWithValue(cfg.HorizontalPosition, 0, 100, 1, "%",
                        v => commit(s => s.HorizontalPosition = v == 50 ? (int?)null : v, false))),
                Row("settings.audioviz.pos-y.title", null,
                    SliderWithValue(cfg.VerticalPosition, 0, 100, 1, "%",
                        v => commit(s => s.VerticalPosition = v == 88 ? (int?)null : v, false)))));
        }

        // -------------------- 背景面板（ExpanderCard） --------------------

        private static UIElement BuildAudioBackgroundCard(
            AudioVizConfig cfg,
            Action<Action<AudioVisualizerSettings>, bool> commit)
        {
            var bgRadiusBox = new WUXC.TextBox
            {
                Text = cfg.BackgroundCornerRadiusText,
                MinWidth = 140,
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
            };
            FluentStyle.StyleTextBox(bgRadiusBox);
            void CommitBgRadius()
            {
                string t = (bgRadiusBox.Text ?? "").Trim();
                if (t.Length == 0) t = "15";
                commit(s => s.BackgroundCornerRadius = t == "15" ? null : t, false);
            }
            bgRadiusBox.LostFocus += (s, e) => CommitBgRadius();
            bgRadiusBox.KeyDown += (s, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { CommitBgRadius(); e.Handled = true; } };

            var body = BodyRows(
                Row("settings.audioviz.bg.color.title", null,
                    MakeColorPickerControl(cfg.BackgroundColor, c => commit(s => s.BackgroundColor = c == AudioVizConfig.DefaultBgColor ? null : c.ToHex(), false))),
                Row("settings.audioviz.bg.padding.title", null,
                    SliderWithValue(cfg.BackgroundPadding, 0, 80, 2, " px", v => commit(s => s.BackgroundPadding = v == 20 ? (int?)null : v, false))),
                Row("settings.audioviz.bg.radius.title", "settings.audioviz.radius.desc", bgRadiusBox),
                Row("settings.audioviz.bg.blur.title", "settings.audioviz.bg.blur.desc",
                    SliderWithValue(cfg.BackgroundBlur, 0, 30, 1, " px", v => commit(s => s.BackgroundBlur = v == 0 ? (int?)null : v, false))),
                Row("settings.audioviz.bg.border-size.title", null,
                    SliderWithValue(cfg.BackgroundBorderSize, 0, 12, 1, " px", v => commit(s => s.BackgroundBorderSize = v == 0 ? (int?)null : v, false))),
                Row("settings.audioviz.bg.border-color.title", null,
                    MakeColorPickerControl(cfg.BackgroundBorderColor, c => commit(s => s.BackgroundBorderColor = c == AudioVizConfig.DefaultBorderColor ? null : c.ToHex(), false))));

            return ExpanderCard(
                "settings.audioviz.bg.enabled.title",
                "settings.audioviz.bg.enabled.desc",
                Switch(cfg.BackgroundEnabled, on => commit(s => s.BackgroundEnabled = on ? true : (bool?)null, false)),
                body,
                cfg.BackgroundEnabled,
                dimWhenOff: true);
        }

        // -------------------- 效能、靜音行為與重置卡片 --------------------

        private static UIElement BuildAudioPerformanceCard(
            SettingsModel m,
            AudioVizConfig cfg,
            Action<Action<AudioVisualizerSettings>, bool> commit)
        {
            int fpsIdx = 1; // 60 FPS
            for (int i = 0; i < AudioVizFpsOptions.Length; i++)
            {
                if (cfg.TargetFps <= AudioVizFpsOptions[i]) { fpsIdx = i; break; }
                fpsIdx = i;
            }
            var fpsLabels = AudioVizFpsOptions.Select(f => $"{f} FPS").ToArray();

            var restartBtn = FluentStyle.TextButton(Loc.T("settings.audioviz.restart.btn"));
            FluentStyle.StyleButton(restartBtn, ButtonLook.Standard);
            restartBtn.Click += (s, e) => m.AudioVizRestartOverlay?.Invoke();

            var resetBtn = FluentStyle.TextButton(Loc.T("settings.audioviz.reset.btn"));
            FluentStyle.StyleButton(resetBtn, ButtonLook.Standard);
            resetBtn.Click += (s, e) =>
            {
                bool wasOn = m.AudioViz?.Enabled == true;
                m.AudioViz = new AudioVizConfig().With(x => x.Enabled = wasOn ? true : (bool?)null);
                m.AudioVizReset?.Invoke();
                RenderPage(_page, animate: false);
            };

            return Card(Rows(
                Row("settings.audioviz.fps.title", "settings.audioviz.fps.desc",
                    Combo(fpsLabels, fpsIdx, idx =>
                    {
                        int fps = AudioVizFpsOptions[Math.Clamp(idx, 0, AudioVizFpsOptions.Length - 1)];
                        commit(s => s.TargetFps = fps == 60 ? (int?)null : fps, false);
                    })),
                Row("settings.audioviz.pause-fs.title", "settings.audioviz.pause-fs.desc",
                    Switch(cfg.PauseOnFullscreen, on => commit(s => s.PauseOnFullscreen = on ? (bool?)null : false, false))),
                Row("settings.audioviz.pause-occluded.title", "settings.audioviz.pause-occluded.desc",
                    Switch(cfg.PauseWhenOccluded, on => commit(s => s.PauseWhenOccluded = on ? (bool?)null : false, false))),
                Row("settings.audioviz.silent-mode.title", "settings.audioviz.silent-mode.desc",
                    Combo(
                        new[] { "settings.audioviz.silent-mode.fade-out", "settings.audioviz.silent-mode.idle-bars" },
                        (int)cfg.SilentBehavior,
                        idx => commit(s => s.SilentBehavior = idx == 0 ? (AudioVizSilentBehavior?)null : AudioVizSilentBehavior.IdleBars, false))),
                Row("settings.audioviz.silent-sec.title", "settings.audioviz.silent-sec.desc",
                    SliderWithValue(cfg.PauseWhenSilentSeconds, 0, 60, 1, " s",
                        v => commit(s => s.PauseWhenSilentSeconds = v == 5 ? (int?)null : v, false))),
                Row("settings.audioviz.restart.title", "settings.audioviz.restart.desc", restartBtn),
                Row("settings.audioviz.reset.title", "settings.audioviz.reset.desc", resetBtn)));
        }

        // -------------------- 通用控制項輔助（帶數值滑桿、WinUI 3 ColorPicker Flyout 色塊） --------------------

        private static FrameworkElement SliderWithValue(int initial, int min, int max, int step, string suffix, Action<int> onChanged)
        {
            var valueText = FluentStyle.Secondary($"{initial}{suffix}");
            valueText.MinWidth = 50;
            valueText.TextAlignment = WUX.TextAlignment.Right;
            valueText.VerticalAlignment = WUX.VerticalAlignment.Center;
            valueText.Margin = new Thickness(8, 0, 0, 0);

            var slider = new WUXC.Slider
            {
                Minimum = min,
                Maximum = max,
                StepFrequency = step,
                Value = Math.Clamp(initial, min, max),
                MinWidth = 150,
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
            };
            slider.ValueChanged += (s, e) =>
            {
                int v = (int)Math.Round(e.NewValue);
                valueText.Text = $"{v}{suffix}";
                onChanged?.Invoke(v);
            };

            var box = new WUXC.StackPanel
            {
                Orientation = WUXC.Orientation.Horizontal,
                VerticalAlignment = WUX.VerticalAlignment.Center,
                HorizontalAlignment = WUX.HorizontalAlignment.Right,
            };
            box.Children.Add(slider);
            box.Children.Add(valueText);
            return box;
        }

        private static FrameworkElement MakeColorPickerControl(RgbaColor initial, Action<RgbaColor> onChanged)
        {
            bool syncing = false;
            RgbaColor current = initial;

            var swatch = new WUXC.Border
            {
                Width = 28,
                Height = 20,
                CornerRadius = new CornerRadius(FluentStyle.ControlRadius),
                Background = new WUXM.SolidColorBrush(Color.FromArgb(current.A, current.R, current.G, current.B)),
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
                Text = current.ToHex(),
                Width = 110,
                VerticalAlignment = WUX.VerticalAlignment.Center,
            };
            FluentStyle.StyleTextBox(hexBox);

            picker.ColorChanged += (s, e) =>
            {
                if (syncing) return;
                syncing = true;
                try
                {
                    Color c = e.NewColor;
                    current = new RgbaColor(c.A, c.R, c.G, c.B);
                    swatch.Background = new WUXM.SolidColorBrush(c);
                    hexBox.Text = current.ToHex();
                    onChanged?.Invoke(current);
                }
                finally { syncing = false; }
            };

            void CommitHex()
            {
                if (syncing) return;
                if (!RgbaColor.TryParseHex(hexBox.Text, out RgbaColor parsed))
                {
                    hexBox.Text = current.ToHex();
                    return;
                }
                syncing = true;
                try
                {
                    current = parsed;
                    Color wc = Color.FromArgb(parsed.A, parsed.R, parsed.G, parsed.B);
                    swatch.Background = new WUXM.SolidColorBrush(wc);
                    picker.Color = wc;
                    hexBox.Text = parsed.ToHex();
                    onChanged?.Invoke(parsed);
                }
                finally { syncing = false; }
            }

            hexBox.LostFocus += (s, e) => CommitHex();
            hexBox.KeyDown += (s, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { CommitHex(); e.Handled = true; } };

            var panel = new WUXC.StackPanel
            {
                Orientation = WUXC.Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = WUX.VerticalAlignment.Center,
                HorizontalAlignment = WUX.HorizontalAlignment.Right,
            };
            panel.Children.Add(swatchBtn);
            panel.Children.Add(hexBox);
            return panel;
        }

        internal static void SyncAudioViz(AudioVizConfig cfg)
        {
            if (_model == null || cfg == null) return;
            _model.AudioViz = cfg;
        }
    }
}
