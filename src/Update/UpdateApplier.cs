using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FluentMonitor
{
    /// <summary>
    /// Detached in-app update applier (<c>--apply-update</c>) and post-restart temp cleanup
    /// (<c>--cleanup-update</c>).
    ///
    /// <para>When <see cref="IsApplyMode"/> is true, the staged copy of FluentMonitor.exe runs
    /// this BEFORE <see cref="Logger.Init"/>, <see cref="CrashReporter"/>, elevation gating, or the
    /// single-instance mutex: it waits for the old process to exit so every binary lock clears,
    /// backs up replaced files for rollback, copies the staged payload while strictly preserving
    /// user data (<c>settings.yaml</c>, <c>logs/</c>, <c>history/</c>), and launches the updated
    /// executable (which inherits elevation without a UAC prompt).</para>
    /// </summary>
    internal static class UpdateApplier
    {
        internal const string ApplyArg = "--apply-update";
        internal const string CleanupArg = "--cleanup-update";

        private const int WaitParentTimeoutMs = 30_000;
        private const int WaitSiblingTimeoutMs = 5_000;
        private const int CopyMaxAttempts = 15;
        private const int CopyRetryDelayMs = 300;
        private const int CleanupInitialDelayMs = 2_000;
        private const int CleanupMaxAttempts = 6;
        private const int CleanupRetryDelayMs = 1_000;

        // Top-level files and directories in the install folder that belong to the user or runtime
        // state and MUST NEVER be overwritten or removed by an update.
        private static readonly HashSet<string> ProtectedTopLevelNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "settings.yaml",
            "settings.yaml.tmp",
            "settings.yaml.bad",
            "shutdown.sentinel",
            "command.request",
            "memory-trace.flag",
            "memory-bench.flag",
            "build-info.txt",
            "logs",
            "history",
            "cache",
        };

        internal static string StagingRootBase =>
            Path.Combine(Path.GetTempPath(), "FluentMonitor-Update");

        internal static bool IsApplyMode(string[] args)
        {
            if (args == null) return false;
            foreach (string raw in args)
            {
                if (string.Equals(raw?.Trim(), ApplyArg, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        internal static string ParseCleanupPath(string[] args)
        {
            if (args == null) return null;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i]?.Trim(), CleanupArg, StringComparison.OrdinalIgnoreCase))
                {
                    string next = args[i + 1]?.Trim();
                    return string.IsNullOrEmpty(next) ? null : next;
                }
            }
            return null;
        }

        internal static int Run(string[] args)
        {
            if (!TryParseApplyArgs(args, out int parentPid, out string sourceDir, out string targetDir, out string cleanupDir))
            {
                return 1;
            }

            try
            {
                sourceDir = Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                targetDir = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception ex)
            {
                LogToTarget(targetDir, "ERROR", "应用更新参数路径无效", ex);
                return 1;
            }

            if (string.Equals(sourceDir, targetDir, StringComparison.OrdinalIgnoreCase))
            {
                LogToTarget(targetDir, "ERROR", "应用更新失败：源目录与目标目录相同");
                return 1;
            }

            string sourceExe = Path.Combine(sourceDir, "FluentMonitor.exe");
            if (!Directory.Exists(sourceDir) || !File.Exists(sourceExe))
            {
                LogToTarget(targetDir, "ERROR", $"应用更新失败：暂存目录缺少主程序：{sourceDir}");
                return 1;
            }

            Directory.CreateDirectory(targetDir);
            LogToTarget(targetDir, "INFO", $"更新助手已启动：parentPid={parentPid} source={sourceDir} target={targetDir}");

            if (!WaitForParentExit(parentPid, WaitParentTimeoutMs, targetDir))
            {
                LogToTarget(targetDir, "ERROR", "等待旧实例退出超时，放弃覆盖安装以防损坏文件");
                return 1;
            }

            string targetExe = Path.Combine(targetDir, "FluentMonitor.exe");
            WaitForTargetProcessesExit(targetExe, WaitSiblingTimeoutMs);
            Thread.Sleep(350);

            string backupBase = string.IsNullOrEmpty(cleanupDir) ? StagingRootBase : cleanupDir;
            string backupDir = Path.Combine(backupBase, "backup-" + Guid.NewGuid().ToString("N"));
            var applied = new List<(string TargetFile, string BackupFile, bool ExistedBefore)>();

            try
            {
                foreach (string srcFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(sourceDir, srcFile);
                    string topLevel = FirstSegment(rel);
                    if (ProtectedTopLevelNames.Contains(topLevel)) continue;

                    string dstFile = Path.Combine(targetDir, rel);
                    string dstParent = Path.GetDirectoryName(dstFile);
                    if (!string.IsNullOrEmpty(dstParent)) Directory.CreateDirectory(dstParent);

                    if (File.Exists(dstFile))
                    {
                        string backupFile = Path.Combine(backupDir, rel);
                        string backupParent = Path.GetDirectoryName(backupFile);
                        if (!string.IsNullOrEmpty(backupParent)) Directory.CreateDirectory(backupParent);
                        RetryIo(() => File.Copy(dstFile, backupFile, overwrite: true));
                        applied.Add((dstFile, backupFile, true));
                    }
                    else
                    {
                        applied.Add((dstFile, null, false));
                    }

                    RetryIo(() => File.Copy(srcFile, dstFile, overwrite: true));
                }
            }
            catch (Exception ex)
            {
                LogToTarget(targetDir, "ERROR", "复制更新文件失败，开始回滚", ex);
                Rollback(applied, targetDir);
                TryLaunchRestored(targetExe, targetDir, cleanupDir);
                return 1;
            }

            LogToTarget(targetDir, "INFO", "应用更新完成，启动新版本");
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = targetExe,
                    UseShellExecute = false,
                    WorkingDirectory = targetDir,
                };
                if (!string.IsNullOrEmpty(cleanupDir))
                {
                    psi.ArgumentList.Add(CleanupArg);
                    psi.ArgumentList.Add(cleanupDir);
                }
                Process.Start(psi);
                return 0;
            }
            catch (Exception ex)
            {
                LogToTarget(targetDir, "ERROR", "启动新版本失败", ex);
                return 1;
            }
        }

        internal static void ScheduleCleanupFromArgs(string[] args)
        {
            string cleanupPath = ParseCleanupPath(args);
            Task.Run(async () =>
            {
                if (!string.IsNullOrEmpty(cleanupPath))
                {
                    if (IsSafeStagingSubdir(cleanupPath))
                    {
                        await Task.Delay(CleanupInitialDelayMs).ConfigureAwait(false);
                        for (int attempt = 0; attempt < CleanupMaxAttempts; attempt++)
                        {
                            try
                            {
                                if (Directory.Exists(cleanupPath))
                                    Directory.Delete(cleanupPath, recursive: true);
                                break;
                            }
                            catch
                            {
                                if (attempt + 1 < CleanupMaxAttempts)
                                    await Task.Delay(CleanupRetryDelayMs).ConfigureAwait(false);
                            }
                        }
                    }
                    else
                    {
                        Logger.Warn($"忽略非暂存目录的更新清理路径：{cleanupPath}");
                    }
                }

                SweepExpiredStagingDirs();
            });
        }

        internal static bool IsSafeStagingSubdir(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                string baseDir = Path.GetFullPath(StagingRootBase)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                string full = Path.GetFullPath(path)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return full.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static void SweepExpiredStagingDirs()
        {
            try
            {
                if (!Directory.Exists(StagingRootBase)) return;
                DateTime cutoff = DateTime.UtcNow.AddHours(-24);
                foreach (string dir in Directory.EnumerateDirectories(StagingRootBase))
                {
                    try
                    {
                        if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                            Directory.Delete(dir, recursive: true);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static bool TryParseApplyArgs(string[] args, out int parentPid, out string sourceDir, out string targetDir, out string cleanupDir)
        {
            parentPid = 0;
            sourceDir = null;
            targetDir = null;
            cleanupDir = null;
            if (args == null) return false;

            for (int i = 0; i < args.Length; i++)
            {
                string key = args[i]?.Trim();
                if (string.Equals(key, "--pid", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out parentPid);
                }
                else if (string.Equals(key, "--source", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    sourceDir = args[++i];
                }
                else if (string.Equals(key, "--target", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    targetDir = args[++i];
                }
                else if (string.Equals(key, "--cleanup", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    cleanupDir = args[++i];
                }
            }

            return !string.IsNullOrWhiteSpace(sourceDir) && !string.IsNullOrWhiteSpace(targetDir);
        }

        private static bool WaitForParentExit(int pid, int timeoutMs, string targetDir)
        {
            if (pid <= 0 || pid == Environment.ProcessId) return true;
            try
            {
                using Process parent = Process.GetProcessById(pid);
                return parent.WaitForExit(timeoutMs);
            }
            catch (ArgumentException)
            {
                return true;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
            catch (Exception ex)
            {
                LogToTarget(targetDir, "WARN", $"等待旧进程 pid={pid} 时发生异常，继续检查文件锁", ex);
                return true;
            }
        }

        private static void WaitForTargetProcessesExit(string targetExe, int timeoutMs)
        {
            int selfPid = Environment.ProcessId;
            try
            {
                foreach (Process proc in Process.GetProcessesByName("FluentMonitor"))
                {
                    try
                    {
                        if (proc.Id == selfPid) continue;
                        string path = null;
                        try { path = proc.MainModule?.FileName; } catch { }
                        if (!string.IsNullOrEmpty(path) &&
                            string.Equals(Path.GetFullPath(path), targetExe, StringComparison.OrdinalIgnoreCase))
                        {
                            proc.WaitForExit(timeoutMs);
                        }
                    }
                    catch { }
                    finally
                    {
                        proc.Dispose();
                    }
                }
            }
            catch { }
        }

        private static void Rollback(List<(string TargetFile, string BackupFile, bool ExistedBefore)> applied, string targetDir)
        {
            for (int i = applied.Count - 1; i >= 0; i--)
            {
                var (targetFile, backupFile, existedBefore) = applied[i];
                try
                {
                    if (existedBefore && !string.IsNullOrEmpty(backupFile) && File.Exists(backupFile))
                    {
                        RetryIo(() => File.Copy(backupFile, targetFile, overwrite: true));
                    }
                    else if (!existedBefore && File.Exists(targetFile))
                    {
                        RetryIo(() => File.Delete(targetFile));
                    }
                }
                catch (Exception ex)
                {
                    LogToTarget(targetDir, "ERROR", $"回滚文件失败：{targetFile}", ex);
                }
            }
        }

        private static void TryLaunchRestored(string targetExe, string targetDir, string cleanupDir)
        {
            try
            {
                if (!File.Exists(targetExe)) return;
                var psi = new ProcessStartInfo
                {
                    FileName = targetExe,
                    UseShellExecute = false,
                    WorkingDirectory = targetDir,
                };
                if (!string.IsNullOrEmpty(cleanupDir))
                {
                    psi.ArgumentList.Add(CleanupArg);
                    psi.ArgumentList.Add(cleanupDir);
                }
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                LogToTarget(targetDir, "ERROR", "回滚后重启原程序失败", ex);
            }
        }

        private static string FirstSegment(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath)) return string.Empty;
            int sep = relativePath.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
            return sep < 0 ? relativePath : relativePath.Substring(0, sep);
        }

        private static void RetryIo(Action action)
        {
            for (int attempt = 0; attempt < CopyMaxAttempts; attempt++)
            {
                try
                {
                    action();
                    return;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt + 1 < CopyMaxAttempts)
                {
                    Thread.Sleep(CopyRetryDelayMs);
                }
            }
        }

        private static void LogToTarget(string targetDir, string level, string message, Exception ex = null)
        {
            if (string.IsNullOrWhiteSpace(targetDir)) return;
            try
            {
                string logDir = Path.Combine(targetDir, "logs");
                Directory.CreateDirectory(logDir);
                string logFile = Path.Combine(logDir, $"FluentMonitor-{DateTime.Today:yyyy-MM-dd}.log");
                string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level.PadRight(5)}] [Updater] {message}";
                if (ex != null) line += Environment.NewLine + ex;
                File.AppendAllText(logFile, line + Environment.NewLine);
            }
            catch
            {
            }
        }
    }
}
