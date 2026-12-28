using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using CaddyManager.Config.Generation;
using CaddyManager.Core.Models;
using Microsoft.AspNetCore.Http;

namespace CaddyManager.Config.Tests;

/// <summary>
/// TLS and certificate options (CaddySettings.Tls / Certificates / InternalCa, SiteHost.TlsOptions) against the real Caddy:
/// what a client negotiates and which certificate it gets, each with the behaviour without the option as control.
/// </summary>
public sealed class TlsOptionsE2ETests
{
    private static SiteHost Reply(string domain, TlsMode tls = TlsMode.Internal, HostTlsOptions? options = null) => new()
    {
        Kind = HostKind.Response, Domains = [domain], Tls = tls, TlsOptions = options, ForceHttps = false, ResponseStatus = 200, ResponseBody = domain, Compression = false,
    };

    private sealed record Session(SslProtocols Version, TlsCipherSuite Cipher, string Alpn, X509Certificate2 Certificate);

    /// <summary>One handshake; null when the server refuses it.</summary>
    private static async Task<Session?> HandshakeAsync(LiveCaddy c, string sni, SslProtocols versions = SslProtocols.None, params string[] alpn)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, c.HttpsPort);
        await using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = sni, EnabledSslProtocols = versions, AllowTlsResume = false,
                ApplicationProtocols = alpn.Select(a => new SslApplicationProtocol(a)).ToList(),
            });
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException)
        {
            return null;
        }
        return new Session(ssl.SslProtocol, ssl.NegotiatedCipherSuite, ssl.NegotiatedApplicationProtocol.ToString(), X509CertificateLoader.LoadCertificate(ssl.RemoteCertificate!.GetRawCertData()));
    }

    /// <summary>
    /// "*.w.test" with the internal CA and "www.w.test" with ACME: Caddy uses the first issuance policy that matches, so
    /// the internal CA issued www.w.test's certificate as long as its policy came first.
    /// </summary>
    [Fact]
    public async Task Acme_host_under_an_internal_wildcard_asks_its_own_ca()
    {
        var closed = Net.FreeTcpPort();
        using var c = new LiveCaddy(s =>
        {
            s.AcmeCa = AcmeCa.Custom;
            s.CustomAcmeDirectory = $"https://127.0.0.1:{closed}/acme/directory";
        });
        c.Add(Reply("*.w.test"));
        c.Add(Reply("www.w.test", TlsMode.Acme));
        await c.StartAsync();
        await c.ApplyAsync();
        Assert.True(await Wait.For(() => Task.FromResult(Lines("www.w.test").Any(l => l.Contains($"127.0.0.1:{closed}"))), TimeSpan.FromSeconds(30)),
            "Caddy never contacted the ACME CA for www.w.test:\n" + string.Join("\n", Lines("www.w.test")));
        Assert.DoesNotContain(Lines("www.w.test"), l => l.Contains("certificate obtained successfully"));

        IEnumerable<string> Lines(string name) => c.ProcessLog().Split('\n').Where(l => l.Contains(name));
    }

    private static async Task ReadyAsync(LiveCaddy c, params string[] names)
    {
        foreach (var n in names)
        {
            var r = await c.HttpsUntilAsync(n, x => x.Handshake, TimeSpan.FromSeconds(20));
            Assert.True(r.Handshake, $"{n}: {r.Error}\n{c.ProcessLog()}");
        }
    }

    /// <summary>
    /// Ways it could fail: (1) the global version, cipher or ALPN choice has no effect; (2) a host cannot differ from it, in
    /// either direction; (3) a host under a wildcard host with options inherits those; (4) Caddy rejects a cipher suite or
    /// group the UI offers, or HTTP/2 breaks with a short cipher list; (5) TlsConnectionPolicyJson no longer wins, silently.
    /// </summary>
    [CaddyFact]
    public async Task Versions_ciphers_and_alpn_apply_globally_and_per_host()
    {
        using var c = new LiveCaddy();
        c.Add(Reply("default.local"));
        c.Add(Reply("old.local", options: new HostTlsOptions { MinVersion = "tls1.2", MaxVersion = "tls1.2", CipherSuites = ["TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384"], Alpn = ["http/1.1"] }));
        c.Add(Reply("*.wild.local", options: new HostTlsOptions { MinVersion = "tls1.2", Alpn = ["http/1.1"] }));
        c.Add(Reply("a.wild.local"));
        await c.StartAsync();
        c.UpdateSettings(s => s.Tls = new());
        await c.ApplyAsync();
        await ReadyAsync(c, "default.local", "old.local", "b.wild.local", "a.wild.local");
        Assert.Equal(SslProtocols.Tls12, (await HandshakeAsync(c, "default.local", SslProtocols.Tls12))!.Version); // control

        c.UpdateSettings(s => { s.Tls.MinVersion = "tls1.3"; });
        await c.ApplyAsync();
        Assert.Null(await HandshakeAsync(c, "default.local", SslProtocols.Tls12)); // (1)
        Assert.Equal("h2", (await HandshakeAsync(c, "default.local", SslProtocols.None, "h2", "http/1.1"))!.Alpn);
        var old = (await HandshakeAsync(c, "old.local", SslProtocols.None, "h2", "http/1.1"))!; // (2)
        Assert.Equal((SslProtocols.Tls12, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384, "http/1.1"), (old.Version, old.Cipher, old.Alpn));
        Assert.NotNull(await HandshakeAsync(c, "b.wild.local", SslProtocols.Tls12));
        Assert.Null(await HandshakeAsync(c, "a.wild.local", SslProtocols.Tls12)); // (3)
        Assert.Equal("h2", (await HandshakeAsync(c, "a.wild.local", SslProtocols.None, "h2", "http/1.1"))!.Alpn);

        // (4) everything the UI offers, then one non-HTTP/2 cipher with HTTP/2 still offered.
        c.UpdateSettings(s => s.Tls = new TlsOptions { CipherSuites = [.. CaddyConfigGenerator.CipherSuiteNames], Curves = [.. CaddyConfigGenerator.CurveNames], Alpn = [.. CaddyConfigGenerator.AlpnNames] });
        await c.ApplyAsync();
        c.UpdateSettings(s => s.Tls = new TlsOptions { MaxVersion = "tls1.2", CipherSuites = ["TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384"], Curves = ["secp384r1"] });
        await c.ApplyAsync();
        var http2 = await c.HttpsAsync("default.local");
        Assert.True(http2.Body == "default.local", http2.ToJson().ToJsonString());

        // (5)
        c.UpdateSettings(s => { s.Tls = new TlsOptions { MinVersion = "tls1.3" }; s.TlsConnectionPolicyJson = """{"protocol_min":"tls1.2"}"""; });
        var r = await c.ApplyAsync();
        Assert.Contains(r.Warnings, w => w.Contains("protocol_min") && w.Contains("The JSON is used"));
        Assert.NotNull(await HandshakeAsync(c, "default.local", SslProtocols.Tls12));
    }

    /// <summary>
    /// Ways it could fail: (1) clients without SNI, or with an unknown name, still get no certificate; (2) a request for
    /// another host over this connection is answered although strict SNI is on; (3) CONTROL: both already happen without.
    /// </summary>
    [CaddyFact]
    public async Task Default_and_fallback_names_and_strict_sni()
    {
        using var c = new LiveCaddy();
        c.Add(Reply("one.local"));
        c.Add(Reply("two.local"));
        await c.StartAsync();
        await c.ApplyAsync();
        await ReadyAsync(c, "one.local", "two.local");
        Assert.False((await c.HttpsAsync(null)).Handshake); // (3)
        Assert.False((await c.HttpsAsync("unknown.example")).Handshake);
        Assert.StartsWith("HTTP/1.1 200", await CrossHostAsync(c));

        c.UpdateSettings(s => s.Tls = new TlsOptions { DefaultSni = "one.local", FallbackSni = "two.local", StrictSniHost = true });
        await c.ApplyAsync();
        Assert.Equal(["one.local"], (await c.HttpsAsync(null)).DnsNames); // (1)
        Assert.Equal(["two.local"], (await c.HttpsAsync("unknown.example")).DnsNames);
        Assert.StartsWith("HTTP/1.1 421", await CrossHostAsync(c)); // (2)
        Assert.Equal("one.local", (await c.HttpsAsync("one.local")).Body);
    }

    /// <summary>A request for two.local over a connection opened for one.local (HttpClient would send the Host as SNI).</summary>
    private static async Task<string> CrossHostAsync(LiveCaddy c)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, c.HttpsPort);
        await using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync("one.local");
        await ssl.WriteAsync("GET / HTTP/1.1\r\nHost: two.local\r\nConnection: close\r\n\r\n"u8.ToArray());
        return await new StreamReader(ssl).ReadToEndAsync();
    }

    /// <summary>
    /// Ways it could fail: (1) the key type is not used, globally or for one host; (2) with key types per host, a wildcard
    /// policy listed first takes over an exact name; (3) lifetimes and names of the internal CA are ignored.
    /// </summary>
    [CaddyFact]
    public async Task Key_types_and_internal_ca_options()
    {
        using var c = new LiveCaddy(s =>
        {
            s.Certificates = new CertificateOptions { KeyType = "p384", RenewalWindowPercent = 50, ReusePrivateKeys = true, DisableOcspStapling = true, OcspCheckMinutes = 30, RenewCheckMinutes = 5, StorageCleanHours = 12,
                OcspResponders = new() { ["http://ocsp.example.com"] = "" } };
            s.InternalCa = new InternalCaOptions
            {
                Name = "Contoso", RootCommonName = "Contoso Test Root", IntermediateCommonName = "Contoso Test Issuing", IntermediateLifetimeDays = 30,
                CertificateLifetimeHours = 48, MaintenanceMinutes = 5, RenewalWindowPercent = 30,
            };
        });
        c.Add(Reply("plain.local"));
        c.Add(Reply("*.keys.local"));
        c.Add(Reply("rsa.keys.local", options: new HostTlsOptions { KeyType = "rsa2048" }));
        await c.StartAsync();
        await c.ApplyAsync();
        await ReadyAsync(c, "plain.local", "rsa.keys.local", "x.keys.local");
        var plain = (await c.HttpsAsync("plain.local")).Certificate!;
        Assert.Equal(384, plain.GetECDsaPublicKey()!.KeySize); // (1)
        var rsa = await c.HttpsUntilAsync("rsa.keys.local", r => r.DnsNames.SequenceEqual(["rsa.keys.local"]), TimeSpan.FromSeconds(20));
        Assert.Equal(2048, rsa.Certificate!.GetRSAPublicKey()?.KeySize); // (1)(2)
        Assert.Equal(384, (await c.HttpsAsync("x.keys.local")).Certificate!.GetECDsaPublicKey()!.KeySize);

        Assert.InRange((plain.NotAfter - plain.NotBefore).TotalHours, 47, 49); // (3)
        Assert.Contains("Contoso Test Issuing", plain.Issuer);
        var authority = Path.Combine(c.S.Paths.CaddyStorageDir, "pki", "authorities", "local");
        Assert.Contains("Contoso Test Root", X509Certificate2.CreateFromPem(File.ReadAllText(Path.Combine(authority, "root.crt"))).Subject);
        var intermediate = X509Certificate2.CreateFromPem(File.ReadAllText(Path.Combine(authority, "intermediate.crt")));
        Assert.InRange((intermediate.NotAfter - intermediate.NotBefore).TotalDays, 29, 31);
    }

    /// <summary>
    /// Ways it could fail: (1) an allowed name gets no certificate, or the wildcard's; (2) a refused name gets one; (3) the
    /// application is not asked; (4) without a permission URL the host is served on demand anyway; (5) a host under the
    /// on-demand wildcard no longer gets its certificate up front; (6) the API accepts a URL that allows everything
    /// (Caddy's admin API answers 200), an on-demand host without the URL, or removing the URL while hosts need it.
    /// </summary>
    [CaddyFact]
    public async Task On_demand_certificates_need_permission()
    {
        await using var app = await RecordingBackend.StartAsync(https: false, custom: ctx =>
        {
            ctx.Response.StatusCode = ctx.Request.Query["domain"] == "shop.customers.local" ? 200 : 404;
            return Task.FromResult(true);
        });
        using var c = new LiveCaddy(s => s.Tls.OnDemandPermissionUrl = $"http://127.0.0.1:{app.Port}/allowed?key=1");
        c.Add(Reply("*.customers.local", options: new HostTlsOptions { OnDemand = true }));
        c.Add(Reply("fixed.customers.local"));
        await c.StartAsync();
        await c.ApplyAsync();
        var fixedHost = await c.HttpsUntilAsync("fixed.customers.local", r => r.Handshake, TimeSpan.FromSeconds(20));
        Assert.Equal(["fixed.customers.local"], fixedHost.DnsNames); // (5)
        Assert.DoesNotContain(app.Requests, r => r.Path.Contains("fixed"));
        Assert.Equal(["shop.customers.local"], (await c.HttpsAsync("shop.customers.local")).DnsNames); // (1)
        Assert.False((await c.HttpsAsync("evil.customers.local")).Handshake); // (2)
        Assert.Contains(app.Requests, r => r.Path == "/allowed?domain=evil.customers.local&key=1"); // (3)

        c.UpdateSettings(s => s.Tls.OnDemandPermissionUrl = null);
        var r = await c.ApplyAsync();
        Assert.Contains(r.Warnings, w => w.Contains("permission URL")); // (4)
        Assert.DoesNotContain("on_demand", (await c.RunningConfigAsync()).ToJsonString());

        await using var api = ApiHost.Start(installBinary: true); // (6)
        var admin = api.Store.GetSettings<CaddySettings>().AdminListen;
        async Task<(HttpStatusCode Status, string Body)> Put(object tls)
        {
            var res = await api.SendAsync(HttpMethod.Put, "/api/settings/caddy", new { tls });
            return (res.StatusCode, await res.Content.ReadAsStringAsync());
        }
        object host = new { kind = "response", domains = new[] { "*.saas.example.com" }, tls = "acme", tlsOptions = new { onDemand = true } };
        var refused = await api.SendAsync(HttpMethod.Post, "/api/hosts", host);
        Assert.Contains("tlsOptions.onDemand", await refused.Content.ReadAsStringAsync());
        foreach (var bad in new[] { $"http://{admin}/config/", "http://u:p@app.local/", "http://{env.X}/", "ftp://app.local" })
            Assert.Contains("tls.onDemandPermissionUrl", (await Put(new { onDemandPermissionUrl = bad })).Body);
        Assert.Equal(HttpStatusCode.OK, (await Put(new { onDemandPermissionUrl = "http://app.local/ask" })).Status);
        var created = await api.SendAsync(HttpMethod.Post, "/api/hosts", host);
        Assert.True(created.StatusCode == HttpStatusCode.OK, await created.Content.ReadAsStringAsync());
        var cleared = await Put(new { });
        Assert.True(cleared.Status == HttpStatusCode.BadRequest && cleared.Body.Contains("*.saas.example.com"), cleared.Body);
    }

    /// <summary>
    /// Ways it could fail: (1) no ECH keys are created, or no certificate for the public name; (2) hosts stop working for
    /// clients without ECH; (3) the DNS provider is not asked to publish, or without the switch it is.
    /// </summary>
    [Dns01Fact]
    public async Task Encrypted_client_hello_keys_are_created_and_published()
    {
        using var c = new LiveCaddy(s =>
        {
            s.Tls.EchPublicName = "public.ech.local";
            s.LogLevel = "debug";
            s.DnsProvider = "rfc2136";
            s.DnsProviderOptions = new() { ["server"] = "127.0.0.1:1", ["key_name"] = "k", ["key_alg"] = "hmac-sha256" };
        }, E2ETools.CaddyDns().Path);
        c.S.Store.SaveSettings(WithDnsSecret(c));
        c.Add(Reply("secret.local"));
        c.Add(Reply("www.example.com", TlsMode.Custom));
        var cert = c.AddUploadedCertificate("own", TestCerts.SelfSigned(["www.example.com"]));
        var own = c.S.Store.Col<SiteHost>().FindAll().Single(h => h.Domains[0] == "www.example.com");
        own.CertificateId = cert.Id;
        c.S.Store.Col<SiteHost>().Update(own);
        await c.StartAsync();
        await c.ApplyAsync();
        Assert.Equal(["public.ech.local"], (await c.HttpsUntilAsync("public.ech.local", r => r.Handshake, TimeSpan.FromSeconds(20))).DnsNames); // (1)
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(c.S.Paths.CaddyStorageDir, "ech"), "*", SearchOption.AllDirectories));
        Assert.Equal("secret.local", (await c.HttpsUntilAsync("secret.local", r => r.Handshake, TimeSpan.FromSeconds(20))).Body); // (2)
        Assert.DoesNotContain("publishing ECH config list", c.ProcessLog()); // (3)

        c.UpdateSettings(s => s.Tls.EchPublish = true);
        await c.ApplyAsync();
        await Wait.Until(() => Task.FromResult(c.ProcessLog().Contains("publishing ECH config list")), TimeSpan.FromSeconds(20), c.ProcessLog);
        var line = c.ProcessLog().Split('\n').First(l => l.Contains("publishing ECH config list"));
        Assert.Equal(["www.example.com"], JsonNode.Parse(line)!["domains"]!.AsArray().Select(x => x!.GetValue<string>())); // only public names
    }

    private static CaddySettings WithDnsSecret(LiveCaddy c)
    {
        var s = c.S.Store.GetSettings<CaddySettings>();
        s.DnsProviderSecretsProtected = c.S.Protect("""{"key":"c2VjcmV0LWtleS1mb3ItdGVzdHM="}""");
        return s;
    }

    /// <summary>
    /// ACME options against Pebble, which offers profiles with different lifetimes. Ways it could fail: (1) the profile or
    /// key type is not sent; (2) Caddy rejects the issuer options; (3) the DNS challenge ignores the delegated domain.
    /// </summary>
    [Dns01Fact]
    public async Task Acme_profile_chain_and_dns_delegation()
    {
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        await using var dns = new DnsTestServer([("site.test", false), ("delegated.test", true)], "k", key);
        dns.AddCname("_acme-challenge.www.site.test", "_acme-challenge.delegated.test");
        using var c = new LiveCaddy(caddyBinary: E2ETools.CaddyDns().Path);
        using var pebble = await PebbleProcess.StartAsync(E2ETools.Pebble().Path!, dns.Endpoint, Path.Combine(c.S.Paths.DataDir, "pebble"));
        c.UpdateSettings(s =>
        {
            s.AcmeCa = AcmeCa.Custom;
            (s.CustomAcmeDirectory, s.CustomAcmeRootPath) = (pebble.Directory, pebble.CaPemPath);
            s.DnsProvider = "rfc2136";
            s.DnsProviderOptions = new() { ["server"] = dns.Endpoint, ["key_name"] = "k", ["key_alg"] = "hmac-sha256" };
            s.DnsProviderSecretsProtected = c.S.Protect(new JsonObject { ["key"] = Convert.ToBase64String(key) }.ToJsonString());
            s.DnsResolvers = [dns.Endpoint];
            s.DefaultAcmeChallenge = AcmeChallengeType.Dns;
            s.Certificates = new CertificateOptions
            {
                AcmeProfile = "shortlived", KeyType = "rsa2048", AcmeTimeoutSeconds = 60, PreferSmallestChain = true, PreferredRoots = ["Pebble Root CA"], PreferredIssuers = ["Other"],
                DnsOverrideDomain = "_acme-challenge.delegated.test",
            };
        });
        c.Add(Reply("www.site.test", TlsMode.Acme));
        await c.StartAsync();
        await c.ApplyAsync(); // (2)
        var r = await c.HttpsUntilAsync("www.site.test", x => x.Handshake, TimeSpan.FromSeconds(90));
        Assert.True(r.Handshake, r.Error + "\n" + c.ProcessLog() + pebble.Output);
        Assert.InRange((r.Certificate!.NotAfter - r.Certificate.NotBefore).TotalDays, 5, 8); // (1) "shortlived" = 6 days, "default" = 90
        Assert.Equal(2048, r.Certificate.GetRSAPublicKey()?.KeySize);
        Assert.Contains(dns.Updates, u => u.Operation == "add" && u.Name == "_acme-challenge.delegated.test." && u.Rcode == 0); // (3)
    }

    /// <summary>
    /// The ACME server of the internal CA, used by a second Caddy. Ways it could fail: (1) the directory is not served over a
    /// trusted internal certificate; (2) clients outside the allowed addresses reach it; (3) names outside the allowed ones
    /// are ordered; (4) it takes the name of an existing host; (5) other paths are answered.
    /// </summary>
    [CaddyFact]
    public async Task Acme_server_for_the_internal_ca()
    {
        using var c = new LiveCaddy(s => s.InternalCa = new InternalCaOptions
        {
            AcmeServerHost = "localhost", // Windows only resolves this name, not *.localhost, and the client looks it up
            AcmeServerAllow = ["*.corp.localhost"], AcmeServerDeny = ["secret.corp.localhost"], AcmeServerLifetimeHours = 24, AcmeServerChallenges = ["http-01", "tls-alpn-01"],
        });
        await c.StartAsync();
        await c.ApplyAsync();
        await ReadyAsync(c, "localhost");
        var directory = await c.HttpsAsync("localhost", "/acme/local/directory"); // (1)
        Assert.Contains("newOrder", directory.Body);
        Assert.Contains("Caddy Local Authority", directory.Issuer);
        Assert.Equal(404, (await c.HttpsAsync("localhost", "/")).Status); // (5)

        // A client manager whose custom CA is this server.
        using var client = new LiveCaddy(s =>
        {
            s.AcmeCa = AcmeCa.Custom;
            s.CustomAcmeDirectory = $"https://localhost:{c.HttpsPort}/acme/local/directory";
            s.CustomAcmeRootPath = Path.Combine(c.S.Paths.CaddyStorageDir, "pki", "authorities", "local", "root.crt");
        });
        client.Add(Reply("app.corp.localhost", TlsMode.Acme));
        client.Add(Reply("app.other.localhost", TlsMode.Acme));
        await client.StartAsync();
        await client.ApplyAsync();
        List<string> Lines(string name) => client.ProcessLog().Split('\n').Where(l => l.Contains(name)).ToList();
        // The test cannot listen on ports 80 and 443, where the CA validates: reaching a challenge proves the order was accepted.
        await Wait.Until(() => Task.FromResult(Lines("app.corp.localhost").Any(l => l.Contains("trying to solve challenge")) && Lines("app.other.localhost").Any(l => l.Contains("rejectedIdentifier"))),
            TimeSpan.FromSeconds(40), client.ProcessLog); // (3)
        Assert.DoesNotContain(Lines("app.other.localhost"), l => l.Contains("trying to solve challenge"));

        c.UpdateSettings(s => s.InternalCa.AcmeServerClients = ["192.0.2.0/24"]);
        await c.ApplyAsync();
        Assert.Equal(403, (await c.HttpsAsync("localhost", "/acme/local/directory")).Status); // (2)

        c.Add(Reply("localhost"));
        var r = await c.ApplyAsync();
        Assert.Contains(r.Warnings, w => w.Contains("ACME server") && w.Contains("localhost")); // (4)
        Assert.Equal("localhost", (await c.HttpsAsync("localhost", "/acme/local/directory")).Body);
    }
}
