using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using CaddyManager.Config.Generation;
using CaddyManager.Config.Import;
using CaddyManager.Core;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Tests;

/// <summary>API rules and Caddyfile import of sign-in services and client certificates.</summary>
public sealed class AccessOptionsTests
{
    private static async Task<(HttpStatusCode Status, JsonObject Body)> SendAsync(ApiHost api, HttpMethod method, string url, object body, string role = "admin")
    {
        var req = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body, options: JsonDefaults.Api) };
        req.Headers.Add("X-Test-Role", role);
        var r = await api.Client.SendAsync(req);
        return (r.StatusCode, JsonNode.Parse(await r.Content.ReadAsStringAsync())!.AsObject());
    }

    private static object List(object? signIn = null, object? users = null, string[]? bypass = null, bool any = false, bool cert = false, string? realm = null, string hashing = "bcrypt") =>
        new { name = "SSO", signIn, users, bypassPaths = bypass, satisfyAny = any, allowClientCertificate = cert, realm, hashAlgorithm = hashing };

    private static object Service(string host = "auth.corp.test", int port = 9091, string verifyUri = "/verify", string[]? copied = null, string? signInUrl = null, string? servicePath = null) =>
        new { host, port, verifyUri, copiedHeaders = copied ?? ["Remote-User"], signInUrl, servicePath };

    [Fact]
    public async Task Access_list_rules()
    {
        await using var api = ApiHost.Start();
        var admin = int.Parse(api.Store.GetSettings<CaddySettings>().AdminListen.Split(':')[1]);
        var ui = api.Store.GetSettings<UiSettings>().Port;
        async Task Refused(string field, object body, string role = "admin")
        {
            var (status, answer) = await SendAsync(api, HttpMethod.Post, "/api/access-lists", body, role);
            Assert.True(status == HttpStatusCode.BadRequest && answer["errors"]!.AsObject().Any(e => e.Key.StartsWith(field, StringComparison.Ordinal)), $"{field}: {status} {answer.ToJsonString()}");
        }
        await Refused("signIn.host", List(Service(host: "")));
        await Refused("signIn.host", List(Service("127.0.0.1", admin)));
        await Refused("signIn.host", List(Service("localhost", ui)), role: "operator");
        await Refused("signIn.verifyUri", List(Service(verifyUri: "https://x/verify")));
        await Refused("signIn.verifyUri", List(Service(verifyUri: "/v?u={http.request.uri}")));
        foreach (var bad in new[] { "Host", "X-Forwarded-For", "Bad Header", "*", "A-B-C-D-E-F-G" }) await Refused("signIn.copiedHeaders", List(Service(copied: [bad])));
        await Refused("signIn.copiedHeaders", List(Service(copied: ["Authorization"]), new[] { new { username = "u", password = "p" } }));
        foreach (var bad in new[] { "//evil.test/{url}", "javascript:alert(1)", "/x?{env.SECRET}", "/\\evil.test" }) await Refused("signIn.signInUrl", List(Service(signInUrl: bad)));
        foreach (var bad in new[] { "/", "/x*", "oauth2" }) await Refused("signIn.servicePath", List(Service(servicePath: bad)));
        foreach (var bad in new[] { "/*", "*.png", "/a/../b", "/a%2fb", "/{x}", "/a*b" }) await Refused("bypassPaths[0]", List(Service(), bypass: [bad]));
        await Refused("bypassPaths", List(bypass: ["/public/*"]));
        await Refused("allowClientCertificate", List(Service(), cert: true));
        await Refused("allowClientCertificate", List(any: true, cert: true));
        await Refused("realm", List(Service(), realm: "a\"b"));
        Assert.Empty(api.Store.Col<AccessList>().FindAll());

        var (ok, created) = await SendAsync(api, HttpMethod.Post, "/api/access-lists", List(Service(copied: ["x-user > remote-user"]), new[] { new { username = "u", password = "a long password" } }, ["/public/*"], hashing: "argon2id"), "operator");
        Assert.True(ok == HttpStatusCode.OK, created.ToJsonString());
        Assert.Equal("argon2id", created["item"]!["users"]![0]!["hashing"]!.GetValue<string>());
        Assert.DoesNotContain("$argon2id$", created.ToJsonString());
        var stored = Assert.Single(api.Store.Col<AccessList>().FindAll());
        Assert.StartsWith("$argon2id$v=19$m=47104,t=1,p=1$", stored.Users[0].PasswordHash);
        Assert.Equal([("X-User", "Remote-User")], CaddyConfigGenerator.CopiedHeaders(stored.SignIn!));

        // Changing the kind of hash keeps the passwords that are not set again.
        var (_, updated) = await SendAsync(api, HttpMethod.Put, "/api/access-lists/" + stored.Id, List(Service(), new object[] { new { username = "u" }, new { username = "v", password = "p" } }));
        Assert.Equal(["argon2id", "bcrypt"], updated["item"]!["users"]!.AsArray().Select(u => u!["hashing"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Client_certificate_rules()
    {
        await using var api = ApiHost.Start();
        var (leaf, ca) = TestCerts.Chain("www.example.com");
        var files = Directory.CreateTempSubdirectory();
        foreach (var (name, pem) in new[] { ("server", leaf.ExportCertificatePem() + "\n" + ca.ExportCertificatePem()), ("ca", ca.ExportCertificatePem()) })
        {
            var path = Path.Combine(files.FullName, name + ".pem");
            File.WriteAllText(path, pem);
            api.Store.Col<Certificate>().Insert(new Certificate { Id = name, Name = name, CertPath = path, KeyPath = path });
        }
        async Task<JsonObject> Save(object certificates, string domain = "a.example.com", string tls = "internal") =>
            (await SendAsync(api, HttpMethod.Post, "/api/hosts", new { kind = "proxy", domains = new[] { domain }, tls, upstreams = new[] { new { host = "10.0.0.1", port = 80 } }, clientCertificates = certificates }, "operator")).Body;
        async Task Refused(string field, object certificates, string domain = "a.example.com")
        {
            var r = await Save(certificates, domain);
            Assert.True(r["errors"]?.AsObject().ContainsKey("clientCertificates." + field) == true, field + ": " + r.ToJsonString());
        }
        await Refused("trustedCaPem", new { mode = "required" });
        await Refused("trustedCaPem", new { trustedCaPem = "nonsense" });
        await Refused("pinnedPem", new { pinnedPem = TestCerts.KeyPem(leaf) });
        await Refused("certificateId", new { certificateId = "server" }); // would let in every certificate of that CA
        await Refused("certificateId", new { certificateId = "gone" });
        await Refused("mode", new { trustInternalCa = true }, "10.0.0.7");
        await Refused("headers[0].name", new { trustInternalCa = true, headers = new[] { new { name = "Authorization", field = "subject" } } });

        var saved = (await Save(new { certificateId = "ca" }))["item"]!;
        Assert.Contains("ca", api.Store.Col<SiteHost>().FindById(saved["id"]!.GetValue<string>()).UsedCertificateIds());
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(api, HttpMethod.Delete, "/api/certificates/ca", new { })).Status); // in use
        Assert.Null((await Save(new { trustInternalCa = true }, "b.example.com", "none"))["item"]!["clientCertificates"]);
        files.Delete(recursive: true);
    }

    /// <summary>An imported site must never be more open than its Caddyfile: what is not taken over blocks saving or stays as a route.</summary>
    [CaddyFact]
    public async Task Import_keeps_sites_protected()
    {
        var (_, ca) = TestCerts.Chain("x");
        var der = Convert.ToBase64String(ca.RawData);
        using var s = new ConfigServices(installBinary: true);
        var adapted = (await s.Config.AdaptCaddyfileAsync($$"""
            sso.test {
            	forward_auth authelia:9091 {
            		uri /api/authz/forward-auth
            		copy_headers Remote-User
            	}
            	basic_auth argon2id {
            		bob $argon2id$v=19$m=47104,t=1,p=1$P2nzckEdTZ3bxCiBCkRTyA$xQL3Z32eo5jKl7u5tcIsnEKObYiyNZQQf5/4sAau6Pg
            	}
            	reverse_proxy app:80
            }
            mtls.test {
            	tls internal {
            		client_auth {
            			mode verify_if_given
            			trust_pool inline {
            				trust_der {{der}}
            			}
            		}
            	}
            	reverse_proxy app:80
            }
            file.test {
            	tls internal {
            		client_auth {
            			trust_pool http https://ca.test/roots.pem
            		}
            	}
            	reverse_proxy app:80
            }
            """, CancellationToken.None))!.Value;
        var r = CaddyfileImporter.Import(adapted.Json, []);
        SiteHost Draft(string d) => r.Drafts.Single(x => x.Domains.Contains(d));
        Assert.Contains("handle_response", Draft("sso.test").AdvancedRoutesJson);
        Assert.Contains("argon2id", Draft("sso.test").AdvancedRoutesJson);
        Assert.Equal("app", Draft("sso.test").Upstreams.Single().Host);
        Assert.Contains(r.Warnings, w => w.Contains("forward_auth") && w.Contains("access list"));
        var mtls = Draft("mtls.test").ClientCertificates!;
        Assert.Equal((VisitorCertificateMode.Optional, der), (mtls.Mode, CaddyConfigGenerator.CaCertificates(mtls.TrustedCaPem, out _)!.Single()));
        Assert.Contains(r.Warnings, w => w.Contains("file.test") && w.Contains("trusted certificates"));
        using var store = new ConfigServices(installBinary: false);
        Assert.NotNull(Validation.ModelValidation.Validate(Draft("file.test"), store.Store));
        Assert.Null(Validation.ModelValidation.Validate(Draft("mtls.test"), store.Store));
    }
}
