namespace CaddyManager.Core.Models;

public abstract class Entity
{
    public string Id { get; set; } = NewId();
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public static string NewId() => Guid.NewGuid().ToString("N")[..12];
}

/// <summary>What a site does.</summary>
public enum HostKind
{
    /// <summary>Reverse proxy to one or more upstreams ("Proxy Host").</summary>
    Proxy,
    /// <summary>HTTP redirect to another URL ("Redirection Host").</summary>
    Redirect,
    /// <summary>Serve files from a directory (Caddy file_server).</summary>
    Static,
    /// <summary>Fixed status/body response ("404 Host" / maintenance page).</summary>
    Response,
}

public enum TlsMode
{
    /// <summary>Plain HTTP only; no certificate.</summary>
    None,
    /// <summary>Automatic public certificate via ACME (Let's Encrypt / ZeroSSL / custom CA from settings).</summary>
    Acme,
    /// <summary>Certificate from Caddy's internal CA (for internal names; distribute root via GPO).</summary>
    Internal,
    /// <summary>User supplied certificate (Certificate entity referenced by CertificateId).</summary>
    Custom,
}

/// <summary>Per-host ACME challenge choice.</summary>
public enum HostAcmeChallenge
{
    /// <summary>CaddySettings.DefaultAcmeChallenge (wildcard domains always use DNS when a provider is configured).</summary>
    Default,
    Http,
    Dns,
}

public enum LoadBalancingPolicy { RoundRobin, Random, LeastConn, IpHash, First, Cookie, UriHash, RandomChoose, WeightedRoundRobin, Header, Query }
public enum UpstreamScheme { Http, Https }
public enum HeaderAction { Set, Add, Delete }

public sealed class Upstream
{
    public UpstreamScheme Scheme { get; set; } = UpstreamScheme.Http;
    public string Host { get; set; } = "";
    public int Port { get; set; } = 80;
    /// <summary>LoadBalancingPolicy.WeightedRoundRobin: share of the requests relative to the others; 0 = none, null = 1.</summary>
    public int? Weight { get; set; }
}

public sealed class HeaderOp
{
    public HeaderAction Action { get; set; } = HeaderAction.Set;
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
}

public sealed class HealthCheck
{
    public bool Enabled { get; set; }
    public string Path { get; set; } = "/";
    public int IntervalSeconds { get; set; } = 30;
    public int TimeoutSeconds { get; set; } = 5;
    /// <summary>Expected status code, 0 = any 2xx.</summary>
    public int ExpectStatus { get; set; }
    /// <summary>null = GET.</summary>
    public string? Method { get; set; }
    /// <summary>Port the check uses instead of the upstream's.</summary>
    public int? Port { get; set; }
    /// <summary>Headers of the check request (Set only); a Host entry replaces the Host the manager sends.</summary>
    public List<HeaderOp> Headers { get; set; } = new();
    public string? Body { get; set; }
    /// <summary>Regular expression (Go RE2) the response body must match.</summary>
    public string? ExpectBody { get; set; }
    /// <summary>Most of the response body Caddy reads; null = all.</summary>
    public int? MaxSizeKb { get; set; }
    public bool FollowRedirects { get; set; }
    /// <summary>Checks in a row that must pass / fail before the state changes; null = 1.</summary>
    public int? Passes { get; set; }
    public int? Fails { get; set; }
}

/// <summary>NPM "custom location": a path prefix proxied to a different upstream set.</summary>
public sealed class ProxyLocation
{
    public string Path { get; set; } = "/";
    /// <summary>
    /// When set, the location matches requests by this URLPattern (https://urlpattern.spec.whatwg.org/, e.g.
    /// "/books/:id" or "https://shop.example.com/api/*") instead of the path prefix; Path and StripPrefix are not used.
    /// Needs Caddy v2.11.6 or later (http.matchers.url_pattern).
    /// </summary>
    public string? UrlPattern { get; set; }
    /// <summary>Match UrlPattern case-insensitively.</summary>
    public bool UrlPatternIgnoreCase { get; set; }
    public List<Upstream> Upstreams { get; set; } = new();
    public bool StripPrefix { get; set; }
    public bool UpstreamTlsInsecure { get; set; }
    /// <summary>Connection details of this location's upstreams (the host's do not apply here); null = Caddy's defaults.</summary>
    public UpstreamOptions? UpstreamOptions { get; set; }
}

/// <summary>Severity of an access log entry (Caddy's log_level variable).</summary>
public enum AccessLogLevel { Debug, Info, Warn, Error }

/// <summary>
/// Access log level for the requests whose path matches (Caddy v2.11.8+ log_level). Debug entries are left out of the
/// host's access log (it records Info and above); traffic statistics still count them.
/// </summary>
public sealed class AccessLogLevelRule
{
    /// <summary>Caddy path matcher: "/healthz" (exact), "/api/*" (prefix), "*.php" (suffix) or "*" (every request); case-insensitive.</summary>
    public string Path { get; set; } = "";
    public AccessLogLevel Level { get; set; } = AccessLogLevel.Debug;
}

public sealed class SiteHost : Entity
{
    public HostKind Kind { get; set; } = HostKind.Proxy;
    public bool Enabled { get; set; } = true;
    /// <summary>Hostnames this site answers to. Wildcards like *.example.com allowed.</summary>
    public List<string> Domains { get; set; } = new();
    public string? Notes { get; set; }

    // ---- TLS / HTTP behaviour (all kinds)
    public TlsMode Tls { get; set; } = TlsMode.Acme;
    /// <summary>Certificate.Id when Tls == Custom.</summary>
    public string? CertificateId { get; set; }
    /// <summary>ACME challenge for this host (Tls == Acme only).</summary>
    public HostAcmeChallenge AcmeChallenge { get; set; } = HostAcmeChallenge.Default;
    /// <summary>TLS options that differ from Settings &gt; Caddy; null = none.</summary>
    public HostTlsOptions? TlsOptions { get; set; }
    /// <summary>Redirect HTTP to HTTPS (only meaningful when Tls != None).</summary>
    public bool ForceHttps { get; set; } = true;
    public bool Hsts { get; set; }
    public bool HstsSubdomains { get; set; }
    public int HstsMaxAgeSeconds { get; set; } = 31536000;
    /// <summary>
    /// Idle timeouts for this host instead of the ones in CaddySettings: abort an upload (read), or a response the
    /// client does not read (write), that makes no progress for this long. null = the value from CaddySettings.
    /// Caddy v2.11.6+ (handler "timeouts").
    /// </summary>
    public int? ReadIdleTimeoutSeconds { get; set; }
    public int? WriteIdleTimeoutSeconds { get; set; }
    /// <summary>
    /// Minimum transfer rates (bytes per second, averaged from the start) and largest single write (KiB) for this host
    /// instead of the ones in CaddySettings. null = the value from CaddySettings; rate 0 = no minimum for this host.
    /// Caddy v2.11.6+ (handler "timeouts").
    /// </summary>
    public int? ReadMinRateBytes { get; set; }
    public int? WriteMinRateBytes { get; set; }
    public int? MaxWriteChunkKb { get; set; }
    /// <summary>Enable gzip + zstd response compression.</summary>
    public bool Compression { get; set; } = true;
    public CompressionOptions? CompressionOptions { get; set; }
    /// <summary>Largest request body in KiB; larger ones get 413. 0 = no limit for this host, null = CaddySettings.MaxRequestBodyKb.</summary>
    public int? MaxRequestBodyKb { get; set; }
    /// <summary>Rewrites, redirects and fixed answers by path, method, header or query; the first matching rule is used.</summary>
    public List<UrlRule> UrlRules { get; set; } = new();
    /// <summary>Pages shown instead of errors, before CaddySettings.ErrorPages.</summary>
    public List<ErrorPage> ErrorPages { get; set; } = new();
    /// <summary>Also use the error pages for error responses of the backend, PHP or a custom route (handler "intercept"), not only for Caddy's own errors.</summary>
    public bool ErrorPagesForResponses { get; set; }
    public string? AccessListId { get; set; }
    /// <summary>Client certificates (mutual TLS) for this host; null = not asked for. Only with HTTPS.</summary>
    public ClientCertificateOptions? ClientCertificates { get; set; }
    /// <summary>Block common exploit patterns (SQLi/path traversal probes) with 403, like NPM.</summary>
    public bool BlockExploits { get; set; }
    /// <summary>Write an access log for this host to logs/access/{firstDomain}.log.</summary>
    public bool AccessLog { get; set; }
    /// <summary>Overrides the access log level of matching requests (only used with AccessLog); the first matching rule wins.</summary>
    public List<AccessLogLevelRule> AccessLogLevels { get; set; } = new();
    /// <summary>Extra fields of access log entries (only used with AccessLog).</summary>
    public List<AccessLogField> AccessLogFields { get; set; } = new();
    public List<HeaderOp> ResponseHeaders { get; set; } = new();

    // ---- Proxy
    public List<Upstream> Upstreams { get; set; } = new();
    public LoadBalancingPolicy LoadBalancing { get; set; } = LoadBalancingPolicy.RoundRobin;
    public ProxyBalancing? Balancing { get; set; }
    public HealthCheck HealthCheck { get; set; } = new();
    public PassiveHealthCheck? PassiveHealthCheck { get; set; }
    /// <summary>Connection details of the default upstreams; null = Caddy's defaults.</summary>
    public UpstreamOptions? UpstreamOptions { get; set; }
    /// <summary>Skip TLS verification to HTTPS upstreams (self-signed backends).</summary>
    public bool UpstreamTlsInsecure { get; set; }
    /// <summary>
    /// Upstream uses Windows Integrated Authentication (NTLM/Negotiate — IIS, SharePoint, SSRS, Exchange).
    /// Uses Caddy's http_ntlm transport (plugin github.com/caddyserver/ntlm-transport) for connection affinity.
    /// </summary>
    public bool UpstreamNtlm { get; set; }
    /// <summary>null/"" = keep the client's Host header (Caddy default); "{upstream}" = upstream host:port; otherwise literal value.</summary>
    public string? UpstreamHostHeader { get; set; }
    public List<HeaderOp> RequestHeaders { get; set; } = new();
    public List<ProxyLocation> Locations { get; set; } = new();

    // ---- Redirect
    public string? RedirectTarget { get; set; }
    public int RedirectCode { get; set; } = 301;
    /// <summary>Append the original request URI (path + query) to the target.</summary>
    public bool PreservePath { get; set; } = true;

    // ---- Static
    public string? RootPath { get; set; }
    public bool Browse { get; set; }
    /// <summary>
    /// Go time layout of the modification times in plain-text directory listings (Accept: text/plain), e.g.
    /// "2006-01-02 15:04:05 MST"; null = Caddy's "January 2, 2006 at 15:04:05". Caddy v2.11.9+ browse plain_time_format.
    /// </summary>
    public string? BrowsePlainTimeFormat { get; set; }
    /// <summary>Rewrite unknown paths to /index.html (single-page apps).</summary>
    public bool SpaFallback { get; set; }
    /// <summary>PHP scripts of a static site; null = never set up (files are served as they are).</summary>
    public PhpOptions? Php { get; set; }
    /// <summary>File server and listing details of a static site; null = Caddy's defaults.</summary>
    public WebsiteFileOptions? Files { get; set; }
    public TemplateOptions? Templates { get; set; }

    // ---- Response
    public int ResponseStatus { get; set; } = 404;
    public string? ResponseBody { get; set; }
    public string ResponseContentType { get; set; } = "text/plain; charset=utf-8";

    // ---- Advanced
    /// <summary>Raw Caddy JSON: an array of route objects inserted before this host's generated handlers.</summary>
    public string? AdvancedRoutesJson { get; set; }

    /// <summary>The upstream options in use: the default upstreams' and every location's.</summary>
    public IEnumerable<UpstreamOptions> AllUpstreamOptions() => Kind != HostKind.Proxy ? [] :
        new[] { UpstreamOptions }.Concat((Locations ?? []).Select(l => l.UpstreamOptions)).OfType<UpstreamOptions>();

    /// <summary>The protected secrets of the host, whichever option they belong to.</summary>
    public IEnumerable<string> ProtectedSecrets() =>
        AllUpstreamOptions().Select(o => o.ForwardProxyPasswordProtected).Append(Kind == HostKind.Proxy ? Balancing?.CookieSecretProtected : null).OfType<string>().Where(v => v.Length > 0);

    /// <summary>Certificates this host needs: the one it serves (custom TLS), the CA of its visitors and client certificates for its upstreams.</summary>
    public IEnumerable<string> UsedCertificateIds() =>
        (Tls == TlsMode.Custom ? new[] { CertificateId } : []).Append(Tls == TlsMode.None ? null : ClientCertificates?.CertificateId).Concat(AllUpstreamOptions().Select(o => o.ClientCertificateId)).OfType<string>();
}

public enum StreamProtocol { Tcp, Udp }

/// <summary>Layer-4 TCP/UDP forwarder. Requires the github.com/mholt/caddy-l4 plugin.</summary>
public sealed class StreamHost : Entity
{
    public bool Enabled { get; set; } = true;
    public StreamProtocol Protocol { get; set; } = StreamProtocol.Tcp;
    public int ListenPort { get; set; }
    public string UpstreamHost { get; set; } = "";
    public int UpstreamPort { get; set; }
    public string? Notes { get; set; }
}

public enum IpRuleAction { Allow, Deny }

public sealed class IpRule
{
    public IpRuleAction Action { get; set; } = IpRuleAction.Allow;
    /// <summary>IP or CIDR, e.g. 10.0.0.0/8, 192.168.1.10, or "all".</summary>
    public string Cidr { get; set; } = "";
}

public sealed class AccessUser
{
    public string Username { get; set; } = "";
    /// <summary>bcrypt or argon2id hash (Caddy http_basic compatible). Never returned by the API.</summary>
    public string PasswordHash { get; set; } = "";
}

public sealed class AccessList : Entity
{
    public string Name { get; set; } = "";
    /// <summary>true: ONE of the IP rules, basic auth, the sign-in service or a client certificate is enough. false: all that are set.</summary>
    public bool SatisfyAny { get; set; }
    public List<AccessUser> Users { get; set; } = new();
    /// <summary>Evaluated in order; first match wins. Implicit final rule: deny if any Allow rule exists, else allow.</summary>
    public List<IpRule> Rules { get; set; } = new();
    /// <summary>Forward the Authorization header to the upstream.</summary>
    public bool PassAuthToUpstream { get; set; }
    /// <summary>Sign-in through another service; null = none.</summary>
    public SignInService? SignIn { get; set; }
    /// <summary>Caddy path matchers (e.g. "/api/public/*") that need no login. IP rules still apply to them.</summary>
    public List<string> BypassPaths { get; set; } = new();
    /// <summary>With SatisfyAny: a checked client certificate (SiteHost.ClientCertificates) is enough.</summary>
    public bool AllowClientCertificate { get; set; }
    /// <summary>Text of the browser's login prompt; null = the list's name.</summary>
    public string? Realm { get; set; }
    /// <summary>Hash of passwords that are set from now on.</summary>
    public PasswordHashing HashAlgorithm { get; set; } = PasswordHashing.Bcrypt;
    /// <summary>Check the password hash on every request instead of remembering checked passwords in memory.</summary>
    public bool DisablePasswordCache { get; set; }
}

public enum CertificateSource
{
    /// <summary>Uploaded through the UI; PEM files written to the certificate store.</summary>
    Uploaded,
    /// <summary>References cert/key files that already exist on disk or a share (renewed externally; auto reloaded on change).</summary>
    FilePath,
    /// <summary>References a .pfx/.p12 on disk or a share (e.g. win-acme output); converted to PEM in the store and re-converted on change.</summary>
    PfxFile,
    /// <summary>
    /// Exported from the Windows certificate store (LocalMachine\My by default) by thumbprint or by subject/SAN match
    /// (newest valid cert wins — follows AD CS autoenrollment / certreq renewals). Re-synced periodically.
    /// </summary>
    WindowsStore,
}

public sealed class Certificate : Entity
{
    public string Name { get; set; } = "";
    public CertificateSource Source { get; set; }
    /// <summary>Absolute path to PEM certificate chain.</summary>
    public string CertPath { get; set; } = "";
    /// <summary>Absolute path to PEM private key.</summary>
    public string KeyPath { get; set; } = "";
    // Parsed metadata (refreshed on import and periodically)
    public List<string> Subjects { get; set; } = new();
    public string Issuer { get; set; } = "";
    public DateTime NotBefore { get; set; }
    public DateTime NotAfter { get; set; }
    public string Thumbprint { get; set; } = "";
    public string? Notes { get; set; }

    // ---- PfxFile source
    /// <summary>Path of the referenced .pfx/.p12 (PfxFile source). CertPath/KeyPath point at the converted PEMs in the store.</summary>
    public string? SourcePath { get; set; }
    /// <summary>PFX password, protected with ISecretProtector.</summary>
    public string? PfxPasswordProtected { get; set; }

    // ---- WindowsStore source
    /// <summary>"LocalMachine" (default) or "CurrentUser".</summary>
    public string StoreLocation { get; set; } = "LocalMachine";
    /// <summary>Store name, default "My" (Personal).</summary>
    public string StoreName { get; set; } = "My";
    /// <summary>Pin to one certificate by thumbprint (no automatic renewal following).</summary>
    public string? StoreThumbprint { get; set; }
    /// <summary>Follow renewals: newest currently-valid cert with a private key whose subject CN or SAN matches this name.</summary>
    public string? StoreSubject { get; set; }

    // ---- Sync status (PfxFile / WindowsStore / FilePath)
    public DateTime? LastSyncedAt { get; set; }
    public string? LastSyncError { get; set; }
}
