using CaddyManager.Config.Generation;
using CaddyManager.Core;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Validation;

public static partial class ModelValidation
{
    private static string? NullIfBlank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

    /// <summary>Same content as a new object: nothing is set, so nothing is stored.</summary>
    private static bool IsDefault<T>(T value) where T : new() =>
        System.Text.Json.JsonSerializer.Serialize(value) == System.Text.Json.JsonSerializer.Serialize(new T());

    private static void NormalizeProxyOptions(SiteHost h)
    {
        if (h.Kind != HostKind.Proxy) (h.Balancing, h.PassiveHealthCheck, h.UpstreamOptions) = (null, null, null);
        var hc = h.HealthCheck;
        hc.Method = NullIfBlank(hc.Method)?.ToUpperInvariant();
        hc.Body = string.IsNullOrEmpty(hc.Body) ? null : hc.Body;
        hc.ExpectBody = string.IsNullOrEmpty(hc.ExpectBody) ? null : hc.ExpectBody;
        hc.Headers ??= new();
        foreach (var op in hc.Headers) { op.Action = HeaderAction.Set; op.Name = (op.Name ?? "").Trim(); op.Value ??= ""; }

        if (h.Balancing is { } b)
        {
            b.HashKey = h.LoadBalancing is LoadBalancingPolicy.Header or LoadBalancingPolicy.Query ? NullIfBlank(b.HashKey) : null;
            b.CookieName = h.LoadBalancing == LoadBalancingPolicy.Cookie ? NullIfBlank(b.CookieName) : null;
            if (h.LoadBalancing != LoadBalancingPolicy.Cookie) b.CookieMaxAgeSeconds = null;
            if (h.LoadBalancing != LoadBalancingPolicy.RandomChoose) b.RandomChoose = null;
            if (h.LoadBalancing is not (LoadBalancingPolicy.Header or LoadBalancingPolicy.Query or LoadBalancingPolicy.Cookie)) b.Fallback = null;
            b.RetryMethods = (b.RetryMethods ?? []).Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim().ToUpperInvariant()).Where(m => m != "GET").Distinct().ToList();
            b.RetryStatuses = (b.RetryStatuses ?? []).Distinct().Order().ToList();
            if (IsDefault(b)) h.Balancing = null;
        }
        if (h.PassiveHealthCheck is { } p)
        {
            p.UnhealthyStatus = (p.UnhealthyStatus ?? []).Distinct().Order().ToList();
            if (IsDefault(p)) h.PassiveHealthCheck = null;
        }
        h.UpstreamOptions = Normalized(h.UpstreamOptions);
        foreach (var l in h.Locations) l.UpstreamOptions = Normalized(l.UpstreamOptions);
    }

    private static UpstreamOptions? Normalized(UpstreamOptions? o)
    {
        if (o is null) return null;
        o.LocalAddress = NullIfBlank(o.LocalAddress)?.Trim('[', ']');
        o.Resolvers = (o.Resolvers ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).Distinct().ToList();
        o.TrustedCaPem = NullIfBlank(o.TrustedCaPem);
        o.ClientCertificateId = NullIfBlank(o.ClientCertificateId);
        o.ServerName = NullIfBlank(o.ServerName);
        o.RewriteMethod = NullIfBlank(o.RewriteMethod)?.ToUpperInvariant();
        o.RewriteUri = NullIfBlank(o.RewriteUri);
        o.ForwardProxyUrl = o.ForwardProxy == ForwardProxyMode.Url ? NullIfBlank(o.ForwardProxyUrl) : null;
        if (o.ForwardProxy != ForwardProxyMode.Url) o.ForwardProxyPassword = null;
        if (o.Dynamic is { } d)
        {
            d.Name = (d.Name ?? "").Trim().TrimEnd('.');
            if (d.Kind == DynamicUpstreamKind.A) d.GracePeriodSeconds = null;
            else (d.Port, d.IpVersion) = (new DynamicUpstreams().Port, DynamicUpstreamIpVersion.Any);
        }
        return IsDefault(o) ? null : o;
    }

    private static void ValidateProxyOptions(FieldErrors v, SiteHost h, IStore store)
    {
        void Range(string field, int? value, int min, int max, string unit = "")
        {
            if (value is int x && (x < min || x > max)) v.Add(field, $"Enter {min} to {max}{unit}, or leave empty for the default.");
        }

        // ---- load balancing
        if (!Enum.IsDefined(h.LoadBalancing)) v.Add("loadBalancing", "Choose a load balancing policy.");
        var weighted = h.LoadBalancing == LoadBalancingPolicy.WeightedRoundRobin;
        void Weights(string field, List<Upstream> ups)
        {
            for (var i = 0; i < ups.Count; i++)
                if (ups[i].Weight is < 0 or > 1000) v.Add($"{field}[{i}].weight", "Weight must be 0-1000.");
            if (weighted && ups.Count > 0 && ups.All(u => u.Weight == 0)) v.Add(field, "At least one upstream needs a weight above 0.");
        }
        Weights("upstreams", h.Upstreams);
        for (var i = 0; i < h.Locations.Count; i++) Weights($"locations[{i}].upstreams", h.Locations[i].Upstreams);
        if (h.LoadBalancing is LoadBalancingPolicy.Header or LoadBalancingPolicy.Query && h.Balancing?.HashKey is null)
            v.Add("balancing.hashKey", h.LoadBalancing == LoadBalancingPolicy.Header ? "Enter the name of the request header." : "Enter the name of the query parameter.");
        if (h.Balancing is { } b)
        {
            if (h.LoadBalancing == LoadBalancingPolicy.Header && b.HashKey is not null && !NetUtil.IsValidHeaderName(b.HashKey)) v.Add("balancing.hashKey", $"'{b.HashKey}' is not a valid header name.");
            if (b.HashKey?.Any(c => c is '{' or '}' || char.IsControl(c)) == true) v.Add("balancing.hashKey", "Placeholders and control characters are not allowed here.");
            if (b.CookieName is not null && !CaddyConfigGenerator.IsCookieName(b.CookieName)) v.Add("balancing.cookieName", $"'{b.CookieName}' is not a valid cookie name.");
            Range("balancing.cookieMaxAgeSeconds", b.CookieMaxAgeSeconds, 1, 31_536_000, " seconds");
            Range("balancing.randomChoose", b.RandomChoose, 2, 100);
            if (b.Fallback is { } f && f is not (LoadBalancingPolicy.Random or LoadBalancingPolicy.RoundRobin or LoadBalancingPolicy.LeastConn or LoadBalancingPolicy.First or LoadBalancingPolicy.IpHash))
                v.Add("balancing.fallback", "Choose Random, Round robin, Least connections, First available or Client IP hash.");
            Range("balancing.retries", b.Retries, 0, 100);
            Range("balancing.tryDurationSeconds", b.TryDurationSeconds, 0, 600, " seconds");
            Range("balancing.tryIntervalMs", b.TryIntervalMs, 1, 60_000, " milliseconds");
            foreach (var m in b.RetryMethods.Where(m => !CaddyConfigGenerator.RetryableMethods.Contains(m)))
                v.Add("balancing.retryMethods", $"'{m}' cannot be retried safely: the upstream may already have carried out the request. Allowed: {string.Join(", ", CaddyConfigGenerator.RetryableMethods)}.");
            foreach (var s in b.RetryStatuses.Where(s => s is not (429 or >= 500 and <= 599)))
                v.Add("balancing.retryStatuses", $"{s} is not allowed: only 429 and 500-599 can be retried.");
        }

        // ---- health checks
        if (h.HealthCheck.Enabled)
        {
            var hc = h.HealthCheck;
            if (hc.Method is not null && !IsMethod(hc.Method)) v.Add("healthCheck.method", $"'{hc.Method}' is not a valid HTTP method.");
            if (hc.Port is int port && !NetUtil.IsValidPort(port)) v.Add("healthCheck.port", "Port must be 1-65535.");
            ValidateHeaders(v, "healthCheck.headers", hc.Headers);
            if (hc.Body?.Length > 10_000) v.Add("healthCheck.body", "The body may have at most 10,000 characters.");
            if (hc.ExpectBody?.Length > 1_000) v.Add("healthCheck.expectBody", "The expression may have at most 1,000 characters.");
            Range("healthCheck.maxSizeKb", hc.MaxSizeKb, 1, 102_400, " KiB");
            Range("healthCheck.passes", hc.Passes, 1, 100);
            Range("healthCheck.fails", hc.Fails, 1, 100);
            if (h.UpstreamOptions?.Dynamic is not null) v.Add("healthCheck.enabled", "Caddy does not run active health checks for upstreams found in DNS. Turn off the check, or list the upstreams.");
            if (h.UpstreamOptions is { ProxyProtocol: not UpstreamProxyProtocol.None })
                v.Add("healthCheck.enabled", "The active health check always fails with the PROXY protocol, because Caddy has no client address to send with it. Turn off one of them, or use passive health checks.");
        }
        if (h.PassiveHealthCheck is { Enabled: true } p)
        {
            if (p.FailDurationSeconds is < 1 or > 86_400) v.Add("passiveHealthCheck.failDurationSeconds", "Enter 1 to 86400 seconds.");
            if (p.MaxFails is < 1 or > 10_000) v.Add("passiveHealthCheck.maxFails", "Enter 1 to 10000.");
            if (p.UnhealthyStatus.Any(s => s is not ((>= 1 and <= 5) or (>= 100 and <= 599)))) v.Add("passiveHealthCheck.unhealthyStatus", "Use status codes 100-599, or a class 1-5 (5 = any 5xx).");
            Range("passiveHealthCheck.unhealthyLatencyMs", p.UnhealthyLatencyMs, 1, 3_600_000, " milliseconds");
            Range("passiveHealthCheck.maxRequests", p.MaxRequests, 1, 1_000_000);
        }

        // ---- upstream options
        ValidateUpstreamOptions(h.UpstreamOptions, "upstreamOptions", h.Upstreams, h.UpstreamTlsInsecure);
        for (var i = 0; i < h.Locations.Count; i++)
            ValidateUpstreamOptions(h.Locations[i].UpstreamOptions, $"locations[{i}].upstreamOptions", h.Locations[i].Upstreams, h.Locations[i].UpstreamTlsInsecure);

        void ValidateUpstreamOptions(UpstreamOptions? o, string f, List<Upstream> upstreams, bool insecure)
        {
            if (o is null) return;
            var https = o.Dynamic is { } dyn ? dyn.Scheme == UpstreamScheme.Https : upstreams.Any(u => u.Scheme == UpstreamScheme.Https);
            if (o.Dynamic is { } d)
            {
                if (CaddyConfigGenerator.DynamicNameError(d) is { } nameError) v.Add(f + ".dynamic.name", nameError);
                if (d.Kind == DynamicUpstreamKind.A && !NetUtil.IsValidPort(d.Port)) v.Add(f + ".dynamic.port", "Port must be 1-65535.");
                Range(f + ".dynamic.refreshSeconds", d.RefreshSeconds, 1, 86_400, " seconds");
                Range(f + ".dynamic.gracePeriodSeconds", d.GracePeriodSeconds, 1, 86_400, " seconds");
                if (upstreams.Any(u => u.Scheme != d.Scheme)) v.Add(f + ".dynamic.scheme", "The listed upstreams are used while the lookup fails, so they need the same scheme.");
            }

            Range(f + ".dialTimeoutSeconds", o.DialTimeoutSeconds, 1, 600, " seconds");
            Range(f + ".responseHeaderTimeoutSeconds", o.ResponseHeaderTimeoutSeconds, 1, 86_400, " seconds");
            Range(f + ".readTimeoutSeconds", o.ReadTimeoutSeconds, 1, 86_400, " seconds");
            Range(f + ".writeTimeoutSeconds", o.WriteTimeoutSeconds, 1, 86_400, " seconds");
            Range(f + ".tlsHandshakeTimeoutSeconds", o.TlsHandshakeTimeoutSeconds, 1, 600, " seconds");
            Range(f + ".keepAliveIdleSeconds", o.KeepAliveIdleSeconds, 1, 86_400, " seconds");
            Range(f + ".maxIdleConnsPerHost", o.MaxIdleConnsPerHost, 1, 100_000);
            Range(f + ".maxConnsPerHost", o.MaxConnsPerHost, 1, 100_000);
            Range(f + ".maxResponseHeaderKb", o.MaxResponseHeaderKb, 1, 102_400, " KiB");
            if (o.LocalAddress is not null && !NetUtil.TryParseIp(o.LocalAddress, out _)) v.Add(f + ".localAddress", $"'{o.LocalAddress}' is not an IP address.");
            for (var i = 0; i < o.Resolvers.Count; i++)
                if (CaddyConfigGenerator.ResolverAddress(o.Resolvers[i]) is null) v.Add(f + ".resolvers", $"'{o.Resolvers[i]}' is not a DNS server address. Enter an IP address, optionally with a port (10.0.0.10:53).");

            if (o.HttpVersion == UpstreamHttpVersion.H2c && https) v.Add(f + ".httpVersion", "HTTP/2 without TLS (h2c) needs http upstreams. With https, HTTP/2 is used automatically.");
            if (o.HttpVersion == UpstreamHttpVersion.Http3)
            {
                if (!https) v.Add(f + ".httpVersion", "HTTP/3 needs https upstreams.");
                // http3.Transport has none of these (httptransport.go NewTransport, v2.11.9): Caddy would ignore them silently.
                if (o.DialTimeoutSeconds is not null || o.ResponseHeaderTimeoutSeconds is not null || o.ReadTimeoutSeconds is not null || o.WriteTimeoutSeconds is not null
                    || o.TlsHandshakeTimeoutSeconds is not null || o.DisableKeepAlive || o.KeepAliveIdleSeconds is not null || o.MaxIdleConnsPerHost is not null
                    || o.MaxConnsPerHost is not null || o.MaxResponseHeaderKb is not null || o.LocalAddress is not null || o.Resolvers.Count > 0 && o.Dynamic is null
                    || o.ProxyProtocol != UpstreamProxyProtocol.None || o.ForwardProxy == ForwardProxyMode.Url)
                    v.Add(f + ".httpVersion", "With HTTP/3, Caddy ignores the timeouts, connection limits, keep-alive, source address, DNS servers, PROXY protocol and forward proxy below. Remove them, or choose another version.");
            }
            if (h.UpstreamNtlm && (o.HttpVersion is UpstreamHttpVersion.H2c or UpstreamHttpVersion.Http3 || o.DisableKeepAlive))
                v.Add(f + ".httpVersion", "Windows authentication (NTLM) needs lasting HTTP/1.1 connections: choose Automatic or HTTP/1.1 and leave keep-alive on.");
            if (o.ProxyProtocol != UpstreamProxyProtocol.None && o.ForwardProxy == ForwardProxyMode.Url)
                v.Add(f + ".proxyProtocol", "The PROXY protocol header would go to the forward proxy, not to the upstream. Use only one of them.");

            if (o.TrustedCaPem is not null)
            {
                if (o.TrustedCaPem.Length > 200_000) v.Add(f + ".trustedCaPem", "At most 200,000 characters.");
                else if (CaddyConfigGenerator.CaCertificates(o.TrustedCaPem, out var pemError) is null) v.Add(f + ".trustedCaPem", pemError!);
                else if (insecure) v.Add(f + ".trustedCaPem", "A trusted CA has no effect while the certificate check is skipped. Turn off 'Skip upstream certificate verification'.");
            }
            if (o.ClientCertificateId is not null && store.Col<Certificate>().FindById(o.ClientCertificateId) is null) v.Add(f + ".clientCertificateId", "The selected certificate does not exist.");
            if (o.ServerName is not null && !(NetUtil.IsValidHost(o.ServerName) || (o.ServerName.Contains('{') && !o.ServerName.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))))
                v.Add(f + ".serverName", $"'{o.ServerName}' is not a valid host name.");
            if (o.ForwardProxy == ForwardProxyMode.Url && CaddyConfigGenerator.ForwardProxyUrlError(o.ForwardProxyUrl) is { } proxyError) v.Add(f + ".forwardProxyUrl", proxyError);
            else if (!string.IsNullOrEmpty(o.ForwardProxyPassword) && string.IsNullOrEmpty(new Uri(o.ForwardProxyUrl!).UserInfo))
                v.Add(f + ".forwardProxyUrl", "A password needs a user name: http://user@proxy.corp.local:8080.");

            Range(f + ".flushIntervalMs", o.FlushIntervalMs, -1, 60_000, " milliseconds (-1 = at once)");
            Range(f + ".requestBuffersKb", o.RequestBuffersKb, 1, 1_048_576, " KiB");
            Range(f + ".responseBuffersKb", o.ResponseBuffersKb, 1, 1_048_576, " KiB");
            Range(f + ".streamTimeoutSeconds", o.StreamTimeoutSeconds, 1, 2_592_000, " seconds");
            Range(f + ".streamCloseDelaySeconds", o.StreamCloseDelaySeconds, 1, 2_592_000, " seconds");
            Range(f + ".streamBufferKb", o.StreamBufferKb, 1, 16_384, " KiB");
            if (o.RewriteMethod is not null && !IsMethod(o.RewriteMethod)) v.Add(f + ".rewriteMethod", $"'{o.RewriteMethod}' is not a valid HTTP method.");
            if (o.RewriteUri is not null && (!(o.RewriteUri.StartsWith('/') || o.RewriteUri.StartsWith('?') || o.RewriteUri.StartsWith('{')) || o.RewriteUri.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))))
                v.Add(f + ".rewriteUri", "Start with / (path and query) or ? (query only), without spaces. Placeholders such as {http.request.uri} are allowed.");
        }
    }

    private static bool IsMethod(string m) => m.Length <= 20 && m.All(char.IsAsciiLetterUpper);

    /// <summary>
    /// Moves new forward proxy passwords into their protected form. An omitted password keeps the stored one, but only for
    /// the same proxy URL: otherwise anyone who may edit hosts could have it sent to a proxy of their own.
    /// </summary>
    public static void ProtectSecrets(SiteHost h, SiteHost? existing, ISecretProtector? protector)
    {
        foreach (var o in h.AllUpstreamOptions())
        {
            o.ForwardProxyPasswordProtected = o.ForwardProxy != ForwardProxyMode.Url || o.ForwardProxyPassword is "" ? null
                : o.ForwardProxyPassword is { } plain ? (protector ?? throw new InvalidOperationException("No secret protector is registered.")).Protect(plain)
                : existing?.AllUpstreamOptions().FirstOrDefault(e => e.HasForwardProxyPassword && e.ForwardProxyUrl == o.ForwardProxyUrl)?.ForwardProxyPasswordProtected;
            o.ForwardProxyPassword = null;
        }
    }
}
