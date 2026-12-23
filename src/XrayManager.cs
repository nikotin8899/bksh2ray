using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace bksh2ray
{
    public class XrayManager
    {
        private readonly string _appDir;
        private readonly string _binDir;
        private readonly string _xrayExe;
        private readonly string _singBoxExe;
        private readonly string _configFile;
        private readonly string _singBoxConfigFile;

        private readonly List<string> _addedRoutes = new();

        private Process? _process;
        private Process? _singBoxProcess;
        private CancellationTokenSource? _statsCts;

        private static int _tunSessionCounter = Environment.TickCount & 0x7FFFFFFF;
        private string _currentTunInterface = "singbox_tun_0";
        private readonly object _startStopLock = new();

        // Active runtime DNS failover state
        private AppConfig? _lastActiveConfig;
        private string _activeResolvedServerIp = "";
        private List<string> _activeResolvedServerAllIps = new();
        private volatile bool _isRecoveringDns = false;
        private volatile bool _manualStopRequested = false;
        private int _dnsHealingInProgress = 0;

        private readonly object _dnsLogMonitorLock = new();
        private readonly Queue<DateTime> _recentDnsFailureTimes = new();
        private readonly HashSet<int> _recentlyFailedProfiles = new();
        private DateTime _lastStartOrSwitchUtc = DateTime.MinValue;
        private const int DnsFailureWindowSeconds = 20;
        private const int DnsFailureThreshold = 3;
        private const int DnsSwitchCooldownSeconds = 14;

        // Tunnel connectivity watchdog (detects DPI silently dropping VLESS/Reality handshake)
        public const int MaxAntiDpiLevel = 3;
        private int _connectivityHealingInProgress = 0;
        private DateTime _lastProbeUtc = DateTime.MinValue;
        private DateTime _lastDownGrowthUtc = DateTime.UtcNow;
        private DateTime _lastUpGrowthUtc = DateTime.MinValue;
        private long _lastObservedDown = 0;
        private long _lastObservedUp = 0;

        private static readonly System.Text.RegularExpressions.Regex AnsiRegex =
            new(@"\x1B(?:[@-Z\\-_]|\[[0-?]*[ -/]*[@-~])", System.Text.RegularExpressions.RegexOptions.Compiled);

        public static string StripAnsi(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return AnsiRegex.Replace(text, "");
        }

        public bool IsRunning => (_process != null && !_process.HasExited) || _isRecoveringDns;
        public string CurrentMode { get; private set; } = "proxy";
        public int SocksPort { get; private set; } = 10808;
        public int HttpPort { get; private set; } = 10809;
        public int ApiPort { get; private set; } = 10085;

        public event Action<string>? LogReceived;
        public event Action<double, double, long, long>? SpeedUpdated;
        public event Action? StateChanged;
        public event Action? ConfigChanged;

        public XrayManager(string appDir)
        {
            _appDir = appDir;
            _binDir = Path.Combine(_appDir, "bin");
            _xrayExe = Path.Combine(_binDir, "xray.exe");
            _singBoxExe = Path.Combine(_binDir, "sing-box.exe");
            _configFile = Path.Combine(_appDir, "xray_config.json");
            _singBoxConfigFile = Path.Combine(_appDir, "singbox_config.json");
        }

        public static int FindFreePort(int startPort, int maxTries = 50)
        {
            var activeListeners = new HashSet<int>();
            try
            {
                var endpoints = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
                foreach (var ep in endpoints)
                {
                    activeListeners.Add(ep.Port);
                }
            }
            catch { }

            for (int p = startPort; p < startPort + maxTries; p++)
            {
                if (activeListeners.Contains(p))
                    continue;

                try
                {
                    var listener = new TcpListener(IPAddress.Loopback, p);
                    listener.ExclusiveAddressUse = true;
                    listener.Start();
                    listener.Stop();
                    return p;
                }
                catch
                {
                    // Port occupied, try next
                }
            }
            return startPort + maxTries;
        }

        private void PrepareServerEndpointAndDnsProfile(AppConfig config)
        {
            if (config.ActiveServerIndex < 0 || config.ActiveServerIndex >= config.Servers.Count)
                return;

            var vless = config.Servers[config.ActiveServerIndex];
            var host = (vless.Server ?? "").Trim();
            _activeResolvedServerIp = "";
            _activeResolvedServerAllIps = new List<string>();

            if (string.IsNullOrEmpty(host))
                return;

            var res = DnsFailoverManager.ResolveServerEndpointAsync(vless, timeoutMs: 2800).GetAwaiter().GetResult();
            if (!string.IsNullOrEmpty(res.PrimaryIp))
            {
                _activeResolvedServerIp = res.PrimaryIp;
                _activeResolvedServerAllIps = res.AllIps.Count > 0 ? res.AllIps : new List<string> { res.PrimaryIp };

                bool configDirty = false;
                if (!IPAddress.TryParse(host, out _))
                {
                    string reachInfo = res.TcpPortReachable
                        ? $"порт {vless.ServerPort} доступен"
                        : $"порт {vless.ServerPort} не ответил на предпроверку, пробуем туннель";
                    EmitLog($"[DNS] Сервер {host} → {res.PrimaryIp} ({res.ResolverSource}, {reachInfo})");

                    if (res.TcpPortReachable && !string.Equals(vless.LastResolvedIp, res.PrimaryIp, StringComparison.OrdinalIgnoreCase))
                    {
                        vless.LastResolvedIp = res.PrimaryIp;
                        configDirty = true;
                    }
                }

                // If plain UDP/TCP/OS DNS failed in this network while encrypted DoH/DoT worked,
                // proactively switch away from port-53 profiles to a DoH HTTPS-443 profile
                var currentProfile = DnsFailoverManager.GetProfile(config.DnsProfileIndex);
                if (res.PlainDnsFailed && !currentProfile.IsDohOnly)
                {
                    var dohProfile = DnsFailoverManager.GetProfile(1); // Google + Yandex DoH 443
                    config.DnsProfileIndex = dohProfile.Index;
                    configDirty = true;
                    EmitLog($"[DNS-Автозащита] Обычный DNS (порт 53) в этой сети недоступен — включён профиль «{dohProfile.Name}».");
                }

                if (configDirty)
                {
                    try { ConfigChanged?.Invoke(); } catch { }
                }
            }
            else if (!IPAddress.TryParse(host, out _))
            {
                EmitLog($"[DNS-Предупреждение] Не удалось заранее разрешить {host} ни через DoH, ни через DNS. Передаём домен напрямую в Xray...");
            }
        }

        public void GenerateConfig(AppConfig config, bool isTunMode = false)
        {
            if (config.ActiveServerIndex < 0 || config.ActiveServerIndex >= config.Servers.Count)
                throw new InvalidOperationException("Сервер не выбран");

            var vless = config.Servers[config.ActiveServerIndex];
            var dnsProfile = DnsFailoverManager.GetProfile(config.DnsProfileIndex);

            SocksPort = FindFreePort(10808);
            HttpPort = FindFreePort(SocksPort != 10809 ? 10809 : 10810);
            if (HttpPort == SocksPort)
                HttpPort = FindFreePort(SocksPort + 1);
            ApiPort = FindFreePort(10085);

            var rawServerHost = (vless.Server ?? "").Trim();
            string dialServerAddress = !string.IsNullOrEmpty(_activeResolvedServerIp)
                ? _activeResolvedServerIp
                : rawServerHost;

            // VLESS Outbound
            var vnextUser = new Dictionary<string, object>
            {
                ["id"] = vless.Uuid,
                ["encryption"] = "none"
            };
            if (!string.IsNullOrEmpty(vless.Flow))
                vnextUser["flow"] = vless.Flow;

            var networkType = string.IsNullOrEmpty(vless.Type) ? "tcp" : vless.Type.ToLowerInvariant();
            var streamSettings = new Dictionary<string, object>
            {
                ["network"] = networkType
            };

            if (networkType == "ws")
            {
                var ws = new Dictionary<string, object>
                {
                    ["path"] = string.IsNullOrEmpty(vless.Path) ? "/" : vless.Path
                };
                if (!string.IsNullOrEmpty(vless.Host))
                    ws["host"] = vless.Host;
                streamSettings["wsSettings"] = ws;
            }
            else if (networkType == "grpc")
            {
                streamSettings["grpcSettings"] = new Dictionary<string, object>
                {
                    ["serviceName"] = vless.ServiceName ?? ""
                };
            }
            else if (networkType == "xhttp" || networkType == "splithttp")
            {
                var xhttp = new Dictionary<string, object>
                {
                    ["path"] = string.IsNullOrEmpty(vless.Path) ? "/" : vless.Path
                };
                if (!string.IsNullOrEmpty(vless.Host))
                    xhttp["host"] = vless.Host;
                streamSettings["xhttpSettings"] = xhttp;
            }
            else if (networkType == "httpupgrade")
            {
                var hu = new Dictionary<string, object>
                {
                    ["path"] = string.IsNullOrEmpty(vless.Path) ? "/" : vless.Path
                };
                if (!string.IsNullOrEmpty(vless.Host))
                    hu["host"] = vless.Host;
                streamSettings["httpupgradeSettings"] = hu;
            }

            var sec = string.IsNullOrEmpty(vless.Security) ? "none" : vless.Security;
            int antiDpiLevel = Math.Clamp(vless.AntiDpiLevel, 0, MaxAntiDpiLevel);
            // Level 3 uses compact Safari uTLS ClientHello (without huge PQ MLKEM768 key share >1400 bytes)
            string effectiveFp = antiDpiLevel == 3
                ? "safari"
                : (string.IsNullOrEmpty(vless.Fp) ? "chrome" : vless.Fp);
            if (sec == "reality")
            {
                streamSettings["security"] = "reality";
                var reality = new Dictionary<string, object>
                {
                    ["show"] = false,
                    ["fingerprint"] = effectiveFp,
                    ["serverName"] = vless.Sni ?? "",
                    ["publicKey"] = vless.Pbk ?? "",
                    ["shortId"] = vless.Sid ?? ""
                };
                if (!string.IsNullOrEmpty(vless.Spx))
                    reality["spiderX"] = vless.Spx;
                streamSettings["realitySettings"] = reality;
            }
            else if (sec == "tls")
            {
                // Preserve original hostname as SNI if user left SNI empty while we dial by resolved IP
                var effectiveSni = !string.IsNullOrWhiteSpace(vless.Sni) ? vless.Sni : rawServerHost;
                streamSettings["security"] = "tls";
                streamSettings["tlsSettings"] = new Dictionary<string, object>
                {
                    ["serverName"] = effectiveSni ?? "",
                    ["fingerprint"] = effectiveFp
                };
            }

            // Anti-DPI: native Xray 26 streamSettings.finalmask.tcp fragmentation (no deprecated freedom fragment warning)
            Dictionary<string, object>? fragmentOutbound = null;
            if (antiDpiLevel > 0)
            {
                var fragSettings = antiDpiLevel switch
                {
                    1 => new Dictionary<string, object> { ["packets"] = "tlshello", ["length"] = "100-200", ["interval"] = "10-20" },
                    2 => new Dictionary<string, object> { ["packets"] = "tlshello", ["length"] = "10-30", ["interval"] = "10-20" },
                    _ => new Dictionary<string, object> { ["packets"] = "tlshello", ["length"] = "10-30", ["interval"] = "10-20" }
                };
                streamSettings["finalmask"] = new Dictionary<string, object>
                {
                    ["tcp"] = new[]
                    {
                        new Dictionary<string, object>
                        {
                            ["type"] = "fragment",
                            ["settings"] = fragSettings
                        }
                    }
                };
                streamSettings["sockopt"] = new Dictionary<string, object>
                {
                    ["tcpNoDelay"] = true
                };
            }

            var outboundProxy = new Dictionary<string, object>
            {
                ["protocol"] = "vless",
                ["tag"] = "proxy",
                ["settings"] = new Dictionary<string, object>
                {
                    ["vnext"] = new[]
                    {
                        new Dictionary<string, object>
                        {
                            ["address"] = dialServerAddress,
                            ["port"] = vless.ServerPort,
                            ["users"] = new[] { vnextUser }
                        }
                    }
                },
                ["streamSettings"] = streamSettings
            };

            // Corporate & LAN domains MUST always query OS/Active Directory DNS ("localhost")
            var corporateLocalDomains = new List<string>
            {
                "geosite:private",
                "domain:local",
                "domain:corp",
                "domain:lan",
                "domain:home",
                "domain:internal",
                "domain:intra",
                "domain:sp.local",
                "domain:rosseti-ural.ru",
                "domain:mrsk-ural.ru",
                "domain:rosseti.ru",
                "domain:cplus.ru",
                "domain:teleofis.ru",
                "domain:tpk-stimul.com"
            };

            // Public Russian & user custom direct domains
            var publicDirectDomains = new List<string>
            {
                "domain:geohide.ru",
                "domain:dns.geohide.ru",
                "domain:ru",
                "domain:su",
                "domain:рф",
                "domain:xn--p1ai",
                "geosite:category-ru"
            };

            foreach (var d in config.CustomDirectDomains)
            {
                var clean = d.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(clean))
                {
                    var rule = clean.StartsWith("domain:") || clean.StartsWith("geosite:") || clean.StartsWith("regexp:")
                        ? clean
                        : $"domain:{clean}";
                    if (!publicDirectDomains.Contains(rule) && !corporateLocalDomains.Contains(rule))
                        publicDirectDomains.Add(rule);
                }
            }

            var allDirectDomains = new List<string>(corporateLocalDomains.Count + publicDirectDomains.Count);
            allDirectDomains.AddRange(corporateLocalDomains);
            allDirectDomains.AddRange(publicDirectDomains);

            // Direct IPs: corporate subnets, private subnets (RFC 1918, CGNAT, link-local), GeoHide & Direct RU DNS IPs
            var directIps = new List<string>
            {
                "geoip:private",
                "10.0.0.0/8",
                "172.16.0.0/12",
                "192.168.0.0/16",
                "100.64.0.0/10",
                "169.254.0.0/16",
                "127.0.0.0/8",
                "217.65.83.0/24",
                "109.202.29.0/24",
                "193.233.112.0/24",
                "45.155.204.0/24",
                "46.8.158.0/24",
                "37.230.192.0/24"
            };

            foreach (var dnsCidr in DnsFailoverManager.GetAllDirectDnsIps())
            {
                if (!directIps.Contains(dnsCidr))
                    directIps.Add(dnsCidr);
            }

            var rules = new List<Dictionary<string, object>>
            {
                new() { ["type"] = "field", ["inboundTag"] = new[] { "api" }, ["outboundTag"] = "api" },
                new() { ["type"] = "field", ["port"] = "53", ["outboundTag"] = "dns-out" },
                // Block QUIC (UDP 443) locally so browsers immediately fall back to TCP (prevents YouTube 5s hang)
                new() { ["type"] = "field", ["port"] = "443", ["network"] = "udp", ["outboundTag"] = "block" },
                new() { ["type"] = "field", ["outboundTag"] = "direct", ["protocol"] = new[] { "bittorrent" } },
                new() { ["type"] = "field", ["outboundTag"] = "block", ["domain"] = new[] { "geosite:category-ads-all" } },
                // Explicit proxy domains (Google, YouTube, Gemini, AI, developer tools)
                new()
                {
                    ["type"] = "field",
                    ["outboundTag"] = "proxy",
                    ["domain"] = new[]
                    {
                        "geosite:google",
                        "geosite:youtube",
                        "geosite:openai",
                        "geosite:anthropic",
                        "geosite:github",
                        "domain:googleapis.com",
                        "domain:google.com",
                        "domain:gstatic.com",
                        "domain:youtube.com",
                        "domain:googlevideo.com",
                        "domain:ytimg.com",
                        "domain:ggpht.com",
                        "domain:gvt1.com",
                        "domain:gvt2.com",
                        "domain:gemini.google.com",
                        "domain:cloudaicompanion.googleapis.com",
                        "domain:deepmind.google",
                        "domain:deepmind.com",
                        "domain:cloud.google.com",
                        "domain:googlecloud.com",
                        "domain:googleusercontent.com",
                        "domain:1e100.net",
                        "domain:g.co",
                        "domain:goog",
                        "domain:openai.com",
                        "domain:anthropic.com",
                        "domain:claude.ai",
                        "domain:cursor.sh",
                        "domain:cursor.com",
                        "domain:github.com",
                        "domain:githubusercontent.com",
                        "domain:githubassets.com"
                    }
                },
                // Corporate, LAN & Private IPs, GeoHide & Direct DNS IPs -> Direct
                new()
                {
                    ["type"] = "field",
                    ["outboundTag"] = "direct",
                    ["ip"] = directIps
                }
            };

            if (!isTunMode)
            {
                rules.Add(new Dictionary<string, object>
                {
                    ["type"] = "field",
                    ["outboundTag"] = "direct",
                    ["domain"] = allDirectDomains
                });
                rules.Add(new Dictionary<string, object>
                {
                    ["type"] = "field",
                    ["outboundTag"] = "direct",
                    ["ip"] = new[] { "geoip:ru" }
                });
            }

            // Everything else -> Proxy (VLESS)
            rules.Add(new Dictionary<string, object>
            {
                ["type"] = "field",
                ["outboundTag"] = "proxy",
                ["network"] = "tcp,udp"
            });

            // Build DNS hosts map (including pre-resolved VLESS server domain so Xray never deadlocks on bootstrap)
            var dnsHosts = new Dictionary<string, object>
            {
                ["dns.geohide.ru"] = new[] { "193.233.112.68", "193.233.112.67", "193.233.112.88", "37.230.192.51", "45.155.204.190", "46.8.158.6" },
                ["geohide.ru"] = new[] { "193.233.112.68", "193.233.112.67", "193.233.112.88", "37.230.192.51", "45.155.204.190", "46.8.158.6" },
                ["common.dot.dns.yandex.net"] = new[] { "77.88.8.8", "77.88.8.1" },
                ["dns.adguard-dns.com"] = new[] { "94.140.14.14", "94.140.15.15" },
                ["dns.alidns.com"] = new[] { "223.5.5.5", "223.6.6.6" },
                ["dns.google"] = new[] { "8.8.8.8", "8.8.4.4" },
                ["cloudflare-dns.com"] = new[] { "1.1.1.1", "1.0.0.1" },
                ["dns.quad9.net"] = new[] { "9.9.9.9", "149.112.112.112" }
            };

            if (!string.IsNullOrEmpty(rawServerHost) &&
                !IPAddress.TryParse(rawServerHost, out _) &&
                _activeResolvedServerAllIps.Count > 0)
            {
                dnsHosts[rawServerHost] = _activeResolvedServerAllIps.ToArray();
            }

            // Build Xray DNS servers list from active DnsProfileDefinition
            var xrayDnsServers = new List<object>
            {
                new Dictionary<string, object>
                {
                    ["address"] = "localhost",
                    ["domains"] = corporateLocalDomains,
                    ["skipFallback"] = true
                }
            };

            // Direct DNS for public Russian domains (used primarily in System Proxy mode)
            if (dnsProfile.DirectType == "https")
            {
                // Use IP-SAN DoH endpoint (223.5.5.5 or 94.140.14.14) in Xray https+local:// so zero OS DNS is needed
                string xrayLocalDohIp = dnsProfile.DirectServerIp == "77.88.8.8"
                    ? "94.140.14.14"
                    : dnsProfile.DirectServerIp;
                xrayDnsServers.Add(new Dictionary<string, object>
                {
                    ["address"] = $"https+local://{xrayLocalDohIp}/dns-query",
                    ["domains"] = publicDirectDomains,
                    ["queryStrategy"] = "UseIPv4"
                });
            }
            else if (dnsProfile.DirectType == "tcp")
            {
                xrayDnsServers.Add(new Dictionary<string, object>
                {
                    ["address"] = $"tcp+local://{dnsProfile.DirectServerIp}",
                    ["port"] = dnsProfile.DirectPort,
                    ["domains"] = publicDirectDomains,
                    ["queryStrategy"] = "UseIPv4"
                });
            }
            else
            {
                xrayDnsServers.Add(new Dictionary<string, object>
                {
                    ["address"] = dnsProfile.DirectServerIp,
                    ["port"] = dnsProfile.DirectPort,
                    ["domains"] = publicDirectDomains,
                    ["queryStrategy"] = "UseIPv4"
                });
                xrayDnsServers.Add(new Dictionary<string, object>
                {
                    ["address"] = "193.233.112.68",
                    ["port"] = 53,
                    ["domains"] = publicDirectDomains,
                    ["queryStrategy"] = "UseIPv4"
                });
            }

            // Remote DNS (routed securely through VLESS 'proxy' outbound)
            if (dnsProfile.RemoteType == "https")
            {
                xrayDnsServers.Add(new Dictionary<string, object>
                {
                    ["address"] = $"https://{dnsProfile.RemoteServerIp}/dns-query",
                    ["queryStrategy"] = "UseIPv4"
                });
                xrayDnsServers.Add(new Dictionary<string, object>
                {
                    ["address"] = $"tcp://{dnsProfile.RemoteFallbackTcpIp}",
                    ["port"] = 53,
                    ["queryStrategy"] = "UseIPv4"
                });
            }
            else
            {
                xrayDnsServers.Add(new Dictionary<string, object>
                {
                    ["address"] = $"tcp://{dnsProfile.RemoteServerIp}",
                    ["port"] = dnsProfile.RemotePort,
                    ["queryStrategy"] = "UseIPv4"
                });
                xrayDnsServers.Add(new Dictionary<string, object>
                {
                    ["address"] = $"tcp://{dnsProfile.RemoteFallbackTcpIp}",
                    ["port"] = 53,
                    ["queryStrategy"] = "UseIPv4"
                });
            }

            var xrayConfig = new Dictionary<string, object>
            {
                ["log"] = new Dictionary<string, object> { ["loglevel"] = "warning" },
                ["stats"] = new Dictionary<string, object>(),
                ["api"] = new Dictionary<string, object>
                {
                    ["tag"] = "api",
                    ["services"] = new[] { "StatsService" }
                },
                ["policy"] = new Dictionary<string, object>
                {
                    ["levels"] = new Dictionary<string, object>
                    {
                        ["0"] = new Dictionary<string, object>
                        {
                            ["statsUserUplink"] = true,
                            ["statsUserDownlink"] = true
                        }
                    },
                    ["system"] = new Dictionary<string, object>
                    {
                        ["statsInboundUplink"] = true,
                        ["statsInboundDownlink"] = true,
                        ["statsOutboundUplink"] = true,
                        ["statsOutboundDownlink"] = true
                    }
                },
                ["dns"] = new Dictionary<string, object>
                {
                    ["hosts"] = dnsHosts,
                    ["queryStrategy"] = "UseIPv4",
                    ["servers"] = xrayDnsServers.ToArray()
                },
                ["inbounds"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["port"] = ApiPort,
                        ["listen"] = "127.0.0.1",
                        ["protocol"] = "dokodemo-door",
                        ["settings"] = new Dictionary<string, object> { ["address"] = "127.0.0.1" },
                        ["tag"] = "api"
                    },
                    new Dictionary<string, object>
                    {
                        ["port"] = SocksPort,
                        ["listen"] = "127.0.0.1",
                        ["protocol"] = "socks",
                        ["settings"] = new Dictionary<string, object> { ["udp"] = true },
                        ["sniffing"] = new Dictionary<string, object>
                        {
                            ["enabled"] = true,
                            ["destOverride"] = new[] { "http", "tls" },
                            ["routeOnly"] = true
                        },
                        ["tag"] = "socks-in"
                    },
                    new Dictionary<string, object>
                    {
                        ["port"] = HttpPort,
                        ["listen"] = "127.0.0.1",
                        ["protocol"] = "http",
                        ["sniffing"] = new Dictionary<string, object>
                        {
                            ["enabled"] = true,
                            ["destOverride"] = new[] { "http", "tls" },
                            ["routeOnly"] = true
                        },
                        ["tag"] = "http-in"
                    }
                },
                ["outbounds"] = BuildOutbounds(outboundProxy, fragmentOutbound),
                ["routing"] = new Dictionary<string, object>
                {
                    ["domainStrategy"] = "IPIfNonMatch",
                    ["rules"] = rules
                }
            };

            var options = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(_configFile, JsonSerializer.Serialize(xrayConfig, options));
        }

        public static bool IsAdministrator()
        {
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                var principal = new System.Security.Principal.WindowsPrincipal(identity);
                return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        public void GenerateSingBoxConfig(AppConfig config, string interfaceName = "singbox_tun_0", string tunAddress = "172.18.0.1/30", string tunDns = "172.18.0.2")
        {
            var dnsProfile = DnsFailoverManager.GetProfile(config.DnsProfileIndex);

            // Corporate/LAN suffixes resolved strictly via local DHCP/Active Directory DNS
            var corporateDomainSuffixes = new List<string>
            {
                "local",
                "corp",
                "lan",
                "home",
                "internal",
                "intra",
                "sp.local",
                "rosseti-ural.ru",
                "mrsk-ural.ru",
                "rosseti.ru",
                "cplus.ru",
                "teleofis.ru",
                "tpk-stimul.com"
            };

            // Public Russian & custom direct domain suffixes
            var publicDirectSuffixes = new List<string>
            {
                "ru",
                "su",
                "xn--p1ai",
                "geohide.ru",
                "dns.geohide.ru"
            };

            foreach (var d in config.CustomDirectDomains)
            {
                var clean = d.Trim().ToLowerInvariant().TrimStart('.');
                if (!string.IsNullOrEmpty(clean) &&
                    !publicDirectSuffixes.Contains(clean) &&
                    !corporateDomainSuffixes.Contains(clean))
                {
                    publicDirectSuffixes.Add(clean);
                }
            }

            var allDirectSuffixes = new List<string>(corporateDomainSuffixes.Count + publicDirectSuffixes.Count);
            allDirectSuffixes.AddRange(corporateDomainSuffixes);
            allDirectSuffixes.AddRange(publicDirectSuffixes);

            // Exclude direct IPs, LAN subnets, direct DNS, and VLESS server endpoints from TUN auto_route
            var directIps = new List<string>
            {
                "127.0.0.0/8",
                "10.0.0.0/8",
                "172.16.0.0/12",
                "192.168.0.0/16",
                "169.254.0.0/16",
                "217.65.83.0/24",
                "109.202.29.0/24",
                "193.233.112.0/24",
                "45.155.204.0/24",
                "46.8.158.0/24",
                "37.230.192.0/24"
            };

            var routeExcludeAddresses = new HashSet<string>(directIps, StringComparer.OrdinalIgnoreCase);

            foreach (var dnsCidr in DnsFailoverManager.GetAllDirectDnsIps())
            {
                routeExcludeAddresses.Add(dnsCidr);
                if (!directIps.Contains(dnsCidr))
                    directIps.Add(dnsCidr);
            }

            // Add all resolved IPs of the active VLESS server + cached/literal IPs of all configured servers
            foreach (var ip in _activeResolvedServerAllIps)
            {
                if (IPAddress.TryParse(ip, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
                {
                    var cidr = $"{parsed}/32";
                    routeExcludeAddresses.Add(cidr);
                    if (!directIps.Contains(cidr)) directIps.Add(cidr);
                }
            }

            if (config.Servers != null)
            {
                foreach (var s in config.Servers)
                {
                    if (string.IsNullOrWhiteSpace(s.Server)) continue;
                    var host = s.Server.Trim();

                    if (IPAddress.TryParse(host, out var ip))
                    {
                        if (ip.AddressFamily == AddressFamily.InterNetwork)
                        {
                            var cidr = $"{ip}/32";
                            routeExcludeAddresses.Add(cidr);
                            if (!directIps.Contains(cidr)) directIps.Add(cidr);
                        }
                    }
                    else
                    {
                        var lowerHost = host.ToLowerInvariant();
                        if (!allDirectSuffixes.Contains(lowerHost))
                            allDirectSuffixes.Add(lowerHost);

                        if (!string.IsNullOrWhiteSpace(s.LastResolvedIp) &&
                            IPAddress.TryParse(s.LastResolvedIp.Trim(), out var cachedIp) &&
                            cachedIp.AddressFamily == AddressFamily.InterNetwork)
                        {
                            var cidr = $"{cachedIp}/32";
                            routeExcludeAddresses.Add(cidr);
                            if (!directIps.Contains(cidr)) directIps.Add(cidr);
                        }
                    }
                }
            }

            // Build Sing-box 1.14+ typed DNS servers from active DnsProfileDefinition
            var dnsDirectRuServer = new Dictionary<string, object>
            {
                ["tag"] = "dns-direct-ru",
                ["type"] = dnsProfile.DirectType,
                ["server"] = dnsProfile.DirectServerIp,
                ["server_port"] = dnsProfile.DirectPort
            };
            if (dnsProfile.DirectType == "https")
            {
                dnsDirectRuServer["path"] = "/dns-query";
                dnsDirectRuServer["tls"] = new Dictionary<string, object>
                {
                    ["enabled"] = true,
                    ["server_name"] = dnsProfile.DirectTlsSni
                };
            }

            var dnsRemoteServer = new Dictionary<string, object>
            {
                ["tag"] = "dns-remote",
                ["type"] = dnsProfile.RemoteType,
                ["server"] = dnsProfile.RemoteServerIp,
                ["server_port"] = dnsProfile.RemotePort,
                ["detour"] = "proxy"
            };
            if (dnsProfile.RemoteType == "https")
            {
                dnsRemoteServer["path"] = "/dns-query";
                dnsRemoteServer["tls"] = new Dictionary<string, object>
                {
                    ["enabled"] = true,
                    ["server_name"] = dnsProfile.RemoteTlsSni
                };
            }

            var singBoxConfig = new Dictionary<string, object>
            {
                ["log"] = new Dictionary<string, object>
                {
                    ["disabled"] = false,
                    ["level"] = "info",
                    ["timestamp"] = true
                },
                ["dns"] = new Dictionary<string, object>
                {
                    ["servers"] = new object[]
                    {
                        new Dictionary<string, object>
                        {
                            ["tag"] = "dns-local",
                            ["type"] = "local"
                        },
                        dnsDirectRuServer,
                        dnsRemoteServer
                    },
                    ["rules"] = new object[]
                    {
                        new Dictionary<string, object>
                        {
                            ["domain_suffix"] = corporateDomainSuffixes.ToArray(),
                            ["server"] = "dns-local"
                        },
                        new Dictionary<string, object>
                        {
                            ["domain_suffix"] = publicDirectSuffixes.ToArray(),
                            ["server"] = "dns-direct-ru"
                        }
                    },
                    ["final"] = "dns-remote",
                    ["strategy"] = "ipv4_only"
                },
                ["inbounds"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["type"] = "tun",
                        ["tag"] = "tun-in",
                        ["interface_name"] = interfaceName,
                        ["address"] = new[] { tunAddress },
                        ["dns_address"] = new[] { tunDns },
                        ["dns_mode"] = "hijack",
                        ["auto_route"] = true,
                        ["strict_route"] = false,
                        ["stack"] = "mixed",
                        ["endpoint_independent_nat"] = true,
                        ["route_exclude_address"] = routeExcludeAddresses.ToArray()
                    }
                },
                ["outbounds"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["type"] = "socks",
                        ["tag"] = "proxy",
                        ["server"] = "127.0.0.1",
                        ["server_port"] = SocksPort
                    },
                    new Dictionary<string, object> { ["type"] = "direct", ["tag"] = "direct" },
                    new Dictionary<string, object> { ["type"] = "block", ["tag"] = "block" }
                },
                ["route"] = new Dictionary<string, object>
                {
                    ["default_domain_resolver"] = "dns-local",
                    ["rules"] = new object[]
                    {
                        new Dictionary<string, object>
                        {
                            ["action"] = "sniff"
                        },
                        new Dictionary<string, object>
                        {
                            ["protocol"] = "dns",
                            ["action"] = "hijack-dns"
                        },
                        // Block QUIC (UDP 443) locally so browsers fall back to TCP immediately
                        new Dictionary<string, object>
                        {
                            ["port"] = 443,
                            ["network"] = "udp",
                            ["outbound"] = "block"
                        },
                        // Explicit proxy domains (Google, Gemini, Cloud AI Companion, OpenAI, Claude, Cursor, GitHub)
                        new Dictionary<string, object>
                        {
                            ["domain_suffix"] = new[]
                            {
                                "google.com",
                                "googleapis.com",
                                "gstatic.com",
                                "googlevideo.com",
                                "youtube.com",
                                "ytimg.com",
                                "ggpht.com",
                                "gvt1.com",
                                "gvt2.com",
                                "gemini.google.com",
                                "cloudaicompanion.googleapis.com",
                                "deepmind.google",
                                "deepmind.com",
                                "cloud.google.com",
                                "googlecloud.com",
                                "googleusercontent.com",
                                "1e100.net",
                                "g.co",
                                "goog",
                                "openai.com",
                                "anthropic.com",
                                "claude.ai",
                                "cursor.sh",
                                "cursor.com",
                                "github.com",
                                "githubusercontent.com",
                                "githubassets.com"
                            },
                            ["outbound"] = "proxy"
                        },
                        new Dictionary<string, object>
                        {
                            ["ip_cidr"] = directIps.ToArray(),
                            ["outbound"] = "direct"
                        },
                        new Dictionary<string, object>
                        {
                            ["ip_is_private"] = true,
                            ["outbound"] = "direct"
                        },
                        new Dictionary<string, object>
                        {
                            ["domain_suffix"] = allDirectSuffixes.ToArray(),
                            ["outbound"] = "direct"
                        }
                    },
                    ["final"] = "proxy",
                    ["auto_detect_interface"] = true
                }
            };

            var options = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(_singBoxConfigFile, JsonSerializer.Serialize(singBoxConfig, options));
        }

        public bool Start(AppConfig config)
        {
            lock (_startStopLock)
            {
                if (_process != null && !_process.HasExited) return true;

                _manualStopRequested = false;
                _lastActiveConfig = config;
                ResetDnsWatchdogWindow();

                PrepareServerEndpointAndDnsProfile(config);
                bool ok = StartInternalLocked(config);
                if (ok) ScheduleConnectivityCheck("запуск", 2500);
                return ok;
            }
        }

        private bool StartInternalLocked(AppConfig config)
        {
            _lastStartOrSwitchUtc = DateTime.UtcNow;
            _lastDownGrowthUtc = DateTime.UtcNow;
            _lastUpGrowthUtc = DateTime.MinValue;
            _lastObservedDown = 0;
            _lastObservedUp = 0;
            if (config.ActiveServerIndex >= 0 && config.ActiveServerIndex < config.Servers.Count)
            {
                int lvl = config.Servers[config.ActiveServerIndex].AntiDpiLevel;
                if (lvl > 0)
                    EmitLog($"[Анти-DPI] Включена фрагментация TLS (уровень {lvl}/{MaxAntiDpiLevel})");
            }
            var profile = DnsFailoverManager.GetProfile(config.DnsProfileIndex);
            EmitLog($"[DNS] Активный профиль: «{profile.Name}»");

            CurrentMode = (config.Mode ?? "proxy").ToLowerInvariant();
            if (CurrentMode == "tun")
            {
                return StartTun(config);
            }
            else
            {
                return StartProxy(config);
            }
        }

        private void EmitLog(string message)
        {
            if (!string.IsNullOrWhiteSpace(message))
            {
                LogReceived?.Invoke(message);
            }
        }

        private void OnEngineLogReceived(string prefix, string? rawLine)
        {
            if (string.IsNullOrEmpty(rawLine))
                return;

            var clean = StripAnsi(rawLine);
            if (string.IsNullOrWhiteSpace(clean))
                return;

            LogReceived?.Invoke(string.IsNullOrEmpty(prefix) ? clean : $"{prefix}{clean}");
            InspectLogLineForDnsSelfHealing(clean);
        }

        private void ResetDnsWatchdogWindow()
        {
            lock (_dnsLogMonitorLock)
            {
                _recentDnsFailureTimes.Clear();
            }
        }

        private void InspectLogLineForDnsSelfHealing(string cleanLine)
        {
            if (_manualStopRequested || _isRecoveringDns || Volatile.Read(ref _dnsHealingInProgress) == 1 ||
                Volatile.Read(ref _connectivityHealingInProgress) == 1)
                return;

            // Allow tunnel & DNS sockets to settle right after startup or a recent profile switch
            if ((DateTime.UtcNow - _lastStartOrSwitchUtc).TotalSeconds < 4.5)
                return;

            var cfg = _lastActiveConfig;
            if (cfg == null)
                return;

            string? activeHost = null;
            if (cfg.ActiveServerIndex >= 0 && cfg.ActiveServerIndex < cfg.Servers.Count)
            {
                activeHost = cfg.Servers[cfg.ActiveServerIndex].Server;
            }

            var issueKind = DnsFailoverManager.ClassifyDnsLogIssue(cleanLine, activeHost, out string reason);
            if (issueKind == DnsIssueKind.None)
                return;

            bool shouldTrigger = false;
            lock (_dnsLogMonitorLock)
            {
                var now = DateTime.UtcNow;
                if ((now - _lastStartOrSwitchUtc).TotalSeconds < DnsSwitchCooldownSeconds &&
                    issueKind != DnsIssueKind.ServerEndpointFailure)
                {
                    return;
                }

                while (_recentDnsFailureTimes.Count > 0 &&
                       (now - _recentDnsFailureTimes.Peek()).TotalSeconds > DnsFailureWindowSeconds)
                {
                    _recentDnsFailureTimes.Dequeue();
                }

                _recentDnsFailureTimes.Enqueue(now);

                // Server endpoint lookup/dial failure counts double so dead server DNS recovers faster
                if (issueKind == DnsIssueKind.ServerEndpointFailure)
                {
                    _recentDnsFailureTimes.Enqueue(now);
                }

                if (_recentDnsFailureTimes.Count >= DnsFailureThreshold)
                {
                    _recentDnsFailureTimes.Clear();
                    shouldTrigger = true;
                }
            }

            if (shouldTrigger && Interlocked.CompareExchange(ref _dnsHealingInProgress, 1, 0) == 0)
            {
                _ = Task.Run(() => PerformDnsSelfHealingAsync(reason));
            }
        }

        private async Task PerformDnsSelfHealingAsync(string triggerReason)
        {
            try
            {
                var cfg = _lastActiveConfig;
                if (cfg == null || _manualStopRequested)
                    return;

                int failedProfileIdx = cfg.DnsProfileIndex;
                var failedProfile = DnsFailoverManager.GetProfile(failedProfileIdx);

                EmitLog($"[DNS-Автозащита] Обнаружены ошибки DNS в журнале ({triggerReason}) на профиле «{failedProfile.Name}». Переключение DNS...");
                AppLogger.Warn($"[DNS-AutoFix] Triggered by '{triggerReason}' on profile #{failedProfileIdx} ({failedProfile.Name}).");

                // 1. Tear down current processes while holding _isRecoveringDns = true so UI stays in connected state
                lock (_startStopLock)
                {
                    if (_manualStopRequested || (_process == null && !_isRecoveringDns))
                        return;

                    _isRecoveringDns = true;
                    StopProcessesLocked(notifyStateChanged: false);
                }

                // 2. Flush poisoned/stale OS DNS cache on clean physical interface
                DnsFailoverManager.FlushWindowsDnsCache();

                // 3. Re-resolve VLESS server endpoint across DoH/DoT/TCP/UDP + verify TCP reachability
                if (cfg.ActiveServerIndex >= 0 && cfg.ActiveServerIndex < cfg.Servers.Count)
                {
                    var activeSrv = cfg.Servers[cfg.ActiveServerIndex];
                    var host = (activeSrv.Server ?? "").Trim();
                    if (!string.IsNullOrEmpty(host))
                    {
                        var srvRes = await DnsFailoverManager.ResolveServerEndpointAsync(activeSrv, timeoutMs: 2800).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(srvRes.PrimaryIp))
                        {
                            _activeResolvedServerIp = srvRes.PrimaryIp;
                            _activeResolvedServerAllIps = srvRes.AllIps.Count > 0 ? srvRes.AllIps : new List<string> { srvRes.PrimaryIp };
                            if (srvRes.TcpPortReachable && !IPAddress.TryParse(host, out _))
                            {
                                activeSrv.LastResolvedIp = srvRes.PrimaryIp;
                                EmitLog($"[DNS-Автозащита] Проверен адрес сервера {host} → {srvRes.PrimaryIp} ({srvRes.ResolverSource}).");
                            }
                        }
                    }
                }

                // 4. Benchmark and select fastest healthy alternate DNS profile
                lock (_dnsLogMonitorLock)
                {
                    _recentlyFailedProfiles.Add(failedProfileIdx);
                    if (_recentlyFailedProfiles.Count >= DnsFailoverManager.Profiles.Count)
                    {
                        _recentlyFailedProfiles.Clear();
                        _recentlyFailedProfiles.Add(failedProfileIdx);
                    }
                }

                HashSet<int> failedSnapshot;
                lock (_dnsLogMonitorLock)
                {
                    failedSnapshot = new HashSet<int>(_recentlyFailedProfiles);
                }

                var nextProfile = await DnsFailoverManager.SelectBestAlternateProfileAsync(failedProfileIdx, failedSnapshot).ConfigureAwait(false);
                cfg.DnsProfileIndex = nextProfile.Index;
                try { ConfigChanged?.Invoke(); } catch { }

                // 5. Restart Xray (+ Sing-box in TUN mode) with new DNS profile
                lock (_startStopLock)
                {
                    if (_manualStopRequested)
                    {
                        _isRecoveringDns = false;
                        return;
                    }

                    ResetDnsWatchdogWindow();
                    StartInternalLocked(cfg);
                    _isRecoveringDns = false;
                }

                EmitLog($"[DNS-Автозащита] Переключено на «{nextProfile.Name}» ({nextProfile.ShortDescription}).");
                AppLogger.Info($"[DNS-AutoFix] Switched to DNS profile #{nextProfile.Index}: {nextProfile.Name}");
                StateChanged?.Invoke();
                ScheduleConnectivityCheck("после смены DNS", 2500);
            }
            catch (Exception ex)
            {
                AppLogger.Error("[DNS-AutoFix] Error during automatic DNS failover", ex);
                EmitLog($"[DNS-Автозащита] Ошибка при переключении DNS: {ex.Message}");
                _isRecoveringDns = false;
                StateChanged?.Invoke();
            }
            finally
            {
                _isRecoveringDns = false;
                Interlocked.Exchange(ref _dnsHealingInProgress, 0);
            }
        }

        private static object[] BuildOutbounds(Dictionary<string, object> outboundProxy, Dictionary<string, object>? fragmentOutbound)
        {
            var list = new List<object>
            {
                outboundProxy,
                new Dictionary<string, object> { ["protocol"] = "freedom", ["tag"] = "direct" },
                new Dictionary<string, object> { ["protocol"] = "blackhole", ["tag"] = "block" },
                new Dictionary<string, object> { ["protocol"] = "dns", ["tag"] = "dns-out" }
            };
            if (fragmentOutbound != null)
                list.Add(fragmentOutbound);
            return list.ToArray();
        }

        // ===================== Tunnel connectivity watchdog / Anti-DPI =====================

        private void TrackTrafficForWatchdog(long currDown, long currUp, DateTime now)
        {
            if (currDown > _lastObservedDown) _lastDownGrowthUtc = now;
            if (currUp > _lastObservedUp) _lastUpGrowthUtc = now;
            _lastObservedDown = currDown;
            _lastObservedUp = currUp;

            // Uplink keeps growing but nothing comes back from the server -> handshake silently dropped (DPI)
            bool sendingWithoutAnswer =
                (now - _lastStartOrSwitchUtc).TotalSeconds > 15 &&
                (now - _lastUpGrowthUtc).TotalSeconds < 10 &&
                (now - _lastDownGrowthUtc).TotalSeconds > 20 &&
                (now - _lastProbeUtc).TotalSeconds > 45;

            if (sendingWithoutAnswer)
            {
                ScheduleConnectivityCheck("исходящий трафик есть, ответа от сервера нет", 0);
            }
        }

        private void ScheduleConnectivityCheck(string reason, int delayMs)
        {
            if (_manualStopRequested) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (delayMs > 0) await Task.Delay(delayMs).ConfigureAwait(false);
                    await EnsureTunnelWorksAsync(reason).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("[Connectivity] Check failed", ex);
                }
            });
        }

        private async Task<(bool Ok, long Ms)> ProbeTunnelAsync()
        {
            var urls = new[]
            {
                "http://www.gstatic.com/generate_204",
                "http://cp.cloudflare.com/generate_204"
            };

            for (int round = 0; round < 2; round++)
            {
                foreach (var url in urls)
                {
                    if (_manualStopRequested) return (false, 0);
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        using var handler = new System.Net.Http.HttpClientHandler
                        {
                            Proxy = new WebProxy($"http://127.0.0.1:{HttpPort}"),
                            UseProxy = true
                        };
                        using var client = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
                        using var resp = await client.GetAsync(url).ConfigureAwait(false);
                        if ((int)resp.StatusCode == 204 || resp.IsSuccessStatusCode)
                            return (true, sw.ElapsedMilliseconds);
                    }
                    catch { }
                }
            }
            return (false, 0);
        }

        private bool RestartSeamless(AppConfig cfg)
        {
            lock (_startStopLock)
            {
                if (_manualStopRequested) return false;
                _isRecoveringDns = true;
                try
                {
                    StopProcessesLocked(notifyStateChanged: false);
                    Thread.Sleep(250);
                    ResetDnsWatchdogWindow();
                    return StartInternalLocked(cfg);
                }
                finally
                {
                    _isRecoveringDns = false;
                }
            }
        }

        private async Task EnsureTunnelWorksAsync(string reason)
        {
            if (Interlocked.CompareExchange(ref _connectivityHealingInProgress, 1, 0) != 0)
                return;

            try
            {
                if (_manualStopRequested || Volatile.Read(ref _dnsHealingInProgress) == 1)
                    return;

                var cfg = _lastActiveConfig;
                if (cfg == null || cfg.ActiveServerIndex < 0 || cfg.ActiveServerIndex >= cfg.Servers.Count)
                    return;

                var srv = cfg.Servers[cfg.ActiveServerIndex];
                _lastProbeUtc = DateTime.UtcNow;

                var (ok, ms) = await ProbeTunnelAsync().ConfigureAwait(false);
                if (_manualStopRequested) return;
                if (ok)
                {
                    EmitLog($"[Связь] Сервер отвечает через туннель ({ms} мс).");
                    return;
                }

                int originalLevel = Math.Clamp(srv.AntiDpiLevel, 0, MaxAntiDpiLevel);
                EmitLog($"[Связь] Сервер не отвечает через туннель ({reason}). Похоже, провайдер (DPI) блокирует рукопожатие — подбираю обход...");
                AppLogger.Warn($"[Connectivity] Tunnel probe failed ({reason}), server={srv.Server}, level={originalLevel}");

                // Try every other anti-DPI level starting from the next one
                for (int step = 1; step <= MaxAntiDpiLevel; step++)
                {
                    if (_manualStopRequested) return;
                    int lvl = (originalLevel + step) % (MaxAntiDpiLevel + 1);
                    srv.AntiDpiLevel = lvl;

                    string desc = lvl switch
                    {
                        0 => "обычный режим",
                        1 => "finalmask фрагментация 100-200 байт",
                        2 => "finalmask фрагментация 10-30 байт",
                        _ => "компактный ClientHello (Safari) + фрагментация 10-30 байт"
                    };
                    EmitLog($"[Анти-DPI] Пробую: {desc}...");

                    if (!RestartSeamless(cfg))
                        return;
                    StateChanged?.Invoke();

                    await Task.Delay(1500).ConfigureAwait(false);
                    _lastProbeUtc = DateTime.UtcNow;
                    var (ok2, ms2) = await ProbeTunnelAsync().ConfigureAwait(false);
                    if (_manualStopRequested) return;

                    if (ok2)
                    {
                        EmitLog($"[Анти-DPI] Связь восстановлена: {desc} ({ms2} мс). Настройка сохранена для сервера «{srv.Name}».");
                        AppLogger.Info($"[Connectivity] Recovered with anti-DPI level {lvl} for {srv.Server}");
                        try { ConfigChanged?.Invoke(); } catch { }
                        return;
                    }
                }

                // Nothing helped: return to the original level and run direct TLS/SNI block diagnostics
                srv.AntiDpiLevel = originalLevel;
                if (RestartSeamless(cfg))
                    StateChanged?.Invoke();
                _lastProbeUtc = DateTime.UtcNow;

                string diagIp = !string.IsNullOrEmpty(_activeResolvedServerIp) ? _activeResolvedServerIp : srv.Server;
                await DiagnoseDirectServerBlockAsync(diagIp, srv.ServerPort, srv.Sni).ConfigureAwait(false);
                AppLogger.Warn($"[Connectivity] All anti-DPI levels failed for {srv.Server}");
            }
            finally
            {
                Interlocked.Exchange(ref _connectivityHealingInProgress, 0);
            }
        }

        private async Task DiagnoseDirectServerBlockAsync(string ipOrHost, int port, string? serverSni)
        {
            if (string.IsNullOrWhiteSpace(ipOrHost) || port <= 0)
                return;

            string sni = string.IsNullOrWhiteSpace(serverSni) ? ipOrHost : serverSni.Trim();
            var sniProbe = await ProbeDirectTlsHandshakeAsync(ipOrHost, port, sni).ConfigureAwait(false);
            var neutralProbe = await ProbeDirectTlsHandshakeAsync(ipOrHost, port, "ya.ru").ConfigureAwait(false);

            EmitLog($"[Диагностика] Прямой TLS к {ipOrHost}:{port} с SNI «{sni}» → {sniProbe.Summary}");
            EmitLog($"[Диагностика] Прямой TLS к {ipOrHost}:{port} с SNI «ya.ru» → {neutralProbe.Summary}");

            if (!sniProbe.GotServerTlsReply && neutralProbe.GotServerTlsReply)
            {
                EmitLog($"[Диагностика] ВЫВОД: Провайдер блокирует конкретно SNI «{sni}». Смените SNI (dest) на сервере 3x-ui (например на другой доступный сайт).");
            }
            else if (!sniProbe.GotServerTlsReply && !neutralProbe.GotServerTlsReply)
            {
                EmitLog($"[Диагностика] ВЫВОД: Провайдер (ТСПУ) режет сам TLS-трафик до IP {ipOrHost}:{port} (даже при смене SNI). " +
                        "Клиентскими настройками TCP:443 это не обойти — нужен другой сервер/IP, релей в РФ или транспорт XHTTP/CDN.");
            }
            else
            {
                EmitLog($"[Диагностика] ВЫВОД: TLS до {ipOrHost}:{port} проходит без блокировки провайдером, но VLESS Reality не авторизовался. " +
                        "Проверьте системное время на ПК (разница с сервером должна быть < 2 мин) и параметры pbk/sid/uuid.");
            }
        }

        private static async Task<(bool GotServerTlsReply, string Summary)> ProbeDirectTlsHandshakeAsync(string hostOrIp, int port, string sni)
        {
            try
            {
                using var cts = new CancellationTokenSource(3500);
                using var tcp = new TcpClient(AddressFamily.InterNetwork);
                var sw = Stopwatch.StartNew();
                if (IPAddress.TryParse(hostOrIp, out var ip))
                    await tcp.ConnectAsync(ip, port, cts.Token).ConfigureAwait(false);
                else
                    await tcp.ConnectAsync(hostOrIp, port, cts.Token).ConfigureAwait(false);

                using var ssl = new System.Net.Security.SslStream(tcp.GetStream(), false, (sender, cert, chain, errors) => true);
                await ssl.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions
                {
                    TargetHost = sni,
                    EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13
                }, cts.Token).ConfigureAwait(false);

                string subj = ssl.RemoteCertificate?.Subject ?? "cert";
                return (true, $"ответ получен за {sw.ElapsedMilliseconds} мс ({subj})");
            }
            catch (OperationCanceledException)
            {
                return (false, "ТАЙМАУТ после ClientHello (тихий сброс ТСПУ/DPI)");
            }
            catch (IOException ioEx) when (ioEx.InnerException is SocketException sockEx)
            {
                return (false, $"разрыв соединения ({sockEx.SocketErrorCode} — вероятный RST от DPI)");
            }
            catch (System.Security.Authentication.AuthenticationException authEx)
            {
                // TLS alert from server means packets actually reached the server and came back!
                return (true, $"TLS-ответ от сервера ({authEx.Message})");
            }
            catch (Exception ex)
            {
                return (false, $"ошибка ({ex.GetType().Name}: {ex.Message})");
            }
        }

        public static string? GetPhysicalDefaultGateway()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (ni.Name.IndexOf("tun", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (ni.Name.IndexOf("bksh_", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (ni.Description.IndexOf("tun", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (ni.Description.IndexOf("wintun", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                    var props = ni.GetIPProperties();
                    foreach (var gw in props.GatewayAddresses)
                    {
                        if (gw.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !gw.Address.Equals(IPAddress.Any) &&
                            !gw.Address.ToString().StartsWith("172.18."))
                        {
                            return gw.Address.ToString();
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private void AddHostRoute(string destination, string gateway, string mask = "255.255.255.255")
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "route.exe",
                    Arguments = $"add {destination} mask {mask} {gateway} metric 1",
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                using var p = Process.Start(psi);
                p?.WaitForExit(1000);
                lock (_addedRoutes)
                {
                    if (!_addedRoutes.Contains(destination))
                        _addedRoutes.Add(destination);
                }
            }
            catch { }
        }

        private void RemoveHostRoutes()
        {
            lock (_addedRoutes)
            {
                foreach (var dest in _addedRoutes)
                {
                    try
                    {
                        var psi = new ProcessStartInfo
                        {
                            FileName = "route.exe",
                            Arguments = $"delete {dest}",
                            CreateNoWindow = true,
                            UseShellExecute = false
                        };
                        using var p = Process.Start(psi);
                        p?.WaitForExit(1000);
                    }
                    catch { }
                }
                _addedRoutes.Clear();
            }
        }

        public static void WaitForTunAdapterCleanup(string? specificName = null, int maxChecks = 5)
        {
            try
            {
                for (int i = 0; i < maxChecks; i++)
                {
                    bool hasTun = false;
                    foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (!string.IsNullOrEmpty(specificName))
                        {
                            if (string.Equals(ni.Name, specificName, StringComparison.OrdinalIgnoreCase))
                            {
                                hasTun = true;
                                break;
                            }
                        }
                        else
                        {
                            if (ni.Name.IndexOf("singbox_tun", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                ni.Name.IndexOf("bksh_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                ni.Description.IndexOf("sing-tun", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                ni.Description.IndexOf("wintun", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                hasTun = true;
                                break;
                            }
                        }
                    }
                    if (!hasTun) break;
                    Thread.Sleep(100);
                }
            }
            catch { }
        }

        public static void KillOrphanProcesses()
        {
            foreach (var name in new[] { "sing-box", "xray" })
            {
                try
                {
                    foreach (var proc in Process.GetProcessesByName(name))
                    {
                        try
                        {
                            proc.Kill();
                            proc.WaitForExit(1000);
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        private bool StartProxy(AppConfig config)
        {
            if (!File.Exists(_xrayExe))
                throw new FileNotFoundException($"xray.exe не найден в папке bin: {_xrayExe}");

            KillOrphanProcesses();
            RemoveHostRoutes();

            GenerateConfig(config);

            var startInfo = new ProcessStartInfo
            {
                FileName = _xrayExe,
                Arguments = $"run -c \"{_configFile}\"",
                WorkingDirectory = _appDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.EnvironmentVariables["xray.location.asset"] = _binDir;

            var xrayProc = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            xrayProc.OutputDataReceived += (s, e) => OnEngineLogReceived("", e.Data);
            xrayProc.ErrorDataReceived += (s, e) => OnEngineLogReceived("", e.Data);
            xrayProc.Exited += (s, e) =>
            {
                if (ReferenceEquals(_process, xrayProc) && !_isRecoveringDns)
                {
                    SystemProxy.SetProxy(false);
                    StateChanged?.Invoke();
                }
            };

            _process = xrayProc;
            xrayProc.Start();
            xrayProc.BeginOutputReadLine();
            xrayProc.BeginErrorReadLine();

            SystemProxy.SetProxy(true, "127.0.0.1", HttpPort, config.CustomDirectDomains);

            _statsCts = new CancellationTokenSource();
            _ = RunStatsWorkerAsync(_statsCts.Token);

            StateChanged?.Invoke();
            return true;
        }

        private bool StartTun(AppConfig config)
        {
            if (!File.Exists(_singBoxExe))
                throw new FileNotFoundException($"sing-box.exe не найден в папке bin: {_singBoxExe}");
            if (!File.Exists(_xrayExe))
                throw new FileNotFoundException($"xray.exe не найден в папке bin: {_xrayExe}");

            // Ensure elevation for TUN mode virtual adapter creation
            if (!IsAdministrator())
            {
                var exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? Path.Combine(_appDir, "bksh2ray.exe");
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = $"--wait-pid {Environment.ProcessId}",
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = _appDir
                };
                try
                {
                    Process.Start(psi);
                    Environment.Exit(0);
                    return false;
                }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    throw new InvalidOperationException("Для включения режима TUN требуются права администратора (UAC был отклонён).");
                }
            }

            KillOrphanProcesses();
            RemoveHostRoutes();

            // Add static host routes to physical default gateway to prevent outbound traffic looping into singbox_tun
            var gateway = GetPhysicalDefaultGateway();
            if (!string.IsNullOrEmpty(gateway))
            {
                foreach (var resolvedIp in _activeResolvedServerAllIps)
                {
                    if (IPAddress.TryParse(resolvedIp, out var rip) && rip.AddressFamily == AddressFamily.InterNetwork)
                    {
                        AddHostRoute(rip.ToString(), gateway, "255.255.255.255");
                    }
                }

                if (config.Servers != null)
                {
                    foreach (var s in config.Servers)
                    {
                        if (string.IsNullOrWhiteSpace(s.Server)) continue;
                        var host = s.Server.Trim();
                        if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                        {
                            AddHostRoute(ip.ToString(), gateway, "255.255.255.255");
                        }
                        else if (!string.IsNullOrWhiteSpace(s.LastResolvedIp) &&
                                 IPAddress.TryParse(s.LastResolvedIp.Trim(), out var cachedIp) &&
                                 cachedIp.AddressFamily == AddressFamily.InterNetwork)
                        {
                            AddHostRoute(cachedIp.ToString(), gateway, "255.255.255.255");
                        }
                    }
                }

                // Direct DNS & GeoHide subnets routed via physical gateway
                AddHostRoute("77.88.8.8", gateway, "255.255.255.255");
                AddHostRoute("77.88.8.1", gateway, "255.255.255.255");
                AddHostRoute("94.140.14.14", gateway, "255.255.255.255");
                AddHostRoute("223.5.5.5", gateway, "255.255.255.255");
                AddHostRoute("193.233.112.0", gateway, "255.255.255.0");
                AddHostRoute("45.155.204.0", gateway, "255.255.255.0");
                AddHostRoute("46.8.158.0", gateway, "255.255.255.0");
                AddHostRoute("37.230.192.0", gateway, "255.255.255.0");
                AddHostRoute("217.65.83.0", gateway, "255.255.255.0");
                AddHostRoute("109.202.29.0", gateway, "255.255.255.0");
            }

            // 1. Generate Xray config and start Xray backend to handle VLESS
            GenerateConfig(config, isTunMode: true);

            var xrayStartInfo = new ProcessStartInfo
            {
                FileName = _xrayExe,
                Arguments = $"run -c \"{_configFile}\"",
                WorkingDirectory = _appDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            xrayStartInfo.EnvironmentVariables["xray.location.asset"] = _binDir;

            var xrayProc = new Process { StartInfo = xrayStartInfo, EnableRaisingEvents = true };
            xrayProc.OutputDataReceived += (s, e) => OnEngineLogReceived("", e.Data);
            xrayProc.ErrorDataReceived += (s, e) => OnEngineLogReceived("", e.Data);

            _process = xrayProc;
            xrayProc.Start();
            xrayProc.BeginOutputReadLine();
            xrayProc.BeginErrorReadLine();
            Thread.Sleep(250);

            // 2. Generate Sing-box TUN config with unique interface name to prevent Wintun registry collisions
            int sessionIndex = Interlocked.Increment(ref _tunSessionCounter);
            int slot = sessionIndex % 60;
            string uniqueTag = Guid.NewGuid().ToString("N").Substring(0, 6);
            _currentTunInterface = $"bksh_{uniqueTag}";
            string tunIp = $"172.18.{(slot * 4) % 240 + 4}.1/30";
            string tunDns = $"172.18.{(slot * 4) % 240 + 4}.2";

            GenerateSingBoxConfig(config, _currentTunInterface, tunIp, tunDns);

            var sbStartInfo = new ProcessStartInfo
            {
                FileName = _singBoxExe,
                Arguments = $"run --disable-color -c \"{_singBoxConfigFile}\"",
                WorkingDirectory = _appDir,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            bool startedSuccessfully = false;
            const int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                if (attempt > 1)
                {
                    EmitLog($"[TUN] Ошибка инициализации адаптера (попытка {attempt - 1}/{maxAttempts}). Автоматический перезапуск профиля...");
                    try
                    {
                        if (_singBoxProcess != null && !_singBoxProcess.HasExited)
                        {
                            _singBoxProcess.Kill();
                            _singBoxProcess.WaitForExit(400);
                        }
                    }
                    catch { }
                    _singBoxProcess = null;

                    KillOrphanProcesses();

                    sessionIndex = Interlocked.Increment(ref _tunSessionCounter);
                    slot = sessionIndex % 60;
                    uniqueTag = Guid.NewGuid().ToString("N").Substring(0, 6);
                    _currentTunInterface = $"bksh_{uniqueTag}";
                    tunIp = $"172.18.{(slot * 4) % 240 + 4}.1/30";
                    tunDns = $"172.18.{(slot * 4) % 240 + 4}.2";
                    GenerateSingBoxConfig(config, _currentTunInterface, tunIp, tunDns);
                    Thread.Sleep(150);
                }

                // Verify Xray backend is still running; restart if needed
                if (_process == null || _process.HasExited)
                {
                    EmitLog("[TUN] Перезапуск Xray backend...");
                    try { _process?.Kill(); } catch { }
                    var restartedXray = new Process { StartInfo = xrayStartInfo, EnableRaisingEvents = true };
                    restartedXray.OutputDataReceived += (s, e) => OnEngineLogReceived("", e.Data);
                    restartedXray.ErrorDataReceived += (s, e) => OnEngineLogReceived("", e.Data);
                    restartedXray.Start();
                    restartedXray.BeginOutputReadLine();
                    restartedXray.BeginErrorReadLine();
                    _process = restartedXray;
                    Thread.Sleep(200);
                }

                try
                {
                    var tunReadyEvent = new ManualResetEventSlim(false);
                    bool hasFailed = false;

                    void HandleLog(string? raw)
                    {
                        if (string.IsNullOrEmpty(raw)) return;
                        var clean = StripAnsi(raw);
                        OnEngineLogReceived("[TUN] ", clean);

                        // Instant error detection within 1 second
                        if (clean.Contains("Cannot create a file", StringComparison.OrdinalIgnoreCase) ||
                            clean.Contains("Element not found", StringComparison.OrdinalIgnoreCase) ||
                            clean.Contains("take too much time", StringComparison.OrdinalIgnoreCase) ||
                            clean.Contains("FATAL", StringComparison.OrdinalIgnoreCase) ||
                            clean.Contains("panic:", StringComparison.OrdinalIgnoreCase) ||
                            clean.Contains("create adapter: failed", StringComparison.OrdinalIgnoreCase) ||
                            clean.Contains("failed to open tun", StringComparison.OrdinalIgnoreCase))
                        {
                            hasFailed = true;
                            tunReadyEvent.Set();
                            return;
                        }

                        if (clean.Contains("started at", StringComparison.OrdinalIgnoreCase) ||
                            clean.Contains("sing-box started", StringComparison.OrdinalIgnoreCase))
                        {
                            tunReadyEvent.Set();
                        }
                    }

                    _singBoxProcess = new Process { StartInfo = sbStartInfo, EnableRaisingEvents = true };
                    _singBoxProcess.OutputDataReceived += (s, e) => HandleLog(e.Data);
                    _singBoxProcess.ErrorDataReceived += (s, e) => HandleLog(e.Data);

                    _singBoxProcess.Start();
                    _singBoxProcess.BeginOutputReadLine();
                    _singBoxProcess.BeginErrorReadLine();

                    int waited = 0;
                    while (waited < 1000)
                    {
                        if (tunReadyEvent.Wait(50)) break;
                        if (_singBoxProcess.HasExited) break;
                        waited += 50;
                    }

                    if (tunReadyEvent.IsSet && !hasFailed && !_singBoxProcess.HasExited)
                    {
                        startedSuccessfully = true;
                        break;
                    }
                    else
                    {
                        try
                        {
                            if (_singBoxProcess != null && !_singBoxProcess.HasExited)
                            {
                                _singBoxProcess.Kill();
                                _singBoxProcess.WaitForExit(300);
                            }
                        }
                        catch { }
                    }
                }
                catch
                {
                    if (attempt == maxAttempts) throw;
                }
            }

            if (!startedSuccessfully)
            {
                StopProcessesLocked(notifyStateChanged: true);
                throw new InvalidOperationException("Не удалось инициализировать виртуальный адаптер TUN. Автоматический повтор профиля...");
            }

            // Guard Exited handlers by process reference so old killed instances never stop a newly restarted session
            var boundXray = _process;
            var boundSingBox = _singBoxProcess;
            if (boundXray != null)
            {
                boundXray.Exited += (s, e) =>
                {
                    if (ReferenceEquals(_process, boundXray) && !_isRecoveringDns)
                        Stop();
                };
            }
            if (boundSingBox != null)
            {
                boundSingBox.Exited += (s, e) =>
                {
                    if (ReferenceEquals(_singBoxProcess, boundSingBox) && !_isRecoveringDns)
                        Stop();
                };
            }

            // Disable system proxy (transparent TUN routing)
            SystemProxy.SetProxy(false);

            // Start speedometer worker (queries Xray stats API)
            _statsCts = new CancellationTokenSource();
            _ = RunStatsWorkerAsync(_statsCts.Token);

            EmitLog($"[TUN] Адаптер {_currentTunInterface} запущен, трафик маршрутизируется через VLESS");
            StateChanged?.Invoke();
            return true;
        }

        public void Stop()
        {
            lock (_startStopLock)
            {
                _manualStopRequested = true;
                _isRecoveringDns = false;
                ResetDnsWatchdogWindow();
                StopProcessesLocked(notifyStateChanged: true);
            }
        }

        private void StopProcessesLocked(bool notifyStateChanged)
        {
            SystemProxy.SetProxy(false);
            RemoveHostRoutes();

            _statsCts?.Cancel();
            _statsCts = null;

            var sb = _singBoxProcess;
            _singBoxProcess = null;
            if (sb != null && !sb.HasExited)
            {
                try
                {
                    sb.Kill();
                    sb.WaitForExit(1000);
                }
                catch { }
            }

            var xr = _process;
            _process = null;
            if (xr != null && !xr.HasExited)
            {
                try
                {
                    xr.Kill();
                    xr.WaitForExit(1000);
                }
                catch { }
            }

            KillOrphanProcesses();

            if (notifyStateChanged)
            {
                StateChanged?.Invoke();
            }
        }

        public void RestartIfRunning(AppConfig config)
        {
            lock (_startStopLock)
            {
                if (!IsRunning) return;
                _isRecoveringDns = true;
                try
                {
                    StopProcessesLocked(notifyStateChanged: false);
                    Thread.Sleep(350);
                    _manualStopRequested = false;
                    _lastActiveConfig = config;
                    ResetDnsWatchdogWindow();
                    PrepareServerEndpointAndDnsProfile(config);
                    StartInternalLocked(config);
                }
                finally
                {
                    _isRecoveringDns = false;
                    StateChanged?.Invoke();
                }
                ScheduleConnectivityCheck("перезапуск", 2500);
            }
        }

        private async Task RunStatsWorkerAsync(CancellationToken token)
        {
            long prevDown = 0;
            long prevUp = 0;
            var prevTime = DateTime.UtcNow;

            while (!token.IsCancellationRequested && (_process != null && !_process.HasExited))
            {
                await Task.Delay(1000, token);
                var now = DateTime.UtcNow;
                var dt = Math.Max((now - prevTime).TotalSeconds, 0.1);

                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = _xrayExe,
                        Arguments = $"api statsquery --server=127.0.0.1:{ApiPort}",
                        WorkingDirectory = _appDir,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        CreateNoWindow = true
                    };
                    using var p = Process.Start(psi);
                    if (p != null)
                    {
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                        cts.CancelAfter(1500);

                        var outputTask = p.StandardOutput.ReadToEndAsync();
                        var exitTask = p.WaitForExitAsync(cts.Token);
                        await Task.WhenAll(outputTask, exitTask);
                        var output = outputTask.Result;

                        if (!string.IsNullOrEmpty(output))
                        {
                            using var doc = JsonDocument.Parse(output);
                            long currDown = 0;
                            long currUp = 0;

                            if (doc.RootElement.TryGetProperty("stat", out var statArr))
                            {
                                foreach (var item in statArr.EnumerateArray())
                                {
                                    var name = item.GetProperty("name").GetString() ?? "";
                                    long val = 0;
                                    if (item.TryGetProperty("value", out var valProp))
                                        val = valProp.GetInt64();

                                    if (name.Contains("outbound>>>proxy>>>traffic>>>downlink"))
                                        currDown += val;
                                    else if (name.Contains("outbound>>>proxy>>>traffic>>>uplink"))
                                        currUp += val;
                                }

                                TrackTrafficForWatchdog(currDown, currUp, now);

                                double downBps = prevDown > 0 ? Math.Max(0.0, (currDown - prevDown) / dt) : 0.0;
                                double upBps = prevUp > 0 ? Math.Max(0.0, (currUp - prevUp) / dt) : 0.0;

                                prevDown = currDown;
                                prevUp = currUp;
                                prevTime = now;

                                SpeedUpdated?.Invoke(downBps, upBps, currDown, currUp);
                            }
                        }
                    }
                }
                catch
                {
                    // Ignore stats errors during shutdown or polling
                }
            }
        }
    }
}
