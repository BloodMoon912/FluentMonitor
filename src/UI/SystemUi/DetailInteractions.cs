using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WUXC = Microsoft.UI.Xaml.Controls;
using WUXM = Microsoft.UI.Xaml.Media;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>Bridges the release's WPF process-icon cache into WinUI 3 ImageSource objects.</summary>
    internal static class DetailProcessIconBridge
    {
        private static readonly ProcessIconCache s_wpfIcons = new ProcessIconCache();

        // Same bound as the WPF cache underneath (64 exes, least recently used out): a WinUI
        // BitmapImage keeps a decoded surface per cached path, and the five page trees rebuild on
        // every open, so an unbounded dictionary would keep every icon the session ever showed.
        // ClearWinUiIcons() is called when the popup closes; the PNGs stay in the temp directory,
        // so reopening re-decodes them instead of asking the shell again.
        private const int MaxWinUiIcons = 64;

        private static readonly Dictionary<string, LinkedListNode<KeyValuePair<string, WUXM.ImageSource>>> s_winUiIcons =
            new Dictionary<string, LinkedListNode<KeyValuePair<string, WUXM.ImageSource>>>(StringComparer.OrdinalIgnoreCase);

        private static readonly LinkedList<KeyValuePair<string, WUXM.ImageSource>> s_winUiRecent =
            new LinkedList<KeyValuePair<string, WUXM.ImageSource>>();
        private static readonly string s_cacheDirectory = Path.Combine(
            Path.GetTempPath(), "FluentMonitor", "ProcessIcons");

        internal static WUXM.ImageSource Resolve(string exePath)
        {
            // Bench isolation only (memory-bench.flag + a gdi-* scenario): draw blank slots so the
            // popup's GDI slope can be measured without the icon pipeline.
            if (Bench.BenchSwitches.SuppressIcons)
                return null;

            string key = exePath ?? string.Empty;
            if (s_winUiIcons.TryGetValue(key, out LinkedListNode<KeyValuePair<string, WUXM.ImageSource>> hit))
            {
                s_winUiRecent.Remove(hit);
                s_winUiRecent.AddFirst(hit);
                return hit.Value.Value;
            }

            try
            {
                var source = s_wpfIcons.Resolve(exePath) as System.Windows.Media.Imaging.BitmapSource;
                if (source == null)
                    return null;

                Directory.CreateDirectory(s_cacheDirectory);
                string fileName = HashPath(key) + ".png";
                string filePath = Path.Combine(s_cacheDirectory, fileName);
                if (!File.Exists(filePath))
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(source));
                    using (var stream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read))
                        encoder.Save(stream);
                }

                var image = new WUXM.Imaging.BitmapImage();
                image.UriSource = new Uri(filePath, UriKind.Absolute);
                AddWinUiIcon(key, image);
                return image;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-process-icon:" + key, "轉換處理序圖示到 WinUI 失敗", ex);
                return null;
            }
        }

        private static void AddWinUiIcon(string key, WUXM.ImageSource image)
        {
            var node = new LinkedListNode<KeyValuePair<string, WUXM.ImageSource>>(
                new KeyValuePair<string, WUXM.ImageSource>(key, image));
            s_winUiRecent.AddFirst(node);
            s_winUiIcons[key] = node;
            while (s_winUiIcons.Count > MaxWinUiIcons && s_winUiRecent.Last != null)
            {
                LinkedListNode<KeyValuePair<string, WUXM.ImageSource>> oldest = s_winUiRecent.Last;
                s_winUiRecent.RemoveLast();
                s_winUiIcons.Remove(oldest.Value.Key);
            }
        }

        /// <summary>Drop every cached WinUI icon when the popup closes: each one is a decoded
        /// surface, and the page trees that referenced them are discarded with the hidden window's
        /// content. Reopening re-decodes from the PNGs already in the temp directory.</summary>
        internal static void ClearWinUiIcons()
        {
            s_winUiIcons.Clear();
            s_winUiRecent.Clear();
        }

        private static string HashPath(string value)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? string.Empty));
                var builder = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                    builder.Append(b.ToString("x2"));
                return builder.ToString();
            }
        }
    }

    /// <summary>WinUI equivalents of the release process-row tooltip and end-process menu.</summary>
    internal static class DetailProcessInteractions
    {
        internal static WUXC.ToolTip CreateTooltip(out WUXC.TextBlock title, out WUXC.TextBlock detail)
        {
            title = new WUXC.TextBlock
            {
                FontSize = DetailKit.StatsFontSize,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            };
            detail = new WUXC.TextBlock
            {
                FontSize = FluentStyle.CaptionSize,
                Foreground = DetailKit.SecondaryText(),
                TextWrapping = TextWrapping.Wrap,
            };
            var content = new WUXC.StackPanel { Spacing = 2 };
            content.Children.Add(title);
            content.Children.Add(detail);
            var border = new WUXC.Border
            {
                Padding = new Thickness(8, 5, 8, 5),
                CornerRadius = new CornerRadius(FluentStyle.MiniRadius),
                BorderThickness = new Thickness(1),
                BorderBrush = FluentStyle.CardStroke(),
                Background = FluentStyle.CardFill(),
                MaxWidth = 380,
                Child = content,
            };
            return new WUXC.ToolTip { Content = border };
        }

        internal static void UpdateTooltip(WUXC.TextBlock title, WUXC.TextBlock detail, ProcessInfo process)
        {
            if (title == null || detail == null || process == null)
                return;

            string path = string.IsNullOrEmpty(process.ExePath)
                ? Loc.T("detail.process-tip.no-info")
                : process.ExePath;

            ServiceHostInfo host = process.ServiceHost;
            if (host != null && host.Services != null && host.Services.Count > 0)
            {
                if (!host.IsGroup)
                {
                    ServiceRef service = host.Services[0];
                    title.Text = string.IsNullOrEmpty(service.DisplayName) || service.DisplayName == service.Name
                        ? service.Name
                        : service.DisplayName + " (" + service.Name + ")";
                    string description = ServiceControlManager.GetServiceDescription(service.Name);
                    detail.Text = string.IsNullOrEmpty(description) ? path : description;
                }
                else
                {
                    title.Text = string.IsNullOrEmpty(host.GroupName)
                        ? string.Format(Loc.T("detail.process-tip.service-group"), host.Services.Count)
                        : string.Format(Loc.T("detail.process-tip.service-group-host"), host.GroupName, host.Services.Count);
                    var names = new List<string>();
                    foreach (ServiceRef service in host.Services)
                        names.Add(string.IsNullOrEmpty(service.DisplayName) ? service.Name : service.DisplayName);
                    detail.Text = string.Join("、", names);
                }
                title.Visibility = Visibility.Visible;
                detail.Visibility = Visibility.Visible;
                return;
            }

            string fileDescription = FileDescriptionResolver.Resolve(process.ExePath);
            title.Text = fileDescription ?? string.Empty;
            title.Visibility = string.IsNullOrEmpty(fileDescription) ? Visibility.Collapsed : Visibility.Visible;
            detail.Text = path;
            detail.Visibility = Visibility.Visible;
        }

        internal static void AttachKillMenu(FrameworkElement row, Func<ProcessInfo> getProcess)
        {
            if (row == null || getProcess == null)
                return;

            row.RightTapped += (sender, args) =>
            {
                ProcessInfo process = getProcess();
                if (process == null)
                    return;

                List<int> targets = ResolveTargets(process);
                if (targets == null || targets.Count == 0)
                    return;

                var flyout = new WUXC.MenuFlyout();
                string title = targets.Count > 1
                    ? string.Format(Loc.T("menu.kill-process-many"), process.Name, targets.Count)
                    : string.Format(Loc.T("menu.kill-process"), process.Name);
                var item = new WUXC.MenuFlyoutItem
                {
                    Text = title,
                    Icon = FluentStyle.Icon("\uE8BB", 12),
                };
                flyout.Items.Add(item);
                item.Click += async (s, e) => await ConfirmAndKillAsync(row, process, targets);

                try
                {
                    flyout.ShowAt(row, args.GetPosition(row));
                    args.Handled = true;
                }
                catch (Exception ex)
                {
                    Logger.Warn("開啟處理序右鍵選單失敗", ex);
                }
            };
        }

        private static async System.Threading.Tasks.Task ConfirmAndKillAsync(
            FrameworkElement owner, ProcessInfo process, List<int> targets)
        {
            if (owner?.XamlRoot == null || targets == null || targets.Count == 0)
                return;

            string pidText = "PID " + string.Join(", ", targets);
            string note = process.ServiceHost != null
                ? string.Format(Loc.T("dialog.kill.note-svchost"), pidText)
                : string.Format(Loc.T("dialog.kill.note-normal"), pidText);
            string title = targets.Count > 1
                ? string.Format(Loc.T("dialog.kill.confirm-many"), process.Name, targets.Count)
                : string.Format(Loc.T("dialog.kill.confirm-one"), process.Name);

            var detail = new WUXC.TextBlock
            {
                Text = note,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 380,
            };
            var dialog = new WUXC.ContentDialog
            {
                XamlRoot = owner.XamlRoot,
                Title = title,
                Content = detail,
                PrimaryButtonText = Loc.T("dialog.kill.confirm"),
                CloseButtonText = Loc.T("common.cancel"),
                DefaultButton = WUXC.ContentDialogButton.Close,
            };

            WUXC.ContentDialogResult result;
            try
            {
                result = await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                Logger.Warn("顯示結束處理序確認視窗失敗", ex);
                return;
            }
            if (result != WUXC.ContentDialogResult.Primary)
                return;

            int ok = 0;
            int fail = 0;
            int firstError = 0;
            foreach (int pid in targets)
            {
                IntPtr handle = SystemInfo.OpenProcess(SystemInfo.PROCESS_TERMINATE, false, (uint)pid);
                if (handle == IntPtr.Zero)
                {
                    fail++;
                    if (firstError == 0) firstError = Marshal.GetLastWin32Error();
                    continue;
                }

                try
                {
                    if (SystemInfo.TerminateProcess(handle, 1))
                        ok++;
                    else
                    {
                        fail++;
                        if (firstError == 0) firstError = Marshal.GetLastWin32Error();
                    }
                }
                finally
                {
                    SystemInfo.CloseHandle(handle);
                }
            }

            string processId = process.Name + " (PID " + string.Join(",", targets) + ")";
            if (fail == 0)
            {
                Logger.Info("結束處理序 " + processId + "：成功（" + ok + " 個）");
                return;
            }

            Logger.Warn("結束處理序 " + processId + " 失敗：成功 " + ok + "/" + targets.Count + "，err=" + firstError);
            string message = ok > 0
                ? string.Format(Loc.T("dialog.kill.done"), ok, targets.Count)
                : Loc.T("dialog.kill.failed");
            string error = firstError == 5
                ? Loc.T("dialog.kill.error.access-denied")
                : firstError == 87
                    ? Loc.T("dialog.kill.error.gone")
                    : string.Format(Loc.T("dialog.kill.error.system"), firstError);

            var errorDialog = new WUXC.ContentDialog
            {
                XamlRoot = owner.XamlRoot,
                Title = message,
                Content = new WUXC.TextBlock { Text = error, TextWrapping = TextWrapping.Wrap, MaxWidth = 380 },
                CloseButtonText = Loc.T("common.close"),
                DefaultButton = WUXC.ContentDialogButton.Close,
            };
            try { await errorDialog.ShowAsync(); }
            catch (Exception ex) { Logger.Warn("顯示結束處理序結果失敗", ex); }
        }

        private static List<int> ResolveTargets(ProcessInfo process)
        {
            if (process.ViaClash)
                return ResolvePidsByPath(process.ExePath);

            if (process.Pids != null && process.Pids.Count > 0)
            {
                var members = new List<int>();
                foreach (int pid in process.Pids)
                    if (pid > 0 && !members.Contains(pid)) members.Add(pid);
                return members.Count > 0 ? members : null;
            }

            return process.Pid > 0 ? new List<int> { process.Pid } : null;
        }

        private static List<int> ResolvePidsByPath(string exePath)
        {
            if (string.IsNullOrEmpty(exePath))
                return null;

            try
            {
                var result = new List<int>();
                foreach (Process candidate in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exePath)))
                {
                    try
                    {
                        int pid = candidate.Id;
                        string imagePath = SystemInfo.QueryProcessImageFileName(pid);
                        if (string.Equals(imagePath, exePath, StringComparison.OrdinalIgnoreCase))
                            result.Add(pid);
                    }
                    finally
                    {
                        candidate.Dispose();
                    }
                }
                return result.Count > 0 ? result : null;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("detail-clash-process-resolve", "解析 Clash 處理序 PID 失敗", ex);
                return null;
            }
        }
    }
}
