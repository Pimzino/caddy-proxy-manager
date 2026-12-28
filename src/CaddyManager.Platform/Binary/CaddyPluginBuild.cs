using System.Text.Json;
using CaddyManager.Core;

namespace CaddyManager.Platform.Binary;

/// <summary>
/// The Caddy build with plugins that is published with each release of the manager: <see cref="CaddyVersion.Tested"/> with
/// the plugins the built-in features need (except <see cref="AwaitingLicense"/>), at the plugin versions locked in caddy-build/go.mod. caddyserver.com's build
/// server always builds the newest Caddy, so it cannot provide the version the manager is tested with.
/// The release workflow compiles the build first and embeds this manifest (with the SHA-512 of each archive) into the
/// manager, so a download is only accepted when it is exactly the file that was built with this version.
/// </summary>
public sealed record CaddyPluginBuild(string CaddyVersion, string Repository, string Tag, Dictionary<string, CaddyPluginBuildAsset> Assets)
{
    private const string ResourceName = "caddy-plugin-build.json";

    /// <summary>Packages in the build. caddy-build/main.go imports exactly these (checked by CaddyPluginBuildTests).</summary>
    public static readonly IReadOnlyList<string> Packages =
    [
        "github.com/caddy-dns/acmedns", "github.com/caddy-dns/alidns", "github.com/caddy-dns/azure", "github.com/caddy-dns/bunny",
        "github.com/caddy-dns/cloudflare", "github.com/caddy-dns/desec",
        "github.com/caddy-dns/dnsimple", "github.com/caddy-dns/gandi", "github.com/caddy-dns/godaddy",
        "github.com/caddy-dns/googleclouddns", "github.com/caddy-dns/ionos", "github.com/caddy-dns/linode",
        "github.com/caddy-dns/netlify", "github.com/caddy-dns/ovh",
        "github.com/caddy-dns/porkbun", "github.com/caddy-dns/powerdns", "github.com/caddy-dns/rfc2136", "github.com/caddy-dns/route53",
        "github.com/caddyserver/ntlm-transport", "github.com/mholt/caddy-l4",
        "github.com/pberkel/caddy-storage-redis",
    ];

    /// <summary>
    /// Built-in DNS providers whose plugin is NOT in the build: their repositories have no license (checked 2026-12-28), and
    /// without one we may not redistribute them. They work with a Caddy the administrator builds and uploads.
    /// TODO: check again with every Caddy or plugin update (command in CLAUDE.md, "Caddy version tracking"). Once a repository
    /// has a license, move its package to <see cref="Packages"/> and add it to caddy-build/main.go, go.mod and go.sum.
    /// </summary>
    public static readonly IReadOnlyList<string> AwaitingLicense =
    [
        "github.com/caddy-dns/digitalocean", "github.com/caddy-dns/duckdns", "github.com/caddy-dns/namecheap",
        "github.com/caddy-dns/namesilo", "github.com/caddy-dns/vultr",
    ];

    private static readonly HashSet<string> PackageSet = new(Packages, StringComparer.OrdinalIgnoreCase);

    /// <summary>The manifest embedded by the release build; null in development builds, which have no published plugin build.</summary>
    public static CaddyPluginBuild? Embedded { get; } = Load();

    /// <summary>The packages of <paramref name="plugins"/> that are not in the build (they need an uploaded Caddy).</summary>
    public static List<string> NotIncluded(IEnumerable<string> plugins) =>
        plugins.Select(CaddyOutputParser.PackageWithoutVersion).Where(p => p.Length > 0 && !PackageSet.Contains(p))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public CaddyPluginBuildAsset? AssetFor(CaddyPlatform platform) => Assets.GetValueOrDefault($"{platform.GoOs}_{platform.GoArch}");

    public string DownloadUrl(CaddyPluginBuildAsset asset) => $"https://github.com/{Repository}/releases/download/{Tag}/{asset.Name}";

    private static CaddyPluginBuild? Load()
    {
        using var stream = typeof(CaddyPluginBuild).Assembly.GetManifestResourceStream(ResourceName);
        return stream is null ? null : JsonSerializer.Deserialize<CaddyPluginBuild>(stream, JsonDefaults.Storage);
    }
}

/// <param name="Name">Release asset, e.g. caddy-with-plugins_2.11.9_windows_amd64.zip.</param>
/// <param name="Sha512">Lower-case hex SHA-512 of the archive.</param>
public sealed record CaddyPluginBuildAsset(string Name, string Sha512);
