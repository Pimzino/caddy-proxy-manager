using System.Text.RegularExpressions;
using CaddyManager.Config.Generation;
using CaddyManager.Core;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Validation;

/// <summary>Cleans and checks the optional settings of CaddyOptions.cs (CaddySettings and SiteHost.TlsOptions).</summary>
public static partial class OptionsValidation
{
    public const int MaxTimeoutSeconds = 86400;
    /// <summary>
    /// Caddy's internal root is valid for 3600 days and refuses an intermediate that would outlive what is left of it, so
    /// this stays well below: a longer value would stop Caddy from loading its configuration some years later.
    /// </summary>
    public const int MaxIntermediateDays = 1825;
    private const int DefaultIntermediateHours = 7 * 24;

    [GeneratedRegex(@"^([01]\d|2[0-3]):[0-5]\d$", RegexOptions.CultureInvariant)]
    private static partial Regex TimeOfDay();
    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex FieldName();
    [GeneratedRegex(@"^[A-Za-z0-9_.~\-\[\]%]{1,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex ParameterName();
    [GeneratedRegex(@"^[A-Za-z0-9_\-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProfileName();
    [GeneratedRegex(@"\{\s*(file|env)\.|\{[^{}]*(authorization|cookie|password)[^{}]*\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretPlaceholder();
    [GeneratedRegex(@"^[!#$%&'*+.^_`|~0-9A-Za-z\-]+=[\x21\x23-\x2B\x2D-\x7E ]+$", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderPair();

    // ------------------------------------------------------------------ normalisation

    private static string? T(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    private static List<string> L(IEnumerable<string>? v) => (v ?? []).Select(T).Where(x => x is not null).Select(x => x!).Distinct(StringComparer.Ordinal).ToList();
    private static List<string> Lower(IEnumerable<string>? v) => L(v).Select(x => x.ToLowerInvariant()).Distinct().ToList();
    private static List<string> Cidrs(IEnumerable<string>? v) => L(v).Select(x => NetUtil.NormalizeCidr(x) ?? x).Distinct().ToList();
    private static string? Domain(string? v) => T(v) is { } d ? NetUtil.NormalizeDomain(d) ?? d : null;
    private static Dictionary<string, string> Map(Dictionary<string, string>? v)
    {
        var o = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, x) in v ?? []) if (T(k) is { } key) o[key] = x?.Trim() ?? "";
        return o;
    }

    public static void Normalize(CaddySettings s)
    {
        var t = s.Tls ??= new();
        (t.MinVersion, t.MaxVersion) = (T(t.MinVersion)?.ToLowerInvariant(), T(t.MaxVersion)?.ToLowerInvariant());
        (t.CipherSuites, t.Curves, t.Alpn) = (L(t.CipherSuites), Lower(t.Curves), Lower(t.Alpn));
        (t.DefaultSni, t.FallbackSni, t.EchPublicName) = (Domain(t.DefaultSni), Domain(t.FallbackSni), Domain(t.EchPublicName));
        t.EchDomains = L(t.EchDomains).Select(d => Domain(d)!).Distinct().ToList();
        t.OnDemandPermissionUrl = T(t.OnDemandPermissionUrl);
        var c = s.Certificates ??= new();
        (c.KeyType, c.AcmeProfile, c.DnsOverrideDomain) = (T(c.KeyType)?.ToLowerInvariant(), T(c.AcmeProfile), Domain(c.DnsOverrideDomain));
        (c.PreferredRoots, c.PreferredIssuers, c.OcspResponders) = (L(c.PreferredRoots), L(c.PreferredIssuers), Map(c.OcspResponders));
        var ca = s.InternalCa ??= new();
        (ca.Name, ca.RootCommonName, ca.IntermediateCommonName, ca.AcmeServerHost) = (T(ca.Name), T(ca.RootCommonName), T(ca.IntermediateCommonName), Domain(ca.AcmeServerHost));
        (ca.AcmeServerClients, ca.AcmeServerAllow, ca.AcmeServerDeny, ca.AcmeServerChallenges) =
            (Cidrs(ca.AcmeServerClients), Lower(ca.AcmeServerAllow), Lower(ca.AcmeServerDeny), Lower(ca.AcmeServerChallenges));
        var v = s.Server ??= new();
        (v.ProxyProtocolSources, v.ClientIpHeaders, v.MetricsClients, v.MetricsListen) = (Cidrs(v.ProxyProtocolSources), L(v.ClientIpHeaders), Cidrs(v.MetricsClients), T(v.MetricsListen));
        var l = s.Logs ??= new();
        (l.Compression, l.RollAt, l.RedactedQueryParameters, l.OmittedHeaders, l.ForwardFields) =
            (T(l.Compression)?.ToLowerInvariant(), L(l.RollAt), L(l.RedactedQueryParameters), L(l.OmittedHeaders), Map(l.ForwardFields));
        l.ForwardTo = T(l.ForwardTo) is { } to ? (to.Contains('/') ? to : "tcp/" + to) : null;
        var o = s.Tracing ??= new();
        (o.Endpoint, o.Protocol, o.ServiceName) = (T(o.Endpoint), T(o.Protocol)?.ToLowerInvariant(), T(o.ServiceName));
    }

    public static void Normalize(SiteHost h)
    {
        h.AccessLogFields ??= new();
        foreach (var f in h.AccessLogFields) (f.Name, f.Value) = (f.Name?.Trim() ?? "", f.Value?.Trim() ?? "");
        if (h.TlsOptions is not { } t) return;
        (t.MinVersion, t.MaxVersion, t.KeyType) = (T(t.MinVersion)?.ToLowerInvariant(), T(t.MaxVersion)?.ToLowerInvariant(), T(t.KeyType)?.ToLowerInvariant());
        (t.CipherSuites, t.Curves, t.Alpn) = (L(t.CipherSuites), Lower(t.Curves), Lower(t.Alpn));
        // Certificates Caddy does not issue have no key type and cannot be obtained on demand.
        if (h.Tls is not (TlsMode.Acme or TlsMode.Internal)) (t.KeyType, t.OnDemand) = (null, false);
        if (h.Tls == TlsMode.None || (t.MinVersion ?? t.MaxVersion ?? t.KeyType) is null && t is { OnDemand: false, CipherSuites.Count: 0, Curves.Count: 0, Alpn.Count: 0 })
            h.TlsOptions = null;
    }

    // ------------------------------------------------------------------ checks

    /// <summary>
    /// The permission URL is what keeps on-demand TLS from being abused, so it must not be one that always says yes: the
    /// Caddy admin API and the manager answer 200 on this server.
    /// </summary>
    public static string? PermissionUrlError(string url, LocalEndpointGuard? guard)
    {
        if (url.Contains('{') || !NetUtil.IsHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "Enter an absolute http(s) URL without placeholders.";
        if (uri.UserInfo.Length > 0) return "The URL may not contain a user name or password.";
        if (uri.Fragment.Length > 0) return "The URL may not contain '#'.";
        return guard?.Check(uri.Host, uri.Port) is null ? null : "This address belongs to Caddy's admin API or the manager, which would allow every name. Enter the URL of your own application.";
    }

    public static string? LogFieldError(AccessLogField f) =>
        !FieldName().IsMatch(f.Name ?? "") ? "A field name has 1 to 64 letters, digits, '_', '-' or '.'."
        : string.IsNullOrWhiteSpace(f.Value) || f.Value.Length > 500 || f.Value.Any(char.IsControl) ? "Enter a text or placeholder of at most 500 characters."
        : SecretPlaceholder().IsMatch(f.Value) ? "This placeholder can write passwords, cookies, files or environment variables to the log."
        : null;

    private static void Handshake(Action<string, string> add, string prefix, string? min, string? max, List<string> ciphers, List<string> curves, List<string> alpn)
    {
        if (min is not null && !CaddyConfigGenerator.TlsVersions.Contains(min)) add(prefix + "minVersion", "Choose TLS 1.2 or TLS 1.3.");
        if (max is not null && !CaddyConfigGenerator.TlsVersions.Contains(max)) add(prefix + "maxVersion", "Choose TLS 1.2 or TLS 1.3.");
        Known(add, prefix + "cipherSuites", ciphers, CaddyConfigGenerator.CipherSuiteNames, "cipher suite");
        Known(add, prefix + "curves", curves, CaddyConfigGenerator.CurveNames, "key exchange group");
        Known(add, prefix + "alpn", alpn, CaddyConfigGenerator.AlpnNames, "protocol");
    }

    private static void Known(Action<string, string> add, string field, List<string> values, string[] known, string what)
    {
        foreach (var x in values.Where(x => !known.Contains(x, StringComparer.Ordinal))) add(field, $"'{x}' is not a {what} Caddy offers here ({string.Join(", ", known)}).");
    }

    public static void Validate(CaddySettings s, UiSettings? ui, Validator v)
    {
        void Add(string field, string message) => v.Add(field, message);
        void Range(int? value, string field, int min, int max, string unit)
        {
            if (value is int x && (x < min || x > max)) v.Add(field, $"Enter {min} to {max} {unit}, or leave empty for the default.");
        }
        void Names(string field, IReadOnlyList<string> values, Func<string, bool> ok, string problem)
        {
            if (values.Count > 100) v.Add(field, "At most 100 entries.");
            for (var i = 0; i < values.Count; i++) if (!ok(values[i])) v.Add($"{field}[{i}]", $"'{values[i]}' {problem}");
        }
        static bool Cidr(string x) => NetUtil.IsValidCidr(x) && !x.Equals("all", StringComparison.OrdinalIgnoreCase);
        static bool PlainText(string x) => x.Length <= 200 && !x.Any(char.IsControl) && !x.Contains('{');
        static bool HostName(string? x) => x is null || (NetUtil.IsValidDomain(x) && !x.StartsWith("*.", StringComparison.Ordinal));

        var guard = ui is null ? null : LocalEndpointGuard.Create(s, ui);
        var t = s.Tls;
        Handshake(Add, "tls.", t.MinVersion, t.MaxVersion, t.CipherSuites, t.Curves, t.Alpn);
        if (t is { MinVersion: "tls1.3", MaxVersion: "tls1.2" }) v.Add("tls.maxVersion", "The newest version must not be older than the oldest one.");
        if (t.MaxVersion == "tls1.2" && s.EnableHttp3) v.Add("tls.maxVersion", "HTTP/3 needs TLS 1.3. Turn HTTP/3 off or allow TLS 1.3.");
        if (!HostName(t.DefaultSni)) v.Add("tls.defaultSni", "Enter one host name.");
        if (!HostName(t.FallbackSni)) v.Add("tls.fallbackSni", "Enter one host name.");
        if (!HostName(t.EchPublicName)) v.Add("tls.echPublicName", "Enter one host name (no wildcard).");
        if (t.EchPublicName is not null && t.MaxVersion == "tls1.2") v.Add("tls.echPublicName", "Encrypted ClientHello needs TLS 1.3.");
        if (t.EchPublish && t.EchPublicName is null) v.Add("tls.echPublicName", "Enter the public name, or turn publishing off.");
        if (t.EchPublish && t.EchPublicName is not null && !CaddyConfigGenerator.DnsProviderConfigured(s)) v.Add("tls.echPublish", "Publishing needs a DNS provider (ACME challenge section).");
        Names("tls.echDomains", t.EchDomains, NetUtil.IsValidDomain, "is not a valid name.");
        if (t.OnDemandPermissionUrl is { } url && PermissionUrlError(url, guard) is { } urlError) v.Add("tls.onDemandPermissionUrl", urlError);

        var c = s.Certificates;
        if (c.KeyType is not null) Known(Add, "certificates.keyType", [c.KeyType], CaddyConfigGenerator.KeyTypes, "key type");
        if (c.AcmeProfile is not null && !ProfileName().IsMatch(c.AcmeProfile)) v.Add("certificates.acmeProfile", "A profile name has letters, digits, '_' or '-'.");
        Range(c.AcmeLifetimeHours, "certificates.acmeLifetimeHours", 1, 24 * 398, "hours");
        Range(c.AcmeTimeoutSeconds, "certificates.acmeTimeoutSeconds", 10, 3600, "seconds");
        Names("certificates.preferredRoots", c.PreferredRoots, PlainText, "is not a common name.");
        Names("certificates.preferredIssuers", c.PreferredIssuers, PlainText, "is not a common name.");
        if (c.DnsOverrideDomain is not null && !HostNameOrUnderscore(c.DnsOverrideDomain)) v.Add("certificates.dnsOverrideDomain", "Enter one domain name.");
        Range(c.RenewalWindowPercent, "certificates.renewalWindowPercent", 5, 90, "percent");
        Range(c.RenewCheckMinutes, "certificates.renewCheckMinutes", 1, 1440, "minutes");
        Range(c.StorageCleanHours, "certificates.storageCleanHours", 1, 24 * 30, "hours");
        Range(c.OcspCheckMinutes, "certificates.ocspCheckMinutes", 5, 1440, "minutes");
        foreach (var (from, replacement) in c.OcspResponders)
            if (!NetUtil.IsHttpUrl(from) || (replacement.Length > 0 && !NetUtil.IsHttpUrl(replacement))) v.Add("certificates.ocspResponders", $"'{from}' and its replacement must be http(s) URLs; an empty replacement turns the responder off.");

        var ca = s.InternalCa;
        foreach (var (value, field) in new[] { (ca.Name, "name"), (ca.RootCommonName, "rootCommonName"), (ca.IntermediateCommonName, "intermediateCommonName") })
            if (value is not null && (!PlainText(value) || value.Length > 64)) v.Add("internalCa." + field, "Enter at most 64 characters, without placeholders.");
        Range(ca.IntermediateLifetimeDays, "internalCa.intermediateLifetimeDays", 1, MaxIntermediateDays, "days");
        var intermediateHours = ca.IntermediateLifetimeDays * 24 ?? DefaultIntermediateHours;
        foreach (var (hours, field) in new[] { (ca.CertificateLifetimeHours, "certificateLifetimeHours"), (ca.AcmeServerLifetimeHours, "acmeServerLifetimeHours") })
        {
            Range(hours, "internalCa." + field, 1, 24 * 365, "hours");
            if (hours is int h && h >= intermediateHours) v.Add("internalCa." + field, $"Must be shorter than the intermediate certificate's lifetime ({intermediateHours} hours).");
        }
        Range(ca.MaintenanceMinutes, "internalCa.maintenanceMinutes", 1, 1440, "minutes");
        Range(ca.RenewalWindowPercent, "internalCa.renewalWindowPercent", 5, 90, "percent");
        if (!HostName(ca.AcmeServerHost)) v.Add("internalCa.acmeServerHost", "Enter one host name.");
        Names("internalCa.acmeServerClients", ca.AcmeServerClients, Cidr, "is not an IP address or CIDR range.");
        Names("internalCa.acmeServerAllow", ca.AcmeServerAllow, x => Cidr(x) || NetUtil.IsValidDomain(x), "is not a name, '*.' wildcard, IP address or CIDR range.");
        Names("internalCa.acmeServerDeny", ca.AcmeServerDeny, x => Cidr(x) || NetUtil.IsValidDomain(x), "is not a name, '*.' wildcard, IP address or CIDR range.");
        Known(Add, "internalCa.acmeServerChallenges", ca.AcmeServerChallenges, CaddyConfigGenerator.AcmeServerChallengeNames, "challenge");

        var o = s.Server;
        Names("server.proxyProtocolSources", o.ProxyProtocolSources, Cidr, "is not an IP address or CIDR range.");
        Range(o.ProxyProtocolTimeoutSeconds, "server.proxyProtocolTimeoutSeconds", 1, 60, "seconds");
        Names("server.clientIpHeaders", o.ClientIpHeaders, NetUtil.IsValidHeaderName, "is not a header name.");
        if (o.ClientIpHeaders.Count > 0 && s.TrustedProxies.Count == 0) v.Add("server.clientIpHeaders", "Add the trusted proxies first: Caddy reads these headers from trusted proxies only.");
        Range(o.ReadTimeoutSeconds, "server.readTimeoutSeconds", 1, MaxTimeoutSeconds, "seconds");
        Range(o.ReadHeaderTimeoutSeconds, "server.readHeaderTimeoutSeconds", 1, 600, "seconds");
        Range(o.WriteTimeoutSeconds, "server.writeTimeoutSeconds", 1, MaxTimeoutSeconds, "seconds");
        Range(o.IdleTimeoutSeconds, "server.idleTimeoutSeconds", 1, MaxTimeoutSeconds, "seconds");
        Range(o.KeepAliveIntervalSeconds, "server.keepAliveIntervalSeconds", 0, 3600, "seconds");
        Range(o.KeepAliveIdleSeconds, "server.keepAliveIdleSeconds", 1, 7200, "seconds");
        Range(o.KeepAliveCount, "server.keepAliveCount", 1, 50, "probes");
        Names("server.metricsClients", o.MetricsClients, Cidr, "is not an IP address or CIDR range.");
        if (o.MetricsListen is { } listen)
        {
            if (!LocalEndpointGuard.TryParseListenPort(listen, out var port) || !NetUtil.IsValidBindAddress(listen[..listen.LastIndexOf(':')]))
                v.Add("server.metricsListen", "Enter an IP address and port, such as 127.0.0.1:9180.");
            else
            {
                if (port == s.HttpPort || port == s.HttpsPort || LocalEndpointGuard.ProtectedPortsFor(s, ui ?? new UiSettings()).ContainsKey(port))
                    v.Add("server.metricsListen", $"Port {port} is already used by Caddy or the manager.");
                if (!NetUtil.IsLoopbackListen(listen, out _) && o.MetricsClients.Count == 0)
                    v.Add("server.metricsClients", "List the clients that may read the metrics: this address is reachable from the network.");
            }
        }
        if (o.MetricsExport && s.Tracing.Endpoint is null) v.Add("tracing.endpoint", "Exporting metrics needs the collector's address.");

        var l = s.Logs;
        Range(l.FileSizeMb, "logs.fileSizeMb", 1, 10240, "MB");
        Range(l.FilesKept, "logs.filesKept", 1, 1000, "files");
        Range(l.FileKeepDays, "logs.fileKeepDays", 1, 3650, "days");
        if (l.Compression is not null) Known(Add, "logs.compression", [l.Compression], CaddyConfigGenerator.LogCompressions, "compression");
        Names("logs.rollAt", l.RollAt, TimeOfDay().IsMatch, "is not a time such as 00:00.");
        Range(l.KeepIpv4Bits, "logs.keepIpv4Bits", 0, 32, "bits");
        Range(l.KeepIpv6Bits, "logs.keepIpv6Bits", 0, 128, "bits");
        Names("logs.redactedQueryParameters", l.RedactedQueryParameters, ParameterName().IsMatch, "is not a parameter name.");
        Names("logs.omittedHeaders", l.OmittedHeaders, NetUtil.IsValidHeaderName, "is not a header name.");
        if (l.ForwardTo is { } to && !IsNetworkAddress(to)) v.Add("logs.forwardTo", "Enter tcp/ or udp/, a host and a port, such as tcp/logs.corp.local:5170.");
        if (l.ForwardTo is not null && l is { ForwardAccessLogs: false, ForwardProcessLog: false }) v.Add("logs.forwardTo", "Choose at least one log to forward.");
        if (l.ForwardFields.Count > 20) v.Add("logs.forwardFields", "At most 20 fields.");
        foreach (var (name, value) in l.ForwardFields)
            if (!FieldName().IsMatch(name) || !PlainText(value)) v.Add("logs.forwardFields", $"'{name}': a field name has letters, digits, '_', '-' or '.', and its value is a text of at most 200 characters.");

        var r = s.Tracing;
        if (r.Enabled && r.Endpoint is null) v.Add("tracing.endpoint", "Enter the address of the OpenTelemetry collector.");
        if (r.Endpoint is not null && (!NetUtil.IsHttpUrl(r.Endpoint) || r.Endpoint.Contains('@'))) v.Add("tracing.endpoint", "Enter an http(s) URL without a user name, such as http://otel.corp.local:4318.");
        if (r.Protocol is not null) Known(Add, "tracing.protocol", [r.Protocol], ["http/protobuf", "grpc"], "protocol");
        if (r.ServiceName is not null && !PlainText(r.ServiceName)) v.Add("tracing.serviceName", "Enter at most 200 characters.");
        Range(r.SamplePercent, "tracing.samplePercent", 0, 100, "percent");
    }

    /// <summary>"name=value,name2=value2" (OTEL_EXPORTER_OTLP_HEADERS), or the problem with it.</summary>
    public static string? TracingHeadersError(string? headers) =>
        string.IsNullOrWhiteSpace(headers) || (headers.Length <= 4000 && headers.Split(',').All(p => HeaderPair().IsMatch(p.Trim())))
            ? null : "Enter headers as name=value, separated by commas. Percent-encode commas and quotes in a value.";

    internal static void ValidateHost(SiteHost h, CaddySettings s, Action<string, string> add)
    {
        if (h.AccessLogFields.Count > 20) add("accessLogFields", "At most 20 extra fields per host.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < h.AccessLogFields.Count; i++)
        {
            var f = h.AccessLogFields[i];
            if (!FieldName().IsMatch(f.Name)) add($"accessLogFields[{i}].name", LogFieldError(f)!);
            else if (LogFieldError(f) is { } problem) add($"accessLogFields[{i}].value", problem);
            else if (!names.Add(f.Name)) add($"accessLogFields[{i}].name", $"The field '{f.Name}' is defined more than once.");
        }
        if (h.TlsOptions is not { } t) return;
        Handshake(add, "tlsOptions.", t.MinVersion, t.MaxVersion, t.CipherSuites, t.Curves, t.Alpn);
        if ((t.MinVersion ?? s.Tls.MinVersion) == "tls1.3" && (t.MaxVersion ?? s.Tls.MaxVersion) == "tls1.2")
            add("tlsOptions.maxVersion", "Together with Settings > Caddy, the oldest allowed version would be newer than the newest one.");
        if (t.KeyType is not null) Known(add, "tlsOptions.keyType", [t.KeyType], CaddyConfigGenerator.KeyTypes, "key type");
        if (t.OnDemand && s.Tls.OnDemandPermissionUrl is null)
            add("tlsOptions.onDemand", "Set the permission URL under Settings > Caddy (TLS) first. Without it anybody could make this server request certificates.");
    }

    private static bool HostNameOrUnderscore(string x) => NetUtil.IsValidDomain(x.TrimStart('_')) && !x.StartsWith('*');

    private static bool IsNetworkAddress(string x)
    {
        var slash = x.IndexOf('/');
        if (slash < 0 || x[..slash] is not ("tcp" or "udp" or "tcp4" or "udp4" or "tcp6" or "udp6")) return false;
        var rest = x[(slash + 1)..];
        var colon = rest.LastIndexOf(':');
        return colon > 0 && int.TryParse(rest[(colon + 1)..], out var port) && NetUtil.IsValidPort(port) && NetUtil.IsValidHost(rest[..colon].Trim('[', ']'));
    }
}
