# Proxy hosts

A proxy host forwards requests for one or more domain names to one or more backend servers (upstreams), for example `app.example.com` to `http://10.0.0.20:8080`. Viewers can open proxy hosts read-only. Creating, changing, enabling, disabling and deleting them needs the Operator or Admin role.

## The Proxy Hosts page

Open **Sites › Proxy Hosts**. The page lists every proxy host, sorted by its first domain name.

![The Proxy Hosts page listing hosts with their status, domains, upstream, TLS and access list](images/proxy-hosts-list.webp)

| Column | What it shows |
|---|---|
| Status | A switch and **Enabled** or **Disabled**. Operators and admins can switch the host on or off here. |
| Domains | The first two domain names, then **+N more** (hover to see the rest). |
| Upstream | The first upstream as a URL, **+N** when there are more, and a **N locations** badge when the host has locations. **No upstream** when none is set. |
| TLS | **ACME** (or **ACME · DNS** when the host uses the DNS challenge), **Internal**, **Custom:** and the certificate name, or **HTTP only**. |
| Access | The access list name, or **Public**. |

- Use the search box (**Search domains, targets, notes…**) to filter by domain, notes or upstream (`host:port`). Upstreams of locations are not searched.
- Click a row to open the host. Users without the Operator role see it as **View proxy host** and cannot change anything.
- The **…** menu on each row has **Edit** (or **View**), **Disable** or **Enable**, **Duplicate** and **Delete**. See [Row actions](host-options.md#row-actions).
- The page has no bulk actions. Change hosts one at a time.

> [!NOTE]
> On a managed cluster node the page shows **Read-only on this node**. Make changes on the cluster primary. See [Cluster](cluster.md).

## Add a proxy host

1. Open **Sites › Proxy Hosts** and select **Add proxy host**.
2. On the **Details** tab, type each domain name in **Domain names** and press Enter after each one.
3. Under **Upstream servers**, choose the **Scheme**, and enter the **Host or IP** and **Port** of the backend. You can paste a URL such as `https://10.0.0.5:8443` into the host field to fill all three columns.
4. Select **Add upstream** to add more backends, if you have them.
5. Check the **TLS** tab. The default is **Automatic (ACME)**, which needs public DNS and reachable ports. See [TLS tab](host-options.md#tls-tab).
6. Select **Create**.

The manager saves the host, builds the new Caddy configuration and loads it into Caddy. A message confirms **Proxy host created and applied**. If Caddy rejects the configuration, nothing is saved. See [Saving and applying changes](host-options.md#saving-and-applying-changes).

## Domain names

**Domain names** is required on every host kind.

- Enter host names such as `app.example.com`, a wildcard such as `*.example.com`, or an IP address. A pasted `https://` prefix and any path are removed, and names are stored in lower case.
- A wildcard covers exactly one extra label: `*.example.com` matches `app.example.com` but not `example.com` or `a.b.example.com`.
- Exact names always win over wildcards. If `app.example.com` is on one host and `*.example.com` on another, requests for `app.example.com` go to the first host.
- A domain can belong to only one enabled host. Saving or enabling a host whose domain is already used by another enabled host fails with a message naming that host. Disabled hosts may share domains.
- Public certificates for wildcard names need the DNS challenge. See [ACME](acme.md).

The **Enabled** switch (on by default) controls whether Caddy serves the host. A disabled host keeps its settings but is left out of the Caddy configuration.

## Upstream servers

Requests are forwarded to the upstreams listed here.

![The Details tab of a proxy host with two upstream servers and load balancing](images/proxy-host-details.webp)

| Field | Default | Description |
|---|---|---|
| Scheme | `http` | `http` or `https`. Switching the scheme changes port `80` to `443` and back. |
| Host or IP | empty | Host name or IP address of the backend, without scheme or port. |
| Port | `80` | 1–65535. |

- Add at least one upstream, unless the host uses [upstreams from DNS](#upstreams-from-dns).
- All upstreams of a host must use the same scheme. Caddy uses one connection type per proxy.
- Caddy handles WebSocket connections automatically. There is no setting for it.
- Caddy adds the `X-Forwarded-For`, `X-Forwarded-Proto` and `X-Forwarded-Host` headers for the backend.

### Upstreams that are not allowed

To protect the server, some targets on this server are refused. "This server" means `localhost`, loopback addresses, any address of a local network adapter, and the server's own host name.

- Nobody can proxy to the Caddy admin API port on this server (`2019` by default). Anyone who reached the site could reconfigure Caddy.
- Operators cannot proxy to the ports of the manager web UI on this server. Admins can, for example to publish the management UI through Caddy. See [Management UI](management-ui.md).

### Load balancing

**Load balancing** appears when a host has more than one upstream, or uses upstreams from DNS.

| Option | Behaviour |
|---|---|
| Round robin | Each request goes to the next upstream in turn. This is the default. |
| Least connections | The upstream with the fewest open requests. |
| Random | A random upstream. |
| First available (failover) | Always the first upstream that is available. |
| Client IP hash (sticky) | The same client IP always reaches the same upstream. Behind a load balancer, set trusted proxies in [Caddy settings](caddy-settings.md) so the real client IP is used. |
| Cookie (sticky) | A cookie keeps each client on the same upstream. |
| URI hash | The same request path always reaches the same upstream. |
| Weighted round robin | Each upstream gets a share of the requests. A **Weight** column appears in the upstream list: with weights `1` and `3`, the second upstream gets three of four requests. Empty means `1`, `0` means no requests. |
| Least busy of a few random ones | Caddy picks some upstreams at random (**Upstreams to compare**, 2 by default) and uses the one with the fewest open requests. |
| Request header (sticky) | Requests with the same value of the header in **Request header** reach the same upstream. |
| Query parameter (sticky) | The same with the parameter in **Query parameter**. |

The sticky options have fields of their own:

- **Cookie name** (default `lb`) and **Cookie lifetime (seconds)** (default: until the browser closes) for the cookie.
- **Cookie secret** for the cookie. The cookie holds a hash of the upstream's address. With a secret, visitors cannot work out the address from it, or pick another upstream. The secret is stored encrypted and never shown again. Leave the field empty to keep it, or turn on **Remove the stored secret**. A duplicated host does not get it. After a change every visitor is assigned to an upstream anew.
- **Without the cookie**, **Without the header** or **Without the parameter**: how requests are spread that do not carry it. The default is random.

With more than one upstream, Caddy retries a request that cannot reach a backend on another upstream for up to 5 seconds. See [Retries](#retries) to change that.

Caddy does not mark an upstream as down because requests to it failed, unless you turn on the [passive health check](#passive-health-check). With **First available (failover)**, **URI hash** or one of the sticky options, a backend that is down keeps receiving its share of requests unless one of the health checks is on. Saving such a host shows a warning.

### Skip upstream certificate verification

This switch appears when an upstream uses `https`. Use it only for internal backends with self-signed certificates: traffic stays encrypted, but Caddy does not check the backend's certificate.

When the switch is on and **Host header sent to upstream** is **Keep client Host**, Caddy also sends the requested domain as the TLS server name (SNI). This helps IIS SNI bindings and name-based virtual hosts. Each domain then gets its own upstream connections. Wildcard domains send no server name to an IP upstream.

### Upstream uses Windows authentication (NTLM)

Turn this on for IIS, SharePoint, SSRS or Exchange sites that use Integrated Windows Authentication. Caddy keeps each client on its own upstream connection so the NTLM/Negotiate handshake succeeds.

- It needs the Caddy plugin `github.com/caddyserver/ntlm-transport`. The switch shows **Plugin not installed** when the installed Caddy does not include it. Add it on [Plugins](plugins.md) and select **Save & install**.
- Without the plugin, the host is still saved and applied, but Caddy uses a normal connection and Windows logins fail. The save shows a warning.
- You cannot combine NTLM with an access list that has users (basic authentication). Both use the `Authorization` header. Use an access list with IP rules only.

### Host header sent to upstream

| Option | Header the backend receives |
|---|---|
| Keep client Host | The domain the client requested. This is the default, also for `https` upstreams. |
| Upstream host:port | The upstream's address, for example `10.0.0.20:8080`. |
| Custom | The value you type, for example `intranet.corp.local`. Caddy placeholders are allowed. An empty value means **Keep client Host**. |

## Active health check

Turn on **Enable health checks** to let Caddy request a path on each upstream on a schedule.

| Field | Default | Description |
|---|---|---|
| Path | `/` | Path Caddy requests. Must start with `/`. |
| Expected status | `0` | `0` = any 2xx, `1`–`5` = any status of that class (`3` = any redirect), or an exact code 100–599. A redirect counts as a failure unless you allow it here. |
| Interval (seconds) | `30` | Time between checks, 1–86400. |
| Timeout (seconds) | `5` | How long Caddy waits for an answer, 1–3600. |

- One failed check marks the upstream unhealthy, and one passed check marks it healthy again, unless you set other numbers under **More check options**.
- An unhealthy upstream gets no traffic. When every upstream is unhealthy, the host answers `503`. With a single upstream, the host answers `503` while its check fails, so choose a path that answers reliably.
- The check sends the host's first exact (non-wildcard) domain as the `Host` header, or your **Custom** value, so backends that route by host name answer it. With **Upstream host:port**, or a custom value that contains a placeholder, it sends the upstream's address. A `Host` entry under **More check options** replaces it.
- The check applies to the default upstreams only, not to locations.
- Without an active or passive check an upstream is not monitored, whatever the number of upstreams, and never raises an *Upstream unhealthy* alert. See [Notifications](notifications.md).

### More check options

Open **More check options** to change how the check works. All fields are optional.

| Field | Default | Description |
|---|---|---|
| Method | `GET` | HTTP method of the check. |
| Port | the upstream's port | For backends that report their state on another port. Ports of the Caddy admin API on this server are refused. |
| Failed checks before “down” | `1` | Checks in a row that must fail before the upstream is taken out, 1–100. |
| Passed checks before “up” | `1` | Checks in a row that must pass before it is used again, 1–100. |
| Expected text (regular expression) | none | The response body must match this expression (Go syntax), for example `status: (ok\|ready)`. |
| Read at most (KiB) | no limit | Only this much of the response is read, and compared with the expected text. |
| Request headers | none | Headers of the check. Every signed-in user of the console can read their values. |
| Request body | none | Sent with the check, up to 10,000 characters. |
| Follow redirects | off | Judges the page a redirect leads to. The request still goes to the same upstream. |

## Advanced upstream options

The groups under **Advanced upstream options** on the **Details** tab are collapsed. Each shows how many of its fields are set. Empty fields use Caddy's defaults, so leave them alone unless a backend needs them.

The options apply to the host's own upstreams. A [location](host-options.md#locations-tab) has the same groups for its upstreams, from **Connection** to **Upstreams from DNS**, and does not take over the host's. Load balancing and retries apply to locations as well.

![The advanced upstream options of a proxy host, with the groups Connection and Forward proxy open](images/proxy-host-upstream-options.webp)

### Retries

| Field | Default | Description |
|---|---|---|
| Try for (seconds) | `5` with several upstreams, otherwise no retries | How long Caddy looks for an upstream that answers, 0–600. With `0` and no number of retries, nothing is retried. |
| Most retries | no limit | Most retries per request, 0–100. |
| Wait between tries (ms) | `250` | Pause before the next attempt. |
| Also retry these methods after a broken connection | none | `HEAD`, `OPTIONS`, `PUT` and `DELETE`. `GET` is always retried, and so is every request that never reached an upstream. |
| Also retry on these status codes | none | `429` and `500`–`599`. Applies to `GET` and the methods you selected. Needs Caddy `v2.11.3` or later. |

- `POST` and `PATCH` cannot be selected. The backend may already have carried out the request when the connection broke, for example placed an order.
- A request with a body can only be sent again when all of it fits into the **Request buffer** (see [Streaming and buffers](#streaming-and-buffers)).
- When every attempt ends with one of the chosen status codes, the client gets that code from Caddy, not the backend's error page: with your own [error page](host-options.md#error-pages) if the host has one, otherwise empty.

### Passive health check

With **Count failed requests** on, Caddy takes an upstream out of rotation after ordinary requests to it failed. It is off by default.

> [!WARNING]
> Visitors can trigger this check. A request that makes a healthy backend drop the connection counts as a failure of that backend, and of the next one when it is retried. Someone who repeats such a request can take every upstream out, and the host answers `503` until the failures are forgotten. Prefer the active health check.
>
> An upload that does not state its length and turns out larger than **Largest request body** counts as a failure as well, because Caddy cuts it off on its way to the backend.

| Field | Default | Description |
|---|---|---|
| Failures before “down” | `3` | Failures within the time below. The lower the number, the easier it is to trigger. |
| Forget a failure after (seconds) | `30` | How long a failure counts, 1–86400. |
| Status codes that count as failures | none | Codes such as `503`, or `5` for any 5xx. Without an entry only broken connections count. |
| Slower than this is a failure (ms) | off | Counts responses that take longer to start. |
| Most open requests per upstream | no limit | An upstream with this many open requests gets no more until some finish. |

- While the check is on, a request is retried at most once, unless you set **Most retries**. That keeps a single request from using up the failures of every upstream.
- The check applies to the host's own upstreams, not to locations.

### Connection

| Field | Default | Description |
|---|---|---|
| HTTP version | Automatic | HTTP/1.1, and HTTP/2 for `https` upstreams that offer it. **HTTP/2 without TLS (h2c)** needs `http` upstreams that speak only HTTP/2, for example gRPC services. **HTTP/3 only** needs `https` and is experimental in Caddy. |
| PROXY protocol | Off | Sends the client's address before the request, as version 1 or 2. The upstream must expect it. It cannot be combined with the active health check, which would always fail, or with a forward proxy. |
| Connect timeout (seconds) | `3` | How long connecting may take. |
| Response timeout (seconds) | none | How long the upstream may take to start its answer. The client then gets `504`. |
| Read timeout (seconds) | none | Longest pause while the upstream sends. It also cuts quiet WebSockets and event streams. |
| Write timeout (seconds) | none | Longest pause while Caddy sends to the upstream. |
| Most connections per upstream | no limit | Further requests wait until a connection is free. |
| Idle connections kept per upstream | `32` | Connections kept for the next requests. |
| Idle connections kept in total | no limit | The same for all upstreams together. |
| Close idle connections after (seconds) | `120` | Set it below the idle timeout of the upstream if requests sometimes fail with `502` after a quiet time. |
| TCP probe every (seconds) | `30` | Keeps firewalls from forgetting quiet connections. `-1` turns the probes off. |
| Wait for “100 Continue” (seconds) | do not wait | Only for requests with the header `Expect: 100-continue`. Caddy then sends the body when the upstream accepts the request, or after this time. |
| Head start of IPv6 (ms) | `300` | For names with IPv6 and IPv4 addresses: how long Caddy waits for IPv6 before it also tries IPv4. With `-1` it tries IPv4 only after IPv6 has failed. |
| Largest response headers (KiB) | `10240` | Larger headers end in `502`. |
| Source address | chosen by Windows | IP address of this server the connections come from. |
| DNS servers | those of Windows | IP addresses, with an optional port, for the names of these upstreams. With several, Caddy picks one at random for each lookup. |
| New connection for every request | off | Turns keep-alive off. |
| Do not ask the upstream for compression | off | Normally Caddy asks for gzip when the client did not, and unpacks the answer. |

With HTTP/3, Caddy ignores the timeouts, limits, source address, DNS servers, PROXY protocol and forward proxy, so saving them together is refused. The same applies to read and write buffers and **Ports without TLS**. With **Upstream uses Windows authentication (NTLM)**, only **Automatic** and **HTTP/1.1 only** are possible.

### TLS to the upstreams

This group appears for `https` upstreams.

| Field | Default | Description |
|---|---|---|
| Trusted CA certificates (PEM) | those Windows trusts | Paste the certificate of your own CA, or the backend's self-signed certificate. Caddy then accepts only certificates from there. This is safer than **Skip upstream certificate verification**. |
| Server name | the upstream's host name | Sent as SNI, and the name the certificate must be valid for. |
| Client certificate | None | A certificate from [Certificates](certificates.md) that Caddy presents when the upstream asks for one. It cannot be deleted while a host uses it. |
| Client certificate by name | empty | Instead of **Client certificate**: Caddy obtains and renews a certificate for this name itself. See below. |
| Renegotiation | Never | TLS 1.2 only. IIS needs **Once** when it asks for a client certificate for only a part of a site. |
| Handshake timeout (seconds) | none | How long the TLS handshake may take. |
| Ports without TLS | none | Upstreams on these ports are contacted over plain HTTP although the others use `https`. |
| Key exchange groups | Caddy's default | The groups Caddy offers to the upstream, for backends that fail with some of them. |

If the files of the client certificate cannot be read, the host is applied without it and saving shows a warning. The upstream then refuses the connection.

**Client certificate by name** works like a name under [Certificates without a site](acme.md#certificates-without-a-site): an internal name such as `proxy.corp.internal` gets a certificate from Caddy's internal CA, which the upstream must trust. A public name gets one from the ACME CA, and needs public DNS and reachable ports or the DNS challenge. The name can also be that of a host. If that host has a custom certificate or obtains its certificate on demand, no client certificate is presented and saving shows a warning.

These settings are separate from the host's **TLS** tab, which applies to the connections of visitors.

### Forward proxy

| Connect | Behaviour |
|---|---|
| As set under Settings › Updates | Uses the outbound proxy when Caddy's own traffic goes through it. See [Updates](updates.md#give-caddy-the-proxy). This is the default. |
| Always directly | Never uses a proxy for these upstreams. |
| Through this proxy | Uses **Proxy URL**, which starts with `http://`, `https://` or `socks5://`. |

- Put a user name into the URL (`http://user@proxy.corp.local:8080`) and the password into **Proxy password**. The password is stored encrypted and never shown again.
- Leave **Proxy password** empty to keep the stored one. It is removed when you change the URL, or with **Remove the stored password**. A duplicated host does not get it.

### Streaming and buffers

| Field | Default | Description |
|---|---|---|
| Send to the client every (ms) | when a buffer is full | `-1` passes every write on at once. Event streams and responses of unknown length are always passed on at once. |
| Request buffer (KiB) | none | The upstream gets the request only when it is complete, or when the buffer is full. This helps backends that handle one slow upload at a time. |
| Response buffer (KiB) | none | Caddy takes the response from the upstream at full speed and sends it to a slow client. It delays event streams. |
| Close WebSockets after (seconds) | never | Ends WebSockets and other upgraded connections after this time. |
| Keep WebSockets open after a change (seconds) | closed at once | Every saved change loads a new configuration, which closes open WebSockets. With a value they stay open for that long. |
| WebSocket buffer (KiB) | `32` | Needs Caddy `v2.11.3` or later. |
| Read buffer per connection (KiB) | `4` | Memory for reading from each upstream connection. |
| Write buffer per connection (KiB) | `4` | Memory for writing to each upstream connection. |
| Log every step of proxied requests | off | Adds many lines to the Caddy log, for troubleshooting. It has an effect only while **Caddy log level** in [Caddy settings](caddy-settings.md) is **Debug (verbose)**. |

Buffers use memory for every open request. While HTTP/3 is on, the request buffer has at least 4 KiB (see [HTTP/3](caddy-settings.md#http3)).

### Rewrite the request

**Method** and **Path and query** change what the upstream receives, not what the client sees. For example, `/v2{http.request.uri}` puts `/v2` in front of every path, and `?` followed by a query changes only the query. With the method `GET` or `HEAD` the request body is not sent.

### Upstreams from DNS

Caddy can look its upstreams up in DNS while it serves requests, for services whose servers change.

| Field | Default | Description |
|---|---|---|
| Find the upstreams with | The list above | **All addresses of a name (A and AAAA records)** uses every address of one name with one port. **SRV records** takes host names and ports from the records. |
| DNS name | empty | For example `app.corp.local`, or `_http._tcp.app.corp.local` for SRV records. |
| Scheme | `http` | `http` or `https`. |
| Port | `80` | Only for a name. |
| Addresses | IPv4 and IPv6 | Only for a name. |
| Keep the last answer for (seconds) | off | Only for SRV records: used when a lookup fails. |
| Look up again after (seconds) | `60` | How long an answer is used. |

- **Add another DNS name** uses the upstreams of several names together, up to 20. They share the scheme.
- With one name, the upstreams in the list are used only while the lookup fails. The list may be empty. With several names the list must be empty, because Caddy never uses it then: while no lookup succeeds, the host answers `503`.
- Only the **Admin** role can add or change SRV records, because they can point to any port, also on this server.
- The active health check does not run for upstreams from DNS. The priority and weight of SRV records are not used.
- With `https` and a name, the certificate must be valid for that name, unless you set **Server name**. With several different names, **Server name** is required.

## Compression

**Compression** is on by default. Caddy compresses responses with zstd or gzip when the client supports it.

- Since Caddy `v2.11.8`, a client's `Cache-Control: no-transform` request header no longer turns compression off. A response with `Cache-Control: no-transform` from the upstream is still sent uncompressed.
- Responses that Caddy could compress carry `Vary: Accept-Encoding`, also when they are sent uncompressed, so caches keep the versions apart.

## Other tabs

- **TLS**, **Access**, **Headers** and **Advanced** work the same for every host kind. See [Host options](host-options.md).
- **Locations** sends a path such as `/api` to different upstreams. See [Locations tab](host-options.md#locations-tab).

## Related

- [Host options](host-options.md)
- [Access lists](access-lists.md)
- [Certificates](certificates.md)
- [Plugins](plugins.md)
- [Troubleshooting](troubleshooting.md)
