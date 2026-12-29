using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using CaddyManager.Config.Generation;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Tests;

/// <summary>Client certificates of visitors (SiteHost.ClientCertificates) against the real Caddy, with attempts to get around them.</summary>
public sealed class ClientCertificateE2ETests
{
    private sealed record Ca(X509Certificate2 Certificate)
    {
        public string Pem => Certificate.ExportCertificatePem();

        public static Ca Create(string name)
        {
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            return new Ca(req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30)));
        }

        public X509Certificate2 Issue(string name, string? email = null)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(name + ".device");
            if (email is not null) san.AddEmailAddress(email);
            req.CertificateExtensions.Add(san.Build());
            using var signed = req.Create(Certificate, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), RandomNumberGenerator.GetBytes(8));
            // Through PFX: SChannel cannot use an ephemeral key.
            using var withKey = signed.CopyWithPrivateKey(key);
            return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null);
        }
    }

    /// <summary>One request; <paramref name="sni"/> and <paramref name="host"/> may differ. Status 0 = the connection was refused.</summary>
    private static async Task<(int Status, string Body)> GetAsync(LiveCaddy c, string sni, X509Certificate2? certificate, string? host = null, Version? version = null, string path = "/", params (string Name, string Value)[] headers)
    {
        using var client = Client(c, sni, certificate);
        return await SendAsync(client, c, host ?? sni, version, path, headers);
    }

    /// <summary>TLS is done here and the requests are plain "http://", because HttpClient would send the Host header's name as SNI.</summary>
    private static HttpClient Client(LiveCaddy c, string sni, X509Certificate2? certificate) => new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false,
        ConnectCallback = async (context, ct) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(IPAddress.Loopback, c.HttpsPort, ct);
            var ssl = new SslStream(new NetworkStream(socket, ownsSocket: true));
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = sni, AllowTlsResume = false, RemoteCertificateValidationCallback = (_, _, _, _) => true,
                ApplicationProtocols = [context.InitialRequestMessage.Version == HttpVersion.Version20 ? SslApplicationProtocol.Http2 : SslApplicationProtocol.Http11],
                ClientCertificates = certificate is null ? null : [certificate], LocalCertificateSelectionCallback = (_, _, _, _, _) => certificate!,
            }, ct);
            return ssl;
        },
    }) { Timeout = TimeSpan.FromSeconds(15) };

    private static async Task<(int, string)> SendAsync(HttpClient client, LiveCaddy c, string host, Version? version = null, string path = "/", params (string Name, string Value)[] headers)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://origin.test:{c.HttpsPort}{path}") { Version = version ?? HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        req.Headers.Host = host;
        foreach (var (n, v) in headers) req.Headers.TryAddWithoutValidation(n, v);
        try
        {
            using var res = await client.SendAsync(req);
            return ((int)res.StatusCode, await res.Content.ReadAsStringAsync());
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Security.Authentication.AuthenticationException)
        {
            return (0, ex.ToString());
        }
    }

    private static SiteHost Site(string domain, int port, ClientCertificateOptions? o = null)
    {
        var h = Build.Proxy(domain, port, TlsMode.Internal);
        h.ClientCertificates = o;
        return h;
    }

    private static async Task<LiveCaddy> RunAsync(IEnumerable<SiteHost> hosts, Action<CaddySettings>? settings = null, AccessList? list = null)
    {
        var c = new LiveCaddy(settings);
        if (list is not null) c.S.Store.Col<AccessList>().Insert(list);
        var names = new List<string>();
        foreach (var h in hosts) { c.Add(h); names.AddRange(h.Domains.Select(d => d.Replace("*", "any"))); }
        await c.StartAsync();
        await c.ApplyAsync();
        foreach (var n in names) // the internal certificates are issued in the background
            Assert.True((await c.HttpsUntilAsync(n, r => r.DnsNames.Count > 0, TimeSpan.FromSeconds(30))).DnsNames.Count > 0, n + "\n" + c.ProcessLog());
        return c;
    }

    private static readonly List<ClientCertificateHeader> Identity =
    [
        new() { Name = "X-Client-Subject", Field = ClientCertificateField.Subject }, new() { Name = "X-Client-Mail", Field = ClientCertificateField.Email },
        new() { Name = "X-Client-Print", Field = ClientCertificateField.Fingerprint },
    ];

    /// <summary>
    /// (1) no certificate, one of another CA or a self-signed one gets in; (2) the right one does not; (3) the site does not
    /// learn who it is, or believes a header the visitor sent; (4) the site is reached through a connection to an open host
    /// (Host header, HTTP/2 connection reuse), without a name, or over plain HTTP; (5) other hosts ask for certificates too.
    /// </summary>
    [CaddyFact]
    public async Task Required_certificate_cannot_be_avoided()
    {
        await using var site = await RecordingBackend.StartAsync(false);
        Ca ca = Ca.Create("Staff CA"), other = Ca.Create("Staff CA");
        using var good = ca.Issue("alice", "alice@corp.test");
        using var wrong = other.Issue("alice", "alice@corp.test");
        using var self = X509CertificateLoader.LoadPkcs12(Ca.Create("alice").Certificate.Export(X509ContentType.Pfx), null);
        var secret = Site("secret.test", site.Port, new() { TrustedCaPem = ca.Pem, Headers = Identity });
        secret.ForceHttps = false;
        // Both raw fields try to loosen it.
        using var c = await RunAsync([secret, Site("open.test", site.Port)], s =>
            (s.ServerOptionsJson, s.TlsConnectionPolicyJson) = ("""{"strict_sni_host":false,"tls_connection_policies":[{}]}""", """{"client_authentication":{"mode":"request"}}"""));

        foreach (var v in new[] { HttpVersion.Version11, HttpVersion.Version20 })
        {
            foreach (var cert in new[] { null, wrong, self })
                Assert.Equal(0, (await GetAsync(c, "secret.test", cert, version: v)).Status); // (1)
                Assert.Equal(421, (await GetAsync(c, "open.test", null, host: "secret.test", version: v)).Status); // (4)
            Assert.Equal(421, (await GetAsync(c, "open.test", good, host: "secret.test", version: v)).Status);
        }
        using (var shared = Client(c, "open.test", null))
        {
            Assert.Equal(200, (await SendAsync(shared, c, "open.test", HttpVersion.Version20)).Item1); // (5)
            Assert.Equal(421, (await SendAsync(shared, c, "secret.test", HttpVersion.Version20)).Item1);
        }
        Assert.Equal(403, (await c.HttpAsync("secret.test", "/", ("X-Client-Subject", "CN=root"))).Status);
        Assert.DoesNotContain(site.Requests, r => r.Host == "secret.test");

        Assert.Equal(200, (await GetAsync(c, "secret.test", good, version: HttpVersion.Version20, headers: [("X-Client-Subject", "CN=root"), ("X-Client-Mail", "root@corp.test")])).Status); // (2)
        var seen = site.Requests[^1].Headers;
        Assert.Equal(("CN=alice", "alice@corp.test"), (seen["X-Client-Subject"], seen["X-Client-Mail"])); // (3)
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(good.RawData)), seen["X-Client-Print"]);
    }

    /// <summary>
    /// (1) optional: visitors without a certificate are refused, or one of another CA is accepted or reported; (2) pinned
    /// certificates: another certificate of the same CA gets in, or the pinned self-signed one does not; (3) unchecked modes
    /// refuse, or pass on what the certificate claims; (4) the internal CA or an uploaded CA is not trusted; (5) several CAs
    /// are not trusted together; (6) a wildcard's demand reaches a host with its own entry, or the other way round.
    /// </summary>
    [CaddyFact]
    public async Task Modes_pins_and_sources()
    {
        await using var site = await RecordingBackend.StartAsync(false);
        Ca ca = Ca.Create("One"), second = Ca.Create("Two"), stranger = Ca.Create("Stranger");
        using var alice = ca.Issue("alice");
        using var bob = ca.Issue("bob");
        using var carol = second.Issue("carol");
        using var mallory = stranger.Issue("mallory");
        using var self = X509CertificateLoader.LoadPkcs12(Ca.Create("device").Certificate.Export(X509ContentType.Pfx), null);
        using var c = await RunAsync([
            Site("optional.test", site.Port, new() { Mode = VisitorCertificateMode.Optional, TrustedCaPem = ca.Pem, Headers = Identity }),
            Site("pinned.test", site.Port, new() { TrustedCaPem = ca.Pem, PinnedPem = alice.ExportCertificatePem() }),
            Site("device.test", site.Port, new() { PinnedPem = self.ExportCertificatePem() + "\n" + bob.ExportCertificatePem(), Headers = Identity }),
            Site("any.test", site.Port, new() { Mode = VisitorCertificateMode.RequiredUnchecked, Headers = Identity }),
            Site("ask.test", site.Port, new() { Mode = VisitorCertificateMode.OptionalUnchecked }),
            Site("two.test", site.Port, new() { TrustedCaPem = ca.Pem, CertificateId = "second", TrustInternalCa = true }),
            Site("*.zone.test", site.Port, new() { TrustedCaPem = ca.Pem }), Site("www.zone.test", site.Port),
        ], s => s.DefaultSite = DefaultSiteBehavior.NotFound);
        var refused = await GetAsync(c, "two.test", alice);
        Assert.Equal(403, refused.Status); // the uploaded CA does not exist yet: closed for everybody

        c.AddUploadedCertificate("second", second.Certificate);
        await c.ApplyAsync();
        async Task Check(string host, params (X509Certificate2? Certificate, int Status)[] expected)
        {
            foreach (var (cert, status) in expected) Assert.Equal((host, cert?.Subject, status), (host, cert?.Subject, (await GetAsync(c, host, cert)).Status));
        }
        await Check("optional.test", (null, 200), (alice, 200), (mallory, 0)); // (1)
        Assert.Equal("CN=alice", site.Requests[^1].Headers["X-Client-Subject"]);
        await GetAsync(c, "optional.test", null, headers: [("X-Client-Subject", "CN=root")]);
        Assert.DoesNotContain("X-Client-Subject", site.Requests[^1].Headers.Keys);
        await Check("pinned.test", (alice, 200), (bob, 0), (null, 0)); // (2)
        await Check("device.test", (self, 200), (bob, 200), (alice, 0), (null, 0));
        await Check("any.test", (mallory, 200), (null, 0)); // (3)
        await GetAsync(c, "any.test", mallory, headers: [("X-Client-Subject", "CN=root")]);
        Assert.DoesNotContain("X-Client-Subject", site.Requests[^1].Headers.Keys);
        await Check("ask.test", (null, 200), (mallory, 200));
        var folder = Path.Combine(c.S.Paths.CaddyStorageDir, "certificates", "local", "optional.test");
        using var issued = X509Certificate2.CreateFromPemFile(Path.Combine(folder, "optional.test.crt"), Path.Combine(folder, "optional.test.key"));
        using var chain = X509Certificate2.CreateFromPem(File.ReadAllText(Path.Combine(c.S.Paths.CaddyStorageDir, "pki", "authorities", "local", "intermediate.crt")));
        await Check("two.test", (alice, 200), (carol, 200), (mallory, 0), (null, 0)); // (4)(5)
        Assert.Equal(200, await StatusWithChainAsync(c, "two.test", issued, chain));
        await Check("any.zone.test", (null, 0), (alice, 200)); // (6)
        await Check("www.zone.test", (null, 200));
    }

    /// <summary>A certificate of the internal CA is only accepted together with its intermediate, which HttpClient does not send.</summary>
    private static async Task<int> StatusWithChainAsync(LiveCaddy c, string sni, X509Certificate2 leaf, X509Certificate2 intermediate)
    {
        using var usable = X509CertificateLoader.LoadPkcs12(leaf.Export(X509ContentType.Pfx), null);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, c.HttpsPort);
        await using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = sni, ClientCertificateContext = SslStreamCertificateContext.Create(usable, [intermediate], offline: true) });
        await ssl.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: {sni}\r\nConnection: close\r\n\r\n"));
        try
        {
            return int.Parse((await new StreamReader(ssl).ReadLineAsync())!.Split(' ')[1]);
        }
        catch (IOException)
        {
            return 0;
        }
    }

    /// <summary>
    /// An access list with "any": (1) a checked certificate is enough; (2) without one the login is asked for; (3) it also
    /// counts on a host that does not check certificates, or over plain HTTP.
    /// </summary>
    [CaddyFact]
    public async Task Certificate_instead_of_a_login()
    {
        await using var site = await RecordingBackend.StartAsync(false);
        var ca = Ca.Create("Staff");
        using var alice = ca.Issue("alice");
        var list = new AccessList { Id = "l", Name = "L", SatisfyAny = true, AllowClientCertificate = true, Users = [new AccessUser { Username = "u", PasswordHash = BCrypt.Net.BCrypt.HashPassword("p", 4) }] };
        SiteHost With(SiteHost h) { h.AccessListId = "l"; h.ForceHttps = false; return h; }
        using var c = await RunAsync([With(Site("checked.test", site.Port, new() { Mode = VisitorCertificateMode.Optional, TrustedCaPem = ca.Pem })),
            With(Site("unchecked.test", site.Port, new() { Mode = VisitorCertificateMode.OptionalUnchecked }))], list: list);
        Assert.Equal(200, (await GetAsync(c, "checked.test", alice)).Status); // (1)
        Assert.Equal(401, (await GetAsync(c, "checked.test", null)).Status); // (2)
        Assert.Equal(200, (await GetAsync(c, "checked.test", null, headers: [("Authorization", "Basic dTpw")])).Status);
        Assert.Equal(401, (await GetAsync(c, "unchecked.test", alice)).Status); // (3)
        Assert.Equal(401, (await c.HttpAsync("checked.test", "/")).Status);
    }
}
