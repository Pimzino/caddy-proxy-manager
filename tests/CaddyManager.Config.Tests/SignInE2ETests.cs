using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using CaddyManager.Config.Generation;
using CaddyManager.Core;
using CaddyManager.Core.Models;
using Microsoft.AspNetCore.Http;

namespace CaddyManager.Config.Tests;

/// <summary>
/// Access lists with a sign-in service, argon2id passwords and exempt paths, against the real Caddy. A site and a service
/// are small web servers that record what reaches them; every check of a refused request also checks that the site never
/// saw it.
/// </summary>
public sealed class SignInE2ETests
{
    /// <summary>
    /// The service: /verify answers by cookie (s=alice → 200 with Remote-User, s=nameless → 200 without, s=renew → 200 with
    /// two cookies, else 401 with a body); "/" is a home page that says 200 to everybody.
    /// </summary>
    private static Task<RecordingBackend> ServiceAsync(bool https = false) => RecordingBackend.StartAsync(https, custom: async ctx =>
    {
        var cookie = ctx.Request.Cookies["s"];
        if (ctx.Request.Path == "/verify" && cookie is null or "bad") { ctx.Response.StatusCode = 401; await ctx.Response.WriteAsync("please sign in"); return true; }
        if (ctx.Request.Path == "/verify")
        {
            if (cookie != "nameless") { ctx.Response.Headers["Remote-User"] = cookie; ctx.Response.Headers["Remote-Groups"] = "staff"; }
            if (cookie == "renew") { ctx.Response.Headers.Append("Set-Cookie", "a=1"); ctx.Response.Headers.Append("Set-Cookie", "b=2"); }
            return true;
        }
        await ctx.Response.WriteAsync("service page " + ctx.Request.Path);
        return true;
    });

    private static SignInService Service(int port, Action<SignInService>? set = null)
    {
        var s = new SignInService { Host = "127.0.0.1", Port = port, VerifyUri = "/verify", CopiedHeaders = ["Remote-User", "Remote-Groups"] };
        set?.Invoke(s);
        return s;
    }

    private static async Task<LiveCaddy> RunAsync(int site, AccessList list, Action<CaddySettings>? settings = null)
    {
        var c = new LiveCaddy(settings);
        c.S.Store.Col<AccessList>().Insert(list);
        var h = Build.Proxy("app.test", site);
        h.AccessListId = list.Id;
        c.Add(h);
        await c.StartAsync();
        await c.ApplyAsync();
        return c;
    }

    private static async Task ChangeAsync(LiveCaddy c, AccessList list, Action<AccessList> change)
    {
        change(list);
        c.S.Store.Col<AccessList>().Update(list);
        await c.ApplyAsync();
    }

    private static (string, string) Basic(string user, string password) => ("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));

    /// <summary>
    /// (1) a visitor who is not signed in reaches the site; (2) the service's identity does not arrive; (3) a client's own
    /// identity header does, in any spelling, also when the service names nobody; (4) the service sees another address or
    /// method than the site; (5) the service is asked with the client's request body or method.
    /// </summary>
    [CaddyFact]
    public async Task Only_visitors_the_service_knows_get_in_and_identity_cannot_be_forged()
    {
        await using var site = await RecordingBackend.StartAsync(false);
        await using var service = await ServiceAsync();
        var list = new AccessList { Id = "l", Name = "SSO", SignIn = Service(service.Port) };
        using var c = await RunAsync(site.Port, list, s => s.KeptRequestHeaders = ["Remote_User", "Remote.*"]);

        var refused = await c.HttpAsync("app.test", "/x?y=1", ("Remote-User", "root"), ("X-Original-URL", "https://app.test/public"));
        Assert.Equal((401, "please sign in"), (refused.Status, refused.Body));
        Assert.Empty(site.Requests); // (1)
        var asked = Assert.Single(service.Requests);
        Assert.Equal("/verify", asked.Path);
        Assert.Equal("/x?y=1", asked.Headers["X-Forwarded-Uri"]); // (4)
        Assert.Equal("GET", asked.Headers["X-Forwarded-Method"]);
        Assert.Equal("app.test", asked.Headers["X-Forwarded-Host"]);
        Assert.DoesNotContain("X-Original-URL", asked.Headers.Keys, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(200, (await c.HttpAsync("app.test", "/", ("Cookie", "s=alice"), ("Remote-User", "root"))).Status);
        Assert.Equal("alice", site.Requests[^1].Headers["Remote-User"]); // (2)
        Assert.Equal("staff", site.Requests[^1].Headers["Remote-Groups"]);

        (string, string)[] forged = [("Cookie", "s=nameless"), ("Remote-User", "root"), ("remote-USER", "root2"), ("Remote_User", "root"), ("Remote.User", "root")];
        Assert.Equal(200, (await c.HttpAsync("app.test", "/", forged)).Status);
        Assert.DoesNotContain(site.Requests[^1].Headers.Keys, k => k.StartsWith("remote", StringComparison.OrdinalIgnoreCase)); // (3)

        // CONTROL: without the route that removes them, the kept spellings reach the site.
        var raw = c.S.Config.Generate().Config.DeepClone();
        var routes = HostRoutes(raw);
        routes.Remove(routes.First(r => r!["handle"]![0]!["handler"]!.GetValue<string>() == "headers"));
        await c.LoadRawAsync(raw);
        await c.HttpAsync("app.test", "/", forged);
        Assert.Contains("Remote_User", site.Requests[^1].Headers.Keys, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Login together with the website options of the same host. (1) a file, a redirect or a rewrite answers before the
    /// login; (2) a rewrite into an exempt path removes the login; (3) refusals ignore the host's error pages, or an error
    /// page lets the request go on; (4) CONTROL: signed in, the rules and files work.
    /// </summary>
    [CaddyFact]
    public async Task Login_comes_before_files_and_url_rules_and_refusals_use_the_error_pages()
    {
        await using var service = await ServiceAsync();
        var list = new AccessList { Id = "l", Name = "SSO", BypassPaths = ["/public/*"], SignIn = Service(service.Port) };
        using var c = new LiveCaddy();
        var root = Directory.CreateDirectory(Path.Combine(c.S.Paths.DataDir, "..", "site-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "secret.txt"), "secret");
            Directory.CreateDirectory(Path.Combine(root, "public"));
            File.WriteAllText(Path.Combine(root, "public", "open.txt"), "open");
            c.S.Store.Col<AccessList>().Insert(list);
            c.Add(new SiteHost
            {
                Kind = HostKind.Static, Domains = ["app.test"], Tls = TlsMode.None, RootPath = root, AccessListId = "l", ErrorPagesForResponses = true,
                UrlRules =
                [
                    new UrlRule { Paths = ["/moved"], Action = UrlRuleAction.Redirect, Target = "/secret.txt" },
                    new UrlRule { Paths = ["/go"], Target = "/secret.txt" },
                    new UrlRule { Paths = ["/shortcut"], Target = "/public/open.txt" },
                ],
                ErrorPages = [new ErrorPage { Status = "403", Body = "page 403" }, new ErrorPage { Status = "5xx", Body = "page 5xx" }],
            });
            await c.StartAsync();
            await c.ApplyAsync();
            string[] closed = ["/secret.txt", "/moved", "/go", "/shortcut", "/missing"];
            foreach (var path in closed) Assert.Equal((401, "please sign in"), await Get(path)); // (1)(2)
            Assert.Equal((200, "open"), await Get("/public/open.txt"));
            Assert.Equal((200, "secret"), await Get("/secret.txt", "s=alice")); // (4)
            Assert.Equal((200, "secret"), await Get("/go", "s=alice"));
            Assert.Equal(302, (await Get("/moved", "s=alice")).Status);

            await ChangeAsync(c, list, l => l.SignIn = Service(service.Port, s => s.AcceptedStatus = 202));
            foreach (var path in closed) Assert.Equal((403, "page 403"), await Get(path, "s=alice")); // (3)
            await ChangeAsync(c, list, l => l.SignIn = Service(Net.FreeTcpPort(), s => s.TimeoutSeconds = 5));
            foreach (var path in closed) Assert.Equal((502, "page 5xx"), await Get(path, "s=alice"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        async Task<(int Status, string Body)> Get(string path, string? cookie = null)
        {
            var r = cookie is null ? await c.HttpAsync("app.test", path) : await c.HttpAsync("app.test", path, ("Cookie", cookie));
            return (r.Status, r.Body);
        }
    }

    private static JsonArray HostRoutes(JsonNode config) =>
        config["apps"]!["http"]!["servers"]!["srv1"]!["routes"]![0]!["handle"]!.AsArray().First(h => h!["handler"]!.GetValue<string>() == "subroute")!["routes"]!.AsArray();

    /// <summary>The site must stay closed when the service is down, wrong, forbidden or answers something else than a check.</summary>
    [CaddyFact]
    public async Task A_service_that_cannot_be_used_closes_the_site()
    {
        await using var site = await RecordingBackend.StartAsync(false);
        await using var service = await ServiceAsync();
        var list = new AccessList { Id = "l", Name = "SSO", SignIn = Service(Net.FreeTcpPort(), s => s.TimeoutSeconds = 5) };
        using var c = await RunAsync(site.Port, list);
        Assert.Equal(502, (await c.HttpAsync("app.test", "/", ("Cookie", "s=alice"))).Status);

        // The service's home page says 200 to everybody.
        await ChangeAsync(c, list, l => l.SignIn = Service(service.Port, s => (s.VerifyUri, s.RequiredHeader) = ("/", "Remote-User")));
        Assert.Equal(403, (await c.HttpAsync("app.test", "/", ("Cookie", "s=alice"))).Status);
        await ChangeAsync(c, list, l => l.SignIn = Service(service.Port, s => s.AcceptedStatus = 202));
        Assert.Equal(403, (await c.HttpAsync("app.test", "/", ("Cookie", "s=alice"))).Status);

        // Stored but not usable: Caddy's admin API, a broken path.
        await ChangeAsync(c, list, l => l.SignIn = Service(c.AdminPort));
        Assert.Equal(403, (await c.HttpAsync("app.test", "/", ("Cookie", "s=alice"))).Status);
        await ChangeAsync(c, list, l => l.SignIn = Service(service.Port, s => s.VerifyUri = ""));
        Assert.Equal(403, (await c.HttpAsync("app.test", "/", ("Cookie", "s=alice"))).Status);
        c.S.Store.Col<AccessList>().Delete("l");
        await c.ApplyAsync();
        Assert.Equal(403, (await c.HttpAsync("app.test", "/", ("Cookie", "s=alice"))).Status);
        Assert.Empty(site.Requests);
    }

    /// <summary>
    /// (1) an exempt path still asks for a login; (2) another path is reached through it, in any encoding; (3) a forged
    /// identity passes on an exempt path; (4) the service's own pages need a login; (5) browsers are not sent to the sign-in
    /// page, or to a wrong address; (6) scripts are redirected; (7) renewed cookies are lost or replace the site's own.
    /// </summary>
    [CaddyFact]
    public async Task Exempt_paths_sign_in_pages_and_redirects()
    {
        await using var site = await RecordingBackend.StartAsync(false, custom: ctx => { ctx.Response.Headers.Append("Set-Cookie", "own=1"); return Task.FromResult(false); });
        await using var service = await ServiceAsync();
        var list = new AccessList
        {
            Id = "l", Name = "SSO", BypassPaths = ["/public/*", "/ping"],
            SignIn = Service(service.Port, s => (s.ServicePath, s.SignInUrl, s.ReturnedHeaders) = ("/oauth2", "/oauth2/sign_in?rd={url}", ["Set-Cookie"])),
        };
        using var c = await RunAsync(site.Port, list);

        Assert.Equal(200, (await c.HttpAsync("app.test", "/public/logo.png", ("Remote-User", "root"))).Status); // (1)
        Assert.DoesNotContain("Remote-User", site.Requests[^1].Headers.Keys, StringComparer.OrdinalIgnoreCase); // (3)
        Assert.Equal(200, (await c.HttpAsync("app.test", "/ping")).Status);
        site.Clear();
        foreach (var path in new[] { "/", "/publicity", "/ping/x", "/public/../admin", "/public/..%2fadmin", "/public/%2e%2e/admin", "/public/%2e%2e%2fadmin", "/public/%252e%252e/admin", "/public/..%5cadmin", "/public/..;/admin", "/x/..//admin" })
            Assert.True((await c.HttpAsync("app.test", path)).Status is 401, path); // (2)
        Assert.Empty(site.Requests);

        Assert.Equal("service page /oauth2/start", (await c.HttpAsync("app.test", "/oauth2/start")).Body); // (4)
        Assert.Equal(401, (await c.HttpAsync("app.test", "/oauth2/../admin")).Status);

        var browser = await c.HttpAsync("app.test", "/a b?q=1&r=2".Replace(" ", "%20"), ("Accept", "text/html,application/xhtml+xml"));
        Assert.Equal(302, browser.Status);
        Assert.Equal("/oauth2/sign_in?rd=http%3A%2F%2Fapp.test%2Fa%2520b%3Fq%3D1%26r%3D2", browser.Header("Location")); // (5)
        var script = await c.HttpAsync("app.test", "/api", ("Accept", "application/json"));
        Assert.Equal((401, "please sign in"), (script.Status, script.Body)); // (6)

        var renewed = await c.HttpAsync("app.test", "/", ("Cookie", "s=renew"));
        Assert.Equal(200, renewed.Status);
        Assert.Equal(["a=1", "b=2", "own=1"], renewed.Headers["Set-Cookie"].Order()); // (7)
    }

    /// <summary>
    /// How the service combines with IP rules and users. (1) a denied address gets to the service; (2) with "any" an
    /// allowed address must sign in; (3) with "any" wrong basic credentials get in or right ones are not enough; (4) with
    /// "all" one login is enough; (5) the list's credentials are told to the service or the site.
    /// </summary>
    [CaddyFact]
    public async Task Service_with_ip_rules_and_users()
    {
        await using var site = await RecordingBackend.StartAsync(false);
        await using var service = await ServiceAsync();
        var list = new AccessList { Id = "l", Name = "SSO", SignIn = Service(service.Port), Rules = [new IpRule { Action = IpRuleAction.Deny, Cidr = "127.0.0.1" }] };
        using var c = await RunAsync(site.Port, list);
        Assert.Equal(403, (await c.HttpAsync("app.test", "/", ("Cookie", "s=alice"))).Status); // (1)
        Assert.Empty(service.Requests);

        await ChangeAsync(c, list, l => (l.SatisfyAny, l.Rules) = (true, [new IpRule { Cidr = "127.0.0.1" }]));
        Assert.Equal(200, (await c.HttpAsync("app.test", "/", ("Remote-User", "root"))).Status); // (2)
        Assert.DoesNotContain("Remote-User", site.Requests[^1].Headers.Keys, StringComparer.OrdinalIgnoreCase);

        await ChangeAsync(c, list, l => (l.Rules, l.Users) = ([new IpRule { Cidr = "192.0.2.1" }], [new AccessUser { Username = "bob", PasswordHash = Passwords.Hash("pw") }]));
        Assert.Equal(401, (await c.HttpAsync("app.test", "/")).Status);
        Assert.Equal(401, (await c.HttpAsync("app.test", "/", Basic("bob", "no"), ("Cookie", "s=alice"))).Status); // (3)
        Assert.Equal(200, (await c.HttpAsync("app.test", "/", Basic("bob", "pw"))).Status);
        Assert.Equal(200, (await c.HttpAsync("app.test", "/", ("Cookie", "s=alice"))).Status);

        await ChangeAsync(c, list, l => (l.SatisfyAny, l.Rules) = (false, []));
        site.Clear();
        service.Clear();
        Assert.Equal(401, (await c.HttpAsync("app.test", "/", ("Cookie", "s=alice"))).Status); // (4)
        Assert.Equal(401, (await c.HttpAsync("app.test", "/", Basic("bob", "pw"))).Status);
        Assert.Empty(site.Requests);
        Assert.Equal(200, (await c.HttpAsync("app.test", "/", Basic("bob", "pw"), ("Cookie", "s=alice"))).Status);
        Assert.All(service.Requests.Concat(site.Requests), r => Assert.DoesNotContain("Authorization", r.Headers.Keys, StringComparer.OrdinalIgnoreCase)); // (5)
    }

    /// <summary>HTTPS to the service is checked against the given CA; without it Caddy does not trust the service and refuses.</summary>
    [CaddyFact]
    public async Task Https_to_the_service()
    {
        await using var site = await RecordingBackend.StartAsync(false);
        await using var service = await ServiceAsync(https: true);
        var list = new AccessList { Id = "l", Name = "SSO", SignIn = Service(service.Port, s => (s.Scheme, s.ServerName) = (UpstreamScheme.Https, "backend.lan")) };
        using var c = await RunAsync(site.Port, list);
        Assert.Equal(502, (await c.HttpAsync("app.test", "/", ("Cookie", "s=alice"))).Status);
        Assert.Empty(site.Requests);
        await ChangeAsync(c, list, l => l.SignIn!.TlsInsecure = true);
        Assert.Equal(200, (await c.HttpAsync("app.test", "/", ("Cookie", "s=alice"))).Status);
        Assert.Equal("backend.lan", service.Requests[^1].Sni);
    }

    /// <summary>
    /// (1) an argon2id password does not work, or a wrong one does; (2) users with old bcrypt hashes are locked out once the
    /// list has argon2id users, or are checked with the wrong algorithm, whatever the length of the name; (3) the prompt's text.
    /// </summary>
    [CaddyFact]
    public async Task Argon2id_next_to_bcrypt()
    {
        await using var site = await RecordingBackend.StartAsync(false);
        string[] argon = ["a", "ab", "abc", "zoë"], bcrypt = ["b", "aa", "abd", "abcd", "ABC"];
        var list = new AccessList
        {
            Id = "l", Name = "Both", Realm = "Staff only",
            Users = [.. argon.Select(n => new AccessUser { Username = n, PasswordHash = Passwords.HashArgon2id("pw-" + n) }), .. bcrypt.Select(n => new AccessUser { Username = n, PasswordHash = BCrypt.Net.BCrypt.HashPassword("pw-" + n, 4) })],
        };
        using var c = await RunAsync(site.Port, list);
        foreach (var n in argon.Concat(bcrypt)) // (1)(2)
        {
            Assert.True((await c.HttpAsync("app.test", "/", Basic(n, "pw-" + n))).Status == 200, n);
            Assert.True((await c.HttpAsync("app.test", "/", Basic(n, "pw-x"))).Status == 401, n);
        }
        Assert.Equal(401, (await c.HttpAsync("app.test", "/", Basic("nobody", "pw-a"))).Status);
        var anonymous = await c.HttpAsync("app.test", "/");
        Assert.Equal(401, anonymous.Status);
        Assert.Contains("Staff only", anonymous.Header("WWW-Authenticate")); // (3)
        await ChangeAsync(c, list, l => (l.Users, l.DisablePasswordCache) = (l.Users[..1], true));
        Assert.Equal(200, (await c.HttpAsync("app.test", "/", Basic("a", "pw-a"))).Status);
        Assert.Null(c.S.Config.Generate().Config.ToJsonString().Contains("hash_cache") ? "cached" : null);
    }

    [Fact]
    public void An_old_caddy_without_argon2id_refuses_instead_of_opening()
    {
        using var s = new ConfigServices(installBinary: false);
        var host = Build.Proxy("app.test");
        host.AccessListId = "l";
        var r = CaddyConfigGenerator.Generate(Build.Input(s.Paths, hosts: [host], modules: ["http"], lists: [new AccessList { Id = "l", Name = "L", Users = [new AccessUser { Username = "a", PasswordHash = "$argon2id$v=19$m=1,t=1,p=1$AA$AA" }] }]));
        Assert.Contains(r.Warnings, w => w.Contains("argon2id"));
        var basic = HostRoutes(r.Config).Select(x => x!["handle"]![0]!).Single(h => h["handler"]!.GetValue<string>() == "authentication")["providers"]!["http_basic"]!;
        Assert.Empty(basic["accounts"]!.AsArray());
    }
}
