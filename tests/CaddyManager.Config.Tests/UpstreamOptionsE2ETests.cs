using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CaddyManager.Config.Generation;
using CaddyManager.Config.Validation;
using CaddyManager.Core;
using CaddyManager.Core.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaddyManager.Config.Tests;

/// <summary>
/// End-to-end checks of the upstream options (ProxyBalancing, HealthCheck details, PassiveHealthCheck, UpstreamOptions)
/// against the real Caddy binary. Every test has a control: the same requests without the option behave differently, so the
/// option, and not something else, causes the result.
/// Ways these can fail in general: the option is not written; Caddy rejects the field or its unit; it is written for the
/// default upstreams but not for locations (or for both when only one has it); it is accepted and has no effect.
/// </summary>
public sealed class UpstreamOptionsE2ETests
{
    // ------------------------------------------------------------------ helpers

    internal sealed class Backend : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public int Port { get; }
        public ConcurrentQueue<string> Seen { get; } = new();

        private Backend(WebApplication app, int port) { _app = app; Port = port; }

        public static async Task<Backend> StartAsync(Func<HttpContext, Task>? handler = null, Action<ListenOptions>? listen = null, int? port = null)
        {
            var p = port ?? Net.FreeTcpPort();
            var b = WebApplication.CreateSlimBuilder();
            b.Logging.ClearProviders();
            b.WebHost.ConfigureKestrel(k =>
            {
                k.Limits.MinRequestBodyDataRate = null;
                k.Listen(IPAddress.Loopback, p, o => listen?.Invoke(o));
            });
            var app = b.Build();
            var self = new Backend(app, p);
            app.Run(async ctx =>
            {
                self.Seen.Enqueue($"{ctx.Request.Method} {ctx.Request.Path}{ctx.Request.QueryString}");
                if (handler is null) await ctx.Response.WriteAsync(p.ToString());
                else await handler(ctx);
            });
            await app.StartAsync();
            return self;
        }

        public async ValueTask DisposeAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _app.StopAsync(cts.Token);
            await _app.DisposeAsync();
        }
    }

    private static SiteHost Host(string domain, params int[] ports) => new()
    {
        Kind = HostKind.Proxy, Domains = [domain], Tls = TlsMode.None, Compression = false,
        Upstreams = ports.Select(p => new Upstream { Host = "127.0.0.1", Port = p }).ToList(),
    };

    private static UpstreamOptions Opt(Action<UpstreamOptions> set) { var o = new UpstreamOptions(); set(o); return o; }

    private static async Task<LiveCaddy> RunAsync(IEnumerable<SiteHost> hosts, Action<CaddySettings>? settings = null)
    {
        var c = new LiveCaddy(settings);
        try
        {
            foreach (var h in hosts)
            {
                ModelValidation.Normalize(h);
                ModelValidation.ProtectSecrets(h, null, c.S.Provider.GetRequiredService<ISecretProtector>());
                c.Add(h);
            }
            await c.StartAsync();
            await c.ApplyAsync();
            return c;
        }
        catch { c.Dispose(); throw; }
    }

    private static HttpClient Client(LiveCaddy c, TimeSpan? timeout = null) =>
        new(new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None })
        { BaseAddress = new Uri($"http://127.0.0.1:{c.HttpPort}"), Timeout = timeout ?? TimeSpan.FromSeconds(20) };

    private static async Task<(int Status, string Body, HttpResponseMessage Response)> SendAsync(LiveCaddy c, string host, string path = "/", string method = "GET",
        HttpContent? content = null, params (string Name, string Value)[] headers)
    {
        using var http = Client(c);
        using var req = new HttpRequestMessage(new HttpMethod(method), path) { Content = content };
        req.Headers.Host = host;
        foreach (var (n, v) in headers) req.Headers.TryAddWithoutValidation(n, v);
        var r = await http.SendAsync(req);
        return ((int)r.StatusCode, await r.Content.ReadAsStringAsync(), r);
    }

    private static async Task<List<string>> BodiesAsync(LiveCaddy c, string host, int count, params (string Name, string Value)[] headers)
    {
        var list = new List<string>();
        for (var i = 0; i < count; i++) list.Add((await SendAsync(c, host, headers: headers)).Body);
        return list;
    }

    // ------------------------------------------------------------------ load balancing

    /// <summary>(1) weights are ignored or assigned to the wrong upstream; (2) a weight of 0 still gets requests.</summary>
    [CaddyFact]
    public async Task Weights_split_the_requests()
    {
        await using var a = await Backend.StartAsync();
        await using var b = await Backend.StartAsync();
        await using var z = await Backend.StartAsync();
        var weighted = Host("w.test", a.Port, b.Port, z.Port);
        weighted.LoadBalancing = LoadBalancingPolicy.WeightedRoundRobin;
        (weighted.Upstreams[1].Weight, weighted.Upstreams[2].Weight) = (3, 0);
        using var c = await RunAsync([weighted, Host("rr.test", a.Port, b.Port)]);
        var hits = await BodiesAsync(c, "w.test", 16);
        Assert.Equal((4, 12, 0), (hits.Count(x => x == $"{a.Port}"), hits.Count(x => x == $"{b.Port}"), hits.Count(x => x == $"{z.Port}")));
        Assert.Equal(8, (await BodiesAsync(c, "rr.test", 16)).Count(x => x == $"{a.Port}")); // control
    }

    /// <summary>(1) the header / parameter is not used; (2) requests without it all go to one upstream instead of the fallback policy.</summary>
    [CaddyFact]
    public async Task Header_and_query_values_pick_the_upstream()
    {
        await using var a = await Backend.StartAsync();
        await using var b = await Backend.StartAsync();
        var header = Host("h.test", a.Port, b.Port);
        header.LoadBalancing = LoadBalancingPolicy.Header;
        header.Balancing = new ProxyBalancing { HashKey = "X-Tenant", Fallback = LoadBalancingPolicy.RoundRobin };
        var query = Host("q.test", a.Port, b.Port);
        query.LoadBalancing = LoadBalancingPolicy.Query;
        query.Balancing = new ProxyBalancing { HashKey = "session", Fallback = LoadBalancingPolicy.RoundRobin };
        using var c = await RunAsync([header, query]);
        var seen = new HashSet<string>();
        for (var t = 0; t < 12; t++)
        {
            var byHeader = await BodiesAsync(c, "h.test", 3, ("X-Tenant", $"tenant-{t}"));
            Assert.Single(byHeader.Distinct());
            seen.Add(byHeader[0]);
            var first = (await SendAsync(c, "q.test", $"/?session=s{t}")).Body;
            Assert.Equal(first, (await SendAsync(c, "q.test", $"/other?session=s{t}")).Body);
        }
        Assert.Equal(2, seen.Count);
        Assert.Equal(2, (await BodiesAsync(c, "h.test", 4)).Distinct().Count()); // (2), also the control: no header, no stickiness
        Assert.Equal(2, (await BodiesAsync(c, "q.test", 4)).Distinct().Count());
    }

    /// <summary>(1) name or lifetime of the cookie are not used; (2) the cookie does not stick; random_choose: Caddy rejects it.</summary>
    [CaddyFact]
    public async Task Sticky_cookie_has_the_chosen_name_and_lifetime()
    {
        await using var a = await Backend.StartAsync();
        await using var b = await Backend.StartAsync();
        var named = Host("c.test", a.Port, b.Port);
        named.LoadBalancing = LoadBalancingPolicy.Cookie;
        named.Balancing = new ProxyBalancing { CookieName = "app_node", CookieMaxAgeSeconds = 3600, Fallback = LoadBalancingPolicy.RoundRobin };
        var plain = Host("d.test", a.Port, b.Port);
        plain.LoadBalancing = LoadBalancingPolicy.Cookie;
        var choose = Host("r.test", a.Port, b.Port);
        choose.LoadBalancing = LoadBalancingPolicy.RandomChoose;
        choose.Balancing = new ProxyBalancing { RandomChoose = 3 };
        using var c = await RunAsync([named, plain, choose]);
        var first = await SendAsync(c, "c.test");
        var cookie = first.Response.Headers.GetValues("Set-Cookie").Single();
        Assert.StartsWith("app_node=", cookie);
        Assert.Contains("Max-Age=3600", cookie);
        Assert.Equal([first.Body], (await BodiesAsync(c, "c.test", 6, ("Cookie", cookie.Split(';')[0]))).Distinct());
        var control = (await SendAsync(c, "d.test")).Response.Headers.GetValues("Set-Cookie").Single();
        Assert.StartsWith("lb=", control);
        Assert.DoesNotContain("Max-Age", control);
        Assert.Equal(200, (await SendAsync(c, "r.test")).Status);
        Assert.Contains("\"choose\":3", (await c.RunningConfigAsync()).ToJsonString());
    }

    /// <summary>
    /// (1) the cookie does not depend on the secret, so anyone can compute it from an upstream address (control); (2) the secret
    /// is readable in the database, the API or the redacted configuration; (3) it is lost when a host is saved without it, or
    /// not removed by ""; (4) it survives a change to another policy.
    /// </summary>
    [CaddyFact]
    public async Task Sticky_cookie_secret()
    {
        await using var a = await Backend.StartAsync();
        SiteHost Make(string name, string? secret)
        {
            var h = Host(name, a.Port);
            h.LoadBalancing = LoadBalancingPolicy.Cookie;
            h.Balancing = new ProxyBalancing { CookieSecret = secret };
            return h;
        }
        using var c = await RunAsync([Make("s.test", "krumme {lanke}"), Make("p.test", null)]);
        async Task<string> Cookie(string host) => (await SendAsync(c, host)).Response.Headers.GetValues("Set-Cookie").Single().Split(';')[0]["lb=".Length..];
        string Mac(string key) => Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"127.0.0.1:{a.Port}")));
        Assert.Equal(Mac("krumme {lanke}"), await Cookie("s.test"));
        Assert.Equal(Mac(""), await Cookie("p.test"));
        Assert.DoesNotContain("krumme", ConfigRedactor.Redact(c.S.Config.BuildConfigJson()));
        Assert.DoesNotContain("krumme", c.S.Provider.GetRequiredService<ISecretScrubber>().Scrub("bad krumme {lanke}"));
        Assert.DoesNotContain("krumme", c.S.Store.Col<SiteHost>().FindAll().Single(h => h.Domains[0] == "s.test").Balancing!.CookieSecretProtected);

        await using var api = ApiHost.Start(installBinary: true);
        var created = await (await api.SendAsync(HttpMethod.Post, "/api/hosts/", Make("api.test", "krumme"))).Content.ReadAsStringAsync();
        Assert.DoesNotContain("krumme", created);
        var item = JsonNode.Parse(created)!["item"]!.AsObject();
        Assert.True(item["balancing"]!["hasCookieSecret"]!.GetValue<bool>());
        string? Stored() => api.Store.Col<SiteHost>().FindById(item["id"]!.GetValue<string>()).Balancing?.CookieSecretProtected;
        async Task Put(Action<JsonObject> change)
        {
            var body = item.DeepClone().AsObject();
            change(body);
            var r = await api.SendAsync(HttpMethod.Put, "/api/hosts/" + item["id"], body);
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        }
        var first = Stored();
        await Put(_ => { });
        Assert.Equal(first, Stored());
        await Put(b => b["balancing"]!["cookieSecret"] = "");
        Assert.Null(Stored());
        await Put(b => b["balancing"]!["cookieSecret"] = "new");
        Assert.NotNull(Stored());
        await Put(b => b["loadBalancing"] = "roundRobin");
        Assert.Null(Stored());
    }

    /// <summary>
    /// (1) PUT is not retried on another upstream after a broken connection, or without its body; (2) CONTROL: it is retried
    /// without the option; (3) POST is retried; (4) GET is no longer retried once the option is used.
    /// </summary>
    [CaddyFact]
    public async Task Idempotent_methods_are_retried_after_a_broken_connection()
    {
        static Task Break(HttpContext ctx) { ctx.Abort(); return Task.CompletedTask; }
        await using var bad = await Backend.StartAsync(Break);
        await using var good = await Backend.StartAsync(async ctx => { using var r = new StreamReader(ctx.Request.Body); await ctx.Response.WriteAsync("got " + await r.ReadToEndAsync()); });
        SiteHost Make(string name, bool on)
        {
            var h = Host(name, bad.Port, good.Port);
            h.UpstreamOptions = Opt(o => o.RequestBuffersKb = 64); // only a buffered body can be sent again
            if (on) h.Balancing = new ProxyBalancing { RetryMethods = ["put"] };
            return h;
        }
        using var c = await RunAsync([Make("on.test", true), Make("off.test", false)]);
        async Task<List<int>> Statuses(string host, string method)
        {
            var list = new List<int>();
            for (var i = 0; i < 4; i++)
            {
                var r = await SendAsync(c, host, "/", method, method == "GET" ? null : new StringContent("payload"));
                if (r.Status == 200) Assert.Equal(method == "GET" ? "got " : "got payload", r.Body);
                list.Add(r.Status);
            }
            return list;
        }
        Assert.All(await Statuses("on.test", "PUT"), s => Assert.Equal(200, s)); // (1)
        Assert.Contains(502, await Statuses("off.test", "PUT"));
        Assert.Contains(502, await Statuses("on.test", "POST")); // (3)
        Assert.All(await Statuses("on.test", "GET"), s => Assert.Equal(200, s)); // (4)
    }

    /// <summary>
    /// (1) a 503 of one upstream reaches the client; (2) CONTROL: it does not without the option; (3) other codes or POST are
    /// retried too; (4) a broken connection no longer retries GET, or POST is retried because the status is unknown there.
    /// </summary>
    [CaddyFact]
    public async Task Chosen_status_codes_are_retried()
    {
        await using var bad = await Backend.StartAsync(async ctx =>
        {
            if (ctx.Request.Path == "/break") { ctx.Abort(); return; }
            ctx.Response.StatusCode = ctx.Request.Path == "/404" ? 404 : 503;
            await ctx.Response.WriteAsync("bad");
        });
        await using var good = await Backend.StartAsync();
        var on = Host("on.test", bad.Port, good.Port);
        on.Balancing = new ProxyBalancing { RetryStatuses = [503, 502] };
        var all = Host("all.test", bad.Port);
        all.Balancing = new ProxyBalancing { RetryStatuses = [503], Retries = 1 };
        using var c = await RunAsync([on, all, Host("off.test", bad.Port, good.Port)]);
        var last = await SendAsync(c, "all.test");
        Assert.Equal((503, "", 2), (last.Status, last.Body, bad.Seen.Count)); // when every attempt fails, the client gets the code
        async Task<List<int>> Four(string host, string path, string method = "GET")
        {
            var list = new List<int>();
            for (var i = 0; i < 4; i++) list.Add((await SendAsync(c, host, path, method, method == "POST" ? new StringContent("x") : null)).Status);
            return list.Distinct().Order().ToList();
        }
        Assert.Equal([200], await Four("on.test", "/"));
        Assert.Equal([200, 503], await Four("off.test", "/"));
        Assert.Equal([200, 404], await Four("on.test", "/404"));
        Assert.Equal([200, 503], await Four("on.test", "/", "POST"));
        Assert.Equal([200], await Four("on.test", "/break"));
        Assert.Equal([200, 502], await Four("on.test", "/break", "POST"));
    }

    /// <summary>(1) 0 seconds still retries; (2) Retries does not limit the attempts; (3) a single upstream is not retried when asked to.</summary>
    [CaddyFact]
    public async Task Retry_time_and_count_are_limited()
    {
        await using var up = await Backend.StartAsync();
        var dead = Net.FreeTcpPort();
        var none = Host("none.test", dead, up.Port);
        none.Balancing = new ProxyBalancing { TryDurationSeconds = 0 };
        var count = Host("count.test", dead);
        count.Balancing = new ProxyBalancing { Retries = 3, TryIntervalMs = 300 };
        using var c = await RunAsync([none, Host("default.test", dead, up.Port), count, Host("once.test", dead)]);
        async Task<List<int>> Four(string host) { var l = new List<int>(); for (var i = 0; i < 4; i++) l.Add((await SendAsync(c, host)).Status); return l.Distinct().Order().ToList(); }
        Assert.Equal([200, 502], await Four("none.test"));
        Assert.Equal([200], await Four("default.test")); // control
        async Task<double> Time(string host) { var sw = Stopwatch.StartNew(); Assert.Equal(502, (await SendAsync(c, host)).Status); return sw.Elapsed.TotalMilliseconds; }
        var limited = await Time("count.test");
        Assert.InRange(limited, 850, 4000); // three waits of 300 ms
        Assert.True(await Time("once.test") < 700);
    }

    // ------------------------------------------------------------------ health checks

    /// <summary>
    /// (1) method, port, headers, Host or body are not sent (the backend then answers "bad"); (2) expect_body is not checked;
    /// (3) CONTROL: the host is healthy whatever the check says; (4) max_size does not cut the body; (5) redirects.
    /// </summary>
    [CaddyFact]
    public async Task Active_check_uses_its_details()
    {
        await using var site = await Backend.StartAsync();
        await using var status = await Backend.StartAsync(async ctx =>
        {
            using var r = new StreamReader(ctx.Request.Body);
            var body = await r.ReadToEndAsync();
            var ok = ctx.Request.Method == "POST" && ctx.Request.Headers["X-Probe"] == "1" && ctx.Request.Host.Value == "probe.internal" && body == "{\"ping\":true}";
            if (ctx.Request.Path == "/redirect") { ctx.Response.Redirect("/target"); return; }
            if (ctx.Request.Path == "/target") { await ctx.Response.WriteAsync("landed"); return; }
            if (ctx.Request.Path == "/long") { await ctx.Response.WriteAsync(new string('x', 4000) + "END"); return; }
            await ctx.Response.WriteAsync(ok ? "state: ready" : "state: bad");
        });
        SiteHost Make(string name, string path, Action<HealthCheck> set)
        {
            var h = Host(name, site.Port);
            h.HealthCheck = new HealthCheck { Enabled = true, Path = path, IntervalSeconds = 1, TimeoutSeconds = 2, Port = status.Port };
            set(h.HealthCheck);
            return h;
        }
        void Full(HealthCheck x)
        {
            (x.Method, x.Body, x.ExpectBody) = ("post", "{\"ping\":true}", "state: (ready|warm)");
            x.Headers = [new HeaderOp { Name = "X-Probe", Value = "1" }, new HeaderOp { Name = "host", Value = "probe.internal" }];
        }
        using var c = await RunAsync([
            Make("full.test", "/", Full),
            Make("nobody.test", "/", x => { Full(x); x.Body = null; }),
            Make("long.test", "/long", x => x.ExpectBody = "END"),
            Make("cut.test", "/long", x => { x.ExpectBody = "END"; x.MaxSizeKb = 1; }),
            Make("redirect.test", "/redirect", x => { x.ExpectBody = "landed"; x.FollowRedirects = true; }),
            Make("noredirect.test", "/redirect", x => { x.ExpectBody = "landed"; x.ExpectStatus = 0; }),
        ]);
        foreach (var bad in new[] { "nobody.test", "cut.test", "noredirect.test" })
            Assert.True(await Wait.For(async () => (await SendAsync(c, bad)).Status == 503, TimeSpan.FromSeconds(8)), bad);
        await Task.Delay(1500); // at least one more round of checks
        foreach (var good in new[] { "full.test", "long.test", "redirect.test" })
            Assert.True((await SendAsync(c, good)).Status == 200, good);
    }

    /// <summary>(1) one failed check is enough although several are asked for; (2) one passed check is enough; (3) CONTROL: without the option one is enough.</summary>
    [CaddyFact]
    public async Task Active_check_waits_for_several_results()
    {
        var healthy = true;
        var checks = new ConcurrentDictionary<string, int>();
        await using var site = await Backend.StartAsync(async ctx =>
        {
            if (ctx.Request.Path == "/") { await ctx.Response.WriteAsync("ok"); return; }
            checks.AddOrUpdate(ctx.Request.Path + (healthy ? "+" : "-"), 1, (_, n) => n + 1);
            ctx.Response.StatusCode = healthy ? 200 : 500;
        });
        SiteHost Make(string name, int? n)
        {
            var h = Host(name, site.Port);
            h.HealthCheck = new HealthCheck { Enabled = true, Path = "/" + name, IntervalSeconds = 1, Fails = n, Passes = n };
            return h;
        }
        using var c = await RunAsync([Make("three", 3), Make("one", null)]);
        await Wait.Until(() => Task.FromResult(checks.GetValueOrDefault("/three+") > 0 && checks.GetValueOrDefault("/one+") > 0), TimeSpan.FromSeconds(5), () => "no check");
        healthy = false;
        Assert.True(await Wait.For(async () => (await SendAsync(c, "one")).Status == 503, TimeSpan.FromSeconds(8)));
        Assert.True(checks.GetValueOrDefault("/one-") <= 2, $"{checks.GetValueOrDefault("/one-")} checks");
        Assert.True(await Wait.For(async () => (await SendAsync(c, "three")).Status == 503, TimeSpan.FromSeconds(8)));
        Assert.True(checks["/three-"] >= 3);
        healthy = true;
        Assert.True(await Wait.For(async () => (await SendAsync(c, "three")).Status == 200, TimeSpan.FromSeconds(8)));
        Assert.True(checks["/three+"] >= 4); // one before, three to come back
    }

    /// <summary>
    /// (1) failures do not take the upstream out; (2) CONTROL: they do without passive checks; (3) one request that makes the
    /// backends drop the connection takes all of them out (the reason passive checks are off by default); (4) MaxRequests is
    /// not applied; (5) an upstream with passive checks is shown as not monitored.
    /// </summary>
    [CaddyFact]
    public async Task Passive_checks_take_failing_upstreams_out()
    {
        var hold = new TaskCompletionSource();
        await using var bad = await Backend.StartAsync(async ctx => { ctx.Response.StatusCode = 500; await ctx.Response.WriteAsync("bad"); });
        await using var good = await Backend.StartAsync();
        async Task Killable(HttpContext ctx)
        {
            if (ctx.Request.Path == "/kill") { ctx.Abort(); return; }
            if (ctx.Request.Path == "/hold") await hold.Task;
            await ctx.Response.WriteAsync("ok");
        }
        await using var k1 = await Backend.StartAsync(Killable);
        await using var k2 = await Backend.StartAsync(Killable);
        await using var single = await Backend.StartAsync(Killable);
        var on = Host("on.test", bad.Port, good.Port);
        on.PassiveHealthCheck = new PassiveHealthCheck { Enabled = true, MaxFails = 2, UnhealthyStatus = [5] };
        var kill = Host("kill.test", k1.Port, k2.Port);
        kill.PassiveHealthCheck = new PassiveHealthCheck { Enabled = true };
        var limited = Host("limit.test", single.Port);
        limited.PassiveHealthCheck = new PassiveHealthCheck { Enabled = true, MaxRequests = 1 };
        using var c = await RunAsync([Host("off.test", bad.Port, good.Port), on, kill, limited]);
        Assert.Equal(4, (await BodiesAsync(c, "off.test", 8)).Count(b => b == "bad"));
        await BodiesAsync(c, "on.test", 4);
        Assert.DoesNotContain("bad", await BodiesAsync(c, "on.test", 6)); // (1)

        Assert.Equal(502, (await SendAsync(c, "kill.test", "/kill")).Status);
        Assert.Equal(2, k1.Seen.Count + k2.Seen.Count); // one retry, not 5 seconds of them
        Assert.Equal(["ok"], (await BodiesAsync(c, "kill.test", 4)).Distinct()); // (3)

        var held = SendAsync(c, "limit.test", "/hold");
        await Wait.Until(() => Task.FromResult(single.Seen.Contains("GET /hold")), TimeSpan.FromSeconds(5), () => "not held");
        Assert.Equal(503, (await SendAsync(c, "limit.test")).Status); // (4)
        hold.SetResult();
        Assert.Equal(200, (await held).Status);
        Assert.Equal(200, (await SendAsync(c, "limit.test")).Status);
        var monitored = (await c.Admin.GetUpstreamStatusAsync()).Where(u => u.Monitored).Select(u => u.Address).ToList();
        Assert.Contains($"127.0.0.1:{k1.Port}", monitored); // (5)
    }

    // ------------------------------------------------------------------ connection

    /// <summary>
    /// (1) a backend that does not answer in time holds the client; (2) one that stops in the middle of a response does;
    /// (3) CONTROL: both are cut without the options.
    /// </summary>
    [CaddyFact]
    public async Task Slow_upstreams_are_given_up()
    {
        await using var slow = await Backend.StartAsync(async ctx =>
        {
            if (ctx.Request.Path == "/stall")
            {
                ctx.Response.ContentLength = 10;
                await ctx.Response.WriteAsync("12345");
                await ctx.Response.Body.FlushAsync();
            }
            await Task.Delay(3000, ctx.RequestAborted);
            await ctx.Response.WriteAsync("67890"[..(ctx.Request.Path == "/stall" ? 5 : 2)]);
        });
        var header = Host("header.test", slow.Port);
        header.UpstreamOptions = Opt(o => (o.ResponseHeaderTimeoutSeconds, o.DialTimeoutSeconds, o.WriteTimeoutSeconds) = (1, 2, 5));
        var read = Host("read.test", slow.Port);
        read.UpstreamOptions = Opt(o => o.ReadTimeoutSeconds = 1);
        using var c = await RunAsync([header, read, Host("off.test", slow.Port)]);
        var sw = Stopwatch.StartNew();
        Assert.Equal(504, (await SendAsync(c, "header.test")).Status);
        Assert.True(sw.ElapsedMilliseconds < 2500, $"{sw.ElapsedMilliseconds} ms");
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => SendAsync(c, "read.test", "/stall"));
        Assert.Equal("67", (await SendAsync(c, "off.test")).Body);
        Assert.Equal("1234567890", (await SendAsync(c, "off.test", "/stall")).Body);
        Assert.Contains("\"dial_timeout\":2000000000", (await c.RunningConfigAsync()).ToJsonString().Replace("\"2s\"", "2000000000"));
    }

    /// <summary>(1) more connections than allowed; (2) connections are reused although keep-alive is off; (3) controls; (4) idle time.</summary>
    [CaddyFact]
    public async Task Connections_are_limited_and_not_reused()
    {
        int now = 0, max = 0;
        var counting = new Lock(); // one for all requests: a lower count must not overwrite a higher one
        await using var up = await Backend.StartAsync(async ctx =>
        {
            if (ctx.Request.Path == "/busy")
            {
                lock (counting) max = Math.Max(max, ++now);
                await Task.Delay(300);
                lock (counting) now--;
            }
            await ctx.Response.WriteAsync(ctx.Connection.Id);
        });
        var limited = Host("limit.test", up.Port);
        limited.UpstreamOptions = Opt(o => o.MaxConnsPerHost = 2);
        var close = Host("close.test", up.Port);
        close.UpstreamOptions = Opt(o => o.DisableKeepAlive = true);
        var idle = Host("idle.test", up.Port);
        idle.UpstreamOptions = Opt(o => (o.KeepAliveIdleSeconds, o.MaxIdleConnsPerHost) = (1, 1));
        using var c = await RunAsync([limited, close, idle, Host("off.test", up.Port)]);
        async Task<int> Parallel(string host) { max = 0; await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => SendAsync(c, host, "/busy"))); return max; }
        Assert.Equal(2, await Parallel("limit.test"));
        Assert.True(await Parallel("off.test") > 2);
        Assert.Equal(3, (await BodiesAsync(c, "close.test", 3)).Distinct().Count());
        Assert.Single((await BodiesAsync(c, "off.test", 3)).Distinct());
        var before = (await SendAsync(c, "idle.test")).Body;
        Assert.Equal(before, (await SendAsync(c, "idle.test")).Body);
        await Task.Delay(1800);
        Assert.NotEqual(before, (await SendAsync(c, "idle.test")).Body);
    }

    /// <summary>
    /// (1) connections kept for all upstreams together are not limited; (2) CONTROL: without the option both stay open.
    /// </summary>
    [CaddyFact]
    public async Task Idle_connections_in_total()
    {
        await using var a = await Backend.StartAsync(ctx => ctx.Response.WriteAsync(ctx.Connection.Id));
        await using var b = await Backend.StartAsync(ctx => ctx.Response.WriteAsync(ctx.Connection.Id));
        SiteHost Make(string name, Action<UpstreamOptions>? set, params int[] ports) { var h = Host(name, ports); if (set is not null) h.UpstreamOptions = Opt(set); return h; }
        using var c = await RunAsync([Make("one.test", o => o.MaxIdleConns = 1, a.Port, b.Port), Make("off.test", null, a.Port, b.Port)]);
        Assert.Equal(6, (await BodiesAsync(c, "one.test", 6)).Distinct().Count()); // the other upstream's connection pushes each one out
        Assert.Equal(2, (await BodiesAsync(c, "off.test", 6)).Distinct().Count());

    }

    /// <summary>TCP probes cannot be turned off, or are off although an interval is set.</summary>
    [LinuxCaddyFact("The keep-alive timer of a connection is only visible on Linux (/proc/net/tcp).")]
    public async Task Tcp_probes_can_be_turned_off()
    {
        SiteHost Probe(string name, int seconds, int port) { var h = Host(name, port); h.UpstreamOptions = Opt(o => o.KeepAliveProbeSeconds = seconds); return h; }
        await using var p = await Backend.StartAsync();
        await using var q = await Backend.StartAsync();
        using var d = await RunAsync([Probe("none.test", -1, p.Port), Probe("probes.test", 7, q.Port)]);
        await SendAsync(d, "none.test");
        await SendAsync(d, "probes.test");
        // Caddy's side of the connection: remote port = the backend; field 5 is "timer:when", timer 02 = keep-alive.
        static string Timer(int port) => File.ReadLines("/proc/net/tcp").Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Single(f => f[2].EndsWith($":{port:X4}", StringComparison.Ordinal) && f[3] == "01")[5].Split(':')[0];
        Assert.Equal("00", Timer(p.Port));
        Assert.Equal("02", Timer(q.Port));
    }

    /// <summary>
    /// (1) the body follows "Expect: 100-continue" at once although Caddy should wait; (2) CONTROL: it does without the option;
    /// (3) the body never comes when the upstream does not answer the expectation.
    /// </summary>
    [CaddyFact]
    public async Task Expect_continue_is_waited_for()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        async Task<double> BodyDelay(LiveCaddy c, string host)
        {
            var send = Task.Run(async () =>
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, c.HttpPort);
                await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"POST / HTTP/1.1\r\nHost: {host}\r\nExpect: 100-continue\r\nConnection: close\r\nContent-Length: 4\r\n\r\nbody"));
                return await new StreamReader(tcp.GetStream()).ReadToEndAsync();
            });
            using var up = await listener.AcceptTcpClientAsync();
            var text = "";
            var buf = new byte[4096];
            while (!text.Contains("\r\n\r\n")) text += Encoding.ASCII.GetString(buf, 0, await up.GetStream().ReadAsync(buf));
            var sw = Stopwatch.StartNew();
            while (!text.EndsWith("body")) text += Encoding.ASCII.GetString(buf, 0, await up.GetStream().ReadAsync(buf));
            var ms = sw.Elapsed.TotalMilliseconds;
            await up.GetStream().WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
            Assert.Contains("200 OK", await send);
            return ms;
        }
        var on = Host("on.test", port);
        on.UpstreamOptions = Opt(o => o.ExpectContinueTimeoutSeconds = 1);
        using var caddy = await RunAsync([on, Host("off.test", port)]);
        Assert.InRange(await BodyDelay(caddy, "on.test"), 800, 5000); // (1)(3)
        Assert.True(await BodyDelay(caddy, "off.test") < 500);
    }

    /// <summary>
    /// The name has an IPv6 address that never answers and a working IPv4 address. (1) with -1, IPv4 is tried only after IPv6
    /// gave up; (2) CONTROL: by default it is tried after 300 ms.
    /// </summary>
    [LinuxCaddyFact("Needs a listener that ignores connections; Windows refuses them instead.")]
    public async Task Address_families_are_tried_one_after_the_other()
    {
        await using var v4 = await Backend.StartAsync();
        using var v6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
        v6.Bind(new IPEndPoint(IPAddress.IPv6Loopback, v4.Port));
        v6.Listen(0);
        using var fill1 = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
        await fill1.ConnectAsync(IPAddress.IPv6Loopback, v4.Port); // the queue is full now
        using var dns = new MiniDns();
        dns.A["dual.svc.test."] = IPAddress.Loopback;
        dns.Aaaa["dual.svc.test."] = IPAddress.IPv6Loopback;
        SiteHost Make(string name, int? delay)
        {
            var h = Host(name);
            h.Upstreams = [new Upstream { Host = "dual.svc.test", Port = v4.Port }];
            h.UpstreamOptions = Opt(o => (o.DialFallbackDelayMs, o.DialTimeoutSeconds, o.Resolvers) = (delay, 6, [$"127.0.0.1:{dns.Port}"]));
            return h;
        }
        using var c = await RunAsync([Make("serial.test", -1), Make("default.test", null)]);
        async Task<double> Time(string host) { var sw = Stopwatch.StartNew(); Assert.Equal(200, (await SendAsync(c, host)).Status); return sw.Elapsed.TotalMilliseconds; }
        Assert.InRange(await Time("default.test"), 250, 1500);
        Assert.InRange(await Time("serial.test"), 2500, 6000);
    }

    /// <summary>(1) the additional Debug entries are missing; (2) CONTROL: they are there without the option; (3) they appear at the usual log level.</summary>
    [CaddyFact]
    public async Task Verbose_proxy_log()
    {
        await using var up = await Backend.StartAsync();
        SiteHost Make(string name, bool on) { var h = Host(name, up.Port); h.UpstreamOptions = Opt(o => (o.VerboseLogs, o.DialTimeoutSeconds) = (on, 2)); return h; }
        using var c = await RunAsync([Make("on.test", true), Make("off.test", false)], s => s.LogLevel = "debug");
        await SendAsync(c, "off.test");
        await Task.Delay(300);
        Assert.DoesNotContain("wrote header", c.ProcessLog());
        await SendAsync(c, "on.test");
        await Wait.Until(() => Task.FromResult(c.ProcessLog().Contains("wrote header") && c.ProcessLog().Contains("read from upstream")), TimeSpan.FromSeconds(5), () => "no entries");
        using var info = await RunAsync([Make("on.test", true)]);
        await SendAsync(info, "on.test");
        await Task.Delay(300);
        Assert.DoesNotContain("wrote header", info.ProcessLog()); // (3)
    }

    /// <summary>(1) h2c is not used, or Caddy still speaks HTTP/1.1; (2) HTTP/2 is offered to https upstreams although only 1.1 is wanted; (3) controls.</summary>
    [CaddyFact]
    public async Task Http_version_to_the_upstream()
    {
        static Task Protocol(HttpContext ctx) => ctx.Response.WriteAsync(ctx.Request.Protocol);
        await using var h2c = await Backend.StartAsync(Protocol, o => o.Protocols = HttpProtocols.Http2);
        using var cert = Pfx("backend.lan");
        await using var tls = await Backend.StartAsync(Protocol, o => { o.Protocols = HttpProtocols.Http1AndHttp2; o.UseHttps(cert); });
        SiteHost Https(string name)
        {
            var h = Host(name, tls.Port);
            h.Upstreams[0].Scheme = UpstreamScheme.Https;
            h.UpstreamTlsInsecure = true;
            return h;
        }
        var clear = Host("h2c.test", h2c.Port);
        clear.UpstreamOptions = Opt(o => o.HttpVersion = UpstreamHttpVersion.H2c);
        var one = Https("one.test");
        one.UpstreamOptions = Opt(o => o.HttpVersion = UpstreamHttpVersion.Http1);
        using var c = await RunAsync([clear, Host("plain.test", h2c.Port), one, Https("auto.test")]);
        Assert.Equal("HTTP/2", (await SendAsync(c, "h2c.test")).Body);
        Assert.NotEqual(200, (await SendAsync(c, "plain.test")).Status);
        Assert.Equal("HTTP/1.1", (await SendAsync(c, "one.test")).Body);
        Assert.Equal("HTTP/2", (await SendAsync(c, "auto.test")).Body);
    }

    /// <summary>A second Caddy with HTTP/3 is the upstream. (1) HTTP/3 is not used; (2) CONTROL: it is without the option.</summary>
    [CaddyFact]
    public async Task Http3_to_the_upstream()
    {
        var target = new SiteHost
        {
            Kind = HostKind.Response, Domains = ["h3.local"], Tls = TlsMode.Internal, ForceHttps = false, Compression = false, ResponseStatus = 200, ResponseBody = "proto {http.request.proto}",
        };
        using var upstream = await RunAsync([target], s => s.EnableHttp3 = true);
        await upstream.HttpsUntilAsync("h3.local", r => r.Status == 200, TimeSpan.FromSeconds(20));
        SiteHost Make(string name, UpstreamHttpVersion version)
        {
            var h = Host(name, upstream.HttpsPort);
            h.Upstreams[0].Scheme = UpstreamScheme.Https;
            h.UpstreamTlsInsecure = true;
            h.UpstreamHostHeader = "h3.local";
            h.UpstreamOptions = Opt(o => (o.HttpVersion, o.ServerName) = (version, "h3.local"));
            return h;
        }
        using var c = await RunAsync([Make("three.test", UpstreamHttpVersion.Http3), Make("auto.test", UpstreamHttpVersion.Auto)]);
        var three = await SendAsync(c, "three.test");
        Assert.Equal((200, "proto HTTP/3.0"), (three.Status, three.Body));
        Assert.Equal("proto HTTP/2.0", (await SendAsync(c, "auto.test")).Body);
    }

    /// <summary>
    /// (1) no PROXY header, the wrong version, or another client address; (2) CONTROL: one is sent without the option;
    /// (3) the active health check works with it after all, so the validation that forbids the combination is wrong.
    /// </summary>
    [CaddyFact]
    public async Task Proxy_protocol_header_carries_the_client()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var heads = new ConcurrentQueue<byte[]>();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient tcp;
                try { tcp = await listener.AcceptTcpClientAsync(); } catch (Exception) { return; }
                _ = Task.Run(async () =>
                {
                    using (tcp)
                    {
                        var s = tcp.GetStream();
                        using var ms = new MemoryStream();
                        var buf = new byte[4096];
                        while (!Encoding.Latin1.GetString(ms.ToArray()).Contains("\r\n\r\n", StringComparison.Ordinal) || !Encoding.Latin1.GetString(ms.ToArray()).Contains("HTTP/1.1"))
                        {
                            var n = await s.ReadAsync(buf);
                            if (n == 0) return;
                            ms.Write(buf, 0, n);
                        }
                        heads.Enqueue(ms.ToArray());
                        await s.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray());
                    }
                });
            }
        });
        SiteHost Make(string name, UpstreamProxyProtocol p) { var h = Host(name, port); h.UpstreamOptions = Opt(o => o.ProxyProtocol = p); return h; }
        var check = Make("check.test", UpstreamProxyProtocol.V1);
        check.HealthCheck = new HealthCheck { Enabled = true, IntervalSeconds = 1 };
        using var c = await RunAsync([Make("v1.test", UpstreamProxyProtocol.V1), Make("v2.test", UpstreamProxyProtocol.V2), Host("off.test", port), check]);
        async Task<byte[]> Head(string host) { heads.Clear(); Assert.Equal(200, (await SendAsync(c, host)).Status); Assert.True(heads.TryDequeue(out var h)); return h!; }
        Assert.StartsWith("PROXY TCP4 127.0.0.1 ", Encoding.Latin1.GetString(await Head("v1.test")));
        Assert.Equal("\r\n\r\n\0\r\nQUIT\n"u8.ToArray(), (await Head("v2.test"))[..12]);
        Assert.StartsWith("GET / HTTP/1.1", Encoding.Latin1.GetString(await Head("off.test")));
        Assert.True(await Wait.For(async () => (await SendAsync(c, "check.test")).Status == 503, TimeSpan.FromSeconds(6)), "the active check passes: allow it with the PROXY protocol"); // (3)
        listener.Stop();
    }

    /// <summary>(1) Caddy still asks for gzip on its own; (2) large response headers pass; (3) connections come from another address; (4) controls.</summary>
    [CaddyFact]
    public async Task Compression_header_size_and_source_address()
    {
        await using var up = await Backend.StartAsync(async ctx =>
        {
            if (ctx.Request.Path == "/big") ctx.Response.Headers["X-Big"] = new string('b', 8000);
            await ctx.Response.WriteAsync($"{ctx.Request.Headers.AcceptEncoding}|{ctx.Connection.RemoteIpAddress}");
        });
        var h = Host("on.test", up.Port);
        h.UpstreamOptions = Opt(o => (o.DisableCompression, o.MaxResponseHeaderKb, o.LocalAddress) = (true, 2, "127.0.0.2"));
        using var c = await RunAsync([h, Host("off.test", up.Port)]);
        Assert.Equal("|127.0.0.2", (await SendAsync(c, "on.test")).Body);
        Assert.Equal("gzip|127.0.0.1", (await SendAsync(c, "off.test")).Body);
        Assert.Equal(502, (await SendAsync(c, "on.test", "/big")).Status);
        Assert.Equal(200, (await SendAsync(c, "off.test", "/big")).Status);
    }

    // ------------------------------------------------------------------ TLS

    private static X509Certificate2 Pfx(string name)
    {
        using var cert = TestCerts.SelfSigned([name]);
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    /// <summary>
    /// (1) the CA is not trusted; (2) CONTROL: the certificate is accepted without it; (3) ServerName is not sent as SNI or not
    /// used for the check; (4) another certificate is accepted too; (5) with verification off, ServerName does not replace the
    /// SNI the manager sends per domain.
    /// </summary>
    [CaddyFact]
    public async Task Own_ca_and_server_name()
    {
        using var cert = Pfx("backend.lan");
        using var other = Pfx("backend.lan");
        var sni = new ConcurrentQueue<string?>();
        await using var up = await Backend.StartAsync(null, o => o.UseHttps(new HttpsConnectionAdapterOptions { ServerCertificateSelector = (_, n) => { sni.Enqueue(n); return cert; } }));
        SiteHost Make(string name, string? ca, string? server, bool insecure = false)
        {
            var h = Host(name, up.Port);
            h.Upstreams[0].Scheme = UpstreamScheme.Https;
            h.UpstreamTlsInsecure = insecure;
            h.UpstreamOptions = Opt(o => (o.TrustedCaPem, o.ServerName) = (ca, server));
            return h;
        }
        var multi = Make("m1.test", null, "fixed.lan", insecure: true);
        multi.Domains.Add("m2.test");
        using var c = await RunAsync([
            Make("ok.test", cert.ExportCertificatePem(), "backend.lan"), Make("noca.test", null, "backend.lan"),
            Make("name.test", cert.ExportCertificatePem(), "other.lan"), Make("otherca.test", other.ExportCertificatePem(), "backend.lan"), multi,
        ]);
        Assert.Equal(200, (await SendAsync(c, "ok.test")).Status);
        Assert.Contains("backend.lan", sni);
        foreach (var bad in new[] { "noca.test", "name.test", "otherca.test" }) Assert.Equal(502, (await SendAsync(c, bad)).Status);
        sni.Clear();
        Assert.Equal(200, (await SendAsync(c, "m2.test")).Status);
        Assert.Equal(["fixed.lan"], sni.Distinct());
    }

    /// <summary>
    /// (1) ports without TLS are contacted with TLS, or all of them without; (2) CONTROL; (3) their health checks use TLS;
    /// (4) the offered groups are not the chosen ones.
    /// </summary>
    [CaddyFact]
    public async Task Ports_without_tls_and_key_exchange_groups()
    {
        await using var plain = await Backend.StartAsync(ctx => ctx.Response.WriteAsync(ctx.Request.Scheme));
        using var cert = Pfx("backend.lan");
        await using var tls = await Backend.StartAsync(ctx => ctx.Response.WriteAsync(ctx.Request.Scheme), o => o.UseHttps(cert));
        SiteHost Make(string name, Action<UpstreamOptions> set, params int[] ports)
        {
            var h = Host(name, ports);
            foreach (var u in h.Upstreams) u.Scheme = UpstreamScheme.Https;
            h.UpstreamTlsInsecure = true;
            h.UpstreamOptions = Opt(set);
            return h;
        }
        var mixed = Make("mixed.test", o => o.PlainHttpPorts = [plain.Port], plain.Port, tls.Port);
        mixed.HealthCheck = new HealthCheck { Enabled = true, IntervalSeconds = 1 };
        using var hello = new TcpListener(IPAddress.Loopback, 0);
        hello.Start();
        var port = ((IPEndPoint)hello.LocalEndpoint).Port;
        using var c = await RunAsync([mixed, Make("all.test", o => o.DialTimeoutSeconds = 2, plain.Port),
            Make("p384.test", o => o.TlsCurves = ["secp384r1"], port), Make("default.test", o => o.DialTimeoutSeconds = 2, port)]);
        await Task.Delay(1500);
        Assert.Equal(["http", "https"], (await BodiesAsync(c, "mixed.test", 4)).Distinct().Order()); // (1)(3)
        Assert.Equal(502, (await SendAsync(c, "all.test")).Status);

        async Task<List<int>> Groups(string host)
        {
            var send = SendAsync(c, host);
            using var tcp = await hello.AcceptTcpClientAsync();
            var head = new byte[5];
            await tcp.GetStream().ReadExactlyAsync(head);
            var record = new byte[BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(3))];
            await tcp.GetStream().ReadExactlyAsync(record);
            tcp.Close();
            await send;
            // ClientHello: type+length (4), version (2), random (32), session id, cipher suites, compression, extensions.
            var pos = 38;
            pos += 1 + record[pos];
            pos += 2 + BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(pos));
            pos += 1 + record[pos] + 2;
            while (BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(pos)) != 10) pos += 4 + BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(pos + 2));
            var n = BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(pos + 4)) / 2;
            return Enumerable.Range(0, n).Select(i => (int)BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(pos + 6 + 2 * i))).ToList();
        }
        Assert.Equal([24], await Groups("p384.test")); // 24 = secp384r1 (RFC 8446 §4.2.7)
        Assert.True((await Groups("default.test")).Count > 1);
    }

    /// <summary>
    /// A certificate Caddy obtains for a name and presents to the upstream. (1) none is presented; (2) it does not come from the
    /// internal CA although no public CA certifies the name; (3) the CA's root is installed into the trust store; (4) a name that
    /// is already listed or served gets a second policy, so Caddy rejects the configuration; (5) the name of a host with its own
    /// or an on-demand certificate is requested from Caddy's default CA; (6) the name of an ACME host is not usable.
    /// </summary>
    [CaddyFact]
    public async Task Client_certificate_obtained_by_caddy()
    {
        using var server = Pfx("backend.lan");
        await using var up = await Backend.StartAsync(async ctx => await ctx.Response.WriteAsync((await ctx.Connection.GetClientCertificateAsync())?.Issuer ?? "none"),
            o => o.UseHttps(new HttpsConnectionAdapterOptions { ServerCertificate = server, ClientCertificateMode = ClientCertificateMode.AllowCertificate, ClientCertificateValidation = (_, _, _) => true }));
        SiteHost Make(string name, string? client)
        {
            var h = Host(name, up.Port);
            h.Upstreams[0].Scheme = UpstreamScheme.Https;
            h.UpstreamTlsInsecure = true;
            h.UpstreamOptions = Opt(o => o.ClientCertificateName = client);
            return h;
        }
        var site = Make("site.local", "site.local");
        (site.Tls, site.ForceHttps) = (TlsMode.Internal, false);
        using var c = await RunAsync([Make("on.test", "proxy.internal"), Make("off.test", null), site], s => s.CertificateNames = ["proxy.internal"]);
        Assert.True(await Wait.For(async () => (await SendAsync(c, "on.test")).Body.Contains("Caddy Local Authority"), TimeSpan.FromSeconds(20)), (await SendAsync(c, "on.test")).Body);
        Assert.Equal("none", (await SendAsync(c, "off.test")).Body);
        Assert.True(await Wait.For(async () => (await SendAsync(c, "site.local")).Body.Contains("Caddy Local Authority"), TimeSpan.FromSeconds(20))); // (4)(6)
        c.UpdateSettings(s => s.CertificateNames = []);
        await c.ApplyAsync();
        var running = (await c.RunningConfigAsync()).ToJsonString();
        Assert.Contains("\"proxy.internal\"", running);
        Assert.False(JsonNode.Parse(running)!["apps"]!["pki"]!["certificate_authorities"]!["local"]!["install_trust"]!.GetValue<bool>()); // (3)

        var own = Host("own.example.com", 1);
        (own.Tls, own.CertificateId) = (TlsMode.Custom, "c1");
        var demand = Host("demand.example.com", 1);
        (demand.Tls, demand.TlsOptions) = (TlsMode.Acme, new HostTlsOptions { OnDemand = true });
        var gen = CaddyConfigGenerator.Generate(Build.Input(c.S.Paths, new CaddySettings { Tls = new() { OnDemandPermissionUrl = "http://127.0.0.1:9/ask" } },
            [own, demand, Make("a.test", "own.example.com"), Make("b.test", "demand.example.com"), Make("c.test", "mail.example.com")],
            certs: [new Certificate { Id = "c1", Name = "own", CertPath = "/c.pem", KeyPath = "/k.pem" }]));
        Assert.Equal(["mail.example.com"], JsonWalk.Descendants(gen.Config).OfType<JsonObject>().Select(o => o["client_certificate_automate"]?.GetValue<string>()).OfType<string>()); // (5)
        Assert.Equal(2, gen.Warnings.Count(w => w.Contains("no client certificate is obtained")));
    }

    /// <summary>
    /// A host with TLS options for visitors and options for its upstream. Ways it could fail: (1) one side's TLS versions or
    /// groups end up on the other; (2) the certificate for the upstream is obtained on demand, or the visitor gets it;
    /// (3) the on-demand permission is asked for it; (4) an exact host under the wildcard inherits either side.
    /// </summary>
    [CaddyFact]
    public async Task Host_tls_options_and_upstream_options_together()
    {
        using var server = Pfx("backend.lan");
        await using var up = await Backend.StartAsync(async ctx => await ctx.Response.WriteAsync(
                $"{ctx.Features.Get<Microsoft.AspNetCore.Connections.Features.ITlsHandshakeFeature>()!.Protocol} {(await ctx.Connection.GetClientCertificateAsync())?.Issuer ?? "none"}"),
            o => o.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificate = server, SslProtocols = SslProtocols.Tls13, ClientCertificateMode = ClientCertificateMode.AllowCertificate, ClientCertificateValidation = (_, _, _) => true,
            }));
        var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var app = await Backend.StartAsync(ctx => { asked.Enqueue(ctx.Request.Query["domain"].ToString()); return Task.CompletedTask; });
        SiteHost Make(string name, HostTlsOptions? tls, UpstreamOptions? options)
        {
            var h = Host(name, up.Port);
            (h.Tls, h.TlsOptions, h.UpstreamOptions, h.UpstreamTlsInsecure) = (TlsMode.Internal, tls, options, true);
            h.Upstreams[0].Scheme = UpstreamScheme.Https;
            return h;
        }
        using var c = await RunAsync([
            Make("*.both.local", new HostTlsOptions { MaxVersion = "tls1.2", Curves = ["secp256r1"], OnDemand = true }, Opt(o => (o.ClientCertificateName, o.TlsCurves) = ("proxy.internal", ["secp384r1"]))),
            Make("exact.both.local", null, null)], s => s.Tls.OnDemandPermissionUrl = $"http://127.0.0.1:{app.Port}/ask");
        var both = await c.HttpsUntilAsync("a.both.local", r => r.Body.Contains("Caddy Local Authority"), TimeSpan.FromSeconds(20));
        Assert.StartsWith("Tls13 ", both.Body); // (1)
        Assert.Contains("Caddy Local Authority", both.Body);
        Assert.Equal(["a.both.local"], both.DnsNames); // (2)
        Assert.Equal("Tls13 none", (await c.HttpsUntilAsync("exact.both.local", r => r.Status == 200, TimeSpan.FromSeconds(20))).Body); // (4)
        Assert.All(asked, n => Assert.Equal("a.both.local", n)); // (3)
        Assert.NotEmpty(asked);

        async Task<SslProtocols?> Offer(string name, SslProtocols only)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, c.HttpsPort);
            await using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            try { await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = name, EnabledSslProtocols = only }); return ssl.SslProtocol; }
            catch (Exception e) when (e is AuthenticationException or IOException) { return null; }
        }
        Assert.Null(await Offer("a.both.local", SslProtocols.Tls13)); // (1)
        Assert.Equal(SslProtocols.Tls12, await Offer("a.both.local", SslProtocols.Tls12));
        Assert.Equal(SslProtocols.Tls13, await Offer("exact.both.local", SslProtocols.Tls13)); // (4)
    }

    /// <summary>
    /// (1) the client certificate is not presented; (2) CONTROL: the backend accepts without it; (3) a certificate whose files
    /// are gone makes Caddy reject the whole configuration; (4) TLS 1.2 renegotiation (IIS) is not answered.
    /// </summary>
    [CaddyFact]
    public async Task Client_certificate_for_the_upstream()
    {
        using var server = Pfx("backend.lan");
        using var client = TestCerts.SelfSigned(["proxy-client"]);
        async Task Who(HttpContext ctx) => await ctx.Response.WriteAsync((await ctx.Connection.GetClientCertificateAsync())?.Thumbprint ?? "none");
        void Https(ListenOptions o, ClientCertificateMode mode, SslProtocols protocols)
        {
            o.Protocols = HttpProtocols.Http1;
            o.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificate = server, ClientCertificateMode = mode, SslProtocols = protocols, ClientCertificateValidation = (_, _, _) => true,
            });
        }
        await using var up = await Backend.StartAsync(Who, o => Https(o, ClientCertificateMode.RequireCertificate, SslProtocols.Tls13 | SslProtocols.Tls12));
        await using var iis = await Backend.StartAsync(Who, o => Https(o, ClientCertificateMode.DelayCertificate, SslProtocols.Tls12));
        using var c = new LiveCaddy();
        c.AddUploadedCertificate("client", client);
        SiteHost Make(string name, int port, bool cert, UpstreamRenegotiation r = UpstreamRenegotiation.Never)
        {
            var h = Host(name, port);
            h.Upstreams[0].Scheme = UpstreamScheme.Https;
            h.UpstreamTlsInsecure = true;
            h.UpstreamOptions = Opt(o => (o.ClientCertificateId, o.Renegotiation) = (cert ? "client" : null, r));
            return h;
        }
        foreach (var h in new[] { Make("with.test", up.Port, true), Make("without.test", up.Port, false), Make("iis.test", iis.Port, true, UpstreamRenegotiation.Once), Make("iisoff.test", iis.Port, true) }) c.Add(h);
        await c.StartAsync();
        await c.ApplyAsync();
        Assert.Equal(client.Thumbprint, (await SendAsync(c, "with.test")).Body);
        Assert.Equal(502, (await SendAsync(c, "without.test")).Status);
        Assert.Equal(client.Thumbprint, (await SendAsync(c, "iis.test")).Body); // (4)
        Assert.NotEqual(client.Thumbprint, (await SendAsync(c, "iisoff.test")).Body);

        File.Delete(c.S.Store.Col<Certificate>().FindById("client").KeyPath);
        var r = await c.ApplyAsync(); // (3)
        Assert.Contains(r.Warnings, w => w.Contains("client certificate") && w.Contains("with.test"));
        Assert.Equal(502, (await SendAsync(c, "with.test")).Status);
    }

    // ------------------------------------------------------------------ forward proxy, DNS

    /// <summary>
    /// (1) requests do not go through the proxy, or without the stored password; (2) CONTROL: they do without the option;
    /// (3) the password is readable in the database, the API or the configuration non-administrators see; (4) it stays readable
    /// in log text; (5) "None" is rejected by Caddy.
    /// </summary>
    [CaddyFact]
    public async Task Forward_proxy_with_a_password()
    {
        await using var up = await Backend.StartAsync();
        var auth = new ConcurrentQueue<string>();
        await using var proxy = await Backend.StartAsync(async ctx => { auth.Enqueue(ctx.Request.Headers.ProxyAuthorization.ToString()); await ctx.Response.WriteAsync("via proxy"); });
        const string password = "p@ss{w}rd/9";
        var on = Host("on.test", up.Port);
        on.UpstreamOptions = Opt(o => (o.ForwardProxy, o.ForwardProxyUrl, o.ForwardProxyPassword) = (ForwardProxyMode.Url, $"http://svc@127.0.0.1:{proxy.Port}", password));
        var none = Host("none.test", up.Port);
        none.UpstreamOptions = Opt(o => o.ForwardProxy = ForwardProxyMode.None);
        using var c = await RunAsync([on, none, Host("off.test", up.Port)]);
        Assert.Equal("via proxy", (await SendAsync(c, "on.test")).Body);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("svc:" + password)), auth.Single());
        Assert.Equal($"{up.Port}", (await SendAsync(c, "off.test")).Body);
        Assert.Equal($"{up.Port}", (await SendAsync(c, "none.test")).Body);

        var stored = c.S.Store.Col<SiteHost>().FindAll().Single(h => h.Domains[0] == "on.test").UpstreamOptions!;
        Assert.Null(stored.ForwardProxyPassword);
        Assert.DoesNotContain("p@ss", stored.ForwardProxyPasswordProtected);
        var config = c.S.Config.BuildConfigJson();
        var escaped = Uri.EscapeDataString(password);
        Assert.Contains(escaped, config);
        Assert.DoesNotContain(escaped, ConfigRedactor.Redact(config)); // (3)
        Assert.Contains("svc:***@127.0.0.1", ConfigRedactor.Redact(config));
        var scrubber = c.S.Provider.GetRequiredService<ISecretScrubber>();
        Assert.DoesNotContain(escaped, scrubber.Scrub($"proxyconnect http://svc:{escaped}@127.0.0.1")); // (4)
    }

    /// <summary>
    /// Upstreams from DNS. (1) A records are not used, or with another port; (2) SRV targets and ports; (3) the listed upstream is
    /// not used while the lookup fails; (4) an https upstream found by an A record is checked against its IP address;
    /// (5) a changed record is not picked up after the refresh time; (6) Resolvers do not serve static upstream names.
    /// </summary>
    [CaddyFact]
    public async Task Upstreams_from_dns()
    {
        await using var a = await Backend.StartAsync();
        await using var b = await Backend.StartAsync();
        using var cert = Pfx("tls.svc.test");
        await using var tls = await Backend.StartAsync(null, o => o.UseHttps(cert));
        using var dns = new MiniDns();
        dns.Srv["_http._tcp.app.svc.test."] = ("node.svc.test.", a.Port);
        dns.A["app.svc.test."] = dns.A["node.svc.test."] = dns.A["tls.svc.test."] = IPAddress.Loopback;
        SiteHost Make(string name, DynamicUpstreams d, params int[] fallback)
        {
            var h = Host(name, fallback);
            h.UpstreamOptions = Opt(o => (o.Dynamic, o.Resolvers) = (d, [$"127.0.0.1:{dns.Port}"]));
            foreach (var u in h.Upstreams) u.Scheme = d.Scheme;
            return h;
        }
        var https = Make("https.test", new DynamicUpstreams { Name = "tls.svc.test", Port = tls.Port, Scheme = UpstreamScheme.Https });
        https.UpstreamOptions!.TrustedCaPem = cert.ExportCertificatePem();
        var named = Host("named.test");
        named.Upstreams = [new Upstream { Host = "node.svc.test", Port = b.Port }];
        named.UpstreamOptions = Opt(o => o.Resolvers = [$"127.0.0.1:{dns.Port}"]);
        var plain = Host("plain.test");
        plain.Upstreams = [new Upstream { Host = "node.svc.test", Port = b.Port }];
        using var c = await RunAsync([
            Make("a.test", new DynamicUpstreams { Name = "app.svc.test", Port = b.Port, IpVersion = DynamicUpstreamIpVersion.V4 }),
            Make("srv.test", new DynamicUpstreams { Kind = DynamicUpstreamKind.Srv, Name = "_http._tcp.app.svc.test", RefreshSeconds = 1 }),
            Make("missing.test", new DynamicUpstreams { Name = "missing.svc.test", Port = 1 }, b.Port), https, named, plain,
        ]);
        Assert.Equal($"{b.Port}", (await SendAsync(c, "a.test")).Body);
        Assert.Equal($"{a.Port}", (await SendAsync(c, "srv.test")).Body);
        Assert.Equal($"{b.Port}", (await SendAsync(c, "missing.test")).Body); // (3)
        Assert.Equal(200, (await SendAsync(c, "https.test")).Status); // (4)
        Assert.Equal($"{b.Port}", (await SendAsync(c, "named.test")).Body); // (6)
        Assert.Equal(502, (await SendAsync(c, "plain.test")).Status); // control
        dns.Srv["_http._tcp.app.svc.test."] = ("node.svc.test.", b.Port);
        Assert.True(await Wait.For(async () => (await SendAsync(c, "srv.test")).Body == $"{b.Port}", TimeSpan.FromSeconds(6))); // (5)
    }

    /// <summary>
    /// Several DNS names. (1) only the first is used; (2) one failing lookup stops the others; (3) CONTROL: with one name its
    /// upstream gets everything; (4) Caddy does fall back to the listed upstreams, so refusing them is wrong; (5) the guard and
    /// the role check only see the first name; (6) https without a common name.
    /// </summary>
    [CaddyFact]
    public async Task Upstreams_from_several_dns_names()
    {
        await using var a = await Backend.StartAsync();
        await using var b = await Backend.StartAsync();
        using var dns = new MiniDns();
        dns.A["one.svc.test."] = dns.A["node.svc.test."] = IPAddress.Loopback;
        dns.Srv["_http._tcp.two.svc.test."] = ("node.svc.test.", b.Port);
        SiteHost Make(string name, params DynamicUpstreams[] sources)
        {
            var h = Host(name);
            h.LoadBalancing = LoadBalancingPolicy.RoundRobin;
            h.UpstreamOptions = Opt(o => (o.Dynamic, o.AdditionalDynamic, o.Resolvers) = (sources[0], [.. sources.Skip(1)], [$"127.0.0.1:{dns.Port}"]));
            return h;
        }
        DynamicUpstreams A(string name, int port) => new() { Name = name, Port = port };
        DynamicUpstreams Srv(string name) => new() { Kind = DynamicUpstreamKind.Srv, Name = name };
        var listed = Make("listed.test", A("gone.svc.test", 1), A("gone2.svc.test", 1));
        listed.Upstreams = [new Upstream { Host = "127.0.0.1", Port = a.Port }];
        using var c = await RunAsync([Make("two.test", A("one.svc.test", a.Port), Srv("_http._tcp.two.svc.test")), Make("broken.test", A("gone.svc.test", 1), Srv("_http._tcp.two.svc.test")),
            Make("one.test", A("one.svc.test", a.Port)), listed]);
        Assert.Equal(new[] { $"{a.Port}", $"{b.Port}" }.Order(), (await BodiesAsync(c, "two.test", 12)).Distinct().Order());
        Assert.Equal([$"{b.Port}"], (await BodiesAsync(c, "broken.test", 3)).Distinct());
        Assert.Equal([$"{a.Port}"], (await BodiesAsync(c, "one.test", 3)).Distinct());
        Assert.Equal(503, (await SendAsync(c, "listed.test")).Status); // (4)

        await using var api = ApiHost.Start(installBinary: true);
        LocalEndpointGuard.TryParseListenPort(api.Store.GetSettings<CaddySettings>().AdminListen, out var admin);
        async Task<string> Post(SiteHost h, HttpStatusCode status, string role = "admin")
        {
            var r = await api.SendAsync(HttpMethod.Post, "/api/hosts/", h, role);
            Assert.Equal(status, r.StatusCode);
            return await r.Content.ReadAsStringAsync();
        }
        Assert.Contains("upstreamOptions.additionalDynamic[0].name", await Post(Make("g.test", A("x.lan", 80), A("localhost", admin)), HttpStatusCode.BadRequest));
        await Post(Make("r.test", A("x.lan", 80), Srv("_http._tcp.y.lan")), HttpStatusCode.Forbidden, "operator"); // (5)
        Assert.Contains("upstreamOptions.additionalDynamic", await Post(listed, HttpStatusCode.BadRequest));
        var https = Make("h.test", A("x.lan", 443), A("y.lan", 443));
        https.UpstreamOptions!.Dynamic!.Scheme = UpstreamScheme.Https;
        Assert.Contains("upstreamOptions.serverName", await Post(https, HttpStatusCode.BadRequest)); // (6)
    }

    /// <summary>UDP DNS server for A and SRV records; everything else is NXDOMAIN.</summary>
    private sealed class MiniDns : IDisposable
    {
        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        public ConcurrentDictionary<string, IPAddress> A { get; } = new();
        public ConcurrentDictionary<string, IPAddress> Aaaa { get; } = new();
        public ConcurrentDictionary<string, (string Target, int Port)> Srv { get; } = new();
        public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

        public MiniDns() => _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var q = await _udp.ReceiveAsync();
                    var answer = Answer(q.Buffer);
                    await _udp.SendAsync(answer, q.RemoteEndPoint);
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException) { }
        });

        private byte[] Answer(byte[] q)
        {
            var pos = 12;
            var name = new StringBuilder();
            while (q[pos] != 0) { name.Append(Encoding.ASCII.GetString(q, pos + 1, q[pos])).Append('.'); pos += q[pos] + 1; }
            var type = BinaryPrimitives.ReadUInt16BigEndian(q.AsSpan(pos + 1));
            var question = q[12..(pos + 5)];
            var n = name.ToString().ToLowerInvariant();
            byte[]? data = type == 1 && A.TryGetValue(n, out var ip) ? ip.GetAddressBytes()
                : type == 28 && Aaaa.TryGetValue(n, out var ip6) ? ip6.GetAddressBytes()
                : type == 33 && Srv.TryGetValue(n, out var s) ? [0, 0, 0, 0, (byte)(s.Port >> 8), (byte)s.Port, .. Name(s.Target)] : null;
            var known = A.ContainsKey(n) || Srv.ContainsKey(n);
            byte[] head = [q[0], q[1], 0x85, (byte)(known ? 0x80 : 0x83), 0, 1, 0, (byte)(data is null ? 0 : 1), 0, 0, 0, 0, .. question];
            return data is null ? head : [.. head, 0xC0, 12, (byte)(type >> 8), (byte)type, 0, 1, 0, 0, 0, 1, (byte)(data.Length >> 8), (byte)data.Length, .. data];
        }

        private static byte[] Name(string fqdn) => [.. fqdn.TrimEnd('.').Split('.').SelectMany(l => new[] { (byte)l.Length }.Concat(Encoding.ASCII.GetBytes(l))), 0];
        public void Dispose() => _udp.Dispose();
    }

    // ------------------------------------------------------------------ streaming, rewrite, locations

    /// <summary>
    /// (1) the first part of a response with a known length waits for the rest; (2) CONTROL; (3) the
    /// backend gets a buffered upload before it is complete; (4) a streamed response is passed on although it is buffered.
    /// </summary>
    [CaddyFact]
    public async Task Flushing_and_buffering()
    {
        await using var up = await Backend.StartAsync(async ctx =>
        {
            if (ctx.Request.Method == "POST")
            {
                await ctx.Request.Body.CopyToAsync(Stream.Null);
                await ctx.Response.WriteAsync("done");
                return;
            }
            if (ctx.Request.Path == "/known") ctx.Response.ContentLength = 10;
            await ctx.Response.WriteAsync("first");
            await ctx.Response.Body.FlushAsync();
            await Task.Delay(1500);
            await ctx.Response.WriteAsync("-last");
        });
        var flush = Host("flush.test", up.Port);
        flush.UpstreamOptions = Opt(o => o.FlushIntervalMs = -1);
        var buffer = Host("buffer.test", up.Port);
        buffer.UpstreamOptions = Opt(o => (o.RequestBuffersKb, o.ResponseBuffersKb) = (64, 64));
        using var c = await RunAsync([flush, buffer, Host("off.test", up.Port)]);
        async Task<long> FirstByte(string host, string path)
        {
            using var http = Client(c);
            using var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Host = host;
            var sw = Stopwatch.StartNew();
            using var r = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            await using var s = await r.Content.ReadAsStreamAsync();
            Assert.Equal(1, await s.ReadAsync(new byte[1]));
            var ms = sw.ElapsedMilliseconds;
            await s.CopyToAsync(Stream.Null);
            return ms;
        }
        Assert.True(await FirstByte("flush.test", "/known") < 1000); // (1)
        Assert.True(await FirstByte("off.test", "/known") > 1200);
        Assert.True(await FirstByte("buffer.test", "/stream") > 1200); // (4)
        Assert.True(await FirstByte("off.test", "/stream") < 1000);
        // Half an upload, a pause, the other half: does the backend get the request before it is complete?
        async Task<bool> SeenEarly(string host)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, c.HttpPort);
            await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"POST /up-{host} HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\nContent-Length: 10\r\n\r\n12345"));
            await Task.Delay(700);
            var early = up.Seen.Contains($"POST /up-{host}");
            await tcp.GetStream().WriteAsync("67890"u8.ToArray());
            Assert.Contains("200 OK", await new StreamReader(tcp.GetStream()).ReadToEndAsync());
            return early;
        }
        Assert.False(await SeenEarly("buffer.test")); // (3)
        Assert.True(await SeenEarly("off.test"));
    }

    /// <summary>
    /// Upgraded connections (WebSocket). (1) they outlive the stream timeout; (2) a configuration change closes them although a
    /// delay is set; (3) CONTROL: without the options they stay, and are closed by a change; (4) the buffer size is rejected.
    /// </summary>
    [CaddyFact]
    public async Task Upgraded_connections_close_when_configured()
    {
        await using var up = await Backend.StartAsync(async ctx =>
        {
            var feature = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpUpgradeFeature>()!;
            ctx.Response.Headers.Upgrade = "echo";
            ctx.Response.Headers.Connection = "Upgrade";
            await using var s = await feature.UpgradeAsync();
            var buf = new byte[64];
            int n;
            while ((n = await s.ReadAsync(buf)) > 0) await s.WriteAsync(buf.AsMemory(0, n));
        });
        var timeout = Host("timeout.test", up.Port);
        timeout.UpstreamOptions = Opt(o => (o.StreamTimeoutSeconds, o.StreamBufferKb) = (1, 8));
        var delay = Host("delay.test", up.Port);
        delay.UpstreamOptions = Opt(o => o.StreamCloseDelaySeconds = 30);
        using var c = await RunAsync([timeout, delay, Host("off.test", up.Port)]);
        async Task<TcpClient> Open(string host)
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, c.HttpPort);
            await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: {host}\r\nConnection: Upgrade\r\nUpgrade: echo\r\n\r\n"));
            var text = "";
            var buf = new byte[1024];
            while (!text.Contains("\r\n\r\n")) text += Encoding.ASCII.GetString(buf, 0, await tcp.GetStream().ReadAsync(buf));
            Assert.StartsWith("HTTP/1.1 101", text);
            return tcp;
        }
        static async Task<bool> Alive(TcpClient tcp)
        {
            try
            {
                await tcp.GetStream().WriteAsync("ping"u8.ToArray());
                using var cts = new CancellationTokenSource(2000);
                return await tcp.GetStream().ReadAsync(new byte[16], cts.Token) > 0;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { return false; }
        }
        using var t = await Open("timeout.test");
        using var d = await Open("delay.test");
        using var o1 = await Open("off.test");
        Assert.True(await Alive(t) && await Alive(d) && await Alive(o1));
        await Task.Delay(1500);
        Assert.False(await Alive(t)); // (1)
        Assert.True(await Alive(o1)); // (3)
        c.Add(Host("new.test", up.Port));
        await c.ApplyAsync();
        await Task.Delay(500);
        Assert.True(await Alive(d));
        Assert.False(await Alive(o1)); // (3)
    }

    /// <summary>
    /// (1) method or URI are not changed for the upstream; (2) the host's options leak into a location without its own, or the
    /// location's are ignored; (3) load balancing details of the host do not apply to locations.
    /// </summary>
    [CaddyFact]
    public async Task Rewrite_and_location_options()
    {
        await using var up = await Backend.StartAsync(ctx => ctx.Response.WriteAsync($"{ctx.Request.Method} {ctx.Request.Path}{ctx.Request.QueryString}"));
        await using var dead = await Backend.StartAsync(async ctx => { ctx.Response.StatusCode = 503; await ctx.Response.WriteAsync("down"); });
        var h = Host("r.test", up.Port);
        h.UpstreamOptions = Opt(o => (o.RewriteMethod, o.RewriteUri) = ("get", "/v2{http.request.uri.path}?from=caddy"));
        h.Balancing = new ProxyBalancing { RetryStatuses = [503] };
        h.Locations =
        [
            new ProxyLocation { Path = "/plain", Upstreams = [new Upstream { Host = "127.0.0.1", Port = up.Port }] },
            new ProxyLocation { Path = "/own", Upstreams = [new Upstream { Host = "127.0.0.1", Port = up.Port }], UpstreamOptions = Opt(o => o.RewriteUri = "/other") },
            new ProxyLocation { Path = "/lb", Upstreams = [new Upstream { Host = "127.0.0.1", Port = dead.Port }, new Upstream { Host = "127.0.0.1", Port = up.Port }] },
        ];
        using var c = await RunAsync([h]);
        Assert.Equal("GET /v2/x?from=caddy", (await SendAsync(c, "r.test", "/x?a=1", "POST", new StringContent("b"))).Body);
        Assert.Equal("GET /plain/x?a=1", (await SendAsync(c, "r.test", "/plain/x?a=1")).Body);
        Assert.Equal("GET /other", (await SendAsync(c, "r.test", "/own/x")).Body);
        for (var i = 0; i < 4; i++) Assert.Equal("GET /lb", (await SendAsync(c, "r.test", "/lb")).Body); // (3)
    }

    /// <summary>
    /// Every option at once is accepted by Caddy, with HTTP/3 on and off, and is left out (with a warning) for Caddy versions that do not know it.
    /// </summary>
    [CaddyFact]
    public async Task Caddy_accepts_every_field()
    {
        using var ca = TestCerts.SelfSigned(["ca.lan"]);
        SiteHost Make(LoadBalancingPolicy policy)
        {
            var h = Host(policy.ToString().ToLowerInvariant() + ".test", 9001, 9002);
            foreach (var u in h.Upstreams) u.Scheme = UpstreamScheme.Https;
            h.LoadBalancing = policy;
            h.Balancing = new ProxyBalancing
            {
                RandomChoose = 2, HashKey = "X-Key", CookieName = "n", CookieMaxAgeSeconds = 5, Fallback = LoadBalancingPolicy.LeastConn, Retries = 2, TryDurationSeconds = 3,
                TryIntervalMs = 100, RetryMethods = ["PUT", "DELETE", "HEAD", "OPTIONS"], RetryStatuses = [429, 502],
            };
            h.HealthCheck = new HealthCheck { Enabled = true, Method = "HEAD", Port = 9003, Body = "x", ExpectBody = "y", MaxSizeKb = 5, FollowRedirects = true, Passes = 2, Fails = 3, Headers = [new HeaderOp { Name = "X-A", Value = "b" }] };
            h.PassiveHealthCheck = new PassiveHealthCheck { Enabled = true, UnhealthyStatus = [5, 429], UnhealthyLatencyMs = 1500, MaxRequests = 50 };
            h.UpstreamOptions = Opt(o =>
            {
                (o.HttpVersion, o.DialTimeoutSeconds, o.ResponseHeaderTimeoutSeconds, o.ReadTimeoutSeconds, o.WriteTimeoutSeconds) = (UpstreamHttpVersion.Http1, 1, 2, 3, 4);
                (o.DisableKeepAlive, o.KeepAliveIdleSeconds, o.MaxIdleConnsPerHost, o.MaxConnsPerHost, o.MaxResponseHeaderKb) = (true, 5, 6, 7, 8);
                (o.DisableCompression, o.LocalAddress, o.Resolvers) = (true, "::1", ["10.0.0.10", "[fd00::1]:5353"]);
                (o.TrustedCaPem, o.ServerName, o.TlsHandshakeTimeoutSeconds, o.Renegotiation) = (ca.ExportCertificatePem(), "{http.request.host}", 9, UpstreamRenegotiation.Freely);
                (o.ForwardProxy, o.ForwardProxyUrl) = (ForwardProxyMode.Url, "socks5://u@proxy.lan:1080");
                (o.FlushIntervalMs, o.RequestBuffersKb, o.ResponseBuffersKb, o.StreamTimeoutSeconds, o.StreamCloseDelaySeconds, o.StreamBufferKb) = (10, 1, 2, 3, 4, 5);
                (o.RewriteMethod, o.RewriteUri) = ("GET", "/x");
                (o.ExpectContinueTimeoutSeconds, o.DialFallbackDelayMs, o.KeepAliveProbeSeconds, o.MaxIdleConns) = (1, 50, 20, 100);
                (o.ReadBufferKb, o.WriteBufferKb, o.VerboseLogs, o.PlainHttpPorts, o.TlsCurves) = (16, 32, true, [9002], ["x25519", "secp256r1"]);
            });
            return h;
        }
        using var c = await RunAsync(Enum.GetValues<LoadBalancingPolicy>().Select(Make));
        c.UpdateSettings(s => s.EnableHttp3 = true);
        await c.ApplyAsync();
        var running = (await c.RunningConfigAsync()).ToJsonString();
        Assert.Contains("\"request_buffers\":4096", running); // HTTP/3 needs at least 4 KiB, 1 KiB was asked for

        var old = CaddyConfigGenerator.Generate(Build.Input(c.S.Paths, new CaddySettings(), [Make(LoadBalancingPolicy.RoundRobin)]) with { InstalledVersion = "v2.11.2" });
        var text = old.Config.ToJsonString();
        Assert.DoesNotContain("stream_buffer_size", text);
        Assert.DoesNotContain("status_code}", text);
        Assert.Equal(2, old.Warnings.Count(w => w.Contains("v2.11.3 or later")));
    }

    // ------------------------------------------------------------------ API: guards, roles, secrets

    private static JsonObject Json(SiteHost h) => JsonSerializer.SerializeToNode(h, JsonDefaults.Api)!.AsObject();

    /// <summary>
    /// (1) the Caddy admin API can be reached through a health check port, an A record name, a forward proxy or the same in
    /// advanced routes; (2) an operator can set or change SRV upstreams; (3) an operator can no longer save a host an
    /// administrator gave SRV upstreams.
    /// </summary>
    [CaddyFact]
    public async Task Protected_endpoints_stay_out_of_reach()
    {
        await using var api = ApiHost.Start(installBinary: true);
        LocalEndpointGuard.TryParseListenPort(api.Store.GetSettings<CaddySettings>().AdminListen, out var admin);
        async Task<string> Refused(SiteHost h, string role = "admin", HttpStatusCode status = HttpStatusCode.BadRequest)
        {
            var r = await api.SendAsync(HttpMethod.Post, "/api/hosts/", h, role);
            var text = await r.Content.ReadAsStringAsync();
            Assert.True(r.StatusCode == status, text);
            return text;
        }
        var port = Host("a.test", 9000);
        port.HealthCheck = new HealthCheck { Enabled = true, Method = "POST", Port = admin, Body = "{}" };
        Assert.Contains("healthCheck.port", await Refused(port));
        var a = Host("a.test");
        a.UpstreamOptions = Opt(o => o.Dynamic = new DynamicUpstreams { Name = "localhost", Port = admin });
        Assert.Contains("upstreamOptions.dynamic.name", await Refused(a));
        var proxy = Host("a.test", 9000);
        proxy.Locations = [new ProxyLocation { Path = "/x", Upstreams = [new Upstream { Host = "10.0.0.1", Port = 80 }], UpstreamOptions = Opt(o => (o.ForwardProxy, o.ForwardProxyUrl) = (ForwardProxyMode.Url, $"http://127.0.0.1:{admin}")) }];
        Assert.Contains("locations[0].upstreamOptions.forwardProxyUrl", await Refused(proxy));
        foreach (var extra in new[]
                 {
                     """{"health_checks":{"active":{"port":PORT}}}""", """{"health_checks":{"active":{"upstream":"127.0.0.1:PORT"}}}""",
                     """{"transport":{"protocol":"http","network_proxy":{"from":"url","url":"http://127.0.0.1:PORT"}}}""",
                 })
        {
            var rp = JsonNode.Parse(extra.Replace("PORT", admin.ToString()))!.AsObject();
            rp["handler"] = "reverse_proxy";
            rp["upstreams"] = new JsonArray(new JsonObject { ["dial"] = "127.0.0.1:9000" });
            var raw = Host("a.test", 9000);
            raw.AdvancedRoutesJson = new JsonArray(new JsonObject { ["handle"] = new JsonArray(rp) }).ToJsonString();
            Assert.Contains("advancedRoutesJson", await Refused(raw));
        }

        var srv = Host("srv.test");
        srv.UpstreamOptions = Opt(o => o.Dynamic = new DynamicUpstreams { Kind = DynamicUpstreamKind.Srv, Name = "_http._tcp.app.lan" });
        await Refused(srv, "operator", HttpStatusCode.Forbidden);
        var created = await api.SendAsync(HttpMethod.Post, "/api/hosts/", srv);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var id = JsonNode.Parse(await created.Content.ReadAsStringAsync())!["item"]!["id"]!.GetValue<string>();
        srv.Notes = "edited";
        Assert.Equal(HttpStatusCode.OK, (await api.SendAsync(HttpMethod.Put, "/api/hosts/" + id, srv, "operator")).StatusCode); // (3)
        srv.UpstreamOptions!.Dynamic!.Name = "_http._tcp.evil.lan";
        Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync(HttpMethod.Put, "/api/hosts/" + id, srv, "operator")).StatusCode);
    }

    /// <summary>
    /// (1) the password is returned by the API; (2) it is lost when a host is saved without it; (3) it is kept for another
    /// proxy URL, so an operator could have it sent to a proxy of their own; (4) "" does not remove it; (5) a used client
    /// certificate can be deleted; (6) wrong values are stored.
    /// </summary>
    [CaddyFact]
    public async Task Password_and_certificate_rules()
    {
        await using var api = ApiHost.Start(installBinary: true);
        var h = Host("p.test", 9000);
        h.UpstreamOptions = Opt(o => (o.ForwardProxy, o.ForwardProxyUrl, o.ForwardProxyPassword) = (ForwardProxyMode.Url, "http://svc@proxy.lan:8080", "geheim-123"));
        var created = await api.SendAsync(HttpMethod.Post, "/api/hosts/", h);
        var text = await created.Content.ReadAsStringAsync();
        Assert.True(created.IsSuccessStatusCode, text);
        Assert.DoesNotContain("geheim", text);
        var id = JsonNode.Parse(text)!["item"]!["id"]!.GetValue<string>();
        string? Stored() => api.Store.Col<SiteHost>().FindById(id).UpstreamOptions?.ForwardProxyPasswordProtected;
        var get = await (await api.SendAsync(HttpMethod.Get, "/api/hosts/" + id)).Content.ReadAsStringAsync(); // (1)
        Assert.DoesNotContain("geheim", get);
        Assert.DoesNotContain("rotected", get);
        Assert.True(JsonNode.Parse(get)!["upstreamOptions"]!["hasForwardProxyPassword"]!.GetValue<bool>());
        async Task Put(Action<JsonObject> change)
        {
            var body = JsonNode.Parse(get)!.AsObject();
            change(body["upstreamOptions"]!.AsObject());
            var r = await api.SendAsync(HttpMethod.Put, "/api/hosts/" + id, body);
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        }
        var first = Stored();
        Assert.NotNull(first);
        await Put(_ => { });
        Assert.Equal(first, Stored());
        await Put(o => o["forwardProxyUrl"] = "http://svc@evil.lan:8080");
        Assert.Null(Stored()); // (3)
        await Put(o => o["forwardProxyPassword"] = "again-456");
        Assert.NotNull(Stored());
        await Put(o => o["forwardProxyPassword"] = "");
        Assert.Null(Stored()); // (4)

        using var pem = TestCerts.SelfSigned(["client"]);
        var files = new CaddyManager.Config.Certificates.CertificateFileStore(api.Store, api.Env.Paths, Microsoft.Extensions.Logging.Abstractions.NullLogger<CaddyManager.Config.Certificates.CertificateFileStore>.Instance);
        var (cp, kp) = files.Write("cc", CaddyManager.Config.Certificates.CertificateParser.FromPem(pem.ExportCertificatePem(), TestCerts.KeyPem(pem)));
        api.Store.Col<Certificate>().Insert(new Certificate { Id = "cc", Name = "client", CertPath = cp, KeyPath = kp });
        await Put(o => { o["forwardProxy"] = "environment"; o["forwardProxyUrl"] = null; o["clientCertificateId"] = "cc"; });
        Assert.Equal(HttpStatusCode.Conflict, (await api.SendAsync(HttpMethod.Delete, "/api/certificates/cc")).StatusCode); // (5)

        async Task Bad(string field, Action<SiteHost> set) // (6)
        {
            var b = Host("bad.test", 9000, 9001);
            set(b);
            var r = await api.SendAsync(HttpMethod.Post, "/api/hosts/", b);
            var t = await r.Content.ReadAsStringAsync();
            Assert.True(r.StatusCode == HttpStatusCode.BadRequest && t.Contains($"\"{field}\""), field + ": " + t);
        }
        await Bad("balancing.hashKey", x => x.LoadBalancing = LoadBalancingPolicy.Header);
        await Bad("balancing.retryMethods", x => x.Balancing = new ProxyBalancing { RetryMethods = ["POST"] });
        await Bad("balancing.retryStatuses", x => x.Balancing = new ProxyBalancing { RetryStatuses = [200] });
        await Bad("upstreams", x => { x.LoadBalancing = LoadBalancingPolicy.WeightedRoundRobin; foreach (var u in x.Upstreams) u.Weight = 0; });
        await Bad("upstreams[0].weight", x => x.Upstreams[0].Weight = -1);
        await Bad("healthCheck.enabled", x => { x.HealthCheck.Enabled = true; x.UpstreamOptions = Opt(o => o.ProxyProtocol = UpstreamProxyProtocol.V2); });
        await Bad("upstreamOptions.httpVersion", x => x.UpstreamOptions = Opt(o => o.HttpVersion = UpstreamHttpVersion.Http3));
        await Bad("upstreamOptions.trustedCaPem", x => x.UpstreamOptions = Opt(o => o.TrustedCaPem = TestCerts.KeyPem(pem)));
        await Bad("upstreamOptions.forwardProxyUrl", x => x.UpstreamOptions = Opt(o => (o.ForwardProxy, o.ForwardProxyUrl) = (ForwardProxyMode.Url, "http://u:secret@proxy.lan")));
        await Bad("upstreamOptions.resolvers", x => x.UpstreamOptions = Opt(o => o.Resolvers = ["dns.lan"]));
        await Bad("upstreamOptions.dynamic.name", x => x.UpstreamOptions = Opt(o => o.Dynamic = new DynamicUpstreams { Kind = DynamicUpstreamKind.Srv, Name = "app.lan" }));
        await Bad("passiveHealthCheck.maxFails", x => x.PassiveHealthCheck = new PassiveHealthCheck { Enabled = true, MaxFails = 0 });
        await Bad("upstreamOptions.rewriteUri", x => x.UpstreamOptions = Opt(o => o.RewriteUri = "no slash"));
    }

    /// <summary>Empty option objects (as the editor may send them) are not stored.</summary>
    [Fact]
    public void Empty_options_are_dropped()
    {
        var h = Host("e.test", 80);
        (h.Balancing, h.PassiveHealthCheck, h.UpstreamOptions) = (new ProxyBalancing(), new PassiveHealthCheck(), new UpstreamOptions { ServerName = " " });
        ModelValidation.Normalize(h);
        Assert.True(h is { Balancing: null, PassiveHealthCheck: null, UpstreamOptions: null });
    }

    // ------------------------------------------------------------------ import

    /// <summary>
    /// A Caddyfile with the matching directives, adapted by the real Caddy, becomes the same options, and the configuration
    /// generated from them has the same reverse_proxy fields.
    /// </summary>
    [CaddyFact]
    public async Task Caddyfile_directives_become_options()
    {
        const string caddyfile = """
            http://a.test {
            	reverse_proxy 10.0.0.1:80 10.0.0.2:80 {
            		lb_policy header X-Tenant {
            			fallback round_robin
            		}
            		lb_retries 3
            		lb_try_duration 7s
            		lb_try_interval 100ms
            		health_uri /up
            		health_port 8081
            		health_method POST
            		health_request_body ping
            		health_body pong
            		health_passes 2
            		health_fails 3
            		health_headers {
            			X-Probe 1
            		}
            		fail_duration 30s
            		max_fails 4
            		unhealthy_status 5xx
            		unhealthy_latency 2s
            		flush_interval -1
            		request_buffers 64KiB
            		stream_timeout 1h
            		stream_close_delay 5m
            		method GET
            		rewrite /v2{uri}
            		transport http {
            			dial_timeout 2s
            			response_header_timeout 30s
            			read_timeout 60s
            			max_conns_per_host 20
            			keepalive 30s
            			keepalive_interval 20s
            			keepalive_idle_conns 50
            			dial_fallback_delay -1s
            			expect_continue_timeout 2s
            			read_buffer 8KiB
            			write_buffer 16KiB
            			compression off
            			proxy_protocol v2
            			resolvers 10.0.0.53
            			versions 1.1
            			local_address 10.0.0.9
            			network_proxy url http://svc:geheim@proxy.lan:3128
            		}
            	}
            	handle_path /api/* {
            		reverse_proxy {
            			dynamic srv _http._tcp.api.lan {
            				refresh 30s
            				grace_period 1m
            			}
            			flush_interval 50ms
            		}
            	}
            }
            http://b.test {
            	reverse_proxy https://10.0.0.1:443 {
            		lb_policy weighted_round_robin 5
            		transport http {
            			tls_server_name app.lan
            			tls_timeout 4s
            			tls_renegotiation once
            			tls_client_auth proxy.internal
            			tls_curves x25519 secp256r1
            			tls_except_ports 8080
            		}
            	}
            }
            http://d.test {
            	reverse_proxy {
            		dynamic multi {
            			a app.lan 8080
            			srv _http._tcp.api.lan
            		}
            		lb_policy cookie node geheimnis
            		verbose_logs
            	}
            }
            http://c.test {
            	reverse_proxy {
            		dynamic a app.lan 8080 {
            			versions ipv4
            		}
            	}
            }
            """;
        using var s = new ConfigServices(installBinary: true);
        var adapted = (await s.Config.AdaptCaddyfileAsync(caddyfile, CancellationToken.None))!.Value;
        var result = Import.CaddyfileImporter.Import(adapted.Json, []);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("not supported"));
        SiteHost Draft(string d) => result.Drafts.Single(x => x.Domains[0] == d);
        var a = Draft("a.test");
        Assert.Null(a.AdvancedRoutesJson);
        Assert.Equal(LoadBalancingPolicy.Header, a.LoadBalancing);
        Assert.Equal(("X-Tenant", LoadBalancingPolicy.RoundRobin, 3, 7, 100), (a.Balancing!.HashKey, a.Balancing.Fallback, a.Balancing.Retries, a.Balancing.TryDurationSeconds, a.Balancing.TryIntervalMs));
        Assert.Equal(("POST", 8081, "ping", "pong", 2, 3, "1"), (a.HealthCheck.Method, a.HealthCheck.Port, a.HealthCheck.Body, a.HealthCheck.ExpectBody, a.HealthCheck.Passes, a.HealthCheck.Fails, a.HealthCheck.Headers.Single().Value));
        Assert.Equal((true, 30, 4, 5, 2000), (a.PassiveHealthCheck!.Enabled, a.PassiveHealthCheck.FailDurationSeconds, a.PassiveHealthCheck.MaxFails, a.PassiveHealthCheck.UnhealthyStatus.Single(), a.PassiveHealthCheck.UnhealthyLatencyMs));
        var o = a.UpstreamOptions!;
        Assert.Equal((-1, 64, 3600, 300, "GET", "/v2{http.request.uri}"), (o.FlushIntervalMs, o.RequestBuffersKb, o.StreamTimeoutSeconds, o.StreamCloseDelaySeconds, o.RewriteMethod, o.RewriteUri));
        Assert.Equal((2, 30, 60, 20, 30, true), (o.DialTimeoutSeconds, o.ResponseHeaderTimeoutSeconds, o.ReadTimeoutSeconds, o.MaxConnsPerHost, o.KeepAliveIdleSeconds, o.DisableCompression));
        Assert.Equal((UpstreamProxyProtocol.V2, UpstreamHttpVersion.Http1, "10.0.0.9", "http://svc@proxy.lan:3128", "geheim"), (o.ProxyProtocol, o.HttpVersion, o.LocalAddress, o.ForwardProxyUrl, o.ForwardProxyPassword));
        Assert.Equal("10.0.0.53:53", CaddyConfigGenerator.ResolverAddress(o.Resolvers.Single()));
        var api = a.Locations.Single();
        Assert.True(api.StripPrefix);
        Assert.Equal((DynamicUpstreamKind.Srv, "_http._tcp.api.lan", 30, 60, 50), (api.UpstreamOptions!.Dynamic!.Kind, api.UpstreamOptions.Dynamic.Name, api.UpstreamOptions.Dynamic.RefreshSeconds, api.UpstreamOptions.Dynamic.GracePeriodSeconds, api.UpstreamOptions.FlushIntervalMs));
        var b = Draft("b.test");
        Assert.Equal((5, "app.lan", 4, UpstreamRenegotiation.Once), (b.Upstreams.Single().Weight, b.UpstreamOptions!.ServerName, b.UpstreamOptions.TlsHandshakeTimeoutSeconds, b.UpstreamOptions.Renegotiation));
        Assert.Equal((20, 50, -1, 2, 8, 16), (o.KeepAliveProbeSeconds, o.MaxIdleConns, o.DialFallbackDelayMs, o.ExpectContinueTimeoutSeconds, o.ReadBufferKb, o.WriteBufferKb));
        Assert.Equal(("proxy.internal", "x25519,secp256r1", 8080), (b.UpstreamOptions.ClientCertificateName, string.Join(',', b.UpstreamOptions.TlsCurves), b.UpstreamOptions.PlainHttpPorts.Single()));
        var multi = Draft("d.test");
        Assert.Equal(("node", "geheimnis", true), (multi.Balancing!.CookieName, multi.Balancing.CookieSecret, multi.UpstreamOptions!.VerboseLogs));
        Assert.Equal(["app.lan", "_http._tcp.api.lan"], multi.UpstreamOptions.DnsSources().Select(d => d.Name));
        var dyn = Draft("c.test").UpstreamOptions!.Dynamic!;
        Assert.Equal((DynamicUpstreamKind.A, "app.lan", 8080, DynamicUpstreamIpVersion.V4), (dyn.Kind, dyn.Name, dyn.Port, dyn.IpVersion));
    }
}
