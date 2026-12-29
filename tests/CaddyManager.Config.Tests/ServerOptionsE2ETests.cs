using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CaddyManager.Config.Generation;
using CaddyManager.Config.Services;
using CaddyManager.Core.Models;
using Microsoft.AspNetCore.Http;

namespace CaddyManager.Config.Tests;

/// <summary>Server, metrics, log and tracing options (CaddySettings.Server / Logs / Tracing) against the real Caddy.</summary>
public sealed class ServerOptionsE2ETests
{
    private static SiteHost Reply(string domain, TlsMode tls = TlsMode.None) => new()
    {
        Kind = HostKind.Response, Domains = [domain], Tls = tls, ForceHttps = false, ResponseStatus = 200, ResponseBody = "served", Compression = false,
    };

    private static async Task<string> RawAsync(LiveCaddy c, string prefix, string host, bool tls = false)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, tls ? c.HttpsPort : c.HttpPort);
        Stream stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(prefix));
        if (tls)
        {
            var ssl = new SslStream(stream, false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(host);
            stream = ssl;
        }
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n"));
        try { return await new StreamReader(stream).ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (IOException ex) { return "closed: " + ex.Message; }
    }

    /// <summary>
    /// Ways it could fail: (1) the address in the PROXY header of an allowed load balancer is not used, over HTTP or HTTPS
    /// (the header comes before the TLS handshake); (2) CONTROL: without the option the header is an invalid request;
    /// (3) a sender that is not allowed can choose its address; (4) clients without the header are refused; (5) the client
    /// address header of a trusted proxy is not read, or the default one still is.
    /// </summary>
    [CaddyFact]
    public async Task Proxy_protocol_and_client_ip_headers()
    {
        await using var upstream = await RecordingBackend.StartAsync(https: false);
        using var c = new LiveCaddy();
        c.Add(Build.Proxy("web.local", upstream.Port));
        c.Add(Build.Proxy("tls.local", upstream.Port, TlsMode.Internal));
        await c.StartAsync();
        await c.ApplyAsync();
        const string header = "PROXY TCP4 203.0.113.7 127.0.0.1 1234 80\r\n";
        Assert.DoesNotContain("HTTP/1.1 200", await RawAsync(c, header, "web.local")); // (2) 400, or closed before it is read

        c.UpdateSettings(s => s.Server = new ServerOptions { ProxyProtocolSources = ["127.0.0.1"], ProxyProtocolTimeoutSeconds = 3 });
        await c.ApplyAsync();
        await c.HttpsUntilAsync("tls.local", r => r.Handshake, TimeSpan.FromSeconds(20)); // (4)
        Assert.Contains("X-Forwarded-For: 203.0.113.7\n", await RawAsync(c, header, "web.local")); // (1)
        Assert.Contains("X-Forwarded-For: 203.0.113.7\n", await RawAsync(c, header, "tls.local", tls: true));
        Assert.Contains("X-Forwarded-For: 127.0.0.1\n", await RawAsync(c, "", "web.local")); // (4)

        c.UpdateSettings(s => s.Server.ProxyProtocolSources = ["192.0.2.0/24"]);
        await c.ApplyAsync();
        Assert.Contains("X-Forwarded-For: 127.0.0.1\n", await RawAsync(c, header, "web.local")); // (3)

        c.UpdateSettings(s => { s.Server = new ServerOptions { ClientIpHeaders = ["CF-Connecting-IP"] }; s.TrustedProxies = ["127.0.0.1"]; }); // (5)
        var list = new AccessList { Id = "l", Name = "l", Rules = [new IpRule { Cidr = "198.51.100.4" }] };
        c.S.Store.Col<AccessList>().Insert(list);
        var host = Reply("list.local");
        host.AccessListId = "l";
        c.Add(host);
        await c.ApplyAsync();
        Assert.Equal(200, (await c.HttpAsync("list.local", "/", ("CF-Connecting-IP", "198.51.100.4"))).Status);
        Assert.Equal(403, (await c.HttpAsync("list.local", "/", ("X-Forwarded-For", "198.51.100.4"))).Status);
    }

    public static IEnumerable<object[]> Rounds() => Enumerable.Range(0, 30).Select(i => new object[] { i });

    [Theory, MemberData(nameof(Rounds))]
    public async Task Diag_early_close(int round)
    {
        using var c = new LiveCaddy();
        c.Add(Reply("t.local"));
        await c.StartAsync();
        c.UpdateSettings(s => s.Server = new ServerOptions { ReadHeaderTimeoutSeconds = 1, IdleTimeoutSeconds = 2 });
        await c.ApplyAsync();
        var lines = new List<string>();
        for (var n = 0; n < 5; n++)
        {
            var whole = Stopwatch.StartNew(); // before the connection: Caddy's second cannot start earlier
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, c.HttpPort);
            var stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: t.lo"));
            var watch = Stopwatch.StartNew();
            var got = ""; var end = "eof"; var buffer = new byte[8192];
            try { int k; while ((k = await stream.ReadAsync(buffer)) > 0) got += Encoding.ASCII.GetString(buffer, 0, k); }
            catch (Exception ex) { end = ex.GetBaseException().ToString().Split('\n')[0]; }
            lines.Add($"round {round} try {n}: {whole.Elapsed.TotalSeconds:0.000}s old stopwatch={watch.Elapsed.TotalSeconds:0.000}s {end} got={got.Replace("\r\n", "|")} port={c.HttpPort}");
        }
        Console.WriteLine("DIAG " + string.Join("\nDIAG ", lines));
        Assert.True(lines.All(l => double.Parse(l.Split(": ")[1].Split('s')[0], System.Globalization.CultureInfo.InvariantCulture) is >= 0.99 and < 4), string.Join("\n", lines) + "\n" + c.ProcessLog());
    }

    /// <summary>
    /// Ways it could fail: (1) a client that sends its headers too slowly, stays idle, or uploads or downloads for too long
    /// is not cut off; (2) Caddy rejects a field; (3) a Caddy that does not know a field gets it; (4) the server options JSON
    /// no longer wins, or wins silently.
    /// </summary>
    [CaddyFact]
    public async Task Timeouts_and_connection_options()
    {
        using var c = new LiveCaddy();
        c.Add(Reply("t.local"));
        await c.StartAsync();
        c.UpdateSettings(s => s.Server = new ServerOptions
        {
            ReadHeaderTimeoutSeconds = 1, IdleTimeoutSeconds = 2, ReadTimeoutSeconds = 30, WriteTimeoutSeconds = 40, KeepAliveIntervalSeconds = 0, KeepAliveIdleSeconds = 20, KeepAliveCount = 4, FullDuplex = true,
        });
        await c.ApplyAsync(); // (2)
        async Task<double> ClosedAfterAsync(string send, bool readResponse)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, c.HttpPort);
            var stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(send));
            var buffer = new byte[8192];
            if (readResponse) Assert.True(await stream.ReadAsync(buffer) > 0);
            var watch = Stopwatch.StartNew();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try { while (await stream.ReadAsync(buffer, cts.Token) > 0) { } }
            catch (OperationCanceledException) { return 99; }
            catch (IOException) { }
            return watch.Elapsed.TotalSeconds;
        }
        Assert.InRange(await ClosedAfterAsync("GET / HTTP/1.1\r\nHost: t.lo", readResponse: false), 0.5, 4); // (1)
        Assert.InRange(await ClosedAfterAsync("GET / HTTP/1.1\r\nHost: t.local\r\n\r\n", readResponse: true), 1.5, 5);
        var srv = (await c.RunningConfigAsync())["apps"]!["http"]!["servers"]!["srv1"]!;
        Assert.Equal("""{"rt":"30s","wt":"40s","ki":"-1s","kd":"20s","kc":4,"fd":true}""", new JsonObject
        {
            ["rt"] = srv["read_timeout"]!.DeepClone(), ["wt"] = srv["write_timeout"]!.DeepClone(), ["ki"] = srv["keepalive_interval"]!.DeepClone(),
            ["kd"] = srv["keepalive_idle"]!.DeepClone(), ["kc"] = srv["keepalive_count"]!.DeepClone(), ["fd"] = srv["enable_full_duplex"]!.DeepClone(),
        }.ToJsonString());

        var s = c.S.Store.GetSettings<CaddySettings>();
        s.Logs = new LogOptions { Compression = "zstd", RollAt = ["00:00"] };
        s.InternalCa.MaintenanceMinutes = 5;
        s.Server.Metrics = s.Server.MetricsExport = true;
        s.Tracing.Endpoint = "http://otel:4318";
        s.AccessLogRollDays = 1;
        var logged = Reply("i.local", TlsMode.Internal);
        logged.AccessLog = true;
        var old = CaddyConfigGenerator.Generate(Build.Input(c.S.Paths, s, [logged]) with { InstalledVersion = "v2.11.0" }); // (3)
        var text = old.ToJson();
        foreach (var field in new[] { "keepalive_idle", "keepalive_count", "roll_at", "roll_compression\": \"zstd", "maintenance_interval", "otlp" }) Assert.DoesNotContain(field, text);
        Assert.Equal(6, old.Warnings.Count(w => w.Contains("installed: v2.11.0")));

        c.UpdateSettings(x => x.ServerOptionsJson = """{"idle_timeout":"7s","max_header_bytes":20000}"""); // (4)
        var r = await c.ApplyAsync();
        Assert.Equal("7s", (await c.RunningConfigAsync())["apps"]!["http"]!["servers"]!["srv1"]!["idle_timeout"]!.GetValue<string>());
        Assert.Contains(r.Warnings, w => w.Contains("server options JSON sets idle_timeout,") && !w.Contains("max_header_bytes"));
    }

    /// <summary>
    /// Ways it could fail: (1) no request metrics are collected; (2) CONTROL: they are without the option; (3) the separate
    /// listener serves anything but /metrics, clients that are not allowed, or the admin API; (4) a network address without
    /// allowed clients is opened, or accepted by the API; (5) metrics appear on the sites.
    /// </summary>
    [CaddyFact]
    public async Task Metrics_are_collected_and_served_privately()
    {
        using var c = new LiveCaddy();
        c.Add(Reply("m.local"));
        await c.StartAsync();
        await c.ApplyAsync();
        using var http = new HttpClient();
        async Task<string> AdminMetrics()
        {
            await c.HttpAsync("m.local", "/");
            return await http.GetStringAsync($"http://127.0.0.1:{c.AdminPort}/metrics");
        }
        Assert.DoesNotContain("caddy_http_requests_total", await AdminMetrics()); // (2)

        var port = Net.FreeTcpPort();
        c.UpdateSettings(s => s.Server = new ServerOptions { Metrics = true, MetricsPerHost = true, MetricsListen = $"127.0.0.1:{port}" });
        await c.ApplyAsync();
        Assert.Matches("caddy_http_requests_total\\{[^}]*host=\"m.local\"", await AdminMetrics()); // (1)
        Assert.Contains("caddy_http_requests_total", await http.GetStringAsync($"http://127.0.0.1:{port}/metrics"));
        foreach (var path in new[] { "/", "/config/", "/metrics/x" }) // (3)
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"http://127.0.0.1:{port}{path}")).StatusCode);
        Assert.Equal("served", (await c.HttpAsync("m.local", "/metrics")).Body); // (5)

        c.UpdateSettings(s => { s.Server.MetricsListen = $"0.0.0.0:{port}"; s.Server.MetricsClients = ["192.0.2.0/24"]; });
        await c.ApplyAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync($"http://127.0.0.1:{port}/metrics")).StatusCode);
        c.UpdateSettings(s => s.Server.MetricsClients = []);
        Assert.Contains((await c.ApplyAsync()).Warnings, w => w.Contains("metrics listener")); // (4)
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"http://127.0.0.1:{port}/metrics"));
        await using var api = ApiHost.Start(installBinary: true);
        var bad = await api.SendAsync(HttpMethod.Put, "/api/settings/caddy", new { server = new { metrics = true, metricsListen = "0.0.0.0:9180" } });
        Assert.Contains("server.metricsClients", await bad.Content.ReadAsStringAsync());
    }

    private sealed class LogServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public ConcurrentQueue<JsonObject> Lines { get; } = new();
        public int Port { get; }

        public LogServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(); } catch (Exception) { return; }
                    _ = Task.Run(async () =>
                    {
                        using var reader = new StreamReader(client.GetStream());
                        try { while (await reader.ReadLineAsync() is { } line) Lines.Enqueue(JsonNode.Parse(line)!.AsObject()); } catch (IOException) { }
                    });
                }
            });
        }

        public void Dispose() => _listener.Dispose();
    }

    private static List<JsonObject> AccessLines(LiveCaddy c)
    {
        var file = Path.Combine(c.S.Paths.AccessLogDir, "log.local.log");
        return !File.Exists(file) ? [] : ReadShared(file).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
    }

    /// <summary>Caddy keeps its logs open: Windows only lets others read them with write sharing.</summary>
    private static string ReadShared(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(fs).ReadToEnd();
    }

    /// <summary>
    /// Ways it could fail: (1) addresses, parameters or headers still appear in the access log, in any spelling or field;
    /// (2) the filters stop cookie hashing or the traffic statistics log; (3) extra fields are missing; (4) forwarded lines
    /// are missing, lack the constant fields or carry what the filters remove; (5) hosts without an access log are
    /// forwarded; (6) a log server that is down stops Caddy from loading the configuration; (7) rotation settings are
    /// not used.
    /// </summary>
    [CaddyFact]
    public async Task Access_log_privacy_extra_fields_forwarding_and_rotation()
    {
        using var logs = new LogServer();
        using var c = new LiveCaddy(s =>
        {
            s.ServerOptionsJson = """{"logs":{"should_log_credentials":true}}""";
            s.AccessLogHashedCookies = ["sid"];
            s.Logs = new LogOptions
            {
                KeepIpv4Bits = 8, KeepIpv6Bits = 32, RedactedQueryParameters = ["token"], OmittedHeaders = ["x-api-key", "Authorization"],
                ForwardTo = $"tcp/127.0.0.1:{logs.Port}", ForwardFields = new() { ["site"] = "hq" },
                FileSizeMb = 1, FilesKept = 3, FileKeepDays = 2, Compression = "zstd", LocalTime = true, RollAt = ["00:00", "12:30"],
            };
        });
        var host = Reply("log.local");
        host.AccessLog = true;
        host.AccessLogFields = [new AccessLogField { Name = "request_id", Value = "{http.request.header.X-Request-Id}" }, new AccessLogField { Name = "team", Value = "web" }];
        c.Add(host);
        c.Add(Reply("quiet.local"));
        await c.StartAsync();
        await c.ApplyAsync();
        await c.HttpAsync("log.local", "/p?token=s3cret&q=1", ("X-Api-Key", "k3y"), ("Authorization", "Bearer b34rer"), ("X-Request-Id", "r-1"), ("Cookie", "sid=c00kie"), ("X-Forwarded-For", "198.51.100.77"));
        await c.HttpAsync("quiet.local", "/quiet");
        await Wait.Until(() => Task.FromResult(AccessLines(c).Count > 0 && logs.Lines.Any(l => l["request"] is not null)), TimeSpan.FromSeconds(10), () => string.Join("\n", logs.Lines.Select(l => l.ToJsonString())));
        var forwarded = logs.Lines.First(l => l["request"] is not null);
        foreach (var line in new[] { AccessLines(c)[0], forwarded })
        {
            var text = line.ToJsonString();
            foreach (var secret in new[] { "s3cret", "k3y", "b34rer", "c00kie", "198.51.100.77", "127.0.0.1" }) Assert.DoesNotContain(secret, text); // (1)(2)(4)
            Assert.Equal("127.0.0.0", line["request"]!["remote_ip"]!.GetValue<string>());
            Assert.Equal("/p?q=1&token=REDACTED", line["request"]!["uri"]!.GetValue<string>());
            Assert.Equal("r-1", line["request_id"]!.GetValue<string>()); // (3)
            Assert.Equal("web", line["team"]!.GetValue<string>());
        }
        Assert.Equal("hq", forwarded["site"]!.GetValue<string>()); // (4)
        Assert.DoesNotContain(logs.Lines, l => l.ToJsonString().Contains("/quiet")); // (5)
        Assert.Contains("127.0.0.1", ReadShared(c.S.Paths.StatsLogFile)); // (2)
        await Wait.Until(() => { c.HttpAsync("quiet.local", "/").Wait(); return Task.FromResult(logs.Lines.Any(l => l["request"] is null && l["site"]!.GetValue<string>() == "hq")); }, TimeSpan.FromSeconds(10), c.ProcessLog); // process log

        var padding = new string('a', 12000);
        for (var i = 0; i < 110; i++) await c.HttpAsync("log.local", "/" + padding); // (7) more than 1 MB
        Assert.True(await Wait.For(() => Task.FromResult(Directory.GetFiles(c.S.Paths.AccessLogDir, "log.local-*.zst").Length == 1), TimeSpan.FromSeconds(10)),
            string.Join("\n", Directory.GetFiles(c.S.Paths.AccessLogDir)));

        logs.Dispose();
        c.UpdateSettings(s => s.Logs.ForwardTo = "udp/127.0.0.1:1");
        await c.ApplyAsync();
        c.UpdateSettings(s => s.Logs.ForwardTo = $"tcp/127.0.0.1:{Net.FreeTcpPort()}"); // (6)
        await c.ApplyAsync();
        Assert.Equal("served", (await c.HttpAsync("log.local", "/after")).Body);
    }

    /// <summary>
    /// Ways it could fail: (1) no spans reach the collector, or without its headers and service name; (2) metrics are not
    /// exported; (3) the headers are readable in the configuration, the API or error texts; (4) variables are set although
    /// nothing is exported; (5) requests fail when the collector is down.
    /// </summary>
    [CaddyFact]
    public async Task Traces_and_metrics_reach_the_collector()
    {
        var bodies = new ConcurrentDictionary<string, string>();
        await using var collector = await RecordingBackend.StartAsync(https: false, custom: async ctx =>
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms);
            bodies.AddOrUpdate(ctx.Request.Path, Encoding.Latin1.GetString(ms.ToArray()), (_, b) => b + Encoding.Latin1.GetString(ms.ToArray()));
            return true;
        });
        using var c = new LiveCaddy(s =>
        {
            s.Tracing = new TracingOptions { Enabled = true, Endpoint = $"http://127.0.0.1:{collector.Port}", ServiceName = "edge-1", SamplePercent = 100 };
            s.Server = new ServerOptions { Metrics = true, MetricsExport = true };
        });
        c.UpdateSettings(s => s.TracingHeadersProtected = c.S.Protect("x-api-key=c0llect0r"));
        c.Add(Reply("traced.local"));
        await c.StartAsync();
        await c.ApplyAsync();
        Assert.Equal("served", (await c.HttpAsync("traced.local", "/some")).Body);
        Assert.True(await Wait.For(() => Task.FromResult(bodies.ContainsKey("/v1/traces")), TimeSpan.FromSeconds(15)), c.ProcessLog()); // (1)
        Assert.Contains("GET traced.local", bodies["/v1/traces"]);
        Assert.Contains("edge-1", bodies["/v1/traces"]);
        Assert.All(collector.Requests, r => Assert.Equal("c0llect0r", r.Headers["x-api-key"]));
        // (2) the exporter sends every minute; reloading the configuration flushes it.
        c.UpdateSettings(s => s.Server = new ServerOptions());
        await c.ApplyAsync();
        Assert.True(await Wait.For(() => Task.FromResult(bodies.ContainsKey("/v1/metrics")), TimeSpan.FromSeconds(15)), c.ProcessLog());
        Assert.Contains("caddy_http_requests", bodies["/v1/metrics"]);

        Assert.DoesNotContain("c0llect0r", (await c.RunningConfigAsync()).ToJsonString()); // (3)
        Assert.DoesNotContain("c0llect0r", c.S.Config.Scrub("failed: c0llect0r"));
        var settings = c.S.Store.GetSettings<CaddySettings>();
        Assert.Equal("c0llect0r", CaddyConfigGenerator.TelemetryEnvironment(settings, "x-api-key=c0llect0r")["OTEL_EXPORTER_OTLP_HEADERS"].Split('=')[1]);
        settings.Tracing.Enabled = false;
        Assert.Empty(CaddyConfigGenerator.TelemetryEnvironment(settings, "x=y")); // (4)

        await collector.DisposeAsync();
        Assert.Equal("served", (await c.HttpAsync("traced.local", "/down")).Body); // (5)

        await using var api = ApiHost.Start(installBinary: true);
        var put = await api.SendAsync(HttpMethod.Put, "/api/settings/caddy", new { tracing = new { enabled = true, endpoint = "http://otel.corp.local:4318" }, tracingHeaders = "x-api-key=c0llect0r" });
        var body = await put.Content.ReadAsStringAsync();
        Assert.True(put.StatusCode == HttpStatusCode.OK, body);
        Assert.DoesNotContain("c0llect0r", body);
        foreach (var role in new[] { "viewer", "admin" })
        {
            var get = JsonNode.Parse(await (await api.SendAsync(HttpMethod.Get, "/api/settings/caddy", role: role)).Content.ReadAsStringAsync())!;
            Assert.True(get["hasTracingHeaders"]!.GetValue<bool>());
            Assert.DoesNotContain("racingHeadersProtected", get.ToJsonString());
        }
        Assert.Contains("tracingHeaders", await (await api.SendAsync(HttpMethod.Put, "/api/settings/caddy", new { tracingHeaders = "no pair" })).Content.ReadAsStringAsync());
    }

    /// <summary>
    /// The API: every nested option survives a round trip, unknown ones are refused with the field's name, viewers cannot
    /// change them, and the options an existing client does not send stay as they are.
    /// </summary>
    [CaddyFact]
    public async Task Options_round_trip_and_are_validated()
    {
        await using var api = ApiHost.Start(installBinary: true);
        async Task<string> Put(object body, HttpStatusCode expected = HttpStatusCode.BadRequest, string role = "admin")
        {
            var r = await api.SendAsync(HttpMethod.Put, "/api/settings/caddy", body, role: role);
            var text = await r.Content.ReadAsStringAsync();
            Assert.True(r.StatusCode == expected, $"{r.StatusCode}: {text}");
            return text;
        }
        await Put(new { tls = new { minVersion = " TLS1.3 ", curves = new[] { "X25519" } }, logs = new { forwardTo = "logs.corp.local:5170" }, certificates = new { keyType = "rsa4096" } }, HttpStatusCode.OK);
        var s = api.Store.GetSettings<CaddySettings>();
        Assert.Equal(("tls1.3", "x25519", "tcp/logs.corp.local:5170", "rsa4096"), (s.Tls.MinVersion, s.Tls.Curves.Single(), s.Logs.ForwardTo, s.Certificates.KeyType));
        await Put(new { logLevel = "warn" }, HttpStatusCode.OK);
        Assert.Equal("tls1.3", api.Store.GetSettings<CaddySettings>().Tls.MinVersion);
        await Put(new { tls = new { } }, HttpStatusCode.Forbidden, "operator");

        foreach (var (body, field) in new (object, string)[]
        {
            (new { tls = new { minVersion = "tls1.1" } }, "tls.minVersion"),
            (new { tls = new { minVersion = "tls1.3", maxVersion = "tls1.2" } }, "tls.maxVersion"),
            (new { tls = new { maxVersion = "tls1.2" }, enableHttp3 = true }, "tls.maxVersion"),
            (new { tls = new { cipherSuites = new[] { "TLS_RSA_WITH_RC4_128_SHA" } } }, "tls.cipherSuites"),
            (new { tls = new { echPublicName = "*.example.com" } }, "tls.echPublicName"),
            (new { tls = new { echPublicName = "ech.example.com", echPublish = true } }, "tls.echPublish"),
            (new { certificates = new { keyType = "dsa" } }, "certificates.keyType"),
            (new { certificates = new { renewalWindowPercent = 100 } }, "certificates.renewalWindowPercent"),
            (new { internalCa = new { certificateLifetimeHours = 200 } }, "internalCa.certificateLifetimeHours"),
            (new { internalCa = new { intermediateLifetimeDays = 3650 } }, "internalCa.intermediateLifetimeDays"),
            (new { internalCa = new { acmeServerClients = new[] { "all" } } }, "internalCa.acmeServerClients[0]"),
            (new { server = new { clientIpHeaders = new[] { "CF-Connecting-IP" } } }, "server.clientIpHeaders"),
            (new { server = new { metricsListen = "127.0.0.1:18453", metrics = true } }, "server.metricsListen"),
            (new { logs = new { rollAt = new[] { "24:00" } } }, "logs.rollAt[0]"),
            (new { logs = new { forwardTo = "unix//var/run/x" } }, "logs.forwardTo"),
            (new { tracing = new { enabled = true } }, "tracing.endpoint"),
        })
            Assert.Contains($"\"{field}\"", await Put(body));

        object Host(object[] fields) => new { kind = "response", domains = new[] { "f.example.com" }, tls = "none", accessLog = true, accessLogFields = fields };
        foreach (var value in new[] { "{http.request.header.Authorization}", "{http.request.cookie.sid}", "{env.SECRET}", "{file.C:\\x}" })
        {
            var r = await api.SendAsync(HttpMethod.Post, "/api/hosts", Host([new { name = "x", value }]));
            Assert.Contains("accessLogFields[0].value", await r.Content.ReadAsStringAsync());
        }
        var ok = await api.SendAsync(HttpMethod.Post, "/api/hosts", Host([new { name = "id", value = "{http.request.uuid}" }]));
        Assert.True(ok.StatusCode == HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Caddyfile import. Ways it could fail: (1) TLS options, key type, on-demand or log fields of a site are lost or put on
    /// another site; (2) a log field that writes secrets becomes a field instead of an advanced route; (3) global options
    /// disappear without saying where to set them; (4) sites without options get some.
    /// </summary>
    [CaddyFact]
    public async Task Caddyfile_options_are_imported()
    {
        using var c = new LiveCaddy();
        await c.StartAsync();
        var (json, _) = await c.Admin.AdaptCaddyfileAsync("""
            {
            	key_type rsa2048
            	ocsp_interval 2h
            	on_demand_tls {
            		ask http://localhost:9/ask
            	}
            	servers {
            		client_ip_headers X-A
            		trusted_proxies static 10.0.0.0/8
            		listener_wrappers {
            			proxy_protocol {
            				allow 10.0.0.1/32
            			}
            			tls
            		}
            	}
            	ech p.example.com
            }
            a.example.com {
            	tls {
            		protocols tls1.3
            		curves x25519
            		alpn h2
            		key_type p384
            		on_demand
            	}
            	log
            	log_append rid {http.request.uuid}
            	log_append auth {http.request.header.Authorization}
            	respond a
            }
            b.example.com {
            	respond b
            }
            """);
        var r = CaddyManager.Config.Import.CaddyfileImporter.Import(json, []);
        var a = r.Drafts.Single(d => d.Domains[0] == "a.example.com");
        Assert.Equal(("tls1.3", "x25519", "h2", "p384", true), (a.TlsOptions!.MinVersion, a.TlsOptions.Curves.Single(), a.TlsOptions.Alpn.Single(), a.TlsOptions.KeyType, a.TlsOptions.OnDemand)); // (1)
        Assert.Equal("rid", Assert.Single(a.AccessLogFields).Name);
        Assert.Contains("Authorization", a.AdvancedRoutesJson); // (2)
        Assert.Null(r.Drafts.Single(d => d.Domains[0] == "b.example.com").TlsOptions); // (4)
        foreach (var hint in new[] { "client_ip_headers", "listener_wrappers", "Certificate options", "http://localhost:9/ask", "TLS (Encrypted ClientHello)", "rsa2048" }) // (3)
            Assert.Contains(r.Warnings, w => w.Contains(hint));
    }
}
