using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FluentMonitor
{
    internal enum UpdatePhase
    {
        Idle,
        Checking,
        UpToDate,
        Available,
        Downloading,
        Verifying,
        Extracting,
        Restarting,
        Failed,
    }

    internal sealed class UpdateReleaseInfo
    {
        public string Version { get; init; }
        public string TagName { get; init; }
        public string ReleaseNotes { get; init; }
        public string ReleasePageUrl { get; init; }
        public string ZipUrl { get; init; }
        public string ZipName { get; init; }
        public long ZipSizeBytes { get; init; }
        public string Sha256Url { get; init; }
        public string Sha256Name { get; init; }

        public bool CanAutoInstall => !string.IsNullOrEmpty(ZipUrl) && !string.IsNullOrEmpty(Sha256Url);
    }

    internal sealed class UpdateSnapshot
    {
        public UpdatePhase Phase { get; init; }
        public UpdateReleaseInfo Release { get; init; }
        public double Progress { get; init; }
        public long BytesDownloaded { get; init; }
        public long TotalBytes { get; init; }
        public string StatusMessage { get; init; }

        public bool IsBusy =>
            Phase == UpdatePhase.Checking ||
            Phase == UpdatePhase.Downloading ||
            Phase == UpdatePhase.Verifying ||
            Phase == UpdatePhase.Extracting ||
            Phase == UpdatePhase.Restarting;

        public static UpdateSnapshot Idle() => new UpdateSnapshot
        {
            Phase = UpdatePhase.Idle,
            Progress = -1,
            StatusMessage = Loc.T("settings.about.update.idle"),
        };
    }

    /// <summary>
    /// On-demand GitHub Releases updater (<c>BloodMoon912/FluentMonitor</c>).
    /// Keeps zero resident network resources when idle: each check or download constructs a
    /// short-lived <see cref="HttpClient"/> inside a <c>using</c> block and disposes it right away.
    /// </summary>
    internal sealed class AppUpdater : IDisposable
    {
        internal const string LatestReleaseApiUrl =
            "https://api.github.com/repos/BloodMoon912/FluentMonitor/releases/latest";
        internal const string FallbackReleasesUrl =
            "https://github.com/BloodMoon912/FluentMonitor/releases/latest";

        private const int StartupDelayMs = 15_000;
        private const int CheckTimeoutSeconds = 15;
        private const int DownloadTimeoutMinutes = 10;
        private const int DownloadBufferBytes = 65_536;
        private const long ProgressReportIntervalMs = 100;

        private readonly object _sync = new object();
        private readonly CancellationTokenSource _lifetimeCts = new CancellationTokenSource();
        private CancellationTokenSource _downloadCts;
        private UpdateSnapshot _snapshot = UpdateSnapshot.Idle();
        private bool _disposed;

        internal event Action<UpdateSnapshot> StateChanged;

        internal UpdateSnapshot Snapshot
        {
            get { lock (_sync) return _snapshot; }
        }

        internal void ScheduleStartupCheck()
        {
            CancellationToken token;
            lock (_sync)
            {
                if (_disposed) return;
                token = _lifetimeCts.Token;
            }

            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(StartupDelayMs, token).ConfigureAwait(false);
                    await CheckAsync(isAutoCheck: true, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Debug($"启动自动检查更新异常：{ex.Message}");
                }
            });
        }

        internal void CheckNow()
        {
            CancellationToken token;
            lock (_sync)
            {
                if (_disposed || _snapshot.IsBusy) return;
                token = _lifetimeCts.Token;
                SetSnapshotLocked(new UpdateSnapshot
                {
                    Phase = UpdatePhase.Checking,
                    Release = _snapshot.Release,
                    Progress = -1,
                    StatusMessage = Loc.T("settings.about.update.checking"),
                });
            }

            Task.Run(() => CheckAsync(isAutoCheck: false, token));
        }

        internal void CancelDownload()
        {
            lock (_sync)
            {
                try { _downloadCts?.Cancel(); }
                catch { }
            }
        }

        internal void ReportApplyFailure(string detail)
        {
            lock (_sync)
            {
                if (_disposed) return;
                SetSnapshotLocked(new UpdateSnapshot
                {
                    Phase = UpdatePhase.Failed,
                    Release = _snapshot.Release,
                    Progress = -1,
                    StatusMessage = string.IsNullOrWhiteSpace(detail)
                        ? Loc.T("settings.about.update.err.download")
                        : Loc.F("settings.about.update.err.download", detail),
                });
            }
        }

        internal void StartDownloadAndInstall(Action<string, string, string> onReadyToApply)
        {
            if (onReadyToApply == null) return;

            UpdateReleaseInfo release;
            CancellationTokenSource downloadCts;
            lock (_sync)
            {
                if (_disposed || _snapshot.IsBusy) return;
                release = _snapshot.Release;
                if (release == null || !release.CanAutoInstall) return;

                _downloadCts?.Dispose();
                _downloadCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
                downloadCts = _downloadCts;

                SetSnapshotLocked(new UpdateSnapshot
                {
                    Phase = UpdatePhase.Downloading,
                    Release = release,
                    Progress = release.ZipSizeBytes > 0 ? 0.0 : -1.0,
                    BytesDownloaded = 0,
                    TotalBytes = release.ZipSizeBytes,
                    StatusMessage = release.ZipSizeBytes > 0
                        ? Loc.F("settings.about.update.downloading", "0 MB", FormatBytes(release.ZipSizeBytes))
                        : Loc.F("settings.about.update.downloading-unknown", "0 MB"),
                });
            }

            Task.Run(() => DownloadAndStageAsync(release, downloadCts, onReadyToApply));
        }

        private async Task CheckAsync(bool isAutoCheck, CancellationToken ct)
        {
            UpdateReleaseInfo previousRelease;
            lock (_sync)
            {
                if (_disposed) return;
                previousRelease = _snapshot.Release;
                if (isAutoCheck && _snapshot.IsBusy) return;
                if (isAutoCheck)
                {
                    // Auto check stays silent in the background unless an update is actually found.
                    Logger.Info("开始启动自动检查更新");
                }
            }

            try
            {
                using var client = CreateClient(TimeSpan.FromSeconds(CheckTimeoutSeconds));
                using HttpResponseMessage resp = await client.GetAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    string message = resp.StatusCode == HttpStatusCode.Forbidden || (int)resp.StatusCode == 429
                        ? Loc.T("settings.about.update.err.rate-limit")
                        : Loc.T("settings.about.update.err.network");
                    if (isAutoCheck)
                    {
                        Logger.Info($"启动自动检查更新未完成：HTTP {(int)resp.StatusCode}");
                        return;
                    }
                    PublishSnapshot(new UpdateSnapshot
                    {
                        Phase = UpdatePhase.Failed,
                        Release = previousRelease,
                        Progress = -1,
                        StatusMessage = message,
                    });
                    return;
                }

                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!TryParseLatestRelease(json, out UpdateReleaseInfo release))
                {
                    if (isAutoCheck)
                    {
                        Logger.Info("启动自动检查更新：最新 Release 数据不可解析");
                        return;
                    }
                    PublishSnapshot(new UpdateSnapshot
                    {
                        Phase = UpdatePhase.Failed,
                        Release = previousRelease,
                        Progress = -1,
                        StatusMessage = Loc.T("settings.about.update.err.network"),
                    });
                    return;
                }

                int cmp = CompareVersions(release.Version, VersionInfo.Current);
                if (cmp > 0)
                {
                    string status = !release.CanAutoInstall
                        ? Loc.F("settings.about.update.no-asset", release.Version)
                        : release.ZipSizeBytes > 0
                            ? Loc.F("settings.about.update.available-size", release.Version, FormatBytes(release.ZipSizeBytes))
                            : Loc.F("settings.about.update.available", release.Version);
                    Logger.Info($"发现可用更新：{release.TagName}（当前 {VersionInfo.Current}，可自动安装={release.CanAutoInstall}）");
                    PublishSnapshot(new UpdateSnapshot
                    {
                        Phase = UpdatePhase.Available,
                        Release = release,
                        Progress = -1,
                        StatusMessage = status,
                    });
                }
                else
                {
                    Logger.Info($"检查更新完成：已是最新版本 {VersionInfo.Current}（远端 {release.TagName}）");
                    if (!isAutoCheck)
                    {
                        PublishSnapshot(new UpdateSnapshot
                        {
                            Phase = UpdatePhase.UpToDate,
                            Release = null,
                            Progress = -1,
                            StatusMessage = Loc.F("settings.about.update.up-to-date", VersionInfo.Current),
                        });
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (!isAutoCheck)
                {
                    PublishSnapshot(UpdateSnapshot.Idle());
                }
            }
            catch (Exception ex)
            {
                if (isAutoCheck)
                {
                    Logger.Debug($"启动自动检查更新失败（已忽略）：{ex.Message}");
                    return;
                }
                Logger.Warn("手动检查更新失败", ex);
                PublishSnapshot(new UpdateSnapshot
                {
                    Phase = UpdatePhase.Failed,
                    Release = previousRelease,
                    Progress = -1,
                    StatusMessage = Loc.T("settings.about.update.err.network"),
                });
            }
        }

        private async Task DownloadAndStageAsync(
            UpdateReleaseInfo release,
            CancellationTokenSource downloadCts,
            Action<string, string, string> onReadyToApply)
        {
            string stagingRoot = Path.Combine(UpdateApplier.StagingRootBase, Guid.NewGuid().ToString("N"));
            CancellationToken ct = downloadCts.Token;

            try
            {
                if (!IsTrustedGitHubHttpsUrl(release.ZipUrl) || !IsTrustedGitHubHttpsUrl(release.Sha256Url))
                {
                    throw new InvalidOperationException(Loc.T("settings.about.update.err.package"));
                }

                Directory.CreateDirectory(stagingRoot);
                string zipPath = Path.Combine(stagingRoot, "package.zip");
                string payloadDir = Path.Combine(stagingRoot, "payload");

                using var client = CreateClient(TimeSpan.FromMinutes(DownloadTimeoutMinutes));

                // 1. Download SHA-256 manifest first.
                string shaText = await client.GetStringAsync(release.Sha256Url, ct).ConfigureAwait(false);
                if (!TryParseSha256(shaText, out string expectedSha256))
                {
                    throw new InvalidDataException(Loc.T("settings.about.update.err.checksum"));
                }

                // 2. Stream-download the zip archive with throttled progress reporting.
                using (HttpResponseMessage resp = await client.GetAsync(release.ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    long totalBytes = resp.Content.Headers.ContentLength ?? release.ZipSizeBytes;
                    if (totalBytes < 0) totalBytes = 0;

                    using Stream remote = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var local = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, DownloadBufferBytes, useAsync: true);

                    byte[] buffer = new byte[DownloadBufferBytes];
                    long downloaded = 0;
                    var sw = Stopwatch.StartNew();
                    long lastReportMs = -ProgressReportIntervalMs;
                    int read;
                    while ((read = await remote.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        await local.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                        downloaded += read;

                        if (sw.ElapsedMilliseconds - lastReportMs >= ProgressReportIntervalMs)
                        {
                            lastReportMs = sw.ElapsedMilliseconds;
                            double progress = totalBytes > 0 ? Math.Min(1.0, (double)downloaded / totalBytes) : -1.0;
                            string msg = totalBytes > 0
                                ? Loc.F("settings.about.update.downloading", FormatBytes(downloaded), FormatBytes(totalBytes))
                                : Loc.F("settings.about.update.downloading-unknown", FormatBytes(downloaded));
                            PublishSnapshot(new UpdateSnapshot
                            {
                                Phase = UpdatePhase.Downloading,
                                Release = release,
                                Progress = progress,
                                BytesDownloaded = downloaded,
                                TotalBytes = totalBytes,
                                StatusMessage = msg,
                            });
                        }
                    }
                    await local.FlushAsync(ct).ConfigureAwait(false);
                }

                // 3. Verify zip SHA-256.
                PublishSnapshot(new UpdateSnapshot
                {
                    Phase = UpdatePhase.Verifying,
                    Release = release,
                    Progress = -1,
                    StatusMessage = Loc.T("settings.about.update.verifying"),
                });

                string actualZipSha256 = ComputeFileSha256Hex(zipPath);
                if (!string.Equals(actualZipSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(Loc.T("settings.about.update.err.checksum"));
                }

                // 4. Extract safely (zip-slip guarded).
                PublishSnapshot(new UpdateSnapshot
                {
                    Phase = UpdatePhase.Extracting,
                    Release = release,
                    Progress = -1,
                    StatusMessage = Loc.T("settings.about.update.extracting"),
                });

                ExtractZipSafely(zipPath, payloadDir, ct);
                try { File.Delete(zipPath); } catch { }

                string sourceDir = ResolvePayloadRoot(payloadDir);
                if (string.IsNullOrEmpty(sourceDir))
                {
                    throw new InvalidDataException(Loc.T("settings.about.update.err.package"));
                }

                // Verify extracted FluentMonitor.exe against bundled FluentMonitor.exe.sha256 if present.
                string exeShaFile = Path.Combine(sourceDir, "FluentMonitor.exe.sha256");
                if (File.Exists(exeShaFile))
                {
                    string exeShaText = File.ReadAllText(exeShaFile);
                    if (!TryParseSha256(exeShaText, out string expectedExeSha) ||
                        !string.Equals(ComputeFileSha256Hex(Path.Combine(sourceDir, "FluentMonitor.exe")), expectedExeSha, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(Loc.T("settings.about.update.err.checksum"));
                    }
                }

                // 5. Hand off to App on the UI thread to spawn --apply-update and shut down cleanly.
                PublishSnapshot(new UpdateSnapshot
                {
                    Phase = UpdatePhase.Restarting,
                    Release = release,
                    Progress = -1,
                    StatusMessage = Loc.T("settings.about.update.restarting"),
                });

                onReadyToApply(sourceDir, stagingRoot, release.Version);
            }
            catch (OperationCanceledException)
            {
                TryDeleteDirectory(stagingRoot);
                if (!_disposed)
                {
                    PublishSnapshot(new UpdateSnapshot
                    {
                        Phase = UpdatePhase.Available,
                        Release = release,
                        Progress = -1,
                        StatusMessage = Loc.T("settings.about.update.cancelled"),
                    });
                }
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(stagingRoot);
                Logger.Error("下载或校验更新失败", ex);
                if (!_disposed)
                {
                    string reason = ex is InvalidDataException || ex is InvalidOperationException
                        ? ex.Message
                        : Loc.F("settings.about.update.err.download", ex.Message);
                    PublishSnapshot(new UpdateSnapshot
                    {
                        Phase = UpdatePhase.Failed,
                        Release = release,
                        Progress = -1,
                        StatusMessage = reason,
                    });
                }
            }
            finally
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_downloadCts, downloadCts))
                        _downloadCts = null;
                }
                downloadCts.Dispose();
            }
        }

        private static HttpClient CreateClient(TimeSpan timeout)
        {
            var handler = new HttpClientHandler
            {
                UseProxy = true,
                AllowAutoRedirect = true,
            };
            var client = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = timeout,
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("FluentMonitor/" + VersionInfo.Current);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return client;
        }

        private static bool TryParseLatestRelease(string json, out UpdateReleaseInfo info)
        {
            info = null;
            if (string.IsNullOrWhiteSpace(json)) return false;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return false;
                if (root.TryGetProperty("draft", out JsonElement draft) && draft.ValueKind == JsonValueKind.True) return false;
                if (root.TryGetProperty("prerelease", out JsonElement pre) && pre.ValueKind == JsonValueKind.True) return false;

                string tag = root.TryGetProperty("tag_name", out JsonElement tagEl) ? tagEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(tag)) return false;

                string version = NormalizeVersionText(tag);
                if (string.IsNullOrEmpty(version)) return false;

                string htmlUrl = root.TryGetProperty("html_url", out JsonElement urlEl) ? urlEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(htmlUrl)) htmlUrl = FallbackReleasesUrl;

                string body = root.TryGetProperty("body", out JsonElement bodyEl) ? (bodyEl.GetString() ?? string.Empty).Trim() : string.Empty;

                string zipUrl = null;
                string zipName = null;
                long zipSize = 0;
                string shaUrl = null;
                string shaName = null;

                if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement asset in assets.EnumerateArray())
                    {
                        string name = asset.TryGetProperty("name", out JsonElement nameEl) ? nameEl.GetString() : null;
                        string dl = asset.TryGetProperty("browser_download_url", out JsonElement dlEl) ? dlEl.GetString() : null;
                        long size = asset.TryGetProperty("size", out JsonElement sizeEl) && sizeEl.TryGetInt64(out long s) ? s : 0;
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(dl)) continue;

                        if (name.EndsWith("-x64.zip", StringComparison.OrdinalIgnoreCase))
                        {
                            zipUrl = dl;
                            zipName = name;
                            zipSize = size;
                        }
                        else if (name.EndsWith("-x64.zip.sha256", StringComparison.OrdinalIgnoreCase))
                        {
                            shaUrl = dl;
                            shaName = name;
                        }
                    }

                    // Fallback if asset names differ slightly from "<prefix>-x64.zip"
                    if (zipUrl == null)
                    {
                        foreach (JsonElement asset in assets.EnumerateArray())
                        {
                            string name = asset.TryGetProperty("name", out JsonElement nameEl) ? nameEl.GetString() : null;
                            string dl = asset.TryGetProperty("browser_download_url", out JsonElement dlEl) ? dlEl.GetString() : null;
                            long size = asset.TryGetProperty("size", out JsonElement sizeEl) && sizeEl.TryGetInt64(out long s) ? s : 0;
                            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(dl)) continue;

                            if (zipUrl == null && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                            {
                                zipUrl = dl;
                                zipName = name;
                                zipSize = size;
                            }
                            else if (shaUrl == null && name.EndsWith(".zip.sha256", StringComparison.OrdinalIgnoreCase))
                            {
                                shaUrl = dl;
                                shaName = name;
                            }
                        }
                    }
                }

                info = new UpdateReleaseInfo
                {
                    Version = version,
                    TagName = tag,
                    ReleaseNotes = body,
                    ReleasePageUrl = htmlUrl,
                    ZipUrl = zipUrl,
                    ZipName = zipName,
                    ZipSizeBytes = zipSize,
                    Sha256Url = shaUrl,
                    Sha256Name = shaName,
                };
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsTrustedGitHubHttpsUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri)) return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
            string host = uri.Host;
            return string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        }

        internal static string NormalizeVersionText(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            return s.Trim();
        }

        /// <summary>
        /// Compares version strings with optional post-'-' suffixes (e.g. "26.12.22-FixUI" vs
        /// "26.12.22" -> +1, "26.12.23" vs "26.12.22-FixUI" -> +1).
        /// Numeric cores are compared first; when equal, the legacy branding suffix "-BM" is
        /// treated as empty while meaningful release suffixes (e.g. "-FixUI") compare as newer
        /// than a bare numeric release of the same core. Returns 0 if either string cannot be parsed.
        /// </summary>
        internal static int CompareVersions(string candidate, string current)
        {
            if (!TryParseVersionParts(candidate, out int[] a, out string suffixA)
                || !TryParseVersionParts(current, out int[] b, out string suffixB))
            {
                return 0;
            }

            for (int i = 0; i < 4; i++)
            {
                if (a[i] != b[i]) return a[i].CompareTo(b[i]);
            }

            bool hasA = suffixA.Length > 0;
            bool hasB = suffixB.Length > 0;
            if (hasA == hasB)
            {
                return hasA ? string.Compare(suffixA, suffixB, StringComparison.OrdinalIgnoreCase) : 0;
            }

            return hasA ? 1 : -1;
        }

        private static bool TryParseVersionParts(string raw, out int[] parts, out string suffix)
        {
            parts = new int[4];
            suffix = string.Empty;
            string s = NormalizeVersionText(raw);
            if (s.Length == 0) return false;

            int plus = s.IndexOf('+');
            if (plus >= 0) s = s.Substring(0, plus);

            int dash = s.IndexOf('-');
            if (dash >= 0)
            {
                string rawSuffix = s.Substring(dash + 1).Trim();
                // Keep legacy "-BM" branding suffix equivalent to no suffix.
                if (rawSuffix.Length > 0 && !string.Equals(rawSuffix, "BM", StringComparison.OrdinalIgnoreCase))
                {
                    suffix = rawSuffix;
                }
                s = s.Substring(0, dash);
            }

            string[] tokens = s.Split('.');
            if (tokens.Length < 2 || tokens.Length > 4) return false;
            for (int i = 0; i < tokens.Length; i++)
            {
                if (!int.TryParse(tokens[i], NumberStyles.None, CultureInfo.InvariantCulture, out int val) || val < 0)
                    return false;
                parts[i] = val;
            }
            return true;
        }

        internal static bool TryParseSha256(string content, out string hexHash)
        {
            hexHash = null;
            if (string.IsNullOrWhiteSpace(content)) return false;
            string trimmed = content.Trim().TrimStart('\uFEFF');
            int end = 0;
            while (end < trimmed.Length && !char.IsWhiteSpace(trimmed[end])) end++;
            if (end != 64) return false;

            for (int i = 0; i < 64; i++)
            {
                char c = trimmed[i];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex) return false;
            }

            hexHash = trimmed.Substring(0, 64).ToUpperInvariant();
            return true;
        }

        private static string ComputeFileSha256Hex(string filePath)
        {
            using FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, DownloadBufferBytes);
            using SHA256 sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(fs);
            return Convert.ToHexString(hash);
        }

        private static void ExtractZipSafely(string zipPath, string destinationDir, CancellationToken ct)
        {
            Directory.CreateDirectory(destinationDir);
            string destRoot = Path.GetFullPath(destinationDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            using ZipArchive archive = ZipFile.OpenRead(zipPath);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                string fullDest = Path.GetFullPath(Path.Combine(destinationDir, entry.FullName));
                if (!fullDest.StartsWith(destRoot, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(Loc.T("settings.about.update.err.package"));
                }

                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(fullDest);
                    continue;
                }

                string parent = Path.GetDirectoryName(fullDest);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                entry.ExtractToFile(fullDest, overwrite: true);
            }
        }

        private static string ResolvePayloadRoot(string payloadDir)
        {
            if (File.Exists(Path.Combine(payloadDir, "FluentMonitor.exe")))
                return payloadDir;

            string[] subDirs = Directory.GetDirectories(payloadDir);
            if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "FluentMonitor.exe")))
                return subDirs[0];

            return null;
        }

        internal static string FormatBytes(long bytes)
        {
            if (bytes < 0) bytes = 0;
            if (bytes < 1024L * 1024L)
                return Math.Max(1.0, bytes / 1024.0).ToString("F0", CultureInfo.InvariantCulture) + " KB";
            return (bytes / 1048576.0).ToString("F1", CultureInfo.InvariantCulture) + " MB";
        }

        private static void TryDeleteDirectory(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch { }
        }

        private void PublishSnapshot(UpdateSnapshot next)
        {
            lock (_sync)
            {
                if (_disposed) return;
                SetSnapshotLocked(next);
            }
        }

        private void SetSnapshotLocked(UpdateSnapshot next)
        {
            _snapshot = next;
            Action<UpdateSnapshot> handler = StateChanged;
            if (handler == null) return;
            try { handler(next); }
            catch (Exception ex) { Logger.WarnOnce("updater-notify", "更新状态回调失败", ex); }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                try { _downloadCts?.Cancel(); } catch { }
                try { _lifetimeCts.Cancel(); } catch { }
                _downloadCts?.Dispose();
                _downloadCts = null;
                _lifetimeCts.Dispose();
            }
        }
    }
}
