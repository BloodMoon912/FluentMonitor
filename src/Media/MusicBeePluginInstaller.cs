using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace FluentMonitor
{
    /// <summary>
    /// MusicBee 橋接外掛（<c>mb_FluentMonitorBridge.dll</c>）一鍵偵測與安裝輔助。
    /// 優先從主程式輸出目錄 <c>plugins\</c> 讀取附帶 DLL，自動偵測常見 MusicBee 安裝與執行路徑；
    /// 若找不到預設路徑，由呼叫端提供資料夾選擇器讓使用者指定目錄。
    /// </summary>
    internal static class MusicBeePluginInstaller
    {
        public const string PluginFileName = "mb_FluentMonitorBridge.dll";

        public readonly struct InstallResult
        {
            public bool Ok { get; init; }
            public bool Cancelled { get; init; }
            public bool NeedsRestart { get; init; }
            public string TargetPath { get; init; }
            public string ErrorKey { get; init; }
            public string ErrorDetail { get; init; }
        }

        public static string FindBundledPluginDll()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDir, "plugins", PluginFileName),
                Path.Combine(baseDir, PluginFileName),
                // 開發環境回退：從 bin\<cfg>\net8.0-...\win-x64 往上尋找 tools\MusicBeeBridge\bin
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "tools", "MusicBeeBridge", "bin", "Release", "net48", PluginFileName)),
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "tools", "MusicBeeBridge", "bin", "Debug", "net48", PluginFileName)),
            };
            foreach (string path in candidates)
            {
                try
                {
                    if (File.Exists(path)) return path;
                }
                catch { }
            }
            return null;
        }

        public static string DetectMusicBeePluginsDir()
        {
            var candidates = new List<string>();

            // 1. 正在執行中的 MusicBee 進程目錄（免掃登錄檔，可攜版也能準確抓到）
            try
            {
                foreach (var p in Process.GetProcessesByName("MusicBee"))
                {
                    using (p)
                    {
                        try
                        {
                            string exe = p.MainModule?.FileName;
                            if (!string.IsNullOrEmpty(exe))
                            {
                                string dir = Path.GetDirectoryName(exe);
                                if (!string.IsNullOrEmpty(dir))
                                    candidates.Add(Path.Combine(dir, "Plugins"));
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }

            // 2. 常見安裝路徑與使用者設定目錄
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrEmpty(pf86)) candidates.Add(Path.Combine(pf86, "MusicBee", "Plugins"));
            if (!string.IsNullOrEmpty(pf64)) candidates.Add(Path.Combine(pf64, "MusicBee", "Plugins"));
            if (!string.IsNullOrEmpty(appData)) candidates.Add(Path.Combine(appData, "MusicBee", "Plugins"));

            // 3. Uninstall 登錄檔
            foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                foreach (string sub in new[]
                {
                    @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\MusicBee",
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MusicBee",
                })
                {
                    try
                    {
                        using var key = root.OpenSubKey(sub);
                        if (key?.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc))
                            candidates.Add(Path.Combine(loc.Trim(), "Plugins"));
                    }
                    catch { }
                }
            }

            foreach (string dir in candidates)
            {
                try
                {
                    if (Directory.Exists(dir)) return dir;
                    // 若只存在 MusicBee 根目錄（Plugins 尚未建立），也接受並自動建立
                    string parent = Path.GetDirectoryName(dir);
                    if (!string.IsNullOrEmpty(parent) && File.Exists(Path.Combine(parent, "MusicBee.exe")))
                        return dir;
                }
                catch { }
            }
            return null;
        }

        public static InstallResult InstallInteractive()
        {
            string sourceDll = FindBundledPluginDll();
            if (string.IsNullOrEmpty(sourceDll))
            {
                return new InstallResult
                {
                    Ok = false,
                    ErrorKey = "settings.media.musicbee.install.err-missing-dll",
                };
            }

            string targetDir = DetectMusicBeePluginsDir();
            if (string.IsNullOrEmpty(targetDir))
            {
                var dlg = new OpenFolderDialog
                {
                    Title = Loc.T("settings.media.musicbee.install.pick-title"),
                };
                if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FolderName))
                {
                    return new InstallResult { Ok = false, Cancelled = true };
                }

                string chosen = dlg.FolderName.Trim();
                // 若使用者選的是 MusicBee 主程式目錄，自動定位至其下的 Plugins 子資料夾
                if (File.Exists(Path.Combine(chosen, "MusicBee.exe"))
                    && !string.Equals(Path.GetFileName(chosen.TrimEnd('\\', '/')), "Plugins", StringComparison.OrdinalIgnoreCase))
                {
                    targetDir = Path.Combine(chosen, "Plugins");
                }
                else
                {
                    targetDir = chosen;
                }
            }

            try
            {
                Directory.CreateDirectory(targetDir);
                string destPath = Path.Combine(targetDir, PluginFileName);
                File.Copy(sourceDll, destPath, overwrite: true);
                bool running = IsMusicBeeRunning();
                Logger.Info($"MusicBee 橋接外掛已安裝至: {destPath} (MusicBee執行中={running})");
                return new InstallResult
                {
                    Ok = true,
                    NeedsRestart = running,
                    TargetPath = destPath,
                };
            }
            catch (IOException ioEx)
            {
                Logger.Warn($"複製 MusicBee 外掛失敗（可能檔案鎖定中）: {ioEx.Message}");
                return new InstallResult
                {
                    Ok = false,
                    ErrorKey = "settings.media.musicbee.install.err-locked",
                    ErrorDetail = ioEx.Message,
                };
            }
            catch (Exception ex)
            {
                Logger.Warn($"安裝 MusicBee 外掛失敗: {ex.Message}");
                return new InstallResult
                {
                    Ok = false,
                    ErrorKey = "settings.media.musicbee.install.err-generic",
                    ErrorDetail = ex.Message,
                };
            }
        }

        private static bool IsMusicBeeRunning()
        {
            try
            {
                var procs = Process.GetProcessesByName("MusicBee");
                bool any = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
                return any;
            }
            catch { return false; }
        }
    }
}
