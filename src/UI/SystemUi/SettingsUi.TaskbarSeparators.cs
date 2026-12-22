using System;
using System.Collections.Generic;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WUX = Microsoft.UI.Xaml;
using WUXC = Microsoft.UI.Xaml.Controls;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// 「圖示分隔線」獨立設定分頁：
    /// 透過 Win11 原生釘選捷徑與 XAML Diagnostics TAP 提供可自由拖曳排序的工作列圖示分隔線，
    /// 僅透過本頁與 FluentMonitor 右鍵選單管理增刪，關閉總開關時自動取消釘選並清理檔案。
    /// </summary>
    internal static partial class SettingsUi
    {
        private static UIElement BuildTaskbarSeparatorsPage(SettingsModel m)
        {
            var panel = PagePanel("settings.nav.separators");
            TaskbarSeparatorConfig cfg = m.TaskbarSeparators ?? new TaskbarSeparatorConfig();

            WUXC.StackPanel bodyHost = null;
            WUXC.TextBlock statusText = null;

            // 旋轉／亮度／透明度變更會重建 .ico 並以新世代捷徑刷新 Explorer 圖示；
            // 使用 350 ms 節流合併連續拖曳事件，避免滑桿移動過程反覆釘選／取消釘選。
            bool hasPendingAppearance = false;
            var appearanceDebounce = new WUX.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };

            void CommitNow(Action<TaskbarSeparatorSettings> mutate, bool rebuildPage = false)
            {
                appearanceDebounce.Stop();
                hasPendingAppearance = false;
                TaskbarSeparatorConfig current = m.TaskbarSeparators ?? new TaskbarSeparatorConfig();
                TaskbarSeparatorConfig next = current.With(mutate);
                m.TaskbarSeparators = next;
                m.TaskbarSeparatorsChanged?.Invoke(next);
                if (rebuildPage) RenderPage(_page, animate: false);
            }

            void FlushPendingAppearance()
            {
                appearanceDebounce.Stop();
                if (!hasPendingAppearance) return;
                hasPendingAppearance = false;
                m.TaskbarSeparatorsChanged?.Invoke(m.TaskbarSeparators ?? new TaskbarSeparatorConfig());
            }

            appearanceDebounce.Tick += (s, e) => FlushPendingAppearance();
            panel.Unloaded += (s, e) => FlushPendingAppearance();

            void CommitAppearanceDebounced(Action<TaskbarSeparatorSettings> mutate)
            {
                TaskbarSeparatorConfig current = m.TaskbarSeparators ?? new TaskbarSeparatorConfig();
                m.TaskbarSeparators = current.With(mutate);
                hasPendingAppearance = true;
                appearanceDebounce.Stop();
                appearanceDebounce.Start();
            }

            void RefreshEnabledVisual()
            {
                bool on = m.TaskbarSeparators?.Enabled == true;
                if (bodyHost != null)
                {
                    bodyHost.IsHitTestVisible = on;
                    bodyHost.Opacity = on ? 1.0 : FluentStyle.BodyOffOpacity;
                }
            }

            // ==================== 1. 總開關 ====================
            panel.Children.Add(Section("settings.separators.section.general"));

            var generalRows = new List<UIElement>
            {
                Row("settings.separators.enabled.title", "settings.separators.enabled.desc",
                    Switch(cfg.Enabled, on =>
                    {
                        FlushPendingAppearance();
                        CommitNow(s => s.Enabled = on ? true : (bool?)null, rebuildPage: !on);
                        RefreshEnabledVisual();
                    })),
            };

            if (!TaskbarWindow.IsWin11OrLater)
            {
                var warn = FluentStyle.Secondary(Loc.T("settings.separators.win11-only"));
                warn.Margin = new Thickness(4, 2, 4, 8);
                generalRows.Add(warn);
            }

            panel.Children.Add(Card(Rows(generalRows.ToArray())));

            bodyHost = new WUXC.StackPanel { Spacing = 0 };

            // ==================== 2. 管理分隔線 ====================
            bodyHost.Children.Add(Section("settings.separators.section.manage"));
            var manageStack = new WUXC.StackPanel { Spacing = 10, Margin = new Thickness(4, 6, 4, 8) };

            var hint = FluentStyle.Secondary(Loc.T("settings.separators.manage.hint"));
            hint.TextWrapping = WUX.TextWrapping.Wrap;
            manageStack.Children.Add(hint);

            var actionRow = new WUXC.StackPanel
            {
                Orientation = WUXC.Orientation.Horizontal,
                Spacing = 8,
            };

            var addBtn = FluentStyle.AccentButton(Loc.T("settings.separators.manage.add"));
            var removeAllBtn = FluentStyle.TextButton(Loc.T("settings.separators.manage.remove-all"));
            FluentStyle.StyleButton(removeAllBtn, ButtonLook.Standard);
            removeAllBtn.IsEnabled = cfg.SeparatorIds.Count > 0;

            statusText = FluentStyle.Secondary("");
            statusText.Visibility = WUX.Visibility.Collapsed;
            statusText.TextWrapping = WUX.TextWrapping.Wrap;

            addBtn.Click += async (s, e) =>
            {
                FlushPendingAppearance();
                if (m.AddTaskbarSeparator == null) return;
                addBtn.IsEnabled = false;
                removeAllBtn.IsEnabled = false;
                try
                {
                    bool ok = await m.AddTaskbarSeparator();
                    if (!ok)
                    {
                        statusText.Text = Loc.T("settings.separators.manage.add-failed");
                        statusText.Visibility = WUX.Visibility.Visible;
                    }
                    else
                    {
                        statusText.Visibility = WUX.Visibility.Collapsed;
                    }
                }
                finally
                {
                    addBtn.IsEnabled = true;
                    removeAllBtn.IsEnabled = (m.TaskbarSeparators?.SeparatorIds.Count ?? 0) > 0;
                }
            };

            removeAllBtn.Click += async (s, e) =>
            {
                FlushPendingAppearance();
                if (m.RemoveAllTaskbarSeparators == null) return;
                addBtn.IsEnabled = false;
                removeAllBtn.IsEnabled = false;
                try
                {
                    await m.RemoveAllTaskbarSeparators();
                    statusText.Visibility = WUX.Visibility.Collapsed;
                }
                finally
                {
                    addBtn.IsEnabled = true;
                    removeAllBtn.IsEnabled = (m.TaskbarSeparators?.SeparatorIds.Count ?? 0) > 0;
                }
            };

            actionRow.Children.Add(addBtn);
            actionRow.Children.Add(removeAllBtn);
            manageStack.Children.Add(actionRow);
            manageStack.Children.Add(statusText);

            // 已釘選分隔線列表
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

            if (cfg.SeparatorIds.Count == 0)
            {
                var empty = FluentStyle.Secondary(Loc.T("settings.separators.manage.empty"));
                empty.Margin = new Thickness(4);
                listHost.Children.Add(empty);
            }
            else
            {
                for (int i = 0; i < cfg.SeparatorIds.Count; i++)
                {
                    int displayIndex = i + 1;
                    string stableId = cfg.SeparatorIds[i];

                    var rowGrid = new WUXC.Grid { ColumnSpacing = 8, Padding = new Thickness(4, 3, 4, 3) };
                    rowGrid.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
                    rowGrid.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = WUX.GridLength.Auto });

                    var titleStack = new WUXC.StackPanel
                    {
                        Orientation = WUXC.Orientation.Horizontal,
                        Spacing = 8,
                        VerticalAlignment = WUX.VerticalAlignment.Center,
                    };
                    titleStack.Children.Add(new WUXC.TextBlock
                    {
                        Text = Loc.F("settings.separators.manage.item-label", displayIndex),
                        FontWeight = FontWeights.SemiBold,
                        VerticalAlignment = WUX.VerticalAlignment.Center,
                    });
                    var idSub = FluentStyle.Secondary(stableId);
                    idSub.VerticalAlignment = WUX.VerticalAlignment.Center;
                    titleStack.Children.Add(idSub);

                    WUXC.Grid.SetColumn(titleStack, 0);
                    rowGrid.Children.Add(titleStack);

                    var rmBtn = FluentStyle.TextButton(Loc.T("settings.separators.manage.remove-one"));
                    FluentStyle.StyleButton(rmBtn, ButtonLook.Subtle);
                    rmBtn.Click += async (s, e) =>
                    {
                        FlushPendingAppearance();
                        if (m.RemoveTaskbarSeparator == null) return;
                        rmBtn.IsEnabled = false;
                        await m.RemoveTaskbarSeparator(stableId);
                    };
                    WUXC.Grid.SetColumn(rmBtn, 1);
                    rowGrid.Children.Add(rmBtn);

                    listHost.Children.Add(rowGrid);
                }
            }

            manageStack.Children.Add(listFrame);
            bodyHost.Children.Add(Card(manageStack));

            // ==================== 3. 外觀樣式 ====================
            bodyHost.Children.Add(Section("settings.separators.section.appearance"));

            // 自訂 .ico 選擇列
            var iconPathBox = new WUXC.TextBox
            {
                Text = cfg.CustomIconPath,
                PlaceholderText = Loc.T("settings.separators.custom-icon.placeholder"),
                Width = 170,
                HorizontalAlignment = WUX.HorizontalAlignment.Stretch,
            };
            FluentStyle.StyleTextBox(iconPathBox);
            void CommitIconPath()
            {
                string norm = TaskbarSeparatorConfig.NormalizePath(iconPathBox.Text);
                CommitNow(s => s.CustomIconPath = string.IsNullOrEmpty(norm) ? null : norm, false);
            }
            iconPathBox.LostFocus += (s, e) => CommitIconPath();
            iconPathBox.KeyDown += (s, e) =>
            {
                if (e.Key == Windows.System.VirtualKey.Enter) { CommitIconPath(); e.Handled = true; }
            };

            var browseBtn = FluentStyle.TextButton(Loc.T("settings.separators.custom-icon.browse"));
            FluentStyle.StyleButton(browseBtn, ButtonLook.Standard);
            browseBtn.Click += (s, e) =>
            {
                string picked = m.BrowseSeparatorIconFile?.Invoke(iconPathBox.Text);
                if (!string.IsNullOrWhiteSpace(picked))
                {
                    iconPathBox.Text = picked;
                    CommitNow(st => st.CustomIconPath = picked, false);
                }
            };

            var clearIconBtn = FluentStyle.TextButton(Loc.T("settings.separators.custom-icon.clear"));
            FluentStyle.StyleButton(clearIconBtn, ButtonLook.Subtle);
            clearIconBtn.Click += (s, e) =>
            {
                iconPathBox.Text = "";
                CommitNow(st => st.CustomIconPath = null, false);
            };

            var customIconControl = new WUXC.Grid { ColumnSpacing = 6, HorizontalAlignment = WUX.HorizontalAlignment.Stretch };
            customIconControl.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = new WUX.GridLength(1, WUX.GridUnitType.Star) });
            customIconControl.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = WUX.GridLength.Auto });
            customIconControl.ColumnDefinitions.Add(new WUXC.ColumnDefinition { Width = WUX.GridLength.Auto });
            WUXC.Grid.SetColumn(iconPathBox, 0);
            WUXC.Grid.SetColumn(browseBtn, 1);
            WUXC.Grid.SetColumn(clearIconBtn, 2);
            customIconControl.Children.Add(iconPathBox);
            customIconControl.Children.Add(browseBtn);
            customIconControl.Children.Add(clearIconBtn);

            bodyHost.Children.Add(Card(Rows(
                Row("settings.separators.width.title", "settings.separators.width.desc",
                    SliderWithValue(cfg.Width, 4, 200, 1, " px",
                        v => CommitNow(s => s.Width = v == TaskbarSeparatorConfig.DefaultWidth ? (int?)null : v, false))),
                Row("settings.separators.rotation.title", "settings.separators.rotation.desc",
                    SliderWithValue(cfg.IconRotation, 0, 359, 1, "°",
                        v => CommitAppearanceDebounced(s => s.IconRotation = v == 0 ? (int?)null : v))),
                Row("settings.separators.brightness.title", "settings.separators.brightness.desc",
                    SliderWithValue(cfg.IconBrightness, 0, 255, 1, "",
                        v => CommitAppearanceDebounced(s => s.IconBrightness = v == TaskbarSeparatorConfig.DefaultBrightness ? (int?)null : v))),
                Row("settings.separators.alpha.title", "settings.separators.alpha.desc",
                    SliderWithValue(cfg.IconAlpha, 0, 255, 1, "",
                        v => CommitAppearanceDebounced(s => s.IconAlpha = v == TaskbarSeparatorConfig.DefaultAlpha ? (int?)null : v))),
                Row("settings.separators.custom-icon.title", "settings.separators.custom-icon.desc",
                    customIconControl))));

            // ==================== 4. 重置 ====================
            bodyHost.Children.Add(Section("settings.separators.section.reset"));
            var resetBtn = FluentStyle.TextButton(Loc.T("settings.separators.reset.btn"));
            FluentStyle.StyleButton(resetBtn, ButtonLook.Standard);
            resetBtn.Click += (s, e) =>
            {
                appearanceDebounce.Stop();
                hasPendingAppearance = false;
                TaskbarSeparatorConfig cur = m.TaskbarSeparators ?? new TaskbarSeparatorConfig();
                m.TaskbarSeparators = new TaskbarSeparatorConfig().With(x =>
                {
                    x.Enabled = cur.Enabled ? true : (bool?)null;
                    x.SeparatorIds = cur.SeparatorIds.Count > 0 ? new List<string>(cur.SeparatorIds) : null;
                });
                m.TaskbarSeparatorsReset?.Invoke();
                RenderPage(_page, animate: false);
            };
            bodyHost.Children.Add(Card(Row("settings.separators.reset.title", "settings.separators.reset.desc", resetBtn)));

            panel.Children.Add(bodyHost);
            RefreshEnabledVisual();
            return panel;
        }

        internal static void SyncTaskbarSeparators(TaskbarSeparatorConfig cfg)
        {
            if (_model == null || cfg == null) return;
            _model.TaskbarSeparators = cfg;
        }
    }
}
