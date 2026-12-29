using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using CaddyManager.Core;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Tests;

/// <summary>Skips when there is no php-cgi: .dev/bin/php-cgi(.exe) or CM_TEST_PHP_CGI.</summary>
public sealed class PhpFactAttribute : FactAttribute
{
    public static readonly string? Path = new[]
    {
        Environment.GetEnvironmentVariable("CM_TEST_PHP_CGI"),
        CaddyBinary.Path is { } caddy ? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(caddy)!, OperatingSystem.IsWindows() ? "php-cgi.exe" : "php-cgi") : null,
    }.FirstOrDefault(File.Exists);

    public PhpFactAttribute()
    {
        if (Path is null) Skip = "php-cgi is not installed (.dev/bin/php-cgi or CM_TEST_PHP_CGI).";
    }
}

/// <summary>
/// End-to-end checks of the website options (WebsiteOptions.cs) against the real Caddy binary. Each has a control: the same
/// request without the option gives another answer.
/// The PHP tests ask above all one thing: is the source of a script ever sent? Ways that could happen: PHP is off, stopped
/// or has no usable address and the file server takes over; other names of a script (upper case, trailing dot, backup copy);
/// a script below /.well-known/; and the reverse, a file that is no script is run ("/image.jpg/x.php").
/// </summary>
public sealed class WebsiteOptionsE2ETests
{
    private const string Host = "site.test", Source = "<?php $password = 'geheim';";

    private sealed record Answer(int Status, string Body, HttpResponseHeaders Headers, HttpContentHeaders Content, byte[] Raw);

    private static async Task<Answer> SendAsync(LiveCaddy c, string target, HttpMethod? method = null, string? body = null, string? accept = null, string host = Host, (string, string)? header = null)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        for (var attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(method ?? HttpMethod.Get, new Uri($"http://127.0.0.1:{c.HttpPort}{target}", new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }));
            req.Headers.Host = host;
            req.Headers.ConnectionClose = true;
            if (accept is not null) req.Headers.TryAddWithoutValidation("Accept-Encoding", accept);
            if (header is var (n, v) && header is not null) req.Headers.TryAddWithoutValidation(n, v);
            if (body is not null) req.Content = new StringContent(body);
            try
            {
                using var res = await http.SendAsync(req);
                var raw = await res.Content.ReadAsByteArrayAsync();
                return new Answer((int)res.StatusCode, Encoding.UTF8.GetString(raw), res.Headers, res.Content.Headers, raw);
            }
            catch (HttpRequestException) when (attempt < 5) { await Task.Delay(200); } // the server of the configuration before is closing
        }
    }

    private static SiteHost Static(string root, Action<SiteHost>? change = null)
    {
        var h = new SiteHost { Id = "site", Kind = HostKind.Static, Domains = [Host], Tls = TlsMode.None, RootPath = root, Compression = false };
        change?.Invoke(h);
        return h;
    }

    private static string Folder(LiveCaddy c, params (string Name, string Text)[] files)
    {
        var root = Path.Combine(Path.GetDirectoryName(c.S.Paths.DataDir.TrimEnd(Path.DirectorySeparatorChar))!, "www-" + Path.GetFileName(c.S.Paths.DataDir.TrimEnd(Path.DirectorySeparatorChar)));
        foreach (var (name, text) in files)
        {
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        return root;
    }

    private static async Task<List<string>> ApplyAsync(LiveCaddy c, SiteHost h)
    {
        Validation.ModelValidation.Normalize(h);
        c.S.Store.Col<SiteHost>().Upsert(h);
        return (await c.ApplyAsync()).Warnings;
    }

    private static Dictionary<string, string> Vars(Answer a) => a.Body.Split('\n').Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);

    // ------------------------------------------------------------------ PHP

    /// <summary>
    /// A site without PHP settings. (1) a script or a copy of it is sent, in any spelling; (2) files that only look similar, or
    /// are offered as downloads, are refused; (3) CONTROL: the files are there, and a custom route can still send one.
    /// </summary>
    [CaddyFact]
    public async Task Script_source_is_not_sent_by_a_site_without_php()
    {
        using var c = new LiveCaddy();
        string[] scripts = ["config.php", "config.php.bak", "config.php~", "config.php.old", "config.php_backup", "config.php - Copy", "config.php.1", "old.php5", "view.phtml", "a.phps", "lib/db.inc"];
        string[] downloads = ["composer.phar", "plugin.php.zip", "plugin.php.tar.gz", "jquery.inc.js", "php.html", "graphphp.txt", "about-php/page.html"];
        var root = Folder(c, [.. scripts.Select(f => (f, Source)), .. downloads.Select(f => (f, "download"))]);
        await c.StartAsync();
        var h = Static(root);
        await ApplyAsync(c, h);
        foreach (var path in scripts.Select(s => "/" + Uri.EscapeDataString(s).Replace("%2F", "/")).Concat(["/CONFIG.PHP", "/config.php.", "/config.php%20", "/config%2ephp", "//config.php", "/x/../config.php", "/config.php/", "/config.php::$DATA", "/config.php/x"]))
        {
            var r = await SendAsync(c, path);
            Assert.False(r.Body.Contains("geheim"), $"{path} sent the source ({r.Status})"); // (1)
            Assert.True(r.Status is 404 or 400, $"{path}: {r.Status}");
        }
        foreach (var f in downloads) Assert.Equal((200, "download"), ((await SendAsync(c, "/" + f)).Status, (await SendAsync(c, "/" + f)).Body)); // (2)

        h.AdvancedRoutesJson = new JsonArray(new JsonObject
        {
            ["match"] = new JsonArray(new JsonObject { ["path"] = new JsonArray("/config.php") }), ["handle"] = new JsonArray(new JsonObject { ["handler"] = "file_server", ["root"] = root }),
        }).ToJsonString();
        await ApplyAsync(c, h);
        Assert.Equal(Source, (await SendAsync(c, "/config.php")).Body); // (3)
        Assert.Equal(404, (await SendAsync(c, "/old.php5")).Status);
    }

    [CaddyFact]
    public async Task Php_runs_scripts_and_their_source_is_never_sent()
    {
        using var c = new LiveCaddy();
        using var php = new FakeFastCgi();
        var root = Folder(c, ("index.php", Source), ("shop/index.php", Source), ("a.php", Source), ("a.php.bak", Source), ("a.php~", Source), ("lib/db.inc", Source), ("page.html", "html"),
            ("photo.jpg", Source), (".env", "DB=geheim"), (".well-known/x.php", Source), ("old.phtml", Source), ("jquery.inc.js", "js"));
        await c.StartAsync();

        var h = Static(root, x => x.Php = new PhpOptions { Enabled = true, Addresses = [php.Address], Env = new() { ["APP_ENV"] = "test", ["HTTP_X_USER"] = "fixed", ["EMPTY"] = "", ["PORT"] = "{http.request.port}" } });
        await ApplyAsync(c, h);
        var v = Vars(await SendAsync(c, "/a.php/extra/path?x=1", HttpMethod.Post, "hello", header: ("X-User", "client")));
        Assert.Equal((Path.Combine(root, "a.php"), "/a.php", "/extra/path", "x=1", "hello", root), (v["SCRIPT_FILENAME"], v["SCRIPT_NAME"], v["PATH_INFO"], v["QUERY_STRING"], v["BODY"], v["DOCUMENT_ROOT"]));
        Assert.Equal(("test", "fixed", ""), (v["APP_ENV"], v["HTTP_X_USER"], v["EMPTY"])); // a request header does not replace the variable
        Assert.Equal("/index.php", Vars(await SendAsync(c, "/no/such/page"))["SCRIPT_NAME"]);
        Assert.Equal("/index.php", Vars(await SendAsync(c, "/photo.jpg/x.php"))["SCRIPT_NAME"]);
        var redirect = await SendAsync(c, "/shop?a=1");
        Assert.Equal((308, "./shop/?a=1"), (redirect.Status, redirect.Headers.Location?.OriginalString));
        Assert.Equal("/shop/index.php", Vars(await SendAsync(c, "/shop/"))["SCRIPT_NAME"]);
        Assert.Equal("html", (await SendAsync(c, "/page.html")).Body);
        Assert.Equal("js", (await SendAsync(c, "/jquery.inc.js")).Body);
        Assert.Equal(404, (await SendAsync(c, "/.env")).Status);

        string[] scripts = ["/a.php", "/a.php?x", "/A.PHP", "/a.php.", "/a.php%20", "/a.php.bak", "/a.php~", "/a%2ephp", "/lib/db.inc", "/old.phtml", "/.well-known/x.php", "/", "/shop/", "/a.php/", "//a.php", "/a.php::$DATA", "/x/../a.php"];
        async Task NeverSource(string when)
        {
            foreach (var s in scripts)
            {
                var a = await SendAsync(c, s);
                Assert.False(a.Body.Contains("geheim"), $"{when}: {s} sent the source ({a.Status})");
            }
        }
        await NeverSource("on");

        // Unknown paths stay 404 without the front controller, and a file that is no script is not run.
        h.Php!.FrontController = false;
        await ApplyAsync(c, h);
        Assert.Equal(404, (await SendAsync(c, "/no/such/page")).Status);
        Assert.Equal(404, (await SendAsync(c, "/no-such.php")).Status);
        var before = php.Seen.Count;
        Assert.Equal(404, (await SendAsync(c, "/photo.jpg/x.php")).Status);
        Assert.Equal(before, php.Seen.Count);
        Assert.Equal("/a.php", Vars(await SendAsync(c, "/a.php"))["SCRIPT_NAME"]);
        await NeverSource("on, without front controller");

        h.Php.Enabled = false;
        await ApplyAsync(c, h);
        Assert.Equal(404, (await SendAsync(c, "/a.php")).Status);
        Assert.Equal("html", (await SendAsync(c, "/page.html")).Body);
        await NeverSource("off");

        (h.Php.Enabled, h.Php.FrontController) = (true, true);
        await ApplyAsync(c, h);
        php.Dispose();
        Assert.Equal(502, (await SendAsync(c, "/a.php")).Status);
        await NeverSource("stopped");

        // A stored address that is not usable (here the admin API) is left out with a warning.
        h.Php.Addresses = [$"127.0.0.1:{c.AdminPort}"];
        Assert.Contains(await ApplyAsync(c, h), w => w.Contains("PHP address") && w.Contains("admin API"));
        await NeverSource("without a usable address");
    }

    [CaddyFact]
    public async Task Php_details()
    {
        using var c = new LiveCaddy();
        using var one = new FakeFastCgi();
        var two = new FakeFastCgi();
        var root = Folder(c, ("start.php5", Source), ("a.php5", Source), ("b.php", Source));
        var h = Static(root, x => x.Php = new PhpOptions
        {
            Enabled = true, Addresses = [one.Address, two.Address], Index = "start.php5", Extensions = ["php5"], RootPath = "/remote/www", LogErrors = true, ReadTimeoutSeconds = 1,
        });
        await c.StartAsync();
        await ApplyAsync(c, h);
        one.Stderr = two.Stderr = "PHP Warning: e2e-stderr";
        var v = Vars(await SendAsync(c, "/unknown"));
        Assert.Equal("/start.php5", v["SCRIPT_NAME"]);
        Assert.EndsWith("/remote/www/start.php5", v["SCRIPT_FILENAME"].Replace('\\', '/')); // Caddy adds the current drive on Windows
        Assert.Equal(404, (await SendAsync(c, "/b.php")).Status); // not one of the extensions: refused, not sent
        Assert.True(await Wait.For(() => Task.FromResult(c.ProcessLog().Contains("e2e-stderr")), TimeSpan.FromSeconds(5)));

        for (var i = 0; i < 10; i++) await SendAsync(c, "/a.php5");
        Assert.True(!one.Seen.IsEmpty && !two.Seen.IsEmpty, "both servers get requests");
        two.Dispose(); // one of them stops: visitors do not notice
        for (var i = 0; i < 6; i++) Assert.Equal(200, (await SendAsync(c, "/a.php5")).Status);

        one.Delay = TimeSpan.FromSeconds(4);
        var runs = one.Seen.Count;
        var clock = Stopwatch.StartNew();
        Assert.InRange((await SendAsync(c, "/a.php5")).Status, 500, 599);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3.5), "the read timeout ends the request");
        Assert.Equal(runs + 1, one.Seen.Count); // and the script is not started again
    }

    [LinuxCaddyFact("creating a symbolic link needs a privilege on Windows")]
    public async Task Links_are_resolved_for_php_and_shown_in_listings()
    {
        using var c = new LiveCaddy();
        using var php = new FakeFastCgi();
        var root = Folder(c, ("a.php", Source), ("app.js", "plain"), ("list/a.txt", "a"));
        Directory.CreateSymbolicLink(root + "-link", root);
        await c.StartAsync();
        var h = Static(root + "-link", x => x.Php = new PhpOptions { Enabled = true, Addresses = [php.Address] });
        await ApplyAsync(c, h);
        Assert.Equal(root + "-link", Vars(await SendAsync(c, "/a.php"))["DOCUMENT_ROOT"]);
        h.Php!.ResolveRootSymlink = true;
        await ApplyAsync(c, h);
        Assert.Equal(root, Vars(await SendAsync(c, "/a.php"))["DOCUMENT_ROOT"]);

        File.CreateSymbolicLink(Path.Combine(root, "list", "link.txt"), Path.Combine(root, "app.js"));
        h = Static(root, x => { x.Browse = true; x.Files = new WebsiteFileOptions { BrowseSort = "name" }; });
        await ApplyAsync(c, h);
        Assert.DoesNotContain("app.js", (await SendAsync(c, "/list/")).Body);
        h.Files!.BrowseRevealSymlinks = true;
        await ApplyAsync(c, h);
        Assert.Contains("app.js", (await SendAsync(c, "/list/")).Body);
    }

    /// <summary>The same against PHP itself (.dev/bin/php-cgi or CM_TEST_PHP_CGI), including the check that runs when a host is saved.</summary>
    [PhpFact]
    public async Task Real_php_cgi_serves_the_site_and_answers_the_probe()
    {
        var exe = PhpFactAttribute.Path!;
        using var c = new LiveCaddy();
        var root = Folder(c, ("index.php", "<?php echo 'front:', $_SERVER['REQUEST_URI'];"), ("form.php", "<?php header('X-Php: ' . PHP_MAJOR_VERSION); http_response_code(201); echo $_POST['a'] ?? '-', '|', $_SERVER['PATH_INFO'] ?? '', '|', getenv('APP') ?: $_SERVER['APP'];"),
            ("evil.jpg", "<?php echo 'executed';"));
        var port = Net.FreeTcpPort();
        Assert.Contains("cannot be reached", await FastCgiProbe.CheckAsync("127.0.0.1", port, TimeSpan.FromSeconds(3)));
        using var process = Process.Start(new ProcessStartInfo(exe, ["-b", $"127.0.0.1:{port}"]) { UseShellExecute = false })!;
        try
        {
            Assert.True(await Wait.For(async () => await FastCgiProbe.CheckAsync("127.0.0.1", port, TimeSpan.FromSeconds(3)) is null, TimeSpan.FromSeconds(15)), "php-cgi answers the probe");
            await c.StartAsync();
            var h = Static(root, x => x.Php = new PhpOptions { Enabled = true, Addresses = [$"127.0.0.1:{port}"], Env = new() { ["APP"] = "cpm" } });
            await ApplyAsync(c, h);
            Assert.Equal("front:/blog/post?x=1", (await SendAsync(c, "/blog/post?x=1")).Body);
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            using var post = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{c.HttpPort}/form.php/info") { Content = new FormUrlEncodedContent([new("a", "b c")]) };
            post.Headers.Host = Host;
            using var res = await http.SendAsync(post);
            Assert.Equal((201, "b c|/info|cpm", true), ((int)res.StatusCode, await res.Content.ReadAsStringAsync(), res.Headers.Contains("X-Php")));
            h.Php!.FrontController = false;
            await ApplyAsync(c, h);
            Assert.DoesNotContain("executed", (await SendAsync(c, "/evil.jpg/x.php")).Body);
        }
        finally { process.Kill(entireProcessTree: true); }

    }

    [CaddyFact]
    public async Task Probe_tells_a_wrong_port_from_php()
    {
        using var c = new LiveCaddy();
        await c.StartAsync();
        Assert.Contains("not a FastCGI server", await FastCgiProbe.CheckAsync("127.0.0.1", c.AdminPort, TimeSpan.FromSeconds(2)) ?? "PHP"); // an HTTP server waits for the rest of the request
        using var php = new FakeFastCgi();
        Assert.Null(await FastCgiProbe.CheckAsync("127.0.0.1", php.Port, TimeSpan.FromSeconds(3)));
    }

    // ------------------------------------------------------------------ files

    [CaddyFact]
    public async Task File_server_options()
    {
        using var c = new LiveCaddy();
        var root = Folder(c, ("app.js", "plain"), ("app.js.gz", "GZ"), ("app.js.br", "BR"), ("app.js.etag", "\"v1\""), ("docs/home.htm", "home"), ("docs/index.html", "index"), ("notes.BAK", "secret"),
            ("private/a.txt", "secret"), ("list/b.txt", "1"), ("list/a.txt", "12345"), ("list/c.txt", "123"), ("tpl/list.html", "custom:{{len .Items}}"));
        await c.StartAsync();
        var h = Static(root, x => x.Browse = true);
        await ApplyAsync(c, h);
        Assert.Equal("plain", (await SendAsync(c, "/app.js", accept: "br, gzip")).Body);
        Assert.Equal("index", (await SendAsync(c, "/docs/")).Body);
        Assert.Equal("secret", (await SendAsync(c, "/private/a.txt")).Body);

        h.Files = new WebsiteFileOptions
        {
            Precompressed = ["br", "gzip"], IndexNames = ["home.htm"], Hidden = ["*.bak", "/private"], EtagExtensions = ["etag"],
            BrowseSort = "size", BrowseDescending = true, BrowseLimit = 2,
        };
        await ApplyAsync(c, h);
        var js = await SendAsync(c, "/app.js", accept: "gzip, br");
        Assert.Equal(("BR", "br"), (js.Body, js.Content.ContentEncoding.Single()));
        Assert.Equal("GZ", (await SendAsync(c, "/app.js", accept: "gzip")).Body);
        Assert.Equal("\"v1\"", (await SendAsync(c, "/app.js")).Headers.ETag?.Tag);
        Assert.Equal("home", (await SendAsync(c, "/docs/")).Body);
        foreach (var hidden in new[] { "/notes.BAK", "/notes.bak", "/private/a.txt", "/PRIVATE/a.txt", "/private", "/private/" }) Assert.Equal(404, (await SendAsync(c, hidden)).Status);
        Assert.DoesNotContain("private", (await SendAsync(c, "/")).Body);
        async Task<List<string>> List() => (await SendAsync(c, "/list/", header: ("Accept", "application/json"))).Body.Split("\"name\":\"").Skip(1).Select(x => x[..x.IndexOf('"')]).ToList();
        Assert.Equal(2, (await List()).Count);
        h.Files.BrowseLimit = null;
        await ApplyAsync(c, h);
        Assert.Equal(["a.txt", "c.txt", "b.txt"], await List());

        h.Files = new WebsiteFileOptions { BrowseTemplatePath = Path.Combine(root, "tpl", "list.html"), StatusCode = 503, CanonicalUris = false };
        await ApplyAsync(c, h);
        Assert.Equal("custom:3", (await SendAsync(c, "/list/")).Body);
        Assert.Equal((503, "plain"), ((await SendAsync(c, "/app.js")).Status, (await SendAsync(c, "/app.js")).Body));
        Assert.Equal("index", (await SendAsync(c, "/docs")).Body);   // no redirect to /docs/
        h.Files = null;
        await ApplyAsync(c, h);
        Assert.Equal(308, (await SendAsync(c, "/docs")).Status);

        // A template in a folder the server must never publish is left out (also on a cluster node with other folders).
        h.Files = new WebsiteFileOptions { BrowseTemplatePath = Path.Combine(c.S.Paths.DataDir, "x.html") };
        Assert.Contains(await ApplyAsync(c, h), w => w.Contains("listing template was not applied"));
    }

    [CaddyFact]
    public async Task Files_first_then_proxy_with_a_custom_route()
    {
        // The documented recipe for pass_thru, which has no field: the file server of a static site is its last handler.
        using var c = new LiveCaddy();
        var root = Folder(c, ("logo.txt", "file"));
        await c.StartAsync();
        await ApplyAsync(c, new SiteHost
        {
            Id = "site", Kind = HostKind.Response, Domains = [Host], Tls = TlsMode.None, ResponseStatus = 200, ResponseBody = "application", Compression = false,
            AdvancedRoutesJson = $$"""[{"handle":[{"handler":"file_server","root":{{System.Text.Json.JsonSerializer.Serialize(root)}},"pass_thru":true}]}]""",
        });
        Assert.Equal("file", (await SendAsync(c, "/logo.txt")).Body);
        Assert.Equal("application", (await SendAsync(c, "/other")).Body);
    }

    [CaddyFact]
    public async Task Templates_are_executed()
    {
        using var c = new LiveCaddy();
        var root = Folder(c, ("a.html", "[[ 1 | add 2 ]] {{ 1 | add 2 }} {{ include \"/part.html\" }}"), ("part.html", "part"), ("a.txt", "{{ 1 | add 2 }}"));
        await c.StartAsync();
        var h = Static(root);
        await ApplyAsync(c, h);
        Assert.Contains("{{ include", (await SendAsync(c, "/a.html")).Body);
        h.Templates = new TemplateOptions { Enabled = true };
        await ApplyAsync(c, h);
        Assert.Equal("[[ 1 | add 2 ]] 3 part", (await SendAsync(c, "/a.html")).Body);
        Assert.Equal("3", (await SendAsync(c, "/a.txt")).Body);
        h.Templates = new TemplateOptions { Enabled = true, MimeTypes = ["text/html"], OpenDelimiter = "[[", CloseDelimiter = "]]" };
        await ApplyAsync(c, h);
        Assert.StartsWith("3 {{ 1", (await SendAsync(c, "/a.html")).Body);
        Assert.Equal("{{ 1 | add 2 }}", (await SendAsync(c, "/a.txt")).Body);
    }

    // ------------------------------------------------------------------ compression, body size

    [CaddyFact]
    public async Task Compression_options()
    {
        using var c = new LiveCaddy();
        var text = string.Join("\n", Enumerable.Range(0, 4000).Select(i => $"line {i * 7919 % 1000} of the text"));
        var root = Folder(c, ("big.html", text), ("small.html", new string('a', 600)), ("data.bin2", text), ("a.css", text));
        await c.StartAsync();
        var h = Static(root, x => x.Compression = true);
        await ApplyAsync(c, h);
        Assert.Equal("zstd", (await SendAsync(c, "/big.html", accept: "gzip, zstd")).Content.ContentEncoding.Single());
        Assert.Equal("gzip", (await SendAsync(c, "/small.html", accept: "gzip")).Content.ContentEncoding.Single());

        async Task<int> Size(CompressionOptions o, string accept)
        {
            h.CompressionOptions = o;
            await ApplyAsync(c, h);
            return (await SendAsync(c, "/big.html", accept: accept)).Raw.Length;
        }
        Assert.True(await Size(new() { GzipLevel = 9 }, "gzip") < await Size(new() { GzipLevel = 1 }, "gzip"), "gzip level");
        Assert.True(await Size(new() { ZstdLevel = "best" }, "zstd") < await Size(new() { ZstdLevel = "fastest" }, "zstd"), "zstd level");
        Assert.Equal(4, await Size(new() { ZstdChecksum = true }, "zstd") - await Size(new() { ZstdChecksum = false }, "zstd"));

        h.CompressionOptions = new() { Encodings = ["gzip"], MinLengthBytes = 1000, ContentTypes = ["text/html"] };
        await ApplyAsync(c, h);
        var big = await SendAsync(c, "/big.html", accept: "gzip, zstd");
        Assert.Equal("gzip", big.Content.ContentEncoding.Single());
        using (var gz = new StreamReader(new GZipStream(new MemoryStream(big.Raw), CompressionMode.Decompress))) Assert.Equal(text, gz.ReadToEnd());
        Assert.Empty((await SendAsync(c, "/small.html", accept: "gzip")).Content.ContentEncoding);
        Assert.Empty((await SendAsync(c, "/a.css", accept: "gzip")).Content.ContentEncoding);
    }

    [CaddyFact]
    public async Task Request_body_limit()
    {
        using var c = new LiveCaddy();
        using var php = new FakeFastCgi();
        var root = Folder(c, ("index.php", ""));
        await c.StartAsync();
        var h = Static(root, x => x.Php = new PhpOptions { Enabled = true, Addresses = [php.Address] });
        var body = new string('x', 3000);
        async Task<int> Post() { await ApplyAsync(c, h); return (await SendAsync(c, "/", HttpMethod.Post, body)).Status; }
        Assert.Equal(200, await Post());
        h.MaxRequestBodyKb = 2;
        Assert.Equal(413, await Post());
        h.MaxRequestBodyKb = 3;
        Assert.Equal(200, await Post());
        c.UpdateSettings(s => s.MaxRequestBodyKb = 1);
        h.MaxRequestBodyKb = null;
        Assert.Equal(413, await Post());
        h.MaxRequestBodyKb = 0;
        Assert.Equal(200, await Post());
    }

    // ------------------------------------------------------------------ rules

    [CaddyFact]
    public async Task Url_rules()
    {
        using var c = new LiveCaddy();
        using var php = new FakeFastCgi();
        var root = Folder(c, ("index.php", ""));
        await c.StartAsync();
        var h = Static(root, x => x.Php = new PhpOptions { Enabled = true, Addresses = [php.Address], Env = new() { ["NOW"] = "{http.request.uri}" } });
        h.UrlRules =
        [
            new() { Paths = ["/old", "/old/*"], Action = UrlRuleAction.Redirect, Target = "https://new.example.com{http.request.uri}", StatusCode = 301 },
            new() { Paths = ["/admin/*"], Methods = ["post"], Action = UrlRuleAction.Respond, StatusCode = 405, Body = "no {x}" },
            new() { Headers = new() { ["X-Bot"] = "bad*" }, Action = UrlRuleAction.Respond },
            new() { Query = new() { ["debug"] = "*" }, Action = UrlRuleAction.Redirect, Target = "/plain" },
            new() { PathRegex = "^/blog/([0-9]{4})/(.+)$", Target = "/index.php?year={http.regexp.rule.1}&post={http.regexp.rule.2}" },
            new() { Paths = ["/api/*"], StripPrefix = "/api", SetQuery = new() { ["v"] = "2" }, DeleteQuery = ["token"] },
            new() { Paths = ["*.asp"], StripSuffix = ".asp", Replacements = [new() { Regex = true, Find = "/+shop", Replace = "/store" }] },
            new() { Paths = ["/a/*"], Replacements = [new() { Find = "/a/", Replace = "/api/" }] },
        ];
        await ApplyAsync(c, h);

        var moved = await SendAsync(c, "/old/x?y=1");
        Assert.Equal((301, "https://new.example.com/old/x?y=1"), (moved.Status, moved.Headers.Location?.OriginalString));
        Assert.Equal((405, "no {x}"), ((await SendAsync(c, "/admin/x", HttpMethod.Post, "a")) is var r ? (r.Status, r.Body) : default));
        Assert.Equal(200, (await SendAsync(c, "/admin/x")).Status);
        Assert.Equal(403, (await SendAsync(c, "/", header: ("X-Bot", "badbot"))).Status);
        Assert.Equal(200, (await SendAsync(c, "/", header: ("X-Bot", "good"))).Status);
        Assert.Equal((302, "/plain"), ((await SendAsync(c, "/?debug=1")) is var d ? (d.Status, d.Headers.Location?.OriginalString) : default));
        Assert.Equal("year=2024&post=hello", Vars(await SendAsync(c, "/blog/2024/hello"))["QUERY_STRING"]);
        // The rewritten path reaches PHP through the front controller; the query shows the other changes.
        Assert.Equal("v=2&x=1", Vars(await SendAsync(c, "/api/users?x=1&token=s"))["QUERY_STRING"].Split('&').Order().Aggregate((a, b) => a + "&" + b));
        Assert.Equal("/api/users", Vars(await SendAsync(c, "/api/users"))["REQUEST_URI"]);

        // Where the path itself is visible: a fixed answer that names it. Only the first matching rule is used, so "/a/x"
        // becomes "/api/x" and the prefix of the rule before is not stripped.
        var echo = new SiteHost { Id = "echo", Kind = HostKind.Response, Domains = ["echo.test"], Tls = TlsMode.None, ResponseStatus = 200, ResponseBody = "{http.request.uri}", Compression = false, UrlRules = h.UrlRules[5..] };
        await ApplyAsync(c, echo);
        async Task<string> Echo(string t) => (await SendAsync(c, t, host: "echo.test")).Body;
        Assert.Equal("/users?v=2", await Echo("/api/users?token=s"));
        Assert.Equal("/store/x", await Echo("/shop/x.asp"));
        Assert.Equal("/api/x", await Echo("/a/x"));
        Assert.Equal("/other", await Echo("/other"));
    }

    /// <summary>(1) only the first of several changes is made; (2) braces, "$1" or the "*" parameter get another meaning; (3) the order of a kind is lost.</summary>
    [CaddyFact]
    public async Task Rules_with_several_replacements_and_query_changes()
    {
        using var c = new LiveCaddy();
        await c.StartAsync();
        var h = new SiteHost { Id = "echo", Kind = HostKind.Response, Domains = [Host], Tls = TlsMode.None, ResponseStatus = 200, ResponseBody = "{http.request.uri}", Compression = false };
        async Task<string> Echo(string target, params UrlReplacement[] replacements) { h.UrlRules = [new() { Replacements = [.. replacements] }]; await ApplyAsync(c, h); return Uri.UnescapeDataString((await SendAsync(c, target)).Body); }
        async Task<string> Query(string query, params QueryChange[] changes)
        {
            h.UrlRules = [new() { QueryChanges = [.. changes] }];
            await ApplyAsync(c, h);
            return Uri.UnescapeDataString((await SendAsync(c, "/p?" + query)).Body)["/p?".Length..];
        }
        static UrlReplacement Text(string find, string replace, int? limit = null) => new() { Find = find, Replace = replace, Limit = limit };
        static UrlReplacement Re(string find, string replace) => new() { Regex = true, Find = find, Replace = replace };

        Assert.Equal("/a/b/a?x=a", await Echo("/a/b/a?x=a", Text("zzz", "y")));
        Assert.Equal("/one/two/one?x=one", await Echo("/a/b/a?x=a", Text("a", "one"), Text("b", "two")));
        Assert.Equal("/c/c/c?x=c", await Echo("/a/b/a?x=a", Text("a", "b"), Text("b", "c"))); // each on the result of the one before
        Assert.Equal("/z/b/a?x=z", await Echo("/a/b/a?x=a", Text("a", "z", 1)));               // path and query are counted on their own
        Assert.Equal("/b-7/x?q=a7", await Echo("/a7/x/?q=a7", Re("a([0-9])", "b-$1"), Re("/$", "")));
        Assert.Equal("/{id}/site.test", await Echo("/x/y", Text("x", "{id}"), Text("y", "{http.request.host}")));

        static QueryChange Ch(QueryChangeKind kind, string name, string value, string? find = null, bool regex = false) => new() { Kind = kind, Name = name, Value = value, Find = find, Regex = regex };
        Assert.Equal("b=1&c=2", await Query("a=1&c=2", Ch(QueryChangeKind.Rename, "a", "b")));
        Assert.Equal("c=1", await Query("a=1", Ch(QueryChangeKind.Rename, "a", "b"), Ch(QueryChangeKind.Rename, "b", "c")));
        Assert.Equal("a=1&a=2&a={x}", await Query("a=1", Ch(QueryChangeKind.Add, "a", "2"), Ch(QueryChangeKind.Add, "a", "{x}")));
        Assert.Equal("a=one+two&b=x1", await Query("a=1+2&b=x1", Ch(QueryChangeKind.Replace, "a", "one", "1"), Ch(QueryChangeKind.Replace, "a", "two", "2")));
        Assert.Equal("a=1-&b=2-", await Query("a=1&b=2", Ch(QueryChangeKind.Replace, "*", "$1-", "([0-9])", regex: true)));
        Assert.Equal("a=$1", await Query("a=x", Ch(QueryChangeKind.Replace, "a", "$1", "x"))); // no group in a plain text
        // Empty values, which the database returns as null.
        Assert.Equal("/b?x=", await Echo("/ab?x=a", Text("a", "")));
        h.UrlRules = [new() { SetQuery = new() { ["b"] = "" }, QueryChanges = [Ch(QueryChangeKind.Add, "c", ""), Ch(QueryChangeKind.Replace, "a", "", "1")] }];
        await ApplyAsync(c, h);
        Assert.Equal("/?a=&b=&c=", (await SendAsync(c, "/?a=1")).Body);
        // Rename runs before set and add, replace after them, delete last.
        h.UrlRules = [new() { SetQuery = new() { ["b"] = "s" }, DeleteQuery = ["c"], QueryChanges = [Ch(QueryChangeKind.Replace, "b", "S", "s"), Ch(QueryChangeKind.Add, "b", "ss"), Ch(QueryChangeKind.Rename, "a", "b")] }];
        await ApplyAsync(c, h);
        Assert.Equal("/?b=S&b=SS", (await SendAsync(c, "/?a=1&c=3")).Body);
    }

    // ------------------------------------------------------------------ error pages

    [CaddyFact]
    public async Task Error_pages_for_caddys_own_errors()
    {
        using var c = new LiveCaddy();
        var root = Folder(c, ("index.html", "home"), (".env", "x"), ("errors/404.html", "<h1>gone</h1>"));
        await c.StartAsync();
        var h = Static(root, x => x.ResponseHeaders = [new HeaderOp { Name = "X-Site", Value = "yes" }]);
        await ApplyAsync(c, h);
        Assert.Equal((404, ""), ((await SendAsync(c, "/nothing")) is var plain ? (plain.Status, plain.Body) : default));

        h.ErrorPages = [new() { Status = "404", Kind = ErrorPageKind.File, FilePath = Path.Combine(root, "errors", "404.html") }];
        c.UpdateSettings(s => s.ErrorPages = [new() { Status = "4xx 5xx", Body = "global {http.error.status_code}", ContentType = "text/plain" }]);
        await ApplyAsync(c, h);
        foreach (var t in new[] { "/nothing", "/.env", "/sub/dir/x" })
        {
            var a = await SendAsync(c, t);
            Assert.Equal((404, "<h1>gone</h1>", "text/html"), (a.Status, a.Body, a.Content.ContentType?.MediaType));
            Assert.Equal("yes", a.Headers.GetValues("X-Site").Single());
        }
        Assert.Equal("home", (await SendAsync(c, "/")).Body);
        Assert.Equal((405, "global 405"), ((await SendAsync(c, "/", HttpMethod.Post, "x")) is var post ? (post.Status, post.Body) : default));
        Assert.Equal((404, "global 404"), ((await SendAsync(c, "/", host: "unknown.test")) is var u ? (u.Status, u.Body) : default));

        // Another host: a refusal of its access list, a backend that is down, a redirect, another status.
        c.S.Store.Col<AccessList>().Insert(new AccessList { Id = "none", Name = "none", Rules = [new IpRule { Action = IpRuleAction.Deny, Cidr = "all" }] });
        var proxy = Build.Proxy("proxy.test", Net.FreeTcpPort());
        proxy.ErrorPages = [new() { Status = "502", Kind = ErrorPageKind.Redirect, RedirectUrl = "https://status.example.com/?from={http.request.host}" }, new() { Status = "403", Body = "stay out", ResponseStatus = 404 }];
        await ApplyAsync(c, proxy);
        var down = await SendAsync(c, "/", host: "proxy.test");
        Assert.Equal((302, "https://status.example.com/?from=proxy.test"), (down.Status, down.Headers.Location?.OriginalString));
        proxy.AccessListId = "none";
        await ApplyAsync(c, proxy);
        Assert.Equal((404, "stay out"), ((await SendAsync(c, "/", host: "proxy.test")) is var no ? (no.Status, no.Body) : default));

        // A page in a folder that must never be published is left out.
        h.ErrorPages[0].FilePath = Path.Combine(c.S.Paths.DataDir, "404.html");
        Assert.Contains(await ApplyAsync(c, h), w => w.Contains("error page for 404 was not applied"));
        Assert.Equal("global 404", (await SendAsync(c, "/nothing")).Body);
    }

    [CaddyFact]
    public async Task Error_pages_for_responses_of_the_backend()
    {
        using var c = new LiveCaddy();
        using var php = new FakeFastCgi();
        var root = Folder(c, ("index.php", ""), ("errors/404.html", "own page"));
        php.Respond = r => r.Params["REQUEST_URI"] == "/ok" ? "Content-Type: text/plain\r\n\r\nok"
            : $"Status: {(r.Params["REQUEST_URI"] == "/crash" ? 500 : 404)}\r\nContent-Type: application/json\r\nContent-Length: 14\r\nETag: \"x\"\r\nX-App: 1\r\n\r\n{{\"backend\":1}} ";
        await c.StartAsync();
        var h = Static(root, x =>
        {
            x.Php = new PhpOptions { Enabled = true, Addresses = [php.Address] };
            x.Compression = true;
            x.ErrorPages = [new() { Status = "404", Kind = ErrorPageKind.File, FilePath = Path.Combine(root, "errors", "404.html") }, new() { Status = "5xx", Body = "error {http.intercept.status_code}" }];
        });
        await ApplyAsync(c, h);
        Assert.StartsWith("{\"backend\"", (await SendAsync(c, "/missing")).Body); // control: only Caddy's own errors
        h.ErrorPagesForResponses = true;
        await ApplyAsync(c, h);
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post })
        {
            var a = await SendAsync(c, "/missing", method, method == HttpMethod.Post ? "x=1" : null, accept: "gzip");
            Assert.Equal((404, "own page", "text/html"), (a.Status, a.Body, a.Content.ContentType?.MediaType));
            Assert.Equal("1", a.Headers.GetValues("X-App").Single());
        }
        Assert.Equal((500, "error 500"), ((await SendAsync(c, "/crash")) is var crash ? (crash.Status, crash.Body) : default));
        Assert.Equal((200, "ok"), ((await SendAsync(c, "/ok")) is var ok ? (ok.Status, ok.Body) : default));
    }
}
