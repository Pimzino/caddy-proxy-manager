using CaddyManager.Config.Generation;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Tests;

/// <summary>
/// Access lists without the sign-in options generate exactly what they did before those options existed.
/// Fixtures/access-unset.json was written by the generator before them (CPM_WRITE_ACCESS_UNSET=path writes a new one).
/// </summary>
public sealed class AccessUnsetTests
{
    private static string Generate()
    {
        using var s = new ConfigServices(installBinary: false);
        IpRule allow = new() { Cidr = "10.0.0.0/8" }, deny = new() { Action = IpRuleAction.Deny, Cidr = "all" };
        AccessUser u1 = new() { Username = "zoe", PasswordHash = "$2a$10$abcdefghijklmnopqrstuv" }, u2 = new() { Username = "adam", PasswordHash = "$2a$10$bbcdefghijklmnopqrstuv" };
        List<AccessList> lists =
        [
            new() { Id = "ip", Name = "IP \"only\"", Rules = [allow, deny] }, new() { Id = "deny", Name = "", Rules = [deny] },
            new() { Id = "users", Name = "Users", Users = [u1, u2], PassAuthToUpstream = true }, new() { Id = "all", Name = "All", Rules = [allow], Users = [u1] },
            new() { Id = "any", Name = "Any", Rules = [allow, deny], Users = [u1, u2], SatisfyAny = true }, new() { Id = "anyip", Name = "Any IP", Rules = [allow], SatisfyAny = true },
        ];
        var hosts = lists.Select(l => l.Id).Append("gone").Select(id =>
        {
            var h = Build.Proxy(id + ".example.com", tls: id == "all" ? TlsMode.Internal : TlsMode.None);
            (h.Id, h.AccessListId, h.ForceHttps) = (id, id, false);
            return h;
        });
        var r = CaddyConfigGenerator.Generate(Build.Input(s.Paths, new CaddySettings { TrafficStatsEnabled = false }, hosts, lists: lists) with { InstalledVersion = "v2.11.9" });
        r.Config.Remove("storage");
        r.Config.Remove("logging");
        return (r.ToJson() + "\n" + string.Join("\n", r.Warnings)).ReplaceLineEndings("\n");
    }

    [Fact]
    public void Without_the_options_access_lists_are_unchanged()
    {
        if (Environment.GetEnvironmentVariable("CPM_WRITE_ACCESS_UNSET") is { Length: > 0 } path) File.WriteAllText(path, Generate());
        Assert.Equal(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "access-unset.json")).ReplaceLineEndings("\n"), Generate());
    }
}
