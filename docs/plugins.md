# Plugins

Plugins add modules to Caddy that the standard build does not contain, for example TCP/UDP streams (`github.com/mholt/caddy-l4`), DNS providers for the DNS challenge, or NTLM for Windows-authenticated backends. The **Caddy › Plugins** page manages which plugins your Caddy has. Every role can view it; changing the plugin list and installing Caddy needs the **Admin** role.

## How plugins work

Caddy is a single program, so a plugin cannot be added to a running Caddy. Instead, the manager keeps a list of *desired plugins* and installs a Caddy program that contains them:

- Without plugins, the manager installs the official Caddy release from GitHub.
- With plugins, the manager installs one tested build of Caddy that contains the plugins the console's features need, except [five DNS providers](#dns-providers-that-are-not-in-the-tested-build). It is published with each version of Caddy Proxy Manager. The build always contains all of these plugins; those you do not use stay inactive.
- With any other plugin, you build Caddy yourself and upload it. See [Build Caddy with other plugins](#build-caddy-with-other-plugins).

All of them use the Caddy version this manager supports. See [Why the Caddy version is fixed](caddy-service.md#why-the-caddy-version-is-fixed).

The new program replaces `caddy.exe` through the same checked steps as any install: its checksum is verified, it validates your current configuration, and the previous program is restored automatically if Caddy does not start. See [What happens during an install or update](caddy-service.md#what-happens-during-an-install-or-update).

### Plugins in the tested build

| Plugins | Used for |
|---|---|
| `github.com/caddy-dns/…` for `acmedns`, `alidns`, `azure`, `bunny`, `cloudflare`, `desec`, `dnsimple`, `gandi`, `godaddy`, `googleclouddns`, `ionos`, `linode`, `netlify`, `ovh`, `porkbun`, `powerdns`, `rfc2136` and `route53` | The [DNS challenge](acme.md#dns-01) |
| `github.com/mholt/caddy-l4` | [Streams](streams.md) |
| `github.com/caddyserver/ntlm-transport` | [Windows-authenticated backends](proxy-hosts.md) |
| `github.com/pberkel/caddy-storage-redis` | [Shared storage on Redis](cluster.md#shared-caddy-storage) |

### DNS providers that are not in the tested build

The plugins for DigitalOcean, DuckDNS, Namecheap, NameSilo and Vultr have no license, so they cannot be published with Caddy Proxy Manager. You can still use these providers in the console: [build Caddy yourself](#build-caddy-with-other-plugins) with the plugin (`github.com/caddy-dns/digitalocean`, `duckdns`, `namecheap`, `namesilo` or `vultr`) and upload it.

If you already use one of them, upgrading Caddy Proxy Manager leaves your Caddy as it is. When the new version supports a newer Caddy, upload a new build.

## Add plugins

You need the **Admin** role.

1. Open **Caddy › Plugins**.
2. Find the package in the **Package catalog** and select **Add**, or type its Go package path in the field under **Desired plugins** and select **Add**.
3. Select **Save & install**.
4. Confirm with **Install**.
5. Follow the progress in the job window.

Caddy restarts briefly during the swap. **Save & install** is unavailable while a plugin on the list is not in the tested build.

To change the list without installing yet, select **Save list**. **Revert** discards unsaved changes to the list.

## Build Caddy with other plugins

When you need a plugin that is not in the tested build, the page shows **These plugins need a Caddy you build yourself**. Build Caddy at the supported version with every plugin on your list, and upload it.

1. Add the plugins on this page and select **Save list**.
2. On any Windows computer, install Go (https://go.dev/dl/, version 1.26 or later) and xcaddy (https://github.com/caddyserver/xcaddy), Caddy's own build tool.
3. Build Caddy with one `--with` for each plugin, including those that the tested build contains:

   ```powershell
   go install github.com/caddyserver/xcaddy/cmd/xcaddy@latest
   $env:GOOS = 'windows'; $env:GOARCH = 'amd64'
   & "$(go env GOPATH)\bin\xcaddy.exe" build v2.11.9 --output caddy.exe `
       --with github.com/caddy-dns/cloudflare `
       --with github.com/owner/caddy-module
   ```

4. Check the result: `.\caddy.exe version` must report `v2.11.9`.
5. Install it with **Upload binary (offline)…**. See [Upload a Caddy binary](caddy-service.md#upload-a-caddy-binary-offline).

Always give the version to `xcaddy build`. Without it, xcaddy builds the newest Caddy, which this manager is not tested with. The same applies to the download page of caddyserver.com: it always builds the newest Caddy.

> [!IMPORTANT]
> The manager cannot update a Caddy that you built. When a new version of Caddy Proxy Manager supports a newer Caddy, it leaves yours in place, raises the event **Caddy was not updated from … to …** and waits for you to upload a new build.

## Remove a plugin

1. Select the delete button next to the plugin under **Desired plugins**, or **Added** next to it in the catalog.
2. Select **Save & install** and confirm.

Remove a plugin only when no host, stream or setting uses it. When the list is empty, the manager installs the official Caddy without plugins. As long as one plugin is on the list, it installs the tested build with all of its plugins. The card lists what the installed Caddy loses under **Will be removed on the next install**. The new program validates your current configuration before it is swapped in; if it rejects the configuration, the install stops and nothing is changed.

## Desired plugins

The **Desired plugins** card shows how many plugins are selected and the installed Caddy version. Each plugin shows:

![The Plugins page with the desired plugins and the package catalog](images/plugins.webp)

- **Installed**: the installed Caddy contains it.
- **Not installed yet**: it is in the tested build, but not in the installed Caddy. Select **Save & install**.
- **Needs your own build**: it is not in the tested build and not in the installed Caddy.

With no plugins selected, the card shows **Standard Caddy build**.

When the installed program lacks a desired plugin, or contains one that is neither on the list nor in the tested build, the page shows **The installed Caddy does not match the desired plugins**. Select **Save & install** to fix it. This happens, for example, after you upload a binary with other plugins or roll back.

A package path you type must look like `github.com/owner/caddy-module`. A leading `http://` or `https://` is removed.

## Package catalog

The **Package catalog** lists the packages of the official Caddy package registry at caddyserver.com, sorted by downloads. Each entry shows the package path, its download count, a **Repository** link and the first module names it provides. A label says whether the plugin is **In the tested build** or **Needs your own build**.

- Type in the search box to filter, for example `dns`, `l4` or `ratelimit`. Every word must appear in the package path, the repository or a module name.
- At most 200 results are shown.
- The manager caches the catalog for 6 hours.

If the server has no Internet access, the catalog shows **Catalog unavailable**. You can still add a package path by hand.

## Rules for the plugin list

When you save, the manager checks the list:

- At most 50 plugins.
- Each entry must be a Go package path, for example `github.com/mholt/caddy-l4`.
- Caddy itself (`github.com/caddyserver/caddy/v2`) is not a plugin.
- When caddyserver.com is reachable, each package must be in its registry, which catches typing mistakes. When it is not reachable, any well-formed path is accepted.

## Plugins required by other pages

Some features need a plugin: streams, DNS providers for the DNS challenge, Redis or custom shared storage, and NTLM for proxy hosts. When the installed Caddy lacks the plugin, those pages show a warning.

For DNS providers and shared storage, the warning has **Add plugin and install** (or **Install Caddy with this plugin** when the plugin is already on the list). This adds the plugin to the list and starts the install without leaving the page. Unsaved changes on that page are kept; save them after the install. When a plugin on the list is not in the tested build, the warning says so and links to the upload. Operators and viewers see that an administrator must do this.

For streams and NTLM, the warning links to this page: add the plugin here and select **Save & install**.

## Plugins on a cluster node

On a server that is managed by a cluster primary, the plugin list comes from the primary and cannot be changed here. The node installs the primary's plugin list automatically after a sync. Admins can still select **Install now** to do it immediately. Plugins that are not in the tested build must be uploaded on each server. See [Cluster](cluster.md).

## Offline servers

Without Internet access, download `caddy-with-plugins_2.11.9_windows_amd64.zip` from the GitHub release of your Caddy Proxy Manager version on another computer and install it with **Upload binary (offline)…**. See [Upload a Caddy binary](caddy-service.md#upload-a-caddy-binary-offline). Add the plugins you use to the list so that the page does not report them as out of sync.

## Related

- [Caddy service and updates](caddy-service.md)
- [Streams](streams.md)
- [ACME and the DNS challenge](acme.md)
- [Caddy settings: Plugins & advanced](caddy-settings.md#plugins--advanced)
- [Cluster](cluster.md)
