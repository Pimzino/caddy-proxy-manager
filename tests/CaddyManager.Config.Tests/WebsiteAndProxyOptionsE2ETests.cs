using System.Net;
using CaddyManager.Core;
using CaddyManager.Core.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static CaddyManager.Config.Tests.UpstreamOptionsE2ETests;

namespace CaddyManager.Config.Tests;

/// <summary>
/// Website options (WebsiteOptions.cs) and upstream options (ProxyOptions.cs) used together, against the real Caddy binary.
/// What could go wrong: options of one host reach another; an error page hides a retry or a retry repeats a page; Caddy's
/// own "no backend" answers have no page; a body over the limit counts as a failure of the backend; buffers bypass the limit.
/// </summary>
public sealed class WebsiteAndProxyOptionsE2ETests
{
    private static SiteHost Proxy(string domain, params Backend[] backends) => new()
    {
        Id = domain, Kind = HostKind.Proxy, Domains = [domain], Tls = TlsMode.None, Compression = false, LoadBalancing = LoadBalancingPolicy.First,
        Upstreams = backends.Select(b => new Upstream { Host = "127.0.0.1", Port = b.Port }).ToList(),
    };

    private static async Task ApplyAsync(LiveCaddy c, params SiteHost[] hosts)
    {
        foreach (var h in hosts)
        {
            Validation.ModelValidation.Normalize(h);
            Validation.ModelValidation.ProtectSecrets(h, c.S.Store.Col<SiteHost>().FindById(h.Id), c.S.Provider.GetRequiredService<ISecretProtector>());
            c.S.Store.Col<SiteHost>().Upsert(h);
        }
        await c.ApplyAsync();
    }

    /// <summary>A body whose length the client does not announce.</summary>
    private sealed class Chunked(int size) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var part = new byte[1024];
            for (var i = 0; i < size; i += part.Length) { await stream.WriteAsync(part); await stream.FlushAsync(); }
        }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    private static async Task<(int Status, string Body, string? Cookie)> SendAsync(LiveCaddy c, string host, string path = "/", HttpContent? content = null)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        for (var attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(content is null ? HttpMethod.Get : HttpMethod.Post, $"http://127.0.0.1:{c.HttpPort}{path}") { Content = content };
            req.Headers.Host = host;
            req.Headers.ConnectionClose = true;
            try
            {
                using var r = await http.SendAsync(req);
                return ((int)r.StatusCode, await r.Content.ReadAsStringAsync(), r.Headers.TryGetValues("Set-Cookie", out var v) ? v.First() : null);
            }
            catch (HttpRequestException) when (attempt < 5) { await Task.Delay(200); }
        }
    }

    [CaddyFact]
    public async Task Php_site_next_to_a_proxy_host_with_upstream_options()
    {
        using var c = new LiveCaddy(s => s.MaxRequestBodyKb = 8);
        using var php = new FakeFastCgi();
        await using var backend = await Backend.StartAsync(async x => await x.Response.WriteAsync($"{x.Request.Method} {x.Request.Path}{x.Request.QueryString} {(await new StreamReader(x.Request.Body).ReadToEndAsync()).Length}"));
        var root = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(c.S.Paths.DataDir.TrimEnd(Path.DirectorySeparatorChar))!, "www-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "index.php"), "<?php secret");
            await c.StartAsync();
            var site = new SiteHost
            {
                Id = "php", Kind = HostKind.Static, Domains = ["php.test"], Tls = TlsMode.None, Compression = false, RootPath = root,
                Php = new PhpOptions { Enabled = true, Addresses = [php.Address, $"127.0.0.1:{Net.FreeTcpPort()}"], DialTimeoutSeconds = 1 },
                ErrorPages = [new() { Status = "4xx,5xx", Body = "php page {http.error.status_code}" }],
                UrlRules = [new() { Paths = ["/shop/*"], Target = "/index.php", QueryChanges = [new() { Kind = QueryChangeKind.Rename, Name = "id", Value = "product" }] }],
            };
            var proxy = Proxy("proxy.test", backend);
            proxy.LoadBalancing = LoadBalancingPolicy.Cookie;
            proxy.Balancing = new ProxyBalancing { CookieName = "sticky", CookieSecret = "k", Retries = 1 };
            proxy.UpstreamOptions = new UpstreamOptions { RequestBuffersKb = 4, ResponseHeaderTimeoutSeconds = 5, RewriteMethod = "PUT", DisableKeepAlive = true };
            proxy.UrlRules = [new() { Paths = ["/api/*"], StripPrefix = "/api", Replacements = [new() { Find = "/v1/", Replace = "/v2/" }] }];
            proxy.MaxRequestBodyKb = 0;
            proxy.Locations = [new ProxyLocation { Path = "/static", Upstreams = [new Upstream { Host = "127.0.0.1", Port = backend.Port }], UpstreamOptions = new UpstreamOptions { DisableCompression = true } }];
            await ApplyAsync(c, site, proxy);

            for (var i = 0; i < 4; i++) // the PHP address that is down is skipped
                Assert.Contains("QUERY_STRING=product=7", (await SendAsync(c, "php.test", "/shop/x?id=7")).Body.Split('\n'));
            var post = await SendAsync(c, "php.test", "/", new Chunked(2048));
            Assert.Contains("REQUEST_METHOD=POST", post.Body);
            Assert.Contains("CONTENT_LENGTH=2048", post.Body);
            // A longer body of unknown length needs the PHP buffer, and the limit still ends it (as 411: the length could not be measured).
            Assert.Equal((411, "php page 411"), ((await SendAsync(c, "php.test", "/", new Chunked(6144))) is var unknown ? (unknown.Status, unknown.Body) : default));
            site.Php!.RequestBuffersKb = 64;
            await ApplyAsync(c, site);
            Assert.Contains("CONTENT_LENGTH=6144", (await SendAsync(c, "php.test", "/", new Chunked(6144))).Body);
            Assert.Equal((411, "php page 411"), ((await SendAsync(c, "php.test", "/", new Chunked(20_480))) is var big ? (big.Status, big.Body) : default));
            Assert.Equal((413, "php page 413"), ((await SendAsync(c, "php.test", "/", new ByteArrayContent(new byte[20_480]))) is var known ? (known.Status, known.Body) : default));

            var p = await SendAsync(c, "proxy.test", "/api/v1/x?a=1", new Chunked(20_480));
            Assert.Equal((200, "PUT /v2/x?a=1 20480"), (p.Status, p.Body));
            Assert.StartsWith("sticky=", p.Cookie);
            Assert.Equal("GET /static/a 0", (await SendAsync(c, "proxy.test", "/static/a")).Body); // the location does not inherit the method
        }
        finally { Directory.Delete(root, true); }
    }

    [CaddyFact]
    public async Task Error_pages_with_retries_and_health_failures()
    {
        using var c = new LiveCaddy();
        var bad = 503;
        await using var first = await Backend.StartAsync(x => { x.Response.StatusCode = bad; return x.Response.WriteAsync("first"); });
        await using var second = await Backend.StartAsync(x => { x.Response.StatusCode = x.Request.Path == "/both" ? 503 : 200; return x.Response.WriteAsync("second"); });
        await c.StartAsync();
        var h = Proxy("a.test", first, second);
        h.LoadBalancing = LoadBalancingPolicy.RoundRobin;
        h.Balancing = new ProxyBalancing { Retries = 1, RetryStatuses = [503] };
        h.ErrorPages = [new() { Status = "502", Body = "page 502" }, new() { Status = "503", Body = "page 503" }];
        await ApplyAsync(c, h);

        // A retry that succeeds shows no page. When every attempt ends with the status, the error is Caddy's own and has the page.
        for (var i = 0; i < 2; i++) Assert.Equal((200, "second"), ((await SendAsync(c, "a.test")) is var ok ? (ok.Status, ok.Body) : default));
        Assert.Equal((503, "page 503"), ((await SendAsync(c, "a.test", "/both")) is var own ? (own.Status, own.Body) : default));
        h.Balancing.RetryStatuses = [];
        await ApplyAsync(c, h);
        Assert.NotEqual("page 503", (await SendAsync(c, "a.test", "/both")).Body); // control: without the retry it is the backend's answer
        h.Balancing.RetryStatuses = [503];
        h.ErrorPagesForResponses = true;
        await ApplyAsync(c, h);
        first.Seen.Clear(); second.Seen.Clear();
        for (var i = 0; i < 2; i++) Assert.Equal((200, "second"), ((await SendAsync(c, "a.test")) is var ok ? (ok.Status, ok.Body) : default));
        first.Seen.Clear(); second.Seen.Clear();
        Assert.Equal((503, "page 503"), ((await SendAsync(c, "a.test", "/both")) is var page ? (page.Status, page.Body) : default));
        Assert.Equal((1, 1), (first.Seen.Count, second.Seen.Count)); // the page is made once, after the last attempt

        // Backends that cannot be reached: 502 after the retries. Once passive checks took them out, Caddy itself answers 503.
        var down = Proxy("down.test");
        down.Upstreams = [new Upstream { Host = "127.0.0.1", Port = Net.FreeTcpPort() }, new Upstream { Host = "127.0.0.1", Port = Net.FreeTcpPort() }];
        down.ErrorPages = h.ErrorPages;
        down.Balancing = new ProxyBalancing { Retries = 1, TryDurationSeconds = 0 };
        await ApplyAsync(c, down);
        for (var i = 0; i < 3; i++) Assert.Equal((502, "page 502"), ((await SendAsync(c, "down.test")) is var d ? (d.Status, d.Body) : default));
        down.PassiveHealthCheck = new PassiveHealthCheck { Enabled = true, MaxFails = 1, FailDurationSeconds = 60 };
        await ApplyAsync(c, down);
        await SendAsync(c, "down.test");
        Assert.Equal((503, "page 503"), ((await SendAsync(c, "down.test")) is var none ? (none.Status, none.Body) : default));

        // The same after an active check failed. The check sees the answer of the backend, not the page.
        (h.Id, h.Domains, h.Balancing) = ("active.test", ["active.test"], null);
        h.Upstreams = [new Upstream { Host = "127.0.0.1", Port = first.Port }];
        h.HealthCheck = new HealthCheck { Enabled = true, Path = "/", IntervalSeconds = 1, TimeoutSeconds = 1 };
        await ApplyAsync(c, h);
        await Eventually(async () => (await SendAsync(c, "active.test")).Body == "page 503");
        first.Seen.Clear();
        Assert.Equal("page 503", (await SendAsync(c, "active.test", "/visitor")).Body);
        Assert.DoesNotContain("GET /visitor", first.Seen);
        bad = 200;
        await Eventually(async () => (await SendAsync(c, "active.test")).Body == "first");
    }

    private static async Task Eventually(Func<Task<bool>> check)
    {
        for (var i = 0; i < 60; i++) { if (await check()) return; await Task.Delay(250); }
        Assert.Fail("The expected state was not reached within 15 seconds.");
    }

    /// <summary>
    /// A request over the limit gets 413 with the error page and is not repeated, with and without buffers. Passive checks:
    /// one with a known length never reaches the backend. One without is cut off on its way, which Caddy counts as a failure of
    /// the backend (docs/proxy-hosts.md warns about it); when that changes, this test and the warning can go.
    /// </summary>
    [CaddyFact]
    public async Task Body_limit_with_buffers_retries_and_passive_checks()
    {
        using var c = new LiveCaddy();
        await using var backend = await Backend.StartAsync(async x => await x.Response.WriteAsync((await new StreamReader(x.Request.Body).ReadToEndAsync()).Length.ToString()));
        await c.StartAsync();
        var h = Proxy("a.test", backend);
        h.MaxRequestBodyKb = 16;
        h.ErrorPages = [new() { Status = "413", Body = "too large" }];
        h.Balancing = new ProxyBalancing { Retries = 3 };
        foreach (var (buffers, passive) in new (int?, bool)[] { (null, false), (4, false), (64, false), (null, true), (64, true) })
        {
            h.PassiveHealthCheck = passive ? new PassiveHealthCheck { Enabled = true, MaxFails = 1, FailDurationSeconds = 60 } : null;
            h.UpstreamOptions = new UpstreamOptions { RequestBuffersKb = buffers };
            await ApplyAsync(c, h);
            Assert.Equal((200, "16384"), ((await SendAsync(c, "a.test", "/", new Chunked(16_384))) is var fits ? (fits.Status, fits.Body) : default));
            Assert.Equal((413, "too large"), ((await SendAsync(c, "a.test", "/", new ByteArrayContent(new byte[20_000]))) is var known ? (known.Status, known.Body) : default));
            Assert.Equal((200, "1024"), ((await SendAsync(c, "a.test", "/", new Chunked(1024))) is var after ? (after.Status, after.Body) : default));
            backend.Seen.Clear();
            Assert.Equal((413, "too large"), ((await SendAsync(c, "a.test", "/", new Chunked(20_480))) is var chunked ? (chunked.Status, chunked.Body) : default));
            Assert.True(backend.Seen.Count <= 1, "not repeated");
            Assert.Equal(passive ? 503 : 200, (await SendAsync(c, "a.test", "/", new Chunked(1024))).Status);
        }
    }
}
