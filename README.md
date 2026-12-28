<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/brand/logo-dark.png">
    <img src="docs/brand/logo-light.png" alt="Caddy Proxy Manager" width="360">
  </picture>
</p>

<div align="center">

[![Build & tests](https://github.com/Pimzino/caddy-proxy-manager/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/Pimzino/caddy-proxy-manager/actions/workflows/build.yml)
[![Latest release](https://img.shields.io/github/v/release/Pimzino/caddy-proxy-manager?sort=semver&display_name=tag&label=release)](https://github.com/Pimzino/caddy-proxy-manager/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/Pimzino/caddy-proxy-manager/total?label=downloads)](https://github.com/Pimzino/caddy-proxy-manager/releases)
[![Caddy](https://img.shields.io/github/v/release/caddyserver/caddy?label=caddy%20(latest)&color=1F88C0)](https://github.com/caddyserver/caddy/releases/latest)
[![Windows](https://img.shields.io/badge/Windows-Server%202019%2B%20%7C%2010%20%7C%2011-0078D4?logo=windows&logoColor=white)](docs/installation.md#requirements)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Last commit](https://img.shields.io/github/last-commit/Pimzino/caddy-proxy-manager)](https://github.com/Pimzino/caddy-proxy-manager/commits/main)
[![License: MIT](https://img.shields.io/github/license/Pimzino/caddy-proxy-manager)](LICENSE)
[![Open issues](https://img.shields.io/github/issues/Pimzino/caddy-proxy-manager)](https://github.com/Pimzino/caddy-proxy-manager/issues)

</div>

A web-based reverse proxy manager for **[Caddy](https://caddyserver.com)**, built to run natively on **Windows** as a
proper Windows service — Windows Server 2019, 2022 and 2025 (Desktop Experience or Server Core) and Windows 10/11,
64-bit.

One self-contained executable installs, updates and supervises Caddy, generates Caddy's configuration from a
clean admin console, manages certificates (automatic ACME, Caddy's internal CA, or your own), checks that the
server is actually ready to serve traffic, and e-mails you when something goes wrong.

- **No service account, no logged-on user.** Both the manager and Caddy run as Windows services under LocalSystem.
- **Caddy lifecycle.** Each release installs the one Caddy version it was tested with (SHA-512 verified) and moves Caddy
  to it with validation and automatic rollback, with or without plugins; supports offline (air-gapped) installs
  and manual rollback.
- **Sites.** Proxy hosts (load balancing, health checks, custom locations, header rules, WebSockets, NTLM upstreams),
  redirects, static sites, custom responses, and TCP/UDP streams (with the `caddy-l4` plugin).
- **Certificates.** Automatic Let's Encrypt / ZeroSSL / private ACME CA (incl. EAB), with the HTTP challenge or the
  **DNS-01 challenge** through 23 built-in DNS provider integrations (Cloudflare, Route 53, Azure DNS, RFC 2136 …;
  no inbound ports needed, wildcards supported, the provider plugin is added to Caddy for you, except for five providers that need your own Caddy build),
  Caddy's internal CA (root exportable for GPO), and your own certificates — uploaded PEM/PFX, referenced PEM or PFX
  files on disk or a share (renewals picked up automatically), or the Windows certificate store (follows AD CS
  auto-enrolment renewals). Point any domain at any certificate.
- **Access lists.** IP allow/deny rules and basic auth, per host.
- **Multiple servers.** Join other Caddy Proxy Manager servers to a cluster: the primary replicates sites,
  certificates, access lists and Caddy settings to every node over an encrypted channel, and shared Caddy storage
  (a file share or Redis) lets all servers share certificates and answer ACME challenges behind a load balancer.
- **Server details and traffic.** Per-server pages with live CPU, memory, disk, network, Caddy process and connection
  charts, versions and sync state, plus traffic statistics per server and per site: requests, unique clients, data
  in/out, status codes, busiest hosts and clients over the last hour, day, week or month.
- **Server readiness.** Windows Firewall rules (evaluated against the effective policy incl. GPO), network
  connection profile, domain membership with a ready-to-run **GPO firewall script**, port conflicts (IIS/http.sys),
  outbound ACME connectivity, DNS, clock, disk — with one-click fixes.
- **Alerts.** SMTP (incl. Microsoft 365 OAuth2), Slack/Teams/generic webhooks and the Windows Event Log: Caddy down
  (with auto-restart), rejected configuration, unhealthy upstreams, certificates expiring or failing to issue,
  updates available, readiness regressions.
- **Operations.** Users with roles (viewer / operator / admin) and optional Active Directory (LDAP) sign-in, audit
  log, event history, log viewer (Caddy, per-host access logs, manager), configuration revisions, Caddyfile mode and
  Caddyfile import, scheduled and on-demand backups.

## Quick start

1. Download `CaddyProxyManager-<version>-x64.msi` (or the zip) from the build artifacts / releases.
2. On the server, run the MSI (or, from the extracted zip in an elevated PowerShell: `.\install.ps1`).
   Silent: `msiexec /i CaddyProxyManager-1.0.0-x64.msi /qn` — optional `UI_PORT=8081`.
3. Read the one-time setup token (elevated PowerShell):
   ```powershell
   Get-Content C:\ProgramData\CaddyProxyManager\setup-token.txt
   ```
4. Browse to `http://<server>:81/`, paste the token and create the first administrator.
5. Open **Server › Readiness**, run the checks and apply the suggested fixes (or deploy the GPO script).
6. Add your first proxy host.

The manager downloads the Caddy version it was tested with on first start. On servers without Internet access use
**Caddy › Service & Updates**, the **…** menu of the Caddy binary card, **Upload binary (offline)…**.

## Documentation

The full product documentation is built into the console: open `http://<server>:81/docs` (no sign-in needed), or
use the **Help** button in the console's top bar to open the page for the screen you are on. The same pages are the
Markdown files in [docs/](docs/README.md):

| Topic | |
|---|---|
| [Installation, upgrade and removal](docs/installation.md) | Requirements, MSI and zip installs, silent parameters, ports, first start |
| [Getting started](docs/getting-started.md) | Setup token, first administrator, sign-in, a tour of the console |
| [Proxy hosts](docs/proxy-hosts.md) and [host options](docs/host-options.md) | Upstreams, load balancing, health checks, TLS, access, headers, locations |
| [Certificates](docs/certificates.md) and [ACME & DNS challenge](docs/acme.md) | ACME, DNS-01 providers, internal CA, own certificates, shares, Windows store |
| [Clustering](docs/cluster.md) | Adding servers, replication, shared storage, security model |
| [Readiness checks](docs/readiness.md) and [Group Policy](docs/group-policy.md) | Firewall, ports, DNS, GPO firewall rules, distributing the internal root CA |
| [Notifications](docs/notifications.md) and [events](docs/events.md) | SMTP, Microsoft 365, webhooks, Event Log, alert rules |
| [Users & roles](docs/users.md) and [Active Directory sign-in](docs/directory-sign-in.md) | Roles, LDAP, password reset |
| [Backup and restore](docs/backup-restore.md) | Scheduled backups, restore, moving to another server |
| [Command line & tray icon](docs/cli.md) | `CaddyManager.exe` commands |
| [Troubleshooting](docs/troubleshooting.md) | Logs, common failures and fixes, [forgotten admin password](docs/troubleshooting.md#forgot-the-admin-password) |
| [Security & hardening](docs/security.md) | Security model, hardening checklist |
| [Development](docs/development.md) | Building, testing, architecture (not part of the in-app docs) |

## Layout on the server

| What | Where |
|---|---|
| Manager | `C:\Program Files\Caddy Proxy Manager\CaddyManager.exe` — service `CaddyProxyManager` |
| Caddy | `C:\ProgramData\CaddyProxyManager\caddy\bin\caddy.exe` — service `Caddy` |
| Data (DB, certificates, Caddy storage, logs, backups) | `C:\ProgramData\CaddyProxyManager` (SYSTEM + Administrators only) |
| Web UI | `http://<server>:81/` (configurable; optional HTTPS) |

## Building

See [docs/development.md](docs/development.md). In short, on Windows: `.\build.ps1` produces
`artifacts\CaddyProxyManager-<ver>-x64.msi` and a zip; CI (`.github/workflows/build.yml`) does the same on
`windows-latest`.

## License

Caddy Proxy Manager is released under the [MIT License](LICENSE). Bundled third-party components and their
licenses are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

[Caddy](https://caddyserver.com) itself is **not** part of the installer: the manager downloads the official Caddy binary
(Apache License 2.0) from Caddy's GitHub releases, or the Caddy build with plugins from this project's releases when you
use plugins. The plugins are licensed by their respective authors; the archive contains the licences.

This is an independent community project. It is not affiliated with, sponsored by or endorsed by the Caddy project
or its maintainers; "Caddy" is used only to describe what this software manages and remains a trademark of its owner.
