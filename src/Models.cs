using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace bksh2ray
{
    public class Subscription
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("url")]
        public string Url { get; set; } = "";

        [JsonPropertyName("updated_at")]
        public string UpdatedAt { get; set; } = "";

        [JsonPropertyName("upload_bytes")]
        public long UploadBytes { get; set; } = 0;

        [JsonPropertyName("download_bytes")]
        public long DownloadBytes { get; set; } = 0;

        [JsonPropertyName("total_bytes")]
        public long TotalBytes { get; set; } = 0;

        [JsonPropertyName("expire_timestamp")]
        public long ExpireTimestamp { get; set; } = 0;

        [JsonPropertyName("server_count")]
        public int ServerCount { get; set; } = 0;
    }

    public class VlessServer
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("server")]
        public string Server { get; set; } = "";

        [JsonPropertyName("server_port")]
        public int ServerPort { get; set; } = 443;

        [JsonPropertyName("uuid")]
        public string Uuid { get; set; } = "";

        [JsonPropertyName("flow")]
        public string Flow { get; set; } = "";

        [JsonPropertyName("security")]
        public string Security { get; set; } = "none";

        [JsonPropertyName("sni")]
        public string Sni { get; set; } = "";

        [JsonPropertyName("pbk")]
        public string Pbk { get; set; } = "";

        [JsonPropertyName("sid")]
        public string Sid { get; set; } = "";

        [JsonPropertyName("spx")]
        public string Spx { get; set; } = "";

        [JsonPropertyName("fp")]
        public string Fp { get; set; } = "chrome";

        [JsonPropertyName("type")]
        public string Type { get; set; } = "tcp";

        [JsonPropertyName("host")]
        public string Host { get; set; } = "";

        [JsonPropertyName("path")]
        public string Path { get; set; } = "";

        [JsonPropertyName("service_name")]
        public string ServiceName { get; set; } = "";

        [JsonPropertyName("alpn")]
        public string Alpn { get; set; } = "";

        [JsonPropertyName("total_bytes")]
        public long TotalBytes { get; set; } = 0;

        [JsonPropertyName("last_resolved_ip")]
        public string LastResolvedIp { get; set; } = "";

        // 0 = обычный режим, 1..3 = фрагментация TLS ClientHello против DPI провайдера
        [JsonPropertyName("anti_dpi_level")]
        public int AntiDpiLevel { get; set; } = 0;

        [JsonPropertyName("subscription_id")]
        public string SubscriptionId { get; set; } = "";

        [JsonPropertyName("subscription_name")]
        public string SubscriptionName { get; set; } = "";
    }

    public class AppConfig
    {
        [JsonPropertyName("servers")]
        public List<VlessServer> Servers { get; set; } = new();

        [JsonPropertyName("subscriptions")]
        public List<Subscription> Subscriptions { get; set; } = new();

        [JsonPropertyName("active_server_index")]
        public int ActiveServerIndex { get; set; } = -1;

        [JsonPropertyName("preset_ru")]
        public bool PresetRu { get; set; } = true;

        [JsonPropertyName("system_proxy")]
        public bool SystemProxy { get; set; } = true;

        [JsonPropertyName("mode")]
        public string Mode { get; set; } = "proxy";

        [JsonPropertyName("dns_profile_index")]
        public int DnsProfileIndex { get; set; } = 0;

        [JsonPropertyName("custom_direct_domains")]
        public List<string> CustomDirectDomains { get; set; } = new();
    }
}
