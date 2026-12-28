using CaddyManager.Config.Generation;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Tests;

/// <summary>
/// Hosts that use none of the upstream options (SiteHost.Balancing, PassiveHealthCheck, UpstreamOptions, the additional
/// HealthCheck fields) keep exactly the configuration they had before those options existed.
/// Fixtures/proxy-options-unset.json was written by the generator of the commit before them; it only changes when the
/// configuration of ordinary proxy hosts is changed on purpose (set CPM_WRITE_FIXTURE=1 to write it again).
/// </summary>
public sealed class ProxyOptionsUnsetTests
{
    [Fact]
    public void Configuration_without_upstream_options_is_unchanged()
    {
        using var env = new TempEnv();
        var hosts = new List<SiteHost>();
        foreach (var policy in new[] { "RoundRobin", "Random", "LeastConn", "IpHash", "First", "Cookie", "UriHash" })
        {
            var h = Build.Proxy($"{policy.ToLowerInvariant()}.example.com");
            h.LoadBalancing = Enum.Parse<LoadBalancingPolicy>(policy);
            h.Upstreams.Add(new Upstream { Host = "10.0.0.2", Port = 8081 });
            hosts.Add(h);
        }
        var https = Build.Proxy("a.example.com", 443, TlsMode.Internal, "10.0.0.3");
        https.Domains.Add("b.example.com");
        https.Upstreams[0].Scheme = UpstreamScheme.Https;
        https.UpstreamTlsInsecure = true;
        https.HealthCheck = new HealthCheck { Enabled = true, Path = "/up?x=1", IntervalSeconds = 10, TimeoutSeconds = 2, ExpectStatus = 204 };
        https.RequestHeaders.Add(new HeaderOp { Name = "X-Env", Value = "test" });
        https.Locations.Add(new ProxyLocation { Path = "/api", StripPrefix = true, Upstreams = [new Upstream { Host = "10.0.0.4", Port = 90 }, new Upstream { Host = "10.0.0.5", Port = 90 }] });
        https.Locations.Add(new ProxyLocation { UrlPattern = "/books/:id", Upstreams = [new Upstream { Scheme = UpstreamScheme.Https, Host = "books.lan", Port = 443 }] });
        hosts.Add(https);
        var ntlm = Build.Proxy("iis.example.com");
        ntlm.UpstreamNtlm = true;
        ntlm.UpstreamHostHeader = "{upstream}";
        hosts.Add(ntlm);

        var text = "";
        foreach (var http3 in new[] { false, true })
        {
            var input = Build.Input(env.Paths, new CaddySettings { EnableHttp3 = http3, ProxyStatusName = http3 ? "edge" : null }, hosts, modules: [CaddyConfigGenerator.NtlmModule]);
            text += CaddyJson.Serialize(CaddyConfigGenerator.Generate(input).Config["apps"]!["http"]!) + "\n";
        }
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "proxy-options-unset.json");
        if (Environment.GetEnvironmentVariable("CPM_WRITE_FIXTURE") == "1") File.WriteAllText(fixture, text);
        Assert.Equal(File.ReadAllText(fixture).ReplaceLineEndings("\n"), text.ReplaceLineEndings("\n"));
    }
}
