# Host options

Proxy hosts, redirects, static sites and custom responses share one editor. This page covers the tabs they have in common, the row actions on the list pages, and what happens when you save. Viewers can open hosts read-only. Changing hosts needs the Operator or Admin role; custom Caddy routes need the Admin role.

## Editor tabs

The editor opens from the right when you select **Add …**, click a row, or choose **Edit** in the row menu.

| Tab | Proxy host | Redirect | Static site | Custom response |
|---|---|---|---|---|
| Details | yes | yes | yes | yes |
| TLS | yes | yes | yes | yes |
| Access | yes | yes | yes | yes |
| Headers | request and response | response | response | response |
| Locations | yes | no | no | no |
| Advanced | yes | yes | yes | yes |

The **Details** tab depends on the kind. See [Proxy hosts](proxy-hosts.md), [Redirects](redirects.md), [Static sites](static-sites.md) and [Custom responses](custom-responses.md).

- When you save, the editor checks every tab. A tab with problems shows the number of errors, and the editor opens the first tab that has one.
- **Cancel** or closing the editor with unsaved changes asks **Discard changes?**.
- Users without the Operator role see **View …** and a **Close** button only.

## Row actions

Each row on a list page has a **…** menu. Operators and admins see all actions; viewers see **View** only.

### Enable and disable

Use the **Status** switch or **Disable** / **Enable** in the menu. The change is applied to Caddy straight away.

- A disabled host keeps all its settings, but Caddy does not serve it.
- Enabling fails when another enabled host already uses one of the domain names.

### Duplicate

**Duplicate** opens a new host with every setting copied, except the domain names, which you enter again. The copy is enabled. If you are not an admin, custom Caddy routes are not copied.

### Delete

**Delete** asks for confirmation. The host is removed and Caddy stops serving its names. This cannot be undone.

## TLS tab

The TLS tab chooses the certificate and how HTTP and HTTPS behave.

![The TLS tab of the host editor with the certificate options, ACME challenge, Force HTTPS and HSTS](images/host-tls-tab.webp)

### Certificate

| Option | Description |
|---|---|
| Automatic (ACME) | The default. A public certificate from Let's Encrypt or ZeroSSL, obtained and renewed by Caddy. Needs public DNS, and ports 80/443 unless you use the DNS challenge. |
| Internal CA | A certificate from Caddy's own CA, for internal names. Distribute the root certificate to clients, for example with Group Policy. |
| Custom certificate | A certificate from the **Certificates** page. Choose it in **Certificate**. |
| None (HTTP only) | Plain HTTP on the HTTP port (80 by default). No encryption. Use it only on trusted networks. |

- With **Automatic (ACME)**, **ACME challenge** chooses how the CA checks that you control the names: **Default** (the challenge set in **Settings › Caddy**), **HTTP-01 / TLS-ALPN-01** or **DNS-01**. **DNS-01** is available once a DNS provider is set up. Wildcard names need DNS-01, because a public CA issues wildcards only over DNS. See [ACME](acme.md).
- With **Custom certificate**, the editor warns when the certificate does not cover every domain name, or has expired. See [Certificates](certificates.md).

### TLS options

**TLS options of this host** is collapsed, because few hosts need it. An empty field uses the value from **Settings › Caddy**.

| Field | Description |
|---|---|
| Oldest TLS version, Newest TLS version | **TLS 1.2** or **TLS 1.3**. |
| HTTP versions | **HTTP/2** and **HTTP/1.1**. |
| Key exchange groups, Cipher suites for TLS 1.2 | The accepted groups and suites. |
| Key type of the certificate | For ACME and Internal CA certificates. |
| Obtain certificates on demand | Requests a certificate at the first visit to a name. Needs a permission URL. See [On-demand certificates](caddy-options.md#on-demand-certificates). |

When hosts have different TLS options, turn on **Require the same name in TLS and HTTP**. See [More Caddy options](caddy-options.md#tls).

### Client certificates

**Client certificates** is collapsed and off by default. With it, visitors identify themselves with a certificate that is
installed on their device (mutual TLS).

| Certificate of the visitor | Who gets in |
|---|---|
| Not asked for | Everybody. |
| Required | Only visitors with a trusted certificate. Others cannot open a connection. |
| Optional | Everybody, but a certificate that is not trusted is refused. Use it with an access list. See [Login options](access-lists.md#login-options). |
| Any certificate, Ask only | Not a protection: Caddy does not check who issued the certificate. |

Choose what to trust with **Required** and **Optional**:

| Field | Description |
|---|---|
| Trusted CA (PEM) | The CA that issues your visitors' certificates. Every certificate of this CA gets in, so do not use a public CA. |
| Trusted CA from Certificates | A CA certificate from the **Certificates** page. The certificate of a site is refused. |
| Trust Caddy's internal CA | Accepts certificates of the internal CA, including those of the sites on this server. Each server of a cluster has its own internal CA unless they share storage. |
| Accept only these certificates (PEM) | Lets in single certificates. Together with a CA, both must fit. Alone, the certificates may be self-signed. |
| Headers for the site | Tell the site who the visitor is, for example the subject in `X-Client-Subject`. The same headers sent by a visitor are removed. |

- Caddy does not check whether a certificate was revoked. Remove a lost certificate from the pinned ones, or replace the CA.
- If the trusted certificates are missing or cannot be read, every request gets `403`.
- Plain HTTP has no client certificates. With **Required** and **Force HTTPS** off, requests over HTTP get `403`.
- As soon as a host uses client certificates, **Require the same name in TLS and HTTP** is always on for all hosts, so that
  nobody can reach the host through a connection to another one. Hosts that are opened by IP address then answer `421`.
- A host with its own entry does not take over the setting of a wildcard host such as `*.example.com`.

### Force HTTPS

**Force HTTPS** is on by default. Caddy answers `http://` requests with a permanent redirect (308) to `https://` on the same name and path. The redirect uses the **Public HTTPS port** from **Settings › Caddy** when it is set, otherwise the HTTPS port; port 443 is left out of the address.

When **Force HTTPS** is off, the site is served over both HTTP and HTTPS. It is not available with **None (HTTP only)**.

### HSTS

**HSTS** is off by default. When on, HTTPS responses carry a `Strict-Transport-Security` header that tells browsers to use only HTTPS for this name.

| Field | Default | Description |
|---|---|---|
| Max age (seconds) | `31536000` | How long browsers remember the rule. `31536000` is one year. |
| Include subdomains | off | Applies the rule to every subdomain too. |

> [!WARNING]
> Browsers keep the HSTS rule for the whole max age, even if you turn it off. Turn it on only when HTTPS works for the name (and, with **Include subdomains**, for every subdomain).

The header is not sent over plain HTTP. It replaces any `Strict-Transport-Security` header from the **Headers** tab.

### HTTP/3

HTTP/3 is a global setting in **Settings › Caddy**. The TLS tab shows whether it is on. See [Caddy settings](caddy-settings.md).

## Access tab

![The Access tab of the host editor with the access list and Block common exploits](images/host-access-tab.webp)

### Access list

**Access list** restricts who can reach the host, by IP address, user name and password, or a [sign-in service](sign-in-services.md). The default is **Public — no restriction**. Below the list the editor summarises the chosen list, for example "2 IP rules, 1 user, IP rules OR login". Manage lists on the [Access lists](access-lists.md) page.

A list that a host uses cannot be deleted. If a host ever refers to a list that no longer exists, it answers every request with `403` until you choose another list. It is never served openly by mistake.

### Block common exploits

**Block common exploits** is off by default. When on, Caddy answers `403` to typical attack probes before they reach your site:

- paths with `..` traversal (also encoded), and requests for `/.git`, `/.svn`, `/.hg`, `/.env`, `/etc/passwd`, `/proc/self/environ` or `/wp-config.php`;
- query strings with SQL injection patterns (`union … select`, `concat(`), script tags, `base64_encode(` or `base64_decode(`, remote file inclusion (`=http://`), `../`, and a few known exploit parameters (`globals`, `_request`, `mosconfig_`);
- User-Agent headers of common scanners: sqlmap, nikto, masscan, wpscan, acunetix, netsparker, zgrab, dirbuster, havij, nessus and openvas.

The rules are chosen so that ordinary applications keep working (for example `?next=/path` is allowed). They are a basic filter, not a web application firewall.

## Headers tab

The **Headers** tab adds, replaces or removes HTTP headers.

- **Request headers** (proxy hosts only) are sent to the upstream. Caddy placeholders are allowed, for example `{http.request.remote.host}`.
- **Response headers** (all kinds) are sent to clients, for example security headers or removing `Server`. Caddy placeholders are allowed, for example `{time.now.rfc3339}` for the current time such as `2026-11-04T09:43:25Z` (Caddy `v2.11.8` or later). They also apply to error responses, such as `401`, `502`, `503` and `404`, and they also act on headers sent by the upstream.
- Only admins can add the placeholders `{file.…}` and `{env.…}` to a header or another text of a host, because they show files and variables of the server. Operators can use `{env.…}` in the path of a location or access log level, without wildcards. When a proxy host has such a placeholder, only admins can change where its requests go.

| Field | Description |
|---|---|
| Action | **Set** replaces the header, **Add** adds another value, **Delete** removes it. |
| Name | The header name. Letters, digits and the symbols allowed in HTTP header names. `*` is not allowed. |
| Value | The value. Not used with **Delete**. Line breaks are not allowed. |

- Rows are applied from top to bottom. For example, **Delete** `X-Test` followed by **Add** `X-Test` gives one `X-Test` header with the new value, and **Set** then **Add** on the same name sends one header with both values separated by a comma.
- Caddy drops request headers from clients whose names contain an underscore or a dot, such as `SM_USER` or `X.Trace`, unless they are listed in **Request headers to keep** under [Settings › Caddy](caddy-settings.md#request-headers-to-keep). Headers you set here are still sent, even with such names.
- Caddy adds `X-Forwarded-For`, `X-Forwarded-Proto` and `X-Forwarded-Host` for the upstream itself.
- If the host's access list has users and does not pass credentials to the upstream, the `Authorization` header is removed before the request reaches the upstream.

## Locations tab

The **Locations** tab (proxy hosts only) sends part of a host's requests to different upstreams, for example `/api` to an API backend. A location matches either a path prefix or a URL pattern.

![The Locations tab of the host editor with a path prefix location and a URL pattern location](images/host-locations-tab.webp)

1. Select **Add location**.
2. Leave **Match by** on **Path prefix** and enter the prefix, for example `/api`. Or choose **URL pattern** and enter a pattern, for example `/books/:id`.
3. Enter the upstreams for this location.
4. Optionally turn on **Strip path prefix** (path prefix only), **Ignore case** (URL pattern only) or **Skip upstream certificate verification**.

| Field | Default | Description |
|---|---|---|
| Match by | Path prefix | **Path prefix** or **URL pattern**. |
| Path prefix | `/` | Required. Must start with `/`, be unique on the host, and contain no `*` or spaces. A trailing `/` is ignored. Caddy placeholders such as `{env.API_PREFIX}` are allowed with Caddy `v2.11.9` or later. |
| URL pattern | empty | Required for **URL pattern**. See [URL patterns](#url-patterns). |
| Ignore case | off | Shown for **URL pattern**. Matches `/Books/1` as well as `/books/1`. |
| Upstreams | one `http` upstream on port 80 | Same rules as the host's upstreams. All must use the same scheme. A **Weight** column appears when the host uses **Weighted round robin**. |
| Strip path prefix | off | Shown for **Path prefix**. Removes the prefix before forwarding: `/api/users` reaches the upstream as `/users`. |
| Skip upstream certificate verification | off | Shown for `https` upstreams. Same as on the **Details** tab. |

- A location `/api` matches `/api` and everything below `/api/`, but not `/apiv2`. Upper and lower case do not matter for a path prefix.
- Locations are checked before the host's default upstreams: first the URL pattern locations in the order listed, then the path prefixes, longest first. A location `/` matches every request, so the default upstreams are never used.
- Locations use the host's load balancing, retries, **Host header sent to upstream**, request headers and NTLM setting.
- Below the upstreams, each location has its own groups of connection options, for example timeouts, a trusted CA or a rewrite. The host's do not apply to it. See [Advanced upstream options](proxy-hosts.md#advanced-upstream-options).
- Locations have no health checks.

### URL patterns

A URL pattern uses the URLPattern syntax that browsers use (https://urlpattern.spec.whatwg.org/). It needs Caddy `v2.11.6` or later; an older Caddy rejects the configuration when you save.

| Pattern | Matches |
|---|---|
| `/books/:id` | `/books/42`, but not `/books` or `/books/42/pages`. `:id` stands for one path segment. |
| `/files/*` | Everything below `/files/`. |
| `/api/:version/users/*` | `/api/v2/users/7/orders`. |
| `https://shop.example.com/cart/*` | The same as `/cart/*`, but only over HTTPS and for that host name. |

- A pattern that starts with `/` applies to every domain of the host. A pattern with a scheme and a host name applies to that scheme and name only.
- The pattern may not contain spaces. It must be unique on the host.
- A pattern is case-sensitive unless **Ignore case** is on.
- The request reaches the upstream with its path unchanged.
- If Caddy cannot read the pattern, the change is not saved and Caddy's error is shown.

## Advanced tab

![The Advanced tab of the host editor with the access log switch, log level rules, the idle timeouts, custom Caddy routes and notes](images/host-advanced-tab.webp)

### Access log

**Access log** is off by default. When on, Caddy writes each request for this host as JSON to `logs\access\<first domain>.log` in the Caddy Proxy Manager data folder. A wildcard name is written as `wildcard`, for example `wildcard.example.com.log`. Files roll over at 20 MB and the last 10 are kept. To also start a new file after a number of days, or to hide cookie values, see [Caddy settings](caddy-settings.md#access-logs). View them on the [Logs](logs.md) page.

### Log level by path

With **Access log** on, **Log level by path** sets the level of the log entries for requests whose path matches. Caddy writes requests at `info`, and responses with a `5xx` status at `error`. A rule replaces that level, whatever the status.

| Level | Effect |
|---|---|
| Debug (not logged) | The request is left out of the access log, for example a load balancer's health check. |
| Info | Written as `info`, also for `5xx` responses. |
| Warning | Written as `warn`, for example requests to an admin area, so that a log collector can pick them out. |
| Error | Written as `error`. |

- A path is matched like a Caddy path matcher, and letter case is ignored: `/healthz` matches only that path, `/api/*` everything below `/api`, `*.php` paths that end in `.php`, and `*` every request. A path starts with `/` or `*` and has no spaces.
- The first rule that matches wins. Put specific paths before general ones, for example `/api/private/*` before `/api/*`.
- The rules see the path the client sent, before **Strip path prefix** or other rewrites.
- A path can contain Caddy placeholders, for example `/{env.HEALTH_PATH}` for a system environment variable, as Caddy read it when it started. The placeholder is replaced first, and the result is compared without regard to letter case. Placeholders need Caddy `v2.11.9` or later; with an older Caddy, saving shows a warning.
- [Traffic statistics](traffic-statistics.md) count every request, including those left out with **Debug**.
- Up to 50 rules per host. Each path may appear only once.
- The rules need Caddy `v2.11.8` or later. With an older Caddy they are not applied, and saving shows a warning.

### Extra log fields

With the access log on, **Extra log fields** adds fields to every line of this host's access log. A field has a name (letters, digits, `_`, `-` and `.`) and a value of at most 500 characters: a text, or a Caddy placeholder such as `{http.request.uuid}` or `{http.request.header.X-Request-Id}`. Placeholders for passwords, cookies, files and environment variables are refused, because they would write secrets to the log. A host can have 20 fields.

### Idle timeouts

The section **Idle timeouts and transfer limits** gives a host its own limits, for example a longer upload timeout for a backup target, or a shorter one for a public API.

| Field | Default | Description |
|---|---|---|
| Upload idle timeout (seconds) | empty | How long a request body may stop arriving before Caddy aborts the request. `1` to `3600`. |
| Download idle timeout (seconds) | empty | How long a client may stop reading a response before Caddy aborts it. `1` to `3600`. |
| Minimum upload rate (bytes/s) | empty | An upload that is slower than this on average is aborted. `0` means no minimum for this host. |
| Minimum download rate (bytes/s) | empty | A response that the client reads slower than this on average is aborted. `0` means no minimum for this host. |
| Largest write (KiB) | empty | How much Caddy sends to a client in one go. `1` to `16384`. |
| Largest request body (KiB) | empty | See [Largest request body](#largest-request-body). |

- An empty field uses the value from **Settings › Caddy › Request limits and headers**, which is 60 seconds for the timeouts, no minimum rate and 64 KiB unless you changed it. The field shows that value in grey. See [Caddy settings](caddy-settings.md#idle-timeouts).
- A value here replaces the global one for this host. It can be lower or higher.
- The fields need Caddy `v2.11.6` or later, except **Largest request body (KiB)**. With an older Caddy they are not applied, and saving shows a warning.

### Largest request body

**Largest request body (KiB)** refuses larger uploads with `413 Request Entity Too Large`, before they reach the backend. `10240` is 10 MB. `0` means no limit for this host. An empty field uses the value from **Settings › Caddy › Request limits and headers**, which is no limit unless you changed it.

### Rewrites and redirects

Rules that change or answer some of the host's requests. Each rule has conditions and an action. **The first rule whose conditions all match is used**, so put special rules above general ones with the arrows. A host can have 100 rules.

| Condition | Matches |
|---|---|
| Paths | `/old` exactly, `/old/*` everything below, `*.asp` paths that end like this. One of several must match. Empty: every path. |
| Path as a regular expression | For example `^/blog/([0-9]+)/(.*)$`. The groups can be used in the action as `{http.regexp.rule.1}`, `{http.regexp.rule.2}` and so on. |
| Methods | For example only `POST`. |
| Request headers | One `name = value` per line. `*` alone means any value; `bot*`, `*bot` and `*bot*` match a part. |
| Query parameters | One `name = value` per line. `*` alone means any value. |

| Action | What happens |
|---|---|
| Redirect the visitor | Sends the browser to a URL or to a path of this host. `{http.request.uri}` stands for the requested path and query. |
| Rewrite inside the server | Changes the address before the request goes on to the locations, the backend, the files or PHP. The visitor does not see it. |
| Answer directly | Sends a status (`403` when empty) and an optional plain text. |

A rewrite sets a new address, or makes the changes under **Changes to the address**: remove text from the beginning or the end of the path, and set or remove query parameters. Two buttons add more:

| Button | What it adds |
|---|---|
| Add replacement | Replaces a text in the path and the query, or a regular expression in the path (`$1` stands for the first group). **Only the first** limits how many times a text is replaced, counted in the path and in the query separately. |
| Add query change | **Add a value** keeps the values the parameter already has. **Rename a parameter** moves its values to the new name. **Replace in the value** replaces a text or a regular expression; `*` as the parameter means every parameter. |

Caddy makes the changes in this order: new address, beginning, end, texts, regular expressions, then the query: rename, set, add, replace, remove. Changes of the same kind run in the order of the list, each on the result of the one before.

- `/index.php?page={http.regexp.rule.1}` replaces the path and the query. `/new` keeps the query. `?lang=en` keeps the path.
- Caddy's regular expressions have no look-ahead or look-behind.
- The placeholders `{file.…}` and `{env.…}` are refused, because they could show files and variables of the server.

### Error pages

Your own pages instead of Caddy's empty error answers. The first page whose status matches is used; the pages of the host come before the ones for all hosts under **Settings › Caddy › More Caddy options**.

| Field | Description |
|---|---|
| Errors | `404`, several such as `502, 503`, or `4xx` and `5xx` for all of them. |
| Show | Text entered here, a file, or another address (redirect). |
| Content, Content type | The page. `{http.error.status_code}` stands for the error code. |
| File | An absolute path. Only this one file is sent, so embed its images and styles. The folder must be one that [may be served](static-sites.md#folders-you-can-use), and only admins can enter a network share. A script file is refused. |
| Answer with another status | Empty keeps the status of the error. |

The pages are shown for errors that Caddy finds itself: a missing or hidden file, a backend that is down, a status that every [retry](proxy-hosts.md) ended with, a request that is too large, and a refusal by an access list or by **Block common exploits**. Turn on **Also for errors the application sends** to replace error answers of the backend or PHP as well. This includes the answers of an API, so leave it off for hosts whose clients read the error text.

If the file or its folder cannot be used on a server, for example on a cluster node, the page is left out there and saving shows a warning.

### Compression options

With **Compression** on, the group **Compression options** on the **Details** tab changes how responses are compressed.

| Field | Default | Description |
|---|---|---|
| Formats | both | Zstandard, gzip or both. |
| gzip level | `5` | `1` is fastest, `9` is smallest. |
| Zstandard level | default | Fastest, default, better or best. |
| Smallest response to compress (bytes) | `512` | Smaller responses are sent as they are. |
| Zstandard checksum | on | Off saves 4 bytes per response. Needs Caddy `v2.11.4` or later. |
| Content types to compress | text formats | Your list replaces Caddy's list. `application/*` matches all types that start like this. |

### Custom Caddy routes

**Routes (JSON array)** holds raw Caddy JSON: an array of route objects that Caddy runs for this host. **Format** tidies the JSON.

> [!IMPORTANT]
> Only admins can add or change custom routes, because they can do anything Caddy can do and skip the manager's own checks. Other roles see them read-only, with secret values such as passwords and tokens shown as `***`.

- The routes run after the access list, **Block common exploits**, the response headers, compression and the rewrites, and before the host's own handler (proxy, redirect, files or fixed response). A route that answers the request ends it.
- Invalid routes make Caddy reject the whole configuration. The change is then not saved. See [When Caddy rejects the configuration](#when-caddy-rejects-the-configuration).
- Since Caddy `v2.11.6`, the `request_body` handler no longer has `read_timeout` and `write_timeout`. Saving routes that set them is refused. Use the host's [idle timeouts](#idle-timeouts), or a `timeouts` handler in the route.
- Some handlers of Caddy have no field in the console, because they only do something together with other custom routes: `map`, `vars` (set a value that a later route reads) and `invoke` (runs a named route).
- To serve files first and pass the rest to the host's backend, use a `file_server` with `"pass_thru": true` and a `"root"` in a route.
- A `reverse_proxy` in the routes may not target the Caddy admin API on this server.
- Caddy drops client request headers whose names contain an underscore or a dot, so a route that matches such a header never matches. Saving shows a warning, unless the header is listed in **Request headers to keep** under [Settings › Caddy](caddy-settings.md#request-headers-to-keep).

Example: answer `/health` with `ok`.

```json
[
  {
    "match": [{ "path": ["/health"] }],
    "handle": [{ "handler": "static_response", "status_code": 200, "body": "ok" }]
  }
]
```

Caddy's JSON reference: https://caddyserver.com/docs/json/apps/http/servers/routes/

### Notes

**Notes** is free text for your team. It is not used in the configuration and is included in the list page search.

## Order of processing

For each request to a host, Caddy runs these steps in order:

1. Access log (if on), with its log level rules.
2. Client certificate, if one is required.
3. Access list, with its sign-in service, then the largest request body.
4. Block common exploits.
5. Response headers and HSTS.
6. Compression.
7. Rewrites and redirects: the first rule that matches.
8. Custom Caddy routes.
9. The host's handler: proxy (locations first), redirect, static files and PHP, or fixed response.

An error at any step ends the request and shows the [error page](#error-pages), if there is one for its status.

On plain HTTP with **Force HTTPS** on, Caddy only sends the redirect to HTTPS.

## Saving and applying changes

Every save, delete, enable and disable is applied to Caddy straight away:

1. The manager saves the change.
2. It builds the complete Caddy configuration from all hosts, streams and settings.
3. It loads the configuration into the running Caddy.
4. If Caddy rejects it, the manager undoes the change.

Only one change is applied at a time. What you see:

| Message | Meaning |
|---|---|
| **Saved and applied** (or **… created and applied**, **Deleted and applied**) | Caddy runs the new configuration. |
| **… with warnings** | Caddy runs the new configuration, but the manager skipped or adjusted something. Read the list, for example a missing plugin or an ignored upstream. |
| **Saved — Caddy is not running** | The change is saved and written to disk. When the Caddy program is installed, the configuration was validated first. It takes effect when Caddy starts. |
| **Please correct the highlighted fields** | The manager refused the change. The fields show why. |

If Caddyfile mode is active, changes to hosts are saved but not used until you switch back to managed mode. The message says so. See [Configuration](configuration.md).

### When Caddy rejects the configuration

A dialog **Caddy rejected the configuration** shows Caddy's error. The change was not saved, and the previous configuration is still active. Fix the setting named in the error and save again. A failed apply also creates an event. See [Events](events.md).

### Revisions

Every apply, successful or not, is recorded as a revision with the time, the reason (for example "Host created: app.example.com"), the user and the result. The manager keeps the last 100 revisions; **Caddy › Configuration** lists the 50 newest. See [Configuration](configuration.md).

## Related

- [Proxy hosts](proxy-hosts.md)
- [Certificates](certificates.md)
- [ACME](acme.md)
- [Access lists](access-lists.md)
- [Configuration](configuration.md)
- [Caddy settings](caddy-settings.md#unknown-hosts)
