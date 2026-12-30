using CaddyManager.Config.Generation;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Tests;

/// <summary>
/// Hosts that use none of the website options (WebsiteOptions.cs) keep exactly the configuration they had before those
/// existed. Fixtures/website-options-unset.json was written by the generator of the commit before them (dfd0809);
/// CPM_WRITE_WEBSITE_UNSET=path writes the current output.
/// </summary>
public sealed class WebsiteOptionsUnsetTests
{
    [Fact]
    public void Configuration_without_website_options_is_unchanged()
    {
        using var env = new TempEnv();
        var hosts = new List<SiteHost>();
        SiteHost Add(HostKind kind, string domain, TlsMode tls = TlsMode.None)
        {
            var h = new SiteHost { Id = "h" + hosts.Count, Kind = kind, Domains = [domain], Tls = tls, RootPath = @"D:\srv\www", RedirectTarget = "https://target.example.com", ResponseBody = "x" };
            if (kind == HostKind.Proxy) h.Upstreams.Add(new Upstream { Host = "10.0.0.8", Port = 8080 });
            hosts.Add(h);
            return h;
        }
        foreach (var kind in Enum.GetValues<HostKind>())
        {
            var full = Add(kind, $"{kind.ToString().ToLowerInvariant()}.example.com", TlsMode.Internal);
            (full.Hsts, full.BlockExploits, full.ForceHttps, full.AccessListId) = (true, true, false, "list");
            full.ResponseHeaders.Add(new HeaderOp { Name = "X-Site", Value = "1" });
            full.AdvancedRoutesJson = """[{"match":[{"path":["/x"]}],"handle":[{"handler":"static_response","body":"x"}]}]""";
            Add(kind, $"plain-{kind.ToString().ToLowerInvariant()}.example.com").Compression = false;
        }
        var spa = Add(HostKind.Static, "spa.example.com");
        (spa.SpaFallback, spa.Browse, spa.BrowsePlainTimeFormat) = (true, true, "2006-01-02");
        Add(HostKind.Static, "empty.example.com").RootPath = "";
        Add(HostKind.Static, "dot.example.com").RootPath = @"D:\srv\.www";
        Add(HostKind.Static, "missing-list.example.com").AccessListId = "gone";

        var text = "";
        foreach (var site in Enum.GetValues<DefaultSiteBehavior>())
        {
            var r = CaddyConfigGenerator.Generate(Build.Input(env.Paths, new CaddySettings { DefaultSite = site, DefaultRedirectUrl = "https://example.com" }, site == DefaultSiteBehavior.NotFound ? hosts : [],
                lists: [new AccessList { Id = "list", Name = "Office", Rules = [new IpRule { Cidr = "192.0.2.0/24" }] }]));
            text += CaddyJson.Serialize(r.Config["apps"]!["http"]!) + "\n" + string.Join("\n", r.Warnings) + "\n";
        }
        if (Environment.GetEnvironmentVariable("CPM_WRITE_WEBSITE_UNSET") is { Length: > 0 } path) File.WriteAllText(path, text);
        Assert.Equal(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "website-options-unset.json")).ReplaceLineEndings("\n"), text.ReplaceLineEndings("\n"));
    }
}
