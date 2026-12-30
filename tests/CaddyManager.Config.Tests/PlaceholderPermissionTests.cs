using System.Net;
using System.Text.Json.Nodes;

namespace CaddyManager.Config.Tests;

/// <summary>Placeholders that show data of this server are for administrators, in every text an operator can save.</summary>
public sealed class PlaceholderPermissionTests
{
    private const string FileText = "{file.note.txt}";

    private static object Response(string body = "x", string? response = null, string? request = null) => new
    {
        kind = "response", domains = new[] { "x.example.com" }, tls = "none", responseStatus = 200, responseBody = body,
        responseHeaders = response is null ? [] : new[] { new { action = "set", name = "X-A", value = response } },
        requestHeaders = request is null ? [] : new[] { new { action = "set", name = "X-A", value = request } },
    };

    private static async Task<HttpStatusCode> Post(ApiHost api, string url, object body, string role) => (await api.SendAsync(HttpMethod.Post, url, body, role)).StatusCode;

    [Fact]
    public async Task Operators_cannot_add_them_to_a_host_stream_or_access_list()
    {
        await using var api = ApiHost.Start();
        var redirect = new { kind = "redirect", domains = new[] { "x.example.com" }, tls = "none", redirectTarget = "https://example.com/{env.TOKEN}" };
        var list = new { name = "L", bypassPaths = new[] { "/" + FileText }, users = new[] { new { username = "u", password = "long-enough-1" } } };
        foreach (var body in new[] { Response(FileText), Response("a {env.TOKEN} b"), Response(response: FileText), Response(request: "{ FILE.x}"), redirect })
            Assert.Equal(HttpStatusCode.Forbidden, await Post(api, "/api/hosts", body, "operator"));
        // The fields of lists and streams refuse braces by themselves today; what counts is that nothing is saved.
        var stream = new { listenPort = 5432, upstreamHost = FileText, upstreamPort = 5432, notes = "n" };
        Assert.Contains(await Post(api, "/api/access-lists", list, "operator"), new[] { HttpStatusCode.BadRequest, HttpStatusCode.Forbidden });
        Assert.Contains(await Post(api, "/api/streams", stream, "operator"), new[] { HttpStatusCode.BadRequest, HttpStatusCode.Forbidden });
        Assert.Equal(HttpStatusCode.Forbidden, await Post(api, "/api/streams", new { listenPort = 5432, upstreamHost = "db", upstreamPort = 5432, notes = FileText }, "operator"));

        Assert.Equal(HttpStatusCode.OK, await Post(api, "/api/hosts", Response("{http.request.host} {\"file\": 1}"), "operator"));
    }

    [Fact]
    public async Task An_operator_keeps_what_an_administrator_added_but_cannot_move_it()
    {
        await using var api = ApiHost.Start();
        var created = await api.SendAsync(HttpMethod.Post, "/api/hosts", Response(request: FileText), "admin");
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var url = "/api/hosts/" + JsonNode.Parse(await created.Content.ReadAsStringAsync())!["item"]!["id"]!.GetValue<string>();
        async Task<HttpStatusCode> Put(object body, string role = "operator") => (await api.SendAsync(HttpMethod.Put, url, body, role)).StatusCode;

        Assert.Equal(HttpStatusCode.OK, await Put(Response("changed", request: FileText)));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(Response(response: FileText)));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(Response(request: FileText.Replace("note", "other"))));
        Assert.Equal(HttpStatusCode.OK, await Put(Response(response: FileText), "admin"));
    }

    [Fact]
    public async Task Variables_stay_allowed_in_paths()
    {
        await using var api = ApiHost.Start();
        object Proxy(string path) => new
        {
            kind = "proxy", domains = new[] { "p.example.com" }, tls = "none", upstreams = new[] { new { host = "10.0.0.8", port = 80 } },
            locations = new[] { new { path, upstreams = new[] { new { host = "10.0.0.9", port = 80 } } } },
        };
        Assert.Equal(HttpStatusCode.Forbidden, await Post(api, "/api/hosts", Proxy("/{file.x}"), "operator"));
        var allowed = await api.SendAsync(HttpMethod.Post, "/api/hosts", Proxy("/{env.API_PREFIX}"), "operator");
        Assert.True(allowed.StatusCode == HttpStatusCode.OK, await allowed.Content.ReadAsStringAsync());
    }

    private static async Task<(HttpStatusCode Status, string Url)> Create(ApiHost api, object body, string role = "admin")
    {
        var r = await api.SendAsync(HttpMethod.Post, "/api/hosts", body, role);
        return (r.StatusCode, r.IsSuccessStatusCode ? "/api/hosts/" + JsonNode.Parse(await r.Content.ReadAsStringAsync())!["item"]!["id"]!.GetValue<string>() : "");
    }

    [Fact]
    public async Task A_variable_in_a_path_is_the_only_exception()
    {
        await using var api = ApiHost.Start();
        object Proxy(string path, string name = "X-A", string value = "1") => new
        {
            kind = "proxy", domains = new[] { "p.example.com" }, tls = "none", upstreams = new[] { new { host = "10.0.0.8", port = 80 } },
            responseHeaders = new[] { new { action = "set", name, value } },
            locations = new[] { new { path, upstreams = new[] { new { host = "10.0.0.9", port = 80 } } } },
        };
        Assert.Equal(HttpStatusCode.Forbidden, await Post(api, "/api/hosts", Proxy("/{env.A}{http.request.host}"), "operator"));
        Assert.Equal(HttpStatusCode.Forbidden, await Post(api, "/api/hosts", Proxy("/[{env.A}]"), "operator"));
        Assert.Equal(HttpStatusCode.Forbidden, await Post(api, "/api/hosts", Proxy("/a", "Path", "{env.A}"), "operator"));
        Assert.Contains(CaddyManager.Core.ServerPlaceholders.Find(new { php = new { env = new Dictionary<string, string> { ["{env.A}"] = "x" } } }), f => f.Text == "{env.A}");
        Assert.Contains(CaddyManager.Core.ServerPlaceholders.Find(new { headers = new[] { new { path = "{env.A}" } } }), f => f.Text == "{env.A}");
    }

    [Fact]
    public async Task An_operator_cannot_send_an_administrators_placeholder_somewhere_else()
    {
        await using var api = ApiHost.Start();
        object Proxy(string upstream, string note, bool location = false) => new
        {
            kind = "proxy", domains = new[] { "p.example.com" }, tls = "none", notes = note,
            upstreams = new[] { new { host = upstream, port = 80 } }, upstreamOptions = new { forwardProxyUrl = "http://proxy.example.com:3128" },
            requestHeaders = new[] { new { action = "set", name = "X-A", value = FileText } },
            locations = location ? new[] { new { path = "/x", upstreams = new[] { new { host = "10.0.0.9", port = 80 } } } } : [],
        };
        var (status, url) = await Create(api, Proxy("10.0.0.8", "a"));
        Assert.Equal(HttpStatusCode.OK, status);
        async Task<HttpStatusCode> Put(object body, string role = "operator") => (await api.SendAsync(HttpMethod.Put, url, body, role)).StatusCode;
        Assert.Equal(HttpStatusCode.OK, await Put(Proxy("10.0.0.8", "b")));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(Proxy("10.0.0.7", "b")));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(Proxy("10.0.0.8", "b", location: true)));
        Assert.Equal(HttpStatusCode.OK, await Put(Proxy("10.0.0.7", "b"), "admin"));

        Assert.Equal(HttpStatusCode.OK, (await api.SendAsync(HttpMethod.Post, url + "/disable", null, "operator")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync(HttpMethod.Post, url + "/enable", null, "operator")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.SendAsync(HttpMethod.Post, url + "/enable", null, "admin")).StatusCode);
    }

    [Fact]
    public async Task Saving_a_host_as_enabled_or_as_another_kind_follows_the_same_rules()
    {
        await using var api = ApiHost.Start();
        object Host(string kind, bool enabled, string upstream = "10.0.0.8", string note = "", string? hostHeader = null, bool insecure = false, string balancing = "roundRobin") => new
        {
            upstreamHostHeader = hostHeader, upstreamTlsInsecure = insecure, loadBalancing = balancing,
            kind, enabled, domains = new[] { "k.example.com" }, tls = "none", notes = note, responseStatus = 200, responseBody = "x",
            upstreams = kind == "proxy" ? new[] { new { host = upstream, port = 80 } } : [],
            requestHeaders = new[] { new { action = "set", name = "X-A", value = FileText } },
        };
        var (status, url) = await Create(api, Host("proxy", false));
        Assert.Equal(HttpStatusCode.OK, status);
        async Task<HttpStatusCode> Put(object body, string role = "operator") => (await api.SendAsync(HttpMethod.Put, url, body, role)).StatusCode;
        Assert.Equal(HttpStatusCode.OK, await Put(Host("proxy", false, note: "changed")));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(Host("proxy", true)));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(Host("proxy", false, hostHeader: "other.example.com")));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(Host("proxy", false, insecure: true)));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(Host("proxy", false, balancing: "random")));

        Assert.Equal(HttpStatusCode.OK, await Put(Host("response", true), "admin"));
        Assert.Equal(HttpStatusCode.OK, await Put(Host("response", true, note: "changed")));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(Host("proxy", true, "10.0.0.7")));
    }

    [Fact]
    public async Task Templates_are_for_administrators()
    {
        await using var api = ApiHost.Start();
        string one = api.Env.WebRoot("one"), two = api.Env.WebRoot("two");
        object Site(string root, bool templates, string? time = null, string note = "", string? page = null, bool enabled = true, string? answer = null) => new
        {
            enabled, urlRules = answer is null ? [] : new[] { new { action = "respond", paths = new[] { "/x" }, body = answer } },
            kind = "static", domains = new[] { "s.example.com" }, tls = "none", rootPath = root, browse = true, browsePlainTimeFormat = time, notes = note,
            templates = new { enabled = templates }, files = new { browseTemplatePath = page },
        };
        Assert.Equal(HttpStatusCode.Forbidden, (await Create(api, Site(one, true), "operator")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Create(api, Site(one, false, page: Path.Combine(one, "list.html")), "operator")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Create(api, Site(one, true, "2006 {{now}}"))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Create(api, Site(one, true, "2006 {.999{now}}"))).Status);
        var (status, url) = await Create(api, Site(one, true, "2006-01-02"));
        Assert.Equal(HttpStatusCode.OK, status);
        async Task<HttpStatusCode> Put(object body) => (await api.SendAsync(HttpMethod.Put, url, body, "operator")).StatusCode;
        Assert.Equal(HttpStatusCode.OK, await Put(Site(one, true, "2006-01-02", "changed")));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(Site(one, true, "2006")));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(Site(two, true, "2006-01-02")));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(Site(one, true, "2006-01-02", answer: "text")));
        Assert.Equal(HttpStatusCode.OK, await Put(Site(two, false, answer: "text")));

        // A disabled site with a listing page of its own: neither the button nor saving it as enabled.
        var page = Path.Combine(two, "list.html");
        Assert.Equal(HttpStatusCode.OK, (await api.SendAsync(HttpMethod.Put, url, Site(two, false, page: page, enabled: false), "admin")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await Put(Site(two, false, page: page)));
        Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync(HttpMethod.Post, url + "/enable", null, "operator")).StatusCode);
    }

    [Fact]
    public void A_stored_time_format_that_would_run_as_a_template_is_left_out()
    {
        using var env = new TempEnv();
        CaddyManager.Core.Models.SiteHost Site(string format, bool templates) => new()
        {
            Id = "h", Kind = CaddyManager.Core.Models.HostKind.Static, Domains = ["s.example.com"], Tls = CaddyManager.Core.Models.TlsMode.None, RootPath = @"D:\srv\www",
            Browse = true, BrowsePlainTimeFormat = format, Templates = new() { Enabled = templates },
        };
        foreach (var (format, templates, used) in new[] { ("2006 {.999{ now }}", true, false), ("2006-01-02", true, true), ("2006 {x}", false, true) })
        {
            var r = CaddyManager.Config.Generation.CaddyConfigGenerator.Generate(Build.Input(env.Paths, new CaddyManager.Core.Models.CaddySettings(), [Site(format, templates)]));
            Assert.Equal(used, r.ToJson().Contains("plain_time_format"));
            Assert.Equal(!used, r.Warnings.Any(w => w.Contains("time format")));
        }
    }
}
