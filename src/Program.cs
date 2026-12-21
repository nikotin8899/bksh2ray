using System;
using System.Diagnostics;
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
            WaitForPreviousInstanceIfRequested(args);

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
                    ownsMutex = instanceMutex.WaitOne(TimeSpan.FromSeconds(3), false);
                }
                catch (AbandonedMutexException)
                {
                    // Previous instance crashed while holding the mutex; safe to take ownership
                    ownsMutex = true;
                    AppLogger.Warn("[Program] Acquired abandoned single-instance mutex from previous run.");
                }

                if (!ownsMutex)
                {
                    AppLogger.Info("[Program] Another bksh2ray instance is already running. Signaling window activation and exiting.");
                    try { activateEvent.Set(); } catch { }
                    return;
                }

                AppLogger.Info($"[Program] Starting bksh2ray (OS={Environment.OSVersion}, WebView2Runtime={WebViewEnvironmentHelper.GetAvailableRuntimeVersionSafe()})");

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
                AppLogger.Info("[Program] Application exited.");
            }
        }

        private static void WaitForPreviousInstanceIfRequested(string[] args)
        {
            if (args == null || args.Length < 2)
                return;

            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "--wait-pid", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(args[i + 1], out int oldPid) &&
                    oldPid > 0 &&
                    oldPid != Environment.ProcessId)
                {
                    try
                    {
                        using var oldProc = Process.GetProcessById(oldPid);
                        AppLogger.Info($"[Program] Waiting for previous process PID={oldPid} to exit...");
                        oldProc.WaitForExit(5000);
                    }
                    catch
                    {
                        // Process already exited
                    }
                    break;
                }
            }
        }
    }
}
