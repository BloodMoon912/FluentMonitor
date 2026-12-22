using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FluentMonitor
{
    /// <summary>
    /// 工作列圖示分隔線控制器：
    /// <list type="bullet">
    /// <item>在 <c>cache\separators\</c> 管理惰性 <c>systray.exe</c> 捷徑與專屬 <c>PKEY_AppUserModel_ID</c>（含 <c>.FMSEP8F3.</c> 擁有權標記）。</item>
    /// <item>透過 <see cref="TaskbarSpacerClient"/> 驅動 <c>explorer.exe</c> 行程內原生 <c>IPinManagerInterop3</c> 進行釘選／取消釘選，以及 <c>Taskbar.TaskListButton</c> 窄寬、置中與無 Hover 樣式。</item>
    /// <item>僅透過設定頁與 FluentMonitor 右鍵選單增刪（不攔截工作列空白處中鍵）；正常退出時保留已釘選位置，關閉總開關時才自動取消釘選並清理檔案。</item>
    /// </list>
    /// </summary>
    internal sealed class TaskbarSeparatorController : IDisposable
    {
        private static readonly Guid ClsidShellLink = new Guid("00021401-0000-0000-C000-000000000046");
        private static readonly PROPERTYKEY PkeyAppUserModelId = new PROPERTYKEY
        {
            fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
            pid = 5,
        };

        private readonly TaskbarSpacerClient _tap;
        private readonly string _storageDir;
        private readonly SemaphoreSlim _opGate = new SemaphoreSlim(1, 1);
        private readonly object _cfgLock = new object();

        private TaskbarSeparatorConfig _config = new TaskbarSeparatorConfig();
        private TaskbarSeparatorIconBuilder.BuiltIconResult _currentIcon;
        private bool _disposed;

        /// <summary>當分隔線清單因新增／移除（含工作列分隔線右鍵移除）而異動時通知主程式持久化並刷新 UI。</summary>
        public event Action<TaskbarSeparatorConfig> ConfigChangedByAction;

        public TaskbarSeparatorConfig CurrentConfig
        {
            get { lock (_cfgLock) return _config; }
        }

        public TaskbarSeparatorController(TaskbarSpacerClient tap)
        {
            _tap = tap ?? throw new ArgumentNullException(nameof(tap));
            _storageDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cache", "separators");
            _tap.SeparatorRemoveRequested += OnTapRemoveRequested;
        }

        public void ApplyConfig(TaskbarSeparatorConfig config)
        {
            config ??= new TaskbarSeparatorConfig();
            TaskbarSeparatorConfig prev;
            lock (_cfgLock)
            {
                if (_disposed) return;
                prev = _config;
                _config = config;
            }

            _ = Task.Run(async () =>
            {
                await _opGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_disposed) return;
                    await ReconcileAsync(prev, config).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Warn($"同步工作列分隔線狀態失敗：{ex.Message}");
                }
                finally
                {
                    _opGate.Release();
                }
            });
        }

        public async Task<bool> AddSeparatorAsync()
        {
            await _opGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) return false;
                TaskbarSeparatorConfig cfg = CurrentConfig;
                if (!cfg.Enabled) return false;

                EnsureCurrentIcon(cfg);
                string stableId = GenerateStableId();
                string lnkPath = CreateSeparatorShortcut(stableId, _currentIcon);
                if (string.IsNullOrEmpty(lnkPath)) return false;

                int hr = await _tap.PinSeparatorAsync(lnkPath).ConfigureAwait(false);
                if (hr < 0)
                {
                    Logger.Warn($"工作列分隔線釘選失敗 (hr=0x{hr:X8})，請確認工作列 TAP 已連線");
                    TryDeleteFile(lnkPath);
                    return false;
                }

                var nextIds = new List<string>(cfg.SeparatorIds) { stableId };
                TaskbarSeparatorConfig next = cfg.With(s => s.SeparatorIds = nextIds);
                lock (_cfgLock) _config = next;
                Logger.Info($"已新增工作列分隔線：{stableId}（總數={next.SeparatorIds.Count}）");

                SchedulePostMutationRefresh();
                NotifyConfigChanged(next);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn($"新增工作列分隔線異常：{ex.Message}");
                return false;
            }
            finally
            {
                _opGate.Release();
            }
        }

        public async Task<bool> RemoveSeparatorAsync(string stableId)
        {
            if (!TaskbarSeparatorConfig.IsValidStableId(stableId)) return false;
            await _opGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) return false;
                TaskbarSeparatorConfig cfg = CurrentConfig;
                await UnpinAllShortcutsForStableIdAsync(stableId).ConfigureAwait(false);

                var nextIds = cfg.SeparatorIds
                    .Where(id => !string.Equals(id, stableId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                TaskbarSeparatorConfig next = cfg.With(s => s.SeparatorIds = nextIds.Count > 0 ? nextIds : null);
                lock (_cfgLock) _config = next;
                Logger.Info($"已移除工作列分隔線：{stableId}（剩餘={next.SeparatorIds.Count}）");

                SchedulePostMutationRefresh();
                NotifyConfigChanged(next);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn($"移除工作列分隔線異常：{ex.Message}");
                return false;
            }
            finally
            {
                _opGate.Release();
            }
        }

        public Task<bool> RemoveLastSeparatorAsync()
        {
            var ids = CurrentConfig.SeparatorIds;
            if (ids == null || ids.Count == 0) return Task.FromResult(false);
            return RemoveSeparatorAsync(ids[ids.Count - 1]);
        }

        public async Task RemoveAllSeparatorsAsync()
        {
            await _opGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) return;
                TaskbarSeparatorConfig cfg = CurrentConfig;
                await UnpinAllOwnedShortcutsAsync().ConfigureAwait(false);
                TaskbarSeparatorConfig next = cfg.With(s => s.SeparatorIds = null);
                lock (_cfgLock) _config = next;
                Logger.Info("已移除全部工作列分隔線並清理相關捷徑");
                NotifyConfigChanged(next);
            }
            catch (Exception ex)
            {
                Logger.Warn($"移除全部工作列分隔線異常：{ex.Message}");
            }
            finally
            {
                _opGate.Release();
            }
        }

        public void Dispose()
        {
            lock (_cfgLock)
            {
                if (_disposed) return;
                _disposed = true;
            }
            _tap.SeparatorRemoveRequested -= OnTapRemoveRequested;
            // 正常退出主程式時不取消釘選分隔線，讓使用者拖曳排好的位置跨重啟留存；
            // TAP 斷線時會自動釋放 XAML 覆寫。
            try { _opGate.Dispose(); } catch { }
        }

        private void OnTapRemoveRequested(string stableId)
        {
            if (_disposed || string.IsNullOrWhiteSpace(stableId)) return;
            _ = RemoveSeparatorAsync(stableId);
        }

        private async Task ReconcileAsync(TaskbarSeparatorConfig prev, TaskbarSeparatorConfig next)
        {
            string removeLabel = Loc.T("menu.separators.remove-one");
            if (string.IsNullOrWhiteSpace(removeLabel) || removeLabel == "menu.separators.remove-one")
                removeLabel = "移除分隔線";

            if (!next.Enabled)
            {
                // 關閉總開關：自動取消釘選所有本程式建立的分隔線並徹底清理檔案
                if (prev.Enabled || HasAnyOwnedArtifactsOnDisk())
                {
                    await UnpinAllOwnedShortcutsAsync().ConfigureAwait(false);
                    CleanupAllIconFiles();
                    if (next.SeparatorIds.Count > 0)
                    {
                        TaskbarSeparatorConfig cleared = next.With(s => s.SeparatorIds = null);
                        lock (_cfgLock) _config = cleared;
                        NotifyConfigChanged(cleared);
                    }
                    Logger.Info("工作列圖示分隔線已停用，已自動取消釘選並清理全部分隔線捷徑");
                }
                _tap.SetSeparatorConfig(false, next.Width, removeLabel);
                return;
            }

            _tap.SetSeparatorConfig(true, next.Width, removeLabel);

            bool appearanceChanged = _currentIcon == null || !prev.SameAppearance(next);
            EnsureCurrentIcon(next);

            if (appearanceChanged && prev.Enabled && next.SeparatorIds.Count > 0)
            {
                // 外觀變更（旋轉／亮度／透明度／自訂 .ico）：以新世代 .lnk 替換舊釘選，促使 Explorer 立即刷新圖示
                foreach (string stableId in next.SeparatorIds)
                {
                    if (_disposed) return;
                    string newLnk = CreateSeparatorShortcut(stableId, _currentIcon);
                    if (string.IsNullOrEmpty(newLnk)) continue;

                    List<string> oldLnks = FindShortcutsForStableId(stableId)
                        .Where(p => !string.Equals(p, newLnk, StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    await _tap.PinSeparatorAsync(newLnk).ConfigureAwait(false);
                    foreach (string old in oldLnks)
                    {
                        await _tap.UnpinSeparatorAsync(old).ConfigureAwait(false);
                        TryDeleteFile(old);
                        NotifyShellDelete(old);
                    }
                }
                CleanupStaleIcons(_currentIcon.IconFilePath);
                CleanupOrphanedUserPinnedCopies(keepCurrentGen: true);
                SchedulePostMutationRefresh();
            }
            else if (next.SeparatorIds.Count > 0)
            {
                // 啟動或寬度調整時確保捷徑檔案存在並重套 XAML 窄寬度
                foreach (string stableId in next.SeparatorIds)
                {
                    if (FindShortcutsForStableId(stableId).Count == 0)
                    {
                        string lnk = CreateSeparatorShortcut(stableId, _currentIcon);
                        if (!string.IsNullOrEmpty(lnk))
                            await _tap.PinSeparatorAsync(lnk).ConfigureAwait(false);
                    }
                }
                SchedulePostMutationRefresh();
            }
        }

        private void EnsureCurrentIcon(TaskbarSeparatorConfig cfg)
        {
            _currentIcon = TaskbarSeparatorIconBuilder.BuildAndWriteIcon(cfg, _storageDir);
        }

        private void SchedulePostMutationRefresh()
        {
            _tap.RequestSeparatorRefresh();
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(250).ConfigureAwait(false);
                    if (!_disposed) _tap.RequestSeparatorRefresh();
                    await Task.Delay(650).ConfigureAwait(false);
                    if (!_disposed) _tap.RequestSeparatorRefresh();
                    await Task.Delay(1100).ConfigureAwait(false);
                    if (!_disposed) _tap.RequestSeparatorRefresh();
                }
                catch { }
            });
        }

        private void NotifyConfigChanged(TaskbarSeparatorConfig next)
        {
            try { ConfigChangedByAction?.Invoke(next); } catch { }
        }

        private string CreateSeparatorShortcut(string stableId, TaskbarSeparatorIconBuilder.BuiltIconResult icon)
        {
            Directory.CreateDirectory(_storageDir);
            string identity = $"{TaskbarSeparatorConfig.IdentityPrefix}{TaskbarSeparatorConfig.IdentityMarker}{stableId}.{icon.GenerationToken}";
            string lnkPath = Path.Combine(_storageDir, identity + ".lnk");

            string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string target = Path.Combine(sysDir, "systray.exe");
            bool useCmdFallback = !File.Exists(target);
            if (useCmdFallback) target = Path.Combine(sysDir, "cmd.exe");

            IShellLinkW link = null;
            IPersistFile pf = null;
            IPropertyStore ps = null;
            try
            {
                Type t = Type.GetTypeFromCLSID(ClsidShellLink);
                link = (IShellLinkW)Activator.CreateInstance(t);
                link.SetPath(target);
                if (useCmdFallback) link.SetArguments("/d /c exit");
                link.SetShowCmd(0 /*SW_HIDE*/);
                link.SetIconLocation(icon.IconFilePath, 0);
                link.SetDescription(identity);

                ps = (IPropertyStore)link;
                SetAppUserModelId(ps, identity);
                ps.Commit();

                pf = (IPersistFile)link;
                pf.Save(lnkPath, true);

                SHChangeNotify(0x00002000 /*SHCNE_UPDATEITEM*/, 0x0005 | 0x2000 /*SHCNF_PATHW|SHCNF_FLUSHNOWAIT*/, lnkPath, IntPtr.Zero);
                return lnkPath;
            }
            catch (Exception ex)
            {
                Logger.Warn($"建立分隔線捷徑失敗：{ex.Message}");
                return null;
            }
            finally
            {
                if (ps != null && Marshal.IsComObject(ps)) Marshal.ReleaseComObject(ps);
                if (pf != null && Marshal.IsComObject(pf)) Marshal.ReleaseComObject(pf);
                if (link != null && Marshal.IsComObject(link)) Marshal.ReleaseComObject(link);
            }
        }

        private async Task UnpinAllShortcutsForStableIdAsync(string stableId)
        {
            foreach (string lnk in FindShortcutsForStableId(stableId))
            {
                await _tap.UnpinSeparatorAsync(lnk).ConfigureAwait(false);
                TryDeleteFile(lnk);
                NotifyShellDelete(lnk);
            }

            // 亦檢查 User Pinned\TaskBar 中 Windows 複製的同名複本（嚴格核驗 PKEY_AppUserModel_ID）
            string needle = TaskbarSeparatorConfig.IdentityMarker + stableId;
            foreach (string copy in EnumerateUserPinnedCopiesMatching(appId => appId.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                await _tap.UnpinSeparatorAsync(copy).ConfigureAwait(false);
                TryDeleteFile(copy);
                NotifyShellDelete(copy);
            }
        }

        private async Task UnpinAllOwnedShortcutsAsync()
        {
            if (Directory.Exists(_storageDir))
            {
                foreach (string lnk in Directory.GetFiles(_storageDir, "*.lnk"))
                {
                    await _tap.UnpinSeparatorAsync(lnk).ConfigureAwait(false);
                    TryDeleteFile(lnk);
                    NotifyShellDelete(lnk);
                }
            }

            foreach (string copy in EnumerateUserPinnedCopiesMatching(appId => appId.IndexOf(TaskbarSeparatorConfig.IdentityMarker, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                await _tap.UnpinSeparatorAsync(copy).ConfigureAwait(false);
                TryDeleteFile(copy);
                NotifyShellDelete(copy);
            }
        }

        private void CleanupOrphanedUserPinnedCopies(bool keepCurrentGen)
        {
            string curGen = _currentIcon?.GenerationToken ?? "";
            foreach (string copy in EnumerateUserPinnedCopiesMatching(appId =>
            {
                if (appId.IndexOf(TaskbarSeparatorConfig.IdentityMarker, StringComparison.OrdinalIgnoreCase) < 0)
                    return false;
                if (keepCurrentGen && curGen.Length > 0 && appId.EndsWith("." + curGen, StringComparison.OrdinalIgnoreCase))
                    return false;
                return true;
            }))
            {
                TryDeleteFile(copy);
            }
        }

        private List<string> FindShortcutsForStableId(string stableId)
        {
            var result = new List<string>();
            if (!Directory.Exists(_storageDir)) return result;
            string needle = TaskbarSeparatorConfig.IdentityMarker + stableId;
            foreach (string file in Directory.GetFiles(_storageDir, "*.lnk"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (name.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                    result.Add(file);
            }
            return result;
        }

        private bool HasAnyOwnedArtifactsOnDisk()
        {
            if (Directory.Exists(_storageDir) && Directory.GetFiles(_storageDir, "*.lnk").Length > 0)
                return true;
            return EnumerateUserPinnedCopiesMatching(appId => appId.IndexOf(TaskbarSeparatorConfig.IdentityMarker, StringComparison.OrdinalIgnoreCase) >= 0).Count > 0;
        }

        private void CleanupStaleIcons(string keepIconPath)
        {
            if (!Directory.Exists(_storageDir)) return;
            foreach (string file in Directory.GetFiles(_storageDir, "separator-icon-*.ico*"))
            {
                if (!string.Equals(file, keepIconPath, StringComparison.OrdinalIgnoreCase))
                    TryDeleteFile(file);
            }
        }

        private void CleanupAllIconFiles()
        {
            if (!Directory.Exists(_storageDir)) return;
            foreach (string file in Directory.GetFiles(_storageDir, "separator-icon-*.ico*"))
                TryDeleteFile(file);
        }

        private static List<string> EnumerateUserPinnedCopiesMatching(Func<string, bool> appIdPredicate)
        {
            var matches = new List<string>();
            try
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string pinDir = Path.Combine(appData, @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
                if (!Directory.Exists(pinDir)) return matches;
                foreach (string lnk in Directory.GetFiles(pinDir, "*.lnk"))
                {
                    string appId = TryReadShortcutAppUserModelId(lnk);
                    if (!string.IsNullOrEmpty(appId) && appIdPredicate(appId))
                        matches.Add(lnk);
                }
            }
            catch { }
            return matches;
        }

        private static string TryReadShortcutAppUserModelId(string lnkPath)
        {
            IShellLinkW link = null;
            IPersistFile pf = null;
            IPropertyStore ps = null;
            try
            {
                Type t = Type.GetTypeFromCLSID(ClsidShellLink);
                link = (IShellLinkW)Activator.CreateInstance(t);
                pf = (IPersistFile)link;
                pf.Load(lnkPath, 0 /*STGM_READ*/);
                ps = (IPropertyStore)link;
                var key = PkeyAppUserModelId;
                if (ps.GetValue(ref key, out PROPVARIANT pv) == 0)
                {
                    try
                    {
                        if (pv.vt == 31 /*VT_LPWSTR*/ && pv.ptrVal != IntPtr.Zero)
                            return Marshal.PtrToStringUni(pv.ptrVal) ?? "";
                    }
                    finally { PropVariantClear(ref pv); }
                }
            }
            catch { }
            finally
            {
                if (ps != null && Marshal.IsComObject(ps)) Marshal.ReleaseComObject(ps);
                if (pf != null && Marshal.IsComObject(pf)) Marshal.ReleaseComObject(pf);
                if (link != null && Marshal.IsComObject(link)) Marshal.ReleaseComObject(link);
            }
            return "";
        }

        private static void SetAppUserModelId(IPropertyStore ps, string appId)
        {
            IntPtr strMem = Marshal.StringToCoTaskMemUni(appId);
            var pv = new PROPVARIANT { vt = 31 /*VT_LPWSTR*/, ptrVal = strMem };
            try
            {
                var key = PkeyAppUserModelId;
                ps.SetValue(ref key, ref pv);
            }
            finally
            {
                PropVariantClear(ref pv);
            }
        }

        private static string GenerateStableId()
        {
            byte[] bytes = new byte[12];
            RandomNumberGenerator.Fill(bytes);
            var sb = new StringBuilder(25);
            sb.Append('g');
            for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static void NotifyShellDelete(string path)
        {
            try { SHChangeNotify(0x00000004 /*SHCNE_DELETE*/, 0x0005 | 0x2000, path, IntPtr.Zero); } catch { }
        }

        // ==================== ShellLink / PropertyStore COM Interop ====================

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct PROPERTYKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PROPVARIANT
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public IntPtr ptrVal;
        }

        [ComImport]
        [Guid("000214F9-0000-0000-C000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out ushort pwHotkey);
            void SetHotkey(ushort wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
            void Resolve(IntPtr hwnd, uint fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        [ComImport]
        [Guid("0000010b-0000-0000-C000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPersistFile
        {
            void GetClassID(out Guid pClassID);
            [PreserveSig] int IsDirty();
            void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
            void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
            void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
        }

        [ComImport]
        [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint cProps);
            [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
            [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
            [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT propvar);
            [PreserveSig] int Commit();
        }

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int PropVariantClear(ref PROPVARIANT pvar);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern void SHChangeNotify(uint wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);
    }
}
