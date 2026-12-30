using CaddyManager.Config.Generation;
using CaddyManager.Core;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Tests;

/// <summary>
/// Existing installations must not notice the optional settings of CaddyOptions.cs: without them the generated
/// configuration is byte for byte what the generator produced before they existed. Fixtures/unset-options.json was written
/// by that older generator (commit b4f4829) from the same input; CPM_WRITE_UNSET_OPTIONS=path writes the current output.
/// </summary>
public sealed class UnsetOptionsTests
{
    private static readonly AppPaths Paths = new(Path.Combine(Path.GetTempPath(), "cpm-unset-options"));

    private static string Generate()
    {
        SiteHost Host(string id, HostKind kind, TlsMode tls, params string[] domains) => new()
        {
            Id = id, Kind = kind, Tls = tls, Domains = [.. domains], ResponseBody = "x", RedirectTarget = "https://target.example.com", RootPath = @"D:\srv\" + id,
            Upstreams = kind == HostKind.Proxy ? [new Upstream { Host = "10.0.0.8", Port = 8080 }, new Upstream { Host = "10.0.0.9", Port = 8443, Scheme = UpstreamScheme.Https }] : [],
        };
        var wildcard = Host("h1", HostKind.Proxy, TlsMode.Acme, "*.example.com", "example.com");
        wildcard.AccessLog = true;
        wildcard.AccessLogLevels = [new AccessLogLevelRule { Path = "/healthz" }];
        wildcard.AccessListId = "list";
        var covered = Host("h2", HostKind.Static, TlsMode.Internal, "files.example.com", "*.files.corp.local");
        covered.Browse = covered.AccessLog = true;
        var custom = Host("h3", HostKind.Response, TlsMode.Custom, "*.custom.example.org", "own.example.org");
        custom.CertificateId = "cert";
        custom.ReadIdleTimeoutSeconds = 90;
        var underCustom = Host("h4", HostKind.Redirect, TlsMode.Acme, "a.custom.example.org", "10.1.2.3");
        underCustom.AcmeChallenge = HostAcmeChallenge.Http;
        var plain = Host("h5", HostKind.Response, TlsMode.None, "plain.example.com");
        var settings = new CaddySettings
        {
            AcmeEmail = "admin@example.com", EabKeyId = "kid", EnableHttp3 = true, HttpPort = 8080, HttpsPort = 8443, TrustedProxies = ["10.0.0.0/8"],
            DnsProvider = "cloudflare", DnsResolvers = ["1.1.1.1:53"], DnsTtlSeconds = 60, CertificateNames = ["mail.example.net", "nas.local"],
            AccessLogHashedCookies = ["session"], AccessLogRollDays = 7, ServerOptionsJson = """{"read_header_timeout":"20s"}""",
            TlsConnectionPolicyJson = """{"protocol_min":"tls1.3"}""", MaxRequestHeaderKb = 64, WriteMinRateBytes = 100,
        };
        var list = new AccessList { Id = "list", Name = "Office", Rules = [new IpRule { Cidr = "192.0.2.0/24" }], Users = [new AccessUser { Username = "u", PasswordHash = "$2a$10$abcdefghijklmnopqrstuv" }] };
        var input = Build.Input(Paths, settings, [wildcard, covered, custom, underCustom, plain], lists: [list],
            certs: [new Certificate { Id = "cert", Name = "Own", CertPath = "/certs/c.pem", KeyPath = "/certs/k.pem" }],
            streams: [new StreamHost { Id = "s1", ListenPort = 5432, UpstreamHost = "db", UpstreamPort = 5432 }], modules: ["layer4", "dns.providers.cloudflare"], eabMac: "mac") with
        {
            InstalledVersion = "v2.11.9", DnsProviderSecrets = new Dictionary<string, string> { ["api_token"] = "t0ken" },
        };
        var r = CaddyConfigGenerator.Generate(input);
        var minimal = CaddyConfigGenerator.Generate(Build.Input(Paths, new CaddySettings { TrafficStatsEnabled = false }, [Host("m", HostKind.Response, TlsMode.Internal, "m.local")]));
        return (r.ToJson() + "\n" + string.Join("\n", r.Warnings) + "\n" + minimal.ToJson() + "\n" + CaddyConfigGenerator.Generate(Build.Input(Paths)).ToJson())
            .Replace(System.Text.Json.JsonEncodedText.Encode(Paths.DataDir, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString(), "DATA", StringComparison.Ordinal)
            .Replace("\\\\", "/", StringComparison.Ordinal).ReplaceLineEndings("\n");
    }

    [Fact]
    public void Without_the_options_the_configuration_is_unchanged()
    {
        if (Environment.GetEnvironmentVariable("CPM_WRITE_UNSET_OPTIONS") is { Length: > 0 } path) File.WriteAllText(path, Generate());
        Assert.Equal(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "unset-options.json")).ReplaceLineEndings("\n"), Generate());
    }
}
