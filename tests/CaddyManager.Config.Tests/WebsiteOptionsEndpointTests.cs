using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using CaddyManager.Core;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Tests;

/// <summary>Validation, roles, folder rules and the PHP check of the website options, through the HTTP API.</summary>
public sealed class WebsiteOptionsEndpointTests
{
    private static readonly JsonSerializerOptions Json = JsonDefaults.Api;

    private static async Task<(HttpStatusCode Status, JsonNode Body)> Send(ApiHost api, HttpMethod method, string url, object body, string role = "admin")
    {
        using var req = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body, options: Json) };
        req.Headers.Add("X-Test-Role", role);
        using var res = await api.Client.SendAsync(req);
        return (res.StatusCode, JsonNode.Parse(await res.Content.ReadAsStringAsync()) ?? new JsonObject());
    }

    private static SiteHost Site(Action<SiteHost>? change = null, HostKind kind = HostKind.Static)
    {
        var h = new SiteHost { Kind = kind, Domains = ["site.example.com"], Tls = TlsMode.None, RootPath = @"D:\www\site", ResponseBody = "x" };
        change?.Invoke(h);
        return h;
    }

    [Fact]
    public async Task Invalid_values_name_their_field()
    {
        await using var api = ApiHost.Start();
        async Task Refused(string field, Action<SiteHost> change, HostKind kind = HostKind.Static)
        {
            var (status, body) = await Send(api, HttpMethod.Post, "/api/hosts", Site(change, kind));
            Assert.True(status == HttpStatusCode.BadRequest && body["errors"]?[field] is not null, $"{field}: {status} {body.ToJsonString()}");
        }
        await Refused("php.addresses", h => h.Php = new PhpOptions { Enabled = true });
        await Refused("php.addresses", h => h.Php = new PhpOptions { Enabled = true, Addresses = ["C:\\php\\php-cgi.exe"] });
        await Refused("php.addresses", h => h.Php = new PhpOptions { Enabled = true, Addresses = ["localhost:" + api.Store.GetSettings<CaddySettings>().AdminListen.Split(':')[1]] });
        await Refused("php.index", h => h.Php = new PhpOptions { Enabled = true, Addresses = ["127.0.0.1:9000"], Index = "index.html" });
        await Refused("php.env", h => h.Php = new PhpOptions { Enabled = true, Addresses = ["127.0.0.1:9000"], Env = new() { ["A"] = "{file.C:\\secret.txt}" } });
        await Refused("spaFallback", h => { h.SpaFallback = true; h.Php = new PhpOptions { Enabled = true, Addresses = ["127.0.0.1:9000"] }; });
        await Refused("templates.enabled", h => { h.Templates = new TemplateOptions { Enabled = true }; h.Php = new PhpOptions { Enabled = true, Addresses = ["127.0.0.1:9000"] }; });
        await Refused("files.hidden", h => h.Files = new WebsiteFileOptions { Hidden = ["../x"] });
        await Refused("files.browseSort", h => h.Files = new WebsiteFileOptions { BrowseSort = "color" });
        await Refused("files.browseTemplatePath", h => h.Files = new WebsiteFileOptions { BrowseTemplatePath = @"C:\Windows\x.html" });
        await Refused("compressionOptions.gzipLevel", h => h.CompressionOptions = new CompressionOptions { GzipLevel = 12 });
        await Refused("maxRequestBodyKb", h => h.MaxRequestBodyKb = -1);
        await Refused("errorPages[0].status", h => h.ErrorPages = [new ErrorPage { Status = "200" }]);
        await Refused("errorPages[0].filePath", h => h.ErrorPages = [new ErrorPage { Status = "404", Kind = ErrorPageKind.File, FilePath = @"D:\www\404.php" }]);
        await Refused("errorPages[0].filePath", h => h.ErrorPages = [new ErrorPage { Status = "404", Kind = ErrorPageKind.File, FilePath = Path.Combine(api.Env.Paths.DataDir, "404.html") }], HostKind.Response);
        await Refused("errorPages[0].redirectUrl", h => h.ErrorPages = [new ErrorPage { Status = "404", Kind = ErrorPageKind.Redirect, RedirectUrl = "//evil" }]);
        await Refused("urlRules[0].target", h => h.UrlRules = [new UrlRule { Paths = ["/a"] }], HostKind.Response);
        await Refused("urlRules[0].paths", h => h.UrlRules = [new UrlRule { Paths = ["a b"], Target = "/x" }]);
        await Refused("urlRules[0].replacements[1].find", h => h.UrlRules = [new UrlRule { Replacements = [new() { Find = "a" }, new() { Regex = true, Find = "(" }] }]);
        await Refused("urlRules[0].replacements[0].replace", h => h.UrlRules = [new UrlRule { Replacements = [new() { Find = "a", Replace = "{env.PATH}" }] }]);
        await Refused("urlRules[0].replacements[0].limit", h => h.UrlRules = [new UrlRule { Replacements = [new() { Find = "a", Limit = 0 }] }]);
        await Refused("urlRules[0].queryChanges[0].value", h => h.UrlRules = [new UrlRule { QueryChanges = [new() { Kind = QueryChangeKind.Rename, Name = "a" }] }]);
        await Refused("urlRules[0].queryChanges[0].find", h => h.UrlRules = [new UrlRule { QueryChanges = [new() { Kind = QueryChangeKind.Replace, Name = "*", Value = "x" }] }]);
        await Refused("urlRules[0].queryChanges[0].name", h => h.UrlRules = [new UrlRule { QueryChanges = [new() { Name = "{file.C:\\x}", Value = "x" }] }]);
        await Refused("urlRules[0].pathRegex", h => h.UrlRules = [new UrlRule { PathRegex = "^/(?!x)", Target = "/x" }]);
        await Refused("urlRules[0].statusCode", h => h.UrlRules = [new UrlRule { Action = UrlRuleAction.Redirect, Target = "/x", StatusCode = 200 }]);

        var (settings, answer) = await Send(api, HttpMethod.Put, "/api/settings/caddy", new { errorPages = new[] { new { status = "404", kind = "file", filePath = Path.Combine(api.Env.Paths.DataDir, "x.html") } } });
        Assert.True(settings == HttpStatusCode.BadRequest && answer["errors"]?["errorPages[0].filePath"] is not null, answer.ToJsonString());
    }

    [Fact]
    public async Task Operators_cannot_change_what_php_runs()
    {
        await using var api = ApiHost.Start();
        static SiteHost Php(Action<PhpOptions>? change = null) => Site(h => { h.Php = new PhpOptions { Enabled = true, Addresses = ["127.0.0.1:1"] }; change?.Invoke(h.Php); });
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(api, HttpMethod.Post, "/api/hosts", Php(p => p.Env["PHP_VALUE"] = "auto_prepend_file=x"), "operator")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(api, HttpMethod.Post, "/api/hosts", Php(p => p.RootPath = "/etc"), "operator")).Status);
        var (created, body) = await Send(api, HttpMethod.Post, "/api/hosts", Php(p => p.Env["APP"] = "x"));
        Assert.Equal(HttpStatusCode.OK, created);
        var url = "/api/hosts/" + body["item"]!["id"]!.GetValue<string>();
        // Everything else stays theirs, as long as the variables come back unchanged.
        Assert.Equal(HttpStatusCode.OK, (await Send(api, HttpMethod.Put, url, Php(p => { p.Env["APP"] = "x"; p.ReadTimeoutSeconds = 60; }), "operator")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(api, HttpMethod.Put, url, Php(p => p.Env["APP"] = "y"), "operator")).Status);
    }

    [Fact]
    public async Task Saving_tells_when_php_does_not_answer()
    {
        await using var api = ApiHost.Start();
        using var php = new FakeFastCgi();
        async Task<string> Warnings(string address)
        {
            var (status, body) = await Send(api, HttpMethod.Post, "/api/hosts", Site(h => { h.Domains = [$"p{address.Split(':')[1]}.example.com"]; h.Php = new PhpOptions { Enabled = true, Addresses = [address] }; }));
            Assert.True(status == HttpStatusCode.OK, body.ToJsonString()); // saved either way
            return body["apply"]!["warnings"]!.ToJsonString();
        }
        Assert.DoesNotContain("PHP at", await Warnings(php.Address));
        var stopped = $"127.0.0.1:{Net.FreeTcpPort()}";
        var text = await Warnings(stopped);
        Assert.Contains($"PHP at {stopped} cannot be reached", text);
        Assert.Contains("502", text);
    }
}
