using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;

namespace bksh2ray
{
    public class SubscriptionManager
    {
        private readonly ConfigManager _configMgr;

        public SubscriptionManager(ConfigManager configMgr)
        {
            _configMgr = configMgr;
        }

        public async Task<(bool success, string message, string? error, Subscription? subscription, bool activeServerAffected)> AddOrUpdateSubscriptionAsync(
            string url,
            string? customName = null,
            string? existingSubId = null)
        {
            try
            {
                url = (url ?? "").Trim().Trim('"', '\'', '`', '<', '>');
                if (!Uri.TryCreate(url, UriKind.Absolute, out var parsedUri) ||
                    (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
                {
                    return (false, "", "Ссылка подписки должна начинаться с http:// или https://", null, false);
                }

                // Check if subscription with the same URL already exists when adding new
                Subscription? existing = null;
                if (!string.IsNullOrWhiteSpace(existingSubId))
                {
                    existing = _configMgr.Config.Subscriptions.FirstOrDefault(s => s.Id == existingSubId);
                }
                else
                {
                    existing = _configMgr.Config.Subscriptions.FirstOrDefault(s =>
                        string.Equals(s.Url, url, StringComparison.OrdinalIgnoreCase));
                }

                var fetch = await FetchSubscriptionContentAsync(url).ConfigureAwait(false);
                if (!fetch.ok)
                {
                    return (false, "", fetch.error ?? "Не удалось загрузить подписку", null, false);
                }

                var links = ExtractLinksFromPayload(fetch.body);
                var parsedServers = new List<VlessServer>();
                int skippedOtherProtocols = 0;

                foreach (var link in links)
                {
                    if (link.StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
                    {
                        var (ok, srv, _) = ConfigManager.ParseVlessLink(link);
                        if (ok && srv != null)
                        {
                            parsedServers.Add(srv);
                        }
                    }
                    else if (link.Contains("://"))
                    {
                        skippedOtherProtocols++;
                    }
                }

                if (parsedServers.Count == 0)
                {
                    string extra = skippedOtherProtocols > 0
                        ? $" (найдено {skippedOtherProtocols} ссылок других протоколов, но bksh2ray поддерживает VLESS)"
                        : "";
                    return (false, "", $"В подписке не найдено ни одного VLESS-сервера{extra}.", null, false);
                }

                string subId = existing?.Id ?? Guid.NewGuid().ToString("N").Substring(0, 10);
                string resolvedName = !string.IsNullOrWhiteSpace(customName)
                    ? customName.Trim()
                    : !string.IsNullOrWhiteSpace(fetch.profileTitle)
                        ? fetch.profileTitle.Trim()
                        : existing != null && !string.IsNullOrWhiteSpace(existing.Name)
                            ? existing.Name
                            : parsedUri.Host;

                // Preserve active server identity & traffic stats for existing servers in this subscription
                var cfg = _configMgr.Config;
                string? activeKey = null;
                bool activeWasFromThisSub = false;
                if (cfg.ActiveServerIndex >= 0 && cfg.ActiveServerIndex < cfg.Servers.Count)
                {
                    var act = cfg.Servers[cfg.ActiveServerIndex];
                    activeKey = MakeServerKey(act);
                    activeWasFromThisSub = string.Equals(act.SubscriptionId, subId, StringComparison.OrdinalIgnoreCase);
                }

                var preservedStats = new Dictionary<string, (long totalBytes, int antiDpi, string lastIp)>(StringComparer.OrdinalIgnoreCase);
                foreach (var oldSrv in cfg.Servers.Where(s => string.Equals(s.SubscriptionId, subId, StringComparison.OrdinalIgnoreCase)))
                {
                    var key = MakeServerKey(oldSrv);
                    if (!preservedStats.ContainsKey(key))
                    {
                        preservedStats[key] = (oldSrv.TotalBytes, oldSrv.AntiDpiLevel, oldSrv.LastResolvedIp);
                    }
                }

                foreach (var srv in parsedServers)
                {
                    srv.SubscriptionId = subId;
                    srv.SubscriptionName = resolvedName;
                    var key = MakeServerKey(srv);
                    if (preservedStats.TryGetValue(key, out var st))
                    {
                        srv.TotalBytes = st.totalBytes;
                        srv.AntiDpiLevel = st.antiDpi;
                        srv.LastResolvedIp = st.lastIp;
                    }
                }

                // Replace old servers of this subscription in-place (preserving position if updating)
                int insertAt = cfg.Servers.FindIndex(s => string.Equals(s.SubscriptionId, subId, StringComparison.OrdinalIgnoreCase));
                cfg.Servers.RemoveAll(s => string.Equals(s.SubscriptionId, subId, StringComparison.OrdinalIgnoreCase));

                if (insertAt >= 0 && insertAt <= cfg.Servers.Count)
                    cfg.Servers.InsertRange(insertAt, parsedServers);
                else
                    cfg.Servers.AddRange(parsedServers);

                // Restore ActiveServerIndex cleanly
                if (cfg.Servers.Count == 0)
                {
                    cfg.ActiveServerIndex = -1;
                }
                else if (activeKey != null)
                {
                    int newIdx = cfg.Servers.FindIndex(s => string.Equals(MakeServerKey(s), activeKey, StringComparison.OrdinalIgnoreCase));
                    cfg.ActiveServerIndex = newIdx >= 0 ? newIdx : Math.Clamp(cfg.ActiveServerIndex, 0, cfg.Servers.Count - 1);
                }
                else if (cfg.ActiveServerIndex < 0 || cfg.ActiveServerIndex >= cfg.Servers.Count)
                {
                    cfg.ActiveServerIndex = 0;
                }

                var sub = existing ?? new Subscription { Id = subId };
                sub.Name = resolvedName;
                sub.Url = url;
                sub.UpdatedAt = DateTime.Now.ToString("dd.MM.yyyy HH:mm");
                sub.UploadBytes = fetch.uploadBytes;
                sub.DownloadBytes = fetch.downloadBytes;
                sub.TotalBytes = fetch.totalBytes;
                sub.ExpireTimestamp = fetch.expireTimestamp;
                sub.ServerCount = parsedServers.Count;

                if (existing == null)
                    cfg.Subscriptions.Add(sub);

                _configMgr.Save();

                string verb = existing == null ? "добавлена" : "обновлена";
                string msg = $"Подписка «{sub.Name}» {verb}: {parsedServers.Count} {PluralServers(parsedServers.Count)}";
                AppLogger.Info($"[Subscription] {msg} ({url})");
                return (true, msg, null, sub, activeWasFromThisSub);
            }
            catch (Exception ex)
            {
                AppLogger.Error("[Subscription] Failed to add/update subscription", ex);
                return (false, "", $"Ошибка загрузки подписки: {ex.Message}", null, false);
            }
        }

        public async Task<(bool success, int updatedCount, int totalServers, List<string> errors, bool activeServerAffected)> RefreshAllSubscriptionsAsync()
        {
            var subs = _configMgr.Config.Subscriptions.ToList();
            int updated = 0;
            int totalServers = 0;
            bool activeAffected = false;
            var errors = new List<string>();

            foreach (var sub in subs)
            {
                var res = await AddOrUpdateSubscriptionAsync(sub.Url, sub.Name, sub.Id).ConfigureAwait(false);
                if (res.success && res.subscription != null)
                {
                    updated++;
                    totalServers += res.subscription.ServerCount;
                    if (res.activeServerAffected) activeAffected = true;
                }
                else
                {
                    errors.Add($"{sub.Name}: {res.error}");
                }
            }

            return (updated > 0 || subs.Count == 0, updated, totalServers, errors, activeAffected);
        }

        public (bool success, string message, string? error, bool activeServerRemoved) RemoveSubscription(string subId)
        {
            var cfg = _configMgr.Config;
            var sub = cfg.Subscriptions.FirstOrDefault(s => s.Id == subId);
            if (sub == null)
                return (false, "", "Подписка не найдена", false);

            string? activeKey = null;
            bool activeRemoved = false;
            if (cfg.ActiveServerIndex >= 0 && cfg.ActiveServerIndex < cfg.Servers.Count)
            {
                var act = cfg.Servers[cfg.ActiveServerIndex];
                if (string.Equals(act.SubscriptionId, subId, StringComparison.OrdinalIgnoreCase))
                    activeRemoved = true;
                else
                    activeKey = MakeServerKey(act);
            }

            int removedCount = cfg.Servers.RemoveAll(s => string.Equals(s.SubscriptionId, subId, StringComparison.OrdinalIgnoreCase));
            cfg.Subscriptions.Remove(sub);

            if (cfg.Servers.Count == 0)
            {
                cfg.ActiveServerIndex = -1;
            }
            else if (activeKey != null)
            {
                int idx = cfg.Servers.FindIndex(s => string.Equals(MakeServerKey(s), activeKey, StringComparison.OrdinalIgnoreCase));
                cfg.ActiveServerIndex = idx >= 0 ? idx : 0;
            }
            else if (cfg.ActiveServerIndex >= cfg.Servers.Count)
            {
                cfg.ActiveServerIndex = cfg.Servers.Count - 1;
            }

            _configMgr.Save();
            return (true, $"Подписка «{sub.Name}» удалена (удалено серверов: {removedCount})", null, activeRemoved);
        }

        private static string MakeServerKey(VlessServer s) =>
            $"{s.Server?.Trim().ToLowerInvariant()}:{s.ServerPort}:{s.Uuid?.Trim().ToLowerInvariant()}";

        private static string PluralServers(int count)
        {
            int mod100 = count % 100;
            int mod10 = count % 10;
            if (mod100 >= 11 && mod100 <= 14) return "серверов";
            if (mod10 == 1) return "сервер";
            if (mod10 >= 2 && mod10 <= 4) return "сервера";
            return "серверов";
        }

        private async Task<(bool ok, string body, string? profileTitle, long uploadBytes, long downloadBytes, long totalBytes, long expireTimestamp, string? error)> FetchSubscriptionContentAsync(string url)
        {
            var uri = new Uri(url);
            int targetPort = uri.Port > 0 ? uri.Port : (uri.Scheme == Uri.UriSchemeHttps ? 443 : 80);

            // Resolve fresh IP via encrypted DoH/DoT first to bypass stale Windows/ISP DNS caches & blocks
            string? dohResolvedIp = null;
            if (!IPAddress.TryParse(uri.Host, out _))
            {
                try
                {
                    var probeSrv = new VlessServer { Server = uri.Host, ServerPort = targetPort };
                    var res = await DnsFailoverManager.ResolveServerEndpointAsync(probeSrv, timeoutMs: 2800).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(res.PrimaryIp))
                    {
                        dohResolvedIp = res.PrimaryIp;
                        AppLogger.Info($"[Subscription] DoH resolved {uri.Host} -> {dohResolvedIp} ({res.ResolverSource})");
                    }
                }
                catch { }
            }

            // Attempt order: 1) Fresh DoH IP direct, 2) System proxy (when VPN is active), 3) Plain direct OS DNS
            var strategies = new List<(string Name, bool UseDohIp, bool UseProxy)>();
            if (!string.IsNullOrEmpty(dohResolvedIp))
                strategies.Add(("DoH-Direct", true, false));
            strategies.Add(("SystemProxy", false, true));
            strategies.Add(("PlainDirect", false, false));

            Exception? lastEx = null;
            string? lastHttpError = null;

            foreach (var strat in strategies)
            {
                try
                {
                    using HttpMessageHandler handler = strat.UseDohIp
                        ? new SocketsHttpHandler
                        {
                            AllowAutoRedirect = true,
                            UseProxy = false,
                            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                            SslOptions = new SslClientAuthenticationOptions
                            {
                                RemoteCertificateValidationCallback = (sender, cert, chain, errors) => true
                            },
                            ConnectCallback = async (ctx, ct) =>
                            {
                                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                                {
                                    NoDelay = true
                                };
                                try
                                {
                                    if (string.Equals(ctx.DnsEndPoint.Host, uri.Host, StringComparison.OrdinalIgnoreCase) &&
                                        IPAddress.TryParse(dohResolvedIp, out var ip))
                                    {
                                        await socket.ConnectAsync(ip, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        await socket.ConnectAsync(ctx.DnsEndPoint, ct).ConfigureAwait(false);
                                    }
                                    return new NetworkStream(socket, ownsSocket: true);
                                }
                                catch
                                {
                                    socket.Dispose();
                                    throw;
                                }
                            }
                        }
                        : new HttpClientHandler
                        {
                            AllowAutoRedirect = true,
                            UseProxy = strat.UseProxy,
                            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
                        };

                    using var client = new HttpClient(handler)
                    {
                        Timeout = TimeSpan.FromSeconds(15)
                    };
                    client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"v2rayNG/1.9.16 v2rayN/7.0 bksh2ray/{UpdateManager.CurrentAppVersion}");
                    client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");

                    using var resp = await client.GetAsync(url).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        lastHttpError = $"Сервер подписки вернул HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})";
                        AppLogger.Warn($"[Subscription] Strategy '{strat.Name}' returned HTTP {(int)resp.StatusCode} for {url}");
                        // Try next strategy (e.g. if stale DNS hit old server returning 404, DoH/proxy may succeed)
                        continue;
                    }

                    string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);

                    // Parse Profile-Title header (supports base64: prefix and URL encoding)
                    string? profileTitle = null;
                    if (resp.Headers.TryGetValues("Profile-Title", out var titleVals) ||
                        resp.Content.Headers.TryGetValues("Profile-Title", out titleVals))
                    {
                        var rawTitle = titleVals.FirstOrDefault()?.Trim();
                        if (!string.IsNullOrEmpty(rawTitle))
                        {
                            if (rawTitle.StartsWith("base64:", StringComparison.OrdinalIgnoreCase))
                            {
                                var b64 = rawTitle.Substring(7).Trim();
                                var decoded = TryDecodeBase64ToUtf8(b64);
                                if (!string.IsNullOrWhiteSpace(decoded))
                                    profileTitle = decoded.Trim();
                            }
                            else
                            {
                                profileTitle = HttpUtility.UrlDecode(rawTitle).Trim();
                            }
                        }
                    }

                    // Fallback: Content-Disposition filename
                    if (string.IsNullOrWhiteSpace(profileTitle) && resp.Content.Headers.ContentDisposition?.FileNameStar != null)
                    {
                        profileTitle = resp.Content.Headers.ContentDisposition.FileNameStar.Trim().Trim('"');
                    }

                    // Parse Subscription-Userinfo: upload=...; download=...; total=...; expire=...
                    long up = 0, down = 0, total = 0, expire = 0;
                    if (resp.Headers.TryGetValues("Subscription-Userinfo", out var uiVals) ||
                        resp.Content.Headers.TryGetValues("Subscription-Userinfo", out uiVals))
                    {
                        var header = uiVals.FirstOrDefault() ?? "";
                        ParseUserInfoHeader(header, out up, out down, out total, out expire);
                    }

                    return (true, body, profileTitle, up, down, total, expire, null);
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    AppLogger.Warn($"[Subscription] Strategy '{strat.Name}' failed for {url}: {ex.Message}");
                }
            }

            return (false, "", null, 0, 0, 0, 0, lastHttpError ?? lastEx?.Message ?? "Не удалось подключиться к серверу подписки");
        }

        private static void ParseUserInfoHeader(string header, out long upload, out long download, out long total, out long expire)
        {
            upload = 0;
            download = 0;
            total = 0;
            expire = 0;

            foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length != 2) continue;
                var key = kv[0].Trim().ToLowerInvariant();
                if (!long.TryParse(kv[1].Trim(), out long val)) continue;

                switch (key)
                {
                    case "upload": upload = val; break;
                    case "download": download = val; break;
                    case "total": total = val; break;
                    case "expire": expire = val; break;
                }
            }
        }

        private static List<string> ExtractLinksFromPayload(string rawBody)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(rawBody))
                return result;

            string text = rawBody.Trim().Replace("\ufeff", "");

            // If payload does not directly contain protocol links, attempt Base64 decoding
            if (!text.Contains("://", StringComparison.Ordinal))
            {
                var decoded = TryDecodeBase64ToUtf8(text);
                if (!string.IsNullOrWhiteSpace(decoded))
                    text = decoded;
            }

            foreach (var rawLine in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim().Trim('"', '\'', '`', '<', '>');
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#"))
                    continue;

                if (line.Contains("://", StringComparison.Ordinal))
                {
                    result.Add(line);
                }
            }

            return result;
        }

        private static string? TryDecodeBase64ToUtf8(string input)
        {
            try
            {
                string clean = Regex.Replace(input, @"\s+", "");
                clean = clean.Replace('-', '+').Replace('_', '/');
                int mod = clean.Length % 4;
                if (mod == 2) clean += "==";
                else if (mod == 3) clean += "=";
                else if (mod == 1) return null;

                byte[] bytes = Convert.FromBase64String(clean);
                return Encoding.UTF8.GetString(bytes);
            }
            catch
            {
                return null;
            }
        }
    }
}
