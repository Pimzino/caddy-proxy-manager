using CaddyManager.Core;
using CaddyManager.Core.Models;
using Microsoft.Extensions.DependencyInjection;

namespace CaddyManager.Cluster.Tests;

/// <summary>
/// A node whose manager does not know sign-in services or client certificates would ignore them and serve the sites openly.
/// Bundles that contain them therefore carry a version such a node refuses.
/// </summary>
public sealed class ProtectedBundleTests
{
    [Fact]
    public async Task Bundles_with_sign_in_or_client_certificates_are_refused_by_older_nodes()
    {
        Assert.True(DevCaddy.Path is not null, "The development Caddy binary .dev/bin/caddy is required (copy .dev from the main checkout).");
        await using var m = await Manager.CreateAsync("bundle");
        var secrets = m.Services.GetRequiredService<ISecretProtector>();
        int VersionNow() => ClusterBundle.Build(m.Store, secrets).Bundle["v"]!.GetValue<int>();
        Assert.Equal(1, VersionNow());
        var host = new SiteHost { Domains = ["a.test"], Tls = TlsMode.Internal, ClientCertificates = new ClientCertificateOptions { TrustInternalCa = true, Headers = [new() { Name = "X-Subject" }] } };
        m.Store.Col<SiteHost>().Insert(host);
        Assert.Equal(2, VersionNow());
        m.Store.Col<SiteHost>().Delete(host.Id);
        m.Store.Col<AccessList>().Insert(new AccessList { Name = "SSO", SignIn = new SignInService { Host = "auth.test", VerifyUri = "/verify", CopiedHeaders = ["Remote-User"] }, BypassPaths = ["/public/*"] });
        Assert.Equal(2, VersionNow());
        var list = Assert.Single(BundleContent.Parse(ClusterBundle.Build(m.Store, secrets).Bundle).AccessLists);
        Assert.Equal(("auth.test", "/public/*", "Remote-User"), (list.SignIn!.Host, list.BypassPaths.Single(), list.SignIn.CopiedHeaders.Single()));
    }
}
