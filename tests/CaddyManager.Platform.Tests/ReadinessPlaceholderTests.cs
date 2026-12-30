using CaddyManager.Core.Contracts;
using CaddyManager.Core.Models;
using CaddyManager.Platform.Readiness;

namespace CaddyManager.Platform.Tests;

/// <summary>Readiness names the hosts that contain placeholders for files or variables of the server, also disabled ones.</summary>
public class ReadinessPlaceholderTests
{
    [Fact]
    public void Names_the_hosts_and_stays_away_without_any()
    {
        using var env = new TempEnvironment();
        var hosts = env.Store.Col<SiteHost>();
        hosts.Insert(new SiteHost { Domains = ["plain.example.com"], Kind = HostKind.Response, ResponseBody = "{http.request.host} {file}" });
        Assert.Null(ReadinessService.ServerPlaceholderCheck(env.Store));

        hosts.Insert(new SiteHost { Domains = ["b.example.com"], Kind = HostKind.Response, ResponseBody = "{file.note.txt}", Enabled = false });
        hosts.Insert(new SiteHost { Domains = ["a.example.com"], ResponseHeaders = [new HeaderOp { Name = "X-A", Value = "{env.A}" }] });
        hosts.Insert(new SiteHost { Domains = ["c.example.com"], Kind = HostKind.Static, Templates = new TemplateOptions { Enabled = true } });
        var check = ReadinessService.ServerPlaceholderCheck(env.Store)!;
        Assert.Equal((CheckStatus.Info, "Caddy"), (check.Status, check.Category));
        Assert.Contains("a.example.com, b.example.com (disabled), c.example.com", check.Summary);
        Assert.DoesNotContain("plain", check.Summary);
    }
}
