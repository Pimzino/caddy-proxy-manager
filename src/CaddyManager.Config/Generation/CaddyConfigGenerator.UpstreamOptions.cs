using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using CaddyManager.Config.Validation;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Generation;

/// <summary>
/// The optional details of reverse_proxy handlers: ProxyBalancing, PassiveHealthCheck, the additional HealthCheck fields and
/// UpstreamOptions. Nothing here changes the configuration of a host that sets none of them (ProxyOptionsUnsetTests).
/// https://caddyserver.com/docs/json/apps/http/servers/routes/handle/reverse_proxy/
/// </summary>
public static partial class CaddyConfigGenerator
{
    /// <summary>First Caddy release that retries on responses (retry_match with an expression on the response) and has stream_buffer_size.</summary>
    public const string ResponseRetryMinVersion = "v2.11.3";
    /// <summary>Methods ProxyBalancing.RetryMethods may add to GET: idempotent ones only (RFC 9110 §9.2.2).</summary>
    public static readonly string[] RetryableMethods = ["HEAD", "OPTIONS", "PUT", "DELETE"];

    /// <summary>
    /// The load_balancing object, or null when Caddy's defaults do (one upstream, round robin). Locations use the host's
    /// policy and retries with their own upstreams' weights.
    /// </summary>
    private static JsonObject? LoadBalancing(List<Upstream> upstreams, bool dynamic, SiteHost h, bool passiveApplies, string label, Ctx ctx)
    {
        var b = h.Balancing;
        var several = upstreams.Count > 1 || dynamic;
        var retries = b?.Retries;
        // Passive checks count every attempt: with unlimited retries one request that makes backends drop the connection
        // would mark them all down.
        if (passiveApplies && h.PassiveHealthCheck is { Enabled: true } && several) retries ??= 1;
        var tryDuration = b?.TryDurationSeconds ?? (several ? 5 : null);
        if (!several && h.LoadBalancing == LoadBalancingPolicy.RoundRobin && b is not { Retries: > 0 } and not { TryDurationSeconds: > 0 }) return null;

        var policy = new JsonObject { ["policy"] = PolicyName(h.LoadBalancing) };
        switch (h.LoadBalancing)
        {
            case LoadBalancingPolicy.RandomChoose when b?.RandomChoose is int n:
                policy["choose"] = n;
                break;
            case LoadBalancingPolicy.WeightedRoundRobin when dynamic:
                ctx.Warn($"Host '{label}': weights do not apply to upstreams found in DNS; round robin is used for them.");
                policy["policy"] = PolicyName(LoadBalancingPolicy.RoundRobin);
                break;
            case LoadBalancingPolicy.WeightedRoundRobin:
                // Caddy refuses weights that are all 0 (possible here when the others were skipped).
                var weights = upstreams.Select(u => u.Weight ?? 1).ToList();
                policy["weights"] = new JsonArray(weights.Select(w => (JsonNode)(weights.Sum() > 0 ? w : 1)).ToArray());
                break;
            // Caddy rejects the whole configuration without the name (the API asks for it).
            case LoadBalancingPolicy.Header or LoadBalancingPolicy.Query when string.IsNullOrWhiteSpace(b?.HashKey):
                ctx.Warn($"Host '{label}': the load balancing policy has no header or parameter name; round robin is used.");
                policy["policy"] = PolicyName(LoadBalancingPolicy.RoundRobin);
                break;
            case LoadBalancingPolicy.Header or LoadBalancingPolicy.Query:
                policy[h.LoadBalancing == LoadBalancingPolicy.Header ? "field" : "key"] = b!.HashKey;
                break;
            case LoadBalancingPolicy.Cookie:
                if (!string.IsNullOrWhiteSpace(b?.CookieName)) policy["name"] = b.CookieName;
                if (b?.CookieMaxAgeSeconds is int age) policy["max_age"] = Secs(age);
                if (b?.CookieSecretProtected is { Length: > 0 } secret)
                {
                    if (ctx.Input.HostSecrets.TryGetValue(secret, out var key)) policy["secret"] = key;
                    else ctx.Warn($"Host '{label}': the secret of the sticky cookie could not be decrypted (database restored from another server?). Enter it again; until then the cookie is not protected.");
                }
                break;
        }
        if (policy["policy"]!.GetValue<string>() is "header" or "query" or "cookie" && b?.Fallback is { } fallback)
            policy["fallback"] = new JsonObject { ["policy"] = PolicyName(fallback) };

        var lb = new JsonObject { ["selection_policy"] = policy };
        if (tryDuration > 0) lb["try_duration"] = Secs(tryDuration.Value);
        if (retries > 0) lb["retries"] = retries;
        if (b?.TryIntervalMs is int interval) lb["try_interval"] = Millis(interval);
        if (b is not null && RetryMatch(b, label, ctx) is { } match) lb["retry_match"] = match;
        return lb;
    }

    /// <summary>
    /// retry_match. Any entry replaces Caddy's rule "retry GET after a broken connection", so that rule is written first.
    /// Entries with an expression on the response are evaluated for responses only.
    /// </summary>
    private static JsonArray? RetryMatch(ProxyBalancing b, string label, Ctx ctx)
    {
        var methods = new[] { "GET" }.Concat(b.RetryMethods.Select(m => m.Trim().ToUpperInvariant()).Where(RetryableMethods.Contains)).Distinct().ToList();
        var statuses = b.RetryStatuses.Distinct().Order().ToList();
        if (statuses.Count > 0 && InstalledCaddyOlderThan(ctx.Input.InstalledVersion, ResponseRetryMinVersion))
        {
            ctx.Warn($"Host '{label}': retrying on a status code needs Caddy {ResponseRetryMinVersion} or later (installed: {ctx.Input.InstalledVersion}); it was not applied.");
            statuses = [];
        }
        if (methods.Count == 1 && statuses.Count == 0) return null;
        var sets = new JsonArray(new JsonObject { ["method"] = StringArray(methods) });
        if (statuses.Count > 0)
            sets.Add(new JsonObject
            {
                ["method"] = StringArray(methods),
                ["expression"] = $"{{http.reverse_proxy.status_code}} in [{string.Join(", ", statuses)}]",
            });
        return sets;
    }

    private static void ApplyHealthCheckDetails(JsonObject active, HealthCheck hc, List<Upstream> upstreams, string label, Ctx ctx)
    {
        if (!string.IsNullOrWhiteSpace(hc.Method)) active["method"] = hc.Method.Trim().ToUpperInvariant();
        if (hc.Port is int port)
        {
            if (upstreams.Select(u => ctx.Input.EndpointGuard?.Check(u.Host, port)).FirstOrDefault(p => p is not null) is { } problem)
                ctx.Warn($"Host '{label}': the health check port was ignored: {problem}");
            else active["port"] = port;
        }
        foreach (var header in hc.Headers ?? [])
        {
            if (!NetUtil.IsValidHeaderName(header.Name)) continue;
            if (active["headers"] is not JsonObject headers) active["headers"] = headers = new JsonObject();
            // The Host the manager sends is keyed "Host"; Caddy compares the canonical spelling.
            headers[header.Name.Equals("Host", StringComparison.OrdinalIgnoreCase) ? "Host" : header.Name] = new JsonArray(header.Value);
        }
        if (!string.IsNullOrEmpty(hc.Body)) active["body"] = hc.Body;
        if (!string.IsNullOrEmpty(hc.ExpectBody)) active["expect_body"] = hc.ExpectBody;
        if (hc.MaxSizeKb is int size) active["max_size"] = size * 1024L;
        if (hc.FollowRedirects) active["follow_redirects"] = true;
        if (hc.Passes is int passes) active["passes"] = passes;
        if (hc.Fails is int fails) active["fails"] = fails;
    }

    private static JsonObject PassiveChecks(PassiveHealthCheck p)
    {
        var passive = new JsonObject { ["fail_duration"] = Secs(Math.Max(1, p.FailDurationSeconds)), ["max_fails"] = Math.Max(1, p.MaxFails) };
        if (p.UnhealthyStatus is { Count: > 0 } codes) passive["unhealthy_status"] = new JsonArray(codes.Distinct().Order().Select(c => (JsonNode)c).ToArray());
        if (p.UnhealthyLatencyMs is int latency) passive["unhealthy_latency"] = Millis(latency);
        if (p.MaxRequests is int max) passive["unhealthy_request_count"] = max;
        return passive;
    }

    /// <summary>
    /// The options with everything left out that may not be used on this server right now: DNS upstreams without a valid
    /// name or with a protected target, a forward proxy that is the Caddy admin API.
    /// </summary>
    private static UpstreamOptions? UsableOptions(UpstreamOptions? o, string label, Ctx ctx)
    {
        if (o?.DnsSources().Select(d => DynamicNameError(d) ?? (d.Kind == DynamicUpstreamKind.A ? ctx.Input.EndpointGuard?.Check(d.Name, d.Port) : null))
                .FirstOrDefault(p => p is not null) is { } problem)
        {
            ctx.Warn($"{label}: the upstreams from DNS were ignored: {problem}");
            o = Copy(o);
            o.Dynamic = null;
        }
        if (o is { ForwardProxy: ForwardProxyMode.Url } && (ForwardProxyUrlError(o.ForwardProxyUrl) ?? CheckForwardProxy(o.ForwardProxyUrl!, ctx.Input.EndpointGuard)) is { } proxyProblem)
        {
            // Without the proxy the upstream may be reached directly, which the host's settings rule out: do not serve it.
            ctx.Warn($"{label}: the forward proxy cannot be used: {proxyProblem} The upstreams are not contacted.");
            o = Copy(o);
            o.ForwardProxyUrl = "http://127.0.0.1:0";
            o.ForwardProxyPasswordProtected = null;
        }
        return o;

        static UpstreamOptions Copy(UpstreamOptions source)
        {
            var copy = System.Text.Json.JsonSerializer.Deserialize<UpstreamOptions>(System.Text.Json.JsonSerializer.Serialize(source))!;
            copy.ForwardProxyPasswordProtected = source.ForwardProxyPasswordProtected; // not serialised
            return copy;
        }
    }

    private static void ApplyUpstreamOptions(JsonObject rp, UpstreamOptions o, bool https, bool insecure, string label, Ctx ctx)
    {
        // ---- transport
        var t = rp["transport"] as JsonObject ?? new JsonObject { ["protocol"] = "http" };
        var before = t.Count;
        switch (o.HttpVersion)
        {
            case UpstreamHttpVersion.Http1: t["versions"] = new JsonArray("1.1"); break;
            case UpstreamHttpVersion.H2c when !https: t["versions"] = new JsonArray("h2c", "2"); break;
            case UpstreamHttpVersion.Http3 when https: t["versions"] = new JsonArray("3"); break;
        }
        if (o.DialTimeoutSeconds is int dial) t["dial_timeout"] = Secs(dial);
        if (o.ResponseHeaderTimeoutSeconds is int response) t["response_header_timeout"] = Secs(response);
        if (o.ReadTimeoutSeconds is int read) t["read_timeout"] = Secs(read);
        if (o.WriteTimeoutSeconds is int write) t["write_timeout"] = Secs(write);
        if (o.ExpectContinueTimeoutSeconds is int expect) t["expect_continue_timeout"] = Secs(expect);
        if (o.DialFallbackDelayMs is int fallbackDelay) t["dial_fallback_delay"] = fallbackDelay < 0 ? -1 : Millis(fallbackDelay);
        if (o.ReadBufferKb is int readBuffer) t["read_buffer_size"] = readBuffer * 1024;
        if (o.WriteBufferKb is int writeBuffer) t["write_buffer_size"] = writeBuffer * 1024;
        var keepAlive = new JsonObject();
        if (o.KeepAliveProbeSeconds is int probe) keepAlive["probe_interval"] = probe < 0 ? -1 : Secs(probe);
        if (o.MaxIdleConns is int maxIdleAll) keepAlive["max_idle_conns"] = maxIdleAll;
        if (o.DisableKeepAlive) keepAlive["enabled"] = false;
        if (o.KeepAliveIdleSeconds is int idle) keepAlive["idle_timeout"] = Secs(idle);
        if (o.MaxIdleConnsPerHost is int maxIdle) keepAlive["max_idle_conns_per_host"] = maxIdle;
        if (keepAlive.Count > 0) t["keep_alive"] = keepAlive;
        if (o.MaxConnsPerHost is int maxConns) t["max_conns_per_host"] = maxConns;
        if (o.MaxResponseHeaderKb is int headerKb) t["max_response_header_size"] = headerKb * 1024L;
        if (o.DisableCompression) t["compression"] = false;
        if (o.ProxyProtocol != UpstreamProxyProtocol.None) t["proxy_protocol"] = o.ProxyProtocol == UpstreamProxyProtocol.V1 ? "v1" : "v2";
        if (!string.IsNullOrWhiteSpace(o.LocalAddress)) t["local_address"] = o.LocalAddress.Contains(':') ? $"[{o.LocalAddress}]" : o.LocalAddress;
        var resolvers = (o.Resolvers ?? []).Select(ResolverAddress).OfType<string>().Distinct().ToList();
        if (resolvers.Count > 0) t["resolver"] = new JsonObject { ["addresses"] = StringArray(resolvers) };
        switch (o.ForwardProxy)
        {
            case ForwardProxyMode.None:
                t["network_proxy"] = new JsonObject { ["from"] = "none" };
                break;
            case ForwardProxyMode.Url:
                t["network_proxy"] = new JsonObject { ["from"] = "url", ["url"] = ForwardProxyWithPassword(o, label, ctx) };
                break;
        }
        if (https && t["tls"] is JsonObject tls)
        {
            if (!insecure && CaCertificates(o.TrustedCaPem, out _) is { Count: > 0 } roots)
                tls["ca"] = new JsonObject { ["provider"] = "inline", ["trusted_ca_certs"] = StringArray(roots) };
            if (!string.IsNullOrWhiteSpace(o.ServerName)) tls["server_name"] = o.ServerName;
            // Dialled by address: without a name the certificate would be checked against the IP address.
            else if (!insecure && o.Dynamic is { Kind: DynamicUpstreamKind.A } a && o.DnsSources().All(d => d.Kind == a.Kind && d.Name == a.Name)) tls["server_name"] = a.Name;
            if (o.PlainHttpPorts is { Count: > 0 } plain)
                tls["except_ports"] = StringArray(plain.Distinct().Order().Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (o.TlsCurves is { Count: > 0 } curves) tls["curves"] = StringArray(curves);
            if (o.TlsHandshakeTimeoutSeconds is int handshake) tls["handshake_timeout"] = Secs(handshake);
            if (o.Renegotiation != UpstreamRenegotiation.Never) tls["renegotiation"] = o.Renegotiation == UpstreamRenegotiation.Once ? "once" : "freely";
            if (NetUtil.NormalizeDomain(o.ClientCertificateName) is { } clientName && string.IsNullOrWhiteSpace(o.ClientCertificateId))
            {
                if (ctx.ManagedClientNames.Contains(clientName)) tls["client_certificate_automate"] = clientName;
                else ctx.Warn($"Host '{label}': no client certificate is obtained for '{clientName}', because the host with this name has its own certificate or gets it on demand. Choose the certificate under Client certificate, or another name.");
            }
            if (!string.IsNullOrWhiteSpace(o.ClientCertificateId))
            {
                // A missing file would make Caddy reject the whole configuration; without the certificate the upstream refuses.
                if (!ctx.Certificates.TryGetValue(o.ClientCertificateId, out var cert) || ctx.Input.UnavailableCertificateIds.Contains(cert.Id))
                    ctx.Warn($"Host '{label}': the client certificate for the upstreams {(cert is null ? "no longer exists" : $"'{cert.Name}' has missing or unreadable files ({cert.CertPath})")}; upstreams that ask for one will refuse the connection.");
                else
                {
                    tls["client_certificate_file"] = cert.CertPath;
                    tls["client_certificate_key_file"] = cert.KeyPath;
                }
            }
        }
        if (t.Count > before) rp["transport"] = t;

        // ---- streaming
        if (o.FlushIntervalMs is int flush) rp["flush_interval"] = flush < 0 ? -1 : Millis(flush);
        // With HTTP/3 enabled every proxy buffers a few KB (Http3RequestBufferBytes, see ReverseProxy); never less than that.
        if (o.RequestBuffersKb is int request) rp["request_buffers"] = Math.Max(request * 1024L, ctx.Input.Settings.EnableHttp3 ? Http3RequestBufferBytes : 0);
        if (o.ResponseBuffersKb is int buffers) rp["response_buffers"] = buffers * 1024L;
        if (o.StreamTimeoutSeconds is int streamTimeout) rp["stream_timeout"] = Secs(streamTimeout);
        if (o.StreamCloseDelaySeconds is int closeDelay) rp["stream_close_delay"] = Secs(closeDelay);
        if (o.StreamBufferKb is int streamBuffer)
        {
            if (InstalledCaddyOlderThan(ctx.Input.InstalledVersion, ResponseRetryMinVersion))
                ctx.Warn($"Host '{label}': the WebSocket buffer size needs Caddy {ResponseRetryMinVersion} or later (installed: {ctx.Input.InstalledVersion}); it was not applied.");
            else rp["stream_buffer_size"] = streamBuffer * 1024;
        }

        // ---- rewrite, DNS upstreams
        var rewrite = new JsonObject();
        if (!string.IsNullOrWhiteSpace(o.RewriteMethod)) rewrite["method"] = o.RewriteMethod.Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(o.RewriteUri)) rewrite["uri"] = o.RewriteUri.Trim();
        if (rewrite.Count > 0) rp["rewrite"] = rewrite;
        if (o.VerboseLogs) rp["verbose_logs"] = true;
        var sources = o.DnsSources().Select(Source).ToList();
        if (sources.Count > 0)
            rp["dynamic_upstreams"] = sources.Count == 1 ? sources[0] : new JsonObject { ["source"] = "multi", ["sources"] = new JsonArray(sources.ToArray<JsonNode?>()) };

        JsonObject Source(DynamicUpstreams d)
        {
            var source = new JsonObject { ["source"] = d.Kind == DynamicUpstreamKind.A ? "a" : "srv", ["name"] = d.Name };
            if (d.Kind == DynamicUpstreamKind.A)
            {
                source["port"] = d.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (d.IpVersion != DynamicUpstreamIpVersion.Any)
                    source["versions"] = new JsonObject { ["ipv4"] = d.IpVersion == DynamicUpstreamIpVersion.V4, ["ipv6"] = d.IpVersion == DynamicUpstreamIpVersion.V6 };
            }
            else if (d.GracePeriodSeconds is int grace) source["grace_period"] = Secs(grace);
            if (d.RefreshSeconds is int refresh) source["refresh"] = Secs(refresh);
            if (resolvers.Count > 0) source["resolver"] = new JsonObject { ["addresses"] = StringArray(resolvers) };
            return source;
        }
    }

    private static string ForwardProxyWithPassword(UpstreamOptions o, string label, Ctx ctx)
    {
        var url = o.ForwardProxyUrl!.Trim();
        if (string.IsNullOrEmpty(o.ForwardProxyPasswordProtected)) return url;
        if (!ctx.Input.HostSecrets.TryGetValue(o.ForwardProxyPasswordProtected, out var password))
        {
            ctx.Warn($"Host '{label}': the password of the forward proxy could not be decrypted (database restored from another server?). Enter it again.");
            return url;
        }
        var u = new Uri(url);
        // Braces would be read as Caddy placeholders; EscapeDataString encodes them.
        return $"{u.Scheme}://{u.UserInfo}:{Uri.EscapeDataString(password)}@{u.Authority[(u.Authority.LastIndexOf('@') + 1)..]}";
    }

    private static string Secs(int v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture) + "s";
    private static string Millis(int v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture) + "ms";

    // ------------------------------------------------------------------ checks shared with ModelValidation

    /// <summary>Why the forward proxy URL cannot be used, or null.</summary>
    public static string? ForwardProxyUrlError(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "Enter the proxy as a URL, for example http://proxy.corp.local:8080.";
        if (url.Contains('{') || url.Contains('}')) return "Placeholders are not allowed in the proxy URL.";
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https" or "socks5") || !NetUtil.IsValidHost(u.Host.Trim('[', ']')))
            return "Enter the proxy as a URL that starts with http://, https:// or socks5://, for example http://proxy.corp.local:8080.";
        if (u.UserInfo.Contains(':')) return "Enter the password in its own field, not in the URL.";
        if (u.AbsolutePath is not ("" or "/") || u.Query.Length > 0 || u.Fragment.Length > 0) return "The proxy URL may only have a scheme, a host and a port.";
        return null;
    }

    /// <summary>The guard's objection to a valid forward proxy URL (Caddy's admin API as a proxy), or null.</summary>
    internal static string? CheckForwardProxy(string url, LocalEndpointGuard? guard)
    {
        var u = new Uri(url.Trim());
        return guard?.Check(u.Host.Trim('[', ']'), u.Port > 0 ? u.Port : 1080);
    }

    public static string? DynamicNameError(DynamicUpstreams d)
    {
        var name = d.Name?.Trim() ?? "";
        if (name.Length == 0) return "Enter the DNS name to look up.";
        if (d.Kind == DynamicUpstreamKind.A)
            return NetUtil.IsValidHost(name) && !NetUtil.TryParseIp(name, out _) ? null : $"'{name}' is not a valid DNS name.";
        // SRV owner names have labels that start with an underscore.
        return name.Split('.') is { Length: >= 3 } labels && labels[0].StartsWith('_') && labels[1].StartsWith('_')
               && labels.Take(2).All(l => l.Length > 1 && l[1..].All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) && NetUtil.IsValidHost(string.Join('.', labels.Skip(2)))
            ? null
            : $"'{name}' is not an SRV record name (_service._protocol.name, for example _http._tcp.app.corp.local).";
    }

    /// <summary>"10.0.0.10" / "[fd00::1]:5353" → address with port, or null.</summary>
    public static string? ResolverAddress(string? value)
    {
        var v = value?.Trim() ?? "";
        if (NetUtil.TryParseIp(v.Trim('[', ']'), out var bare)) return NetUtil.HostPort(bare.ToString(), 53);
        var colon = v.LastIndexOf(':');
        return colon > 0 && int.TryParse(v[(colon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port)
               && NetUtil.IsValidPort(port) && NetUtil.TryParseIp(v[..colon].Trim('[', ']'), out var ip)
            ? NetUtil.HostPort(ip.ToString(), port)
            : null;
    }

    /// <summary>The certificates of a PEM text as base64 DER; null with an error when it holds none or something else.</summary>
    public static List<string>? CaCertificates(string? pem, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(pem)) return null;
        if (pem.Contains("PRIVATE KEY", StringComparison.Ordinal))
        {
            error = "This contains a private key. Paste only the CA certificate (-----BEGIN CERTIFICATE-----).";
            return null;
        }
        try
        {
            var certs = new X509Certificate2Collection();
            certs.ImportFromPem(pem);
            if (certs.Count > 0) return certs.Select(c => Convert.ToBase64String(c.RawData)).Distinct().ToList();
        }
        catch (CryptographicException)
        {
        }
        error = "Paste one or more CA certificates in PEM form (-----BEGIN CERTIFICATE-----).";
        return null;
    }
}
