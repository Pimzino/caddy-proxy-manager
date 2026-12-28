namespace CaddyManager.Core.Models;

// Optional Caddy settings behind the "advanced" sections of Settings > Caddy and the host editor. Every unset value (null,
// empty, false) leaves the field out of the generated configuration, so Caddy's own default applies.

/// <summary>TLS handshake options of every HTTPS site (CaddySettings.Tls).</summary>
public sealed class TlsOptions
{
    /// <summary>"tls1.2" | "tls1.3"; null = Caddy default (1.2 to 1.3).</summary>
    public string? MinVersion { get; set; }
    public string? MaxVersion { get; set; }
    /// <summary>Cipher suites of TLS 1.2 (TLS 1.3 suites are fixed). Empty = Caddy default.</summary>
    public List<string> CipherSuites { get; set; } = new();
    /// <summary>Key exchange groups. Empty = Caddy default (x25519mlkem768, x25519, secp256r1).</summary>
    public List<string> Curves { get; set; } = new();
    /// <summary>"h2" and/or "http/1.1". Empty = both.</summary>
    public List<string> Alpn { get; set; } = new();
    /// <summary>Name whose certificate clients without SNI get (they connect by IP address).</summary>
    public string? DefaultSni { get; set; }
    /// <summary>Name whose certificate clients asking for an unknown name get.</summary>
    public string? FallbackSni { get; set; }
    /// <summary>Refuse requests whose Host differs from the TLS server name (421). null = Caddy default (off).</summary>
    public bool? StrictSniHost { get; set; }

    /// <summary>Encrypted ClientHello: the only name visible on the network. null = off.</summary>
    public string? EchPublicName { get; set; }
    /// <summary>Publish the ECH keys in HTTPS DNS records through CaddySettings.DnsProvider.</summary>
    public bool EchPublish { get; set; }
    /// <summary>Names to publish the keys for. Empty = the public names of all enabled HTTPS hosts.</summary>
    public List<string> EchDomains { get; set; } = new();

    /// <summary>
    /// URL Caddy asks (?domain=name, 2xx = allowed) before it obtains a certificate on demand. Required by hosts with
    /// HostTlsOptions.OnDemand, so that strangers cannot make the server request certificates.
    /// </summary>
    public string? OnDemandPermissionUrl { get; set; }
}

/// <summary>TLS options of one host; a set value replaces the one of CaddySettings.Tls / CaddySettings.Certificates.</summary>
public sealed class HostTlsOptions
{
    public string? MinVersion { get; set; }
    public string? MaxVersion { get; set; }
    public List<string> CipherSuites { get; set; } = new();
    public List<string> Curves { get; set; } = new();
    public List<string> Alpn { get; set; } = new();
    public string? KeyType { get; set; }
    /// <summary>Obtain certificates at the first connection to a name instead of up front (ACME and Internal only).</summary>
    public bool OnDemand { get; set; }
}

/// <summary>How certificates are requested and kept (CaddySettings.Certificates).</summary>
public sealed class CertificateOptions
{
    /// <summary>"p256" | "p384" | "rsa2048" | "rsa4096" | "ed25519"; null = Caddy default (p256).</summary>
    public string? KeyType { get; set; }
    /// <summary>ACME profile, e.g. "shortlived" or "tlsserver" (Let's Encrypt).</summary>
    public string? AcmeProfile { get; set; }
    /// <summary>Validity to ask the ACME CA for. Not supported by Let's Encrypt.</summary>
    public int? AcmeLifetimeHours { get; set; }
    public int? AcmeTimeoutSeconds { get; set; }
    /// <summary>Choose the smallest certificate chain the CA offers.</summary>
    public bool PreferSmallestChain { get; set; }
    /// <summary>Prefer a chain whose root has one of these common names.</summary>
    public List<string> PreferredRoots { get; set; } = new();
    /// <summary>Prefer a chain with any issuer of one of these common names.</summary>
    public List<string> PreferredIssuers { get; set; } = new();
    /// <summary>challenges.dns.override_domain: create the TXT record in this domain (delegated with a CNAME).</summary>
    public string? DnsOverrideDomain { get; set; }
    public bool ReusePrivateKeys { get; set; }
    /// <summary>Renew when this share of the lifetime remains. null = Caddy default (33 %).</summary>
    public int? RenewalWindowPercent { get; set; }
    public int? RenewCheckMinutes { get; set; }
    public int? StorageCleanHours { get; set; }
    public bool DisableOcspStapling { get; set; }
    public int? OcspCheckMinutes { get; set; }
    /// <summary>Responder URL in certificates → URL to use instead ("" = do not query it).</summary>
    public Dictionary<string, string> OcspResponders { get; set; } = new();
}

/// <summary>Caddy's internal CA and its ACME server (CaddySettings.InternalCa).</summary>
public sealed class InternalCaOptions
{
    public string? Name { get; set; }
    /// <summary>Common names of newly created root / intermediate certificates.</summary>
    public string? RootCommonName { get; set; }
    public string? IntermediateCommonName { get; set; }
    public int? IntermediateLifetimeDays { get; set; }
    /// <summary>Validity of the certificates of hosts with Internal TLS. null = 12 hours.</summary>
    public int? CertificateLifetimeHours { get; set; }
    public int? MaintenanceMinutes { get; set; }
    public int? RenewalWindowPercent { get; set; }

    /// <summary>Host name under which other servers request certificates from the internal CA over ACME. null = off.</summary>
    public string? AcmeServerHost { get; set; }
    /// <summary>Client addresses that may use the ACME server. Empty = private networks only.</summary>
    public List<string> AcmeServerClients { get; set; } = new();
    public int? AcmeServerLifetimeHours { get; set; }
    /// <summary>Names ("*.corp.example") and IP ranges certificates may be / may not be issued for.</summary>
    public List<string> AcmeServerAllow { get; set; } = new();
    public List<string> AcmeServerDeny { get; set; } = new();
    public bool AcmeServerWildcards { get; set; }
    /// <summary>"http-01" | "dns-01" | "tls-alpn-01"; empty = all.</summary>
    public List<string> AcmeServerChallenges { get; set; } = new();
}

/// <summary>Listener and connection options of both HTTP servers, and Caddy's metrics (CaddySettings.Server).</summary>
public sealed class ServerOptions
{
    /// <summary>Load balancers whose PROXY protocol header is honoured. Empty = off.</summary>
    public List<string> ProxyProtocolSources { get; set; } = new();
    public int? ProxyProtocolTimeoutSeconds { get; set; }
    /// <summary>Headers trusted proxies send the client address in. Empty = X-Forwarded-For.</summary>
    public List<string> ClientIpHeaders { get; set; } = new();
    public int? ReadTimeoutSeconds { get; set; }
    public int? ReadHeaderTimeoutSeconds { get; set; }
    public int? WriteTimeoutSeconds { get; set; }
    public int? IdleTimeoutSeconds { get; set; }
    /// <summary>TCP keep-alive probes; 0 = off.</summary>
    public int? KeepAliveIntervalSeconds { get; set; }
    public int? KeepAliveIdleSeconds { get; set; }
    public int? KeepAliveCount { get; set; }
    public bool FullDuplex { get; set; }

    /// <summary>Collect HTTP metrics (Prometheus). Always readable at /metrics of the loopback admin API.</summary>
    public bool Metrics { get; set; }
    public bool MetricsPerHost { get; set; }
    /// <summary>Extra "address:port" that serves only /metrics. null = none.</summary>
    public string? MetricsListen { get; set; }
    /// <summary>Clients of MetricsListen; required when it is not a loopback address.</summary>
    public List<string> MetricsClients { get; set; } = new();
    /// <summary>Also send the metrics to TracingOptions.Endpoint.</summary>
    public bool MetricsExport { get; set; }
}

/// <summary>Log files, what access logs contain and a copy to a log server (CaddySettings.Logs).</summary>
public sealed class LogOptions
{
    public int? FileSizeMb { get; set; }
    public int? FilesKept { get; set; }
    public int? FileKeepDays { get; set; }
    /// <summary>"gzip" | "zstd" | "none"; null = gzip.</summary>
    public string? Compression { get; set; }
    /// <summary>Times of day ("HH:mm") at which access logs start a new file.</summary>
    public List<string> RollAt { get; set; } = new();
    /// <summary>Local time in the names of rotated files and for RollAt.</summary>
    public bool LocalTime { get; set; }

    /// <summary>Leading bits of client addresses kept in access logs (e.g. 24 / 48). null = whole address.</summary>
    public int? KeepIpv4Bits { get; set; }
    public int? KeepIpv6Bits { get; set; }
    /// <summary>Query parameters whose values access logs show as REDACTED.</summary>
    public List<string> RedactedQueryParameters { get; set; } = new();
    /// <summary>Request and response headers left out of access logs.</summary>
    public List<string> OmittedHeaders { get; set; } = new();

    /// <summary>"tcp/host:port" or "udp/host:port" that receives a copy of the logs as JSON lines. null = off.</summary>
    public string? ForwardTo { get; set; }
    public bool ForwardAccessLogs { get; set; } = true;
    public bool ForwardProcessLog { get; set; } = true;
    /// <summary>Constant fields added to every forwarded line, e.g. site → "hq".</summary>
    public Dictionary<string, string> ForwardFields { get; set; } = new();
}

/// <summary>OpenTelemetry tracing (CaddySettings.Tracing; headers: CaddySettings.TracingHeadersProtected).</summary>
public sealed class TracingOptions
{
    public bool Enabled { get; set; }
    /// <summary>OTLP collector, e.g. http://otel.corp.local:4318.</summary>
    public string? Endpoint { get; set; }
    /// <summary>"http/protobuf" (default) | "grpc".</summary>
    public string? Protocol { get; set; }
    public string? ServiceName { get; set; }
    /// <summary>Share of requests traced when the client did not decide. null = all.</summary>
    public int? SamplePercent { get; set; }
}

/// <summary>Extra field of a host's access log entries (Caddy log_append).</summary>
public sealed class AccessLogField
{
    public string Name { get; set; } = "";
    /// <summary>Text or a placeholder such as {http.request.header.X-Request-Id}.</summary>
    public string Value { get; set; } = "";
}
