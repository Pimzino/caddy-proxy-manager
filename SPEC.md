# Caddy Proxy Manager — Specification

A Windows-native reverse proxy manager for Caddy. One self-contained executable
(`CaddyManager.exe`) runs as a Windows service (LocalSystem — no service account and no
logged-on user needed) on 64-bit Windows Server 2019/2022/2025 (Desktop Experience or Server Core) and Windows 10/11. It:

- downloads/installs/updates the Caddy binary (optionally with plugins) and shows when updates exist;
- registers and supervises Caddy as its own Windows service (`Caddy`);
- generates Caddy's JSON config from a UI (proxy hosts, redirects, static sites, custom responses,
  L4 streams, access lists, certificates) and hot-applies it through Caddy's admin API;
- manages certificates: automatic ACME, Caddy internal CA, and user certificates (uploaded PEM/PFX
  written to a shared certificate store, or referenced by path) mapped to specific domains;
- checks server readiness (firewall rules, network profile, domain membership → GPO firewall rule
  script, port conflicts/IIS/http.sys, outbound ACME connectivity, DNS, clock, disk);
- monitors and alerts via SMTP e-mail / webhook / Windows Event Log;
- provides users/roles, audit log, events, log viewer and backup/restore.

## Repository layout and ownership

```
Directory.Build.props, CaddyManager.sln
src/CaddyManager.Core/        shared contracts (DO NOT MODIFY — owner: lead). Models, DTOs, interfaces, LiteStore, SecretProtector, JobRunner, JsonDefaults, ApiResults/Validator, Policies, Passwords.
src/CaddyManager.Config/      CONFIG builder: Caddy JSON generation, admin API client, apply/revisions, hosts/streams/access lists/certificates/caddy-settings/config endpoints, certificate inventory.
src/CaddyManager.Platform/    PLATFORM builder: Caddy host (Windows service / dev process), binary manager (download/update/plugins), bootstrapper, update checker, readiness checks + fixes + GPO script, system endpoints, CLI install/uninstall, installer (installer/), CI (.github/workflows).
src/CaddyManager.Ops/         OPS builder: authentication/authorization/users/setup, audit log, events + notifications (SMTP/webhook/EventLog), monitor, dashboard, logs viewer, backup/restore, notification + UI settings endpoints, reset-password CLI.
src/CaddyManager/             host exe (owner: lead). Program.cs composes modules.
web/                          WEB builder: React SPA, built to web/dist and embedded in the exe.
tests/CaddyManager.<Module>.Tests/   each backend builder owns its own xUnit test project.
```

Each module exposes exactly these entry points (already stubbed in `<Module>Module.cs`):
`services.Add<Module>Module()` and `app.Map<Module>Endpoints()`. Platform/Ops also expose
`PlatformCli.TryRunAsync(args)` / `OpsCli.TryRunAsync(args)`.

Modules only depend on Core. Cross-module calls go through the Core interfaces
(`src/CaddyManager.Core/Abstractions.cs`), resolved from DI at runtime.

## Runtime layout (Windows)

| What | Where |
|---|---|
| Manager exe | `C:\Program Files\Caddy Proxy Manager\CaddyManager.exe` (service `CaddyProxyManager`, LocalSystem, automatic delayed start, restart on failure) |
| Data root | `C:\ProgramData\CaddyProxyManager` (`AppPaths.DataDir`) |
| Caddy binary | `DataDir\caddy\bin\caddy.exe` (+ `caddy.exe.previous` for rollback) |
| Caddy service | `Caddy` → `"<caddy.exe>" run --config "<DataDir>\caddy\caddy.json"`, LocalSystem, auto start, restart on failure, env `XDG_DATA_HOME`/`XDG_CONFIG_HOME` set to `DataDir\caddy\data` / `DataDir\caddy\config` via the service's registry `Environment` value |
| Caddy storage (ACME certs, internal CA) | `DataDir\caddy\data` (also set as `storage` `file_system` root in generated config) |
| Certificate store (shared) | `DataDir\certificates\<certId>\fullchain.pem, privkey.pem` (override: `CaddySettings.CertificateStorePath`, may be a UNC path readable by the computer account) |
| Logs | `DataDir\logs\caddy\caddy.log` (Caddy process log, rolled), `DataDir\logs\access\<host>.log`, `DataDir\logs\manager\manager-yyyyMMdd.log` |
| DB | `DataDir\db\manager.db` (LiteDB) |
| Setup token | `DataDir\setup-token.txt` (first-run only) |
| Tray icon | `C:\Program Files\Caddy Proxy Manager\CaddyManagerTray.exe`, per user at sign-in (HKLM `...\CurrentVersion\Run` value `Caddy Proxy Manager`); opens `HKLM\SOFTWARE\Caddy Proxy Manager\UiUrl` (written by the manager at each start); start/stop/restart via `CaddyManager.exe caddy\|manager ...` elevated (UAC) |
| Local control pipe | `\\.\pipe\CaddyProxyManager.Control` (manager, Windows): DACL SYSTEM + Administrators, NETWORK denied, first instance; one line `caddy start\|stop\|restart` → `ok <state>` / `error <message>`; audited as `<DOMAIN\user> (Windows)` |

In development (the macOS dev machine), `DataDir` = `./.devdata` (or `CM_DATA_DIR`), Caddy runs as a child
process ("process" host mode) and the dev Caddy binary is at `.dev/bin/caddy` (copy it into
`AppPaths.CaddyExe` if missing). `CM_UI_PORT=5081` is used for the dev backend.

## Config generation rules (Config module)

Managed mode produces one Caddy JSON document:

- `admin`: `{ "listen": CaddySettings.AdminListen, "config": { "persist": false } }`.
- `storage`: `{ "module": "file_system", "root": AppPaths.CaddyStorageDir }`.
- `logging.logs.default`: level from settings, writer `file` → `AppPaths.CaddyProcessLog` with roll (`roll_size_mb` 20, `roll_keep` 10). Per-host access logs (SiteHost.AccessLog) → named loggers writing `AppPaths.AccessLogDir\<firstDomain>.log`, JSON encoder, bound via `servers.*.logs.logger_names`.
- `apps.http.servers.srv0` listens on `:HttpsPort` (and BindAddresses), `srv1`-style HTTP listener on `:HttpPort` is Caddy's automatic one; set `http_port`/`https_port` at `apps.http`. HTTP/3 via `protocols` `["h1","h2","h3"]` when enabled (off by default), otherwise `["h1","h2"]`; while enabled every `reverse_proxy` gets `request_buffers: 4096` so bodiless requests from HTTP/3 clients reach HTTP/2 upstreams with END_STREAM on HEADERS. `trusted_proxies` from settings (`static` source).
- Each enabled SiteHost → one route `{ match: [{ host: Domains }], handle: [{ handler: "subroute", routes: [...] }], terminal: true }`.
  - Order inside the subroute: access list (IP rules → `remote_ip` matchers + `static_response` 403; basic auth → `authentication` handler with `http_basic` provider and bcrypt accounts; honour SatisfyAny), block-exploits (403 on common probe patterns via `path_regexp`/`query` matchers), HSTS/response headers (`headers` handler), compression (`encode` gzip+zstd), AdvancedRoutesJson routes, then the kind handler:
    - Access list with `SignIn` (`SignInService`): what Caddy's `forward_auth` expands to. Fails closed (unusable service or missing list → 403). Identity headers are removed first, in every spelling that can reach the site; the visitor's query is not passed to the check. `SatisfyAny` = one of IP rules, users, service, checked client certificate. `BypassPaths` skip logins, never IP rules, and never match a raw target with an encoded `..`. Passwords: bcrypt or argon2id per user, one `http_basic` handler per algorithm chosen by the user name in the header.
    - `SiteHost.ClientCertificates` → `client_authentication` of the host's own TLS policy plus a 403 route for requests without a certificate; `strict_sni_host` is forced on, and `ServerOptionsJson` / `TlsConnectionPolicyJson` cannot loosen it. Missing trusted certificates → 403 for the whole host.
    - Proxy: custom Locations first (`path` matcher `<path>*`, optional `rewrite` strip_path_prefix), then default `reverse_proxy` with `upstreams[].dial = host:port`, `transport.http.tls` (+ `insecure_skip_verify`) for https upstreams, `load_balancing.selection_policy`, `health_checks.active` (uri, interval, timeout, expect_status), request header ops (`headers.request`), Host header override (`{http.reverse_proxy.upstream.hostport}` when "{upstream}").
      - Optional details, absent from the output unless set (`ProxyOptionsUnsetTests` compares with a fixture): `SiteHost.Balancing` (policy fields, `retries`, `try_duration`, `try_interval`, `retry_match` for idempotent methods and status codes; also used by locations), the additional `HealthCheck` fields, `PassiveHealthCheck` (`health_checks.passive`, opt-in; retries are then limited to 1 unless set), and `UpstreamOptions` per target (`SiteHost.UpstreamOptions`, `ProxyLocation.UpstreamOptions`, not inherited): transport timeouts/limits/versions/`proxy_protocol`/`local_address`/`resolver`/`network_proxy`/TLS, `flush_interval`, buffers, stream options, `rewrite`, `dynamic_upstreams` (`a`, `srv`; `multi` with `AdditionalDynamic`, which excludes listed upstreams because Caddy's `multi` source never reports a failed lookup). `ClientCertificateName` → `client_certificate_automate`; the name is added to the names without a site so that the manager's issuer rules apply, except for names of hosts with custom or on-demand certificates (warning, not presented).
      - Guards: health check port, A record name + port and forward proxy URL are checked like upstreams (`LocalEndpointGuard`); SRV upstreams are admin-only (403). `UpstreamOptions.ForwardProxyPassword` is input only (null = unchanged for the same URL, "" = remove), stored as `ForwardProxyPasswordProtected`, returned as `hasForwardProxyPassword`; in the cluster bundle it travels in plain text inside the encrypted envelope and is protected again by the node. `ProxyBalancing.CookieSecret` works the same way (`hasCookieSecret`; removed when the policy is no longer the cookie). `ClientCertificateId` counts as a use of the certificate.
    - Redirect: `static_response` with `Location` = target (+ `{http.request.uri}` when PreservePath) and status code.
    - Static: `file_server` with root and browse (`plain_time_format` from BrowsePlainTimeFormat, Caddy v2.11.9+); SpaFallback → `rewrite` via `try_files` matcher (`file` matcher `{path}`, `{path}/`, `/index.html`; since v2.11.9 only an entry ending in `/` matches a directory).
    - Website options (`WebsiteOptions.cs`: `SiteHost.Php/Files/Templates/CompressionOptions/MaxRequestBodyKb/UrlRules/ErrorPages/ErrorPagesForResponses`, `CaddySettings.MaxRequestBodyKb/ErrorPages`): optional; unset values add nothing (`WebsiteOptionsUnsetTests` compares with a fixture). Generated in `CaddyConfigGenerator.WebsiteOptions.cs`, checked in `WebsiteValidation` (the generator uses the same checks). Order: access list → `request_body` → exploits → headers → encode → `intercept` (ErrorPagesForResponses) → URL rules (one route group: first match) → AdvancedRoutesJson → kind handler. `UrlRule.Replacements` → `uri_substring`/`path_regexp`, `UrlRule.QueryChanges` → `query.rename/add/replace`. The database stores "" as null, so the models of these options turn null back into "".
      - PHP: never installed or bundled. Routes of `php_fastcgi`, but the FastCGI proxy only runs for the path the file matcher found. Every other script path (`ScriptPathPattern`: .php*, .phtml, .phar, .phps, .inc and copies such as .php.bak) → 404, also when PHP is off or unusable; stopped PHP → 502. Without `SiteHost.Php` a narrower rule applies (`SourcePathPattern`: scripts and their copies → 404, `.phar` and archives such as `.php.zip` are sent). `FastCgiProbe` (FCGI_GET_VALUES) warns on save and feeds the readiness checks `php.<address>`. Env and RootPath: admin only (403). Addresses go through `LocalEndpointGuard`.
      - Error pages: `errors.routes` = the host's response headers, then the pages (host, then global). The manager's own 403/404 answers become `error` handlers when a page covers their status. Page files and the listing template: folder checked with `PathGuard.CheckStaticRoot`, on save and again when generating.
    - Response: `static_response` with status, body, Content-Type header.
- TLS:
  - `Tls=None` → domains added to `automatic_https.skip` and served on an HTTP-only listener (`:HttpPort`), no redirect.
  - `ForceHttps=false` with TLS → add domains to `automatic_https.disable_redirects`-equivalent by generating explicit HTTP routes for those domains (serve on both).
  - `Tls=Acme` → automation policy with issuers from settings (`acme` with `ca` directory URL for LE/LE-staging/ZeroSSL/custom, `email`, `external_account` for EAB, challenge toggles; LE default also falls back to ZeroSSL only if configured).
  - `CaddyOptions.cs` (`CaddySettings.Tls/Certificates/InternalCa/Server/Logs/Tracing`, `SiteHost.TlsOptions/AccessLogFields`): optional; unset values add nothing (UnsetOptionsTests compares byte for byte). Generated in `CaddyConfigGenerator.Options.cs`, checked in `OptionsValidation`. Precedence: option < host option < raw JSON (merged last, warning when it replaces a set option). Per-host key type / on-demand split the automation policies, exact names before wildcards. ACME server = a generated Internal site `acmeServerHost` with `/acme/*`, limited by client IP. `metricsListen` = server `cpm_metrics`, non-loopback only with `metricsClients`. Tracing and metrics export use `OTEL_*` variables (`ICaddyEnvironmentSource`); CaddyEnvironmentWatcher restarts Caddy when they change.
  - `CaddySettings.CertificateNames` (names without a site) → `apps.tls.certificates.automate` plus the ACME (default challenge; wildcards DNS) or internal policy; names a host already has a policy for only go into `automate`, names of Custom hosts are skipped with a warning.
  - `Tls=Internal` → automation policy `{ subjects: domains, issuers: [{ module: "internal" }] }`.
  - `Tls=Custom` → `apps.tls.certificates.load_files[] = { certificate, key, tags: ["cpm-<certId>"] }`, connection policy `{ match: { sni: domains }, certificate_selection: { any_tag: ["cpm-<certId>"] } }`, domains in `automatic_https.skip_certificates`. Put SNI-specific connection policies before a final catch-all `{}` policy.
- Default site (unknown Host): catch-all final route per `DefaultSite` (404 static_response / `abort` / redirect / Caddy welcome text).
- Streams (only if the installed binary contains module `layer4` — check `InstalledBinary.Modules`): `apps.layer4.servers.<id> = { listen: ["tcp/:port" | "udp/:port"], routes: [{ handle: [{ handler: "proxy", upstreams: [{ dial: ["tcp/host:port"] }] }] }] }`. Otherwise streams are skipped and an ApplyResult warning is returned.
- Caddyfile mode: POST the raw Caddyfile to admin `/adapt` (or `caddy adapt` via binary when Caddy is down), then load the JSON. Managed hosts are ignored in this mode.
- Apply: serialise with a SemaphoreSlim; if Caddy admin reachable → `POST /load` (Caddy validates & rolls back itself on failure); else validate with `caddy validate --config <tmp>` if the binary exists. On success write `AppPaths.CaddyConfigFile` atomically (tmp + move) and store a ConfigRevision (keep last 100). On failure raise an `IEventSink` event (category "config", alertRule "configFailure").
- Mutating endpoints for hosts/streams/access lists/certificates/caddy settings are **transactional**: persist → apply → if apply fails because Caddy rejected the config, restore the previous DB state and return **422** with Caddy's error as `detail`. If Caddy is simply not running/installed, keep the change and return 200 with `apply.writtenOnly = true` (+ warnings).
- File-path certificates: a FileSystemWatcher (plus 5-minute poll) re-reads metadata and re-applies config when cert files change.

## HTTP API

Base `/api`. JSON camelCase; enums are camelCase strings (e.g. `"proxy"`, `"letsEncryptStaging"`, `"startTls"`);
nulls omitted. Errors are RFC 7807 problem+json: `{ title, detail, status, errors?: { field: string[] } }`.
Auth: cookie `cpm_session` (HttpOnly, SameSite=Strict, Secure when HTTPS). **Every non-GET request
must include header `X-CPM-Request: 1`** (CSRF defence, enforced by Ops middleware for all
`/api` unsafe methods except `POST /api/auth/login` and `POST /api/setup`, which still send it from the UI).
401 = not signed in, 403 = role insufficient. Roles: viewer < operator < admin (policies in `Policies`).

**Settings wire shapes (all settings endpoints):** the settings class camelCased, *minus* every
`*Protected` property, *plus* an output-only boolean `has<Name>` and a write-only input `<name>`
(e.g. `SmtpPasswordProtected` → output `hasSmtpPassword`, input `smtpPassword`; `EabMacKeyProtected` →
`hasEabMacKey` / `eabMacKey`; `HttpsPfxPasswordProtected` → `hasHttpsPfxPassword` / `httpsPfxPassword`).
Input semantics: absent/null = unchanged, `""` = clear, other = set (protected via ISecretProtector).

Mutation responses for Config resources: `{ "item": <entity>, "apply": ApplyResult }`.
Delete responses: `{ "apply": ApplyResult }`.

### Setup & auth (Ops) — anonymous unless noted
| Method | Path | Body | Response |
|---|---|---|---|
| GET | /api/setup/status | | `{ needsSetup: bool, setupTokenPath: string }` |
| POST | /api/setup | `{ token, email, name, password }` | UserDto (and signs in). 403 if already set up, 400 bad token |
| POST | /api/auth/login | `{ email, password }` | UserDto; 401 `{title:"Invalid credentials"}`; rate-limited (429) |
| POST | /api/auth/logout | | 204 |
| GET | /api/auth/me | | UserDto (401 if anonymous) |
| POST | /api/auth/change-password | `{ currentPassword, newPassword }` (viewer) | 204 |

`UserDto = { id, email, name, role: "viewer"|"operator"|"admin", disabled, lastLoginAt?, createdAt }`.
Password policy: ≥ 12 chars. Setup token is generated at first start (when no users exist), written
to `AppPaths.SetupTokenFile`, logged, and deleted after setup.

### Users, audit, events (Ops)
| GET /api/users (admin) → UserDto[] | POST /api/users `{email,name,role,password}` → UserDto | PUT /api/users/{id} `{email,name,role,disabled,password?}` → UserDto | DELETE /api/users/{id} → 204 (cannot delete/disable/demote self or the last admin) |
| GET /api/audit?skip=0&take=50&q= (admin) → `{ items: AuditEntry[], total }` |
| GET /api/events?skip=0&take=50&severity= (viewer) → `{ items: EventEntry[], total }` |

### Dashboard (Ops) — viewer
`GET /api/dashboard` →
```
{ caddy: CaddyStatus, binary: BinaryOverview,
  counts: { proxy, redirect, static, response, streams, accessLists, certificates, certificatesExpiring, hostsDisabled },
  readiness: { ranAt?, pass, warn, fail } | null,
  upstreams: { total, unhealthy },
  recentEvents: EventEntry[] (10),
  system: { hostname, os, managerVersion, uptimeSeconds, dataDir } }
```

### Hosts (Config) — GET viewer, mutations operator
| GET /api/hosts?kind=proxy\|redirect\|static\|response → SiteHost[] |
| GET /api/hosts/{id} → SiteHost |
| POST /api/hosts (SiteHost without id) → `{item, apply}` |
| PUT /api/hosts/{id} → `{item, apply}` |
| DELETE /api/hosts/{id} → `{apply}` |
| POST /api/hosts/{id}/enable, /disable → `{item, apply}` |

Validation: ≥1 domain, valid hostnames (wildcard `*.` prefix allowed), a domain may belong to only one
enabled host (409 conflict naming the other host), Proxy needs ≥1 upstream with host + port 1–65535,
Redirect needs absolute http(s) target and code in 301/302/303/307/308, Static needs RootPath,
Custom TLS needs existing CertificateId, AdvancedRoutesJson must parse as a JSON array.
SiteHost JSON shape = the C# entity camelCased (see `src/CaddyManager.Core/Models/Hosts.cs`).

### Streams (Config): `GET/POST /api/streams`, `PUT/DELETE /api/streams/{id}` (StreamHost). `GET /api/streams/support` → `{ supported: bool, plugin: "github.com/mholt/caddy-l4" }`.

### Access lists (Config)
Input and output also carry `signIn`, `bypassPaths`, `allowClientCertificate`, `realm`, `hashAlgorithm` (`bcrypt` \| `argon2id`, for new passwords) and `disablePasswordCache`; `users[].hashing` says how a stored password is hashed. `signIn.host` is checked against the protected local endpoints.

`GET/POST /api/access-lists`, `GET/PUT/DELETE /api/access-lists/{id}`.
Wire shape: `{ id, name, satisfyAny, passAuthToUpstream, rules: IpRule[], users: [{ username, password? }], usedBy: number, createdAt, updatedAt }`.
On output `users[].password` is never returned (`hasPassword: true` instead). On PUT a user with no
password keeps its existing hash (matched by username). Deleting a list in use → 409.

### Certificates (Config)
| GET /api/certificates → CertificateInfo[] (custom + ACME + internal, from ICertificateInventory) |
| POST /api/certificates/upload (multipart: `name`, and either `certFile`+`keyFile` (PEM) or `pfxFile`+`pfxPassword`) → `{item: Certificate, apply}` |
| POST /api/certificates/pem `{ name, certPem, keyPem }` → `{item, apply}` |
| POST /api/certificates/path `{ name, certPath, keyPath }` → `{item, apply}` (files must exist & parse; key must match cert) |
| PUT /api/certificates/{id} `{ name, notes }` | POST /api/certificates/{id}/replace (multipart like upload) → `{item, apply}` |
| DELETE /api/certificates/{id} → `{apply}` (409 if used by a host) |
| GET /api/certificates/internal-root → `application/x-pem-file` download of Caddy's local CA root (`<storage>/pki/authorities/local/root.crt`), 404 if not yet generated |

Uploaded certs are written as `fullchain.pem` + `privkey.pem` (PKCS#8, unencrypted) under
`<store>/<certId>/`; on Windows the directory ACL is restricted to SYSTEM and Administrators.
Validate: key matches certificate public key; cert not expired (warn only if expired).

### Caddy settings & config (Config) — GET viewer (secrets redacted), PUT admin
| GET/PUT /api/settings/caddy | CaddySettings wire shape (EAB MAC key write-only: input `eabMacKey` — null/absent = unchanged, "" = clear; output `hasEabMacKey`) → PUT returns `{item, apply}` |
| GET /api/config/preview → `{ json }` (pretty generated config) |
| GET /api/config/running → `{ json }` (from admin API; 503 if unreachable) |
| POST /api/config/apply (operator) → ApplyResult |
| GET /api/config/revisions?take=50 → `[{ id, createdAt, reason, appliedBy, success, error?, hash }]` |
| GET /api/config/revisions/{id} → ConfigRevision (with json) |
| POST /api/config/caddyfile/adapt (admin) `{ caddyfile }` → `{ json, warnings: string[] }` or 422 |
| GET /api/caddy/upstreams (viewer) → UpstreamHealth[] |

### Caddy service & binary (Platform)
| GET /api/caddy/status (viewer) → CaddyStatus |
| POST /api/caddy/start, /stop, /restart (operator) → CaddyStatus (the same actions for local Windows administrators: `CaddyManager.exe caddy start\|stop\|restart`, via the local control pipe) |
| POST /api/caddy/service/install, /service/uninstall (admin) → CaddyStatus |
| GET /api/caddy/binary (viewer) → BinaryOverview |
| POST /api/caddy/binary/install (admin) → JobInfo (installs `CaddyVersion.Tested` with the desired plugins; 400 for another `version`) |
| GET /api/caddy/plugins/catalog?q= (viewer) → PluginPackage[] (cached ~6h from `https://caddyserver.com/api/packages`, filtered, top 200) |
| PUT /api/caddy/plugins `{ plugins: string[] }` (admin) → BinaryOverview |
| GET/PUT /api/settings/binary (GET viewer, PUT admin) → BinarySettings |
| GET /api/jobs, GET /api/jobs/{id} (Core; viewer) → JobInfo |

Binary sources: official release zip `https://github.com/caddyserver/caddy/releases/download/<tag>/caddy_<ver>_windows_amd64.zip`
verified against `caddy_<ver>_checksums.txt` (SHA-512) when no plugins; with plugins `caddy-with-plugins_<ver>_windows_<arch>.zip`
from this manager version's GitHub release (built from `caddy-build/`, SHA-512 embedded in the manager). `<ver>` is always
`CaddyVersion.Tested`; plugins outside that build need an upload. Update flow: download to
staging → `staging\caddy version` → `staging\caddy validate --config <current caddy.json>` → stop
Caddy → move current to `.previous` → move staged in → start → wait for admin API (30s) → on failure
restore `.previous`, start, raise event. After a manager update an older Caddy is moved to `CaddyVersion.Tested` once,
never backwards and never over a later upload or rollback. Background every `CheckIntervalHours`, unless
`BinarySettings.CheckManagerUpdates` is off, the manager checks its own releases (`ManagerReleaseRepo`, empty = the official
`Pimzino/caddy-proxy-manager`) with one request to `GET /repos/{repo}/releases?per_page=30` (drafts and pre-releases ignored,
cached 1 h) and raises "manager-update-available:<ver>" once per version with the MSI download link. All GitHub release
requests use `Accept: application/vnd.github.full+json` (adds `body_html`).

### Readiness (Platform)
| GET /api/readiness (viewer) → ReadinessReport (204 when never run) |
| POST /api/readiness/run (operator) → ReadinessReport |
| POST /api/readiness/fix/{checkId} (admin) → `{ message, report }` |
| GET /api/readiness/gpo-script (viewer) → text/plain PowerShell |

Checks (Windows; on other OS return Info/Skipped items so the UI still renders):
- System: OS edition/build (pass on build ≥ 17763 = Windows 10 1809 / Server 2019, any edition incl. Server Core), running as LocalSystem/service, free disk on DataDir (warn <5 GB, fail <1 GB), clock skew vs HTTP `Date` from `acme-v02.api.letsencrypt.org` (warn >30s, fail >5m), pending reboot (info).
- Firewall: Windows Defender Firewall service (mpssvc) running; each profile enabled; inbound allow rules for TCP HttpPort, TCP HttpsPort, UDP HttpsPort (HTTP/3, when enabled), TCP UI port — evaluated against the **ActiveStore** (includes GPO rules) and the active profile(s); detect GPO setting `AllowLocalFirewallRules = False` (local rules ignored → must deploy via GPO); Fixable → creates local rules named `Caddy Proxy Manager - HTTP (TCP-In)` etc. via `New-NetFirewallRule`.
- Network: connection profiles (Get-NetConnectionProfile). Domain-joined machine on Public/Private instead of DomainAuthenticated → warn (NLA couldn't reach a DC; remediation: check DNS points at DCs, `Restart-Service NlaSvc`). Non-domain machine on Public → warn, Fixable → `Set-NetConnectionProfile -NetworkCategory Private`.
- Domain: joined? domain name, computer DN (via ADSI/`[adsisearcher]`). If joined → Info check with the GPO recommendation and Script = BuildGpoScript() (creates/updates GPO "Caddy Proxy Manager - Firewall", adds the inbound rules to it via `New-NetFirewallRule -PolicyStore "<domain>\<GPO>"`, links it to the computer's OU, `gpupdate` hint). Also mention deploying the Caddy internal CA root to "Trusted Root Certification Authorities" via GPO when any host uses Internal TLS.
- Ports: who listens on TCP 80/443 and UDP 443 (Get-NetTCPConnection/Get-NetUDPEndpoint → process); PID 4/System → http.sys (IIS W3SVC, WinRM HTTPS, SSRS, ADFS...) with `netsh http show servicestate` hint; fail if owned by something other than caddy.exe; W3SVC running → warn.
- Connectivity: TCP 443 to `acme-v02.api.letsencrypt.org`, `api.github.com`, `caddyserver.com`; WinHTTP proxy (`netsh winhttp show proxy`).
- DNS: each enabled host domain (non-wildcard, TLS=Acme) resolves; list addresses; warn when none of them match a local IP or the public IP (public IP via `https://api.ipify.org`, best-effort).
- Caddy: binary installed, service installed + recovery configured + start type automatic, running, admin API reachable only on loopback.
All PowerShell is executed with `powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command -` (script on stdin), JSON results via `ConvertTo-Json -Depth 5`, 60s timeout.

### System (Platform)
| GET /api/system/info (viewer) → `{ version, product, hostMode, dataDir, installDir, os, machineName, uptimeSeconds, isService }` |
| GET /api/system/manager-update (viewer) → ManagerUpdateInfo `{ enabled, repo, repoIsDefault, releasesUrl, currentVersion, updateAvailable, latest, newerReleases (stable releases newer than the installed version, newest first, ≤20), checkedAt, error }` (cached) |
| POST /api/system/manager-update/check (operator) → ManagerUpdateInfo; asks GitHub now; a GitHub failure (rate limit, network, unknown repository) is returned in `error` with the last successful data, never as 5xx |
| POST /api/system/restart (admin) → 202; restarts the manager service (exit code 1 → SCM recovery restarts it; in console mode just logs) |

### Notifications & UI settings (Ops) — admin
| GET/PUT /api/settings/notifications | NotificationSettings wire shape; `smtpPassword` write-only (null = unchanged, "" = clear), output `hasSmtpPassword` |
| POST /api/settings/notifications/test `{ }` → `{ ok: bool, errors: string[] }` (sends test via all enabled channels) |
| GET/PUT /api/settings/ui | UiSettings (+ write-only `httpsPfxPassword`); PUT returns `{ item, restartRequired: bool }` |

### Logs & backup (Ops)
| GET /api/logs/caddy?lines=500&q= (viewer) → `{ lines: string[], file }` (tail of caddy.log) |
| GET /api/logs/access?host=<domain>&lines=500 (viewer) → `{ lines, file, hosts: string[] }` |
| GET /api/logs/manager?lines=500&q= (admin) → `{ lines, file }` |
| GET /api/backup (admin) → zip download (`manager.db` copy via LiteDB checkpoint, `certificates/`, `caddy.json`, `manifest.json`) |
| POST /api/backup/restore (admin, multipart `file`) → `{ restartRequired: true }` (stages restore; applied on next start) |

### Health: GET /api/health (anonymous) → `{ status, version, product }`

## Monitoring & alerts (Ops)

`MonitorService` (BackgroundService, 30s tick, waits 60s after start):
- Caddy should be running (binary + service installed) but isn't / admin unreachable → event Error key `caddy-down` (alertRule `caddyDown`); if `AutoRestartCaddy` → `ICaddyHost.StartAsync()` (max 3 attempts / 10 min). When healthy again → Recovered event.
- Upstreams (`ICaddyAdminClient.GetUpstreamsAsync`) and active health-check failures → Warning per upstream key `upstream:<addr>` (alertRule `upstreamUnhealthy`), Recovered when healthy.
- Every 6h: certificates expiring within `CertificateExpiryDays` (from `ICertificateInventory`) → Warning key `cert-expiry:<id>`, unreadable ones → `cert-unreadable:<id>` (alertRule `certificateExpiry`).
- Readiness: re-run daily (via `IReadinessService`); new failures → Warning key `readiness:<checkId>` (alertRule `readinessFailure`).
`EventSink.Raise` persists EventEntry (keep 90 days), records an open problem again at most every 30 min, sends it again per rule (`Repeat*Minutes`),
sends notifications for enabled alert rules via INotifier, writes to Windows Event Log (source
`Caddy Proxy Manager`, when enabled and on Windows). E-mail: MailKit, plain-text + simple HTML body with
server name, event, time (UTC and local), details, link to the UI.

## Web UI (web/)

Stack: Vite + React 19 + TypeScript (strict) + react-router 7 + @tanstack/react-query 5 + Tailwind CSS v4
(`@tailwindcss/vite`) + lucide-react icons. Fonts bundled locally (servers may be offline):
`@fontsource-variable/inter` (UI) and `@fontsource-variable/jetbrains-mono` (domains, IPs, ports, paths, config, logs).
No external CDN requests at runtime (strict CSP `default-src 'self'`).

Design brief: professional, calm, dense, aimed at sysadmins — "straight to the point". Functionally: host
tables with status and add/edit dialogs with tabs, in a modern admin-console look:
- Left sidebar (collapsible) with grouped nav: **Overview** (Dashboard) · **Sites** (Proxy Hosts, Redirects, Static Sites, Custom Responses, Streams) · **Security** (Certificates, Access Lists) · **Caddy** (Service & Updates, Plugins, Configuration) · **Server** (Readiness, Logs, Events) · **Administration** (Notifications, Settings, Users, Audit Log).
- Top bar: page title + breadcrumb, global Caddy status pill (Running · v2.11.4 · "Update available"), user menu (change password, sign out), light/dark toggle (default: follow OS).
- Neutral slate palette, one accent (teal/emerald), status colours green/amber/red/grey used consistently with text labels (never colour alone). 13–14px base, tight tables, monospace for technical values, subtle borders, no gradients/emoji.
- Tables: search, status dot + enabled toggle, domains as mono chips, target, TLS badge (ACME / Internal / Custom: name / HTTP), access list, row action menu (Edit, Enable/Disable, Delete), empty states with a primary action.
- Host editor: modal/drawer with tabs **Details** (domains chip input, kind-specific fields, upstream rows with scheme/host/port, load balancing, health check) · **TLS** (mode radio, certificate picker, Force HTTPS, HSTS, HTTP/3 note) · **Access** (access list, block exploits) · **Headers** (request/response header ops) · **Locations** (proxy only) · **Advanced** (raw JSON routes with validation, access log toggle, notes).
- After every save show the apply result: success toast "Saved and applied", warning toast when `writtenOnly`, and an error dialog showing Caddy's error text for 422.
- Dashboard: status cards (Caddy service, version/update, hosts, certificates expiring, readiness pass/warn/fail, upstream health), recent events, quick actions.
- Readiness page: machine summary (hostname, OS, domain, network profiles), checks grouped by category with status icons, expandable details, copyable PowerShell scripts, "Fix" buttons (admin), "Run checks" button, GPO script panel with copy/download when domain joined.
- Caddy page: service state + Start/Stop/Restart/Install service; binary installed vs supported version with release notes; "Update to vX" button → job progress log (poll `/api/jobs/{id}`); plugins page with catalog search, desired plugins list, "Save & install" action; configuration page with generated/running JSON viewer, revisions list, apply button, Caddyfile mode editor.
- Certificates: table incl. ACME/internal/custom with expiry colour, "Add certificate" dialog (Upload PEM, Upload PFX, Paste PEM, Reference file path on disk/share), used-by hosts, download internal root CA.
- Settings: Caddy (ACME email/CA/EAB, ports, HTTP/3, default site, trusted proxies, log level, cert store path, config mode), Updates (auto check/install, interval, outbound proxy), UI (port, bind, HTTPS), Notifications (SMTP form + test button, webhook, alert rule toggles with repeat times).
- First run: Setup page (token from `C:\ProgramData\CaddyProxyManager\setup-token.txt`, admin email/name/password); Login page.
- API client: `fetch` wrapper with `credentials: 'same-origin'`, `X-CPM-Request: 1` on non-GET, problem+json error parsing, 401 → redirect to /login (or /setup when needsSetup).
- Role-aware UI: hide/disable mutations for viewers, admin-only sections for admins.
- Dev: `npm run dev` proxies `/api` to `http://localhost:5081`. `npm run build` outputs `web/dist` (embedded into the exe by the host csproj).

## Coding conventions

- .NET 10, nullable enabled, minimal APIs grouped with `MapGroup("/api/...").RequireAuthorization(Policies.X)`.
- Use `IHttpClientFactory` named client `"default"` (User-Agent set) for outbound calls.
- Never block the request thread on long work; long work → `IJobRunner`.
- Windows only (see CLAUDE.md): OS-specific code is written for Windows and guarded with `OperatingSystem.IsWindows()`; on
  other systems (the macOS development machine) the app only has to build and not crash, returning empty values. No
  macOS/Linux implementations; dev-only behaviour comes from tests, fixtures or scratch scripts.
- Record audit entries (`IAuditLog.Record`) for every mutation; raise events via `IEventSink` for operational problems.
- Secrets always through `ISecretProtector`; never returned by the API.

---

## Round 2 additions (contract)

All new settings fields follow the settings wire-shape rule above. New Core fields: `SiteHost.UpstreamNtlm`;
`CertificateSource.PfxFile|WindowsStore` + `Certificate.SourcePath, PfxPasswordProtected, StoreLocation, StoreName,
StoreThumbprint, StoreSubject, LastSyncedAt, LastSyncError`; `CaddySettings.ExtraAppsJson, AcmeIssuerJsonProtected
(wire hasAcmeIssuerJson/acmeIssuerJson), TlsConnectionPolicyJson`; `BinarySettings.ProxyCaddyTraffic, NoProxy,
ManagerReleaseRepo (empty = official repository), CheckManagerUpdates (default true)`; `ReleaseInfo.Name, NotesHtml, Assets
(ReleaseAsset { name, size, downloadUrl, contentType, sha256 })`; `NotificationSettings.SmtpAuth (none|password|oAuth2ClientCredentials), OAuthTenantId,
OAuthClientId, OAuthClientSecretProtected (wire hasOAuthClientSecret/oAuthClientSecret), WebhookFormat
(generic|slack|teamsWorkflow)`; `UiSettings.RedirectHttpToHttps`; `BinaryOverview.CanRollback, PreviousVersion,
ManagerVersion, ManagerLatestVersion, ManagerLatestUrl, ManagerUpdateAvailable`; `User.ExternalSource, ExternalId`;
`ICaddyBinaryManager.StartInstallFromFile, StartRollback, CanRollback`.

### Privilege boundaries (Config)
- Operators may NOT: set/change `AdvancedRoutesJson` (admin only — 403 when an operator changes it), point Static
  `RootPath` at/inside DataDir, the Caddy storage dir, the certificate store, a drive root, %WINDIR%, %ProgramFiles%
  (400 for everyone; UNC roots admin-only), or target the Caddy admin endpoint / manager UI ports on loopback with
  an upstream or stream (400 for everyone). A static root needs a drive or share and no `{placeholder}` (400 for
  everyone). `{file.*}` and `{env.*}` in any text of a host, stream or access list are admin-only (403 when an operator
  adds or changes one; `{env.*}` is allowed in location and access log level paths without wildcards). Also admin-only: templates, the root
  of a site with templates, a listing page, enabling a host with any of these, and the kind, upstreams, load balancing,
  Host header, locations and health check of a host that has such a placeholder, and rule and error page texts of a site
  with templates. Readiness lists hosts with placeholders (`caddy.placeholders`).
- Certificate path-based sources (`/path`, `/pfx-path`, `/windows-store`, JSON re-point) are admin-only; only
  `.pem .crt .cer .key .pfx .p12` extensions; never inside DataDir except the configured certificate store; generic
  "cannot read" errors.
- Viewers get redacted configs: `/api/config/preview|running|revisions/{id}` replace ACME `external_account.mac_key`,
  DNS provider secrets from `acmeIssuerJson` and `http_basic` password hashes with `"***"` unless the caller is admin.
  `GET /api/settings/caddy` hides `rawCaddyfile`/`serverOptionsJson`/`extraAppsJson` values from non-admins.

### New endpoints
| Module | Method | Path | Notes |
|---|---|---|---|
| Config | POST | /api/certificates/pfx-path | admin; `{ name?, pfxPath, pfxPassword? }` → `{item, apply}`; PFX converted to PEM under `<store>/<id>/`, re-converted when the PFX changes (watcher) |
| Config | GET | /api/certificates/windows-store?location=LocalMachine&store=My | admin; `[{ thumbprint, subject, dnsNames[], issuer, notBefore, notAfter, hasPrivateKey, exportable, template? }]` (non-Windows: `[]`) |
| Config | POST | /api/certificates/windows-store | admin; `{ name?, storeLocation?, storeName?, thumbprint? , subject? }` (exactly one of thumbprint/subject) → `{item, apply}`; exported to PEM; re-synced every 15 min and on `/sync` (follows AD CS autoenrollment renewals when `subject` is used) |
| Config | POST | /api/certificates/{id}/sync | operator; re-read/re-export now → `{item, apply}` |
| Config | POST | /api/files/browse | operator with `website: true`, otherwise admin; `{ path?, website, extensions?, nearest }` → `{ path, parent?, problem?, entries: [{ name, path, folder }], truncated }`; names on this server for the path fields, never contents. `website` leaves out what `PathGuard.CheckStaticRoot` refuses; UNC is admin only; POST for the CSRF header |
| Config | POST | /api/config/caddyfile/import | admin; `{ caddyfile }` → `{ drafts: SiteHost[], unmapped: string[], warnings: string[] }` (nothing saved) |
| Config | POST | /api/config/caddyfile/import/commit | admin; `{ hosts: SiteHost[] }` → `{ created: number, apply }` (transactional, 409 on domain conflicts) |
| Platform | POST | /api/caddy/binary/upload | admin; multipart `file` (caddy.exe or official release .zip), optional `sha512` → JobInfo (offline/air-gapped install through the verified swap pipeline) |
| Platform | POST | /api/caddy/binary/rollback | admin → JobInfo |
| Ops | GET/PUT | /api/settings/ldap | admin; LdapSettings (Ops-owned doc): `{ enabled, server, port, security: none|startTls|ldaps, allowInvalidCertificate, bindDn, hasBindPassword/bindPassword, baseDn, userFilter ("(&(objectClass=user)(|(sAMAccountName={0})(userPrincipalName={0})))" default), adminGroupDn, operatorGroupDn, viewerGroupDn, nestedGroups: bool }` |
| Ops | POST | /api/settings/ldap/test | admin; `{ username, password }` → `{ ok, role?, displayName?, email?, groups?: string[], error? }` |
| Ops | GET/PUT | /api/settings/backup | admin; BackupSettings (Ops-owned): `{ enabled, hourLocal (0-23), directory (local or UNC; default DataDir\backups), keep (1-365), hasPassword/password (AES-256 zip encryption) }` |
| Ops | GET | /api/backups | admin; `[{ name, size, createdAt }]` of scheduled backups |
| Ops | GET | /api/backups/{name} | admin; download |
| Ops | POST | /api/backups/run | admin; run a scheduled-style backup now → `{ name }` |

Login with LDAP enabled: the login `email` field also accepts `DOMAIN\user`, `user` or a UPN; local accounts are
tried first (break-glass), then LDAP; LDAP users are provisioned/updated as `User{ExternalSource="ldap"}` with the
role from group membership (no matching group → 403 "not authorised"); `UserDto` gains `externalSource?`.

### Monitoring additions (Ops)
- `cert-missing:<domain>`: an enabled Acme/Internal host (non-wildcard domain) has no covering certificate
  10 minutes after `UpdatedAt` → Warning (alertRule `certificateExpiry`) with the last `tls.obtain`/`tls.issuance`
  error lines from caddy.log; Recovered when issued.
- Manager behind Caddy: the host uses forwarded headers from loopback proxies only (X-Forwarded-For/Proto).

---

## Round 3 additions (contract): DNS-01, clustering, server details, traffic statistics

Research notes (verified against Caddy v2.11.4 source/docs) that every builder must follow are in
`docs/research/round3-dns01.md`, `docs/research/round3-cluster.md` and `docs/research/round3-accesslog.md`.

New modules (only depend on Core, like the others): `src/CaddyManager.Cluster` (owner: CLUSTER builder) and
`src/CaddyManager.Telemetry` (owner: TELEMETRY builder), each with `Add<Module>Module()` / `Map<Module>Endpoints()`,
plus `ClusterCli.TryRunAsync(args)`. Test projects `tests/CaddyManager.Cluster.Tests`, `tests/CaddyManager.Telemetry.Tests`.

New Core contract (already written — do not change without the lead):
- Models: `AcmeChallengeType {Http, Dns}`, `StorageBackend {Local, FileSystem, Redis, Custom}`, `HostAcmeChallenge {Default, Http, Dns}`,
  `SiteHost.AcmeChallenge`, CaddySettings DNS fields (`DefaultAcmeChallenge, DnsProvider, DnsProviderOptions, DnsProviderSecretsProtected,
  DnsPropagationDelaySeconds, DnsPropagationTimeoutSeconds, DnsTtlSeconds, DnsResolvers`), storage fields
  (`StorageBackend, StoragePath, RedisAddresses, RedisDb, RedisUsername, RedisPasswordProtected, RedisTls, RedisTlsInsecure,
  RedisKeyPrefix, RedisEncryptionKeyProtected, StorageJsonProtected`), `TrafficStatsEnabled`, `CaddySettings.NodeLocalProperties`,
  `NotificationSettings.AlertServerOffline` (alertRule `serverOffline`), `AppPaths.StatsLogDir/StatsLogFile`.
- DTOs (Contracts/Dtos.cs): `ServerInfo, DiskUsage, ResourceSample, TrafficRange, TrafficQuery, TrafficTotals, TrafficPoint,
  TrafficHostRow, TrafficClientRow, StatusCount, TrafficReport, ClusterRole, ServerStatus, ServerSyncState, ServerSummary, ClusterStatus`.
- Interfaces: `IConfigChangeFeed` (Config), `ICertificateMaterialStore` (Config), `IClusterRole` (Cluster), `IServerTelemetry` (Telemetry).
  `ApiResults.ManagedByPrimary(name)` / `ApiResults.RejectIfManagedNode(services)`.

### Settings wire shape additions (`/api/settings/caddy`)
Standard secret rule: `redisPasswordProtected` → `hasRedisPassword` / `redisPassword`; `redisEncryptionKeyProtected` →
`hasRedisEncryptionKey` / `redisEncryptionKey`; `tracingHeadersProtected` → `hasTracingHeaders` / `tracingHeaders`; `storageJsonProtected` → `hasStorageJson` / `storageJson` (text or object).
DNS provider secrets: output `dnsProviderSecretFields: string[]` (field names that have a value); input
`dnsProviderSecrets: { [field]: string }` — a key with a non-empty string sets it, `""` removes it, absent keys are unchanged,
null/absent object = unchanged; `dnsProviderSecretsClear: true` removes all (applied before `dnsProviderSecrets`).
Changing `dnsProvider` to a different provider clears options and secrets that are not fields of the new provider.
`storageJson`, `hasStorageJson` and `dnsProviderOptions` are visible to viewers (non-secret); secrets never are.

### DNS-01 (Config module)
- `GET /api/settings/caddy/dns-providers` (viewer) → `DnsProviderInfo[]`:
  `{ name, label, package ("github.com/caddy-dns/<name>"), module ("dns.providers.<name>"), docsUrl, installed: bool
  (module in the installed binary), notes?: string, fields: [{ name, label, secret: bool, required: bool,
  type: "string"|"number"|"boolean"|"duration", placeholder?, help? }] }` for the 24 providers in the research notes
  ("duration" fields are entered in seconds and written as integer nanoseconds). Ordered by popularity (cloudflare, route53,
  azure, digitalocean, ...).
- Effective challenge of an ACME host: `SiteHost.AcmeChallenge` unless Default → `CaddySettings.DefaultAcmeChallenge`;
  a wildcard domain on a host with effective Http uses Dns when a provider is configured (warning otherwise, as today).
- Generation: ACME subjects are split into one automation policy per effective challenge. Dns policies get, on every ACME
  issuer, `challenges.dns = { provider: { name, ...options (typed per catalog), ...secrets }, ttl?, propagation_delay?,
  propagation_timeout? (-1 → -1), resolvers? (on every issuer — apps.tls.resolvers is not used by the ACME issuer) }`
  in a single DNS policy (durations as strings like "30s"). Http policies are unchanged. `AcmeIssuerJson` (advanced) is still
  deep-merged into every ACME issuer after generation. Warn (ApplyResult warning) when the provider module is not in the
  installed binary; 400 on PUT settings/host when Dns is selected but no provider is configured or a required field is missing.
- Secrets must never leak: Caddy errors returned by /load (e.g. Cloudflare's provisioning error contains the token) are
  scrubbed of every configured secret value (DNS secrets, Redis password/encryption key, storage JSON string values, EAB key)
  before they reach ApplyResult/ConfigRevision/events/API responses. Viewer config redaction also covers these.
- Host validation: `acmeChallenge` "dns" requires a configured provider (400 with field error `acmeChallenge`).

### Storage / clustering at the Caddy level (Config module)
- `storage` in generated + boot + Caddyfile-mode configs: Local → `file_system` root `AppPaths.CaddyStorageDir`;
  FileSystem → `file_system` root `StoragePath`; Redis → `{ module: "redis", client_type: "simple", address: [...],
  db, username?, password?, key_prefix, encryption_key?, tls_enabled?, tls_insecure? }` (pberkel/caddy-storage-redis;
  module `caddy.storage.redis`, plugin `github.com/pberkel/caddy-storage-redis`); Custom → the StorageJson object.
- PUT validation: FileSystem needs an absolute local or UNC path that the manager can create/write (test file written and
  removed); Redis needs ≥1 `host:port`; Custom needs an object with a string `module`. When the installed binary is known and
  lacks the module (`caddy.storage.redis` or the custom module id `caddy.storage.<module>`) → 400 naming the plugin to add.
- Switching Local → FileSystem copies existing `certificates/`, `acme/`, `pki/` (and `ocsp/`) folders from the old root to
  the new root when those folders do not exist there yet (keeps issued certificates and the internal CA root). Reported in
  the ApplyResult warnings.
- The certificate inventory scans the FileSystem root when that backend is used; for Redis/Custom it lists only custom
  certificates and adds note "Certificates are kept in <backend> storage".

### Traffic statistics logging (Config module generates, Telemetry module consumes)
When `TrafficStatsEnabled` (default true) in Managed mode:
- Every HTTP server gets `logs` (at least `{}`); `skip_unmapped_hosts` is no longer used, so every request is logged to
  `http.log.access` or a named `http.log.access.<name>` (per-host access logs keep working through their own sinks).
- A sink `logging.logs.cpm_stats` with `include: ["http.log.access"]`, writer `file` → `AppPaths.StatsLogFile`,
  `roll_size_mb: 10`, `roll_keep: 5`, `roll_compression: "none"`, `mode: "0600"`, encoder `filter` wrapping `json` that
  deletes `request>headers`, `resp_headers`, `request>tls` (keep: ts, request.client_ip, request.remote_ip, request.host,
  request.method, request.proto, request.uri, bytes_read, size, status, duration). `logs.default` must exclude
  `http.log.access` (it already must not duplicate access logs).
- Disabled → no `cpm_stats` sink (per-host logs unchanged).

### Telemetry module (IServerTelemetry)
- Sampler (BackgroundService, every 2 s, ring buffer 10 min): CPU% (GetSystemTimes), memory (GlobalMemoryStatusEx) —
  Windows only (the product is Windows-only; elsewhere these are 0 and the sampler just keeps running), disks (the
  DataDir volume labelled "Data", plus the system drive), network rx/tx per second (NetworkInterface statistics over up,
  non-loopback interfaces), Caddy process CPU/memory (PID from ICaddyHost status; null when not running), manager process
  CPU/memory, active connections (IPGlobalProperties established TCP connections whose local port is HttpPort/HttpsPort),
  requests/second (from ingestion). Never throws; unsupported values are 0/null.
- `GetInfoAsync` → ServerInfo (Caddy version/state/plugins via ICaddyHost / ICaddyBinaryManager when registered, cached 30 s).
- Stats ingestion: tails `AppPaths.StatsLogFile` every second, opening with `FileShare.ReadWrite | FileShare.Delete`
  (otherwise Caddy's rotation rename fails on Windows). Rotation = the path now names a different/new file: drain the old
  handle to EOF first, then open the new file from 0. Persist the read position (file identity + offset) so a manager restart
  resumes without double counting. Malformed lines are skipped (counted).
- Aggregation: host = `request.host` lower-cased without port; client = `request.client_ip` (fallback remote_ip);
  bytesIn = `bytes_read`, bytesOut = `size`; status buckets 2xx/3xx/4xx/5xx/other(0,1xx); duration seconds.
  Buckets: minute (server total, keep 48 h), hour (server total + per host, keep 35 d), day (server total + per host,
  keep 400 d). Unique clients per bucket: exact set up to 1024 IPs then HyperLogLog (p=12, mergeable; counts across buckets
  merge sketches). Top clients: space-saving top-k (k=200) per day bucket. Status code counts per hour/day bucket.
  Writes batched (flush ≤ 5 s); LiteDB collections owned by Telemetry.
- Reports: hour → 60 minute points, day → 24 hourly, week → 168 hourly, month → 30 daily; zero-filled; `Enabled=false` with
  empty data when stats are disabled. Streams (layer4) and requests rejected before HTTP parsing are not counted (Notes say so).

### Cluster module
Concepts: this server is **Standalone** (default), **Primary** (has ≥1 node; becomes Standalone when the last is removed) or
**Node** (joined with a token; managed). The primary pushes configuration to nodes over their manager UI port; Caddy's
admin API stays on loopback everywhere. Shared Caddy storage (above) makes the nodes one Caddy certificate cluster.

Bundle version 2 when the configuration has a sign-in service or client certificates (older nodes would ignore them and serve the sites openly, so they must refuse it); otherwise 1.
Replicated (primary → node): SiteHost, StreamHost, AccessList, Certificate (+ PEM cert/key content; nodes store them as
Uploaded through ICertificateMaterialStore, keeping the Id), CaddySettings except `NodeLocalProperties` (secrets travel in
plain text inside the encrypted envelope and are re-protected by the node), BinarySettings.Plugins. The bundle revision is a
SHA-256 of its canonical JSON. A node whose installed plugins lack desired ones starts a binary install job (latest with
plugins) and applies after it finishes. Nodes keep serving with the last applied config when the primary is unreachable.

Security: join token `cpmj1.<base64url(json {v:1, primary: name, nodeId, secret: base64(32 random bytes)})>`, shown once
(admin can regenerate, which invalidates the previous secret). Primary stores the secret protected (ISecretProtector); the node
too. Every RPC is `POST /api/cluster/rpc` (anonymous at cookie level, header `X-CPM-Request: 1`) with body
`{ v:1, nodeId, ts (unix s), nonce (b64 12 bytes), ct (b64 AES-256-GCM ciphertext||tag) }`; key = HKDF-SHA256(secret,
salt "cpm-cluster-v1", info "aes-256-gcm"); AAD `cpm1|req|<nodeId>|<ts>|<nonce>`; plaintext `{ op, args }`. Response same
envelope with AAD `cpm1|resp|<nodeId>|<ts>|<nonce>|<requestNonce>`. Reject |now−ts| > 300 s, reused nonces (10 min cache),
unknown nodeId, decrypt failure → 401 problem (no detail), logged; not a node → 404. Ops: `hello`, `info`, `samples {since}`,
`traffic {query}`, `sync {bundle}` → `{ appliedRevision, apply: ApplyResult, warnings }`, `caddy.status`, `caddy.restart`,
`caddy.update {version?}` → JobInfo, `job {id}` → JobInfo, `leave`.
Node URL may be http or https; https with a self-signed certificate is accepted only when its SHA-256 certificate fingerprint
matches the one pinned when the node was added/first contacted (TOFU; shown in the UI; admin can re-pin).

Background (primary): heartbeat every 15 s per node (`hello` → info, latest sample, appliedRevision); on IConfigChangeFeed.Applied
(debounced 2 s) and whenever a node reports a stale revision → `sync`. 3 consecutive failures → Warning event
`server-offline:<nodeId>` (category "cluster", alertRule `serverOffline`), Recovered on success. Sync failure → Warning
`server-sync:<nodeId>` (alertRule `configFailure`) with Caddy's (scrubbed) error.
Node: when `IsManagedNode`, mutations of replicated resources answer `ApiResults.ManagedByPrimary` (409) — Config endpoints
(hosts, streams, access lists, certificates incl. upload/path/sync/replace, caddy settings except node-local fields,
caddyfile import/commit) and Platform `PUT /api/caddy/plugins`. Binary install/update, service start/stop, readiness, logs,
users and UI settings stay local.

Endpoints (all JSON; `{id}` = "local" or a node id):
| Method | Path | Role | Result |
|---|---|---|---|
| GET | /api/cluster | viewer | ClusterStatus |
| POST | /api/cluster/join | admin | `{ token }` → ClusterStatus (only when Standalone with no nodes; replaces replicated data on next sync; 409 otherwise) |
| POST | /api/cluster/leave | admin | → ClusterStatus (node → Standalone; keeps the last applied data, now editable) |
| GET | /api/servers | viewer | ServerSummary[] (local first) |
| GET | /api/servers/{id} | viewer | ServerSummary (fresh: node queried live with 5 s timeout, falls back to cached heartbeat data) |
| GET | /api/servers/{id}/samples?since=ISO | viewer | ResourceSample[] (proxied to the node) |
| GET | /api/servers/{id}/traffic?range=hour\|day\|week\|month&host= | viewer | TrafficReport |
| POST | /api/servers | admin | `{ name, url }` → `{ server: ServerSummary, joinToken, fingerprint? }` (Standalone becomes Primary; 409 on a node) |
| PUT | /api/servers/{id} | admin | `{ name, url, repin?: bool }` → ServerSummary |
| POST | /api/servers/{id}/token | admin | → `{ joinToken }` (new secret) |
| DELETE | /api/servers/{id} | admin | → 204 (best-effort `leave` RPC first) |
| POST | /api/servers/{id}/sync | operator | → ServerSummary (push now) |
| POST | /api/servers/{id}/caddy/restart | operator | → CaddyStatus |
| POST | /api/servers/{id}/caddy/update | admin | `{ version? }` → JobInfo (job of that server) |
| GET | /api/servers/{id}/jobs/{jobId} | viewer | JobInfo |
CLI: `CaddyManager.exe cluster join <token>`, `cluster leave`, `cluster status` (stop the service first, like reset-password).
Audit every mutation (objectType "server"/"cluster").

### Web UI
Nav: **Overview** gains **Servers** (`/servers`, `/servers/:id`) and **Traffic** (`/traffic?server=local`).
- Servers list: local + nodes; status, versions (manager / Caddy), CPU/memory mini bars, sync state; Add server dialog
  (name, URL → shows the join token once with copy button + CLI command); row actions (Sync now, Regenerate token, Remove).
- Server detail: header (name, status, host name, OS, manager/Caddy versions, uptime, IPs), live charts polled every 2 s
  (CPU, memory, network rx/tx, requests/s, Caddy CPU/memory, connections), disks, Caddy state + Restart/Update (roles), sync
  state (nodes), and the traffic section.
- Traffic: range tabs (1 h / 24 h / 7 d / 30 d), host filter, KPI tiles (requests, unique clients, data in/out, error rate,
  avg duration), time-series chart, top hosts, top clients, status codes. Hand-written SVG charts (no chart library).
- Dashboard: traffic KPI card (24 h) with sparkline + servers card.
- Settings > Caddy: ACME challenge section (default challenge, DNS provider picker from the catalog with typed fields, secret
  fields write-only, propagation/TTL/resolvers/override domain, "plugin not installed → Add plugin and install" flow using
  existing PUT /api/caddy/plugins + POST /api/caddy/binary/install + job dialog), traffic statistics toggle.
- Settings > Cluster (new tab): role/status, Join cluster (paste token) / Leave, shared storage form (backend radio,
  path/redis fields/custom JSON, plugin hints).
- Host editor TLS tab: ACME challenge select (Default / HTTP / DNS) shown when TLS = ACME; wildcard hint.
- Node mode: banner "Managed by <primary> — changes are made on the primary" and mutation controls of replicated resources
  disabled (read-only views).
- Notifications: "Server offline" alert toggle.

### Round 3b: DNS challenge delegation (CNAME) — removed
The guided CNAME delegation (`CaddySettings.DnsOverrideDomain`, `SiteHost.DnsDelegation` / `DnsOverrideDomain`,
`challenges.dns.override_domain`, `POST /api/dns/delegation-check` and its UI) was removed. Stored documents may still carry
the old fields; both serializers ignore them. A manual TXT flow is not offered because a DNS-01 TXT value changes with every
issuance and renewal; the set-once `dns-persist-01` challenge is to be added when Let's Encrypt offers it in production and
Caddy supports it.

### Round 3c: behaviour after the adversarial review (supersedes the sections above where they differ)
- **Providers**: 23 (Hetzner removed: only the retired dns.hetzner.com v1 module is buildable at caddyserver.com). RFC 2136 is
  for BIND/Knot/PowerDNS; Windows DNS accepts only GSS-TSIG → use the HTTP challenge or another DNS host. A selected provider plus
  `acmeIssuerJson.challenges.dns.provider` → 400 (`acmeIssuerJson`); stored legacy data: the generator drops the legacy provider
  from DNS policies with a warning. A provider whose module is missing from a known binary → 400 (`dnsProvider` /
  `acmeChallenge`) as soon as anything uses the DNS challenge. IP names always stay in the HTTP policy.
- **Storage**: Redis takes exactly one address (several would switch the plugin to Redis Cluster). The server option `logs`
  is merged (logger_names/skip_unmapped_hosts stay managed).
- **Static roots**: the generator answers 403 (and warns) for static roots on this server's protected folders (data folder,
  Caddy storage, certificate store, shared storage, program/Windows folders) — covers replicated hosts. PUT settings → 400 when
  a new storage folder or certificate store would sit inside an enabled static root.
- **Secret scrubbing**: `ISecretScrubber` (Config; raw, JSON-escaped, percent/query/form-encoded and hex forms of every configured
  or recently rotated secret, plus credential-like query parameters) is applied to /api/logs/caddy (filters must match the
  scrubbed line too), certificate alert details, and Caddy start/status errors.
- **Telemetry**: host key = the configured name of an enabled SiteHost the request's Host matches exactly, else the configured
  wildcard it matches (one label), else `"(other)"` (also for no Host). Own LiteDB file `db/telemetry.db` (not in backups);
  counters flushed ≤ 5 s, sketches/top clients ≤ 1 min with replay from the log after a restart; client hashes are
  HMAC-SHA256 with a per-install protected key (`db/telemetry.key`). `Enabled=false` with a note in Caddyfile mode too.
  `TrafficQuery.Host` accepts a configured name, a configured wildcard (a name under it resolves to the wildcard) or `(other)`.
- **Cluster**: `POST /api/servers/{id}/token` sends a `rekey` RPC under the old key and returns `RegenerateTokenResult`
  (`rotated` false = pending, retried on every contact; `ServerSummary.keyRotationPending`). Every request carries the primary's
  `primaryId`, pinned by the node at its first RPC after join (other ids → `primaryConflict`). A node may re-join its own primary
  (`POST /api/cluster/join` / CLI) with a new token; a token from another primary → 409 "Leave that cluster first". Envelopes
  signed before the node process started → 401; bodies > 64 MB → 413 (Kestrel limit raised for the RPC route); 30 rejected
  envelopes per minute per address → 429 with throttled logging. Node sync and bundle building run under `IConfigMutationLock`
  (committed state only). Bundle fields `certificates[].materialUnavailable` (node keeps its copy), `customAcmeRootPem`
  (written to `<DataDir>\caddy\cluster-acme-root.pem` on the node). Removing a server raises `server-removed:<nodeId>`; an
  unreachable removed node keeps trusting its key until `cluster leave` runs on it.
