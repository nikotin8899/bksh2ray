using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace bksh2ray
{
    public enum DnsIssueKind
    {
        None = 0,
        ResolverFailure = 1,
        ServerEndpointFailure = 2
    }

    public sealed class DnsProfileDefinition
    {
        public int Index { get; init; }
        public string Name { get; init; } = "";
        public string ShortDescription { get; init; } = "";
        public bool IsDohOnly { get; init; }

        // Remote (proxied via VLESS tunnel)
        public string RemoteType { get; init; } = "https"; // "https" or "tcp"
        public string RemoteServerIp { get; init; } = "1.1.1.1";
        public int RemotePort { get; init; } = 443;
        public string RemoteTlsSni { get; init; } = "cloudflare-dns.com";
        public string RemoteFallbackTcpIp { get; init; } = "1.0.0.1";

        // Direct (Russian / non-VPN public domains)
        public string DirectType { get; init; } = "udp"; // "https", "tcp", "udp"
        public string DirectServerIp { get; init; } = "77.88.8.8";
        public int DirectPort { get; init; } = 53;
        public string DirectTlsSni { get; init; } = "common.dot.dns.yandex.net";
    }

    public sealed class ServerResolutionResult
    {
        public string OriginalHost { get; init; } = "";
        public string PrimaryIp { get; init; } = "";
        public List<string> AllIps { get; init; } = new();
        public string ResolverSource { get; init; } = "";
        public bool TcpPortReachable { get; init; }
        public bool UsedDohOrDot { get; init; }
        public bool PlainDnsFailed { get; init; }
    }

    internal static class DnsFailoverManager
    {
        public static readonly IReadOnlyList<DnsProfileDefinition> Profiles = new List<DnsProfileDefinition>
        {
            new()
            {
                Index = 0,
                Name = "Гибридный DoH + Яндекс (Cloudflare / 77.88.8.8)",
                ShortDescription = "DoH 1.1.1.1 через туннель + Яндекс UDP для РФ",
                IsDohOnly = false,
                RemoteType = "https",
                RemoteServerIp = "1.1.1.1",
                RemotePort = 443,
                RemoteTlsSni = "cloudflare-dns.com",
                RemoteFallbackTcpIp = "1.0.0.1",
                DirectType = "udp",
                DirectServerIp = "77.88.8.8",
                DirectPort = 53,
                DirectTlsSni = "common.dot.dns.yandex.net"
            },
            new()
            {
                Index = 1,
                Name = "Защищённый DoH HTTPS-443 (Google + Яндекс DoH)",
                ShortDescription = "Полностью шифрованный DNS по порту 443 (обход блокировки UDP 53)",
                IsDohOnly = true,
                RemoteType = "https",
                RemoteServerIp = "8.8.8.8",
                RemotePort = 443,
                RemoteTlsSni = "dns.google",
                RemoteFallbackTcpIp = "8.8.4.4",
                DirectType = "https",
                DirectServerIp = "77.88.8.8",
                DirectPort = 443,
                DirectTlsSni = "common.dot.dns.yandex.net"
            },
            new()
            {
                Index = 2,
                Name = "Защищённый DoH Quad9 + AdGuard (9.9.9.9 / 94.140.14.14)",
                ShortDescription = "Шифрованный DoH Quad9 и AdGuard по HTTPS 443",
                IsDohOnly = true,
                RemoteType = "https",
                RemoteServerIp = "9.9.9.9",
                RemotePort = 443,
                RemoteTlsSni = "dns.quad9.net",
                RemoteFallbackTcpIp = "149.112.112.112",
                DirectType = "https",
                DirectServerIp = "94.140.14.14",
                DirectPort = 443,
                DirectTlsSni = "dns.adguard-dns.com"
            },
            new()
            {
                Index = 3,
                Name = "Анти-фильтр DoH (AliDNS 223.5.5.5 + Cloudflare 1.0.0.1)",
                ShortDescription = "Шифрованный DoH через азиатский узел AliDNS + 1.0.0.1",
                IsDohOnly = true,
                RemoteType = "https",
                RemoteServerIp = "1.0.0.1",
                RemotePort = 443,
                RemoteTlsSni = "cloudflare-dns.com",
                RemoteFallbackTcpIp = "223.5.5.5",
                DirectType = "https",
                DirectServerIp = "223.5.5.5",
                DirectPort = 443,
                DirectTlsSni = "dns.alidns.com"
            },
            new()
            {
                Index = 4,
                Name = "Прямой TCP-DNS (8.8.8.8 / 77.88.8.1 TCP:53)",
                ShortDescription = "Лёгкий DNS поверх TCP 53 без накладных расходов HTTPS",
                IsDohOnly = false,
                RemoteType = "tcp",
                RemoteServerIp = "8.8.8.8",
                RemotePort = 53,
                RemoteTlsSni = "dns.google",
                RemoteFallbackTcpIp = "1.1.1.1",
                DirectType = "tcp",
                DirectServerIp = "77.88.8.1",
                DirectPort = 53,
                DirectTlsSni = "common.dot.dns.yandex.net"
            }
        };

        public static DnsProfileDefinition GetProfile(int index)
        {
            if (index < 0 || index >= Profiles.Count)
                return Profiles[0];
            return Profiles[index];
        }

        public static List<string> GetAllDirectDnsIps()
        {
            var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "77.88.8.8/32",
                "77.88.8.1/32",
                "94.140.14.14/32",
                "94.140.15.15/32",
                "223.5.5.5/32",
                "223.6.6.6/32"
            };

            foreach (var nicDns in GetPhysicalInterfaceDnsServers())
            {
                ips.Add($"{nicDns}/32");
            }

            return ips.ToList();
        }

        public static List<string> GetPhysicalInterfaceDnsServers()
        {
            var result = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (ni.Name.Contains("tun", StringComparison.OrdinalIgnoreCase) ||
                        ni.Name.Contains("bksh_", StringComparison.OrdinalIgnoreCase) ||
                        ni.Description.Contains("tun", StringComparison.OrdinalIgnoreCase) ||
                        ni.Description.Contains("wintun", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var props = ni.GetIPProperties();
                    bool hasPhysicalGateway = props.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !g.Address.Equals(IPAddress.Any) &&
                        !g.Address.ToString().StartsWith("172.18."));

                    if (!hasPhysicalGateway) continue;

                    foreach (var dns in props.DnsAddresses)
                    {
                        if (dns.AddressFamily == AddressFamily.InterNetwork)
                        {
                            var str = dns.ToString();
                            if (!str.StartsWith("127.") && !str.StartsWith("172.18.") && !result.Contains(str))
                                result.Add(str);
                        }
                    }
                }
            }
            catch { }
            return result;
        }

        /// <summary>
        /// Multi-channel bootstrap resolver for VLESS server domain.
        /// Queries DoH (HTTPS 443), DoT (TLS 853), TCP 53, UDP 53, System DNS, and Cached IP,
        /// then verifies real TCP reachability on the VLESS server port.
        /// </summary>
        public static async Task<ServerResolutionResult> ResolveServerEndpointAsync(
            VlessServer server,
            int timeoutMs = 2800)
        {
            var rawHost = (server.Server ?? "").Trim();
            int port = server.ServerPort > 0 ? server.ServerPort : 443;

            if (string.IsNullOrEmpty(rawHost))
            {
                return new ServerResolutionResult { OriginalHost = rawHost };
            }

            if (IPAddress.TryParse(rawHost, out var literalIp))
            {
                bool ok = await VerifyTcpConnectAsync(literalIp.ToString(), port, 1200).ConfigureAwait(false);
                return new ServerResolutionResult
                {
                    OriginalHost = rawHost,
                    PrimaryIp = literalIp.ToString(),
                    AllIps = new List<string> { literalIp.ToString() },
                    ResolverSource = "IP-адрес",
                    TcpPortReachable = ok
                };
            }

            using var cts = new CancellationTokenSource(timeoutMs);
            var candidates = new ConcurrentBag<(string Ip, string Source, int Priority)>();
            int plainSuccessCount = 0;
            int encryptedSuccessCount = 0;

            async Task RunProbeAsync(string name, int priority, bool encrypted, Func<CancellationToken, Task<List<string>>> probe)
            {
                try
                {
                    var ips = await probe(cts.Token).ConfigureAwait(false);
                    bool anyValid = false;
                    foreach (var ip in ips)
                    {
                        if (IsValidPublicUnicastIpv4(ip))
                        {
                            candidates.Add((ip, name, priority));
                            anyValid = true;
                        }
                    }
                    if (anyValid)
                    {
                        if (encrypted) Interlocked.Increment(ref encryptedSuccessCount);
                        else Interlocked.Increment(ref plainSuccessCount);
                    }
                }
                catch { }
            }

            // Launch encrypted (DoH/DoT) and direct TCP/UDP/System resolvers concurrently
            var tasks = new List<Task>
            {
                // Encrypted DoH over raw IP:443 + genuine TLS SNI (zero system DNS required, bypasses UDP/TCP 53 blocks)
                RunProbeAsync("Яндекс DoH (HTTPS 443)", 1, true, ct => QueryDohWireAsync("77.88.8.8", 443, "common.dot.dns.yandex.net", "/dns-query", rawHost, ct)),
                RunProbeAsync("Cloudflare DoH (HTTPS 443)", 1, true, ct => QueryDohWireAsync("1.1.1.1", 443, "cloudflare-dns.com", "/dns-query", rawHost, ct)),
                RunProbeAsync("AliDNS DoH (HTTPS 443)", 1, true, ct => QueryDohWireAsync("223.5.5.5", 443, "dns.alidns.com", "/dns-query", rawHost, ct)),
                RunProbeAsync("Google DoH (HTTPS 443)", 1, true, ct => QueryDohWireAsync("8.8.8.8", 443, "dns.google", "/dns-query", rawHost, ct)),
                RunProbeAsync("AdGuard DoH (HTTPS 443)", 2, true, ct => QueryDohWireAsync("94.140.14.14", 443, "dns.adguard-dns.com", "/dns-query", rawHost, ct)),

                // Encrypted DoT (TLS 853)
                RunProbeAsync("Яндекс DoT (TLS 853)", 2, true, ct => QueryDotWireAsync("77.88.8.8", 853, "common.dot.dns.yandex.net", rawHost, ct)),
                RunProbeAsync("AliDNS DoT (TLS 853)", 2, true, ct => QueryDotWireAsync("223.5.5.5", 853, "dns.alidns.com", rawHost, ct)),

                // Direct TCP 53
                RunProbeAsync("Яндекс TCP:53", 3, false, ct => QueryTcpDnsAsync("77.88.8.8", 53, rawHost, ct)),
                RunProbeAsync("Google TCP:53", 3, false, ct => QueryTcpDnsAsync("8.8.8.8", 53, rawHost, ct)),

                // Direct UDP 53 + OS DNS
                RunProbeAsync("Яндекс UDP:53", 4, false, ct => QueryUdpDnsAsync("77.88.8.8", 53, rawHost, ct)),
                RunProbeAsync("Системный DNS", 5, false, async ct =>
                {
                    var addrs = await Dns.GetHostAddressesAsync(rawHost, ct).ConfigureAwait(false);
                    return addrs
                        .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                        .Select(a => a.ToString())
                        .ToList();
                })
            };

            // Wait up to 900ms once we already have at least one encrypted answer, or full timeout if still waiting
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs && !tasks.All(t => t.IsCompleted))
            {
                if (encryptedSuccessCount > 0 && sw.ElapsedMilliseconds >= 450)
                    break;
                if (!candidates.IsEmpty && sw.ElapsedMilliseconds >= 950)
                    break;
                await Task.Delay(50).ConfigureAwait(false);
            }

            // Include cached LastResolvedIp as last-resort candidate
            if (!string.IsNullOrWhiteSpace(server.LastResolvedIp) && IsValidPublicUnicastIpv4(server.LastResolvedIp))
            {
                candidates.Add((server.LastResolvedIp.Trim(), "Кэш последнего рабочего IP", 6));
            }

            // Deduplicate IPs ordered by best (lowest) priority, favoring encrypted DoH/DoT consensus
            var grouped = candidates
                .GroupBy(c => c.Ip)
                .Select(g => new
                {
                    Ip = g.Key,
                    BestPriority = g.Min(x => x.Priority),
                    BestSource = g.OrderBy(x => x.Priority).First().Source,
                    Votes = g.Count()
                })
                .OrderBy(x => x.BestPriority)
                .ThenByDescending(x => x.Votes)
                .ToList();

            if (grouped.Count == 0)
            {
                return new ServerResolutionResult
                {
                    OriginalHost = rawHost,
                    PlainDnsFailed = true
                };
            }

            var allIps = grouped.Select(g => g.Ip).ToList();

            // Probe TCP reachability on server port across top candidate IPs in parallel
            var probeTasks = grouped.Take(4).Select(async item =>
            {
                bool reachable = await VerifyTcpConnectAsync(item.Ip, port, 1400).ConfigureAwait(false);
                return (item.Ip, item.BestSource, item.BestPriority, Reachable: reachable);
            }).ToList();

            var probeResults = await Task.WhenAll(probeTasks).ConfigureAwait(false);
            var bestReachable = probeResults
                .Where(r => r.Reachable)
                .OrderBy(r => r.BestPriority)
                .FirstOrDefault();

            string chosenIp = !string.IsNullOrEmpty(bestReachable.Ip) ? bestReachable.Ip : grouped[0].Ip;
            string chosenSource = !string.IsNullOrEmpty(bestReachable.Ip) ? bestReachable.BestSource : grouped[0].BestSource;
            bool chosenReachable = !string.IsNullOrEmpty(bestReachable.Ip);
            bool usedEncrypted = (!string.IsNullOrEmpty(bestReachable.Ip) ? bestReachable.BestPriority : grouped[0].BestPriority) <= 2;

            // Put chosenIp first in AllIps
            allIps.Remove(chosenIp);
            allIps.Insert(0, chosenIp);

            return new ServerResolutionResult
            {
                OriginalHost = rawHost,
                PrimaryIp = chosenIp,
                AllIps = allIps,
                ResolverSource = chosenSource,
                TcpPortReachable = chosenReachable,
                UsedDohOrDot = usedEncrypted,
                PlainDnsFailed = plainSuccessCount == 0 && encryptedSuccessCount > 0
            };
        }

        /// <summary>
        /// Benchmarks alternate DNS profiles on the current network and picks the fastest healthy one.
        /// </summary>
        public static async Task<DnsProfileDefinition> SelectBestAlternateProfileAsync(
            int currentProfileIndex,
            HashSet<int>? recentlyFailedIndices = null)
        {
            using var cts = new CancellationTokenSource(1500);
            const string testDomain = "ya.ru";

            var candidateProfiles = Profiles
                .Where(p => p.Index != currentProfileIndex)
                .ToList();

            var benchTasks = candidateProfiles.Select(async profile =>
            {
                var sw = Stopwatch.StartNew();
                bool ok = false;
                try
                {
                    List<string> ips;
                    if (profile.DirectType == "https")
                    {
                        ips = await QueryDohWireAsync(
                            profile.DirectServerIp,
                            profile.DirectPort,
                            profile.DirectTlsSni,
                            "/dns-query",
                            testDomain,
                            cts.Token).ConfigureAwait(false);
                    }
                    else if (profile.DirectType == "tcp")
                    {
                        ips = await QueryTcpDnsAsync(profile.DirectServerIp, profile.DirectPort, testDomain, cts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        ips = await QueryUdpDnsAsync(profile.DirectServerIp, profile.DirectPort, testDomain, cts.Token).ConfigureAwait(false);
                    }
                    ok = ips.Any(IsValidPublicUnicastIpv4);
                }
                catch
                {
                    ok = false;
                }
                sw.Stop();

                long scoreMs = ok ? sw.ElapsedMilliseconds : 99_999;
                if (recentlyFailedIndices != null && recentlyFailedIndices.Contains(profile.Index))
                {
                    scoreMs += 5_000;
                }
                return (Profile: profile, Ok: ok, ScoreMs: scoreMs);
            }).ToList();

            var results = await Task.WhenAll(benchTasks).ConfigureAwait(false);
            var winner = results
                .OrderBy(r => r.ScoreMs)
                .ThenBy(r => (r.Profile.Index - currentProfileIndex + Profiles.Count) % Profiles.Count)
                .First();

            if (!winner.Ok)
            {
                // Deterministic round-robin if direct probes all timed out
                int nextIdx = (currentProfileIndex + 1) % Profiles.Count;
                return GetProfile(nextIdx);
            }

            return winner.Profile;
        }

        public static void FlushWindowsDnsCache()
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = "ipconfig.exe",
                    Arguments = "/flushdns",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                p?.WaitForExit(1500);
            }
            catch { }
        }

        /// <summary>
        /// Classifies log lines from Xray and Sing-box to detect DNS resolving errors/warnings
        /// or VLESS server hostname/connection failures without false positives on normal traffic.
        /// </summary>
        public static DnsIssueKind ClassifyDnsLogIssue(string line, string? vlessServerHost, out string reason)
        {
            reason = "";
            if (string.IsNullOrWhiteSpace(line))
                return DnsIssueKind.None;

            // Ignore our own watchdog messages and benign info lines
            if (line.Contains("[DNS-", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("dns: exchanged ", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("dns: cached ", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("inbound DNS packet", StringComparison.OrdinalIgnoreCase))
            {
                return DnsIssueKind.None;
            }

            // 1. Direct failure resolving or dialing the VLESS server itself
            if (!string.IsNullOrWhiteSpace(vlessServerHost) &&
                !IPAddress.TryParse(vlessServerHost, out _) &&
                line.Contains(vlessServerHost, StringComparison.OrdinalIgnoreCase))
            {
                if (ContainsAny(line,
                    "no such host",
                    "lookup ",
                    "failed to resolve",
                    "i/o timeout",
                    "context deadline exceeded",
                    "connection refused",
                    "network is unreachable",
                    "wsarecv",
                    "connectex"))
                {
                    reason = $"не удалось разрешить или подключиться к серверу {vlessServerHost}";
                    return DnsIssueKind.ServerEndpointFailure;
                }
            }

            // Xray VLESS outbound connection failure (e.g. cached/resolved server IP unreachable or blocked)
            if (line.Contains("proxy/vless/outbound", StringComparison.OrdinalIgnoreCase) &&
                ContainsAny(line, "failed to find an available destination", "dial tcp", "i/o timeout", "connectex"))
            {
                reason = "сбой подключения к VLESS-серверу";
                return DnsIssueKind.ServerEndpointFailure;
            }

            // 2. Sing-box DNS errors & warnings
            if (line.Contains("dns:", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("app/dns", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("dns client", StringComparison.OrdinalIgnoreCase))
            {
                // Ignore isolated NXDOMAIN ("NameError" / "rcode: 3") unless upstream itself failed
                if (ContainsAny(line,
                    "exchange failed",
                    "lookup failed",
                    "failed to retrieve response",
                    "i/o timeout",
                    "context deadline exceeded",
                    "SERVFAIL",
                    "REFUSED",
                    "connection refused",
                    "connection reset",
                    "unexpected EOF",
                    "EOF",
                    "empty response",
                    "network is unreachable",
                    "tls: ",
                    "server misbehaving"))
                {
                    reason = ExtractShortReason(line);
                    return DnsIssueKind.ResolverFailure;
                }
            }

            // 3. Go net.Resolver / dial lookup errors
            if (ContainsAny(line, "dial tcp: lookup ", "dial udp: lookup ", "lookup ") &&
                ContainsAny(line, "i/o timeout", "server misbehaving", "Temporary failure", "getaddrinfow", "no such host", "wsarecv"))
            {
                reason = ExtractShortReason(line);
                return DnsIssueKind.ResolverFailure;
            }

            // 4. Port 53 transport failures
            if (line.Contains(":53", StringComparison.Ordinal) &&
                ContainsAny(line, "i/o timeout", "connectex", "connection refused", "unreachable", "reset by peer"))
            {
                reason = "таймаут или блокировка порта 53";
                return DnsIssueKind.ResolverFailure;
            }

            return DnsIssueKind.None;
        }

        private static string ExtractShortReason(string line)
        {
            if (line.Contains("i/o timeout", StringComparison.OrdinalIgnoreCase)) return "таймаут DNS-запроса";
            if (line.Contains("deadline exceeded", StringComparison.OrdinalIgnoreCase)) return "превышено время ожидания DNS";
            if (line.Contains("SERVFAIL", StringComparison.OrdinalIgnoreCase)) return "ошибка сервера DNS (SERVFAIL)";
            if (line.Contains("REFUSED", StringComparison.OrdinalIgnoreCase)) return "DNS-сервер отклонил запрос (REFUSED)";
            if (line.Contains("connection refused", StringComparison.OrdinalIgnoreCase)) return "соединение с DNS отклонено";
            if (line.Contains("exchange failed", StringComparison.OrdinalIgnoreCase)) return "ошибка обмена с DNS-сервером";
            if (line.Contains("no such host", StringComparison.OrdinalIgnoreCase)) return "ошибка разрешения имени хоста";
            if (line.Contains("EOF", StringComparison.OrdinalIgnoreCase)) return "обрыв соединения с DNS (EOF)";
            return "ошибка резолвинга DNS";
        }

        private static bool ContainsAny(string text, params string[] patterns)
        {
            foreach (var p in patterns)
            {
                if (text.Contains(p, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static async Task<bool> VerifyTcpConnectAsync(string ip, int port, int timeoutMs)
        {
            try
            {
                using var cts = new CancellationTokenSource(timeoutMs);
                using var client = new TcpClient(AddressFamily.InterNetwork);
                await client.ConnectAsync(IPAddress.Parse(ip), port, cts.Token).ConfigureAwait(false);
                return client.Connected;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsValidPublicUnicastIpv4(string ipString)
        {
            if (!IPAddress.TryParse(ipString, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
                return false;

            byte[] b = ip.GetAddressBytes();
            if (b[0] == 0 || b[0] == 10 || b[0] == 127) return false;
            if (b[0] == 169 && b[1] == 254) return false;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;
            if (b[0] == 192 && b[1] == 168) return false;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false; // CGNAT
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false; // Fake-IP / benchmark range
            if (b[0] >= 224) return false; // Multicast / reserved
            return true;
        }

        // --- Raw RFC 1035 / RFC 8484 / RFC 7858 DNS Wire Queries (Zero OS DNS Dependency) ---

        private static async Task<List<string>> QueryDohWireAsync(
            string serverIp,
            int port,
            string tlsHost,
            string path,
            string domain,
            CancellationToken ct)
        {
            byte[] dnsQuery = BuildDnsAQuery(domain, id: 0);
            string base64Url = Convert.ToBase64String(dnsQuery)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');

            using var tcp = new TcpClient(AddressFamily.InterNetwork);
            await tcp.ConnectAsync(IPAddress.Parse(serverIp), port, ct).ConfigureAwait(false);

            using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            var sslOptions = new SslClientAuthenticationOptions
            {
                TargetHost = tlsHost,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            };
            await ssl.AuthenticateAsClientAsync(sslOptions, ct).ConfigureAwait(false);

            string req =
                $"GET {path}?dns={base64Url} HTTP/1.1\r\n" +
                $"Host: {tlsHost}\r\n" +
                "Accept: application/dns-message\r\n" +
                "User-Agent: Mozilla/5.0\r\n" +
                "Connection: close\r\n\r\n";

            byte[] reqBytes = Encoding.ASCII.GetBytes(req);
            await ssl.WriteAsync(reqBytes, ct).ConfigureAwait(false);
            await ssl.FlushAsync(ct).ConfigureAwait(false);

            using var ms = new MemoryStream();
            byte[] buf = new byte[4096];
            int read;
            while ((read = await ssl.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                ms.Write(buf, 0, read);
                if (ms.Length > 16384) break;
            }

            byte[] rawHttp = ms.ToArray();
            int headerEnd = FindHttpHeaderEnd(rawHttp);
            if (headerEnd < 0)
                return new List<string>();

            string headerText = Encoding.ASCII.GetString(rawHttp, 0, headerEnd);
            if (!headerText.StartsWith("HTTP/1.1 200", StringComparison.OrdinalIgnoreCase) &&
                !headerText.StartsWith("HTTP/1.0 200", StringComparison.OrdinalIgnoreCase))
            {
                return new List<string>();
            }

            int bodyOffset = headerEnd + 4;
            int bodyLen = rawHttp.Length - bodyOffset;
            if (bodyLen <= 12)
                return new List<string>();

            byte[] body;
            if (headerText.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase))
            {
                body = DecodeChunkedBody(rawHttp, bodyOffset);
            }
            else
            {
                body = new byte[bodyLen];
                Buffer.BlockCopy(rawHttp, bodyOffset, body, 0, bodyLen);
            }

            return ParseDnsAResponse(body);
        }

        private static async Task<List<string>> QueryDotWireAsync(
            string serverIp,
            int port,
            string tlsHost,
            string domain,
            CancellationToken ct)
        {
            ushort txId = (ushort)Random.Shared.Next(1, 65535);
            byte[] dnsQuery = BuildDnsAQuery(domain, txId);

            using var tcp = new TcpClient(AddressFamily.InterNetwork);
            await tcp.ConnectAsync(IPAddress.Parse(serverIp), port, ct).ConfigureAwait(false);

            using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = tlsHost,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, ct).ConfigureAwait(false);

            byte[] framed = new byte[dnsQuery.Length + 2];
            framed[0] = (byte)(dnsQuery.Length >> 8);
            framed[1] = (byte)(dnsQuery.Length & 0xFF);
            Buffer.BlockCopy(dnsQuery, 0, framed, 2, dnsQuery.Length);

            await ssl.WriteAsync(framed, ct).ConfigureAwait(false);
            await ssl.FlushAsync(ct).ConfigureAwait(false);

            byte[] lenBuf = new byte[2];
            await ReadExactAsync(ssl, lenBuf, 2, ct).ConfigureAwait(false);
            int respLen = (lenBuf[0] << 8) | lenBuf[1];
            if (respLen <= 12 || respLen > 8192)
                return new List<string>();

            byte[] resp = new byte[respLen];
            await ReadExactAsync(ssl, resp, respLen, ct).ConfigureAwait(false);
            return ParseDnsAResponse(resp);
        }

        private static async Task<List<string>> QueryTcpDnsAsync(
            string serverIp,
            int port,
            string domain,
            CancellationToken ct)
        {
            ushort txId = (ushort)Random.Shared.Next(1, 65535);
            byte[] dnsQuery = BuildDnsAQuery(domain, txId);

            using var tcp = new TcpClient(AddressFamily.InterNetwork);
            await tcp.ConnectAsync(IPAddress.Parse(serverIp), port, ct).ConfigureAwait(false);
            var stream = tcp.GetStream();

            byte[] framed = new byte[dnsQuery.Length + 2];
            framed[0] = (byte)(dnsQuery.Length >> 8);
            framed[1] = (byte)(dnsQuery.Length & 0xFF);
            Buffer.BlockCopy(dnsQuery, 0, framed, 2, dnsQuery.Length);

            await stream.WriteAsync(framed, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);

            byte[] lenBuf = new byte[2];
            await ReadExactAsync(stream, lenBuf, 2, ct).ConfigureAwait(false);
            int respLen = (lenBuf[0] << 8) | lenBuf[1];
            if (respLen <= 12 || respLen > 8192)
                return new List<string>();

            byte[] resp = new byte[respLen];
            await ReadExactAsync(stream, resp, respLen, ct).ConfigureAwait(false);
            return ParseDnsAResponse(resp);
        }

        private static async Task<List<string>> QueryUdpDnsAsync(
            string serverIp,
            int port,
            string domain,
            CancellationToken ct)
        {
            ushort txId = (ushort)Random.Shared.Next(1, 65535);
            byte[] dnsQuery = BuildDnsAQuery(domain, txId);

            using var udp = new UdpClient(AddressFamily.InterNetwork);
            var endpoint = new IPEndPoint(IPAddress.Parse(serverIp), port);
            await udp.SendAsync(dnsQuery, endpoint, ct).ConfigureAwait(false);
            var res = await udp.ReceiveAsync(ct).ConfigureAwait(false);
            if (res.Buffer.Length < 12)
                return new List<string>();

            ushort rxId = (ushort)((res.Buffer[0] << 8) | res.Buffer[1]);
            if (rxId != txId)
                return new List<string>();

            return ParseDnsAResponse(res.Buffer);
        }

        private static async Task ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
        {
            int offset = 0;
            while (offset < count)
            {
                int r = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct).ConfigureAwait(false);
                if (r <= 0)
                    throw new EndOfStreamException();
                offset += r;
            }
        }

        private static int FindHttpHeaderEnd(byte[] data)
        {
            for (int i = 0; i <= data.Length - 4; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                    return i;
            }
            return -1;
        }

        private static byte[] DecodeChunkedBody(byte[] raw, int offset)
        {
            using var outMs = new MemoryStream();
            int pos = offset;
            while (pos < raw.Length)
            {
                int lineEnd = -1;
                for (int i = pos; i <= raw.Length - 2; i++)
                {
                    if (raw[i] == '\r' && raw[i + 1] == '\n')
                    {
                        lineEnd = i;
                        break;
                    }
                }
                if (lineEnd < 0) break;

                string hex = Encoding.ASCII.GetString(raw, pos, lineEnd - pos).Split(';')[0].Trim();
                if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int chunkLen) || chunkLen <= 0)
                    break;

                pos = lineEnd + 2;
                if (pos + chunkLen > raw.Length)
                    break;

                outMs.Write(raw, pos, chunkLen);
                pos += chunkLen + 2;
            }
            return outMs.ToArray();
        }

        private static byte[] BuildDnsAQuery(string domain, ushort id)
        {
            var idn = new System.Globalization.IdnMapping();
            string asciiDomain = idn.GetAscii(domain.Trim().TrimEnd('.'));
            string[] labels = asciiDomain.Split('.', StringSplitOptions.RemoveEmptyEntries);

            using var ms = new MemoryStream();
            // Header (12 bytes)
            ms.WriteByte((byte)(id >> 8));
            ms.WriteByte((byte)(id & 0xFF));
            ms.WriteByte(0x01); // RD = 1
            ms.WriteByte(0x00);
            ms.WriteByte(0x00); ms.WriteByte(0x01); // QDCOUNT = 1
            ms.WriteByte(0x00); ms.WriteByte(0x00); // ANCOUNT = 0
            ms.WriteByte(0x00); ms.WriteByte(0x00); // NSCOUNT = 0
            ms.WriteByte(0x00); ms.WriteByte(0x00); // ARCOUNT = 0

            foreach (var label in labels)
            {
                byte[] lb = Encoding.ASCII.GetBytes(label);
                ms.WriteByte((byte)lb.Length);
                ms.Write(lb, 0, lb.Length);
            }
            ms.WriteByte(0x00); // Root label

            ms.WriteByte(0x00); ms.WriteByte(0x01); // QTYPE = A (1)
            ms.WriteByte(0x00); ms.WriteByte(0x01); // QCLASS = IN (1)
            return ms.ToArray();
        }

        private static List<string> ParseDnsAResponse(byte[] msg)
        {
            var ips = new List<string>();
            if (msg == null || msg.Length < 12)
                return ips;

            int flags = (msg[2] << 8) | msg[3];
            int rcode = flags & 0x0F;
            if ((flags & 0x8000) == 0 || rcode != 0)
                return ips;

            int qdCount = (msg[4] << 8) | msg[5];
            int anCount = (msg[6] << 8) | msg[7];
            int offset = 12;

            for (int q = 0; q < qdCount; q++)
            {
                offset = SkipDnsName(msg, offset);
                if (offset < 0 || offset + 4 > msg.Length) return ips;
                offset += 4;
            }

            for (int a = 0; a < anCount; a++)
            {
                offset = SkipDnsName(msg, offset);
                if (offset < 0 || offset + 10 > msg.Length) break;

                int rtype = (msg[offset] << 8) | msg[offset + 1];
                int rclass = (msg[offset + 2] << 8) | msg[offset + 3];
                int rdLen = (msg[offset + 8] << 8) | msg[offset + 9];
                offset += 10;

                if (offset + rdLen > msg.Length) break;

                if (rtype == 1 && rclass == 1 && rdLen == 4)
                {
                    var ipStr = $"{msg[offset]}.{msg[offset + 1]}.{msg[offset + 2]}.{msg[offset + 3]}";
                    if (!ips.Contains(ipStr))
                        ips.Add(ipStr);
                }

                offset += rdLen;
            }

            return ips;
        }

        private static int SkipDnsName(byte[] msg, int offset)
        {
            int jumps = 0;
            while (offset < msg.Length)
            {
                byte len = msg[offset];
                if (len == 0)
                    return offset + 1;

                // Compression pointer (11xxxxxx)
                if ((len & 0xC0) == 0xC0)
                {
                    if (offset + 1 >= msg.Length) return -1;
                    return offset + 2;
                }

                offset += 1 + len;
                if (++jumps > 128) return -1;
            }
            return -1;
        }
    }
}
