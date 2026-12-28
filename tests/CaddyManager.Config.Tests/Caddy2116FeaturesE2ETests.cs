using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CaddyManager.Config.Generation;
using CaddyManager.Core;
using CaddyManager.Core.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CaddyManager.Config.Tests;

/// <summary>
/// End-to-end checks, against the real Caddy binary, of the Caddy v2.11.6 features the console got later than the others:
/// certificates for names without a site (tls_automate_names), per-host minimum transfer rates, the largest single write
/// (max_write_chunk), the request_body timeouts Caddy removed, and the import of the matching Caddyfile directives.
/// https://github.com/caddyserver/caddy/releases/tag/v2.11.6
/// </summary>
public sealed class Caddy2116FeaturesE2ETests
{
    /// <summary>
    /// "Certificates without a site" (CaddySettings.CertificateNames).
    /// Ways it could fail:
    /// (1) no certificate is obtained for the name; (2) CONTROL: the handshake succeeds without the setting too, so (1)
    ///     proves nothing; (3) the name is served like a site instead of by the unknown-host answer;
    /// (4) a name a host already has a policy for gets a second one, which makes Caddy reject the configuration;
    /// (5) a name under a wildcard host shares the wildcard certificate instead of getting its own;
    /// (6) a name a plain-HTTP host serves gets no certificate; (7) Caddy installs its root into the trust store because
    ///     no host uses the internal CA; (8) a public name is sent to the internal CA, or a wildcard without DNS-01;
    /// (9) a name a host serves with a custom certificate is managed anyway; (10) the API stores an invalid name.
    /// </summary>
    [CaddyFact]
    public async Task Names_without_a_site_get_certificates()
    {
        var report = E2EArtifacts.Report(nameof(Names_without_a_site_get_certificates));
        using var c = new LiveCaddy();
        c.Add(Reply("site.local", TlsMode.Internal));
        c.Add(Reply("*.wild.local", TlsMode.Internal));
        c.Add(Reply("plain.local", TlsMode.None));
        await c.StartAsync();
        await c.ApplyAsync();
        Assert.True((await c.HttpsUntilAsync("a.wild.local", r => r.Handshake, TimeSpan.FromSeconds(20))).DnsNames is ["*.wild.local"]);
        Assert.False((await c.HttpsAsync("mail.internal")).Handshake); // (2)

        c.UpdateSettings(s => s.CertificateNames = ["mail.internal", "site.local", "a.wild.local", "plain.local"]);
        await c.ApplyAsync(); // (4)
        foreach (var name in new[] { "mail.internal", "a.wild.local", "plain.local" }) // (1)(5)(6)
        {
            var r = await c.HttpsUntilAsync(name, x => x.DnsNames.SequenceEqual([name]), TimeSpan.FromSeconds(20));
            report[name] = r.ToJson();
            Assert.True(r.DnsNames.SequenceEqual([name]), r.ToJson().ToJsonString());
            if (name != "a.wild.local") Assert.NotEqual("served", r.Body); // (3)
        }
        Assert.Equal("served", (await c.HttpsAsync("site.local")).Body);

        // (7)(8)(9) generated configuration.
        JsonObject Gen(List<SiteHost> hosts, List<string> names, Action<CaddySettings>? more = null, List<Certificate>? certs = null)
        {
            var s = new CaddySettings { CertificateNames = names };
            more?.Invoke(s);
            return CaddyConfigGenerator.Generate(Build.Input(c.S.Paths, s, hosts, certs: certs)).Config;
        }
        static List<string> SubjectsOf(JsonObject config, Func<JsonNode, bool> policy) => config["apps"]!["tls"]!["automation"]!["policies"]!.AsArray()
            .Where(p => policy(p!)).SelectMany(p => p!["subjects"]!.AsArray()).Select(x => x!.GetValue<string>()).ToList();
        static bool Internal(JsonNode p) => p["issuers"]![0]!["module"]!.GetValue<string>() == "internal";
        static bool Dns(JsonNode p) => p["issuers"]![0]!["challenges"]?["dns"] is not null;

        var mixed = Gen([], ["mail.example.com", "nas.local", "10.0.0.5", "intranet"]);
        Assert.False(mixed["apps"]!["pki"]!["certificate_authorities"]!["local"]!["install_trust"]!.GetValue<bool>()); // (7)
        Assert.Equal(["10.0.0.5", "intranet", "nas.local"], SubjectsOf(mixed, Internal));
        Assert.Equal(["mail.example.com"], SubjectsOf(mixed, p => !Internal(p))); // (8)
        var dns = Gen([], ["*.example.com", "mail.example.com"], s => { s.DnsProvider = "cloudflare"; });
        Assert.Equal(["*.example.com"], SubjectsOf(dns, Dns));
        // A host under a listed wildcard that cannot be issued (no DNS-01) keeps its own certificate.
        Assert.Contains("www.example.com", Gen([Reply("www.example.com", TlsMode.Acme)], ["*.example.com"])
            ["apps"]!["tls"]!["certificates"]!["automate"]!.AsArray().Select(x => x!.GetValue<string>()));
        var cert = new Certificate { Id = "c1", Name = "own", CertPath = "/c.pem", KeyPath = "/k.pem" };
        var custom = Reply("own.example.com", TlsMode.Custom);
        custom.CertificateId = "c1";
        var gen = CaddyConfigGenerator.Generate(Build.Input(c.S.Paths, new CaddySettings { CertificateNames = ["own.example.com"] }, [custom], certs: [cert]));
        Assert.Null(gen.Config["apps"]!["tls"]!["certificates"]!["automate"]); // (9)
        Assert.Contains(gen.Warnings, w => w.Contains("own.example.com") && w.Contains("Certificates without a site"));

        // (10)
        await using var api = ApiHost.Start(installBinary: true);
        var bad = await api.SendAsync(HttpMethod.Put, "/api/settings/caddy", new JsonObject { ["certificateNames"] = new JsonArray("ok.example.com", "not a name") });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("certificateNames[1]", await bad.Content.ReadAsStringAsync());
        var ok = await api.SendAsync(HttpMethod.Put, "/api/settings/caddy", new JsonObject { ["certificateNames"] = new JsonArray(" Mail.Internal ", "mail.internal", "") });
        Assert.True(ok.StatusCode == HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
        Assert.Equal(["mail.internal"], api.Store.GetSettings<CaddySettings>().CertificateNames);
        E2EArtifacts.Write("certificates-without-a-site.json", report);
    }

    private static SiteHost Reply(string domain, TlsMode tls) => new()
    {
        Kind = HostKind.Response, Domains = [domain], Tls = tls, ForceHttps = false, ResponseStatus = 200, ResponseBody = "served", Compression = false,
    };

    /// <summary>
    /// Per-host minimum upload rates (SiteHost.ReadMinRateBytes).
    /// Ways it could fail:
    /// (1) the host's rate is not applied, so its trickling upload completes; (2) it is applied to other hosts too;
    /// (3) 0 does not lift the global minimum for the host; (4) Caddy rejects the configuration; (5) a Caddy older than
    ///     v2.11.6 gets the handler; (6) the API stores values out of range.
    /// </summary>
    [CaddyFact]
    public async Task Host_minimum_rates_replace_the_global_ones()
    {
        var report = E2EArtifacts.Report(nameof(Host_minimum_rates_replace_the_global_ones));
        await using var upstream = await RecordingBackend.StartAsync(https: false, custom: async ctx =>
        {
            // Only Caddy may cut slow uploads here, not Kestrel's own minimum rate.
            ctx.Features.Get<Microsoft.AspNetCore.Server.Kestrel.Core.Features.IHttpMinRequestBodyDataRateFeature>()!.MinDataRate = null;
            using var body = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(body, ctx.RequestAborted);
            await ctx.Response.WriteAsync($"received {body.Length}");
            return true;
        });
        using var c = new LiveCaddy(s => s.ReadIdleTimeoutSeconds = 2);
        var strict = Build.Proxy("strict.test", upstream.Port);
        var other = Build.Proxy("other.test", upstream.Port);
        strict.ReadMinRateBytes = 1000;
        c.Add(strict);
        c.Add(other);
        await c.StartAsync();
        await c.ApplyAsync(); // (4)

        // 20 bytes every 300 ms for 6 s (about 67 bytes/s): never idle for 2 s, far below 1000 bytes/s.
        async Task<bool> CompletesAsync(string host)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, c.HttpPort);
            await using var stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST /up HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\nContent-Length: 400\r\n\r\n"));
            var reader = Task.Run(async () =>
            {
                using var all = new MemoryStream();
                try { await stream.CopyToAsync(all); } catch (IOException) { }
                return Encoding.Latin1.GetString(all.ToArray());
            });
            try
            {
                for (var sent = 0; sent < 400 && !reader.IsCompleted; sent += 20)
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(new string('x', 20)));
                    await Task.WhenAny(reader, Task.Delay(300));
                }
            }
            catch (IOException) { }
            return (await reader.WaitAsync(TimeSpan.FromSeconds(10))).Contains("received 400");
        }

        var first = await Task.WhenAll(CompletesAsync("strict.test"), CompletesAsync("other.test"));
        report["hostRate1000"] = new JsonObject { ["strict"] = first[0], ["other"] = first[1] };
        Assert.False(first[0]); // (1)
        Assert.True(first[1]);  // (2)

        c.UpdateSettings(s => s.ReadMinRateBytes = 1000);
        strict.ReadMinRateBytes = 0;
        c.S.Store.Col<SiteHost>().Update(strict);
        await c.ApplyAsync();
        var second = await Task.WhenAll(CompletesAsync("strict.test"), CompletesAsync("other.test"));
        report["globalRate1000Host0"] = new JsonObject { ["strict"] = second[0], ["other"] = second[1] };
        Assert.True(second[0]);  // (3)
        Assert.False(second[1]);

        // (5)
        var old = CaddyConfigGenerator.Generate(Build.Input(c.S.Paths, new CaddySettings { MaxWriteChunkKb = 8 }, [strict]) with { InstalledVersion = "v2.11.4" });
        Assert.Empty(JsonWalk.Handlers(old.Config, "timeouts"));
        Assert.DoesNotContain("max_write_chunk", old.Config.ToJsonString());
        Assert.Contains(old.Warnings, w => w.Contains("strict.test") && w.Contains("v2.11.6"));
        Assert.Contains(old.Warnings, w => w.Contains("write size") && w.Contains("v2.11.6"));

        // (6)
        await using var api = ApiHost.Start(installBinary: true);
        var r = await api.SendAsync(HttpMethod.Post, "/api/hosts", new
        {
            kind = "proxy", domains = new[] { "t.test" }, tls = "none", upstreams = new[] { new { host = "127.0.0.1", port = upstream.Port } },
            readMinRateBytes = -1, writeMinRateBytes = -1, maxWriteChunkKb = 0,
        });
        var text = await r.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.All(new[] { "readMinRateBytes", "writeMinRateBytes", "maxWriteChunkKb" }, f => Assert.Contains(f, text));
        E2EArtifacts.Write("host-minimum-rates.json", report);
    }

    /// <summary>
    /// "Largest write" (CaddySettings.MaxWriteChunkKb, SiteHost.MaxWriteChunkKb): one write must finish within the
    /// download idle timeout. A client reads a 20 MiB file at about 1 MiB/s with a 3 s timeout.
    /// Ways it could fail:
    /// (1) the global size is not applied: with 16 MiB in one write the download is not cut; (2) the host's smaller size
    ///     is not applied: its download is cut too; (3) CONTROL: the download is cut with Caddy's default as well;
    /// (4) a host with only its own timeout loses the global size (up to v2.11.7 the handler used 64 KiB then).
    /// </summary>
    [CaddyFact]
    public async Task Largest_write_decides_how_slow_a_client_may_read()
    {
        var report = E2EArtifacts.Report(nameof(Largest_write_decides_how_slow_a_client_may_read));
        const int size = 20 * 1024 * 1024;
        using var c = new LiveCaddy(s => s.WriteIdleTimeoutSeconds = 3);
        var root = c.S.Env.WebRoot();
        File.WriteAllBytes(Path.Combine(root, "big.bin"), new byte[size]);
        SiteHost Files(string domain) => new() { Kind = HostKind.Static, Domains = [domain], Tls = TlsMode.None, RootPath = root, Compression = false };
        var small = Files("small.test");
        c.Add(Files("global.test"));
        c.Add(small);
        await c.StartAsync();
        await c.ApplyAsync();

        async Task<long> DownloadAsync(string host)
        {
            using var tcp = new TcpClient { ReceiveBufferSize = 64 * 1024 };
            await tcp.ConnectAsync(IPAddress.Loopback, c.HttpPort);
            await using var stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET /big.bin HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n"));
            var buffer = new byte[64 * 1024];
            var clock = Stopwatch.StartNew();
            long total = 0;
            try
            {
                int n;
                while ((n = await stream.ReadAsync(buffer)) > 0)
                {
                    total += n;
                    var ahead = total / 1048576.0 - clock.Elapsed.TotalSeconds;
                    if (ahead > 0.05) await Task.Delay(TimeSpan.FromSeconds(ahead));
                }
            }
            catch (IOException) { }
            return total;
        }

        var control = DownloadAsync("global.test");
        Assert.True(await control >= size, "cut with Caddy's default write size"); // (3)

        c.UpdateSettings(s => s.MaxWriteChunkKb = CaddyConfigGenerator.MaxWriteChunkKb);
        await c.ApplyAsync();
        var global = DownloadAsync("global.test");
        var cut = await global;
        report["bytesWith16MiBWrites"] = cut;
        Assert.InRange(cut, 1, size - 1); // (1)

        small.MaxWriteChunkKb = 16;
        c.S.Store.Col<SiteHost>().Update(small);
        await c.ApplyAsync();
        var both = await Task.WhenAll(DownloadAsync("small.test"), DownloadAsync("global.test"));
        report["host16KiB"] = both[0];
        report["otherHostStillGlobal"] = both[1];
        Assert.True(both[0] >= size); // (2)
        Assert.InRange(both[1], 1, size - 1); // (4)
        E2EArtifacts.Write("largest-write.json", report);
    }

    /// <summary>
    /// request_body lost read_timeout / write_timeout in v2.11.6. (1) CONTROL: Caddy really rejects them; (2) saving a
    /// host with such a route is refused with the replacement named; (3) other request_body routes are still accepted.
    /// </summary>
    [CaddyFact]
    public async Task Removed_request_body_timeouts_are_refused_with_the_replacement()
    {
        using var c = new LiveCaddy();
        c.Add(Reply("a.test", TlsMode.None));
        await c.StartAsync();
        await c.ApplyAsync();
        var config = await c.RunningConfigAsync();
        config["apps"]!["http"]!["servers"]![CaddyConfigGenerator.HttpServerName]!["routes"]!.AsArray()
            .Insert(0, new JsonObject { ["handle"] = new JsonArray(new JsonObject { ["handler"] = "request_body", ["read_timeout"] = 1_000_000_000L }) });
        var rejected = await Assert.ThrowsAnyAsync<Exception>(() => c.LoadRawAsync(config));
        Assert.Contains("read_timeout", rejected.Message); // (1)

        await using var api = ApiHost.Start(installBinary: true,
            configure: s => s.AddSingleton<ICaddyBinaryManager>(new DnsChallengeFixesTests.Binary("http.handlers.timeouts")));
        Task<HttpResponseMessage> Save(ApiHost target, string handler) => target.SendAsync(HttpMethod.Post, "/api/hosts", new
        {
            kind = "response", domains = new[] { "b.test" }, tls = "none", responseStatus = 200, advancedRoutesJson = $"[{{\"handle\":[{{\"handler\":\"subroute\",\"routes\":[{{\"handle\":[{handler}]}}]}}]}}]",
        });
        var bad = await Save(api, "{\"handler\":\"request_body\",\"max_size\":1000,\"write_timeout\":1000000000}");
        var text = await bad.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("advancedRoutesJson", text); // (2)
        Assert.Contains("v2.11.6", text);
        await using var real = ApiHost.Start(installBinary: true); // validates with the real Caddy
        var ok = await Save(real, "{\"handler\":\"request_body\",\"max_size\":1000}");
        Assert.True(ok.StatusCode == HttpStatusCode.OK, await ok.Content.ReadAsStringAsync()); // (3)
    }

    /// <summary>
    /// Caddyfile import of the v2.11.6/v2.11.7 directives, through the real `caddy adapt`: timeouts → the host's fields,
    /// url_pattern + reverse_proxy → a location; what has no host field is named in a warning, not lost silently.
    /// A timeouts block the fields cannot express stays an advanced route.
    /// </summary>
    [CaddyFact]
    public async Task Caddyfile_import_maps_timeouts_and_url_patterns()
    {
        const string caddyfile = """
            {
            	tls_automate_names mail.example.com
            }
            a.test {
            	timeouts {
            		read_timeout 90s 500
            		write_timeout 30s
            		max_write_chunk 16KiB
            	}
            	@book url_pattern /books/:id
            	reverse_proxy @book 127.0.0.1:9001
            	reverse_proxy 127.0.0.1:9000 {
            		proxy_status_name edge01
            	}
            }
            b.test {
            	timeouts {
            		read_timeout 1500ms
            	}
            	respond "hi"
            }
            """;
        await using var api = ApiHost.Start(installBinary: true);
        var response = await api.SendAsync(HttpMethod.Post, "/api/config/caddyfile/import", new { caddyfile });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        var raw = JsonNode.Parse(text)!.AsObject();
        var drafts = raw["drafts"]!.Deserialize<List<SiteHost>>(JsonDefaults.Api)!.ToDictionary(d => d.Domains[0]);
        var a = drafts["a.test"];
        Assert.Equal((90, 500, 30, null, 16), (a.ReadIdleTimeoutSeconds, a.ReadMinRateBytes, a.WriteIdleTimeoutSeconds, a.WriteMinRateBytes, a.MaxWriteChunkKb));
        Assert.Null(a.AdvancedRoutesJson);
        var location = Assert.Single(a.Locations);
        Assert.Equal(("/books/:id", 9001), (location.UrlPattern, location.Upstreams.Single().Port));
        Assert.Equal(9000, a.Upstreams.Single().Port);
        Assert.Null(drafts["b.test"].ReadIdleTimeoutSeconds);
        Assert.Contains("timeouts", drafts["b.test"].AdvancedRoutesJson);
        var warnings = raw["warnings"]!.AsArray().Select(w => w!.GetValue<string>()).ToList();
        Assert.Contains(warnings, w => w.Contains("mail.example.com") && w.Contains("Certificates without a site"));
        Assert.Contains(warnings, w => w.Contains("edge01") && w.Contains("Proxy-Status name"));
    }
}
