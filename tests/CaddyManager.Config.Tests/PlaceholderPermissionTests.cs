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
}
