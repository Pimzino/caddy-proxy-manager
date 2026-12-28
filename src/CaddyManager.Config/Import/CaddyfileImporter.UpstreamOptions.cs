using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using CaddyManager.Config.Generation;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Import;

/// <summary>
/// The optional parts of reverse_proxy → ProxyBalancing, HealthCheck and UpstreamOptions. Every method returns false (or
/// null) for a value the host has no field for; the caller then warns, or keeps the whole handler as an advanced route.
/// </summary>
public static partial class CaddyfileImporter
{
    private const long Millisecond = 1_000_000, Second = 1_000 * Millisecond, Kibibyte = 1024;

    /// <summary>A positive number (Caddy writes durations in nanoseconds) in whole units; null when it is absent or not a multiple.</summary>
    private static int? Whole(JsonNode? n, long unit) =>
        n is JsonValue v && v.TryGetValue<long>(out var x) && x > 0 && x % unit == 0 && x / unit <= int.MaxValue ? (int)(x / unit) : null;

    private static bool Negative(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var x) && x < 0;

    /// <summary>Stores the value when it could be read.</summary>
    private static bool Set<T>(T? value, Action<T> store) where T : struct
    {
        if (value is not { } v) return false;
        store(v);
        return true;
    }

    private static bool SetText(string? value, Action<string> store)
    {
        if (string.IsNullOrEmpty(value)) return false;
        store(value);
        return true;
    }

    private static DynamicUpstreams? DynamicSource(JsonNode node, UpstreamOptions o)
    {
        if (node is not JsonObject s) return null;
        if (Str(s["source"]) == "multi")
        {
            var all = (s["sources"] as JsonArray)?.Select(x => x is JsonObject && Str(x["source"]) != "multi" ? DynamicSource(x, o) : null).ToList() ?? [];
            if (all.Count == 0 || all.Contains(null) || s.Any(p => p.Key is not ("source" or "sources"))) return null;
            o.AdditionalDynamic = all.Skip(1).OfType<DynamicUpstreams>().ToList();
            return all[0];
        }
        var d = new DynamicUpstreams { Name = (Str(s["name"]) ?? "").TrimEnd('.') };
        var known = new List<string> { "source", "name", "refresh", "resolver" };
        switch (Str(s["source"]))
        {
            case "a":
                known.AddRange(["port", "versions"]);
                if (s["port"] is not null && (!int.TryParse(Str(s["port"]), out var port) || (d.Port = port) != port)) return null;
                if (s["versions"] is JsonObject versions)
                {
                    static bool On(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.True;
                    d.IpVersion = (On(versions["ipv4"]), On(versions["ipv6"])) switch
                    {
                        (true, false) => DynamicUpstreamIpVersion.V4,
                        (false, true) => DynamicUpstreamIpVersion.V6,
                        _ => DynamicUpstreamIpVersion.Any,
                    };
                }
                break;
            case "srv":
                known.AddRange(["service", "proto", "grace_period"]);
                d.Kind = DynamicUpstreamKind.Srv;
                if (Str(s["service"]) is { Length: > 0 } service) d.Name = $"_{service}._{Str(s["proto"]) ?? "tcp"}.{d.Name}";
                if (s["grace_period"] is not null && (d.GracePeriodSeconds = Whole(s["grace_period"], Second)) is null) return null;
                break;
            default:
                return null;
        }
        if (s.Any(p => !known.Contains(p.Key)) || CaddyConfigGenerator.DynamicNameError(d) is not null) return null;
        if (s["refresh"] is not null && (d.RefreshSeconds = Whole(s["refresh"], Second)) is null) return null;
        if (s["resolver"] is { } resolver && !TryResolvers(resolver, o)) return null;
        return d;
    }

    private static bool TryResolvers(JsonNode? node, UpstreamOptions o)
    {
        var list = (node?["addresses"] as JsonArray)?.Select(Str).OfType<string>().Select(a => a.StartsWith("udp/", StringComparison.Ordinal) ? a[4..] : a).ToList() ?? [];
        if (list.Count == 0 || list.Any(a => CaddyConfigGenerator.ResolverAddress(a) is null)) return false;
        o.Resolvers = o.Resolvers.Union(list).ToList();
        return true;
    }

    /// <summary>Streaming and rewrite fields of the handler. False = keep the whole handler as an advanced route.</summary>
    private static bool TryProxyExtras(JsonObject rp, UpstreamOptions o)
    {
        foreach (var (key, value) in rp)
        {
            var ok = key switch
            {
                "flush_interval" => Set(Negative(value) ? -1 : Whole(value, Millisecond), x => o.FlushIntervalMs = x),
                "request_buffers" => Set(Whole(value, Kibibyte), x => o.RequestBuffersKb = x),
                "response_buffers" => Set(Whole(value, Kibibyte), x => o.ResponseBuffersKb = x),
                "stream_timeout" => Set(Whole(value, Second), x => o.StreamTimeoutSeconds = x),
                "stream_close_delay" => Set(Whole(value, Second), x => o.StreamCloseDelaySeconds = x),
                "stream_buffer_size" => Set(Whole(value, Kibibyte), x => o.StreamBufferKb = x),
                "verbose_logs" => value is JsonValue verbose && (o.VerboseLogs = verbose.GetValueKind() == JsonValueKind.True) | verbose.GetValueKind() == JsonValueKind.False,
                "rewrite" => value is JsonObject rw && rw.All(p => p.Key is "method" or "uri")
                             && (rw["method"] is null || SetText(Str(rw["method"]), x => o.RewriteMethod = x)) && (rw["uri"] is null || SetText(Str(rw["uri"]), x => o.RewriteUri = x)),
                _ => true,
            };
            if (!ok) return false;
        }
        return true;
    }

    private static bool TryTransportOption(string key, JsonNode? value, UpstreamOptions o)
    {
        switch (key)
        {
            case "dial_timeout": return Set(Whole(value, Second), x => o.DialTimeoutSeconds = x);
            case "response_header_timeout": return Set(Whole(value, Second), x => o.ResponseHeaderTimeoutSeconds = x);
            case "read_timeout": return Set(Whole(value, Second), x => o.ReadTimeoutSeconds = x);
            case "write_timeout": return Set(Whole(value, Second), x => o.WriteTimeoutSeconds = x);
            case "expect_continue_timeout": return Set(Whole(value, Second), x => o.ExpectContinueTimeoutSeconds = x);
            case "dial_fallback_delay": return Set(Negative(value) ? -1 : Whole(value, Millisecond), x => o.DialFallbackDelayMs = x);
            case "read_buffer_size": return Set(Whole(value, Kibibyte), x => o.ReadBufferKb = x);
            case "write_buffer_size": return Set(Whole(value, Kibibyte), x => o.WriteBufferKb = x);
            case "max_conns_per_host": return Set(Int(value), x => o.MaxConnsPerHost = x);
            case "max_response_header_size": return Set(Whole(value, Kibibyte), x => o.MaxResponseHeaderKb = x);
            case "compression": return value is JsonValue c && (o.DisableCompression = c.GetValueKind() == JsonValueKind.False) | c.GetValueKind() == JsonValueKind.True;
            case "proxy_protocol": return Enum.TryParse<UpstreamProxyProtocol>(Str(value), true, out var pp) && (o.ProxyProtocol = pp) != UpstreamProxyProtocol.None;
            case "local_address": return Validation.NetUtil.TryParseIp(Str(value)?.Trim('[', ']'), out var ip) && SetText(ip.ToString(), x => o.LocalAddress = x);
            case "resolver": return TryResolvers(value, o);
            case "versions":
                var versions = (value as JsonArray)?.Select(Str).OfType<string>().Order(StringComparer.Ordinal).ToList() ?? [];
                UpstreamHttpVersion? version = versions switch
                {
                    ["1.1"] => UpstreamHttpVersion.Http1,
                    ["3"] => UpstreamHttpVersion.Http3,
                    ["1.1", "2"] => UpstreamHttpVersion.Auto,
                    ["h2c"] or ["2", "h2c"] => UpstreamHttpVersion.H2c,
                    _ => null,
                };
                return Set(version, x => o.HttpVersion = x);
            case "keep_alive" when value is JsonObject ka && ka.All(p => p.Key is "enabled" or "idle_timeout" or "max_idle_conns_per_host" or "max_idle_conns" or "probe_interval"):
                o.DisableKeepAlive = ka["enabled"] is JsonValue e && e.GetValueKind() == JsonValueKind.False;
                return (ka["max_idle_conns"] is null || Set(Int(ka["max_idle_conns"]), x => o.MaxIdleConns = x))
                       && (ka["probe_interval"] is null || Set(Negative(ka["probe_interval"]) ? -1 : Whole(ka["probe_interval"], Second), x => o.KeepAliveProbeSeconds = x))
                       && (ka["idle_timeout"] is null || Set(Whole(ka["idle_timeout"], Second), x => o.KeepAliveIdleSeconds = x))
                       && (ka["max_idle_conns_per_host"] is null || Set(Int(ka["max_idle_conns_per_host"]), x => o.MaxIdleConnsPerHost = x));
            case "network_proxy" when Str(value?["from"]) == "none":
                o.ForwardProxy = ForwardProxyMode.None;
                return true;
            case "network_proxy":
            case "forward_proxy_url":
                if (!Uri.TryCreate(value is JsonObject np ? Str(np["url"]) : Str(value), UriKind.Absolute, out var u)) return false;
                var user = u.UserInfo.Split(':', 2);
                var url = $"{u.Scheme}://{(user[0].Length > 0 ? user[0] + "@" : "")}{u.Authority[(u.Authority.LastIndexOf('@') + 1)..]}";
                if (CaddyConfigGenerator.ForwardProxyUrlError(url) is not null) return false;
                (o.ForwardProxy, o.ForwardProxyUrl) = (ForwardProxyMode.Url, url);
                if (user.Length == 2) o.ForwardProxyPassword = Uri.UnescapeDataString(user[1]);
                return true;
            default: return false;
        }
    }

    private static bool TryTlsOption(string key, JsonNode? value, UpstreamOptions o)
    {
        switch (key)
        {
            case "server_name": return SetText(Str(value), x => o.ServerName = x);
            case "client_certificate_automate": return SetText(Str(value), x => o.ClientCertificateName = x);
            case "except_ports" when value is JsonArray ports && ports.All(p => int.TryParse(Str(p), out _)):
                o.PlainHttpPorts = ports.Select(p => int.Parse(Str(p)!)).ToList();
                return true;
            case "curves" when value is JsonArray curves && curves.All(c => CaddyConfigGenerator.CurveNames.Contains(Str(c))):
                o.TlsCurves = curves.Select(c => Str(c)!).ToList();
                return true;
            case "handshake_timeout": return Set(Whole(value, Second), x => o.TlsHandshakeTimeoutSeconds = x);
            case "renegotiation": return Enum.TryParse<UpstreamRenegotiation>(Str(value), true, out var r) && (o.Renegotiation = r) == r;
            case "ca" when Str(value?["provider"]) == "inline" && value!["trusted_ca_certs"] is JsonArray ders:
                try
                {
                    o.TrustedCaPem = string.Join("\n", ders.Select(x => { using var c = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(Str(x) ?? "")); return c.ExportCertificatePem(); }));
                    return true;
                }
                catch (Exception ex) when (ex is FormatException or CryptographicException) { return false; }
            default: return false;
        }
    }

    private static bool TryHealthOption(string key, JsonNode? value, HealthCheck h)
    {
        switch (key)
        {
            case "method": return SetText(Str(value), x => h.Method = x);
            case "port": return Set(Int(value), x => h.Port = x);
            case "body": return SetText(Str(value), x => h.Body = x);
            case "expect_body": return SetText(Str(value), x => h.ExpectBody = x);
            case "max_size": return Set(Whole(value, Kibibyte), x => h.MaxSizeKb = x);
            case "passes": return Set(Int(value), x => h.Passes = x);
            case "fails": return Set(Int(value), x => h.Fails = x);
            case "follow_redirects":
                h.FollowRedirects = value is JsonValue f && f.GetValueKind() == JsonValueKind.True;
                return true;
            case "headers" when value is JsonObject headers && headers.All(p => p.Value is JsonArray { Count: 1 }):
                h.Headers = headers.Select(p => new HeaderOp { Name = p.Key, Value = Str(p.Value![0]) ?? "" }).ToList();
                return true;
            default: return false;
        }
    }

    private static void ReadPolicy(JsonObject policy, LoadBalancingPolicy kind, ProxyBalancing b, List<Upstream> upstreams, string label, ImportContext ctx)
    {
        foreach (var (key, value) in policy)
        {
            var ok = (kind, key) switch
            {
                (_, "policy") => true,
                (LoadBalancingPolicy.RandomChoose, "choose") => Set(Int(value), x => b.RandomChoose = x),
                (LoadBalancingPolicy.Header, "field") or (LoadBalancingPolicy.Query, "key") => SetText(Str(value), x => b.HashKey = x),
                (LoadBalancingPolicy.Cookie, "name") => SetText(Str(value), x => b.CookieName = x == "lb" ? null : x),
                (LoadBalancingPolicy.Cookie, "secret") => SetText(Str(value), x => b.CookieSecret = x),
                (LoadBalancingPolicy.Cookie, "max_age") => Set(Whole(value, Second), x => b.CookieMaxAgeSeconds = x),
                (_, "fallback") => value is JsonObject { Count: 1 } && Enum.GetValues<LoadBalancingPolicy>().Where(p => CaddyConfigGenerator.PolicyName(p) == Str(value["policy"])).ToList() is [var f]
                                   && Set<LoadBalancingPolicy>(f, x => b.Fallback = x),
                (LoadBalancingPolicy.WeightedRoundRobin, "weights") => value is JsonArray w && w.Count == upstreams.Count && w.All(x => Int(x) is not null)
                                                                       && Weights(w),
                _ => false,
            };
            if (!ok) ctx.Warn($"'{label}': option '{key}' of the load balancing policy is not supported and was ignored.");
        }

        bool Weights(JsonArray w)
        {
            for (var i = 0; i < w.Count; i++) upstreams[i].Weight = Int(w[i]);
            return true;
        }
    }
}
