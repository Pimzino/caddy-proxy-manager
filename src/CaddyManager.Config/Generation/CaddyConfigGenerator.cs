using System.Text.Json;
using System.Text.Json.Nodes;
using CaddyManager.Config.DnsProviders;
using CaddyManager.Config.Validation;
using CaddyManager.Core;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Generation;

/// <summary>
/// Pure translation of the manager's model (hosts, streams, access lists, certificates, settings) into a
/// Caddy JSON document. Output is deterministic (stable ordering) so identical input hashes identically.
/// </summary>
public static partial class CaddyConfigGenerator
{
    public const string HttpsServerName = "srv0";
    public const string HttpServerName = "srv1";
    /// <summary>Bounds of CaddySettings.MaxRequestHeaderKb (Go allows 4 KiB on top of max_header_bytes; 1 MiB was Caddy's limit before v2.11.6).</summary>
    public const int MinRequestHeaderKb = 4;
    public const int MaxRequestHeaderKb = 1024;
    /// <summary>Upper bound of the idle timeouts (CaddySettings.ReadIdleTimeoutSeconds / WriteIdleTimeoutSeconds).</summary>
    public const int MaxIdleTimeoutSeconds = 3600;
    /// <summary>Upper bound of the minimum transfer rates (1 GB/s; CaddySettings.ReadMinRateBytes / WriteMinRateBytes).</summary>
    public const int MaxMinRateBytes = 1_000_000_000;
    /// <summary>Upper bound of the largest single write (CaddySettings.MaxWriteChunkKb / SiteHost.MaxWriteChunkKb).</summary>
    public const int MaxWriteChunkKb = 16 * 1024;
    /// <summary>Upper bound of CaddySettings.AccessLogRollDays.</summary>
    public const int MaxAccessLogRollDays = 365;
    /// <summary>First Caddy release whose file writer has roll_interval.</summary>
    public const string RollIntervalMinVersion = "v2.11.0";
    /// <summary>First Caddy release with reverse_proxy proxy_status_name.</summary>
    public const string ProxyStatusMinVersion = "v2.11.7";
    /// <summary>First Caddy release with read_idle_timeout, write_idle_timeout, expected_underscore_headers and expected_dot_headers.</summary>
    public const string RequestLimitsMinVersion = "v2.11.6";
    /// <summary>First Caddy release that reads the log_level request variable (access log level per request).</summary>
    public const string LogLevelMinVersion = "v2.11.8";
    /// <summary>First Caddy release with file_server browse plain_time_format.</summary>
    public const string PlainTimeFormatMinVersion = "v2.11.9";
    /// <summary>
    /// First Caddy release whose path matcher keeps the case of placeholder names ({env.NAME}) and compares their values
    /// case-insensitively (caddy PR #8343); older releases lower-case the pattern first, so such paths rarely match.
    /// </summary>
    public const string PathPlaceholderMinVersion = "v2.11.9";
    /// <summary>Longest SiteHost.BrowsePlainTimeFormat.</summary>
    public const int MaxPlainTimeFormatLength = 64;
    /// <summary>Most access log level rules per host.</summary>
    public const int MaxAccessLogLevelRules = 50;
    public const string Layer4Module = "layer4";
    public const string Layer4Plugin = "github.com/mholt/caddy-l4";
    public const string CertificateTagPrefix = "cpm-";
    /// <summary>Module ID of the NTLM-aware reverse proxy transport.</summary>
    public const string NtlmModule = "http.reverse_proxy.transport.http_ntlm";
    public const string NtlmPlugin = "github.com/caddyserver/ntlm-transport";
    /// <summary>Apps the manager generates; CaddySettings.ExtraAppsJson may not override them.</summary>
    public static readonly string[] ReservedApps = ["http", "tls", "pki", "layer4"];
    /// <summary>Connection policy keys the manager controls; CaddySettings.TlsConnectionPolicyJson may not set them.</summary>
    public static readonly string[] ReservedConnectionPolicyKeys = ["match", "certificate_selection"];
    public const string AccessLoggerPrefix = "cpm_access_";
    private const string StreamsSkippedWarningMarker = "were not applied";

    /// <summary>True for the warning about streams skipped because the layer4 module is missing.</summary>
    public static bool IsStreamsSkippedWarning(string warning) =>
        warning.Contains(StreamsSkippedWarningMarker, StringComparison.Ordinal) && warning.Contains(Layer4Module, StringComparison.Ordinal);
    private const string IpVar = "cpm_ip";

    public const string LetsEncryptDirectory = "https://acme-v02.api.letsencrypt.org/directory";
    public const string LetsEncryptStagingDirectory = "https://acme-staging-v02.api.letsencrypt.org/directory";
    public const string ZeroSslDirectory = "https://acme.zerossl.com/v2/DV90";

    // Common exploit-probe patterns (SQL injection, path traversal, script injection), minus rules that
    // break ordinary applications (such as "?next=/path"). path_regexp runs on the unescaped, cleaned path, so a ".."
    // SEGMENT only survives there next to a backslash or as a double-encoded "%2e%2e"; names that merely contain dots
    // ("v1.../x", "file..txt") must not match.
    internal const string ExploitPathPattern =
        @"(?i)((^|[/\\])(\.\.|%2e%2e)([/\\]|%2f|%5c|$)|/\.(git|svn|hg|env)(/|$)|/etc/passwd|/proc/self/environ|/wp-config\.php)";
    internal const string ExploitQueryPattern =
        @"(?i)(union.*select.*\(|union.*all.*select|concat.*\(|[a-z0-9_]=http://|[a-z0-9_]=(\.\.//?)+|(<|%3c).*script.*(>|%3e)|globals(=|\[|%[0-9a-z]{0,2})|_request(=|\[|%[0-9a-z]{0,2})|proc/self/environ|mosconfig_[a-z_]{1,21}(=|%3d)|base64_(en|de)code\(.*\))";
    /// <summary>
    /// A ".." path SEGMENT in the RAW request target (before the query), with dots and separators plain, percent-encoded
    /// or double-encoded, and ";" (Tomcat path parameters, "/..;/"). path_regexp only sees the unescaped, cleaned path
    /// (path.Clean removes "../"), so "..%2f" and "%2e%2e/" reached upstreams that decode them later. The segment must
    /// start after a separator, so dotted names such as "/v1.../x" stay allowed.
    /// https://caddyserver.com/docs/caddyfile/matchers#path-regexp
    /// </summary>
    internal const string ExploitRawTraversalPattern =
        @"(?i)^[^?]*(/|\\|%2f|%5c|%252f|%255c)(\.|%2e|%252e){2}(/|\\|%2f|%5c|%252f|%255c|;|\?|$)";
    internal const string ExploitUserAgentPattern =
        @"(?i)(sqlmap|nikto|masscan|wpscan|acunetix|netsparker|zgrab|dirbuster|havij|nessus|openvas)";

    // ------------------------------------------------------------------ boot config

    /// <summary>Minimal bootable config: admin endpoint, storage and process log only.</summary>
    public static JsonObject BuildBootConfig(CaddySettings settings, AppPaths paths, StorageSecrets? storage = null) => new()
    {
        ["admin"] = Admin(settings),
        ["logging"] = new JsonObject { ["logs"] = ProcessLoggers(settings, paths, []) },
        ["storage"] = Storage(settings, paths, storage ?? StorageSecrets.None, null),
    };

    // ------------------------------------------------------------------ Caddyfile mode

    /// <summary>
    /// Completes a config adapted from a user Caddyfile with the parts the manager depends on, when the Caddyfile
    /// does not set them itself: the admin endpoint (otherwise Caddy falls back to localhost:2019 and the manager
    /// loses contact when AdminListen differs), storage (ACME certificates / internal CA) and the process log.
    /// </summary>
    public static string CompleteAdaptedConfig(string adaptedJson, CaddySettings settings, AppPaths paths, List<string> warnings,
        StorageSecrets? storage = null)
    {
        if (JsonNode.Parse(adaptedJson) is not JsonObject root) return adaptedJson;
        var expected = Admin(settings)["listen"]!.GetValue<string>();
        if (root["admin"] is JsonObject admin)
        {
            var listen = admin["listen"]?.GetValue<string>();
            if (listen is null) admin["listen"] = expected;
            else if (!string.Equals(listen, expected, StringComparison.OrdinalIgnoreCase))
                warnings.Add($"The Caddyfile sets the admin endpoint to '{listen}', but the manager uses '{expected}' (Settings > Caddy). The manager cannot control Caddy until both match.");
        }
        else
        {
            root["admin"] = Admin(settings);
        }
        root["storage"] ??= Storage(settings, paths, storage ?? StorageSecrets.None, warnings);
        if (root["logging"] is null) root["logging"] = new JsonObject { ["logs"] = ProcessLoggers(settings, paths, []) };
        DisableTrustInstall(root);
        return root.ToJsonString();
    }

    /// <summary>
    /// Sets install_trust=false on EVERY certificate authority of the pki app (the implicit "local" CA included) unless
    /// the config sets it. Caddy's PKI app installs each configured CA's root into the OS trust stores at start unless
    /// install_trust is explicitly false (nil means install). A Caddyfile's `pki { ca corp {...} }` block defines
    /// further CAs, and `tls internal` - or any site name that does not qualify for a public certificate - provisions
    /// "local" implicitly (PKI.GetCA). The service runs headless as LocalSystem, so it must never modify trust stores.
    /// https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddypki/pki.go (Start, GetCA)
    /// </summary>
    private static void DisableTrustInstall(JsonObject root)
    {
        if (root["apps"] is not JsonObject apps || (apps["http"] is null && apps["tls"] is null && apps["pki"] is null)) return;
        if (apps["pki"] is not JsonObject pki) apps["pki"] = pki = new JsonObject();
        if (pki["certificate_authorities"] is not JsonObject cas) pki["certificate_authorities"] = cas = new JsonObject();
        if (cas["local"] is not JsonObject) cas["local"] = new JsonObject();
        foreach (var (_, ca) in cas)
            if (ca is JsonObject o && o["install_trust"] is null) o["install_trust"] = false;
    }

    // ------------------------------------------------------------------ full config

    public static ConfigGeneratorResult Generate(ConfigGeneratorInput input)
    {
        var ctx = new Ctx(input);
        var s = input.Settings;

        var sites = SelectSites(ctx);
        if (AcmeServerSite(sites, ctx) is { } acmeServer) sites.Add(acmeServer);
        PlanHostTimeouts(sites, ctx);
        ctx.ManagedClientNames.UnionWith(ClientCertificateNames(sites)
            .Where(n => sites.FirstOrDefault(x => x.Domains.Contains(n))?.Host is not ({ Tls: TlsMode.Custom } or { TlsOptions.OnDemand: true })));

        // ---- servers
        var httpsSites = new List<(Site Site, JsonObject Handler)>();
        var httpSites = new List<(Site Site, JsonObject Handler)>();
        var accessLoggers = new SortedDictionary<string, (string Domain, SiteHost Host)>(StringComparer.Ordinal);
        var loggerNames = new SortedDictionary<string, string>(StringComparer.Ordinal);

        foreach (var site in sites)
        {
            if (site.Host.AccessLog)
            {
                var logger = AccessLoggerPrefix + site.Host.Id;
                accessLoggers[logger] = (site.Domains[0], site.Host);
                foreach (var d in site.Domains) loggerNames[d] = logger;
            }

            var handler = HostHandler(site, ctx);
            if (site.Host.Tls == TlsMode.None)
            {
                httpSites.Add((site, handler));
            }
            else
            {
                httpsSites.Add((site, handler));
                // ForceHttps: our own redirect route on the HTTP server. Caddy's automatic redirects are not relied on:
                // they are only inserted before our catch-all when at least one name gets a MANAGED certificate
                // (autohttps.go: `if len(uniqueDomainsForCerts) != 0`), so hosts with only custom certificates got
                // the default site on http://, and their Location never carries a non-443 https_port.
                // https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/autohttps.go
                // The plain-HTTP copy omits HSTS (RFC 6797 §8.1: ignored over insecure transport).
                httpSites.Add((site, site.Host.ForceHttps ? HttpsRedirectHandler(s) : HostHandler(site, ctx, plainHttp: true)));
            }
        }
        var httpsRoutes = HostRoutes(httpsSites, ctx);
        var httpRoutes = HostRoutes(httpSites, ctx);

        var globalPages = UsablePages(null, "", ctx);
        var servers = new JsonObject();
        var httpsHosts = sites.Where(x => x.Host.Tls != TlsMode.None).ToList();
        if (httpsHosts.Count > 0)
        {
            httpsRoutes.Add(WithTimeouts(DefaultSiteRoute(s, ctx), null, ctx));
            var srv0 = new JsonObject
            {
                ["listen"] = Listen(s, s.HttpsPort),
                ["routes"] = httpsRoutes,
            };
            var connPolicies = ConnectionPolicies(httpsHosts, ctx);
            if (connPolicies is not null) srv0["tls_connection_policies"] = connPolicies;
            if (s.Tls.StrictSniHost is bool strictSni) srv0["strict_sni_host"] = strictSni;
            srv0["automatic_https"] = AutomaticHttps(sites);
            ApplyCommonServerOptions(srv0, s, loggerNames, ctx);
            srv0["protocols"] = s.EnableHttp3 ? new JsonArray("h1", "h2", "h3") : new JsonArray("h1", "h2");
            // QUIC 0-RTT data arrives before the handshake proves the client address, so remote_ip/client_ip matchers
            // answer 425 Too Early (some clients never retry), and early data can be replayed.
            // https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/server.go (allow_0rtt)
            if (s.EnableHttp3) srv0["allow_0rtt"] = false;
            var errorRoutes = HostRoutes(httpsSites.Select(x => (x.Site, ErrorHandler(x.Site, plainHttp: false, ctx))).Where(x => x.Item2 is not null)
                .Select(x => (x.Site, x.Item2!)).ToList());
            if (globalPages.Count > 0) errorRoutes.Add(Handle(ErrorSubroute(null, globalPages)));
            if (errorRoutes.Count > 0) srv0["errors"] = new JsonObject { ["routes"] = errorRoutes };
            MergeServerOptions(srv0, s, ctx);
            servers[HttpsServerName] = srv0;
        }

        httpRoutes.Add(WithTimeouts(DefaultSiteRoute(s, ctx), null, ctx));
        var srv1 = new JsonObject
        {
            ["listen"] = Listen(s, s.HttpPort),
            ["routes"] = httpRoutes,
        };
        ApplyCommonServerOptions(srv1, s, loggerNames, ctx);
        // HTTP/2 needs TLS; on a plain-HTTP listener Caddy skips "h2" and logs a warning on every load.
        // https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/server.go (protocols)
        srv1["protocols"] = new JsonArray("h1");
        var httpErrorRoutes = HostRoutes(httpSites.Where(x => x.Site.Host.Tls == TlsMode.None || !x.Site.Host.ForceHttps)
            .Select(x => (x.Site, ErrorHandler(x.Site, plainHttp: true, ctx))).Where(x => x.Item2 is not null).Select(x => (x.Site, x.Item2!)).ToList());
        if (globalPages.Count > 0) httpErrorRoutes.Add(Handle(ErrorSubroute(null, globalPages)));
        if (httpErrorRoutes.Count > 0) srv1["errors"] = new JsonObject { ["routes"] = httpErrorRoutes };
        MergeServerOptions(srv1, s, ctx);
        servers[HttpServerName] = srv1;

        var httpApp = new JsonObject
        {
            ["http_port"] = s.HttpPort,
            ["https_port"] = s.HttpsPort,
            ["servers"] = servers,
        };

        ApplyMetrics(httpApp, servers, ctx);

        var apps = new JsonObject { ["http"] = httpApp };
        var tls = TlsApp(sites, ctx);
        if (tls is not null) apps["tls"] = tls;
        if (sites.Any(x => x.Host.Tls == TlsMode.Internal) || CertificateNamesWithoutSite(sites, s).Any(n => n.Tls == TlsMode.Internal))
        {
            apps["pki"] = new JsonObject { ["certificate_authorities"] = new JsonObject { ["local"] = InternalCa(s, ctx) } };
        }
        var l4 = Layer4App(ctx);
        if (l4 is not null) apps["layer4"] = l4;
        MergeExtraApps(apps, s, ctx);

        // ---- logging
        // Access log lines go to the per-host files (and the traffic statistics log) only; the process log excludes the
        // whole access namespace so that requests routed to a host whose Host header does not match a logger_names key
        // exactly (e.g. upper case) do not end up in caddy.log.
        var logs = ProcessLoggers(s, input.Paths, accessLoggers.Count > 0 || s.TrafficStatsEnabled ? ["http.log.access"] : []);
        foreach (var name in new[] { "default", AdminApiLogName }) ApplyFileOptions(logs[name]!["writer"]!.AsObject(), ctx, accessLog: false);
        if (s.TrafficStatsEnabled) logs[StatsLogName] = StatsLog(input.Paths);
        foreach (var (name, (domain, _)) in accessLoggers)
        {
            var writer = new JsonObject
            {
                ["output"] = "file",
                ["filename"] = Path.Combine(input.Paths.AccessLogDir, NetUtil.SafeFileName(domain) + ".log"),
                ["roll_size_mb"] = 20,
                ["roll_keep"] = 10,
            };
            // Hours, not "7d": the day unit only exists since v2.11.6, roll_interval since v2.11.0.
            if (s.AccessLogRollDays is int days && days is >= 1 and <= MaxAccessLogRollDays && !InstalledCaddyOlderThan(input.InstalledVersion, RollIntervalMinVersion))
                writer["roll_interval"] = days * 24 + "h";
            ApplyFileOptions(writer, ctx, accessLog: true);
            ctx.AccessLoggers.Add(name);
            logs[name] = new JsonObject
            {
                ["writer"] = writer,
                ["encoder"] = AccessLogEncoder(s, ctx),
                ["level"] = "INFO",
                ["include"] = new JsonArray("http.log.access." + name),
            };
        }
        AddForwardedLogs(logs, accessLoggers.Count > 0, ctx);

        var root = new JsonObject
        {
            ["admin"] = Admin(s),
            ["logging"] = new JsonObject { ["logs"] = logs },
            ["storage"] = Storage(s, input.Paths, input.StorageSecrets, ctx.Warnings),
            ["apps"] = apps,
        };
        return new ConfigGeneratorResult(root, ctx.Warnings);
    }

    // ------------------------------------------------------------------ site selection

    internal sealed record Site(SiteHost Host, List<string> Domains, Certificate? Certificate)
    {
        /// <summary>Routes that run before everything else of the site (ACME server).</summary>
        public JsonArray? FirstRoutes { get; init; }
    }

    private sealed class Ctx(ConfigGeneratorInput input)
    {
        public ConfigGeneratorInput Input { get; } = input;
        public List<string> Warnings { get; } = new();
        public Dictionary<string, AccessList> AccessLists { get; } =
            input.AccessLists.GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First());
        public Dictionary<string, Certificate> Certificates { get; } =
            input.Certificates.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
        /// <summary>With trusted proxies configured, client_ip honours X-Forwarded-For from those proxies.</summary>
        public string IpMatcher => Input.Settings.TrustedProxies.Any(p => !string.IsNullOrWhiteSpace(p)) ? "client_ip" : "remote_ip";
        /// <summary>Names of the per-host access loggers.</summary>
        public List<string> AccessLoggers { get; } = new();
        public void Warn(string message) { if (!Warnings.Contains(message)) Warnings.Add(message); }

        /// <summary>Idle timeouts are set per route instead of per server, for uploads / for responses (PlanHostTimeouts).</summary>
        public bool PerHostReadIdle { get; set; }
        /// <summary>Client certificate names Caddy manages a certificate for (not those of hosts with their own or on-demand ones).</summary>
        public HashSet<string> ManagedClientNames { get; } = new(StringComparer.Ordinal);
        public bool PerHostWriteIdle { get; set; }

        /// <summary>Statuses the current host has error pages for (codes and classes 4, 5).</summary>
        public HashSet<int> PageStatuses { get; } = new();

        private (List<string> Underscore, List<string> Dot)? _kept;
        /// <summary>True when the servers keep the client request header <paramref name="name"/> (CaddySettings.KeptRequestHeaders).</summary>
        public bool KeepsRequestHeader(string name)
        {
            if (InstalledCaddyOlderThan(Input.InstalledVersion, RequestLimitsMinVersion)) return false;
            var (underscore, dot) = _kept ??= SplitKeptRequestHeaders(Input.Settings);
            // A name with both characters is only kept by an exact entry (server.go serveHTTP).
            var both = name.Contains('_') && name.Contains('.');
            return underscore.Concat(dot).Any(e => e.EndsWith('*')
                ? !both && name.StartsWith(e[..^1], StringComparison.OrdinalIgnoreCase)
                : name.Equals(e, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static string Label(SiteHost h) => h.Domains.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d))?.Trim() ?? h.Id;

    private static List<Site> SelectSites(Ctx ctx)
    {
        var candidates = new List<Site>();
        foreach (var h in ctx.Input.Hosts.Where(h => h.Enabled))
        {
            var domains = new List<string>();
            foreach (var raw in h.Domains)
            {
                var d = NetUtil.NormalizeDomain(raw);
                if (d is null) continue;
                if (!NetUtil.IsValidDomain(d))
                {
                    ctx.Warn($"Host '{Label(h)}': invalid domain '{raw}' was ignored.");
                    continue;
                }
                if (!domains.Contains(d)) domains.Add(d);
            }
            if (domains.Count == 0)
            {
                ctx.Warn($"Host '{h.Id}' has no valid domains and was skipped.");
                continue;
            }

            Certificate? cert = null;
            if (h.Tls == TlsMode.Custom)
            {
                if (string.IsNullOrEmpty(h.CertificateId) || !ctx.Certificates.TryGetValue(h.CertificateId, out cert))
                {
                    ctx.Warn($"Host '{domains[0]}' uses a custom certificate that no longer exists; the host was skipped.");
                    continue;
                }
                if (ctx.Input.UnavailableCertificateIds.Contains(cert.Id))
                {
                    ctx.Warn($"Host '{domains[0]}' was skipped: the files of certificate '{cert.Name}' are missing or unreadable ({cert.CertPath}).");
                    continue;
                }
            }
            candidates.Add(new Site(h, domains, cert));
        }

        // Most specific first: hosts with only exact names, then those with wildcards; then by first domain.
        candidates = candidates
            .OrderBy(x => x.Domains.All(d => d.StartsWith("*.", StringComparison.Ordinal)) ? 1 : 0)
            .ThenBy(x => x.Domains[0], StringComparer.Ordinal)
            .ThenBy(x => x.Host.Id, StringComparer.Ordinal)
            .ToList();

        // A domain may only be served by one host (duplicate TLS automation subjects are rejected by Caddy).
        var claimed = new Dictionary<string, string>(StringComparer.Ordinal);
        var result = new List<Site>();
        foreach (var c in candidates)
        {
            var own = new List<string>();
            foreach (var d in c.Domains)
            {
                if (claimed.TryGetValue(d, out var other))
                    ctx.Warn($"Domain '{d}' is configured on more than one enabled host; it is served by '{other}' only.");
                else
                {
                    claimed[d] = c.Domains[0];
                    own.Add(d);
                }
            }
            if (own.Count == 0) continue;
            result.Add(c with { Domains = own });
        }
        return result;
    }

    // ------------------------------------------------------------------ per-host route

    /// <summary>
    /// Host routes in matching order. Caddy evaluates routes top to bottom and a host matcher with a wildcard also
    /// matches names another host serves exactly, so every host's exact names are emitted first (one route per host),
    /// then its wildcard names (one route per host and wildcard depth, more specific wildcards first). A host with
    /// both kinds shares one built handler between its routes.
    /// </summary>
    /// <param name="ctx">Given for request routes: each route then starts with the host's idle timeouts when
    /// per-host timeouts are in use (<see cref="PlanHostTimeouts"/>). Null for error routes.</param>
    private static JsonArray HostRoutes(List<(Site Site, JsonObject Handler)> items, Ctx? ctx = null)
    {
        var routes = new JsonArray();
        foreach (var (site, handler) in items)
        {
            var exact = site.Domains.Where(d => !IsWildcard(d)).ToList();
            if (exact.Count > 0) routes.Add(Timed(RouteFor(exact, handler), site));
        }
        var wildcardGroups = items
            .SelectMany(x => x.Site.Domains.Where(IsWildcard)
                .GroupBy(LabelCount)
                .Select(g => (Depth: g.Key, Domains: g.OrderBy(d => d, StringComparer.Ordinal).ToList(), x.Site, x.Handler)))
            .OrderByDescending(g => g.Depth)
            .ThenBy(g => g.Domains[0], StringComparer.Ordinal)
            .ThenBy(g => g.Site.Host.Id, StringComparer.Ordinal);
        foreach (var g in wildcardGroups) routes.Add(Timed(RouteFor(g.Domains, g.Handler), g.Site));
        return routes;

        JsonObject Timed(JsonObject route, Site site) => ctx is null ? route : WithTimeouts(route, site.Host, ctx);

        static JsonObject RouteFor(List<string> domains, JsonObject handler) => new()
        {
            ["match"] = new JsonArray(new JsonObject { ["host"] = StringArray(domains) }),
            ["handle"] = new JsonArray(handler.DeepClone()),
            ["terminal"] = true,
        };
    }

    internal static bool IsWildcard(string domain) => domain.StartsWith("*.", StringComparison.Ordinal);

    /// <summary>True when a wildcard such as *.example.com covers the name (exactly one extra label, never the apex).</summary>
    internal static bool CoveredByWildcard(string name, string wildcard)
    {
        if (!IsWildcard(wildcard) || name == wildcard) return false;
        var dot = name.IndexOf('.');
        return dot > 0 && !name.StartsWith("*.", StringComparison.Ordinal)
            && string.Equals(name[(dot + 1)..], wildcard[2..], StringComparison.OrdinalIgnoreCase);
    }

    private static int LabelCount(string domain) => domain.Count(c => c == '.') + 1;

    /// <summary>The host's subroute handler (access list, headers, compression, advanced routes, kind handler).</summary>
    private static JsonObject HostHandler(Site site, Ctx ctx, bool plainHttp = false)
    {
        var h = site.Host;
        var routes = new JsonArray();
        var stripAuthorization = false;
        SetPageStatuses(UsablePages(h, site.Domains[0], ctx), ctx);

        // 0. access log: pick the host's logger explicitly. Up to v2.11.7 the server's logger_names lookup is an exact,
        // case-sensitive map lookup on the Host header, so "ECHO.TEST" (routed here case-insensitively) was logged to
        // the default log instead of this host's file (v2.11.8 ignores case, caddy PR #8176; older binaries still need this).
        // https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/logging.go
        if (h.AccessLog)
        {
            routes.Add(new JsonObject
            {
                ["handle"] = new JsonArray(new JsonObject { ["handler"] = "vars", ["access_logger_names"] = new JsonArray(AccessLoggerPrefix + h.Id) }),
            });
            AddAccessLogLevels(routes, site, ctx);
        }
        AddFirstRoutes(routes, site, ctx);

        // 1. access list
        if (!string.IsNullOrEmpty(h.AccessListId))
        {
            if (ctx.AccessLists.TryGetValue(h.AccessListId, out var al))
            {
                if (h.Kind == HostKind.Proxy && h.UpstreamNtlm && al.Users.Any(u => !string.IsNullOrWhiteSpace(u.Username)))
                    ctx.Warn($"Host '{site.Domains[0]}': the access list '{al.Name}' asks for a user name and password (basic auth), but NTLM/Negotiate logins also use the Authorization header, so Windows authentication cannot work on this host. Use an access list with IP rules only.");
                stripAuthorization = AddAccessListRoutes(routes, al, ctx);
            }
            else
            {
                // Fail closed: a host that should be protected must never be served openly.
                ctx.Warn($"Host '{site.Domains[0]}' references an access list that no longer exists; all requests are denied.");
                routes.Add(new JsonObject { ["handle"] = new JsonArray(Refuse(Forbidden(), ctx)) });
            }
        }

        AddBodyLimit(routes, h, ctx);

        // 2. block exploits
        if (h.BlockExploits) routes.Add(BlockExploitsRoute(ctx));

        // 3. HSTS + response headers
        var headers = ResponseHeadersHandler(h, plainHttp);
        if (headers is not null) routes.Add(new JsonObject { ["handle"] = new JsonArray(headers) });

        // 4. compression
        if (h.Compression)
        {
            routes.Add(Handle(EncodeHandler(h, site.Domains[0], ctx)));
        }

        AddIntercept(routes, site, ctx);
        AddUrlRules(routes, h, site.Domains[0], ctx);

        // 5. advanced routes
        foreach (var r in AdvancedRoutes(h, site.Domains[0], ctx)) routes.Add(r);

        // 6. kind handler
        switch (h.Kind)
        {
            case HostKind.Proxy:
                AddProxyRoutes(routes, site, stripAuthorization, ctx);
                break;
            case HostKind.Redirect:
                routes.Add(new JsonObject { ["handle"] = new JsonArray(RedirectHandler(h, site.Domains[0], ctx)) });
                break;
            case HostKind.Static:
                AddStaticRoutes(routes, h, site.Domains[0], ctx);
                break;
            case HostKind.Response:
                routes.Add(new JsonObject { ["handle"] = new JsonArray(ResponseHandler(h)) });
                break;
        }

        return new JsonObject { ["handler"] = "subroute", ["routes"] = routes };
    }

    private static JsonObject Forbidden() => new()
    {
        ["handler"] = "static_response",
        ["status_code"] = 403,
        ["body"] = "403 Forbidden",
        ["headers"] = new JsonObject { ["Content-Type"] = new JsonArray("text/plain; charset=utf-8") },
    };

    /// <summary>Adds IP / basic-auth routes. Returns true when the Authorization header must be stripped before proxying.</summary>
    private static bool AddAccessListRoutes(JsonArray routes, AccessList al, Ctx ctx)
    {
        var rules = al.Rules.Where(r => NetUtil.IsValidCidr(r.Cidr)).ToList();
        foreach (var bad in al.Rules.Where(r => !NetUtil.IsValidCidr(r.Cidr)))
            ctx.Warn($"Access list '{al.Name}': invalid address '{bad.Cidr}' was ignored.");
        var users = al.Users
            .Where(u => !string.IsNullOrWhiteSpace(u.Username) && !string.IsNullOrWhiteSpace(u.PasswordHash))
            .GroupBy(u => u.Username, StringComparer.Ordinal).Select(g => g.First())
            .OrderBy(u => u.Username, StringComparer.Ordinal)
            .ToList();
        var hasIp = rules.Count > 0;
        var hasAuth = users.Count > 0;

        if (hasIp)
        {
            // First-match-wins evaluation that records the decision in a variable. Caddy's "terminal" would end the
            // whole handler chain, so instead the implicit default is set first and the rules follow in REVERSE order:
            // the last assignment that runs belongs to the first matching rule.
            var implicitDecision = rules.Any(r => r.Action == IpRuleAction.Allow) ? "deny" : "allow";
            var decision = new JsonArray { new JsonObject { ["handle"] = new JsonArray(SetIpVar(implicitDecision)) } };
            for (var i = rules.Count - 1; i >= 0; i--)
            {
                var rule = rules[i];
                decision.Add(new JsonObject
                {
                    ["match"] = new JsonArray(new JsonObject
                    {
                        [ctx.IpMatcher] = new JsonObject { ["ranges"] = StringArray(NetUtil.ExpandCidr(rule.Cidr)) },
                    }),
                    ["handle"] = new JsonArray(SetIpVar(rule.Action == IpRuleAction.Allow ? "allow" : "deny")),
                });
            }
            routes.Add(new JsonObject
            {
                ["handle"] = new JsonArray(new JsonObject { ["handler"] = "subroute", ["routes"] = decision }),
            });
        }

        var auth = hasAuth ? AuthenticationHandler(al, users) : null;
        if (hasIp && hasAuth && al.SatisfyAny)
        {
            // Allowed IPs pass without credentials; everyone else must authenticate.
            routes.Add(new JsonObject
            {
                ["match"] = new JsonArray(new JsonObject
                {
                    ["not"] = new JsonArray(new JsonObject { ["vars"] = new JsonObject { [IpVar] = new JsonArray("allow") } }),
                }),
                ["handle"] = new JsonArray(auth),
            });
        }
        else
        {
            if (hasIp)
            {
                routes.Add(new JsonObject
                {
                    ["match"] = new JsonArray(new JsonObject { ["vars"] = new JsonObject { [IpVar] = new JsonArray("deny") } }),
                    ["handle"] = new JsonArray(Refuse(Forbidden(), ctx)),
                });
            }
            if (auth is not null) routes.Add(new JsonObject { ["handle"] = new JsonArray(auth) });
        }
        return hasAuth && !al.PassAuthToUpstream;
    }

    private static JsonObject SetIpVar(string value) => new() { ["handler"] = "vars", [IpVar] = value };

    private static JsonObject AuthenticationHandler(AccessList al, List<AccessUser> users)
    {
        var accounts = new JsonArray();
        foreach (var u in users)
            accounts.Add(new JsonObject { ["username"] = u.Username, ["password"] = u.PasswordHash });
        return new JsonObject
        {
            ["handler"] = "authentication",
            ["providers"] = new JsonObject
            {
                ["http_basic"] = new JsonObject
                {
                    ["accounts"] = accounts,
                    ["hash"] = new JsonObject { ["algorithm"] = "bcrypt" },
                    // bcrypt is deliberately slow; cache successful comparisons.
                    ["hash_cache"] = new JsonObject(),
                    ["realm"] = string.IsNullOrWhiteSpace(al.Name) ? "restricted" : al.Name.Replace("\"", "'"),
                },
            },
        };
    }

    private static JsonObject BlockExploitsRoute(Ctx ctx) => new()
    {
        ["match"] = new JsonArray(
            new JsonObject { ["path_regexp"] = new JsonObject { ["name"] = "cpm_exploit_path", ["pattern"] = ExploitPathPattern } },
            new JsonObject
            {
                ["vars_regexp"] = new JsonObject
                {
                    ["{http.request.uri.query}"] = new JsonObject { ["name"] = "cpm_exploit_query", ["pattern"] = ExploitQueryPattern },
                },
            },
            new JsonObject
            {
                ["vars_regexp"] = new JsonObject
                {
                    ["{http.request.uri}"] = new JsonObject { ["name"] = "cpm_exploit_raw", ["pattern"] = ExploitRawTraversalPattern },
                },
            },
            new JsonObject
            {
                ["header_regexp"] = new JsonObject
                {
                    ["User-Agent"] = new JsonObject { ["name"] = "cpm_exploit_ua", ["pattern"] = ExploitUserAgentPattern },
                },
            }),
        ["handle"] = new JsonArray(Refuse(Forbidden(), ctx)),
    };

    private static HeaderOpSet ResponseHeaderOps(SiteHost h, bool plainHttp)
    {
        var ops = HeaderOps(h.ResponseHeaders);
        if (h.Hsts && h.Tls != TlsMode.None && !plainHttp)
        {
            var value = $"max-age={Math.Max(0, h.HstsMaxAgeSeconds)}" + (h.HstsSubdomains ? "; includeSubDomains" : "");
            ops.Delete.Remove("Strict-Transport-Security");
            ops.Add.Remove("Strict-Transport-Security");
            ops.Set["Strict-Transport-Security"] = [value];
        }
        return ops;
    }

    private static JsonObject? ResponseHeadersHandler(SiteHost h, bool plainHttp)
    {
        var obj = ResponseHeaderOps(h, plainHttp).ToJson();
        if (obj is null) return null;
        // Deferred so the operations also apply to (and override) headers written by upstreams.
        obj["deferred"] = true;
        return new JsonObject { ["handler"] = "headers", ["response"] = obj };
    }

    /// <summary>
    /// The host's response headers for error responses (401 from basic auth, 502/503 from the proxy, 404 from the file
    /// server). Deferred header changes "do not take effect if an error occurs later in the middleware chain", so the
    /// server's error routes apply them again (not deferred); Caddy then writes the error status itself.
    /// https://caddyserver.com/docs/json/apps/http/servers/routes/handle/headers/response/deferred/
    /// </summary>
    private static JsonObject? ErrorHeadersHandler(SiteHost h, bool plainHttp)
    {
        var obj = ResponseHeaderOps(h, plainHttp).ToJson();
        return obj is null ? null : new JsonObject { ["handler"] = "headers", ["response"] = obj };
    }

    /// <summary>
    /// Header operations. Caddy applies a handler's operations in a FIXED order (add, then set, then delete), not in
    /// the order the user listed them, so the list is folded here into the equivalent final state per header:
    /// "delete X, add X: v" becomes "set X: v" and "set X: a, add X: b" becomes "set X: [a, b]", which Caddy sends
    /// as ONE comma-joined field line "X: a,b" (equivalent for list-valued fields, RFC 9110 §5.3). Set-Cookie is the
    /// exception: up to v2.11.4 it was joined as well, which clients cannot parse; since v2.11.7 Caddy sends one
    /// Set-Cookie line per value.
    /// https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/headers/headers.go (ApplyTo)
    /// </summary>
    private sealed class HeaderOpSet
    {
        public SortedDictionary<string, List<string>> Set { get; } = new(StringComparer.OrdinalIgnoreCase);
        public SortedDictionary<string, List<string>> Add { get; } = new(StringComparer.OrdinalIgnoreCase);
        public SortedSet<string> Delete { get; } = new(StringComparer.OrdinalIgnoreCase);

        public JsonObject? ToJson()
        {
            if (Set.Count == 0 && Add.Count == 0 && Delete.Count == 0) return null;
            var o = new JsonObject();
            if (Set.Count > 0) o["set"] = Map(Set);
            if (Add.Count > 0) o["add"] = Map(Add);
            if (Delete.Count > 0) o["delete"] = StringArray(Delete);
            return o;
        }

        private static JsonObject Map(SortedDictionary<string, List<string>> d)
        {
            var o = new JsonObject();
            foreach (var (k, v) in d) o[k] = StringArray(v);
            return o;
        }
    }

    private static HeaderOpSet HeaderOps(IEnumerable<HeaderOp> ops)
    {
        var set = new HeaderOpSet();
        foreach (var op in ops)
        {
            if (!NetUtil.IsValidHeaderName(op.Name)) continue;
            var name = op.Name.Trim();
            var value = op.Value ?? "";
            switch (op.Action)
            {
                case HeaderAction.Set:
                    set.Add.Remove(name);
                    set.Delete.Remove(name);
                    set.Set[name] = [value];
                    break;
                case HeaderAction.Add:
                    if (set.Set.TryGetValue(name, out var setValues)) setValues.Add(value);
                    else if (set.Delete.Remove(name)) set.Set[name] = [value];
                    else
                    {
                        if (!set.Add.TryGetValue(name, out var list)) set.Add[name] = list = new();
                        list.Add(value);
                    }
                    break;
                case HeaderAction.Delete:
                    set.Set.Remove(name);
                    set.Add.Remove(name);
                    set.Delete.Add(name);
                    break;
            }
        }
        return set;
    }

    private static IEnumerable<JsonNode> AdvancedRoutes(SiteHost h, string label, Ctx ctx)
    {
        if (string.IsNullOrWhiteSpace(h.AdvancedRoutesJson)) return [];
        try
        {
            if (JsonNode.Parse(h.AdvancedRoutesJson) is not JsonArray arr)
            {
                ctx.Warn($"Host '{label}': advanced routes must be a JSON array; they were ignored.");
                return [];
            }
            if (ctx.Input.EndpointGuard is { } guard)
            {
                var problems = new List<string>();
                guard.CheckNode(arr, problems);
                if (problems.Count > 0)
                {
                    ctx.Warn($"Host '{label}': the advanced routes were ignored because a reverse_proxy in them targets a protected endpoint: {problems[0]}");
                    return [];
                }
            }
            var list = new List<JsonNode>();
            foreach (var item in arr)
            {
                if (item is JsonObject o) list.Add(o.DeepClone());
                else ctx.Warn($"Host '{label}': an advanced route entry is not a JSON object and was ignored.");
            }
            WarnDroppedHeaderMatchers(arr, label, ctx);
            return list;
        }
        catch (JsonException ex)
        {
            ctx.Warn($"Host '{label}': advanced routes are not valid JSON ({ex.Message}); they were ignored.");
            return [];
        }
    }

    /// <summary>
    /// Caddy drops every client request header whose name contains "_" (since v2.11.4, GHSA-f59h-q822-g45g) or "."
    /// (since v2.11.6, GHSA-49wc-4hcv-v58q) before any handler runs, unless the server lists it in
    /// expected_underscore_headers / expected_dot_headers (CaddySettings.KeptRequestHeaders). So header / header_regexp
    /// matchers on other such names never match. Headers the host SETS for the upstream are applied later and still go out.
    /// https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/server.go (serveHTTP)
    /// </summary>
    private static void WarnDroppedHeaderMatchers(JsonNode node, string label, Ctx ctx)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, value) in o)
                {
                    if (key is "header" or "header_regexp" && value is JsonObject headers)
                        foreach (var (name, _) in headers)
                            if ((name.Contains('_') || name.Contains('.')) && !ctx.KeepsRequestHeader(name))
                                ctx.Warn($"Host '{label}': an advanced route matches the request header '{name}', but Caddy drops client request headers whose names contain an underscore or a dot, so it never matches. Use the hyphenated name if the client can send it, or add the header to 'Request headers to keep' under Settings > Caddy.");
                    if (value is not null) WarnDroppedHeaderMatchers(value, label, ctx);
                }
                break;
            case JsonArray a:
                foreach (var item in a)
                    if (item is not null) WarnDroppedHeaderMatchers(item, label, ctx);
                break;
        }
    }

    /// <summary>
    /// Why <paramref name="entry"/> cannot be an entry of CaddySettings.KeptRequestHeaders, or null when it can.
    /// Caddy refuses the whole configuration for entries with non-ASCII characters, with "*" anywhere but the end, or
    /// whose name (without the "*") contains neither "_" nor "." (server.go provisionHeaderAliasAllowlist, v2.11.7).
    /// </summary>
    public static string? KeptRequestHeaderError(string? entry)
    {
        var e = (entry ?? "").Trim();
        var name = e.EndsWith('*') ? e[..^1] : e;
        if (name.Length == 0) return "Enter a header name, for example SM_USER.";
        // RFC 9110 §5.6.2 token characters; "*" is one of them, but Caddy reads it as the prefix wildcard.
        if (name.Any(c => !(char.IsAsciiLetterOrDigit(c) || "!#$%&'+-.^_`|~".Contains(c))))
            return $"'{e}' is not a header name: use letters, digits and - _ . only, with an optional * at the end.";
        if (!name.Contains('_') && !name.Contains('.'))
            return $"'{e}' has no underscore or dot{(e.EndsWith('*') ? " before the *" : "")}. Only such headers are dropped; others reach the upstream anyway.";
        return null;
    }

    /// <summary>
    /// CaddySettings.KeptRequestHeaders split into Caddy's two lists. A name goes where its characters belong; a name
    /// with both "_" and "." is only honoured as an exact entry, in either list, and goes to the underscore list.
    /// </summary>
    internal static (List<string> Underscore, List<string> Dot) SplitKeptRequestHeaders(CaddySettings s)
    {
        var underscore = new List<string>();
        var dot = new List<string>();
        foreach (var raw in s.KeptRequestHeaders ?? [])
        {
            var entry = (raw ?? "").Trim();
            if (KeptRequestHeaderError(entry) is not null) continue;
            var list = entry.Contains('_') ? underscore : dot;
            if (!list.Contains(entry, StringComparer.OrdinalIgnoreCase)) list.Add(entry);
        }
        return (underscore, dot);
    }

    /// <summary>True when the installed Caddy is known to be older than <paramref name="minimum"/> (pre-releases count as their release).</summary>
    internal static bool InstalledCaddyOlderThan(string? installed, string minimum)
    {
        static Version? Parse(string? text)
        {
            var m = System.Text.RegularExpressions.Regex.Match(text ?? "", @"^\s*v?(\d+)\.(\d+)(?:\.(\d+))?");
            return m.Success ? new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0) : null;
        }
        return Parse(installed) is { } have && Parse(minimum) is { } need && have < need;
    }

    // ------------------------------------------------------------------ kind handlers

    private static void AddProxyRoutes(JsonArray routes, Site site, bool stripAuthorization, Ctx ctx)
    {
        var h = site.Host;
        var label = site.Domains[0];
        // URL pattern locations come first, in the order listed: a pattern is usually the more specific rule, and
        // patterns have no length to order them by. https://caddyserver.com/docs/caddyfile/matchers#url-pattern
        foreach (var loc in h.Locations.Where(l => !string.IsNullOrWhiteSpace(l.UrlPattern)))
        {
            var pattern = loc.UrlPattern!.Trim();
            var ups = ValidUpstreams(loc.Upstreams, $"Host '{label}', location '{pattern}'", ctx);
            var options = UsableOptions(loc.UpstreamOptions, $"Host '{label}', location '{pattern}'", ctx);
            if ((ups.Count == 0 && options?.Dynamic is null) || UrlPatternError(pattern) is not null)
            {
                ctx.Warn($"Host '{label}': location '{pattern}' has no valid upstream or pattern and was skipped.");
                continue;
            }
            var matcher = new JsonObject { ["pattern"] = pattern };
            if (loc.UrlPatternIgnoreCase) matcher["ignore_case"] = true;
            routes.Add(new JsonObject
            {
                ["match"] = new JsonArray(new JsonObject { ["url_pattern"] = matcher }),
                ["handle"] = new JsonArray(ReverseProxy(ups, loc.UpstreamTlsInsecure, h, options, stripAuthorization, includeHealthCheck: false, site, ctx)),
            });
        }

        var locations = h.Locations
            .Where(l => string.IsNullOrWhiteSpace(l.UrlPattern))
            .Select(l => (Location: l, Path: NormalizeLocationPath(l.Path)))
            .OrderByDescending(x => x.Path.Length)
            .ThenBy(x => x.Path, StringComparer.Ordinal)
            .ToList();
        foreach (var (loc, path) in locations)
        {
            WarnPathPlaceholder(path, $"Host '{label}', location '{path}'", ctx);
            var ups = ValidUpstreams(loc.Upstreams, $"Host '{label}', location '{path}'", ctx);
            var options = UsableOptions(loc.UpstreamOptions, $"Host '{label}', location '{path}'", ctx);
            if (ups.Count == 0 && options?.Dynamic is null)
            {
                ctx.Warn($"Host '{label}': location '{path}' has no valid upstream and was skipped.");
                continue;
            }
            var handles = new JsonArray();
            if (loc.StripPrefix && path != "/")
                handles.Add(new JsonObject { ["handler"] = "rewrite", ["strip_path_prefix"] = path });
            handles.Add(ReverseProxy(ups, loc.UpstreamTlsInsecure, h, options, stripAuthorization, includeHealthCheck: false, site, ctx));
            var match = path == "/" ? StringArray(["/*"]) : StringArray([path, path + "/*"]);
            routes.Add(new JsonObject
            {
                ["match"] = new JsonArray(new JsonObject { ["path"] = match }),
                ["handle"] = handles,
            });
        }

        var upstreams = ValidUpstreams(h.Upstreams, $"Host '{label}'", ctx);
        var hostOptions = UsableOptions(h.UpstreamOptions, $"Host '{label}'", ctx);
        if (upstreams.Count == 0 && hostOptions?.Dynamic is null)
        {
            ctx.Warn($"Host '{label}' has no valid upstream; requests receive 502.");
            routes.Add(new JsonObject
            {
                ["handle"] = new JsonArray(new JsonObject
                {
                    ["handler"] = "static_response",
                    ["status_code"] = 502,
                    ["body"] = "502 Bad Gateway - no upstream configured",
                }),
            });
            return;
        }
        routes.Add(new JsonObject
        {
            ["handle"] = new JsonArray(ReverseProxy(upstreams, h.UpstreamTlsInsecure, h, hostOptions, stripAuthorization, includeHealthCheck: true, site, ctx)),
        });
    }

    /// <summary>
    /// SiteHost.AccessLogLevels: one route per rule that sets the request variable log_level, which Caddy v2.11.8+ uses as
    /// the level of the request's access log entry instead of INFO (ERROR for 5xx). The routes come right after the
    /// host's logger selection, before access lists and rewrites, so they see the path as the client sent it. A later
    /// vars handler overwrites an earlier one, so the rules are emitted in reverse: the first matching rule wins. An older
    /// Caddy ignores the variable, so the rules are left out there with a warning.
    /// https://github.com/caddyserver/caddy/pull/8201 ; https://github.com/caddyserver/caddy/blob/v2.11.8/modules/caddyhttp/server.go (logRequest)
    /// </summary>
    private static void AddAccessLogLevels(JsonArray routes, Site site, Ctx ctx)
    {
        var rules = site.Host.AccessLogLevels.Where(r => AccessLogLevelPathError(r.Path) is null).ToList();
        if (rules.Count == 0) return;
        if (InstalledCaddyOlderThan(ctx.Input.InstalledVersion, LogLevelMinVersion))
        {
            ctx.Warn($"Host '{site.Domains[0]}': access log levels by path need Caddy {LogLevelMinVersion} or later (installed: {ctx.Input.InstalledVersion}); requests are logged at their usual level.");
            return;
        }
        foreach (var r in rules) WarnPathPlaceholder(r.Path.Trim(), $"Host '{site.Domains[0]}', log level rule '{r.Path.Trim()}'", ctx);
        for (var i = rules.Count - 1; i >= 0; i--)
            routes.Add(new JsonObject
            {
                ["match"] = new JsonArray(new JsonObject { ["path"] = new JsonArray(rules[i].Path.Trim()) }),
                ["handle"] = new JsonArray(new JsonObject { ["handler"] = "vars", ["log_level"] = rules[i].Level.ToString().ToUpperInvariant() }),
            });
    }

    /// <summary>Warns when a path matcher with a placeholder goes to a Caddy that lower-cases it before replacing (PathPlaceholderMinVersion).</summary>
    private static void WarnPathPlaceholder(string path, string what, Ctx ctx)
    {
        if (path.Contains('{') && InstalledCaddyOlderThan(ctx.Input.InstalledVersion, PathPlaceholderMinVersion))
            ctx.Warn($"{what}: paths with placeholders need Caddy {PathPlaceholderMinVersion} or later to match reliably (installed: {ctx.Input.InstalledVersion}).");
    }

    /// <summary>Why a path of an access log level rule is not a usable Caddy path matcher, or null.</summary>
    public static string? AccessLogLevelPathError(string? path)
    {
        var p = (path ?? "").Trim();
        if (p.Length == 0) return "Enter a path, for example /healthz or /api/*.";
        if (p.Length > 1024) return "The path is too long (at most 1024 characters).";
        if (p.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return "A path may not contain spaces.";
        if (!p.StartsWith('/') && !p.StartsWith('*')) return "Start the path with / (or * to match the end of paths, e.g. *.php).";
        return null;
    }

    /// <summary>
    /// Why <paramref name="pattern"/> cannot be a location's URL pattern, or null. Only the shape is checked (a path
    /// pattern starting with "/" or an absolute pattern with a scheme, no whitespace or control characters); whether
    /// the pattern compiles is decided by Caddy when the configuration is applied.
    /// </summary>
    public static string? UrlPatternError(string? pattern)
    {
        var p = (pattern ?? "").Trim();
        if (p.Length == 0) return "Enter a URL pattern, for example /books/:id.";
        if (p.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return "A URL pattern may not contain spaces.";
        if (!p.StartsWith('/') && !p.Contains("://")) return "Start the pattern with / (any host), or with a scheme and host such as https://shop.example.com/api/*.";
        return null;
    }

    /// <summary>RFC 6265 cookie-name: a token (no control characters, spaces or separators).</summary>
    public static bool IsCookieName(string? name) =>
        !string.IsNullOrEmpty(name) && name.All(c => c is > ' ' and < (char)127 && !"()<>@,;:\\\"/[]?={}".Contains(c));

    /// <summary>
    /// Why <paramref name="name"/> cannot be the Proxy-Status name, or null (empty = no header). RFC 9209 wants a name
    /// for this deployment (a host name or service name); Caddy writes it as a token or a quoted string, so quotes,
    /// backslashes and anything outside printable ASCII are refused.
    /// </summary>
    public static string? ProxyStatusNameError(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) return null;
        if (n.Length > 255) return "The Proxy-Status name may have at most 255 characters.";
        if (n.Any(c => c is < ' ' or > '~' or '"' or '\\')) return "Use letters, digits and punctuation only, without quotes or backslashes, for example the server's host name.";
        return null;
    }

    internal static string NormalizeLocationPath(string? path)
    {
        var p = (path ?? "/").Trim();
        if (p.EndsWith('*')) p = p.TrimEnd('*');
        if (!p.StartsWith('/')) p = "/" + p;
        p = p.TrimEnd('/');
        return p.Length == 0 ? "/" : p;
    }

    private static List<Upstream> ValidUpstreams(IEnumerable<Upstream> upstreams, string label, Ctx ctx)
    {
        var list = new List<Upstream>();
        foreach (var u in upstreams)
        {
            if (!NetUtil.IsValidHost(u.Host) || !NetUtil.IsValidPort(u.Port))
            {
                ctx.Warn($"{label}: invalid upstream '{u.Host}:{u.Port}' was ignored.");
                continue;
            }
            if (ctx.Input.EndpointGuard?.Check(u.Host, u.Port) is { } problem)
            {
                ctx.Warn($"{label}: upstream ignored: {problem}");
                continue;
            }
            list.Add(u);
        }
        return list;
    }

    /// <summary>request_buffers used on every reverse proxy while HTTP/3 is enabled (see ReverseProxy()).</summary>
    internal const int Http3RequestBufferBytes = 4096;

    private static JsonObject ReverseProxy(List<Upstream> upstreams, bool insecure, SiteHost h, UpstreamOptions? options, bool stripAuthorization,
        bool includeHealthCheck, Site site, Ctx ctx)
    {
        var label = site.Domains[0];
        var rp = new JsonObject { ["handler"] = "reverse_proxy" };
        if (ctx.Input.Settings.ProxyStatusName?.Trim() is { Length: > 0 } proxyStatusName && ProxyStatusNameError(proxyStatusName) is null)
        {
            // Sent in the Proxy-Status header of the 501 that refuses an incremental message (reverseproxy.go
            // refuseIncremental, v2.11.7). An older Caddy rejects the unknown field.
            if (InstalledCaddyOlderThan(ctx.Input.InstalledVersion, ProxyStatusMinVersion))
                ctx.Warn($"The Proxy-Status name needs Caddy {ProxyStatusMinVersion} or later (installed: {ctx.Input.InstalledVersion}); it was not applied.");
            else rp["proxy_status_name"] = proxyStatusName;
        }
        var keepClientHost = string.IsNullOrWhiteSpace(h.UpstreamHostHeader);
        var dynamic = options?.Dynamic;
        var https = dynamic is not null ? dynamic.Scheme == UpstreamScheme.Https : upstreams.Any(u => u.Scheme == UpstreamScheme.Https);

        var request = HeaderOps(h.RequestHeaders);
        if (!string.IsNullOrWhiteSpace(h.UpstreamHostHeader))
        {
            var v = h.UpstreamHostHeader.Trim();
            request.Set["Host"] = [v == "{upstream}" ? "{http.reverse_proxy.upstream.hostport}" : v];
        }
        else if (https)
        {
            // Caddy sends the upstream's address as Host to HTTPS upstreams unless told otherwise, so "keep the
            // client's Host" has to be explicit there (appliances such as Nutanix Prism build redirects from Host).
            request.Set["Host"] = ["{http.request.hostport}"];
        }
        if (stripAuthorization) request.Delete.Add("Authorization");
        var reqJson = request.ToJson();
        if (reqJson is not null) rp["headers"] = new JsonObject { ["request"] = reqJson };

        if (ctx.Input.Settings.EnableHttp3)
        {
            // Requests that arrive over HTTP/3 have a body stream of unknown length even when empty, so Caddy forwards
            // a bodiless GET to HTTP/2 upstreams as HEADERS without END_STREAM plus an empty DATA frame; strict
            // upstreams reject that (Nutanix Prism's Envoy answers 503 "upstream connect error"). Buffering a few KB
            // lets Caddy see the empty body and send it with Content-Length: 0 and END_STREAM (reverseproxy.go
            // prepareRequest, v2.11.7); larger bodies still stream after the first bytes.
            // Side effect since v2.11.7: a request with a body that asks for incremental forwarding ("Incremental: ?1",
            // RFC 10036) is answered 501, because Caddy refuses to buffer it (incrementalRequestConflicts).
            // docs/caddy-settings.md (HTTP/3) says so; RequestLimitsE2ETests covers it.
            // https://caddyserver.com/docs/json/apps/http/servers/routes/handle/reverse_proxy/request_buffers/
            rp["request_buffers"] = Http3RequestBufferBytes;
        }

        var sniNames = https && insecure && keepClientHost && string.IsNullOrWhiteSpace(options?.ServerName) ? site.Domains.Where(d => !IsWildcard(d)).ToList() : [];
        var ntlm = h.UpstreamNtlm && NtlmAvailable(label, ctx);
        if (https || ntlm)
        {
            // http_ntlm embeds the standard HTTP transport, so tls options sit at the same level.
            var transport = new JsonObject { ["protocol"] = ntlm ? "http_ntlm" : "http" };
            if (https)
            {
                if (upstreams.Any(u => u.Scheme == UpstreamScheme.Http))
                    ctx.Warn($"Host '{label}': upstreams mix http and https; Caddy uses one transport per proxy, so all are contacted over HTTPS.");
                var tls = new JsonObject();
                if (insecure)
                {
                    tls["insecure_skip_verify"] = true;
                    // SNI defaults to the dial host (none at all for an IP), while Host carries the client's name; IIS
                    // SNI bindings and Apache/nginx name-based vhosts pick the site by SNI and may answer 421 or the
                    // wrong site. With verification off the name only selects the site, so the host's name is sent.
                    // (With verification on the dial name must stay, or an internal certificate would fail to verify.)
                    // A host with ONE exact name sets it here; hosts with several names get one proxy per name (see
                    // PerNameSni below).
                    if (sniNames is [var only] && site.Domains.Count == 1) tls["server_name"] = only;
                }
                transport["tls"] = tls;
            }
            rp["transport"] = transport;
        }
        if (options is not null) ApplyUpstreamOptions(rp, options, https, insecure, label, ctx);

        if (LoadBalancing(upstreams, dynamic is not null, h, includeHealthCheck, label, ctx) is { } lb) rp["load_balancing"] = lb;

        // Passive health checks are off unless the host asks for them (SiteHost.PassiveHealthCheck). Caddy counts EVERY proxy error as a
        // passive failure, including a backend dropping one request's connection, and retries a GET on every upstream within try_duration, so a single request that
        // makes the backends drop the connection marked all of them down and the whole host answered 503 for the
        // fail_duration (repeatable by anyone). Unhealthy upstreams are detected by the optional active check instead
        // (then reported; otherwise "not monitored", CaddyAdminClient.GetUpstreamStatusAsync). With passive checks on,
        // LoadBalancing limits the retries, so that one request cannot use up the failures of every upstream.
        // https://caddyserver.com/docs/caddyfile/directives/reverse_proxy#passive-health-checks ;
        // https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/reverseproxy/reverseproxy.go (countFailure)
        var healthChecks = new JsonObject();
        if (includeHealthCheck && upstreams.Count > 1 && !h.HealthCheck.Enabled && h.PassiveHealthCheck is not { Enabled: true }
            && h.LoadBalancing is LoadBalancingPolicy.First or LoadBalancingPolicy.IpHash or LoadBalancingPolicy.UriHash or LoadBalancingPolicy.Cookie
                or LoadBalancingPolicy.Header or LoadBalancingPolicy.Query)
            ctx.Warn($"Host '{label}': with the {h.LoadBalancing} load-balancing policy and no active health check, Caddy keeps choosing an upstream that is down, so its share of requests fails. Enable the active health check (Details tab) so a dead upstream is skipped.");
        if (includeHealthCheck && h.HealthCheck.Enabled && dynamic is not null)
            ctx.Warn($"Host '{label}': the active health check does not run for upstreams found in DNS; it was not applied.");
        else if (includeHealthCheck && h.HealthCheck.Enabled)
        {
            var hc = h.HealthCheck;
            var uri = string.IsNullOrWhiteSpace(hc.Path) ? "/" : hc.Path.Trim();
            if (!uri.StartsWith('/')) uri = "/" + uri;
            var active = new JsonObject
            {
                ["uri"] = uri,
                ["interval"] = $"{Math.Max(1, hc.IntervalSeconds)}s",
                ["timeout"] = $"{Math.Max(1, hc.TimeoutSeconds)}s",
            };
            // 1-5 = any status of that class (e.g. 3 = 3xx); Caddy's StatusCodeMatches supports classes.
            if (hc.ExpectStatus > 0) active["expect_status"] = hc.ExpectStatus;
            // Active checks send the upstream address as Host and do not apply the proxy's header operations, so a
            // backend that routes by Host (IIS bindings, appliances redirecting IP access) failed its check and the
            // host answered 503. Send the Host that proxied requests carry. Request placeholders are unavailable here.
            // https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/reverseproxy/healthchecks.go
            var healthHost = HealthCheckHost(h, site);
            if (healthHost is not null) active["headers"] = new JsonObject { ["Host"] = new JsonArray(healthHost) };
            ApplyHealthCheckDetails(active, hc, upstreams, label, ctx);
            healthChecks["active"] = active;
        }
        if (includeHealthCheck && h.PassiveHealthCheck is { Enabled: true } passive) healthChecks["passive"] = PassiveChecks(passive);
        if (healthChecks.Count > 0) rp["health_checks"] = healthChecks;

        var ups = new JsonArray();
        foreach (var u in upstreams) ups.Add(new JsonObject { ["dial"] = NetUtil.HostPort(u.Host, u.Port) });
        if (ups.Count > 0) rp["upstreams"] = ups;
        return sniNames.Count > 0 && site.Domains.Count > 1 ? PerNameSni(rp, sniNames) : rp;
    }

    /// <summary>
    /// One reverse_proxy per exact name, each sending that name as TLS SNI, and a last one without server_name for
    /// the host's wildcard names. A single proxy cannot do this: a request-time "{http.request.host}" server_name is
    /// only evaluated when a connection is DIALLED, and the transport pools connections per upstream address, not per
    /// SNI, so a connection opened for a.test was reused for b.test and strict upstreams answered 421 Misdirected
    /// Request. Every handler has its own transport, so its own connection pool.
    /// https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/reverseproxy/httptransport.go (DialTLSContext)
    /// </summary>
    private static JsonObject PerNameSni(JsonObject rp, List<string> names)
    {
        var routes = new JsonArray();
        foreach (var name in names)
        {
            var clone = (JsonObject)rp.DeepClone();
            clone["transport"]!["tls"]!["server_name"] = name;
            routes.Add(new JsonObject
            {
                ["match"] = new JsonArray(new JsonObject { ["host"] = new JsonArray(name) }),
                ["handle"] = new JsonArray(clone),
                ["terminal"] = true,
            });
        }
        routes.Add(new JsonObject { ["handle"] = new JsonArray(rp) });
        return new JsonObject { ["handler"] = "subroute", ["routes"] = routes };
    }

    /// <summary>True when the installed binary has the http_ntlm transport; otherwise warns (the flag is skipped).</summary>
    private static bool NtlmAvailable(string label, Ctx ctx)
    {
        var modules = ctx.Input.InstalledModules;
        if (modules is not null && modules.Contains(NtlmModule, StringComparer.Ordinal)) return true;
        ctx.Warn(modules is null
            ? $"Host '{label}': Windows authentication (NTLM) pass-through needs Caddy's http_ntlm transport, but the modules of the Caddy binary are unknown (is Caddy installed?), so the host is proxied with the standard transport and NTLM/Negotiate logins will fail. Install Caddy with the plugin '{NtlmPlugin}' (Caddy > Plugins)."
            : $"Host '{label}': Windows authentication (NTLM) pass-through needs Caddy's http_ntlm transport, which the installed Caddy binary does not include, so the host is proxied with the standard transport and NTLM/Negotiate logins will fail. Add the plugin '{NtlmPlugin}' under Caddy > Plugins and install it.");
        return false;
    }

    /// <summary>The Host header for active health checks, or null to keep Caddy's default (the upstream address).</summary>
    private static string? HealthCheckHost(SiteHost h, Site site)
    {
        var configured = h.UpstreamHostHeader?.Trim();
        if (!string.IsNullOrEmpty(configured))
            return configured.Contains('{') ? null : configured; // "{upstream}" = the default; other placeholders are request-bound
        return site.Domains.FirstOrDefault(d => !IsWildcard(d));
    }

    public static string PolicyName(LoadBalancingPolicy p) => p switch
    {
        LoadBalancingPolicy.RoundRobin => "round_robin",
        LoadBalancingPolicy.Random => "random",
        LoadBalancingPolicy.LeastConn => "least_conn",
        // ip_hash hashes the immediate peer, so behind a load balancer every client landed on one upstream.
        // client_ip_hash uses the client IP from trusted proxies and equals ip_hash without them.
        // https://caddyserver.com/docs/caddyfile/directives/reverse_proxy#load-balancing
        LoadBalancingPolicy.IpHash => "client_ip_hash",
        LoadBalancingPolicy.First => "first",
        LoadBalancingPolicy.Cookie => "cookie",
        LoadBalancingPolicy.UriHash => "uri_hash",
        LoadBalancingPolicy.RandomChoose => "random_choose",
        LoadBalancingPolicy.WeightedRoundRobin => "weighted_round_robin",
        LoadBalancingPolicy.Header => "header",
        LoadBalancingPolicy.Query => "query",
        _ => "round_robin",
    };

    /// <summary>
    /// 308 to the same host and URI over HTTPS on the PUBLIC HTTPS port: CaddySettings.PublicHttpsPort (the port
    /// clients reach, e.g. 443 forwarded by NAT to an internal 8443), or HttpsPort when it is not set. Port 443 is
    /// omitted. Caddy's own redirect cannot express this ("https_port ... is for internal use only", autohttps.go).
    /// The host comes from the Host header with any port removed but IPv6 brackets kept: {http.request.host} strips the
    /// brackets (net.SplitHostPort), which turned "[::1]:8080" into "https://::1:8443/". {http.request.uri} keeps the
    /// path escaped as the client sent it (URL.RequestURI).
    /// https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/replacer.go ;
    /// https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/autohttps.go
    /// </summary>
    private static JsonObject HttpsRedirectHandler(CaddySettings s)
    {
        static JsonObject To(string location) => new()
        {
            ["handler"] = "static_response",
            ["status_code"] = 308,
            ["headers"] = new JsonObject { ["Location"] = new JsonArray(location) },
            ["close"] = true,
        };
        var port = PublicHttpsPort(s);
        var portPart = port == 443 ? "" : ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new JsonObject
        {
            ["handler"] = "subroute",
            ["routes"] = new JsonArray(
                new JsonObject
                {
                    ["match"] = new JsonArray(new JsonObject
                    {
                        ["vars_regexp"] = new JsonObject
                        {
                            ["{http.request.hostport}"] = new JsonObject { ["name"] = "cpm_redir_host", ["pattern"] = @"^(\[[^\]]+\]|[^:\[\]]+)(:[0-9]*)?$" },
                        },
                    }),
                    ["handle"] = new JsonArray(To("https://{http.regexp.cpm_redir_host.1}" + portPart + "{http.request.uri}")),
                    ["terminal"] = true,
                },
                // Anything else (not a well-formed Host): Caddy's host placeholder.
                new JsonObject { ["handle"] = new JsonArray(To("https://{http.request.host}" + portPart + "{http.request.uri}")) }),
        };
    }

    /// <summary>The HTTPS port clients use: PublicHttpsPort when set (NAT/port forwarding), else HttpsPort.</summary>
    internal static int PublicHttpsPort(CaddySettings s) => s.PublicHttpsPort is int p && NetUtil.IsValidPort(p) ? p : s.HttpsPort;

    /// <summary>
    /// Escapes braces in user text that Caddy would otherwise read as placeholders: up to v2.11.4 static_response
    /// header values went through ReplaceAll, which turns unknown "{...}" into an empty string (since v2.11.6 it is
    /// ReplaceKnown, which keeps them; the escaped form is right for both). Real placeholders ({http.*}, {env.*},
    /// {system.*}, {time.*}, {file.*}) are kept. https://caddyserver.com/docs/conventions#placeholders
    /// </summary>
    internal static string EscapeLiteralBraces(string value) =>
        PlaceholderToken().Replace(value, m => IsCaddyPlaceholder(m.Value) ? m.Value : m.Value.Replace("{", "\\{").Replace("}", "\\}"));

    private static bool IsCaddyPlaceholder(string token) =>
        token.Length > 2 && token[1..^1] is var name && name.Length > 0
        && new[] { "http.", "env.", "system.", "time.", "file." }.Any(p => name.StartsWith(p, StringComparison.Ordinal))
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' || c is '_' || c is '-' || c is ':' || c is '/');

    [System.Text.RegularExpressions.GeneratedRegex(@"\{[^{}]*\}|[{}]", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex PlaceholderToken();

    private static JsonObject RedirectHandler(SiteHost h, string label, Ctx ctx)
    {
        var target = (h.RedirectTarget ?? "").Trim();
        if (!NetUtil.IsHttpUrl(target)) ctx.Warn($"Host '{label}': redirect target '{target}' is not an absolute http(s) URL.");
        target = EscapeLiteralBraces(target);
        var code = h.RedirectCode is 301 or 302 or 303 or 307 or 308 ? h.RedirectCode : 301;
        JsonObject To(string location) => new()
        {
            ["handler"] = "static_response",
            ["status_code"] = code,
            ["headers"] = new JsonObject { ["Location"] = new JsonArray(location) },
        };
        if (!h.PreservePath) return To(target);
        var q = target.IndexOf('?');
        // {http.request.uri} is the request target as sent (escaped path + query, URL.RequestURI).
        if (q < 0) return To(target.TrimEnd('/') + "{http.request.uri}");
        // The target has its own query: the request path goes before it, the request's query (if any) after it with
        // "&". Placeholders cannot express "only if not empty", so requests with and without a query get their own
        // route. The path must stay ESCAPED: {http.request.uri.path} is the decoded path, so "/x%3Fy%23z" became
        // "/p/x?y#z?a=1"; it is taken from {http.request.uri} (escaped) with a regexp instead.
        // https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/replacer.go (http.request.uri, .path)
        var basePath = target[..q].TrimEnd('/');
        var query = target[(q + 1)..];
        var queryPart = query.Length == 0 ? "" : "?" + query;
        JsonObject UriMatch(string name, string pattern) => new()
        {
            ["vars_regexp"] = new JsonObject { ["{http.request.uri}"] = new JsonObject { ["name"] = name, ["pattern"] = pattern } },
        };
        return new JsonObject
        {
            ["handler"] = "subroute",
            ["routes"] = new JsonArray(
                new JsonObject
                {
                    ["match"] = new JsonArray(UriMatch("cpm_redir_q", @"^([^?]*)\?(.+)$")),
                    ["handle"] = new JsonArray(To(basePath + "{http.regexp.cpm_redir_q.1}" + (query.Length == 0 ? "?" : queryPart + "&") + "{http.regexp.cpm_redir_q.2}")),
                    ["terminal"] = true,
                },
                new JsonObject
                {
                    ["match"] = new JsonArray(UriMatch("cpm_redir_p", @"^([^?]*)")),
                    ["handle"] = new JsonArray(To(basePath + "{http.regexp.cpm_redir_p.1}" + queryPart)),
                }),
        };
    }

    /// <summary>
    /// Request paths a static site never serves: dotfiles/dot-folders (.git, .env, .htpasswd) and IIS web.config, also
    /// with trailing dots or spaces, which Windows ignores when it opens a file ("web.config." is web.config). Caddy
    /// itself rejects alternate data streams (":") and 8.3 short names on Windows (fileserver/staticfiles.go ServeHTTP).
    /// </summary>
    internal const string StaticHiddenPathPattern = @"(?i)(/\.|/web\.config[. ]*$)";
    /// <summary>Hidden names inside /.well-known/ (a dotfile or web.config below it).</summary>
    internal const string StaticHiddenWellKnownPattern = @"(?i)^/\.well-known/(.*/)?(\.|web\.config[. ]*$)";

    private static void AddStaticRoutes(JsonArray routes, SiteHost h, string label, Ctx ctx)
    {
        var root = (h.RootPath ?? "").Trim();
        if (root.Length == 0)
        {
            // Fail closed: an empty root makes file_server fall back to {http.vars.root}, i.e. "." - the service's
            // working directory (C:\Windows\System32 for a Windows service).
            // https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/fileserver/staticfiles.go
            ctx.Warn($"Host '{label}': static site has no root folder; requests receive 503.");
            routes.Add(new JsonObject
            {
                ["handle"] = new JsonArray(new JsonObject
                {
                    ["handler"] = "static_response",
                    ["status_code"] = 503,
                    ["body"] = "503 Service Unavailable - no root folder configured",
                    ["headers"] = new JsonObject { ["Content-Type"] = new JsonArray("text/plain; charset=utf-8") },
                }),
            });
            return;
        }
        // Fail closed as well when the root is (inside or above) a folder THIS server must never publish: its data folder,
        // Caddy storage, its certificate store (node-local), the shared storage folder, the program or Windows folders.
        // The API checks roots against the folders of the server where they are entered; this covers hosts replicated to a
        // node with other folders and roots that a later storage or certificate store change turned into such a folder.
        if (Services.CaddyStorage.StaticRootProblem(root, ctx.Input.Settings, ctx.Input.Paths) is { } problem)
        {
            ctx.Warn($"Host '{label}': {problem.Message} Requests receive 403 until the root folder is changed.");
            routes.Add(new JsonObject
            {
                ["handle"] = new JsonArray(new JsonObject
                {
                    ["handler"] = "static_response",
                    ["status_code"] = 403,
                    ["body"] = "403 Forbidden - this folder may not be served\n",
                    ["headers"] = new JsonObject { ["Content-Type"] = new JsonArray("text/plain; charset=utf-8") },
                }),
            });
            return;
        }
        // file_server hides nothing by default (only the Caddyfile adapter hides the Caddyfile), so .git/, .env and
        // web.config were downloadable. Answer 404 for them, except under /.well-known/ (RFC 8615: security.txt,
        // apple-app-site-association, ...) where only dotfiles inside are hidden. `hide` alone is not enough: it is
        // case-sensitive, and it matches every component of the absolute path, so ".*" would also hide .well-known.
        // Matcher sets are OR'ed; the path matcher is case-insensitive.
        // https://caddyserver.com/docs/caddyfile/directives/file_server ("should not be treated as a security boundary")
        routes.Add(new JsonObject
        {
            ["match"] = new JsonArray(
                new JsonObject
                {
                    ["path_regexp"] = new JsonObject { ["name"] = "cpm_hidden", ["pattern"] = StaticHiddenPathPattern },
                    ["not"] = new JsonArray(new JsonObject { ["path"] = new JsonArray(WellKnownPath) }),
                },
                new JsonObject
                {
                    ["path_regexp"] = new JsonObject { ["name"] = "cpm_hidden_wk", ["pattern"] = StaticHiddenWellKnownPattern },
                }),
            ["handle"] = new JsonArray(NotFound(ctx)),
        });
        var files = h.Files is { } options && Usable(WebsiteValidation.FilesError(options), "the file options were", label, ctx) ? options : null;
        if (files is not null) AddHiddenFiles(routes, files, ctx);
        AddTemplates(routes, h, root, label, ctx);
        AddPhp(routes, h, root, label, ctx);
        if (h.SpaFallback && h.Php is not { Enabled: true })
        {
            routes.Add(new JsonObject
            {
                ["match"] = new JsonArray(new JsonObject
                {
                    ["file"] = new JsonObject
                    {
                        ["root"] = root,
                        // Directories only match a try_files entry that ends in "/", so "/sub/" (with an index.html)
                        // fell through to the SPA index. https://caddyserver.com/docs/caddyfile/matchers#file
                        ["try_files"] = new JsonArray("{http.request.uri.path}", "{http.request.uri.path}/", "/index.html"),
                    },
                }),
                ["handle"] = new JsonArray(new JsonObject { ["handler"] = "rewrite", ["uri"] = "{http.matchers.file.relative}" }),
            });
        }
        // /.well-known/ files are served by a file_server without `hide` (the route above already answers 404 for
        // dotfiles inside it); no directory listing there.
        routes.Add(new JsonObject
        {
            ["match"] = new JsonArray(new JsonObject { ["path"] = new JsonArray(WellKnownPath) }),
            ["handle"] = new JsonArray(new JsonObject { ["handler"] = "file_server", ["root"] = root }),
            ["terminal"] = true,
        });
        var fs = new JsonObject { ["handler"] = "file_server", ["root"] = root };
        // Also keep dotfiles out of directory listings, unless the root itself lies below a dot-folder (then `hide`
        // would hide the whole site, as it compares every component of the absolute path).
        if (!root.Replace('\\', '/').Split('/').Any(c => c.StartsWith('.') && c is not "." and not ".."))
            fs["hide"] = new JsonArray(".*");
        if (files is not null) ApplyFileOptions(fs, root, files);
        if (h.Browse)
        {
            var browse = BrowseOptions(h, label, ctx);
            if (files is not null) ApplyBrowseOptions(browse, files, label, ctx);
            fs["browse"] = browse;
        }
        routes.Add(new JsonObject { ["handle"] = new JsonArray(fs) });
    }

    private const string WellKnownPath = "/.well-known/*";

    /// <summary>
    /// file_server browse options. plain_time_format is left out for a Caddy older than v2.11.9, which refuses the
    /// unknown field and with it the whole configuration.
    /// https://github.com/caddyserver/caddy/blob/v2.11.9/modules/caddyhttp/fileserver/browse.go
    /// </summary>
    private static JsonObject BrowseOptions(SiteHost h, string label, Ctx ctx)
    {
        var browse = new JsonObject();
        var layout = h.BrowsePlainTimeFormat;
        if (string.IsNullOrEmpty(layout)) return browse;
        if (InstalledCaddyOlderThan(ctx.Input.InstalledVersion, PlainTimeFormatMinVersion))
            ctx.Warn($"Host '{label}': the time format of plain-text listings needs Caddy {PlainTimeFormatMinVersion} or later (installed: {ctx.Input.InstalledVersion}); listings use Caddy's default format.");
        else
            browse["plain_time_format"] = layout;
        return browse;
    }

    /// <summary>
    /// Why <paramref name="layout"/> is not a usable time format of plain-text listings, or null. Any text is a valid Go
    /// layout, but one without an element of Go's reference time (Mon Jan 2 15:04:05 MST 2006), such as "YYYY-MM-DD",
    /// prints itself instead of the time; a tab or line break would break the tab-separated listing.
    /// </summary>
    public static string? PlainTimeFormatError(string? layout)
    {
        var l = (layout ?? "").Trim();
        if (l.Length == 0) return null;
        if (l.Length > MaxPlainTimeFormatLength) return $"The time format is too long (at most {MaxPlainTimeFormatLength} characters).";
        if (l.Any(char.IsControl)) return "The time format may not contain tabs or line breaks.";
        if (!System.Text.RegularExpressions.Regex.IsMatch(l, "[1-6]|Jan|Mon|MST|PM|pm"))
            return "Write the format with Go's reference time Mon Jan 2 15:04:05 MST 2006, for example 2006-01-02 15:04.";
        return null;
    }

    private static JsonObject ResponseHandler(SiteHost h)
    {
        // 1xx codes are informational: Caddy sends them and then an implicit 200 (103 even continues the chain).
        // https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/staticresp.go
        var status = h.ResponseStatus is >= 200 and <= 599 ? h.ResponseStatus : 200;
        var o = new JsonObject { ["handler"] = "static_response", ["status_code"] = status };
        if (!string.IsNullOrEmpty(h.ResponseBody)) o["body"] = h.ResponseBody;
        var ct = string.IsNullOrWhiteSpace(h.ResponseContentType) ? "text/plain; charset=utf-8" : h.ResponseContentType.Trim();
        o["headers"] = new JsonObject { ["Content-Type"] = new JsonArray(ct) };
        return o;
    }

    private static JsonObject DefaultSiteRoute(CaddySettings s, Ctx ctx)
    {
        SetPageStatuses(UsablePages(null, "", ctx), ctx);
        JsonObject handler;
        switch (s.DefaultSite)
        {
            case DefaultSiteBehavior.CloseConnection:
                handler = new JsonObject { ["handler"] = "static_response", ["abort"] = true };
                break;
            case DefaultSiteBehavior.Redirect when NetUtil.IsHttpUrl(s.DefaultRedirectUrl):
                handler = new JsonObject
                {
                    ["handler"] = "static_response",
                    ["status_code"] = 302,
                    ["headers"] = new JsonObject { ["Location"] = new JsonArray(EscapeLiteralBraces(s.DefaultRedirectUrl!.Trim())) },
                };
                break;
            case DefaultSiteBehavior.CaddyWelcome:
                handler = new JsonObject
                {
                    ["handler"] = "static_response",
                    ["status_code"] = 200,
                    ["body"] = "Caddy works! This server is managed by Caddy Proxy Manager, but no site is configured for this host name.\n",
                    ["headers"] = new JsonObject { ["Content-Type"] = new JsonArray("text/plain; charset=utf-8") },
                };
                break;
            default:
                if (s.DefaultSite == DefaultSiteBehavior.Redirect)
                    ctx.Warn("Default site is set to redirect but the redirect URL is not a valid absolute http(s) URL; unknown hosts receive 404.");
                handler = NotFound(ctx);
                break;
        }
        return new JsonObject { ["handle"] = new JsonArray(handler), ["terminal"] = true };
    }

    // ------------------------------------------------------------------ servers

    private static JsonArray Listen(CaddySettings s, int port)
    {
        var binds = s.BindAddresses.Where(NetUtil.IsValidBindAddress).Select(b => b.Trim()).Distinct().OrderBy(b => b, StringComparer.Ordinal).ToList();
        return binds.Count == 0
            ? new JsonArray(NetUtil.ListenAddress(null, port))
            : StringArray(binds.Select(b => NetUtil.ListenAddress(b, port)));
    }

    private static void ApplyCommonServerOptions(JsonObject srv, CaddySettings s, SortedDictionary<string, string> loggerNames, Ctx ctx)
    {
        ApplyRequestLimits(srv, s, ctx);
        var proxies = s.TrustedProxies.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList();
        var valid = new List<string>();
        foreach (var p in proxies)
        {
            if (!p.Equals("all", StringComparison.OrdinalIgnoreCase) && NetUtil.NormalizeCidr(p) is { } n) { if (!valid.Contains(n)) valid.Add(n); }
            else ctx.Warn($"Trusted proxy '{p}' is not a valid IP/CIDR and was ignored.");
        }
        if (valid.Count > 0)
        {
            srv["trusted_proxies"] = new JsonObject { ["source"] = "static", ["ranges"] = StringArray(valid) };
            // Without strict mode Caddy takes the LEFT-most valid X-Forwarded-For entry, which the client controls:
            // "X-Forwarded-For: 10.1.1.1" sent by an attacker through the proxy passed an allow-10.1.1.1 access list.
            // Strict mode reads right to left and uses the first address that is not a trusted proxy.
            // https://caddyserver.com/docs/caddyfile/options#trusted-proxies-strict
            srv["trusted_proxies_strict"] = 1;
        }
        ApplyServerOptions(srv, ctx);

        // Access logging only happens when servers.*.logs is set ({} suffices). With traffic statistics every request must
        // be logged, so skip_unmapped_hosts is not used then: unmapped hosts go to the base http.log.access logger, which
        // only the statistics sink includes. https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/logging.go
        // (ServerLogConfig; docs/research/round3-accesslog.md §2)
        if (loggerNames.Count > 0 || s.TrafficStatsEnabled)
        {
            var logs = new JsonObject();
            if (loggerNames.Count > 0)
            {
                var names = new JsonObject();
                foreach (var (domain, logger) in loggerNames) names[domain] = new JsonArray(logger);
                logs["logger_names"] = names;
                if (!s.TrafficStatsEnabled) logs["skip_unmapped_hosts"] = true;
            }
            srv["logs"] = logs;
        }
    }

    /// <summary>
    /// Settings > Caddy > Request limits and headers. Unset values are left out so that Caddy's own defaults apply
    /// (app.go v2.11.7: max_header_bytes 16 KiB, read_idle_timeout and write_idle_timeout 1 minute). max_header_bytes
    /// exists in every Caddy 2; the other fields are new in v2.11.6, and an older Caddy rejects a configuration that
    /// contains them ("unknown field"), so they are left out for it with a warning.
    /// https://caddyserver.com/docs/json/apps/http/servers/ ; https://github.com/caddyserver/caddy/releases/tag/v2.11.6
    /// </summary>
    /// <summary>
    /// Per-host idle timeouts (SiteHost.ReadIdleTimeoutSeconds / WriteIdleTimeoutSeconds), minimum transfer rates and
    /// largest single write (SiteHost.ReadMinRateBytes / WriteMinRateBytes / MaxWriteChunkKb).
    /// Up to v2.11.7 Caddy's per-route "timeouts" handler only takes effect when the matching server-wide timeout is
    /// disabled: the server-wide one is applied after it on every read and write and so takes precedence, and two
    /// handlers in one chain behave the same way. v2.11.8 gives the handler (the innermost one) precedence (caddy PR
    /// #8121); the plan below works with both, so v2.11.6 and v2.11.7 keep working. As soon as one enabled host sets
    /// its own value for a direction, that direction is planned per host: the servers get read_idle_timeout / write_idle_timeout "-1s", and EVERY request route (each
    /// host, the HTTPS redirects, the default site) starts with exactly one "timeouts" handler carrying the host's
    /// values, or the global ones (CaddySettings, else Caddy's 1 minute, no minimum rate and 64 KiB). Caddy only
    /// honours a rate or a chunk size together with the timeout of its direction, so that is always written too; up to
    /// v2.11.7 a handler without a chunk size used 64 KiB, not the server's, so the global one is repeated. Requests Caddy
    /// answers before the routes run (ACME HTTP-01 challenges) have no idle timeout then; they have no body to stall.
    /// https://caddyserver.com/docs/caddyfile/directives/timeouts ; https://caddyserver.com/docs/caddyfile/options#timeouts
    /// https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddyhttp/timeouts/timeouts.go
    /// </summary>
    private static void PlanHostTimeouts(List<Site> sites, Ctx ctx)
    {
        static bool Within(int? v, int min, int max) => v is int x && x >= min && x <= max;
        var read = sites.Where(x => Within(x.Host.ReadIdleTimeoutSeconds, 1, MaxIdleTimeoutSeconds) || Within(x.Host.ReadMinRateBytes, 0, MaxMinRateBytes)).ToList();
        var write = sites.Where(x => Within(x.Host.WriteIdleTimeoutSeconds, 1, MaxIdleTimeoutSeconds) || Within(x.Host.WriteMinRateBytes, 0, MaxMinRateBytes)
                                     || Within(x.Host.MaxWriteChunkKb, 1, MaxWriteChunkKb)).ToList();
        if (read.Count + write.Count == 0) return;
        if (InstalledCaddyOlderThan(ctx.Input.InstalledVersion, RequestLimitsMinVersion))
        {
            foreach (var site in read.Concat(write).DistinctBy(x => x.Host.Id))
                ctx.Warn($"Host '{site.Domains[0]}': the host's idle timeouts and transfer limits need Caddy {RequestLimitsMinVersion} or later (installed: {ctx.Input.InstalledVersion}); they were not applied.");
            return;
        }
        ctx.PerHostReadIdle = read.Count > 0;
        ctx.PerHostWriteIdle = write.Count > 0;
    }

    /// <summary>Caddy's default for read_idle_timeout and write_idle_timeout (app.go v2.11.7).</summary>
    private const int DefaultIdleTimeoutSeconds = 60;

    /// <summary>
    /// Puts the "timeouts" handler for <paramref name="host"/> (null = no host: the default site) in front of the
    /// route's handlers when per-host timeouts are in use; see <see cref="PlanHostTimeouts"/>. The handler takes its
    /// durations as time.Duration, that is nanoseconds as a number, not "1s".
    /// </summary>
    private static JsonObject WithTimeouts(JsonObject route, SiteHost? host, Ctx ctx)
    {
        if (!ctx.PerHostReadIdle && !ctx.PerHostWriteIdle) return route;
        var s = ctx.Input.Settings;
        static int? Valid(int? v, int max) => v is int x && x >= 1 && x <= max ? x : null;
        // 0 on the host = no minimum for this host, whatever the global rate is.
        static int? Rate(int? own, int? global) => own == 0 ? null : Valid(own, MaxMinRateBytes) ?? Valid(global, MaxMinRateBytes);
        var handler = new JsonObject { ["handler"] = "timeouts" };
        if (ctx.PerHostReadIdle)
        {
            var seconds = Valid(host?.ReadIdleTimeoutSeconds, MaxIdleTimeoutSeconds) ?? Valid(s.ReadIdleTimeoutSeconds, MaxIdleTimeoutSeconds) ?? DefaultIdleTimeoutSeconds;
            handler["read_timeout"] = seconds * 1_000_000_000L;
            if (Rate(host?.ReadMinRateBytes, s.ReadMinRateBytes) is int rate) handler["read_min_rate"] = rate;
        }
        if (ctx.PerHostWriteIdle)
        {
            var seconds = Valid(host?.WriteIdleTimeoutSeconds, MaxIdleTimeoutSeconds) ?? Valid(s.WriteIdleTimeoutSeconds, MaxIdleTimeoutSeconds) ?? DefaultIdleTimeoutSeconds;
            handler["write_timeout"] = seconds * 1_000_000_000L;
            if (Rate(host?.WriteMinRateBytes, s.WriteMinRateBytes) is int rate) handler["write_min_rate"] = rate;
            if ((Valid(host?.MaxWriteChunkKb, MaxWriteChunkKb) ?? Valid(s.MaxWriteChunkKb, MaxWriteChunkKb)) is int chunk) handler["max_write_chunk"] = chunk * 1024;
        }
        route["handle"]!.AsArray().Insert(0, handler);
        return route;
    }

    private static void ApplyRequestLimits(JsonObject srv, CaddySettings s, Ctx ctx)
    {
        if (s.MaxRequestHeaderKb is int kb && kb is >= MinRequestHeaderKb and <= MaxRequestHeaderKb) srv["max_header_bytes"] = kb * 1024;

        var readIdle = s.ReadIdleTimeoutSeconds is int r && r is >= 1 and <= MaxIdleTimeoutSeconds ? r : (int?)null;
        var writeIdle = s.WriteIdleTimeoutSeconds is int w && w is >= 1 and <= MaxIdleTimeoutSeconds ? w : (int?)null;
        var readRate = s.ReadMinRateBytes is int rr && rr is >= 1 and <= MaxMinRateBytes ? rr : (int?)null;
        var writeRate = s.WriteMinRateBytes is int wr && wr is >= 1 and <= MaxMinRateBytes ? wr : (int?)null;
        var chunkKb = s.MaxWriteChunkKb is int mc && mc is >= 1 and <= MaxWriteChunkKb ? mc : (int?)null;
        var (underscore, dot) = SplitKeptRequestHeaders(s);
        if (InstalledCaddyOlderThan(ctx.Input.InstalledVersion, RequestLimitsMinVersion))
        {
            if (readIdle is not null || writeIdle is not null || readRate is not null || writeRate is not null || chunkKb is not null)
                ctx.Warn($"The idle timeout, minimum rate and write size settings need Caddy {RequestLimitsMinVersion} or later (installed: {ctx.Input.InstalledVersion}); they were not applied.");
            if (underscore.Count + dot.Count > 0)
                ctx.Warn($"'Request headers to keep' needs Caddy {RequestLimitsMinVersion} or later (installed: {ctx.Input.InstalledVersion}); the headers are still dropped.");
            return;
        }
        // With per-host timeouts the server-wide timeout of that direction is off and the routes carry it (PlanHostTimeouts).
        if (ctx.PerHostReadIdle) srv["read_idle_timeout"] = "-1s";
        else
        {
            if (readIdle is int ri) srv["read_idle_timeout"] = ri + "s";
            if (readRate is int rate) srv["read_min_rate"] = rate;
        }
        if (ctx.PerHostWriteIdle) srv["write_idle_timeout"] = "-1s";
        else
        {
            if (writeIdle is int wi) srv["write_idle_timeout"] = wi + "s";
            if (writeRate is int wrate) srv["write_min_rate"] = wrate;
            if (chunkKb is int chunk) srv["max_write_chunk"] = chunk * 1024;
        }
        if (underscore.Count > 0) srv["expected_underscore_headers"] = StringArray(underscore);
        if (dot.Count > 0) srv["expected_dot_headers"] = StringArray(dot);
    }

    /// <summary>
    /// Encoder of the per-host access logs: JSON, wrapped in the filter encoder when cookie names are listed in
    /// CaddySettings.AccessLogHashedCookies. Their values are replaced by the first 4 bytes of their SHA-256 in the
    /// request's Cookie header (filter "cookie") and the response's Set-Cookie header (filter "set_cookie", new in
    /// v2.11.6; an older Caddy rejects it, so it is left out there with a warning).
    /// https://caddyserver.com/docs/json/logging/logs/encoder/filter/ ;
    /// https://github.com/caddyserver/caddy/blob/v2.11.7/modules/logging/filters.go (CookieFilter, SetCookieFilter)
    /// </summary>
    private static JsonObject AccessLogEncoder(CaddySettings s, Ctx ctx)
    {
        var json = new JsonObject { ["format"] = "json" };
        var names = (s.AccessLogHashedCookies ?? []).Select(n => (n ?? "").Trim()).Where(IsCookieName).Distinct(StringComparer.Ordinal).ToList();
        var fields = AccessLogFilters(s.Logs);
        if (names.Count == 0) return fields.Count == 0 ? json : new JsonObject { ["format"] = "filter", ["wrap"] = json, ["fields"] = fields };
        JsonArray Actions()
        {
            var actions = new JsonArray();
            foreach (var n in names) actions.Add(new JsonObject { ["type"] = "hash", ["name"] = n });
            return actions;
        }
        fields["request>headers>Cookie"] = new JsonObject { ["filter"] = "cookie", ["actions"] = Actions() };
        if (InstalledCaddyOlderThan(ctx.Input.InstalledVersion, RequestLimitsMinVersion))
            ctx.Warn($"Hashing cookies in the Set-Cookie header of access logs needs Caddy {RequestLimitsMinVersion} or later (installed: {ctx.Input.InstalledVersion}); only the request's Cookie header is hashed.");
        else fields["resp_headers>Set-Cookie"] = new JsonObject { ["filter"] = "set_cookie", ["actions"] = Actions() };
        return new JsonObject { ["format"] = "filter", ["wrap"] = json, ["fields"] = fields };
    }

    private static void MergeServerOptions(JsonObject srv, CaddySettings s, Ctx ctx)
    {
        if (string.IsNullOrWhiteSpace(s.ServerOptionsJson)) return;
        try
        {
            if (JsonNode.Parse(s.ServerOptionsJson) is not JsonObject extra)
            {
                ctx.Warn("Server options JSON must be a JSON object; it was ignored.");
                return;
            }
            WarnOverridden(ctx, new JsonObject(srv.Where(p => p.Key is not ("listen" or "routes" or "logs")).Select(p => KeyValuePair.Create(p.Key, (JsonNode?)null))
                .Where(p => OptionFields.Contains(p.Key))), extra, "server options JSON");
            foreach (var (k, v) in extra)
            {
                if (k is "listen" or "routes") { ctx.Warn($"Server option '{k}' is managed by Caddy Proxy Manager and was ignored."); continue; }
                if (k == "logs") { MergeServerLogs(srv, v, s, ctx); continue; }
                srv[k] = v?.DeepClone();
            }
        }
        catch (JsonException ex)
        {
            ctx.Warn($"Server options JSON is invalid ({ex.Message}); it was ignored.");
        }
    }

    /// <summary>
    /// Server option "logs" is merged into the generated servers.*.logs instead of replacing it: logger_names (per-host
    /// access logs) is always the generated one, and with traffic statistics skip_unmapped_hosts stays off, because
    /// statistics need every request logged. Other keys (should_log_credentials, skip_hosts, ...) apply. A non-object
    /// value (null to turn access logging off) cannot keep those guarantees and is ignored while the server logs.
    /// https://caddyserver.com/docs/json/apps/http/servers/logs/
    /// </summary>
    private static void MergeServerLogs(JsonObject srv, JsonNode? value, CaddySettings s, Ctx ctx)
    {
        var generated = srv["logs"] as JsonObject;
        if (value is not JsonObject user)
        {
            if (generated is not null)
                ctx.Warn(s.TrafficStatsEnabled
                    ? "Server option 'logs' must be a JSON object; it was ignored (traffic statistics need access logging). Turn traffic statistics off under Settings > Caddy to stop access logging."
                    : "Server option 'logs' must be a JSON object; it was ignored (per-host access logs need access logging).");
            else if (value is not null) ctx.Warn("Server option 'logs' must be a JSON object; it was ignored.");
            return;
        }
        var extra = user.DeepClone().AsObject();
        if (extra.Remove("logger_names"))
            ctx.Warn("Server option 'logs.logger_names' is managed by Caddy Proxy Manager (per-host access logs) and was ignored.");
        if (s.TrafficStatsEnabled && extra["skip_unmapped_hosts"] is JsonValue skip && skip.GetValueKind() == JsonValueKind.True)
        {
            extra.Remove("skip_unmapped_hosts");
            ctx.Warn("Server option 'logs.skip_unmapped_hosts' was ignored: traffic statistics need every request logged. Turn traffic statistics off under Settings > Caddy to use it.");
        }
        if (generated is null) srv["logs"] = extra;
        else CaddyJson.DeepMerge(generated, extra);
    }

    /// <summary>
    /// SNI-specific policies for custom certificates — exact names first, then wildcards (more specific first) — and a
    /// final catch-all. CaddySettings.TlsConnectionPolicyJson is merged into every policy, the catch-all included.
    /// </summary>
    private static JsonArray? ConnectionPolicies(List<Site> httpsSites, Ctx ctx)
    {
        var extra = ConnectionPolicyExtra(ctx);
        var global = GlobalHandshakeOptions(ctx.Input.Settings);
        // Sites that need a policy of their own: a certificate chosen by tag, or handshake options of the host.
        var own = httpsSites.Select(x => (Site: x, Options: HostHandshakeOptions(x.Host)))
            .Where(x => (x.Site.Host.Tls == TlsMode.Custom && x.Site.Certificate is not null) || x.Options.Count > 0).ToList();
        if (own.Count == 0 && extra is null && global.Count == 0) return null;
        var arr = new JsonArray();
        foreach (var (site, options) in own)
        {
            var exact = site.Domains.Where(d => !IsWildcard(d)).ToList();
            if (exact.Count > 0) arr.Add(SniPolicy(exact, site, options));
        }
        // Names of other hosts covered by such a wildcard: policies are first-match-wins and the SNI matcher honours
        // wildcards, so without this policy the *.example.com policy would serve them its tagged certificate and options.
        // https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddytls/connpolicy.go
        var ownWildcards = own.SelectMany(x => x.Site.Domains.Where(IsWildcard)).ToList();
        var ownHosts = own.Select(x => x.Site.Host).ToHashSet();
        var covered = httpsSites.Where(x => !ownHosts.Contains(x.Host) && x.Host.Tls != TlsMode.Custom)
            .SelectMany(x => x.Domains)
            .Where(d => ownWildcards.Any(w => CoveredByWildcard(d, w)))
            .Distinct().OrderBy(d => d, StringComparer.Ordinal).ToList();
        if (covered.Count > 0)
            arr.Add(new JsonObject { ["match"] = new JsonObject { ["sni"] = StringArray(covered) } });
        var wildcardGroups = own
            .SelectMany(x => x.Site.Domains.Where(IsWildcard).GroupBy(LabelCount)
                .Select(g => (Depth: g.Key, Domains: g.OrderBy(d => d, StringComparer.Ordinal).ToList(), x.Site, x.Options)))
            .OrderByDescending(g => g.Depth)
            .ThenBy(g => g.Domains[0], StringComparer.Ordinal)
            .ThenBy(g => g.Site.Host.Id, StringComparer.Ordinal);
        foreach (var g in wildcardGroups) arr.Add(SniPolicy(g.Domains, g.Site, g.Options));
        arr.Add(new JsonObject());
        foreach (var policy in arr)
            foreach (var (key, value) in global)
                if (!policy!.AsObject().ContainsKey(key)) policy[key] = value!.DeepClone();
        if (extra is not null)
        {
            WarnOverridden(ctx, new JsonObject(arr.SelectMany(p => p!.AsObject().Select(x => x.Key)).Distinct().Select(k => KeyValuePair.Create(k, (JsonNode?)null))), extra, "TLS connection policy JSON");
            foreach (var policy in arr) CaddyJson.DeepMerge(policy!.AsObject(), extra);
        }
        return arr;

        static JsonObject SniPolicy(List<string> domains, Site site, JsonObject options)
        {
            var policy = new JsonObject { ["match"] = new JsonObject { ["sni"] = StringArray(domains) } };
            if (site.Host.Tls == TlsMode.Custom && site.Certificate is { } cert)
                policy["certificate_selection"] = new JsonObject { ["any_tag"] = new JsonArray(CertificateTagPrefix + cert.Id) };
            foreach (var (key, value) in options) policy[key] = value!.DeepClone();
            return policy;
        }
    }

    private static JsonObject? ConnectionPolicyExtra(Ctx ctx)
    {
        var extra = CaddyJson.ParseObject(ctx.Input.Settings.TlsConnectionPolicyJson, out var error);
        if (error is not null)
        {
            ctx.Warn($"The TLS connection policy JSON {error}; it was ignored.");
            return null;
        }
        if (extra is null) return null;
        foreach (var key in ReservedConnectionPolicyKeys)
        {
            if (extra.Remove(key))
                ctx.Warn($"TLS connection policy option '{key}' is managed by Caddy Proxy Manager and was ignored.");
        }
        return extra.Count == 0 ? null : extra;
    }

    private static JsonObject AutomaticHttps(List<Site> sites)
    {
        var skip = sites.Where(x => x.Host.Tls == TlsMode.None).SelectMany(x => x.Domains).Distinct().OrderBy(d => d, StringComparer.Ordinal).ToList();
        var skipCerts = sites.Where(x => x.Host.Tls == TlsMode.Custom).SelectMany(x => x.Domains).Distinct().OrderBy(d => d, StringComparer.Ordinal).ToList();
        // HTTP->HTTPS redirects are generated explicitly on the HTTP server (see Generate), so the behaviour does not
        // depend on whether Caddy manages any certificate.
        var o = new JsonObject { ["disable_redirects"] = true };
        if (skip.Count > 0) o["skip"] = StringArray(skip);
        if (skipCerts.Count > 0)
        {
            o["skip_certificates"] = StringArray(skipCerts);
            // Otherwise a loaded custom certificate (e.g. *.example.com) silently replaces the managed certificate of
            // every ACME/Internal host it covers ("skipping automatic certificate management because one or more
            // matching certificates are already loaded"). Custom names stay unmanaged through skip_certificates.
            // https://caddyserver.com/docs/automatic-https ; .../v2.11.7/modules/caddyhttp/autohttps.go
            o["ignore_loaded_certificates"] = true;
        }
        return o;
    }

    // ------------------------------------------------------------------ TLS app

    /// <summary>
    /// Names whose certificates hosts present to their upstreams (UpstreamOptions.ClientCertificateName). Without a policy of
    /// their own the reverse proxy would have them issued by Caddy's default CAs.
    /// </summary>
    private static List<string> ClientCertificateNames(List<Site> sites) => sites.SelectMany(x => x.Host.AllUpstreamOptions())
        .Where(o => string.IsNullOrWhiteSpace(o.ClientCertificateId)).Select(o => NetUtil.NormalizeDomain(o.ClientCertificateName))
        .Where(n => n is not null && NetUtil.IsValidDomain(n)).Select(n => n!).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();

    private static List<string> CleanCertificateNames(CaddySettings s) => (s.CertificateNames ?? [])
        .Select(NetUtil.NormalizeDomain).Where(n => n is not null && NetUtil.IsValidDomain(n)).Select(n => n!)
        .Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();

    /// <summary>
    /// CaddySettings.CertificateNames Caddy manages certificates for: all but those an enabled host serves with a custom
    /// certificate. OwnPolicy is false when a host's automation policy already names it.
    /// </summary>
    private static List<(string Name, TlsMode Tls, bool OwnPolicy)> CertificateNamesWithoutSite(List<Site> sites, CaddySettings s)
    {
        var list = new List<(string, TlsMode, bool)>();
        // The ECH public name needs a certificate too: clients with outdated ECH keys are answered with it.
        var names = CleanCertificateNames(s);
        names.AddRange(ClientCertificateNames(sites).Except(names).ToList());
        if (EchPublicName(s) is { } ech && !names.Contains(ech) && sites.Any(x => x.Host.Tls != TlsMode.None)) names.Add(ech);
        foreach (var name in names)
        {
            var host = sites.FirstOrDefault(x => x.Domains.Contains(name))?.Host.Tls;
            if (host == TlsMode.Custom) continue;
            var own = host is null or TlsMode.None;
            list.Add((name, own ? (NeedsInternalCa(name, s) ? TlsMode.Internal : TlsMode.Acme) : host!.Value, own));
        }
        return list;
    }

    /// <summary>
    /// Names no public CA certifies, which Caddy itself gives to its internal issuer (certmagic SubjectQualifiesForPublicCert,
    /// v0.25.6), plus names without a dot unless a custom ACME CA is used: a public CA always refuses those.
    /// https://github.com/caddyserver/certmagic/blob/v0.25.6/certificates.go
    /// </summary>
    internal static bool NeedsInternalCa(string name, CaddySettings s)
    {
        if (NetUtil.TryParseIp(name.Trim('[', ']'), out var ip))
            return System.Net.IPAddress.IsLoopback(ip) || InternalNetworks.Any(n => n.Contains(ip));
        if (name == "localhost" || new[] { ".localhost", ".local", ".internal", ".home.arpa" }.Any(x => name.EndsWith(x, StringComparison.Ordinal))) return true;
        return IsWildcard(name) ? name.Count(c => c == '.') < 2 : !name.Contains('.') && s.AcmeCa != AcmeCa.Custom;
    }

    private static readonly System.Net.IPNetwork[] InternalNetworks =
        new[] { "0.0.0.0/16", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "fe80::/10", "fc00::/7" }
            .Select(n => System.Net.IPNetwork.Parse(n)).ToArray();

    private static JsonObject? TlsApp(List<Site> sites, Ctx ctx)
    {
        var s = ctx.Input.Settings;
        var tls = new JsonObject();

        var certs = sites.Where(x => x.Host.Tls == TlsMode.Custom && x.Certificate is not null)
            .Select(x => x.Certificate!).DistinctBy(c => c.Id).OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
        if (certs.Count > 0)
        {
            var files = new JsonArray();
            foreach (var c in certs)
            {
                files.Add(new JsonObject
                {
                    ["certificate"] = c.CertPath,
                    ["key"] = c.KeyPath,
                    ["tags"] = new JsonArray(CertificateTagPrefix + c.Id),
                });
            }
            tls["certificates"] = new JsonObject { ["load_files"] = files };
        }

        // Challenge per ACME name: the host's choice (or the default); wildcards of an HTTP-challenge host use DNS when a
        // provider is configured (a public CA only issues wildcards over DNS-01). The legacy ACME issuer JSON may still
        // hold a complete challenges.dns, which applies to every ACME issuer.
        var issuerExtra = AcmeIssuerExtra(ctx);
        var legacyDnsProvider = DnsProviderName(issuerExtra, out var legacyDns);
        var providerConfigured = DnsProviderConfigured(s);
        var acmeNames = new List<(string Domain, bool Dns, IssueVariant Variant)>();
        var variants = sites.ToDictionary(x => x.Host, x => VariantOf(x.Host, ctx));
        IssueVariant Variant(Site x) => variants[x.Host];
        foreach (var site in sites.Where(x => x.Host.Tls == TlsMode.Acme))
        {
            var challenge = EffectiveChallenge(site.Host, s);
            if (challenge == AcmeChallengeType.Dns && !providerConfigured)
            {
                ctx.Warn($"Host '{site.Domains[0]}' uses the DNS challenge, but no DNS provider is configured under Settings > Caddy; the HTTP challenge is used instead.");
                challenge = AcmeChallengeType.Http;
            }
            foreach (var d in site.Domains)
            {
                // IP addresses never go into a DNS policy: dns-01 cannot validate IP identifiers (RFC 8738 §7), and a
                // DNS solver makes certmagic use the DNS challenge exclusively, so they would never be issued.
                var dns = !NetUtil.TryParseIp(d.Trim('[', ']'), out _)
                          && (challenge == AcmeChallengeType.Dns || (IsWildcard(d) && providerConfigured));
                acmeNames.Add((d, dns, Variant(site)));
            }
        }

        // Names without a site (CaddySettings.CertificateNames): every one goes into the "automate" loader below, and gets
        // the issuer a host of its kind would get. Names a host already has a policy for keep that policy (a second
        // policy with the same subject is refused by Caddy).
        foreach (var name in CleanCertificateNames(s).Where(n => sites.Any(x => x.Host.Tls == TlsMode.Custom && x.Domains.Contains(n))))
            ctx.Warn($"'{name}' is listed under 'Certificates without a site', but an enabled host serves it with its own certificate; no certificate is obtained for it.");
        var extraNames = CertificateNamesWithoutSite(sites, s);
        var defaultDns = s.DefaultAcmeChallenge == AcmeChallengeType.Dns && providerConfigured;
        acmeNames.AddRange(extraNames.Where(n => n is { OwnPolicy: true, Tls: TlsMode.Acme })
            .Select(n => (n.Name, !NetUtil.TryParseIp(n.Name.Trim('[', ']'), out _) && (defaultDns || (IsWildcard(n.Name) && providerConfigured)), default(IssueVariant))));

        // Since v2.10 Caddy serves a managed wildcard for covered subdomains instead of obtaining their own
        // certificates, unless the name is listed in the "automate" loader (tls.go Manage: managingWildcardFor looks
        // at the names being managed, not at whether the wildcard was ever issued). So an exact host is forced into
        // its own certificate when the covering wildcard host uses another TLS mode (ACME vs Internal: it would get
        // the other host's certificate and issuer), or when the wildcard is ACME without a DNS challenge (a public
        // wildcard cannot be issued then, and the exact host would never get any certificate).
        // https://github.com/caddyserver/caddy/releases/tag/v2.10.0 ; .../v2.11.7/modules/caddytls/tls.go (Manage)
        var managedWildcards = sites.Where(x => x.Host.Tls is TlsMode.Acme or TlsMode.Internal)
            .SelectMany(x => x.Domains.Where(IsWildcard).Select(w => (Wildcard: w, x.Host.Tls, Variant: Variant(x),
                Issuable: x.Host.Tls == TlsMode.Internal || legacyDns || acmeNames.Any(a => a.Domain == w && a.Dns))))
            .Concat(extraNames.Where(n => n.OwnPolicy && IsWildcard(n.Name)).Select(n => (Wildcard: n.Name, n.Tls, Variant: default(IssueVariant),
                Issuable: n.Tls == TlsMode.Internal || legacyDns || acmeNames.Any(a => a.Domain == n.Name && a.Dns)))).ToList();
        var automate = sites.Where(x => x.Host.Tls is TlsMode.Acme or TlsMode.Internal)
            .SelectMany(x => x.Domains.Where(d => !IsWildcard(d)).Select(d => (Domain: d, x.Host.Tls, Variant: Variant(x))))
            .Where(x => managedWildcards.Any(w => CoveredByWildcard(x.Domain, w.Wildcard) && (w.Tls != x.Tls || !w.Issuable || w.Variant != x.Variant)))
            .Select(x => x.Domain).Concat(extraNames.Select(n => n.Name)).Distinct().OrderBy(d => d, StringComparer.Ordinal).ToList();
        if (automate.Count > 0)
        {
            var certsObj = tls["certificates"] as JsonObject ?? new JsonObject();
            certsObj["automate"] = StringArray(automate);
            tls["certificates"] = certsObj;
        }

        var policies = new List<(JsonObject Policy, IssueVariant Variant)>();
        void AddPolicies(IEnumerable<(string Domain, IssueVariant Variant)> names, Func<JsonArray> issuers)
        {
            foreach (var g in names.GroupBy(n => n.Variant).OrderBy(g => g.Key.OnDemand).ThenBy(g => g.Key.KeyType, StringComparer.Ordinal))
                policies.Add((WithCertificateOptions(new JsonObject
                {
                    ["subjects"] = StringArray(g.Select(n => n.Domain).Distinct().OrderBy(d => d, StringComparer.Ordinal)),
                    ["issuers"] = issuers(),
                }, g.Key, s), g.Key));
        }
        var internalNames = sites.Where(x => x.Host.Tls == TlsMode.Internal).SelectMany(x => x.Domains.Select(d => (Domain: d, Variant: Variant(x))))
            .Concat(extraNames.Where(n => n is { OwnPolicy: true, Tls: TlsMode.Internal }).Select(n => (Domain: n.Name, Variant: default(IssueVariant)))).ToList();
        var httpDomains = acmeNames.Where(a => !a.Dns).Select(a => a.Domain).Distinct().OrderBy(d => d, StringComparer.Ordinal).ToList();
        var dnsDomains = acmeNames.Where(a => a.Dns).Select(a => a.Domain).Distinct().OrderBy(d => d, StringComparer.Ordinal).ToList();

        AddPolicies(internalNames, () => new JsonArray(InternalIssuer(s)));
        if (httpDomains.Count > 0)
        {
            if (!legacyDns)
            {
                foreach (var w in acmeNames.Where(a => !a.Dns && !a.Variant.OnDemand).Select(a => a.Domain).Distinct().Where(IsWildcard).OrderBy(d => d, StringComparer.Ordinal))
                    ctx.Warn($"'{w}': wildcard certificates from a public ACME CA need the DNS challenge. Configure a DNS provider under Settings > Caddy (ACME challenge), or use Internal or Custom TLS for wildcards; otherwise expect issuance to fail.");
                if (s.DisableHttpChallenge && s.DisableTlsAlpnChallenge)
                    ctx.Warn("Both the HTTP and TLS-ALPN ACME challenges are disabled and no DNS challenge is configured; public certificates cannot be obtained.");
            }
            var issuers = AcmeIssuers(s, ctx);
            if (issuerExtra is not null)
                foreach (var iss in issuers) CaddyJson.DeepMerge(iss!.AsObject(), issuerExtra);
            AddPolicies(acmeNames.Where(a => !a.Dns).Select(a => (a.Domain, a.Variant)), () => issuers.DeepClone().AsArray());
        }
        if (dnsDomains.Count > 0)
        {
            var provider = DnsProviderCatalog.Normalize(s.DnsProvider)!;
            if (ctx.Input.InstalledModules is { } installed && !installed.Contains(DnsProviderCatalog.ModulePrefix + provider, StringComparer.Ordinal))
                ctx.Warn($"The DNS provider '{provider}' is not included in the installed Caddy binary (module '{DnsProviderCatalog.ModulePrefix}{provider}'), so DNS challenges fail. Add the plugin '{DnsProviderCatalog.PackagePrefix}{provider}' under Caddy > Plugins and install it.");
            var dns = DnsChallenge(s, ctx);
            // The selected provider wins over a legacy challenges.dns.provider in the ACME issuer JSON: deep-merging the
            // two would mix both providers' fields into one object that no plugin accepts (Caddy rejects the config).
            var dnsExtra = issuerExtra;
            if (issuerExtra?["challenges"]?["dns"] is JsonObject legacy && legacy.ContainsKey("provider"))
            {
                dnsExtra = issuerExtra.DeepClone().AsObject();
                dnsExtra["challenges"]!["dns"]!.AsObject().Remove("provider");
                ctx.Warn($"The ACME issuer JSON sets challenges.dns.provider; the DNS provider selected under Settings > Caddy (ACME challenge), '{provider}', is used for DNS challenges instead. Remove challenges.dns.provider from the ACME issuer JSON.");
            }
            var issuers = AcmeIssuers(s, ctx);
            foreach (var iss in issuers)
            {
                // Enabling the DNS challenge disables HTTP-01 and TLS-ALPN-01 (certmagic acmeclient.go), so their options
                // are replaced. apps.tls.resolvers is NOT read by the ACME issuer in v2.11.7, hence resolvers on every
                // issuer. docs/research/round3-dns01.md §1 ;
                // https://caddyserver.com/docs/json/apps/tls/automation/policies/issuers/acme/challenges/dns/
                iss!["challenges"] = new JsonObject { ["dns"] = dns.DeepClone() };
                if (dnsExtra is not null) CaddyJson.DeepMerge(iss.AsObject(), dnsExtra);
            }
            AddPolicies(acmeNames.Where(a => a.Dns).Select(a => (a.Domain, a.Variant)), () => issuers.DeepClone().AsArray());
        }
        if (legacyDnsProvider is not null && acmeNames.Count > 0 && ctx.Input.InstalledModules is { } modules
            && !modules.Contains("dns.providers." + legacyDnsProvider, StringComparer.Ordinal))
            ctx.Warn($"The ACME issuer JSON uses the DNS provider '{legacyDnsProvider}', but the installed Caddy binary does not include the module 'dns.providers.{legacyDnsProvider}'. Add the matching caddy-dns plugin (e.g. {DnsProviderCatalog.PackagePrefix}{legacyDnsProvider}) under Caddy > Plugins and install it.");
        if (policies.Count > 0) tls["automation"] = new JsonObject { ["policies"] = OrderPolicies(policies) };
        ApplyTlsAppOptions(tls, sites, variants.Values.Any(v => v.OnDemand), ctx);

        return tls.Count == 0 ? null : tls;
    }

    private static JsonObject? AcmeIssuerExtra(Ctx ctx)
    {
        var extra = CaddyJson.ParseObject(ctx.Input.AcmeIssuerJson, out var error);
        if (error is not null)
        {
            ctx.Warn($"The ACME issuer JSON {error}; it was ignored.");
            return null;
        }
        if (extra is null) return null;
        if (extra.Remove("module")) ctx.Warn("ACME issuer option 'module' is managed by Caddy Proxy Manager and was ignored.");
        return extra.Count == 0 ? null : extra;
    }

    /// <summary>The DNS provider module name configured in the ACME issuer JSON (challenges.dns.provider.name).</summary>
    internal static string? DnsProviderName(JsonObject? issuerExtra, out bool hasDnsChallenge)
    {
        hasDnsChallenge = issuerExtra?["challenges"]?["dns"] is JsonObject;
        return issuerExtra?["challenges"]?["dns"]?["provider"]?["name"] is JsonValue v && v.GetValueKind() == JsonValueKind.String
            ? v.GetValue<string>().Trim()
            : null;
    }

    /// <summary>A first-class DNS provider is configured (CaddySettings.DnsProvider).</summary>
    public static bool DnsProviderConfigured(CaddySettings s) => DnsProviderCatalog.Normalize(s.DnsProvider) is not null;

    /// <summary>The host's ACME challenge: SiteHost.AcmeChallenge, or CaddySettings.DefaultAcmeChallenge for Default.</summary>
    public static AcmeChallengeType EffectiveChallenge(SiteHost h, CaddySettings s) => h.AcmeChallenge switch
    {
        HostAcmeChallenge.Http => AcmeChallengeType.Http,
        HostAcmeChallenge.Dns => AcmeChallengeType.Dns,
        _ => s.DefaultAcmeChallenge,
    };

    /// <summary>
    /// challenges.dns of the ACME issuers of DNS policies: the provider (name + fields typed per the catalog + secrets),
    /// ttl / propagation_delay / propagation_timeout as caddy.Duration strings ("30s"; -1 disables the propagation check),
    /// resolvers. https://caddyserver.com/docs/json/apps/tls/automation/policies/issuers/acme/challenges/dns/ ;
    /// https://github.com/caddyserver/caddy/blob/v2.11.7/modules/caddytls/automation.go (DNSChallengeConfig)
    /// </summary>
    private static JsonObject DnsChallenge(CaddySettings s, Ctx ctx)
    {
        var name = DnsProviderCatalog.Normalize(s.DnsProvider)!;
        var problems = new List<string>();
        var provider = DnsProviderCatalog.BuildProvider(name, s.DnsProviderOptions ?? new(), ctx.Input.DnsProviderSecrets, problems);
        foreach (var p in problems) ctx.Warn(p);
        var dns = new JsonObject { ["provider"] = provider };
        if (s.DnsTtlSeconds is int ttl && ttl > 0) dns["ttl"] = Seconds(ttl);
        if (s.DnsPropagationDelaySeconds is int delay && delay > 0) dns["propagation_delay"] = Seconds(delay);
        if (s.DnsPropagationTimeoutSeconds is { } timeout)
        {
            if (timeout < 0) dns["propagation_timeout"] = -1; // caddy.Duration -1 = skip the propagation check
            else if (timeout > 0) dns["propagation_timeout"] = Seconds(timeout);
        }
        var resolvers = (s.DnsResolvers ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).Distinct().ToList();
        if (resolvers.Count > 0) dns["resolvers"] = StringArray(resolvers);
        if (Text(s.Certificates.DnsOverrideDomain) is { } overrideDomain) dns["override_domain"] = overrideDomain;
        return dns;
    }

    /// <summary>
    /// The host uses the DNS challenge for at least one name: its effective challenge is DNS, or it has a wildcard and a
    /// DNS provider is configured (wildcards always use DNS then).
    /// </summary>
    public static bool UsesDnsChallenge(SiteHost h, CaddySettings s) =>
        h.Tls == TlsMode.Acme && (EffectiveChallenge(h, s) == AcmeChallengeType.Dns || (DnsProviderConfigured(s) && h.Domains.Any(IsWildcard)))
        && h.Domains.Any(d => !NetUtil.TryParseIp(d.Trim('[', ']'), out _)); // IP names always use HTTP / TLS-ALPN

    private static JsonArray AcmeIssuers(CaddySettings s, Ctx ctx)
    {
        var eabKeyId = s.EabKeyId?.Trim();
        var eabMac = ctx.Input.EabMacKey?.Trim();
        var hasEab = !string.IsNullOrEmpty(eabKeyId) && !string.IsNullOrEmpty(eabMac);

        var issuers = new JsonArray();
        switch (s.AcmeCa)
        {
            case AcmeCa.LetsEncrypt:
                issuers.Add(AcmeIssuer(s, LetsEncryptDirectory, null, null));
                // Fallback to ZeroSSL only when EAB credentials were configured for it.
                if (hasEab) issuers.Add(AcmeIssuer(s, ZeroSslDirectory, eabKeyId, eabMac));
                break;
            case AcmeCa.LetsEncryptStaging:
                issuers.Add(AcmeIssuer(s, LetsEncryptStagingDirectory, null, null));
                break;
            case AcmeCa.ZeroSsl:
                if (!hasEab && string.IsNullOrWhiteSpace(s.AcmeEmail))
                    ctx.Warn("ZeroSSL needs either EAB credentials or an ACME e-mail address.");
                issuers.Add(AcmeIssuer(s, ZeroSslDirectory, hasEab ? eabKeyId : null, hasEab ? eabMac : null));
                break;
            case AcmeCa.Custom:
                var dir = s.CustomAcmeDirectory?.Trim();
                if (!NetUtil.IsHttpUrl(dir))
                {
                    ctx.Warn("Custom ACME CA selected but the directory URL is not valid; falling back to Let's Encrypt.");
                    dir = LetsEncryptDirectory;
                }
                issuers.Add(AcmeIssuer(s, dir!, hasEab ? eabKeyId : null, hasEab ? eabMac : null));
                break;
        }
        return issuers;
    }

    private static JsonObject AcmeIssuer(CaddySettings s, string directory, string? eabKeyId, string? eabMac)
    {
        var iss = new JsonObject { ["module"] = "acme", ["ca"] = directory };
        if (!string.IsNullOrWhiteSpace(s.AcmeEmail)) iss["email"] = s.AcmeEmail.Trim();
        if (eabKeyId is not null && eabMac is not null)
            iss["external_account"] = new JsonObject { ["key_id"] = eabKeyId, ["mac_key"] = eabMac };
        if (s.AcmeCa == AcmeCa.Custom && !string.IsNullOrWhiteSpace(s.CustomAcmeRootPath))
            iss["trusted_roots_pem_files"] = new JsonArray(s.CustomAcmeRootPath.Trim());

        var challenges = new JsonObject();
        var http = new JsonObject();
        if (s.DisableHttpChallenge) http["disabled"] = true;
        else if (s.HttpPort != 80) http["alternate_port"] = s.HttpPort;
        var alpn = new JsonObject();
        if (s.DisableTlsAlpnChallenge) alpn["disabled"] = true;
        else if (s.HttpsPort != 443) alpn["alternate_port"] = s.HttpsPort;
        if (http.Count > 0) challenges["http"] = http;
        if (alpn.Count > 0) challenges["tls-alpn"] = alpn;
        if (challenges.Count > 0) iss["challenges"] = challenges;
        ApplyAcmeOptions(iss, s);
        return iss;
    }

    // ------------------------------------------------------------------ layer4

    private static JsonObject? Layer4App(Ctx ctx)
    {
        var streams = ctx.Input.Streams.Where(x => x.Enabled).ToList();
        if (streams.Count == 0) return null;
        var modules = ctx.Input.InstalledModules;
        if (modules is null || !modules.Contains(Layer4Module, StringComparer.Ordinal))
        {
            ctx.Warn($"{streams.Count} stream(s) {StreamsSkippedWarningMarker}: the installed Caddy binary does not include the layer4 module. Add the plugin '{Layer4Plugin}' under Caddy > Plugins and rebuild.");
            return null;
        }

        var servers = new JsonObject();
        var binds = ctx.Input.Settings.BindAddresses.Where(NetUtil.IsValidBindAddress).Select(b => b.Trim()).Distinct()
            .OrderBy(b => b, StringComparer.Ordinal).ToList();
        foreach (var st in streams.OrderBy(x => x.Protocol).ThenBy(x => x.ListenPort).ThenBy(x => x.Id, StringComparer.Ordinal))
        {
            if (!NetUtil.IsValidPort(st.ListenPort) || !NetUtil.IsValidHost(st.UpstreamHost) || !NetUtil.IsValidPort(st.UpstreamPort))
            {
                ctx.Warn($"Stream {st.Protocol.ToString().ToLowerInvariant()}/{st.ListenPort} is invalid and was skipped.");
                continue;
            }
            var proto = st.Protocol == StreamProtocol.Udp ? "udp" : "tcp";
            if (ctx.Input.EndpointGuard?.Check(st.UpstreamHost, st.UpstreamPort) is { } problem)
            {
                ctx.Warn($"Stream {proto}/{st.ListenPort} was skipped: {problem}");
                continue;
            }
            var listen = binds.Count == 0
                ? new JsonArray($"{proto}/:{st.ListenPort}")
                : StringArray(binds.Select(b => $"{proto}/{NetUtil.ListenAddress(b, st.ListenPort)}"));
            servers[st.Id] = new JsonObject
            {
                ["listen"] = listen,
                ["routes"] = new JsonArray(new JsonObject
                {
                    ["handle"] = new JsonArray(new JsonObject
                    {
                        ["handler"] = "proxy",
                        ["upstreams"] = new JsonArray(new JsonObject
                        {
                            ["dial"] = new JsonArray($"{proto}/{NetUtil.HostPort(st.UpstreamHost, st.UpstreamPort)}"),
                        }),
                    }),
                }),
            };
        }
        return servers.Count == 0 ? null : new JsonObject { ["servers"] = servers };
    }

    // ------------------------------------------------------------------ extra apps

    private static void MergeExtraApps(JsonObject apps, CaddySettings s, Ctx ctx)
    {
        var extra = CaddyJson.ParseObject(s.ExtraAppsJson, out var error);
        if (error is not null)
        {
            ctx.Warn($"The extra apps JSON {error}; it was ignored.");
            return;
        }
        if (extra is null) return;
        foreach (var (name, value) in extra)
        {
            if (ReservedApps.Contains(name, StringComparer.Ordinal))
            {
                ctx.Warn($"Extra app '{name}' is generated by Caddy Proxy Manager and cannot be overridden; it was ignored.");
                continue;
            }
            if (value is not JsonObject)
            {
                ctx.Warn($"Extra app '{name}' must be a JSON object; it was ignored.");
                continue;
            }
            apps[name] = value.DeepClone();
        }
    }

    // ------------------------------------------------------------------ shared pieces

    private static JsonObject Admin(CaddySettings s) => new()
    {
        ["listen"] = string.IsNullOrWhiteSpace(s.AdminListen) ? "127.0.0.1:2019" : s.AdminListen.Trim(),
        ["config"] = new JsonObject { ["persist"] = false },
    };

    /// <summary>Module id of the Redis storage plugin (github.com/pberkel/caddy-storage-redis).</summary>
    public const string RedisStorageModule = "caddy.storage.redis";
    public const string RedisStoragePlugin = "github.com/pberkel/caddy-storage-redis";

    /// <summary>
    /// The top-level `storage` for the configured backend. Every Caddy instance using the same storage shares certificates,
    /// ACME accounts, locks and the internal CA, i.e. forms a cluster (docs/research/round3-cluster.md §1,
    /// https://caddyserver.com/docs/automatic-https#storage). Falls back to local storage (with a warning) when the
    /// backend settings are unusable, so Caddy never runs without storage.
    /// </summary>
    internal static JsonObject Storage(CaddySettings s, AppPaths paths, StorageSecrets secrets, List<string>? warnings)
    {
        JsonObject Local() => new() { ["module"] = "file_system", ["root"] = paths.CaddyStorageDir };
        void Warn(string m) { if (warnings is not null && !warnings.Contains(m)) warnings.Add(m); }
        switch (s.StorageBackend)
        {
            case StorageBackend.FileSystem:
                if (string.IsNullOrWhiteSpace(s.StoragePath))
                {
                    Warn("Shared file-system storage is selected but no folder is set; Caddy uses its local storage.");
                    return Local();
                }
                return new JsonObject { ["module"] = "file_system", ["root"] = s.StoragePath.Trim() };
            case StorageBackend.Redis:
            {
                var addresses = s.RedisAddresses.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).Distinct().ToList();
                if (addresses.Count == 0)
                {
                    Warn("Redis storage is selected but no address is set; Caddy uses its local storage.");
                    return Local();
                }
                // pberkel/caddy-storage-redis: address is an ARRAY of host:port (docs/research/round3-cluster.md §2).
                var o = new JsonObject
                {
                    ["module"] = "redis",
                    ["client_type"] = "simple",
                    ["address"] = StringArray(addresses),
                    ["db"] = s.RedisDb,
                };
                if (!string.IsNullOrWhiteSpace(s.RedisUsername)) o["username"] = s.RedisUsername.Trim();
                if (!string.IsNullOrEmpty(secrets.RedisPassword)) o["password"] = secrets.RedisPassword;
                o["key_prefix"] = string.IsNullOrWhiteSpace(s.RedisKeyPrefix) ? "caddy" : s.RedisKeyPrefix.Trim();
                if (!string.IsNullOrEmpty(secrets.RedisEncryptionKey)) o["encryption_key"] = secrets.RedisEncryptionKey;
                if (s.RedisTls) o["tls_enabled"] = true;
                if (s.RedisTls && s.RedisTlsInsecure) o["tls_insecure"] = true;
                return o;
            }
            case StorageBackend.Custom:
            {
                var custom = CaddyJson.ParseObject(secrets.StorageJson, out var error);
                if (custom?["module"] is JsonValue m && m.GetValueKind() == JsonValueKind.String && m.GetValue<string>().Trim().Length > 0)
                    return custom;
                Warn(error is not null
                    ? $"The custom storage JSON {error}; Caddy uses its local storage."
                    : "Custom storage is selected but its JSON (with a \"module\") is missing or could not be decrypted; Caddy uses its local storage.");
                return Local();
            }
            default:
                return Local();
        }
    }

    /// <summary>Name of the log sink that writes the traffic statistics log.</summary>
    public const string StatsLogName = "cpm_stats";

    /// <summary>
    /// Compact access log of every HTTP request for the Telemetry module: all access loggers (include is a dot-boundary
    /// prefix match, so http.log.access also matches every per-host http.log.access.&lt;name&gt;), request/response
    /// headers and TLS details removed by the filter encoder (nested fields are addressed with "&gt;"), rolled
    /// uncompressed so the tailer can finish a rotated file. Level DEBUG: since v2.11.8 a request can be logged at DEBUG
    /// (log_level variable, SiteHost.AccessLogLevels or advanced routes) and must still be counted; the access loggers
    /// write nothing but request entries.
    /// https://github.com/caddyserver/caddy/blob/v2.11.7/modules/logging/filterencoder.go ;
    /// docs/research/round3-accesslog.md §2-3
    /// </summary>
    private static JsonObject StatsLog(AppPaths paths) => new()
    {
        ["writer"] = new JsonObject
        {
            ["output"] = "file",
            ["filename"] = paths.StatsLogFile,
            ["roll_size_mb"] = 10,
            ["roll_keep"] = 5,
            ["roll_compression"] = "none",
            ["mode"] = "0600",
        },
        ["encoder"] = new JsonObject
        {
            ["format"] = "filter",
            ["wrap"] = new JsonObject { ["format"] = "json" },
            ["fields"] = new JsonObject
            {
                ["request>headers"] = new JsonObject { ["filter"] = "delete" },
                ["resp_headers"] = new JsonObject { ["filter"] = "delete" },
                ["request>tls"] = new JsonObject { ["filter"] = "delete" },
            },
        },
        ["level"] = "DEBUG",
        ["include"] = new JsonArray("http.log.access"),
    };

    /// <summary>Caddy's logger for admin API requests. The manager polls the admin API every few seconds.</summary>
    public const string AdminApiLogger = "admin.api";
    /// <summary>Name of the log that receives admin API messages at WARN or above.</summary>
    public const string AdminApiLogName = "cpm_admin_api";

    /// <summary>
    /// The process log (caddy.log): the default logger (level from settings) minus the admin API and
    /// per-host access loggers, plus a separate WARN+ logger for the admin API into the same file.
    /// Without this, every status/config poll from the manager lands in caddy.log at INFO and floods it.
    /// Both logs share the file: Caddy pools writers by file name, so they write through one roller.
    /// </summary>
    private static JsonObject ProcessLoggers(CaddySettings s, AppPaths paths, List<string> accessLoggers)
    {
        var level = (s.LogLevel ?? "info").Trim().ToUpperInvariant();
        if (level is not ("DEBUG" or "INFO" or "WARN" or "ERROR")) level = "INFO";
        var def = new JsonObject
        {
            ["writer"] = ProcessLogWriter(paths),
            ["level"] = level,
            ["exclude"] = StringArray(new[] { AdminApiLogger }.Concat(accessLoggers)),
        };
        var admin = new JsonObject
        {
            ["writer"] = ProcessLogWriter(paths),
            ["level"] = level == "ERROR" ? "ERROR" : "WARN",
            ["include"] = new JsonArray(AdminApiLogger),
        };
        return new JsonObject { ["default"] = def, [AdminApiLogName] = admin };
    }

    private static JsonObject ProcessLogWriter(AppPaths paths) => new()
    {
        ["output"] = "file",
        ["filename"] = paths.CaddyProcessLog,
        ["roll_size_mb"] = 20,
        ["roll_keep"] = 10,
    };

    private static JsonArray StringArray(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add(v);
        return arr;
    }
}
