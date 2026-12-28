using System.Text.Json.Serialization;
using LiteDB;

namespace CaddyManager.Core.Models;

/// <summary>Details of the host's load balancing (default upstreams and locations). null / empty values = Caddy's defaults.</summary>
public sealed class ProxyBalancing
{
    /// <summary>LoadBalancingPolicy.RandomChoose: how many random upstreams are compared (least busy wins). null = 2.</summary>
    public int? RandomChoose { get; set; }
    /// <summary>LoadBalancingPolicy.Header / Query: name of the request header or query parameter whose value picks the upstream.</summary>
    public string? HashKey { get; set; }
    /// <summary>LoadBalancingPolicy.Cookie: name of the sticky cookie; null = Caddy's "lb".</summary>
    public string? CookieName { get; set; }
    /// <summary>LoadBalancingPolicy.Cookie: lifetime; null = until the browser closes.</summary>
    public int? CookieMaxAgeSeconds { get; set; }
    /// <summary>LoadBalancingPolicy.Cookie: key of the cookie's value; protected with ISecretProtector. Never on the wire.</summary>
    [JsonIgnore] public string? CookieSecretProtected { get; set; }
    /// <summary>Input only: null = keep the stored one, "" = remove it (see UpstreamOptions.ForwardProxyPassword).</summary>
    [BsonIgnore] public string? CookieSecret { get; set; }
    [BsonIgnore] public bool HasCookieSecret => !string.IsNullOrEmpty(CookieSecretProtected);
    /// <summary>Policy for requests without the header, query parameter or cookie; null = random.</summary>
    public LoadBalancingPolicy? Fallback { get; set; }
    /// <summary>Most retries per request; null = only limited by TryDurationSeconds.</summary>
    public int? Retries { get; set; }
    /// <summary>How long another upstream is tried; 0 = no time limit is written (no retries unless Retries is set); null = 5 s with several upstreams.</summary>
    public int? TryDurationSeconds { get; set; }
    /// <summary>Wait between attempts; null = Caddy's 250 ms.</summary>
    public int? TryIntervalMs { get; set; }
    /// <summary>
    /// Idempotent methods (HEAD, OPTIONS, PUT, DELETE) that are retried like GET after a connection broke. Requests that never
    /// reached an upstream are always retried.
    /// </summary>
    public List<string> RetryMethods { get; set; } = new();
    /// <summary>Upstream status codes (500-599, 429) that make Caddy try another upstream, for GET and RetryMethods. Caddy v2.11.3+.</summary>
    public List<int> RetryStatuses { get; set; } = new();
}

/// <summary>
/// Passive health checks of the host's default upstreams: failed requests take an upstream out of rotation. Off by default,
/// because a request that makes healthy backends drop the connection counts as a failure of each backend it is retried on.
/// </summary>
public sealed class PassiveHealthCheck
{
    public bool Enabled { get; set; }
    /// <summary>How long a failure is remembered (fail_duration).</summary>
    public int FailDurationSeconds { get; set; } = 30;
    /// <summary>Failures within FailDurationSeconds that mark the upstream down.</summary>
    public int MaxFails { get; set; } = 3;
    /// <summary>Response codes that count as a failure (100-599, or a class 1-5).</summary>
    public List<int> UnhealthyStatus { get; set; } = new();
    /// <summary>A response slower than this counts as a failure.</summary>
    public int? UnhealthyLatencyMs { get; set; }
    /// <summary>An upstream with this many open requests gets no more (unhealthy_request_count).</summary>
    public int? MaxRequests { get; set; }
}

public enum UpstreamHttpVersion
{
    /// <summary>HTTP/1.1, and HTTP/2 with https upstreams that offer it (Caddy's default). Caddy cannot force HTTP/2 over TLS.</summary>
    Auto,
    Http1,
    /// <summary>HTTP/2 without TLS.</summary>
    H2c,
    /// <summary>HTTP/3 only; https upstreams.</summary>
    Http3,
}

public enum UpstreamProxyProtocol { None, V1, V2 }
public enum UpstreamRenegotiation { Never, Once, Freely }

public enum ForwardProxyMode
{
    /// <summary>The proxy of Caddy's service environment, if any (BinarySettings.ProxyCaddyTraffic).</summary>
    Environment,
    /// <summary>Always connect directly.</summary>
    None,
    /// <summary>ForwardProxyUrl.</summary>
    Url,
}

public enum DynamicUpstreamKind { A, Srv }
public enum DynamicUpstreamIpVersion { Any, V4, V6 }

/// <summary>Upstreams looked up in DNS while requests are served (reverse_proxy dynamic_upstreams).</summary>
public sealed class DynamicUpstreams
{
    public DynamicUpstreamKind Kind { get; set; } = DynamicUpstreamKind.A;
    public UpstreamScheme Scheme { get; set; } = UpstreamScheme.Http;
    /// <summary>Name to look up. SRV: the whole record name (_http._tcp.example.com).</summary>
    public string Name { get; set; } = "";
    /// <summary>A only: port of the upstreams (SRV records carry their own).</summary>
    public int Port { get; set; } = 80;
    /// <summary>How long an answer is used; null = Caddy's 1 minute.</summary>
    public int? RefreshSeconds { get; set; }
    /// <summary>SRV only: keep using the last answer this long when a lookup fails.</summary>
    public int? GracePeriodSeconds { get; set; }
    /// <summary>A only: which addresses are used.</summary>
    public DynamicUpstreamIpVersion IpVersion { get; set; } = DynamicUpstreamIpVersion.Any;
}

/// <summary>
/// How Caddy connects to one set of upstreams: the host's default upstreams (SiteHost.UpstreamOptions) or a location's
/// (ProxyLocation.UpstreamOptions; locations do not inherit the host's). null / empty values = Caddy's defaults.
/// </summary>
public sealed class UpstreamOptions
{
    /// <summary>When set, the upstreams come from DNS; the listed ones are only used while the lookup fails.</summary>
    public DynamicUpstreams? Dynamic { get; set; }
    /// <summary>
    /// Further DNS names whose upstreams are used together with those of Dynamic (upstreams.multi). Their Scheme is the one
    /// of Dynamic. Caddy then never falls back to the listed upstreams.
    /// </summary>
    public List<DynamicUpstreams> AdditionalDynamic { get; set; } = new();

    // ---- connection
    public UpstreamHttpVersion HttpVersion { get; set; } = UpstreamHttpVersion.Auto;
    /// <summary>null = Caddy's 3 s.</summary>
    public int? DialTimeoutSeconds { get; set; }
    public int? ResponseHeaderTimeoutSeconds { get; set; }
    public int? ReadTimeoutSeconds { get; set; }
    public int? WriteTimeoutSeconds { get; set; }
    /// <summary>Wait this long for "100 Continue" before the body of a request with "Expect: 100-continue" is sent; null = do not wait.</summary>
    public int? ExpectContinueTimeoutSeconds { get; set; }
    /// <summary>Head start of IPv6 before IPv4 is tried too; -1 = one after the other. null = Caddy's 300 ms.</summary>
    public int? DialFallbackDelayMs { get; set; }
    public bool DisableKeepAlive { get; set; }
    /// <summary>Interval of TCP keep-alive probes on idle connections; -1 = none. null = Caddy's 30 s.</summary>
    public int? KeepAliveProbeSeconds { get; set; }
    /// <summary>Idle connections kept for all of these upstreams together; null = no limit.</summary>
    public int? MaxIdleConns { get; set; }
    /// <summary>null = Caddy's 2 minutes.</summary>
    public int? KeepAliveIdleSeconds { get; set; }
    /// <summary>null = Caddy's 32.</summary>
    public int? MaxIdleConnsPerHost { get; set; }
    public int? MaxConnsPerHost { get; set; }
    /// <summary>null = Caddy's 10 MiB.</summary>
    public int? MaxResponseHeaderKb { get; set; }
    /// <summary>Buffers of each connection; null = Caddy's 4 KiB.</summary>
    public int? ReadBufferKb { get; set; }
    public int? WriteBufferKb { get; set; }
    /// <summary>Do not ask the upstream for compressed responses on Caddy's own account.</summary>
    public bool DisableCompression { get; set; }
    public UpstreamProxyProtocol ProxyProtocol { get; set; } = UpstreamProxyProtocol.None;
    /// <summary>Address of this server the connections come from.</summary>
    public string? LocalAddress { get; set; }
    /// <summary>DNS servers ("10.0.0.10" or "10.0.0.10:53") for the upstreams' names.</summary>
    public List<string> Resolvers { get; set; } = new();

    // ---- TLS (https upstreams)
    /// <summary>PEM of the CA certificates the upstream's certificate must chain to, instead of the system's.</summary>
    public string? TrustedCaPem { get; set; }
    /// <summary>Certificate.Id presented to upstreams that ask for a client certificate.</summary>
    public string? ClientCertificateId { get; set; }
    /// <summary>
    /// Instead of ClientCertificateId: name whose certificate Caddy obtains and renews itself (like
    /// CaddySettings.CertificateNames) and presents to upstreams that ask for one.
    /// </summary>
    public string? ClientCertificateName { get; set; }
    /// <summary>Ports of these upstreams that speak HTTP although the others use TLS.</summary>
    public List<int> PlainHttpPorts { get; set; } = new();
    /// <summary>Key exchange groups offered to the upstream, best first; empty = Go's defaults.</summary>
    public List<string> TlsCurves { get; set; } = new();
    /// <summary>TLS server name (SNI) and the name the certificate is checked against.</summary>
    public string? ServerName { get; set; }
    public int? TlsHandshakeTimeoutSeconds { get; set; }
    /// <summary>TLS 1.2 renegotiation, which IIS uses to ask for a client certificate for a part of a site.</summary>
    public UpstreamRenegotiation Renegotiation { get; set; } = UpstreamRenegotiation.Never;

    // ---- forward proxy
    public ForwardProxyMode ForwardProxy { get; set; } = ForwardProxyMode.Environment;
    /// <summary>http://, https:// or socks5:// URL; may carry a user name, never a password.</summary>
    public string? ForwardProxyUrl { get; set; }
    /// <summary>Protected with ISecretProtector. Never on the wire.</summary>
    [JsonIgnore] public string? ForwardProxyPasswordProtected { get; set; }
    /// <summary>
    /// Input only: null = keep the stored password while ForwardProxyUrl stays the same, "" = remove it. Also carries the
    /// plain text inside the encrypted cluster bundle. Never stored and never returned by the API.
    /// </summary>
    [BsonIgnore] public string? ForwardProxyPassword { get; set; }
    [BsonIgnore] public bool HasForwardProxyPassword => !string.IsNullOrEmpty(ForwardProxyPasswordProtected);

    // ---- streaming
    /// <summary>-1 = send every write to the client at once.</summary>
    public int? FlushIntervalMs { get; set; }
    public int? RequestBuffersKb { get; set; }
    public int? ResponseBuffersKb { get; set; }
    /// <summary>Close WebSockets and other upgraded connections after this long.</summary>
    public int? StreamTimeoutSeconds { get; set; }
    /// <summary>Keep them open this long after a configuration change.</summary>
    public int? StreamCloseDelaySeconds { get; set; }
    /// <summary>Copy buffer of upgraded connections. Caddy v2.11.3+.</summary>
    public int? StreamBufferKb { get; set; }

    /// <summary>Extra Debug entries about each proxied request in the Caddy log (only with CaddySettings.LogLevel "debug").</summary>
    public bool VerboseLogs { get; set; }

    /// <summary>Every DNS source.</summary>
    public IEnumerable<DynamicUpstreams> DnsSources() => Dynamic is null ? [] : (AdditionalDynamic ?? []).Prepend(Dynamic);

    // ---- rewrite of the request sent to the upstream
    public string? RewriteMethod { get; set; }
    /// <summary>Path and query, with Caddy placeholders.</summary>
    public string? RewriteUri { get; set; }
}
