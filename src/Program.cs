using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace bksh2ray
{
    internal static class Program
    {
        private const string MutexName = @"Local\bksh2ray_SingleInstance_Mutex";
        private const string ActivateEventName = @"Local\bksh2ray_ActivateWindow_Event";

        [STAThread]
        static void Main(string[] args)
        {
            int waitPid = GetWaitPid(args);
            WaitForPreviousInstance(waitPid);

            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                AppLogger.Error("[AppDomain] Unhandled exception", e.ExceptionObject as Exception);
            };
            Application.ThreadException += (s, e) =>
            {
                AppLogger.Error("[UI Thread] Unhandled thread exception", e.Exception);
            };
            TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                AppLogger.Warn("[TaskScheduler] Unobserved task exception", e.Exception);
                e.SetObserved();
            };

            Mutex? instanceMutex = null;
            EventWaitHandle? activateEvent = null;
            bool ownsMutex = false;

            try
            {
                activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
                instanceMutex = new Mutex(false, MutexName);

                try
                {
                    // Normal launch: do not wait at all. Restart launch: wait for the old process to release it.
                    ownsMutex = instanceMutex.WaitOne(waitPid > 0 ? TimeSpan.FromSeconds(8) : TimeSpan.Zero, false);
                }
                catch (AbandonedMutexException)
                {
                    ownsMutex = true;
                    AppLogger.Warn("[Program] Acquired abandoned single-instance mutex from previous run.");
                }

                // Extra guard: another bksh2ray process alive (e.g. an older build without the mutex)
                int otherPid = ownsMutex ? FindOtherInstancePid(waitPid) : 0;

                if (!ownsMutex || otherPid > 0)
                {
                    AppLogger.Info("[Program] bksh2ray is already running. Activating existing window and exiting.");
                    ActivateExistingInstance(activateEvent, otherPid);
                    return;
                }

                AppLogger.Info($"[Program] Starting bksh2ray {UpdateManager.CurrentAppVersion} (OS={Environment.OSVersion}, WebView2Runtime={WebViewEnvironmentHelper.GetAvailableRuntimeVersionSafe()})");

                ApplicationConfiguration.Initialize();
                using var mainForm = new MainForm(activateEvent);
                Application.Run(mainForm);
            }
            catch (Exception ex)
            {
                AppLogger.Error("[Main] Fatal startup exception", ex);
                MessageBox.Show(
                    $"Критическая ошибка запуска bksh2ray.\nПодробности записаны в лог:\n{AppLogger.LogPath}\n\n{ex.Message}",
                    "bksh2ray — Ошибка запуска",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            finally
            {
                if (ownsMutex && instanceMutex != null)
                {
                    try { instanceMutex.ReleaseMutex(); } catch { }
                }
                try { instanceMutex?.Dispose(); } catch { }
                try { activateEvent?.Dispose(); } catch { }
            }
        }

        private static int GetWaitPid(string[] args)
        {
            if (args == null) return 0;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "--wait-pid", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(args[i + 1], out int pid) && pid > 0 && pid != Environment.ProcessId)
                    return pid;
            }
            return 0;
        }

        private static void WaitForPreviousInstance(int oldPid)
        {
            if (oldPid <= 0) return;
            try
            {
                using var oldProc = Process.GetProcessById(oldPid);
                AppLogger.Info($"[Program] Waiting for previous process PID={oldPid} to exit...");
                oldProc.WaitForExit(6000);
            }
            catch { }
        }

        private static int FindOtherInstancePid(int ignorePid)
        {
            try
            {
                string name = Process.GetCurrentProcess().ProcessName;
                foreach (var p in Process.GetProcessesByName(name))
                {
                    using (p)
                    {
                        if (p.Id == Environment.ProcessId || p.Id == ignorePid) continue;
                        try { if (p.HasExited) continue; } catch { }
                        return p.Id;
                    }
                }
            }
            catch { }
            return 0;
        }

        private static void ActivateExistingInstance(EventWaitHandle? activateEvent, int knownPid)
        {
            // Allow the running instance to take foreground focus
            try { AllowSetForegroundWindow(ASFW_ANY); } catch { }
            try { activateEvent?.Set(); } catch { }

            // Fallback: restore the window directly (also works for builds without the activation event)
            try
            {
                int pid = knownPid > 0 ? knownPid : FindOtherInstancePid(0);
                if (pid <= 0) return;
                Thread.Sleep(150);
                IntPtr hwnd = FindMainWindowOfProcess(pid);
                if (hwnd != IntPtr.Zero)
                {
                    if (!IsWindowVisible(hwnd)) ShowWindow(hwnd, SW_SHOW);
                    ShowWindow(hwnd, SW_RESTORE);
                    SetForegroundWindow(hwnd);
                }
            }
            catch { }
        }

        private static IntPtr FindMainWindowOfProcess(int pid)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((hWnd, lParam) =>
            {
                GetWindowThreadProcessId(hWnd, out uint wpid);
                if (wpid != (uint)pid) return true;
                var sb = new StringBuilder(256);
                GetWindowText(hWnd, sb, sb.Capacity);
                if (sb.ToString() == "bksh2ray")
                {
                    found = hWnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private const int ASFW_ANY = -1;
        private const int SW_SHOW = 5;
        private const int SW_RESTORE = 9;
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int dwProcessId);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    }
}
