using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace bksh2ray
{
    internal static class AppLogger
    {
        private static readonly object SyncLock = new();
        private const long MaxLogBytes = 2 * 1024 * 1024; // 2 MB

        public static string LogPath { get; } =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app.log");

        public static void Info(string message) => Write("INFO", message, null);
        public static void Warn(string message, Exception? ex = null) => Write("WARN", message, ex);
        public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

        private static void Write(string level, string message, Exception? ex)
        {
            try
            {
                var sb = new StringBuilder();
                sb.Append('[')
                  .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                  .Append("] [")
                  .Append(level)
                  .Append("] [PID:")
                  .Append(Environment.ProcessId)
                  .Append("/TID:")
                  .Append(Environment.CurrentManagedThreadId)
                  .Append("] ")
                  .AppendLine(message);

                if (ex != null)
                {
                    AppendException(sb, ex, 0);
                }

                lock (SyncLock)
                {
                    RotateIfNeeded();
                    File.AppendAllText(LogPath, sb.ToString(), Encoding.UTF8);
                }
            }
            catch
            {
                // Never crash application due to logging I/O error
            }
        }

        private static void AppendException(StringBuilder sb, Exception ex, int depth)
        {
            string indent = new string(' ', depth * 2);
            sb.Append(indent)
              .Append("Exception: ")
              .Append(ex.GetType().FullName)
              .Append(" (HResult=0x")
              .Append(ex.HResult.ToString("X8"))
              .Append("): ")
              .AppendLine(ex.Message);

            if (!string.IsNullOrWhiteSpace(ex.StackTrace))
            {
                sb.AppendLine(ex.StackTrace);
            }

            if (ex is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                {
                    AppendException(sb, inner, depth + 1);
                }
            }
            else if (ex.InnerException != null)
            {
                AppendException(sb, ex.InnerException, depth + 1);
            }
        }

        private static void RotateIfNeeded()
        {
            try
            {
                var fi = new FileInfo(LogPath);
                if (fi.Exists && fi.Length > MaxLogBytes)
                {
                    var oldPath = LogPath + ".old";
                    if (File.Exists(oldPath))
                        File.Delete(oldPath);
                    File.Move(LogPath, oldPath);
                }
            }
            catch { }
        }
    }

    internal static class WebViewEnvironmentHelper
    {
        private const int RmRebootReasonNone = 0;
        private const int ErrorMoreData = 234;
        private const int CchRmMaxAppName = 255;
        private const int CchRmMaxSvcName = 63;

        [StructLayout(LayoutKind.Sequential)]
        private struct RM_UNIQUE_PROCESS
        {
            public int dwProcessId;
            public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
        }

        private enum RM_APP_TYPE
        {
            RmUnknownApp = 0,
            RmMainWindow = 1,
            RmOtherWindow = 2,
            RmService = 3,
            RmExplorer = 4,
            RmConsole = 5,
            RmCritical = 1000
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RM_PROCESS_INFO
        {
            public RM_UNIQUE_PROCESS Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxAppName + 1)]
            public string strAppName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxSvcName + 1)]
            public string strServiceShortName;
            public RM_APP_TYPE ApplicationType;
            public uint AppStatus;
            public uint TSSessionId;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bRestartable;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmEndSession(uint pSessionHandle);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmRegisterResources(
            uint pSessionHandle,
            uint nFiles,
            string[]? rgsFilenames,
            uint nApplications,
            [In] RM_UNIQUE_PROCESS[]? rgApplications,
            uint nServices,
            string[]? rgsServiceNames);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmGetList(
            uint dwSessionHandle,
            out uint pnProcInfoNeeded,
            ref uint pnProcInfo,
            [In, Out] RM_PROCESS_INFO[]? rgAffectedApps,
            ref uint lpdwRebootReasons);

        public static string GetPrimaryUserDataFolder(string appDir) =>
            Path.Combine(appDir, "cache", "webview2");

        public static string GetSessionFallbackUserDataFolder()
        {
            var baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "bksh2ray");
            CleanupStaleSessionFolders(baseDir);
            return Path.Combine(baseDir, $"webview2_session_{Environment.ProcessId}");
        }

        public static string GetAvailableRuntimeVersionSafe()
        {
            try
            {
                return CoreWebView2Environment.GetAvailableBrowserVersionString() ?? "unknown";
            }
            catch (Exception ex)
            {
                return $"unavailable ({ex.GetType().Name}: {ex.Message})";
            }
        }

        public static bool IsTransientWebViewException(Exception ex)
        {
            // 0x80010108 = RPC_E_DISCONNECTED
            // 0x8007139F = ERROR_INVALID_STATE
            // 0x80004004 = E_ABORT
            // 0x800700AA = ERROR_BUSY
            // 0x80070020 = ERROR_SHARING_VIOLATION
            // 0x80070005 = E_ACCESSDENIED (transient UDF lock / elevation mismatch)
            int hr = ex.HResult;
            if (hr == unchecked((int)0x80010108) ||
                hr == unchecked((int)0x8007139F) ||
                hr == unchecked((int)0x80004004) ||
                hr == unchecked((int)0x800700AA) ||
                hr == unchecked((int)0x80070020) ||
                hr == unchecked((int)0x80070005))
            {
                return true;
            }

            if (ex is COMException || ex is InvalidOperationException || ex is IOException)
                return true;

            if (ex.InnerException != null && IsTransientWebViewException(ex.InnerException))
                return true;

            return false;
        }

        public static string[] GetLockCandidateFiles(string userDataFolder)
        {
            var ebDir = Path.Combine(userDataFolder, "EBWebView");
            return new[]
            {
                Path.Combine(ebDir, "lockfile"),
                Path.Combine(ebDir, "Default", "LOCK"),
                Path.Combine(ebDir, "Local State")
            };
        }

        public static bool IsUserDataFolderLocked(string userDataFolder)
        {
            var lockFile = Path.Combine(userDataFolder, "EBWebView", "lockfile");
            if (!File.Exists(lockFile))
                return false;

            return IsFileLocked(lockFile);
        }

        private static bool IsFileLocked(string path)
        {
            if (!File.Exists(path))
                return false;

            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return false;
            }
            catch (IOException)
            {
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static async Task PrepareUserDataFolderAsync(string userDataFolder, bool aggressiveKill)
        {
            await Task.Run(async () =>
            {
                try
                {
                    if (!Directory.Exists(userDataFolder))
                    {
                        Directory.CreateDirectory(userDataFolder);
                        return;
                    }

                    bool versionMismatch = HasRuntimeVersionMismatch(userDataFolder, out string runtimeVer, out string lastVer);
                    if (versionMismatch)
                    {
                        AppLogger.Warn($"[WebView2] Runtime version changed (Last='{lastVer}', Current='{runtimeVer}'). Ensuring no old browser processes hold UDF.");
                    }

                    bool locked = IsUserDataFolderLocked(userDataFolder);
                    if (locked && !aggressiveKill && !versionMismatch)
                    {
                        // Wait briefly in case previous msedgewebview2.exe is exiting naturally
                        for (int i = 0; i < 6; i++)
                        {
                            await Task.Delay(100).ConfigureAwait(false);
                            if (!IsUserDataFolderLocked(userDataFolder))
                            {
                                locked = false;
                                break;
                            }
                        }
                    }

                    if (locked || aggressiveKill || versionMismatch)
                    {
                        TerminateLockingWebViewProcesses(userDataFolder);

                        // Wait up to 1200ms for OS file handles to close
                        for (int i = 0; i < 12 && IsUserDataFolderLocked(userDataFolder); i++)
                        {
                            await Task.Delay(100).ConfigureAwait(false);
                        }
                    }

                    RemoveStaleLockFiles(userDataFolder);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn($"[WebView2] PrepareUserDataFolderAsync warning for '{userDataFolder}'", ex);
                }
            }).ConfigureAwait(false);
        }

        public static async Task<bool> TryResetUserDataFolderAsync(string userDataFolder)
        {
            return await Task.Run(async () =>
            {
                try
                {
                    TerminateLockingWebViewProcesses(userDataFolder);
                    await Task.Delay(250).ConfigureAwait(false);

                    var ebDir = Path.Combine(userDataFolder, "EBWebView");
                    if (Directory.Exists(ebDir))
                    {
                        AppLogger.Warn($"[WebView2] Resetting WebView2 profile folder '{ebDir}' after repeated failure.");
                        Directory.Delete(ebDir, recursive: true);
                    }

                    Directory.CreateDirectory(userDataFolder);
                    return true;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn($"[WebView2] Could not fully delete '{userDataFolder}', will fallback if needed.", ex);
                    return false;
                }
            }).ConfigureAwait(false);
        }

        public static void CleanLegacyRootWebViewFolderInBackground(string appDir)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    var legacyEb = Path.Combine(appDir, "cache", "EBWebView");
                    if (!Directory.Exists(legacyEb))
                        return;

                    var legacyRoot = Path.Combine(appDir, "cache");
                    if (!IsUserDataFolderLocked(legacyRoot))
                    {
                        Directory.Delete(legacyEb, recursive: true);
                        AppLogger.Info("[WebView2] Cleaned legacy cache\\EBWebView folder.");
                    }
                }
                catch
                {
                    // Best-effort cleanup
                }
            });
        }

        private static bool HasRuntimeVersionMismatch(string userDataFolder, out string currentVer, out string recordedVer)
        {
            currentVer = "";
            recordedVer = "";
            try
            {
                var lastVerFile = Path.Combine(userDataFolder, "EBWebView", "Last Version");
                if (!File.Exists(lastVerFile))
                    return false;

                recordedVer = File.ReadAllText(lastVerFile).Trim();
                currentVer = CoreWebView2Environment.GetAvailableBrowserVersionString()?.Trim() ?? "";
                if (string.IsNullOrEmpty(recordedVer) || string.IsNullOrEmpty(currentVer))
                    return false;

                // Extract numeric version prefix (e.g. "131.0.2903.70")
                var cleanCurrent = currentVer.Split(' ')[0].Trim();
                var cleanRecorded = recordedVer.Split(' ')[0].Trim();
                return !string.Equals(cleanCurrent, cleanRecorded, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static void TerminateLockingWebViewProcesses(string userDataFolder)
        {
            var existingFiles = new List<string>();
            foreach (var candidate in GetLockCandidateFiles(userDataFolder))
            {
                if (File.Exists(candidate))
                    existingFiles.Add(candidate);
            }

            if (existingFiles.Count == 0)
                return;

            var pids = GetLockingProcessIds(existingFiles.ToArray());
            int selfPid = Environment.ProcessId;

            foreach (int pid in pids)
            {
                if (pid <= 4 || pid == selfPid)
                    continue;

                try
                {
                    using var proc = Process.GetProcessById(pid);
                    var procName = proc.ProcessName ?? "";
                    if (procName.Contains("msedgewebview2", StringComparison.OrdinalIgnoreCase) ||
                        procName.Contains("crashpad", StringComparison.OrdinalIgnoreCase))
                    {
                        AppLogger.Warn($"[WebView2] Killing lingering '{procName}' (PID={pid}) holding lock on '{userDataFolder}'.");
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(1500);
                    }
                    else
                    {
                        AppLogger.Warn($"[WebView2] UDF '{userDataFolder}' is held by non-WebView process '{procName}' (PID={pid}).");
                    }
                }
                catch
                {
                    // Process already exited
                }
            }
        }

        private static List<int> GetLockingProcessIds(string[] filePaths)
        {
            var result = new List<int>();
            if (filePaths.Length == 0)
                return result;

            uint handle = 0;
            string key = Guid.NewGuid().ToString("N");
            int res = RmStartSession(out handle, 0, key);
            if (res != 0)
                return result;

            try
            {
                res = RmRegisterResources(handle, (uint)filePaths.Length, filePaths, 0, null, 0, null);
                if (res != 0)
                    return result;

                uint pnProcInfoNeeded = 0;
                uint pnProcInfo = 0;
                uint lpdwRebootReasons = RmRebootReasonNone;

                res = RmGetList(handle, out pnProcInfoNeeded, ref pnProcInfo, null, ref lpdwRebootReasons);
                if (res == ErrorMoreData && pnProcInfoNeeded > 0)
                {
                    var processInfo = new RM_PROCESS_INFO[pnProcInfoNeeded];
                    pnProcInfo = pnProcInfoNeeded;
                    res = RmGetList(handle, out pnProcInfoNeeded, ref pnProcInfo, processInfo, ref lpdwRebootReasons);
                    if (res == 0)
                    {
                        for (int i = 0; i < pnProcInfo; i++)
                        {
                            result.Add(processInfo[i].Process.dwProcessId);
                        }
                    }
                }
            }
            catch
            {
                // Ignore Restart Manager errors
            }
            finally
            {
                RmEndSession(handle);
            }

            return result;
        }

        private static void RemoveStaleLockFiles(string userDataFolder)
        {
            var ebDir = Path.Combine(userDataFolder, "EBWebView");
            if (!Directory.Exists(ebDir))
                return;

            var staleFiles = new[]
            {
                Path.Combine(ebDir, "lockfile"),
                Path.Combine(ebDir, "SingletonLock"),
                Path.Combine(ebDir, "SingletonCookie"),
                Path.Combine(ebDir, "SingletonSocket"),
                Path.Combine(ebDir, "Default", "LOCK")
            };

            foreach (var file in staleFiles)
            {
                try
                {
                    if (File.Exists(file) && !IsFileLocked(file))
                    {
                        File.Delete(file);
                    }
                }
                catch { }
            }
        }

        private static void CleanupStaleSessionFolders(string baseDir)
        {
            try
            {
                if (!Directory.Exists(baseDir))
                    return;

                foreach (var dir in Directory.GetDirectories(baseDir, "webview2_session_*"))
                {
                    var name = Path.GetFileName(dir);
                    var suffix = name.Substring("webview2_session_".Length);
                    if (int.TryParse(suffix, out int pid) && pid != Environment.ProcessId)
                    {
                        bool running = false;
                        try
                        {
                            using var p = Process.GetProcessById(pid);
                            running = !p.HasExited;
                        }
                        catch
                        {
                            running = false;
                        }

                        if (!running && !IsUserDataFolderLocked(dir))
                        {
                            try { Directory.Delete(dir, recursive: true); } catch { }
                        }
                    }
                }
            }
            catch { }
        }
    }
}
