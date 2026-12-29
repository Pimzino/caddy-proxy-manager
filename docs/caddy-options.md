# More Caddy options

**Settings › Caddy › More Caddy options** has optional settings that most servers do not need: TLS versions, certificate details, the internal CA, connection timeouts, metrics, log privacy, a log server, tracing and error pages. Every role can read them; only the **Admin** role can change them.

![The More Caddy options section of Settings › Caddy with seven groups; the TLS group is open](images/caddy-settings-options.webp)

## How the options work

- The options are in seven groups. A group shows how many of its options are set, for example **2 set**.
- An empty field keeps Caddy's default. The grey text in a field shows that default.
- They apply in Managed mode to all hosts. A host can have its own [TLS options](#tls-options-of-one-host).
- In a cluster, they are replicated from the primary to every node.
- Options that an older Caddy does not know are left out for it, and saving shows a warning.

### Which value wins

The raw JSON fields of [Caddy settings](caddy-settings.md) can set the same things. The order is, from weakest to strongest:

1. Caddy's default.
2. The option in this section.
3. The option of the host (TLS only).
4. The raw JSON: **TLS connection policy (JSON object)**, **ACME issuer options** and **Server options (JSON)**.

When a JSON field replaces an option that is set, saving shows a warning that names it. Remove the value from the JSON to use the field.

## TLS

| Field | Default | Description |
|---|---|---|
| Oldest TLS version | TLS 1.2 | Clients that support only older versions cannot connect. |
| Newest TLS version | TLS 1.3 | **TLS 1.2** also turns off HTTP/3 and Encrypted ClientHello, so it cannot be combined with them. |
| HTTP versions | both | **HTTP/2** and **HTTP/1.1** over HTTPS. |
| Key exchange groups | `x25519mlkem768`, `x25519`, `secp256r1` | Accepted groups. |
| Cipher suites for TLS 1.2 | Caddy's secure selection | Accepted suites. TLS 1.3 always uses its own. A host with an RSA certificate needs a suite with `RSA` in its name. |
| Certificate for clients without a name | empty | The host whose certificate clients get when they connect by IP address. |
| Certificate for unknown names | empty | The host whose certificate clients get when they ask for a name without a certificate. |
| Require the same name in TLS and HTTP | off | Refuses a request with `421` when its host differs from the name in the TLS handshake. Always on while a host uses [client certificates](host-options.md#client-certificates). |
| Permission URL for on-demand certificates | empty | See [On-demand certificates](#on-demand-certificates). |
| Encrypted ClientHello: public name | empty | See [Encrypted ClientHello](#encrypted-clienthello). |
| Publish the Encrypted ClientHello keys in DNS | off | Adds the DNS records that browsers need. |
| Names to publish the keys for | empty | Empty means every public name of the enabled HTTPS hosts. |

> [!IMPORTANT]
> A client chooses its TLS name and its HTTP host separately. When hosts have different TLS options, turn on **Require the same name in TLS and HTTP**. Otherwise a client can connect with the name of a host with weaker options and then request a stricter one.

### TLS options of one host

On the **TLS** tab of the host editor, open **TLS options of this host**. The TLS versions, HTTP versions, groups, cipher suites and the key type replace the values from this section for that host only. Use it, for example, to keep TLS 1.2 for one old device while all other hosts require TLS 1.3. See [Host options](host-options.md#tls-options).

### On-demand certificates

A host can obtain certificates at the first visit to a name instead of in advance. Use it for a wildcard domain such as `*.customers.example.com` when your application creates the names and you have no DNS challenge.

1. Provide a URL in your application that receives `?domain=<name>` and answers with a 2xx status only for names that exist. Other answers refuse the certificate.
2. Enter it under **Permission URL for on-demand certificates** and save.
3. In the host editor, on the **TLS** tab, open **TLS options of this host** and turn on **Obtain certificates on demand**.

The permission URL is required, because otherwise anybody could make this server request any number of certificates and use up your limits at the certificate authority. The URL must not be the Caddy admin API or the console, because they would allow every name. You cannot remove it while an enabled host uses on-demand certificates. A host only answers for its own domains, so you cannot accept arbitrary domains of customers this way.

### Encrypted ClientHello

Without it, the name of the site a client visits is readable on the network, even with HTTPS. With Encrypted ClientHello (ECH), only the **public name** is visible.

1. Choose a name that is not one of your sites, for example `ech.example.com`, and point it to this server in DNS. Caddy obtains a certificate for it.
2. Enter it under **Encrypted ClientHello: public name**.
3. Turn on **Publish the Encrypted ClientHello keys in DNS**. It needs a DNS provider in the **ACME challenge** section. See [ACME](acme.md#dns-01).

Caddy then writes an HTTPS record for each host name and renews the keys by itself. Limits:

- The DNS provider must manage the zones of the names. A name with a CNAME record, or without any record of its own, gets no HTTPS record. The Caddy log shows the reason.
- Names that only the internal CA serves are not published.
- Browsers use ECH only when they resolve names over an encrypted DNS connection.
- Turning ECH off does not remove the HTTPS records. Delete them in your DNS.

## Certificate options

| Field | Default | Description |
|---|---|---|
| Key type | ECDSA P-256 | **RSA 2048** for clients that do not support ECDSA. **Ed25519** works with private CAs only. |
| ACME profile | empty | A certificate type that the CA offers, for example `shortlived` at Let's Encrypt. An unknown name makes every request fail. |
| Requested lifetime (hours) | empty | For private ACME CAs that support it. Let's Encrypt refuses it. |
| ACME timeout (seconds) | none | `10` to `3600`. |
| DNS challenge domain | empty | See [Delegate the DNS challenge](#delegate-the-dns-challenge). |
| Prefer the smallest certificate chain | off | Chooses the smallest chain that the CA offers. |
| Preferred root certificates | empty | Chooses the chain whose root has one of these common names. |
| Preferred issuers in the chain | empty | Chooses a chain with one of these common names. |
| Renew when this much lifetime is left (%) | `33` | `5` to `90`. |
| Check for renewals every (minutes) | `10` | `1` to `1440`. |
| Clean up the storage every (hours) | `24` | Removes expired certificates from Caddy's storage. |
| Refresh OCSP answers every (minutes) | `60` | `5` to `1440`. |
| Keep the private key at renewal | off | For clients that pin the key. |
| Turn off OCSP stapling | off | For servers that cannot reach the CA's responder. Also applies to your own certificates. |
| OCSP responder replacements | empty | Uses another URL than the one in the certificate, or none. |

A new key type or profile applies to new certificates and at the next renewal. Certificates that exist keep theirs until then.

### Delegate the DNS challenge

With **DNS challenge domain**, Caddy creates every challenge record under one name, for example `_acme-challenge.validation.example.net`, instead of in the zone of each host. Create a CNAME record `_acme-challenge.<host>` that points to that name for each host. The DNS provider then needs access to one zone only.

## Internal CA

These options apply to hosts with **Internal CA** certificates.

| Field | Default | Description |
|---|---|---|
| Name of the CA | `Caddy Local Authority` | Used in the names of the certificates and in the ACME server. |
| Certificate lifetime (hours) | `12` | Must be shorter than the intermediate lifetime. |
| Common name of the root | from the name | Used only when a root is created. |
| Common name of the intermediate | from the name | Used from the next intermediate on. |
| Intermediate lifetime (days) | `7` | Up to `1825`. |
| Renew it when this much lifetime is left (%) | `20` | `5` to `90`. |
| Check it every (minutes) | `10` | `1` to `1440`. |

> [!NOTE]
> An existing root certificate keeps its name, and clients keep trusting it. Set the names before the first host uses the internal CA.

### ACME server

Other servers can request certificates from the internal CA with any ACME client.

1. Enter a name under **ACME server: host name**, for example `ca.corp.local`, that resolves to this server. No host may use it.
2. Limit it with **Clients that may use it** (empty means private networks), **Names it may issue** and **Names it must not issue**.
3. On the other server, use `https://ca.corp.local/acme/local/directory` as the ACME directory and trust the root certificate of this server. See [Internal CA root](certificates.md#internal-ca-root).

The CA validates each request like a public one: with HTTP-01 it connects to the requesting server on port 80, with TLS-ALPN-01 on port 443. Wildcard certificates are refused unless you allow them.

## Connections and metrics

| Field | Default | Description |
|---|---|---|
| Load balancers that use the PROXY protocol | empty | Addresses whose PROXY header (version 1 or 2) gives the client's address. From other addresses the header is accepted but ignored. Does not apply to HTTP/3. |
| Wait for the PROXY header (seconds) | `5` | `1` to `60`. |
| Headers with the client's address | `X-Forwarded-For` | Read from trusted proxies only, in this order, for example `CF-Connecting-IP`. |
| Request header timeout (seconds) | `60` | Time to send the request headers. |
| Keep-alive timeout (seconds) | `300` | How long an idle connection stays open. |
| Longest upload (seconds) | none | Ends every upload after this time. |
| Longest response (seconds) | none | Ends every response after this time, including downloads and server-sent events. |
| TCP keep-alive interval (seconds) | `15` | `0` turns the probes off. |
| First TCP keep-alive after (seconds) | `15` | Idle time before the first probe. |
| TCP keep-alive probes | `9` | Unanswered probes before the connection is closed. |
| Full duplex for HTTP/1 | off | Lets an application answer while it still reads the request. Test it with your clients first. |

Prefer the [idle timeouts](caddy-settings.md#idle-timeouts) to **Longest upload** and **Longest response**: they stop stalled transfers without ending slow ones.

### Metrics

**Collect metrics (Prometheus)** records requests, durations and sizes. They are always readable on this server at `http://127.0.0.1:2019/metrics`, the address of Caddy's admin API. Never open the admin API to a monitoring server. Instead:

1. Enter an IP address and port of this server under **Metrics address for other servers**, for example `10.0.0.5:9180`. It serves only `/metrics`.
2. Enter the address of the monitoring server under **Clients that may read the metrics**. It is required unless the address is a loopback address.
3. Allow the port in the firewall. [Readiness](readiness.md) lists the rule.

The connection is not encrypted. With **Separate metrics for each host**, the metrics contain your host names. **Send the metrics to the OpenTelemetry collector** sends them to the collector of the [Tracing](#tracing) group every minute; it needs Caddy `v2.11.3` or later.

## Logs

The first four fields remove personal data and secrets from per-host access logs and from forwarded lines. They do not change the log for [traffic statistics](traffic-statistics.md) or the headers that backends receive.

| Field | Default | Description |
|---|---|---|
| Keep this many bits of IPv4 addresses | `32` | `24` writes `192.0.2.77` as `192.0.2.0`. Also applies to the `X-Forwarded-For` and `X-Real-Ip` headers. |
| Keep this many bits of IPv6 addresses | `128` | `48` keeps the network of a site. |
| Query parameters to hide | empty | The log shows `REDACTED` instead of the value. |
| Headers to leave out | empty | Request and response headers. |
| Start a new log file at (MB) | `20` | Caddy log and access logs. |
| Old log files to keep | `10` | |
| Delete old log files after (days) | `90` | |
| Compression of old log files | gzip | **Zstandard** needs Caddy `v2.11.2` or later. |
| Start new access logs at | empty | Times of day such as `00:00`. |
| Local time in log file names and times of day | off | Off means UTC. |

A host can add fields of its own to its access log. See [Host options](host-options.md#extra-log-fields).

### Send logs to a log server

Enter `tcp/` or `udp/`, a host and a port under **Send a copy of the logs to**. Caddy sends one JSON object per line. **Forward access logs** covers the hosts with an access log; **Forward Caddy's own log** covers the Caddy log at its log level. **Fields added to forwarded lines** adds constant fields, for example `site = hq`, so that you can tell servers apart.

- The connection is not encrypted. Use it inside your network only.
- Caddy starts and works without the log server. Lines are lost while it is down.
- The local log files are still written.

## Tracing

Caddy can send one span per request to an OpenTelemetry collector and pass the trace on to the backend, so that you can follow a request through your systems.

| Field | Default | Description |
|---|---|---|
| Trace requests (OpenTelemetry) | off | Traces the requests of all hosts. |
| Collector address | empty | An `http://` or `https://` address, for example `http://otel.corp.local:4318`. |
| Protocol | OTLP over HTTP | Or OTLP over gRPC. |
| Service name | `caddy` | The name of this server's service in the traces. |
| Requests to trace (%) | `100` | Requests that already carry a trace keep the client's decision. |
| Collector headers | empty | `name=value` pairs, for example an API key. |

- Spans contain the method, the host, the path and the client's address.
- Caddy reads the collector settings from environment variables of its Windows service. The manager sets them and **restarts Caddy** when they change: expect a few seconds without service.
- The collector headers are stored encrypted by the manager. In the Windows service they are readable for local users of this server, like the password of an outbound proxy.
- With an outbound proxy for Caddy, add the collector to **Bypass the proxy for (NO_PROXY)**. See [Updates](updates.md#outbound-proxy).

## Error pages

Pages for every host instead of Caddy's empty error answers, for example one maintenance page for `5xx`. The fields are the same as for one host: see [Host options](host-options.md#error-pages). A host's own pages come first. A page for `404` is also shown for unknown host names, unless **Settings › Caddy › Unknown hosts** does something else with them.

## Related

- [Caddy settings](caddy-settings.md)
- [Host options](host-options.md)
- [ACME](acme.md)
- [Security](security.md)
