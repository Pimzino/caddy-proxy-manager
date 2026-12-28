using System.Globalization;
using System.Text.Json.Nodes;
using CaddyManager.Config.DnsProviders;
using CaddyManager.Config.Validation;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Generation;

/// <summary>
/// The optional settings of CaddyOptions.cs (Settings > Caddy, advanced sections; host editor, TLS and Advanced tabs).
/// Unset values add nothing, so a configuration without them is the same as before these settings existed. The raw JSON
/// fields are merged after them and win (TlsConnectionPolicyJson, ServerOptionsJson, AcmeIssuerJson), with a warning.
/// Values were validated when they were saved (OptionsValidation); a value that is not usable any more is left out.
/// </summary>
public static partial class CaddyConfigGenerator
{
    public static readonly string[] TlsVersions = ["tls1.2", "tls1.3"];
    /// <summary>Go's secure TLS 1.2 suites (crypto/tls CipherSuites, which Caddy's SupportedCipherSuites returns).</summary>
    public static readonly string[] CipherSuiteNames =
    [
        "TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384", "TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384",
        "TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256", "TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256",
        "TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256", "TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256",
        "TLS_ECDHE_ECDSA_WITH_AES_256_CBC_SHA", "TLS_ECDHE_RSA_WITH_AES_256_CBC_SHA",
        "TLS_ECDHE_ECDSA_WITH_AES_128_CBC_SHA", "TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA",
    ];
    public static readonly string[] CurveNames = ["x25519mlkem768", "x25519", "secp256r1", "secp384r1", "secp521r1"];
    public static readonly string[] AlpnNames = ["h2", "http/1.1"];
    public static readonly string[] KeyTypes = ["p256", "p384", "rsa2048", "rsa4096", "ed25519"];
    public static readonly string[] AcmeServerChallengeNames = ["http-01", "dns-01", "tls-alpn-01"];
    public static readonly string[] LogCompressions = ["gzip", "zstd", "none"];
    /// <summary>First Caddy release with keepalive_count, roll_at, and the CA's maintenance_interval.</summary>
    public const string KeepAliveCountMinVersion = "v2.11.1";
    /// <summary>First Caddy release with the file writer's roll_compression (before: roll_gzip).</summary>
    public const string RollCompressionMinVersion = "v2.11.2";
    /// <summary>First Caddy release that pushes metrics over OTLP.</summary>
    public const string MetricsExportMinVersion = "v2.11.3";
    public const string MetricsServerName = "cpm_metrics";
    public const string ForwardAccessLogName = "cpm_forward_access";
    public const string ForwardProcessLogName = "cpm_forward_process";
    /// <summary>Private and loopback networks (Caddy's "private_ranges").</summary>
    private static readonly string[] PrivateRanges = ["192.168.0.0/16", "172.16.0.0/12", "10.0.0.0/8", "127.0.0.1/8", "fd00::/8", "::1"];

    /// <summary>Server fields that have a setting of their own (WarnOverridden for ServerOptionsJson).</summary>
    private static readonly HashSet<string> OptionFields = new(StringComparer.Ordinal)
    {
        "listener_wrappers", "client_ip_headers", "read_timeout", "read_header_timeout", "write_timeout", "idle_timeout",
        "keepalive_interval", "keepalive_idle", "keepalive_count", "enable_full_duplex", "strict_sni_host",
    };

    private static string Seconds(int v) => v.ToString(CultureInfo.InvariantCulture) + "s";
    private static string Minutes(int v) => v.ToString(CultureInfo.InvariantCulture) + "m";
    private static string Hours(int v) => v.ToString(CultureInfo.InvariantCulture) + "h";
    private static string? Text(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    private static List<string> Texts(IEnumerable<string>? v) => (v ?? []).Select(Text).Where(x => x is not null).Select(x => x!).Distinct(StringComparer.Ordinal).ToList();

    private static bool TooOld(Ctx ctx, string minimum, string what)
    {
        if (!InstalledCaddyOlderThan(ctx.Input.InstalledVersion, minimum)) return false;
        ctx.Warn($"{what} needs Caddy {minimum} or later (installed: {ctx.Input.InstalledVersion}); it was not applied.");
        return true;
    }

    // ------------------------------------------------------------------ TLS connection policies

    private static JsonObject HandshakeOptions(string? min, string? max, List<string>? ciphers, List<string>? curves, List<string>? alpn)
    {
        var o = new JsonObject();
        if (Text(min) is { } lo) o["protocol_min"] = lo;
        if (Text(max) is { } hi) o["protocol_max"] = hi;
        if (Texts(ciphers) is { Count: > 0 } c) o["cipher_suites"] = StringArray(c);
        if (Texts(curves) is { Count: > 0 } g) o["curves"] = StringArray(g);
        if (Texts(alpn) is { Count: > 0 } a) o["alpn"] = StringArray(a);
        return o;
    }

    /// <summary>Options of every connection policy (CaddySettings.Tls).</summary>
    private static JsonObject GlobalHandshakeOptions(CaddySettings s)
    {
        var o = HandshakeOptions(s.Tls.MinVersion, s.Tls.MaxVersion, s.Tls.CipherSuites, s.Tls.Curves, s.Tls.Alpn);
        if (Text(s.Tls.DefaultSni) is { } def) o["default_sni"] = def;
        if (Text(s.Tls.FallbackSni) is { } fallback) o["fallback_sni"] = fallback;
        return o;
    }

    /// <summary>The host's own handshake options; empty when it has none.</summary>
    private static JsonObject HostHandshakeOptions(SiteHost h) =>
        h.TlsOptions is { } t ? HandshakeOptions(t.MinVersion, t.MaxVersion, t.CipherSuites, t.Curves, t.Alpn) : new JsonObject();

    private static void WarnOverridden(Ctx ctx, JsonObject generated, JsonObject extra, string what)
    {
        var both = extra.Select(p => p.Key).Where(generated.ContainsKey).ToList();
        if (both.Count > 0) ctx.Warn($"The {what} sets {string.Join(", ", both)}, which has a field of its own that is set too. The JSON is used.");
    }

    // ------------------------------------------------------------------ TLS app

    /// <summary>What makes names need an automation policy of their own.</summary>
    private readonly record struct IssueVariant(string? KeyType, bool OnDemand)
    {
        public bool IsDefault => KeyType is null && !OnDemand;
    }

    private static IssueVariant VariantOf(SiteHost h, Ctx ctx)
    {
        if (h.TlsOptions is not { } t) return default;
        var onDemand = t.OnDemand && h.Tls is TlsMode.Acme or TlsMode.Internal;
        if (onDemand && OnDemandPermission(ctx) is null)
        {
            // Fail closed: without a permission URL strangers could make the server request any number of certificates.
            ctx.Warn($"Host '{Label(h)}': on-demand certificates need a permission URL (Settings > Caddy > TLS), which is not set or not usable; the certificates are obtained up front instead.");
            onDemand = false;
        }
        return new IssueVariant(Text(t.KeyType), onDemand);
    }

    private static string? OnDemandPermission(Ctx ctx)
    {
        var url = Text(ctx.Input.Settings.Tls.OnDemandPermissionUrl);
        return url is not null && OptionsValidation.PermissionUrlError(url, ctx.Input.EndpointGuard) is null ? url : null;
    }

    /// <summary>Fields of an automation policy (key type, renewal, OCSP) for names of <paramref name="variant"/>.</summary>
    private static JsonObject WithCertificateOptions(JsonObject policy, IssueVariant variant, CaddySettings s)
    {
        var c = s.Certificates;
        if ((variant.KeyType ?? Text(c.KeyType)) is { } key) policy["key_type"] = key;
        if (c.RenewalWindowPercent is int window) policy["renewal_window_ratio"] = window / 100.0;
        if (c.ReusePrivateKeys) policy["reuse_private_keys"] = true;
        if (c.DisableOcspStapling) policy["disable_ocsp_stapling"] = true;
        if (c.OcspResponders is { Count: > 0 } map)
        {
            var o = new JsonObject();
            foreach (var (from, to) in map.OrderBy(x => x.Key, StringComparer.Ordinal)) o[from.Trim()] = (to ?? "").Trim();
            policy["ocsp_overrides"] = o;
        }
        if (variant.OnDemand) policy["on_demand"] = true;
        return policy;
    }

    /// <summary>
    /// Issuance policies in the order Caddy must see them. Caddy uses the first policy with a subject that matches, and
    /// "*.example.com" matches www.example.com too, so every exact name comes before the wildcards when there are per-host
    /// variants or a wildcard of an earlier policy covers it (www.example.com with ACME got a certificate of the internal CA
    /// when another host serves *.example.com with it).
    /// </summary>
    private static JsonArray OrderPolicies(List<(JsonObject Policy, IssueVariant Variant)> policies)
    {
        var ordered = policies.Select(p => p.Policy);
        if (policies.Any(p => !p.Variant.IsDefault) || HiddenByWildcard(policies.ConvertAll(p => p.Policy)))
        {
            var exact = new List<JsonObject>();
            var wildcard = new List<JsonObject>();
            foreach (var p in ordered)
            {
                var subjects = p["subjects"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
                foreach (var (names, target) in new[] { (subjects.Where(d => !IsWildcard(d)).ToList(), exact), (subjects.Where(IsWildcard).ToList(), wildcard) })
                {
                    if (names.Count == 0) continue;
                    var copy = p.DeepClone().AsObject();
                    copy["subjects"] = StringArray(names);
                    target.Add(copy);
                }
            }
            ordered = exact.Concat(wildcard);
        }
        var arr = new JsonArray();
        foreach (var p in ordered) arr.Add(p);
        return arr;
    }

    /// <summary>True when an exact name of a policy matches a wildcard of an earlier one, so Caddy would use the wrong issuer.</summary>
    private static bool HiddenByWildcard(List<JsonObject> policies)
    {
        var wildcards = new List<string>();
        foreach (var policy in policies)
        {
            var subjects = policy["subjects"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
            if (subjects.Any(d => !IsWildcard(d) && wildcards.Any(w => CoveredByWildcard(d, w)))) return true;
            wildcards.AddRange(subjects.Where(IsWildcard));
        }
        return false;
    }

    private static JsonObject InternalIssuer(CaddySettings s)
    {
        var o = new JsonObject { ["module"] = "internal" };
        if (s.InternalCa.CertificateLifetimeHours is int hours) o["lifetime"] = Hours(hours);
        return o;
    }

    private static void ApplyAcmeOptions(JsonObject issuer, CaddySettings s)
    {
        var c = s.Certificates;
        if (Text(c.AcmeProfile) is { } profile) issuer["profile"] = profile;
        if (c.AcmeLifetimeHours is int hours) issuer["certificate_lifetime"] = Hours(hours);
        if (c.AcmeTimeoutSeconds is int timeout) issuer["acme_timeout"] = Seconds(timeout);
        var chains = new JsonObject();
        if (c.PreferSmallestChain) chains["smallest"] = true;
        if (Texts(c.PreferredRoots) is { Count: > 0 } roots) chains["root_common_name"] = StringArray(roots);
        if (Texts(c.PreferredIssuers) is { Count: > 0 } any) chains["any_common_name"] = StringArray(any);
        if (chains.Count > 0) issuer["preferred_chains"] = chains;
    }

    /// <summary>automation.* besides the policies, encrypted_client_hello and the OCSP switch for uploaded certificates.</summary>
    private static void ApplyTlsAppOptions(JsonObject tls, List<Site> sites, bool onDemand, Ctx ctx)
    {
        var s = ctx.Input.Settings;
        var c = s.Certificates;
        var automation = tls["automation"] as JsonObject;
        // Without anything to serve over TLS these would only start an otherwise unused TLS app.
        if (tls.Count > 0)
        {
            automation ??= new JsonObject();
            if (onDemand)
                automation["on_demand"] = new JsonObject { ["permission"] = new JsonObject { ["module"] = "http", ["endpoint"] = OnDemandPermission(ctx) } };
            if (c.OcspCheckMinutes is int ocsp) automation["ocsp_interval"] = Minutes(ocsp);
            if (c.RenewCheckMinutes is int renew) automation["renew_interval"] = Minutes(renew);
            if (c.StorageCleanHours is int clean) automation["storage_clean_interval"] = Hours(clean);
            if (automation.Count > 0 && tls["automation"] is null) tls["automation"] = automation;
            if (c.DisableOcspStapling) tls["disable_ocsp_stapling"] = true;
        }

        if (EchPublicName(s) is not { } publicName || !sites.Any(x => x.Host.Tls != TlsMode.None)) return;
        var ech = new JsonObject { ["configs"] = new JsonArray(new JsonObject { ["public_name"] = publicName }) };
        // An empty list, not null: null makes Caddy publish on its own as soon as the tls app has a DNS provider.
        var publication = new JsonArray();
        if (s.Tls.EchPublish)
        {
            if (!DnsProviderConfigured(s))
                ctx.Warn("The Encrypted ClientHello keys are not published: no DNS provider is configured under Settings > Caddy (ACME challenge). Browsers do not use ECH without the DNS record.");
            else
            {
                var chosen = Texts(s.Tls.EchDomains);
                var domains = (chosen.Count > 0 ? chosen : sites.Where(x => x.Host.Tls != TlsMode.None).SelectMany(x => x.Domains))
                    .Where(d => !NetUtil.TryParseIp(d.Trim('[', ']'), out _) && !NeedsInternalCa(d, s) && d != publicName)
                    .Distinct(StringComparer.Ordinal).OrderBy(d => d, StringComparer.Ordinal).ToList();
                if (domains.Count > 0)
                    publication.Add(new JsonObject
                    {
                        ["domains"] = StringArray(domains),
                        ["publishers"] = new JsonObject { ["dns"] = new JsonObject { ["provider"] = DnsChallenge(s, ctx)["provider"]!.DeepClone() } },
                    });
            }
        }
        ech["publication"] = publication;
        tls["encrypted_client_hello"] = ech;
    }

    /// <summary>The ECH public name, or null when ECH is off or cannot work (it needs TLS 1.3).</summary>
    private static string? EchPublicName(CaddySettings s) =>
        NetUtil.NormalizeDomain(s.Tls.EchPublicName) is { } n && NetUtil.IsValidDomain(n) && !IsWildcard(n) && Text(s.Tls.MaxVersion) != "tls1.2" ? n : null;

    // ------------------------------------------------------------------ internal CA

    private static JsonObject InternalCa(CaddySettings s, Ctx ctx)
    {
        // A headless service must never try to modify OS trust stores; distribute the root via GPO instead.
        var ca = new JsonObject { ["install_trust"] = false };
        var o = s.InternalCa;
        if (Text(o.Name) is { } name) ca["name"] = name;
        if (Text(o.RootCommonName) is { } root) ca["root_common_name"] = root;
        if (Text(o.IntermediateCommonName) is { } inter) ca["intermediate_common_name"] = inter;
        if (o.IntermediateLifetimeDays is int days) ca["intermediate_lifetime"] = Hours(days * 24);
        if (o.MaintenanceMinutes is int minutes && !TooOld(ctx, KeepAliveCountMinVersion, "The check interval of the internal CA")) ca["maintenance_interval"] = Minutes(minutes);
        if (o.RenewalWindowPercent is int window && !TooOld(ctx, KeepAliveCountMinVersion, "The renewal window of the internal CA")) ca["renewal_window_ratio"] = window / 100.0;
        return ca;
    }

    /// <summary>
    /// The site of the ACME server for the internal CA: a host with an internal certificate whose /acme/ paths only the
    /// allowed clients reach. Null when it is off or an enabled host has the name.
    /// </summary>
    private static Site? AcmeServerSite(List<Site> sites, Ctx ctx)
    {
        var o = ctx.Input.Settings.InternalCa;
        if (NetUtil.NormalizeDomain(o.AcmeServerHost) is not { } name || !NetUtil.IsValidDomain(name) || IsWildcard(name)) return null;
        if (sites.Any(x => x.Domains.Contains(name)))
        {
            ctx.Warn($"The ACME server of the internal CA was not started: the host '{name}' already uses its name.");
            return null;
        }
        var server = new JsonObject { ["handler"] = "acme_server", ["ca"] = "local", ["host"] = name };
        if (o.AcmeServerLifetimeHours is int hours) server["lifetime"] = Hours(hours);
        if (Texts(o.AcmeServerChallenges) is { Count: > 0 } challenges) server["challenges"] = StringArray(challenges);
        var policy = new JsonObject();
        if (NameRules(o.AcmeServerAllow) is { } allow) policy["allow"] = allow;
        if (NameRules(o.AcmeServerDeny) is { } deny) policy["deny"] = deny;
        if (o.AcmeServerWildcards) policy["allow_wildcard_names"] = true;
        if (policy.Count > 0) server["policy"] = policy;

        var routes = new JsonArray(
            new JsonObject
            {
                ["match"] = new JsonArray(new JsonObject { ["not"] = new JsonArray(new JsonObject { [ctx.IpMatcher] = new JsonObject { ["ranges"] = Clients(o.AcmeServerClients) } }) }),
                ["handle"] = new JsonArray(Forbidden()),
                ["terminal"] = true,
            },
            new JsonObject { ["match"] = new JsonArray(new JsonObject { ["path"] = new JsonArray("/acme/*") }), ["handle"] = new JsonArray(server) });
        var host = new SiteHost
        {
            Id = "cpm-acme-server", Kind = HostKind.Response, Domains = [name], Tls = TlsMode.Internal, Compression = false,
            ResponseStatus = 404, ResponseBody = "404 Not Found",
        };
        return new Site(host, [name], null) { FirstRoutes = routes };
    }

    private static JsonArray Clients(IEnumerable<string>? clients)
    {
        var valid = (clients ?? []).Select(NetUtil.NormalizeCidr).Where(c => c is not null).Select(c => c!).Distinct().ToList();
        return StringArray(valid.Count > 0 ? valid : PrivateRanges);
    }

    private static JsonObject? NameRules(IEnumerable<string>? entries)
    {
        var list = Texts(entries);
        if (list.Count == 0) return null;
        var o = new JsonObject();
        var ranges = list.Where(NetUtil.IsValidCidr).ToList();
        var domains = list.Except(ranges).ToList();
        if (domains.Count > 0) o["domains"] = StringArray(domains);
        if (ranges.Count > 0) o["ip_ranges"] = StringArray(ranges);
        return o;
    }

    // ------------------------------------------------------------------ servers

    private static void ApplyServerOptions(JsonObject srv, Ctx ctx)
    {
        var o = ctx.Input.Settings.Server;
        var sources = (o.ProxyProtocolSources ?? []).Select(NetUtil.NormalizeCidr).Where(c => c is not null).Select(c => c!).Distinct().ToList();
        if (sources.Count > 0)
        {
            // Senders outside "allow" may send the header, but their address in it is ignored (fallback policy IGNORE). The
            // "tls" placeholder makes the wrapper read the header before the TLS handshake. ParsePrefix needs a mask.
            var wrapper = new JsonObject { ["wrapper"] = "proxy_protocol", ["allow"] = StringArray(sources.Select(WithMask)) };
            if (o.ProxyProtocolTimeoutSeconds is int timeout) wrapper["timeout"] = Seconds(timeout);
            srv["listener_wrappers"] = new JsonArray(wrapper, new JsonObject { ["wrapper"] = "tls" });
        }
        if (Texts(o.ClientIpHeaders) is { Count: > 0 } headers)
        {
            if (srv["trusted_proxies"] is null) ctx.Warn("The client address headers have no effect without trusted proxies (Settings > Caddy).");
            srv["client_ip_headers"] = StringArray(headers);
        }
        if (o.ReadTimeoutSeconds is int read) srv["read_timeout"] = Seconds(read);
        if (o.ReadHeaderTimeoutSeconds is int header) srv["read_header_timeout"] = Seconds(header);
        if (o.WriteTimeoutSeconds is int write) srv["write_timeout"] = Seconds(write);
        if (o.IdleTimeoutSeconds is int idle) srv["idle_timeout"] = Seconds(idle);
        if (o.KeepAliveIntervalSeconds is int interval) srv["keepalive_interval"] = interval == 0 ? "-1s" : Seconds(interval);
        if (o.KeepAliveIdleSeconds is int probeIdle && !TooOld(ctx, KeepAliveCountMinVersion, "The TCP keep-alive idle time")) srv["keepalive_idle"] = Seconds(probeIdle);
        if (o.KeepAliveCount is int count && !TooOld(ctx, KeepAliveCountMinVersion, "The number of TCP keep-alive probes")) srv["keepalive_count"] = count;
        if (o.FullDuplex) srv["enable_full_duplex"] = true;
    }

    private static string WithMask(string cidr) => cidr.Contains('/') ? cidr : cidr + (cidr.Contains(':') ? "/128" : "/32");

    /// <summary>apps.http.metrics and the optional listener that serves nothing but /metrics.</summary>
    private static void ApplyMetrics(JsonObject httpApp, JsonObject servers, Ctx ctx)
    {
        var o = ctx.Input.Settings.Server;
        if (!o.Metrics) return;
        var metrics = new JsonObject();
        if (o.MetricsPerHost) metrics["per_host"] = true;
        if (o.MetricsExport)
        {
            if (Text(ctx.Input.Settings.Tracing.Endpoint) is null)
                ctx.Warn("The metrics are not exported: no OpenTelemetry collector is set under Settings > Caddy (Tracing).");
            else if (!TooOld(ctx, MetricsExportMinVersion, "Sending metrics to the OpenTelemetry collector")) metrics["otlp"] = true;
        }
        httpApp["metrics"] = metrics;

        if (Text(o.MetricsListen) is not { } listen) return;
        var loopback = NetUtil.IsLoopbackListen(listen, out _);
        var clients = (o.MetricsClients ?? []).Select(NetUtil.NormalizeCidr).Where(c => c is not null).Select(c => c!).Distinct().ToList();
        if (!loopback && clients.Count == 0)
        {
            ctx.Warn($"The metrics listener {listen} was not started: it is reachable from the network and no allowed clients are set.");
            return;
        }
        var routes = new JsonArray();
        if (clients.Count > 0)
            routes.Add(new JsonObject
            {
                ["match"] = new JsonArray(new JsonObject { ["not"] = new JsonArray(new JsonObject { ["remote_ip"] = new JsonObject { ["ranges"] = StringArray(clients) } }) }),
                ["handle"] = new JsonArray(Forbidden()),
                ["terminal"] = true,
            });
        routes.Add(new JsonObject
        {
            ["match"] = new JsonArray(new JsonObject { ["path"] = new JsonArray("/metrics") }),
            ["handle"] = new JsonArray(new JsonObject { ["handler"] = "metrics" }),
            ["terminal"] = true,
        });
        routes.Add(new JsonObject { ["handle"] = new JsonArray(new JsonObject { ["handler"] = "static_response", ["status_code"] = 404 }) });
        servers[MetricsServerName] = new JsonObject
        {
            ["listen"] = new JsonArray(listen),
            ["routes"] = routes,
            ["automatic_https"] = new JsonObject { ["disable"] = true },
            ["protocols"] = new JsonArray("h1"),
        };
    }

    // ------------------------------------------------------------------ request routes

    /// <summary>Tracing and the host's extra access log fields; both must run before everything that may answer.</summary>
    private static void AddFirstRoutes(JsonArray routes, Site site, Ctx ctx)
    {
        if (ctx.Input.Settings.Tracing is { Enabled: true } tracing && Text(tracing.Endpoint) is not null)
            routes.Add(new JsonObject { ["handle"] = new JsonArray(new JsonObject { ["handler"] = "tracing", ["span"] = "{http.request.method} " + site.Domains[0] }) });
        if (site.Host.AccessLog)
        {
            var handlers = new JsonArray();
            foreach (var f in site.Host.AccessLogFields ?? [])
                if (OptionsValidation.LogFieldError(f) is null)
                    handlers.Add(new JsonObject { ["handler"] = "log_append", ["key"] = f.Name.Trim(), ["value"] = EscapeLiteralBraces(f.Value.Trim()) });
            if (handlers.Count > 0) routes.Add(new JsonObject { ["handle"] = handlers });
        }
        if (site.FirstRoutes is not null)
            foreach (var r in site.FirstRoutes) routes.Add(r!.DeepClone());
    }

    // ------------------------------------------------------------------ logs

    /// <summary>Rotation settings of a log file (LogOptions); values that are not set keep the ones already there.</summary>
    private static void ApplyFileOptions(JsonObject writer, Ctx ctx, bool accessLog)
    {
        var o = ctx.Input.Settings.Logs;
        if (o.FileSizeMb is int size) writer["roll_size_mb"] = size;
        if (o.FilesKept is int keep) writer["roll_keep"] = keep;
        if (o.FileKeepDays is int days) writer["roll_keep_days"] = days;
        if (o.LocalTime) writer["roll_local_time"] = true;
        if (Text(o.Compression) is { } compression)
        {
            // roll_compression is newer than "v2.11.0"; roll_gzip (deprecated) covers gzip and none for an older Caddy.
            if (!InstalledCaddyOlderThan(ctx.Input.InstalledVersion, RollCompressionMinVersion)) writer["roll_compression"] = compression;
            else if (compression == "zstd") ctx.Warn($"Zstandard compression of rotated logs needs Caddy {RollCompressionMinVersion} or later (installed: {ctx.Input.InstalledVersion}); gzip is used.");
            else writer["roll_gzip"] = compression == "gzip";
        }
        if (accessLog && Texts(o.RollAt) is { Count: > 0 } times && !TooOld(ctx, KeepAliveCountMinVersion, "Starting new access logs at a time of day"))
            writer["roll_at"] = StringArray(times);
    }

    /// <summary>Filters that keep personal data out of access logs (LogOptions), by log field.</summary>
    private static JsonObject AccessLogFilters(LogOptions o)
    {
        var fields = new JsonObject();
        if (o.KeepIpv4Bits is not null || o.KeepIpv6Bits is not null)
        {
            JsonObject Mask() => new() { ["filter"] = "ip_mask", ["ipv4_cidr"] = o.KeepIpv4Bits ?? 32, ["ipv6_cidr"] = o.KeepIpv6Bits ?? 128 };
            foreach (var field in new[] { "request>remote_ip", "request>client_ip", "request>headers>X-Forwarded-For", "request>headers>X-Real-Ip" }) fields[field] = Mask();
        }
        if (Texts(o.RedactedQueryParameters) is { Count: > 0 } parameters)
        {
            var actions = new JsonArray();
            foreach (var p in parameters) actions.Add(new JsonObject { ["type"] = "replace", ["parameter"] = p, ["value"] = "REDACTED" });
            fields["request>uri"] = new JsonObject { ["filter"] = "query", ["actions"] = actions };
        }
        foreach (var h in Texts(o.OmittedHeaders).Select(CanonicalHeader).Distinct(StringComparer.Ordinal))
        {
            fields["request>headers>" + h] = new JsonObject { ["filter"] = "delete" };
            fields["resp_headers>" + h] = new JsonObject { ["filter"] = "delete" };
        }
        return fields;
    }

    /// <summary>"x-api-key" → "X-Api-Key": log fields carry Go's canonical header names and filters match them exactly.</summary>
    internal static string CanonicalHeader(string name) =>
        string.Join('-', name.Trim().Split('-').Select(p => p.Length == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant()));

    /// <summary>Copies of the access and process logs for a log server. Lines that cannot be delivered are dropped by Caddy.</summary>
    private static void AddForwardedLogs(JsonObject logs, bool anyAccessLog, Ctx ctx)
    {
        var o = ctx.Input.Settings.Logs;
        if (Text(o.ForwardTo) is not { } address) return;
        // soft_start: a log server that is down must not keep Caddy from starting or loading a configuration.
        JsonObject Writer() => new() { ["output"] = "net", ["address"] = address, ["dial_timeout"] = "5s", ["soft_start"] = true };
        JsonObject Encoder(JsonObject inner)
        {
            if (o.ForwardFields is not { Count: > 0 } map) return inner;
            var fields = new JsonObject();
            foreach (var (k, v) in map.OrderBy(x => x.Key, StringComparer.Ordinal)) fields[k.Trim()] = v?.Trim() ?? "";
            return new JsonObject { ["format"] = "append", ["wrap"] = inner, ["fields"] = fields };
        }
        if (o.ForwardAccessLogs)
        {
            if (!anyAccessLog) ctx.Warn("No access logs are forwarded: no host writes an access log.");
            else
                logs[ForwardAccessLogName] = new JsonObject
                {
                    ["writer"] = Writer(), ["encoder"] = Encoder(AccessLogEncoder(ctx.Input.Settings, ctx)), ["level"] = "INFO",
                    // Only hosts with an access log; the base logger also carries the statistics entries of all others.
                    ["include"] = StringArray(ctx.AccessLoggers.Select(l => "http.log.access." + l)),
                };
        }
        if (o.ForwardProcessLog)
            logs[ForwardProcessLogName] = new JsonObject
            {
                ["writer"] = Writer(), ["encoder"] = Encoder(new JsonObject { ["format"] = "json" }), ["level"] = logs["default"]!["level"]!.DeepClone(),
                ["exclude"] = new JsonArray(AdminApiLogger, "http.log.access"),
            };
    }

    // ------------------------------------------------------------------ environment

    /// <summary>
    /// Environment variables Caddy's OpenTelemetry exporters read (Caddy has no configuration fields for them).
    /// https://opentelemetry.io/docs/specs/otel/configuration/sdk-environment-variables/
    /// </summary>
    public static Dictionary<string, string> TelemetryEnvironment(CaddySettings s, string? headers)
    {
        var env = new Dictionary<string, string>();
        var t = s.Tracing;
        if (s.Mode != ConfigMode.Managed || Text(t.Endpoint) is not { } endpoint || !(t.Enabled || s.Server is { Metrics: true, MetricsExport: true })) return env;
        env["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint;
        env["OTEL_EXPORTER_OTLP_PROTOCOL"] = Text(t.Protocol) ?? "http/protobuf";
        env["OTEL_SERVICE_NAME"] = Text(t.ServiceName) ?? "caddy";
        if (Text(headers) is { } h) env["OTEL_EXPORTER_OTLP_HEADERS"] = h;
        if (t.SamplePercent is int percent)
        {
            env["OTEL_TRACES_SAMPLER"] = "parentbased_traceidratio";
            env["OTEL_TRACES_SAMPLER_ARG"] = (percent / 100.0).ToString(CultureInfo.InvariantCulture);
        }
        return env;
    }
}
