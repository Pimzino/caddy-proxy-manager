using System.Net;
using System.Net.Sockets;
using CaddyManager.Core.Contracts;
using CaddyManager.Core.Models;
using CaddyManager.Platform.Readiness;

namespace CaddyManager.Platform.Tests;

/// <summary>The readiness check of PHP addresses: answering, stopped, and reachable from the network.</summary>
public class PhpReadinessTests
{
    private static SiteHost Site(string domain, string address, bool enabled = true) => new()
    {
        Kind = HostKind.Static, Domains = [domain], Php = new PhpOptions { Enabled = enabled, Addresses = [address] },
    };

    /// <summary>Answers every connection with an empty FCGI_GET_VALUES_RESULT record.</summary>
    private static TcpListener FastCgi(IPAddress address)
    {
        var l = new TcpListener(address, 0);
        l.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var c = await l.AcceptTcpClientAsync();
                    await c.GetStream().ReadExactlyAsync(new byte[8]);
                    await c.GetStream().WriteAsync(new byte[] { 1, 10, 0, 0, 0, 0, 0, 0 });
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException) { }
        });
        return l;
    }

    [Fact]
    public async Task Reports_each_address_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var local = FastCgi(IPAddress.Loopback);
        var open = FastCgi(IPAddress.Any);
        try
        {
            var good = $"127.0.0.1:{((IPEndPoint)local.LocalEndpoint).Port}";
            var exposed = $"127.0.0.1:{((IPEndPoint)open.LocalEndpoint).Port}";
            var closed = $"127.0.0.1:{DevCaddy.FreeTcpPort()}";
            var checks = await ReadinessService.PhpChecksAsync([Site("a.test", good), Site("b.test", good), Site("c.test", exposed), Site("d.test", closed), Site("off.test", "127.0.0.1:1", enabled: false)], ct);
            Assert.Equal(3, checks.Count);
            var ok = checks.Single(c => c.Id == "php." + good);
            Assert.Equal(CheckStatus.Pass, ok.Status);
            Assert.Contains("a.test, b.test", ok.Details);
            Assert.Equal(CheckStatus.Warn, checks.Single(c => c.Id == "php." + exposed).Status);
            var stopped = checks.Single(c => c.Id == "php." + closed);
            Assert.Equal(CheckStatus.Fail, stopped.Status);
            Assert.Contains("502", stopped.Summary);
            Assert.Contains("php-cgi", stopped.Remediation);
        }
        finally
        {
            local.Stop();
            open.Stop();
        }
        Assert.Empty(await ReadinessService.PhpChecksAsync([new SiteHost { Kind = HostKind.Static }], ct));
    }
}
