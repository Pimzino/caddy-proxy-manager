namespace CaddyManager.Core.Models;

/// <summary>Marker for singleton settings documents stored via IStore.GetSettings/SaveSettings.</summary>
public interface ISettingsDocument { }

public enum AcmeCa { LetsEncrypt, LetsEncryptStaging, ZeroSsl, Custom }
/// <summary>How ACME proves control of a domain.</summary>
public enum AcmeChallengeType
{
    /// <summary>HTTP-01 / TLS-ALPN-01 answered by Caddy on ports 80/443 (needs inbound reachability from the CA).</summary>
    Http,
    /// <summary>DNS-01: a TXT record is created through the configured caddy-dns provider (no inbound port needed; required for wildcards).</summary>
    Dns,
}

/// <summary>Where Caddy keeps certificates, ACME accounts, locks and the internal CA. Servers sharing it form a Caddy cluster.</summary>
public enum StorageBackend
{
    /// <summary>AppPaths.CaddyStorageDir on this server (default; not shared).</summary>
    Local,
    /// <summary>file_system storage in a folder shared by every server (local path or UNC \\server\share\caddy).</summary>
    FileSystem,
    /// <summary>Redis via the github.com/pberkel/caddy-storage-redis plugin (module caddy.storage.redis).</summary>
    Redis,
    /// <summary>Any other storage module: StorageJsonProtected holds the full storage object including "module".</summary>
    Custom,
}

public enum DefaultSiteBehavior { NotFound, CloseConnection, Redirect, CaddyWelcome }
public enum ConfigMode
{
    /// <summary>Config generated from hosts/certs/access lists in the UI.</summary>
    Managed,
    /// <summary>User-authored Caddyfile is loaded verbatim (escape hatch).</summary>
    Caddyfile,
}

/// <summary>Global Caddy behaviour. Owned by the Config module.</summary>
public sealed class CaddySettings : ISettingsDocument
{
    public ConfigMode Mode { get; set; } = ConfigMode.Managed;
    public string RawCaddyfile { get; set; } = "";

    // ACME
    public string AcmeEmail { get; set; } = "";
    public AcmeCa AcmeCa { get; set; } = AcmeCa.LetsEncrypt;
    public string? CustomAcmeDirectory { get; set; }
    /// <summary>External account binding (ZeroSSL / some private CAs).</summary>
    public string? EabKeyId { get; set; }
    /// <summary>Protected with ISecretProtector.</summary>
    public string? EabMacKeyProtected { get; set; }
    /// <summary>Trust this PEM root when talking to a custom ACME CA (path).</summary>
    public string? CustomAcmeRootPath { get; set; }
    public bool DisableHttpChallenge { get; set; }
    public bool DisableTlsAlpnChallenge { get; set; }
    /// <summary>
    /// Names (wildcards allowed) Caddy obtains and renews certificates for although no host here serves them, e.g. for a
    /// mail server that reads the files (Caddyfile option tls_automate_names, v2.11.6; tls.certificates.automate). Names
    /// a public CA cannot certify get a certificate from Caddy's internal CA.
    /// </summary>
    public List<string> CertificateNames { get; set; } = new();

    // Listeners
    public int HttpPort { get; set; } = 80;
    public int HttpsPort { get; set; } = 443;
    /// <summary>
    /// Port clients use to reach HTTPS when it differs from HttpsPort (NAT/port forwarding, e.g. public 443 → 8443).
    /// Used for HTTP→HTTPS redirects. null = same as HttpsPort.
    /// </summary>
    public int? PublicHttpsPort { get; set; }
    /// <summary>
    /// HTTP/3 (QUIC on UDP HttpsPort). Off by default: optional (browsers fall back to HTTP/2), needs a UDP firewall
    /// rule, and gains little for internal sites.
    /// </summary>
    public bool EnableHttp3 { get; set; }
    /// <summary>Bind to specific addresses (empty = all interfaces).</summary>
    public List<string> BindAddresses { get; set; } = new();

    public DefaultSiteBehavior DefaultSite { get; set; } = DefaultSiteBehavior.NotFound;
    public string? DefaultRedirectUrl { get; set; }

    /// <summary>CIDRs of trusted upstream proxies/load balancers (for real client IP).</summary>
    public List<string> TrustedProxies { get; set; } = new();
    /// <summary>"debug" | "info" | "warn" | "error"</summary>
    public string LogLevel { get; set; } = "info";

    // Request limits and headers (apps.http.servers.*; Caddy defaults since v2.11.6)
    /// <summary>
    /// Largest request line plus headers Caddy accepts, in KiB (max_header_bytes); larger requests get 431.
    /// null = Caddy default (16 KiB since v2.11.6, 1 MiB before).
    /// </summary>
    public int? MaxRequestHeaderKb { get; set; }
    /// <summary>Abort a request whose body upload makes no progress for this long (read_idle_timeout, Caddy v2.11.6+). null = Caddy default (1 min).</summary>
    public int? ReadIdleTimeoutSeconds { get; set; }
    /// <summary>Abort a response whose client accepts no data for this long (write_idle_timeout, Caddy v2.11.6+). null = Caddy default (1 min).</summary>
    public int? WriteIdleTimeoutSeconds { get; set; }
    /// <summary>
    /// Abort an upload that does not sustain this many bytes per second, averaged from its start (read_min_rate,
    /// Caddy v2.11.6+): catches a client that trickles just enough never to be idle. null = no minimum.
    /// </summary>
    public int? ReadMinRateBytes { get; set; }
    /// <summary>The same for responses the client reads too slowly (write_min_rate). null = no minimum.</summary>
    public int? WriteMinRateBytes { get; set; }
    /// <summary>
    /// Most KiB Caddy writes to a client in one go (max_write_chunk, Caddy v2.11.6+). The download idle timeout must
    /// cover one such write, so a smaller value lets slower clients finish. null = Caddy default (64 KiB).
    /// </summary>
    public int? MaxWriteChunkKb { get; set; }
    /// <summary>
    /// Client request headers with "_" or "." in the name that Caddy keeps instead of dropping (expected_underscore_headers /
    /// expected_dot_headers, Caddy v2.11.6+). Exact names, or a prefix ending in "*" (the prefix must contain "_" or ".").
    /// </summary>
    public List<string> KeptRequestHeaders { get; set; } = new();
    /// <summary>
    /// Name that identifies this proxy in the Proxy-Status response header (RFC 9209) when Caddy refuses to forward a
    /// message incrementally (reverse_proxy proxy_status_name, Caddy v2.11.7+). null = no header.
    /// </summary>
    public string? ProxyStatusName { get; set; }

    /// <summary>Largest request body in KiB for hosts without a value of their own (request_body max_size); null = no limit.</summary>
    public int? MaxRequestBodyKb { get; set; }
    /// <summary>Pages shown instead of errors on every host (after the host's own pages) and for unknown host names.</summary>
    public List<ErrorPage> ErrorPages { get; set; } = new();

    // Per-host access logs
    /// <summary>Also start a new access log file every this many days (writer roll_interval, Caddy v2.11.0+). null = by size only.</summary>
    public int? AccessLogRollDays { get; set; }
    /// <summary>
    /// Cookie names whose values are written as a short hash in the per-host access logs, in the request's Cookie header
    /// (log filter "cookie") and the response's Set-Cookie header (log filter "set_cookie", Caddy v2.11.6+). Only matters
    /// when credentials are logged (server option logs.should_log_credentials); otherwise Caddy redacts both headers.
    /// </summary>
    public List<string> AccessLogHashedCookies { get; set; } = new();

    /// <summary>Caddy admin API listen address. Keep on loopback.</summary>
    public string AdminListen { get; set; } = "127.0.0.1:2019";

    /// <summary>Shared folder where uploaded certificates are written. Empty = AppPaths.DefaultCertificateStore.</summary>
    public string? CertificateStorePath { get; set; }

    /// <summary>Global raw JSON merged into apps.http.servers.* (advanced) — optional.</summary>
    public string? ServerOptionsJson { get; set; }

    // ---- Plugin / advanced configuration (managed mode)
    /// <summary>
    /// JSON object of extra Caddy apps keyed by app name (e.g. {"dynamic_dns": {...}, "crowdsec": {...}}) for plugins
    /// that add top-level apps. Apps the manager generates (http, tls, pki, layer4) cannot be overridden here.
    /// </summary>
    public string? ExtraAppsJson { get; set; }
    /// <summary>
    /// Secret JSON object deep-merged into every ACME issuer — e.g. a DNS challenge provider from a caddy-dns plugin:
    /// {"challenges":{"dns":{"provider":{"name":"cloudflare","api_token":"..."}}}}. Enables wildcard ACME certificates.
    /// Protected with ISecretProtector (wire: hasAcmeIssuerJson / acmeIssuerJson).
    /// </summary>
    public string? AcmeIssuerJsonProtected { get; set; }
    /// <summary>JSON object merged into every TLS connection policy (e.g. {"protocol_min":"tls1.3"} or client_authentication for mTLS).</summary>
    public string? TlsConnectionPolicyJson { get; set; }

    // ---- Round 3: DNS-01 challenge (first-class caddy-dns provider)
    /// <summary>Challenge used by ACME hosts whose SiteHost.AcmeChallenge is Default.</summary>
    public AcmeChallengeType DefaultAcmeChallenge { get; set; } = AcmeChallengeType.Http;
    /// <summary>caddy-dns provider name (module dns.providers.&lt;name&gt;, package github.com/caddy-dns/&lt;name&gt;), e.g. "cloudflare"; null/"" = none.</summary>
    public string? DnsProvider { get; set; }
    /// <summary>Non-secret provider fields by JSON field name (e.g. {"subscription_id": "..."}). Values are strings; the generator converts per the provider catalog field type.</summary>
    public Dictionary<string, string> DnsProviderOptions { get; set; } = new();
    /// <summary>
    /// Secret provider fields as a protected JSON object {"api_token": "..."}. Wire: output <c>dnsProviderSecretFields</c> (names
    /// of the fields that are set), input <c>dnsProviderSecrets</c> (object: key → string sets, key → "" clears that key, keys
    /// absent unchanged; null/absent = unchanged, {} with <c>"dnsProviderSecretsClear": true</c> clears all).
    /// </summary>
    public string? DnsProviderSecretsProtected { get; set; }
    /// <summary>Wait before the first propagation check (challenges.dns.propagation_delay). null = Caddy default (0).</summary>
    public int? DnsPropagationDelaySeconds { get; set; }
    /// <summary>Max time to wait for propagation (propagation_timeout). null = Caddy default (2 min); -1 = skip the check.</summary>
    public int? DnsPropagationTimeoutSeconds { get; set; }
    /// <summary>TTL of the challenge TXT record. null = provider default.</summary>
    public int? DnsTtlSeconds { get; set; }
    /// <summary>DNS resolvers (host:port) used for propagation checks, e.g. 1.1.1.1:53 — useful behind split-horizon DNS.</summary>
    public List<string> DnsResolvers { get; set; } = new();

    // ---- Round 3: storage (clustering). Servers configured with the same storage coordinate certificates as a Caddy cluster.
    public StorageBackend StorageBackend { get; set; } = StorageBackend.Local;
    /// <summary>FileSystem backend folder shared by every server (UNC paths are reached as the computer account DOMAIN\HOST$).</summary>
    public string? StoragePath { get; set; }
    /// <summary>Redis backend addresses "host:port" (pberkel/caddy-storage-redis `address` array).</summary>
    public List<string> RedisAddresses { get; set; } = new();
    public int RedisDb { get; set; }
    public string? RedisUsername { get; set; }
    /// <summary>Wire: hasRedisPassword / redisPassword.</summary>
    public string? RedisPasswordProtected { get; set; }
    public bool RedisTls { get; set; }
    public bool RedisTlsInsecure { get; set; }
    public string RedisKeyPrefix { get; set; } = "caddy";
    /// <summary>Optional encryption of stored values in Redis (`encryption_key`). Wire: hasRedisEncryptionKey / redisEncryptionKey.</summary>
    public string? RedisEncryptionKeyProtected { get; set; }
    /// <summary>Custom backend: full storage JSON object incl. "module" (e.g. {"module":"consul",...}). Protected. Wire: hasStorageJson / storageJson.</summary>
    public string? StorageJsonProtected { get; set; }

    // ---- Round 3: traffic statistics
    /// <summary>Write a compact access log of every HTTP request (AppPaths.StatsLogFile) that the manager aggregates into traffic statistics.</summary>
    public bool TrafficStatsEnabled { get; set; } = true;

    // ---- Advanced options (CaddyOptions.cs)
    public TlsOptions Tls { get; set; } = new();
    public CertificateOptions Certificates { get; set; } = new();
    public InternalCaOptions InternalCa { get; set; } = new();
    public ServerOptions Server { get; set; } = new();
    public LogOptions Logs { get; set; } = new();
    public TracingOptions Tracing { get; set; } = new();
    /// <summary>
    /// "name=value,name2=value2" headers for the OpenTelemetry collector (often an API key). Protected. Wire:
    /// hasTracingHeaders / tracingHeaders.
    /// </summary>
    public string? TracingHeadersProtected { get; set; }

    /// <summary>
    /// Properties that belong to one server and are never replicated from a cluster primary (listeners and local paths).
    /// A managed node may still change these locally.
    /// </summary>
    public static readonly string[] NodeLocalProperties =
    [
        nameof(HttpPort), nameof(HttpsPort), nameof(PublicHttpsPort), nameof(BindAddresses), nameof(AdminListen),
        nameof(CertificateStorePath), nameof(CustomAcmeRootPath),
    ];
}

/// <summary>Caddy binary / plugin management. Owned by the Platform module.</summary>
public sealed class BinarySettings : ISettingsDocument
{
    /// <summary>Go package paths of desired non-standard plugins, e.g. github.com/mholt/caddy-l4.</summary>
    public List<string> Plugins { get; set; } = new();
    public bool AutoCheckUpdates { get; set; } = true;
    public int CheckIntervalHours { get; set; } = 12;
    public DateTime? LastCheckedAt { get; set; }
    /// <summary>Optional HTTP proxy for outbound downloads (e.g. http://proxy:8080).</summary>
    public string? OutboundProxy { get; set; }
    /// <summary>Also give Caddy the proxy (HTTPS_PROXY/HTTP_PROXY in the Caddy service environment) so ACME works behind a corporate proxy.</summary>
    public bool ProxyCaddyTraffic { get; set; }
    /// <summary>NO_PROXY for Caddy when ProxyCaddyTraffic is on (upstreams must bypass the proxy).</summary>
    public string NoProxy { get; set; } = "localhost,127.0.0.1,::1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,.local";
    /// <summary>Check GitHub for new versions of Caddy Proxy Manager itself (on the Caddy update cadence).</summary>
    public bool CheckManagerUpdates { get; set; } = true;
    /// <summary>
    /// Where to look for new versions of the manager itself (GitHub "owner/repo", e.g. an internal fork);
    /// empty = the official repository (CaddyBinaryManager.DefaultManagerReleaseRepo).
    /// </summary>
    public string? ManagerReleaseRepo { get; set; }
}

public enum SmtpSecurity { None, StartTls, SslOnConnect, Auto }
public enum SmtpAuthMode { None, Password, OAuth2ClientCredentials }
public enum WebhookFormat { Generic, Slack, TeamsWorkflow }

/// <summary>Owned by the Ops module.</summary>
public sealed class NotificationSettings : ISettingsDocument
{
    public bool SmtpEnabled { get; set; }
    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; } = 587;
    public SmtpSecurity SmtpSecurity { get; set; } = SmtpSecurity.StartTls;
    public SmtpAuthMode SmtpAuth { get; set; } = SmtpAuthMode.Password;
    public string? SmtpUsername { get; set; }
    public string? SmtpPasswordProtected { get; set; }
    /// <summary>Microsoft 365 / Entra ID OAuth2 client-credentials for SMTP AUTH XOAUTH2 (Basic auth retirement).</summary>
    public string? OAuthTenantId { get; set; }
    public string? OAuthClientId { get; set; }
    public string? OAuthClientSecretProtected { get; set; }
    public string SmtpFrom { get; set; } = "";
    public List<string> Recipients { get; set; } = new();
    public bool AllowInvalidCertificate { get; set; }

    public bool WebhookEnabled { get; set; }
    /// <summary>Generic JSON webhook (Teams/Slack-compatible "text" payload).</summary>
    public string? WebhookUrl { get; set; }
    public WebhookFormat WebhookFormat { get; set; } = WebhookFormat.Generic;

    public bool WriteWindowsEventLog { get; set; } = true;

    // Alert rules
    public bool AlertCaddyDown { get; set; } = true;
    /// <summary>Minutes between notifications while Caddy stays down. The Repeat* values apply only while a problem lasts.</summary>
    public int RepeatCaddyDownMinutes { get; set; } = 60;
    public bool AlertConfigFailure { get; set; } = true;
    public bool AlertUpstreamUnhealthy { get; set; } = true;
    public int RepeatUpstreamUnhealthyMinutes { get; set; } = 1440;
    public bool AlertCertificateExpiry { get; set; } = true;
    public int CertificateExpiryDays { get; set; } = 14;
    public int RepeatCertificateExpiryMinutes { get; set; } = 1440;
    public bool AlertUpdateAvailable { get; set; } = true;
    public bool AlertReadinessFailure { get; set; } = true;
    /// <summary>A cluster node stopped answering the primary (alertRule "serverOffline").</summary>
    public bool AlertServerOffline { get; set; } = true;
    public bool AutoRestartCaddy { get; set; } = true;
    public bool SendRecoveryNotices { get; set; } = true;

    /// <summary>
    /// Read-only migration: up to v1.7.0 one cooldown (default 30) covered every rule. A value the administrator chose
    /// is kept for the rules that repeat; the old default gives way to the new ones. Certificates were checked every
    /// 6 hours whatever the cooldown, so a shorter one must not make their alerts more frequent. Never written (no getter).
    /// </summary>
    public int CooldownMinutes
    {
        set
        {
            if (value == 30) return;
            RepeatCaddyDownMinutes = RepeatUpstreamUnhealthyMinutes = value;
            RepeatCertificateExpiryMinutes = Math.Max(value, 360);
        }
    }
}

/// <summary>Management UI listener. Owned by the Ops module; applied by the host at startup.</summary>
public sealed class UiSettings : ISettingsDocument
{
    public int Port { get; set; } = 81;
    /// <summary>"0.0.0.0" = all interfaces, "127.0.0.1" = local only.</summary>
    public string BindAddress { get; set; } = "0.0.0.0";
    public bool HttpsEnabled { get; set; }
    /// <summary>When HTTPS is enabled, redirect plain-HTTP UI requests to HTTPS (sessions never travel in clear text).</summary>
    public bool RedirectHttpToHttps { get; set; }
    public int HttpsPort { get; set; } = 8443;
    /// <summary>Optional PFX for the UI; if empty and HTTPS enabled, a self-signed cert is generated.</summary>
    public string? HttpsPfxPath { get; set; }
    public string? HttpsPfxPasswordProtected { get; set; }
    public int SessionHours { get; set; } = 12;
    public string? DisplayName { get; set; }
}
