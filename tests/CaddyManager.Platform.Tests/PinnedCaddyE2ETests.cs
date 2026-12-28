// The manager installs exactly one Caddy release (CaddyVersion.Tested) and follows it when the manager is updated.
// GitHub is a fake that serves real Caddy binaries from .dev/bin: "caddy" (the pinned release), "caddy-previous" (an older
// release, get-caddy.ps1 -Which previous) and "caddy-plugins" (the pinned release with plugins, get-e2e-tools.ps1).
//
// Ways this can fail, each checked below:
//  1. Another version can be requested, or a newer release on GitHub is picked up.
//  2. After a manager update Caddy stays old, or loses its plugins (official build instead of the one with plugins).
//  3. The update repeats at every start, or undoes a rollback / upload an administrator made afterwards.
//  4. A newer Caddy is downgraded without anybody asking.
//  5. A plugin outside the published build is dropped silently.
//  6. An archive that is not exactly the one the manager was built with is installed.
//  7. A Caddy that does not start is tried again and again, interrupting the sites each time; a failed download is not retried.

using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CaddyManager.Core;
using CaddyManager.Core.Contracts;
using CaddyManager.Core.Models;
using CaddyManager.Platform.Background;
using CaddyManager.Platform.Binary;
using Microsoft.Extensions.DependencyInjection;

namespace CaddyManager.Platform.Tests;

public class CaddyPluginBuildTests
{
    private static string Repo(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CaddyManager.sln"))) dir = dir.Parent;
        Assert.SkipWhen(dir is null, "Repository root not found.");
        return File.ReadAllText(Path.Combine([dir!.FullName, .. parts]));
    }

    [Fact]
    public void MainGoImportsExactlyTheListedPackages()
    {
        var imports = Regex.Matches(Repo("caddy-build", "main.go"), "^\t_ \"([^\"]+)\"", RegexOptions.Multiline).Select(m => m.Groups[1].Value)
            .Where(p => p != CaddyOutputParser.StandardPackage && !p.StartsWith("github.com/caddyserver/caddy/v2/", StringComparison.Ordinal));
        Assert.Equal(CaddyPluginBuild.Packages.Order(StringComparer.Ordinal), imports.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void GoModLocksThePinnedCaddy() =>
        Assert.Contains($"\tgithub.com/caddyserver/caddy/v2 {CaddyVersion.Tested}\n", Repo("caddy-build", "go.mod").ReplaceLineEndings("\n"));

    [Fact]
    public void EveryBuiltInDnsProviderIsInTheBuildOrAwaitsALicense()
    {
        var names = Regex.Matches(Repo("src", "CaddyManager.Config", "DnsProviders", "DnsProviderCatalog.cs"), "^        P\\(\"([a-z0-9]+)\"", RegexOptions.Multiline)
            .Select(m => "github.com/caddy-dns/" + m.Groups[1].Value).ToList();
        Assert.True(names.Count >= 23, $"Only {names.Count} providers found: the pattern no longer matches DnsProviderCatalog.cs.");
        Assert.Equal(CaddyPluginBuild.AwaitingLicense, CaddyPluginBuild.NotIncluded(names).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void NotIncludedIgnoresVersionsAndCase() =>
        Assert.Equal(["github.com/example/other"], CaddyPluginBuild.NotIncluded(["github.com/MHolt/caddy-l4@v0.1.0", "github.com/example/other@v1", " "]));

    [Theory]
    [InlineData("<!-- caddy:v2.11.10 security -->\n\n**Installs", "v2.11.10", true)]
    [InlineData("<!-- caddy:v2.11.9 -->", "v2.11.9", false)]
    [InlineData("## What's changed\n- caddy:v2.11.9 security", null, false)]
    [InlineData(null, null, false)]
    public void ReadsTheCaddyOfAManagerRelease(string? notes, string? version, bool security)
    {
        var caddy = CaddyOutputParser.CaddyOfManagerRelease(notes);
        Assert.Equal(version, caddy?.Version);
        Assert.Equal(security, caddy?.SecurityFixes ?? false);
    }
}

[Trait("Category", "Caddy")]
public class PinnedCaddyE2ETests
{
    private const string PluginAssetUrl = "https://github.com/owner/cpm/releases/download/v9.9.9/caddy-with-plugins.zip";

    /// <summary>github.com with the pinned Caddy release and the plugin build of a manager release.</summary>
    private sealed class FakeReleases : HttpMessageHandler
    {
        public ConcurrentQueue<string> Requests { get; } = new();
        public Dictionary<string, byte[]> Files { get; } = new();
        public volatile bool Offline;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Requests.Enqueue(url);
            if (Offline) throw new HttpRequestException("No route to host");
            return Task.FromResult(Files.TryGetValue(url, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        protected override void Dispose(bool disposing) { }
    }

    private static string DevBinary(string name)
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable("CPM_CADDY_CHANNEL") == "latest", "Tests the pinned release, not the latest.");
        var caddy = DevCaddy.Find();
        Assert.SkipWhen(caddy is null, "Development Caddy binary (.dev/bin/caddy) not found.");
        var path = Path.Combine(Path.GetDirectoryName(caddy)!, name + Path.GetExtension(caddy));
        Assert.SkipUnless(File.Exists(path), $"{path} not found.");
        return path;
    }

    private static byte[] Zip(string binary)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            zip.CreateEntryFromFile(binary, CaddyPlatform.BinaryName, CompressionLevel.NoCompression);
        return ms.ToArray();
    }

    private static string Sha512(byte[] data) => Convert.ToHexStringLower(SHA512.HashData(data));

    private sealed class Fixture : IDisposable
    {
        public TempEnvironment Env { get; } = new();
        public FakeReleases GitHub { get; } = new();
        public PlatformServices Svc { get; }
        public CaddyBinaryManager Bin { get; }
        public ICaddyHost Host { get; }
        public PinnedCaddyUpdater Updater { get; }

        public Fixture(string installed)
        {
            var adminPort = DevCaddy.FreeTcpPort();
            Svc = new PlatformServices(Env, adminPort, DevCaddy.MinimalConfig(adminPort, DevCaddy.FreeTcpPort(), Path.Combine(Env.Root, "caddy-runtime.log")),
                s => s.AddHttpClient("default").ConfigurePrimaryHttpMessageHandler(() => GitHub));
            Bin = Svc.Get<CaddyBinaryManager>();
            Host = Svc.Get<ICaddyHost>();
            Updater = Svc.Get<PinnedCaddyUpdater>();
            Svc.Config.EnsureBootConfig();
            Directory.CreateDirectory(Env.Paths.CaddyBinDir);
            Put(installed);

            var version = CaddyVersion.Parse(CaddyVersion.Tested);
            var asset = CaddyPlatform.Current.ReleaseAssetName(version);
            var official = Zip(DevBinary("caddy"));
            GitHub.Files[CaddyPlatform.ReleaseDownloadUrl(version, asset)] = official;
            GitHub.Files[CaddyPlatform.ReleaseDownloadUrl(version, CaddyPlatform.ChecksumsAssetName(version))] =
                System.Text.Encoding.UTF8.GetBytes($"{Sha512(official)}  {asset}\n");
        }

        public void Put(string binary)
        {
            File.Copy(binary, Env.Paths.CaddyExe, overwrite: true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Env.Paths.CaddyExe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void PublishPluginBuild(byte[] archive, string? sha512 = null)
        {
            GitHub.Files[PluginAssetUrl] = archive;
            Bin.PluginBuild = new CaddyPluginBuild(CaddyVersion.Tested, "owner/cpm", "v9.9.9", new()
            {
                [$"{CaddyPlatform.Current.GoOs}_{CaddyPlatform.Current.GoArch}"] = new("caddy-with-plugins.zip", sha512 ?? Sha512(archive)),
            });
        }

        public void Desire(params string[] plugins)
        {
            var s = Env.Store.GetSettings<BinarySettings>();
            s.Plugins = [.. plugins];
            Env.Store.SaveSettings(s);
        }

        public async Task<InstalledBinary> InstalledAsync() => (await Bin.GetInstalledAsync(TestContext.Current.CancellationToken))!;

        public async Task<JobInfo> WaitAsync(JobInfo job)
        {
            var jobs = Svc.Get<IJobRunner>();
            var deadline = DateTime.UtcNow.AddMinutes(2);
            while (jobs.Get(job.Id)!.State == JobState.Running && DateTime.UtcNow < deadline) await Task.Delay(100, TestContext.Current.CancellationToken);
            return jobs.Get(job.Id)!;
        }

        public void Dispose()
        {
            Svc.Admin.ForceUnreachable = false;
            Host.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            Svc.Dispose();
            Env.Dispose();
        }
    }

    [Fact]
    public async Task ManagerUpdateBringsThePinnedCaddyOnceAndRespectsALaterRollback()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture(DevBinary("caddy-previous"));
        await f.Host.StartAsync(ct);
        var old = (await f.InstalledAsync()).Version;
        Assert.True(CaddyVersion.IsNewer(CaddyVersion.Tested, old), old);
        var overview = await f.Bin.GetOverviewAsync(ct);
        Assert.True(overview is { UpdateAvailable: true, VersionMismatch: true });
        Assert.Equal(CaddyVersion.Tested, overview.Pinned?.Version); // GitHub has no notes here: the version is still known

        Assert.Equal(PinnedCaddyUpdater.Outcome.Settled, await f.Updater.TryOnceAsync(ct)); // (2)
        Assert.Equal(CaddyVersion.Tested, (await f.InstalledAsync()).Version);
        Assert.Equal(CaddyRunState.Running, (await f.Host.GetStatusAsync(ct)).State);
        Assert.Contains(f.Svc.Events.Events, e => e.Message == $"Caddy updated from {old} to {CaddyVersion.Tested}");
        overview = await f.Bin.GetOverviewAsync(ct);
        Assert.True(overview is { UpdateAvailable: false, VersionMismatch: false, PreviousVersion: not null });

        // (3) an administrator goes back: the next start leaves it alone.
        Assert.Equal(JobState.Succeeded, (await f.WaitAsync(f.Bin.StartRollback())).State);
        Assert.Equal(old, (await f.InstalledAsync()).Version);
        Assert.Equal(PinnedCaddyUpdater.Outcome.Settled, await f.Updater.TryOnceAsync(ct));
        Assert.Equal(old, (await f.InstalledAsync()).Version);

        // (1) GitHub's newest release is never looked at.
        Assert.DoesNotContain(f.GitHub.Requests, u => u.Contains("latest") || u.Contains("caddyserver.com"));
    }

    [Fact]
    public async Task ManagerUpdateKeepsThePlugins()
    {
        var ct = TestContext.Current.CancellationToken;
        var plugins = DevBinary("caddy-plugins");
        using var f = new Fixture(DevBinary("caddy-previous"));
        f.PublishPluginBuild(Zip(plugins));
        f.Desire("github.com/caddy-dns/cloudflare", "github.com/mholt/caddy-l4");

        Assert.Equal(PinnedCaddyUpdater.Outcome.Settled, await f.Updater.TryOnceAsync(ct));
        var installed = await f.InstalledAsync();
        Assert.Equal(CaddyVersion.Tested, installed.Version);
        Assert.Contains("github.com/mholt/caddy-l4", installed.Plugins);
        Assert.Contains("github.com/caddyserver/ntlm-transport", installed.Plugins);
        Assert.Equal("plugin-build", f.Bin.ReadMetadata()?.Source);
        Assert.False((await f.Bin.GetOverviewAsync(ct)).PluginsOutOfSync); // the build's other plugins are not "out of sync"

        f.Desire();
        Assert.True((await f.Bin.GetOverviewAsync(ct)).PluginsOutOfSync);
    }

    [Fact]
    public async Task APluginOutsideThePublishedBuildKeepsCaddyAndAsksForAnUpload()
    {
        var ct = TestContext.Current.CancellationToken;
        var previous = DevBinary("caddy-previous");
        using var f = new Fixture(previous);
        f.PublishPluginBuild(Zip(DevBinary("caddy")));
        f.Desire("github.com/mholt/caddy-l4", "github.com/example/other");

        Assert.Equal(PinnedCaddyUpdater.Outcome.NotPossible, await f.Updater.TryOnceAsync(ct)); // (5)
        var e = Assert.Single(f.Svc.Events.Events, e => e.Key == PinnedCaddyUpdater.UploadNeededKey);
        Assert.Contains("github.com/example/other", e.Details);
        Assert.DoesNotContain("caddy-l4", e.Details);
        Assert.Equal(["github.com/example/other"], (await f.Bin.GetOverviewAsync(ct)).PluginsNeedingUpload);
        Assert.NotEqual(CaddyVersion.Tested, (await f.InstalledAsync()).Version);
        Assert.False(f.Bin.PinSettled); // a manager release that has the plugin, or an upload, still completes it
        Assert.Throws<InvalidOperationException>(() => f.Bin.StartInstallOrUpdate());
    }

    [Fact]
    public async Task ADifferentArchiveIsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture(DevBinary("caddy-previous"));
        f.PublishPluginBuild(Zip(DevBinary("caddy-plugins")), sha512: new string('0', 128));
        f.Desire("github.com/mholt/caddy-l4");

        var job = await f.WaitAsync(f.Bin.StartInstallOrUpdate()); // (6)
        Assert.Equal(JobState.Failed, job.State);
        Assert.Contains("checksum mismatch", job.Error);
        Assert.NotEqual(CaddyVersion.Tested, (await f.InstalledAsync()).Version);
        Assert.False(f.Bin.PinSettled);
        Assert.Equal(PinnedCaddyUpdater.Outcome.Retry, await f.Updater.TryOnceAsync(ct));
    }

    [Fact]
    public async Task AFailedDownloadIsRetriedButACaddyThatDoesNotStartIsNot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture(DevBinary("caddy-previous"));
        await f.Host.StartAsync(ct);
        var old = (await f.InstalledAsync()).Version;
        f.GitHub.Offline = true;
        Assert.Equal(PinnedCaddyUpdater.Outcome.Retry, await f.Updater.TryOnceAsync(ct));
        Assert.False(f.Bin.PinSettled);

        f.GitHub.Offline = false;
        f.Svc.Admin.ForceUnreachable = true; // the new Caddy never answers; the restored one does
        var update = f.Updater.TryOnceAsync(ct);
        while (!update.IsCompleted && !f.Svc.Get<IJobRunner>().Recent().Any(j => j.Log.Any(l => l.Contains("Rolling back")))) await Task.Delay(50, ct);
        f.Svc.Admin.ForceUnreachable = false;
        Assert.Equal(PinnedCaddyUpdater.Outcome.Settled, await update); // (7)
        Assert.Equal(old, (await f.InstalledAsync()).Version);
        Assert.Equal(CaddyRunState.Running, (await f.Host.GetStatusAsync(ct)).State);
        Assert.True(f.Bin.PinSettled);
        Assert.Contains(f.Svc.Events.Events, e => e.Key == "caddy-update-failed" && e.Message.Contains("rolled back"));
    }

    [Fact]
    public async Task OnlyThePinnedVersionCanBeRequested()
    {
        using var f = new Fixture(DevBinary("caddy"));
        foreach (var other in new[] { "v2.11.4", "v99.0.0", "latest" }) // (1)
            Assert.Contains(CaddyVersion.Tested, Assert.Throws<ArgumentException>(() => f.Bin.StartInstallOrUpdate(other)).Message);
        Assert.Empty(f.GitHub.Requests);
        Assert.Equal(JobState.Succeeded, (await f.WaitAsync(f.Bin.StartInstallOrUpdate(CaddyVersion.Tested))).State);
    }
}
