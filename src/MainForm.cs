using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace bksh2ray
{
    public class MainForm : Form
    {
        private readonly string _appDir;
        private readonly ConfigManager _configMgr;
        private readonly SubscriptionManager _subMgr;
        private readonly XrayManager _xrayMgr;
        private readonly UpdateManager _updateMgr;

        private WebView2? _webView;
        private CoreWebView2Environment? _webViewEnv;
        private string? _activeUserDataFolder;
        private Panel? _errorFallbackPanel;

        private readonly SemaphoreSlim _webViewInitLock = new(1, 1);
        private volatile bool _isWebViewReady = false;
        private volatile bool _isShuttingDown = false;
        private bool _reallyQuit = false;
        private int _resourcesCleanedUp = 0;

        private readonly NotifyIcon _trayIcon;
        private readonly ConcurrentQueue<string> _logQueue = new();
        private readonly System.Windows.Forms.Timer _logFlushTimer;
        private readonly CancellationTokenSource _activateListenerCts = new();

        private const string BridgeInitScript = @"
                    const pendingCalls = new Map();
                    let callId = 0;

                    window.chrome.webview.addEventListener('message', (event) => {
                        const data = event.data;
                        if (data && data.id && pendingCalls.has(data.id)) {
                            const { resolve, reject } = pendingCalls.get(data.id);
                            pendingCalls.delete(data.id);
                            if (data.error) reject(new Error(data.error));
                            else resolve(data.result);
                        }
                    });

                    function callNative(method, ...args) {
                        return new Promise((resolve, reject) => {
                            const id = (++callId).toString();
                            pendingCalls.set(id, { resolve, reject });
                            window.chrome.webview.postMessage({ id, method, args });
                        });
                    }

                    window.pywebview = {
                        api: {
                            get_config: () => callNative('get_config'),
                            get_status: () => callNative('get_status'),
                            set_active_server: (idx) => callNative('set_active_server', idx),
                            remove_server: (idx) => callNative('remove_server', idx),
                            import_from_clipboard: () => callNative('import_from_clipboard'),
                            start_proxy: () => callNative('start_proxy'),
                            stop_proxy: () => callNative('stop_proxy'),
                            get_bypass_rules: () => callNative('get_bypass_rules'),
                            add_bypass_domain: (dom) => callNative('add_bypass_domain', dom),
                            remove_bypass_domain: (dom) => callNative('remove_bypass_domain', dom),
                            check_updates: () => callNative('check_updates'),
                            update_component: (name) => callNative('update_component', name),
                            update_all: () => callNative('update_all'),
                            restart_app: () => callNative('restart_app'),
                            edit_server: (idx, data) => callNative('edit_server', idx, data),
                            set_mode: (mode) => callNative('set_mode', mode),
                            get_mode: () => callNative('get_mode'),
                            get_subscriptions: () => callNative('get_subscriptions'),
                            add_subscription: (url, name) => callNative('add_subscription', url, name),
                            refresh_subscription: (id) => callNative('refresh_subscription', id),
                            refresh_all_subscriptions: () => callNative('refresh_all_subscriptions'),
                            remove_subscription: (id) => callNative('remove_subscription', id)
                        }
                    };

                    window.dispatchEvent(new CustomEvent('pywebviewready'));
                ";

        public MainForm(EventWaitHandle? activateEvent = null)
        {
            _appDir = AppDomain.CurrentDomain.BaseDirectory;
            _configMgr = new ConfigManager(_appDir);
            _subMgr = new SubscriptionManager(_configMgr);
            _xrayMgr = new XrayManager(_appDir);
            _updateMgr = new UpdateManager(_appDir, _xrayMgr, _configMgr);

            // Window properties
            Text = "bksh2ray";
            Width = 1020;
            Height = 750;
            MinimumSize = new Size(800, 600);
            StartPosition = FormStartPosition.CenterScreen;
            WindowState = FormWindowState.Normal;
            BackColor = Color.FromArgb(248, 250, 252);

            var appIcon = CreateAppIcon(_appDir);
            Icon = appIcon;

            // Tray icon setup
            var trayMenu = new ContextMenuStrip();
            var itemShow = new ToolStripMenuItem("Показать bksh2ray", null, (s, e) => RestoreFromTray()) { Font = new Font(Font, FontStyle.Bold) };
            var itemQuit = new ToolStripMenuItem("Выход", null, (s, e) => ExitApplication());
            trayMenu.Items.Add(itemShow);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(itemQuit);

            _trayIcon = new NotifyIcon
            {
                Icon = appIcon,
                Text = "bksh2ray",
                Visible = true,
                ContextMenuStrip = trayMenu
            };
            _trayIcon.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                    RestoreFromTray();
            };

            // Event handlers
            _xrayMgr.LogReceived += (line) =>
            {
                var clean = StripAnsi(line);
                if (!string.IsNullOrWhiteSpace(clean))
                    _logQueue.Enqueue(clean);
            };

            // Started only once WebView2 is ready
            _logFlushTimer = new System.Windows.Forms.Timer { Interval = 40 };
            _logFlushTimer.Tick += OnLogFlushTimerTick;

            long lastTotalTraffic = 0;
            DateTime lastTrafficSave = DateTime.UtcNow;

            _xrayMgr.SpeedUpdated += (downBps, upBps, currDown, currUp) =>
            {
                RunOnUiThreadSafe(() =>
                {
                    var cfg = _configMgr.Config;
                    long currentSession = currDown + currUp;
                    if (cfg.ActiveServerIndex >= 0 && cfg.ActiveServerIndex < cfg.Servers.Count)
                    {
                        var srv = cfg.Servers[cfg.ActiveServerIndex];
                        long delta = currentSession - lastTotalTraffic;
                        if (delta > 0)
                        {
                            srv.TotalBytes += delta;
                            lastTotalTraffic = currentSession;
                            if ((DateTime.UtcNow - lastTrafficSave).TotalSeconds >= 10)
                            {
                                lastTrafficSave = DateTime.UtcNow;
                                _configMgr.Save();
                            }
                        }
                    }

                    SafeExecuteScript($"window.updateSpeed && window.updateSpeed({downBps.ToString(CultureInfo.InvariantCulture)}, {upBps.ToString(CultureInfo.InvariantCulture)}, {currDown}, {currUp});");
                });
            };

            _xrayMgr.StateChanged += () =>
            {
                RunOnUiThreadSafe(() =>
                {
                    if (!_xrayMgr.IsRunning)
                    {
                        lastTotalTraffic = 0;
                        _configMgr.Save();
                    }
                    else
                    {
                        SafeExecuteScript($"window.updateActivePorts && window.updateActivePorts({_xrayMgr.HttpPort}, {_xrayMgr.SocksPort});");
                    }
                    SafeExecuteScript("window.updateConnectionState && window.updateConnectionState();");
                });
            };

            _xrayMgr.ConfigChanged += () =>
            {
                try { _configMgr.Save(); } catch { }
            };

            _updateMgr.ProgressChanged += (comp, pct, text) =>
            {
                RunOnUiThreadSafe(() =>
                {
                    var compJson = JsonSerializer.Serialize(comp);
                    var textJson = JsonSerializer.Serialize(text);
                    SafeExecuteScript($"window.onUpdateProgress && window.onUpdateProgress({compJson}, {pct}, {textJson});");
                });
            };

            if (activateEvent != null)
            {
                StartSecondInstanceActivationListener(activateEvent, _activateListenerCts.Token);
            }

            Load += OnFormLoadAsync;
            FormClosing += OnFormClosing;
        }

        private void StartSecondInstanceActivationListener(EventWaitHandle activateEvent, CancellationToken token)
        {
            Task.Run(() =>
            {
                var handles = new WaitHandle[] { activateEvent, token.WaitHandle };
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        int idx = WaitHandle.WaitAny(handles);
                        if (idx == 0 && !token.IsCancellationRequested)
                        {
                            RunOnUiThreadSafe(RestoreFromTray);
                        }
                        else
                        {
                            break;
                        }
                    }
                    catch
                    {
                        break;
                    }
                }
            });
        }

        private void RunOnUiThreadSafe(Action action)
        {
            if (_isShuttingDown || IsDisposed || Disposing || !IsHandleCreated)
                return;

            try
            {
                if (InvokeRequired)
                {
                    BeginInvoke(() =>
                    {
                        if (!_isShuttingDown && !IsDisposed && !Disposing)
                        {
                            try { action(); }
                            catch (Exception ex) { AppLogger.Warn("[UI] Action exception", ex); }
                        }
                    });
                }
                else
                {
                    action();
                }
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        private void OnLogFlushTimerTick(object? sender, EventArgs e)
        {
            if (_isShuttingDown || !_isWebViewReady || !IsHandleCreated || IsDisposed || Disposing || _webView?.CoreWebView2 == null)
                return;

            var batch = new List<string>();
            while (_logQueue.TryDequeue(out var logLine) && batch.Count < 200)
            {
                batch.Add(logLine);
            }

            if (batch.Count > 0)
            {
                var json = JsonSerializer.Serialize(batch);
                SafeExecuteScript($"window.addLogs && window.addLogs({json});");
            }
        }

        private void SafeExecuteScript(string script)
        {
            if (_isShuttingDown || !_isWebViewReady || IsDisposed || Disposing || !IsHandleCreated)
                return;

            if (InvokeRequired)
            {
                RunOnUiThreadSafe(() => SafeExecuteScript(script));
                return;
            }

            _ = SafeExecuteScriptCoreAsync(script);
        }

        private async Task SafeExecuteScriptCoreAsync(string script)
        {
            try
            {
                var core = _webView?.CoreWebView2;
                if (core == null || _isShuttingDown || !_isWebViewReady)
                    return;

                await core.ExecuteScriptAsync(script);
            }
            catch (COMException comEx)
            {
                AppLogger.Warn($"[WebView2] ExecuteScriptAsync COM error (0x{comEx.HResult:X8})", comEx);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            catch (Exception ex)
            {
                AppLogger.Warn("[WebView2] ExecuteScriptAsync failed", ex);
            }
        }

        private void SafePostWebMessageAsJson(string json)
        {
            if (_isShuttingDown || !_isWebViewReady || IsDisposed || Disposing || !IsHandleCreated)
                return;

            if (InvokeRequired)
            {
                RunOnUiThreadSafe(() => SafePostWebMessageAsJson(json));
                return;
            }

            try
            {
                _webView?.CoreWebView2?.PostWebMessageAsJson(json);
            }
            catch (COMException comEx)
            {
                AppLogger.Warn($"[WebView2] PostWebMessageAsJson COM error (0x{comEx.HResult:X8})", comEx);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        private async void OnFormLoadAsync(object? sender, EventArgs e)
        {
            WebViewEnvironmentHelper.CleanLegacyRootWebViewFolderInBackground(_appDir);
            await Task.Run(XrayManager.KillOrphanProcesses);
            await InitializeWebViewWithRetryAsync();
        }

        private async Task InitializeWebViewWithRetryAsync()
        {
            if (_isShuttingDown || IsDisposed || Disposing)
                return;

            if (InvokeRequired)
            {
                var tcs = new TaskCompletionSource();
                BeginInvoke(async () =>
                {
                    try
                    {
                        await InitializeWebViewWithRetryAsync();
                        tcs.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                });
                await tcs.Task;
                return;
            }

            await _webViewInitLock.WaitAsync();
            try
            {
                if (_isShuttingDown || IsDisposed || Disposing || _isWebViewReady)
                    return;

                HideInitializationErrorPanel();

                const int maxAttempts = 4;
                string primaryUdf = WebViewEnvironmentHelper.GetPrimaryUserDataFolder(_appDir);
                Exception? lastException = null;

                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    if (_isShuttingDown || IsDisposed || Disposing)
                        return;

                    string targetUdf = primaryUdf;

                    try
                    {
                        if (attempt == 1)
                        {
                            await WebViewEnvironmentHelper.PrepareUserDataFolderAsync(primaryUdf, aggressiveKill: false);
                        }
                        else if (attempt == 2)
                        {
                            await WebViewEnvironmentHelper.PrepareUserDataFolderAsync(primaryUdf, aggressiveKill: true);
                        }
                        else if (attempt == 3)
                        {
                            bool resetOk = await WebViewEnvironmentHelper.TryResetUserDataFolderAsync(primaryUdf);
                            if (!resetOk)
                            {
                                targetUdf = WebViewEnvironmentHelper.GetSessionFallbackUserDataFolder();
                            }
                        }
                        else
                        {
                            targetUdf = WebViewEnvironmentHelper.GetSessionFallbackUserDataFolder();
                        }

                        if (_isShuttingDown || IsDisposed || Disposing)
                            return;

                        Directory.CreateDirectory(targetUdf);

                        // Always create a clean WebView2 control instance before EnsureCoreWebView2Async
                        DestroyWebViewControl();
                        var webView = CreateWebViewControl();

                        // Reuse CoreWebView2Environment only when valid for the same UserDataFolder
                        if (_webViewEnv == null || !string.Equals(_activeUserDataFolder, targetUdf, StringComparison.OrdinalIgnoreCase))
                        {
                            var envOptions = new CoreWebView2EnvironmentOptions
                            {
                                AreBrowserExtensionsEnabled = false
                            };
                            _webViewEnv = await CoreWebView2Environment.CreateAsync(
                                browserExecutableFolder: null,
                                userDataFolder: targetUdf,
                                options: envOptions);
                            _activeUserDataFolder = targetUdf;
                        }

                        if (_isShuttingDown || IsDisposed || Disposing)
                            return;

                        await webView.EnsureCoreWebView2Async(_webViewEnv);

                        if (webView.CoreWebView2 == null)
                            throw new InvalidOperationException("CoreWebView2 не был создан после EnsureCoreWebView2Async.");

                        webView.Bounds = ClientRectangle;
                        webView.Size = ClientSize;

                        // Configure WebView2 settings & events on STA UI thread
                        webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                        webView.CoreWebView2.Settings.IsStatusBarEnabled = false;

                        webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
                        webView.CoreWebView2.NavigationCompleted += OnWebViewNavigationCompleted;
                        webView.CoreWebView2.ProcessFailed += OnWebViewProcessFailed;

                        await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(BridgeInitScript);

                        var uiHtml = Path.Combine(_appDir, "ui", "index.html");
                        if (File.Exists(uiHtml))
                        {
                            webView.CoreWebView2.Navigate(new Uri(uiHtml).AbsoluteUri);
                        }
                        else
                        {
                            webView.CoreWebView2.NavigateToString("<h1>Ошибка: ui/index.html не найден</h1>");
                        }

                        _isWebViewReady = true;
                        _logFlushTimer.Start();

                        AppLogger.Info($"[WebView2] Initialized on attempt {attempt}/{maxAttempts} (UDF='{targetUdf}', BrowserVersion='{_webViewEnv.BrowserVersionString}').");
                        return;
                    }
                    catch (Exception ex)
                    {
                        lastException = ex;
                        _isWebViewReady = false;
                        _logFlushTimer.Stop();

                        // Invalidate disconnected COM environment proxy and dispose failed control
                        _webViewEnv = null;
                        _activeUserDataFolder = null;
                        DestroyWebViewControl();

                        AppLogger.Error(
                            $"[WebView2] Initialization attempt {attempt}/{maxAttempts} failed (HResult=0x{ex.HResult:X8}, UDF='{targetUdf}', Runtime='{WebViewEnvironmentHelper.GetAvailableRuntimeVersionSafe()}')",
                            ex);

                        if (attempt < maxAttempts && !_isShuttingDown && !IsDisposed && !Disposing)
                        {
                            int delayMs = 350 * attempt;
                            await Task.Delay(delayMs);
                        }
                    }
                }

                if (!_isShuttingDown && !IsDisposed && !Disposing && lastException != null)
                {
                    ShowInitializationErrorPanel(lastException);
                }
            }
            finally
            {
                _webViewInitLock.Release();
            }
        }

        private WebView2 CreateWebViewControl()
        {
            var webView = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.FromArgb(248, 250, 252),
                Bounds = ClientRectangle,
                Size = ClientSize
            };
            Controls.Add(webView);
            webView.BringToFront();
            if (IsHandleCreated && !webView.IsHandleCreated)
            {
                webView.CreateControl();
            }
            _webView = webView;
            return webView;
        }

        private void DestroyWebViewControl()
        {
            var wv = _webView;
            _webView = null;
            _isWebViewReady = false;

            if (wv == null)
                return;

            try
            {
                if (wv.CoreWebView2 != null)
                {
                    try { wv.CoreWebView2.WebMessageReceived -= OnWebMessageReceived; } catch { }
                    try { wv.CoreWebView2.NavigationCompleted -= OnWebViewNavigationCompleted; } catch { }
                    try { wv.CoreWebView2.ProcessFailed -= OnWebViewProcessFailed; } catch { }
                }
            }
            catch
            {
                // CoreWebView2 COM proxy may already be disconnected (0x80010108)
            }

            try
            {
                if (!IsDisposed && Controls.Contains(wv))
                {
                    Controls.Remove(wv);
                }
            }
            catch { }

            try
            {
                if (!wv.IsDisposed)
                {
                    wv.Dispose();
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("[WebView2] Exception during WebView2.Dispose()", ex);
            }
        }

        private void OnWebViewNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (!_isShuttingDown && _isWebViewReady)
            {
                SafeExecuteScript("window.startApp && window.startApp();");
            }
        }

        private async void OnWebViewProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
        {
            if (_isShuttingDown || _reallyQuit || IsDisposed || Disposing)
                return;

            AppLogger.Error($"[WebView2] ProcessFailed: Kind={e.ProcessFailedKind}, Reason={e.Reason}, ExitCode={e.ExitCode}");

            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            {
                _isWebViewReady = false;
                _logFlushTimer.Stop();
                _webViewEnv = null;
                _activeUserDataFolder = null;

                await Task.Delay(300);
                if (!_isShuttingDown && !_reallyQuit && !IsDisposed)
                {
                    AppLogger.Info("[WebView2] Recovering after BrowserProcessExited...");
                    await InitializeWebViewWithRetryAsync();
                }
            }
            else if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited ||
                     e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
            {
                try
                {
                    _webView?.CoreWebView2?.Reload();
                }
                catch
                {
                    _isWebViewReady = false;
                    _webViewEnv = null;
                    await InitializeWebViewWithRetryAsync();
                }
            }
        }

        private void ShowInitializationErrorPanel(Exception ex)
        {
            HideInitializationErrorPanel();

            var outer = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(248, 250, 252),
                Padding = new Padding(40)
            };

            var card = new Panel
            {
                Width = 620,
                Height = 340,
                BackColor = Color.White,
                Padding = new Padding(28)
            };
            card.Paint += (s, pe) =>
            {
                using var pen = new Pen(Color.FromArgb(226, 232, 240), 1);
                pe.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
            };

            void CenterCard()
            {
                card.Left = Math.Max(20, (outer.ClientSize.Width - card.Width) / 2);
                card.Top = Math.Max(20, (outer.ClientSize.Height - card.Height) / 2);
            }
            outer.Resize += (s, e) => CenterCard();

            var titleLabel = new Label
            {
                Text = "Не удалось инициализировать интерфейс WebView2",
                Font = new Font("Segoe UI Semibold", 13.5f, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                AutoSize = false,
                Left = 28,
                Top = 24,
                Width = 564,
                Height = 32
            };

            string runtimeVer = WebViewEnvironmentHelper.GetAvailableRuntimeVersionSafe();
            var descLabel = new Label
            {
                Text = $"После нескольких автоматических попыток восстановления компонент Microsoft Edge WebView2 не смог запуститься.\n\n" +
                       $"Код ошибки: 0x{ex.HResult:X8} ({ex.GetType().Name})\n" +
                       $"Сообщение: {ex.Message}\n" +
                       $"WebView2 Runtime: {runtimeVer}\n" +
                       $"Подробный журнал: {AppLogger.LogPath}",
                Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
                ForeColor = Color.FromArgb(71, 85, 105),
                AutoSize = false,
                Left = 28,
                Top = 66,
                Width = 564,
                Height = 190
            };

            var btnRetry = new Button
            {
                Text = "Повторить попытку",
                Font = new Font("Segoe UI Semibold", 9.5f, FontStyle.Bold),
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Left = 28,
                Top = 272,
                Width = 190,
                Height = 40,
                Cursor = Cursors.Hand
            };
            btnRetry.FlatAppearance.BorderSize = 0;
            btnRetry.Click += async (s, e) =>
            {
                btnRetry.Enabled = false;
                btnRetry.Text = "Инициализация...";
                await InitializeWebViewWithRetryAsync();
            };

            var btnOpenLog = new Button
            {
                Text = "Открыть app.log",
                Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
                BackColor = Color.FromArgb(241, 245, 249),
                ForeColor = Color.FromArgb(15, 23, 42),
                FlatStyle = FlatStyle.Flat,
                Left = 232,
                Top = 272,
                Width = 165,
                Height = 40,
                Cursor = Cursors.Hand
            };
            btnOpenLog.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            btnOpenLog.Click += (s, e) =>
            {
                try
                {
                    if (File.Exists(AppLogger.LogPath))
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "notepad.exe",
                            Arguments = $"\"{AppLogger.LogPath}\"",
                            UseShellExecute = true
                        });
                    }
                }
                catch { }
            };

            card.Controls.Add(titleLabel);
            card.Controls.Add(descLabel);
            card.Controls.Add(btnRetry);
            card.Controls.Add(btnOpenLog);
            outer.Controls.Add(card);
            Controls.Add(outer);
            CenterCard();
            outer.BringToFront();

            _errorFallbackPanel = outer;
        }

        private void HideInitializationErrorPanel()
        {
            var panel = _errorFallbackPanel;
            _errorFallbackPanel = null;
            if (panel != null)
            {
                try
                {
                    if (Controls.Contains(panel))
                        Controls.Remove(panel);
                    panel.Dispose();
                }
                catch { }
            }
        }

        private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (_isShuttingDown || IsDisposed || Disposing)
                return;

            try
            {
                using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                var root = doc.RootElement;
                var id = root.GetProperty("id").GetString() ?? "";
                var method = root.GetProperty("method").GetString() ?? "";

                object? result = null;
                string? error = null;

                switch (method)
                {
                    case "get_config":
                        result = _configMgr.Config;
                        break;

                    case "get_status":
                        result = new
                        {
                            is_running = _xrayMgr.IsRunning,
                            mode = _configMgr.Config.Mode ?? "proxy",
                            current_mode = _xrayMgr.CurrentMode
                        };
                        break;

                    case "set_active_server":
                        int srvIdx = root.GetProperty("args")[0].GetInt32();
                        if (srvIdx >= 0 && srvIdx < _configMgr.Config.Servers.Count)
                        {
                            _configMgr.Config.ActiveServerIndex = srvIdx;
                            _configMgr.Save();
                            if (_xrayMgr.IsRunning)
                            {
                                await Task.Run(() => _xrayMgr.RestartIfRunning(_configMgr.Config));
                            }
                            result = new { success = true, is_running = _xrayMgr.IsRunning };
                        }
                        else
                        {
                            result = new { success = false, error = "Неверный индекс сервера" };
                        }
                        break;

                    case "edit_server":
                        int editIdx = root.GetProperty("args")[0].GetInt32();
                        var srvData = root.GetProperty("args")[1];
                        if (editIdx >= 0 && editIdx < _configMgr.Config.Servers.Count)
                        {
                            var srv = _configMgr.Config.Servers[editIdx];
                            if (srvData.TryGetProperty("name", out var pName)) srv.Name = pName.GetString() ?? "";
                            if (srvData.TryGetProperty("server", out var pServer)) srv.Server = pServer.GetString() ?? "";
                            if (srvData.TryGetProperty("server_port", out var pPort)) srv.ServerPort = pPort.GetInt32();
                            if (srvData.TryGetProperty("uuid", out var pUuid)) srv.Uuid = pUuid.GetString() ?? "";
                            if (srvData.TryGetProperty("flow", out var pFlow)) srv.Flow = pFlow.GetString() ?? "";
                            if (srvData.TryGetProperty("security", out var pSec)) srv.Security = pSec.GetString() ?? "none";
                            if (srvData.TryGetProperty("sni", out var pSni)) srv.Sni = pSni.GetString() ?? "";
                            if (srvData.TryGetProperty("pbk", out var pPbk)) srv.Pbk = pPbk.GetString() ?? "";
                            if (srvData.TryGetProperty("sid", out var pSid)) srv.Sid = pSid.GetString() ?? "";
                            if (srvData.TryGetProperty("spx", out var pSpx)) srv.Spx = pSpx.GetString() ?? "";
                            if (srvData.TryGetProperty("fp", out var pFp)) srv.Fp = pFp.GetString() ?? "chrome";

                            _configMgr.Save();

                            if (_xrayMgr.IsRunning && _configMgr.Config.ActiveServerIndex == editIdx)
                            {
                                await Task.Run(() => _xrayMgr.RestartIfRunning(_configMgr.Config));
                            }
                            result = new { success = true };
                        }
                        else
                        {
                            result = new { success = false, error = "Неверный индекс сервера" };
                        }
                        break;

                    case "set_mode":
                        string newMode = root.GetProperty("args")[0].GetString() ?? "proxy";
                        _configMgr.Config.Mode = newMode;
                        _configMgr.Save();
                        if (_xrayMgr.IsRunning)
                        {
                            await Task.Run(() => _xrayMgr.RestartIfRunning(_configMgr.Config));
                        }
                        result = new { success = true, mode = newMode, is_running = _xrayMgr.IsRunning };
                        break;

                    case "get_mode":
                        result = new { mode = _configMgr.Config.Mode ?? "proxy" };
                        break;

                    case "remove_server":
                        int delIdx = root.GetProperty("args")[0].GetInt32();
                        if (delIdx >= 0 && delIdx < _configMgr.Config.Servers.Count)
                        {
                            _configMgr.Config.Servers.RemoveAt(delIdx);
                            if (_configMgr.Config.ActiveServerIndex >= _configMgr.Config.Servers.Count)
                                _configMgr.Config.ActiveServerIndex = _configMgr.Config.Servers.Count - 1;
                            _configMgr.Save();
                            result = new { success = true };
                        }
                        else
                        {
                            result = new { success = false, error = "Неверный индекс сервера" };
                        }
                        break;

                    case "import_from_clipboard":
                        string text = "";
                        try
                        {
                            if (Clipboard.ContainsText())
                                text = Clipboard.GetText();
                        }
                        catch { }

                        text = text.Trim().Replace("\ufeff", "");
                        if (string.IsNullOrEmpty(text))
                        {
                            result = new { success = false, error = "Буфер обмена пуст или не содержит текст" };
                            break;
                        }

                        var vlessLinks = new List<string>();
                        string subUrlCandidate = "";
                        foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var clean = line.Trim().Trim('"', '\'', '`', '<', '>');
                            if (clean.StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
                            {
                                vlessLinks.Add(clean);
                            }
                            else if (string.IsNullOrEmpty(subUrlCandidate) &&
                                     (clean.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                                      clean.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
                            {
                                subUrlCandidate = clean;
                            }
                        }

                        if (vlessLinks.Count == 0 && text.Contains("vless://", StringComparison.OrdinalIgnoreCase))
                        {
                            int idx = text.IndexOf("vless://", StringComparison.OrdinalIgnoreCase);
                            var extracted = text.Substring(idx).Split(new[] { ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)[0].Trim('"', '\'', '`', '<', '>');
                            if (!string.IsNullOrEmpty(extracted)) vlessLinks.Add(extracted);
                        }

                        if (vlessLinks.Count == 1)
                        {
                            var (ok, msg, err) = _configMgr.ImportVless(vlessLinks[0]);
                            if (ok) result = new { success = true, message = msg };
                            else result = new { success = false, error = err };
                        }
                        else if (vlessLinks.Count > 1)
                        {
                            int added = 0;
                            foreach (var lnk in vlessLinks)
                            {
                                var (ok, _, _) = _configMgr.ImportVless(lnk);
                                if (ok) added++;
                            }
                            if (added > 0) result = new { success = true, message = $"Добавлено серверов из буфера: {added}" };
                            else result = new { success = false, error = "Не удалось разобрать ссылки vless:// из буфера" };
                        }
                        else if (!string.IsNullOrEmpty(subUrlCandidate))
                        {
                            var subRes = await _subMgr.AddOrUpdateSubscriptionAsync(subUrlCandidate);
                            if (subRes.success)
                            {
                                if (_xrayMgr.IsRunning && subRes.activeServerAffected)
                                    await Task.Run(() => _xrayMgr.RestartIfRunning(_configMgr.Config));
                                result = new { success = true, message = subRes.message, is_subscription = true };
                            }
                            else
                            {
                                result = new { success = false, error = subRes.error };
                            }
                        }
                        else
                        {
                            string snippet = text.Length > 35 ? text.Substring(0, 35) + "..." : text;
                            result = new { success = false, error = $"В буфере не найдена ссылка vless:// или URL подписки (текст: \"{snippet}\")" };
                        }
                        break;

                    case "get_subscriptions":
                        result = new { success = true, subscriptions = _configMgr.Config.Subscriptions };
                        break;

                    case "add_subscription":
                        var addSubUrl = root.GetProperty("args")[0].GetString() ?? "";
                        var addSubName = root.GetProperty("args").GetArrayLength() > 1
                            ? (root.GetProperty("args")[1].GetString() ?? "")
                            : "";
                        var addRes = await _subMgr.AddOrUpdateSubscriptionAsync(addSubUrl, string.IsNullOrWhiteSpace(addSubName) ? null : addSubName);
                        if (addRes.success)
                        {
                            if (_xrayMgr.IsRunning && addRes.activeServerAffected)
                                await Task.Run(() => _xrayMgr.RestartIfRunning(_configMgr.Config));
                            result = new { success = true, message = addRes.message, subscription = addRes.subscription };
                        }
                        else
                        {
                            result = new { success = false, error = addRes.error };
                        }
                        break;

                    case "refresh_subscription":
                        var refSubId = root.GetProperty("args")[0].GetString() ?? "";
                        var targetSub = _configMgr.Config.Subscriptions.Find(s => s.Id == refSubId);
                        if (targetSub == null)
                        {
                            result = new { success = false, error = "Подписка не найдена" };
                        }
                        else
                        {
                            var refRes = await _subMgr.AddOrUpdateSubscriptionAsync(targetSub.Url, targetSub.Name, targetSub.Id);
                            if (refRes.success)
                            {
                                if (_xrayMgr.IsRunning && refRes.activeServerAffected)
                                    await Task.Run(() => _xrayMgr.RestartIfRunning(_configMgr.Config));
                                result = new { success = true, message = refRes.message, subscription = refRes.subscription };
                            }
                            else
                            {
                                result = new { success = false, error = refRes.error };
                            }
                        }
                        break;

                    case "refresh_all_subscriptions":
                        var allSubRes = await _subMgr.RefreshAllSubscriptionsAsync();
                        if (_xrayMgr.IsRunning && allSubRes.activeServerAffected)
                            await Task.Run(() => _xrayMgr.RestartIfRunning(_configMgr.Config));
                        result = new
                        {
                            success = allSubRes.success,
                            updated = allSubRes.updatedCount,
                            total_servers = allSubRes.totalServers,
                            errors = allSubRes.errors
                        };
                        break;

                    case "remove_subscription":
                        var delSubId = root.GetProperty("args")[0].GetString() ?? "";
                        var delRes = _subMgr.RemoveSubscription(delSubId);
                        if (delRes.success)
                        {
                            if (_xrayMgr.IsRunning && delRes.activeServerRemoved)
                            {
                                if (_configMgr.Config.Servers.Count > 0)
                                    await Task.Run(() => _xrayMgr.RestartIfRunning(_configMgr.Config));
                                else
                                    await Task.Run(() => _xrayMgr.Stop());
                            }
                            result = new { success = true, message = delRes.message };
                        }
                        else
                        {
                            result = new { success = false, error = delRes.error };
                        }
                        break;

                    case "start_proxy":
                        try
                        {
                            await Task.Run(() => _xrayMgr.Start(_configMgr.Config));
                            SafeExecuteScript($"window.updateActivePorts && window.updateActivePorts({_xrayMgr.HttpPort}, {_xrayMgr.SocksPort});");
                            result = new { success = true };
                        }
                        catch (Exception ex)
                        {
                            try
                            {
                                AppLogger.Warn($"[MainForm] Start failed ({ex.Message}), performing automatic forced retry...");
                                await Task.Delay(250);
                                await Task.Run(() =>
                                {
                                    _xrayMgr.Stop();
                                    Thread.Sleep(200);
                                    _xrayMgr.Start(_configMgr.Config);
                                });
                                SafeExecuteScript($"window.updateActivePorts && window.updateActivePorts({_xrayMgr.HttpPort}, {_xrayMgr.SocksPort});");
                                result = new { success = true };
                            }
                            catch (Exception retryEx)
                            {
                                result = new { success = false, error = retryEx.Message };
                            }
                        }
                        break;

                    case "stop_proxy":
                        await Task.Run(() => _xrayMgr.Stop());
                        result = new { success = true };
                        break;

                    case "get_bypass_rules":
                        result = new
                        {
                            custom_domains = _configMgr.Config.CustomDirectDomains,
                            default_ru_enabled = true,
                            default_rules = new[]
                            {
                                new { name = "Корпоративные сети и VPN (Россети, Cplus, Телеофис)", rule = "10.*, 172.16-31.*, *.rosseti-ural.ru, *.local", desc = "Полный обход для корпоративных ресурсов, Active Directory, Wi-Fi и VPN" },
                                new { name = "Все домены зоны .RU, .РФ, .SU", rule = "domain:ru, domain:рф, domain:su", desc = "Все государственные и коммерческие сайты РФ" },
                                new { name = "Российские IP-адреса операторов", rule = "geoip:ru", desc = "Все подсети и провайдеры РФ" },
                                new { name = "Госуслуги, Мос.ру и ведомства", rule = "gosuslugi.ru, mos.ru, nalog.gov.ru", desc = "Государственные сервисы" },
                                new { name = "Банки РФ (Сбер, Т-Банк, ВТБ, Альфа...)", rule = "sberbank.ru, tbank.ru, vtb.ru, alfabank.ru", desc = "Банковские приложения и онлайн-кабинеты" },
                                new { name = "Экосистемы Яндекс, VK, Mail.ru", rule = "yandex.ru, ya.ru, vk.com, mail.ru", desc = "Поиск, почта, музыка, видео, соцсети" },
                                new { name = "Маркетплейсы (Ozon, Wildberries, Avito...)", rule = "ozon.ru, wildberries.ru, avito.ru, market.yandex.ru", desc = "Онлайн-покупки и службы доставки" },
                                new { name = "Стриминг и видео (Кинопоиск, Rutube, Иви...)", rule = "kinopoisk.ru, rutube.ru, ivi.ru, okko.tv", desc = "Российские онлайн-кинотеатры и видео" }
                            }
                        };
                        break;

                    case "add_bypass_domain":
                        var domToAdd = root.GetProperty("args")[0].GetString() ?? "";
                        domToAdd = domToAdd.Trim().ToLowerInvariant();
                        if (domToAdd.Contains("://")) domToAdd = domToAdd.Substring(domToAdd.IndexOf("://") + 3);
                        domToAdd = domToAdd.Split('/')[0].Split(':')[0].Trim('"', '\'', '`', '<', '>');

                        if (string.IsNullOrEmpty(domToAdd))
                        {
                            result = new { success = false, error = "Пустой адрес сайта" };
                        }
                        else if (_configMgr.Config.CustomDirectDomains.Contains(domToAdd))
                        {
                            result = new { success = false, error = "Этот сайт уже есть в списке" };
                        }
                        else
                        {
                            _configMgr.Config.CustomDirectDomains.Add(domToAdd);
                            _configMgr.Save();
                            if (_xrayMgr.IsRunning)
                            {
                                SystemProxy.SetProxy(true, "127.0.0.1", _xrayMgr.HttpPort, _configMgr.Config.CustomDirectDomains);
                                await Task.Run(() => _xrayMgr.RestartIfRunning(_configMgr.Config));
                            }
                            result = new { success = true, domains = _configMgr.Config.CustomDirectDomains };
                        }
                        break;

                    case "remove_bypass_domain":
                        var domToRem = root.GetProperty("args")[0].GetString() ?? "";
                        domToRem = domToRem.Trim().ToLowerInvariant();
                        if (_configMgr.Config.CustomDirectDomains.Remove(domToRem))
                        {
                            _configMgr.Save();
                            if (_xrayMgr.IsRunning)
                            {
                                SystemProxy.SetProxy(true, "127.0.0.1", _xrayMgr.HttpPort, _configMgr.Config.CustomDirectDomains);
                                await Task.Run(() => _xrayMgr.RestartIfRunning(_configMgr.Config));
                            }
                            result = new { success = true, domains = _configMgr.Config.CustomDirectDomains };
                        }
                        else
                        {
                            result = new { success = false, error = "Сайт не найден в списке" };
                        }
                        break;

                    case "check_updates":
                        var updateList = await _updateMgr.CheckAllUpdatesAsync();
                        result = new { success = true, components = updateList, app_version = UpdateManager.CurrentAppVersion };
                        break;

                    case "update_component":
                        var compName = root.GetProperty("args")[0].GetString() ?? "";
                        result = await _updateMgr.UpdateComponentAsync(compName);
                        break;

                    case "update_all":
                        var allComps = await _updateMgr.CheckAllUpdatesAsync();
                        var resList = new List<object>();
                        foreach (var c in allComps)
                        {
                            if (c.HasUpdate)
                            {
                                var res = await _updateMgr.UpdateComponentAsync(c.Id);
                                resList.Add(res);
                            }
                        }
                        result = new { success = true, updated = resList.Count, details = resList };
                        break;

                    case "restart_app":
                        BeginInvoke(RestartApplication);
                        result = new { success = true };
                        break;

                    default:
                        error = $"Неизвестный метод: {method}";
                        break;
                }

                if (!_isShuttingDown && _isWebViewReady)
                {
                    var reply = JsonSerializer.Serialize(new { id, result, error });
                    SafePostWebMessageAsJson(reply);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("[Bridge] Error processing web message", ex);
            }
        }

        private void ShutdownResources()
        {
            if (Interlocked.Exchange(ref _resourcesCleanedUp, 1) == 1)
                return;

            _isShuttingDown = true;
            _isWebViewReady = false;

            try { _activateListenerCts.Cancel(); } catch { }

            try
            {
                _logFlushTimer.Stop();
                _logFlushTimer.Dispose();
            }
            catch { }

            // Dispose WebView2 on STA UI thread so CoreWebView2Controller closes cleanly and unlocks UserDataFolder
            try
            {
                DestroyWebViewControl();
                _webViewEnv = null;
                _activeUserDataFolder = null;
            }
            catch { }

            try
            {
                _xrayMgr.Stop();
            }
            catch { }

            try
            {
                if (_trayIcon != null)
                {
                    _trayIcon.Visible = false;
                    _trayIcon.Dispose();
                }
            }
            catch { }
        }

        private void RestartApplication()
        {
            _reallyQuit = true;
            int currentPid = Environment.ProcessId;
            var currentExe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? Path.Combine(_appDir, "bksh2ray.exe");

            AppLogger.Info($"[MainForm] Restarting application (old PID={currentPid})...");

            // Cleanly dispose WebView2 & proxy BEFORE spawning new instance so UserDataFolder lock is released
            ShutdownResources();

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = currentExe,
                    Arguments = $"--wait-pid {currentPid}",
                    WorkingDirectory = _appDir,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                AppLogger.Error("[MainForm] Failed to launch restarted instance", ex);
                MessageBox.Show($"Ошибка перезапуска: {ex.Message}", "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            ScheduleExitWatchdog();
            Close();
            Application.Exit();
        }

        private void RestoreFromTray()
        {
            if (_isShuttingDown || IsDisposed)
                return;

            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
            try
            {
                TopMost = true;
                TopMost = false;
                SetForegroundWindow(Handle);
            }
            catch { }
        }

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private void ExitApplication()
        {
            _reallyQuit = true;
            AppLogger.Info("[MainForm] Exiting application by user request.");
            ShutdownResources();
            ScheduleExitWatchdog();
            Close();
            Application.Exit();
        }

        private static void ScheduleExitWatchdog()
        {
            Task.Run(async () =>
            {
                await Task.Delay(1500);
                Environment.Exit(0);
            });
        }

        private void OnFormClosing(object? sender, FormClosingEventArgs e)
        {
            if (!_reallyQuit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }

            _reallyQuit = true;
            ShutdownResources();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ShutdownResources();
                try { _activateListenerCts.Dispose(); } catch { }
                try { _webViewInitLock.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            WindowState = FormWindowState.Normal;

            Show();
            Activate();
            BringToFront();
            try
            {
                TopMost = true;
                TopMost = false;
            }
            catch { }

            if (_webView != null && !_webView.IsDisposed)
            {
                _webView.Bounds = ClientRectangle;
                _webView.Size = ClientSize;
                _webView.BringToFront();
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_webView != null && !_webView.IsDisposed)
            {
                _webView.Bounds = ClientRectangle;
                _webView.Size = ClientSize;
            }
        }

        private static Icon CreateAppIcon(string appDir)
        {
            var icoFile = Path.Combine(appDir, "app.ico");
            if (File.Exists(icoFile))
            {
                try
                {
                    return new Icon(icoFile);
                }
                catch { }
            }

            try
            {
                var exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (exeIcon != null) return exeIcon;
            }
            catch { }

            return SystemIcons.Application;
        }

        private static readonly Regex AnsiRegex =
            new(@"\x1B(?:[@-Z\\-_]|\[[0-?]*[ -/]*[@-~])", RegexOptions.Compiled);

        public static string StripAnsi(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return AnsiRegex.Replace(text, "");
        }
    }
}
