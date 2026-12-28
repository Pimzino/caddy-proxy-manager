import type { OptionField } from '@/components/OptionFields';

// The optional Caddy settings (Core Models/CaddyOptions.cs). Bounds and lists mirror OptionsValidation and
// CaddyConfigGenerator.Options.cs; the server decides.

const seconds = (key: string, label: string, max: number, placeholder: string, hint: string, min = 1): OptionField => ({ key, label: `${label} (seconds)`, kind: 'number', min, max, placeholder, hint });

const TLS_VERSIONS = [
  { value: 'tls1.2', label: 'TLS 1.2' },
  { value: 'tls1.3', label: 'TLS 1.3' },
];

const CIPHERS = [
  'TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384', 'TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384', 'TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256', 'TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256',
  'TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256', 'TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256', 'TLS_ECDHE_ECDSA_WITH_AES_256_CBC_SHA', 'TLS_ECDHE_RSA_WITH_AES_256_CBC_SHA',
  'TLS_ECDHE_ECDSA_WITH_AES_128_CBC_SHA', 'TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA',
].map((value) => ({ value }));

const KEY_TYPES = [
  { value: 'p256', label: 'ECDSA P-256' },
  { value: 'p384', label: 'ECDSA P-384' },
  { value: 'rsa2048', label: 'RSA 2048' },
  { value: 'rsa4096', label: 'RSA 4096' },
  { value: 'ed25519', label: 'Ed25519 (private CAs only)' },
];

/** Handshake options that exist globally and per host; `inherit` names what an empty field means. */
const handshake = (inherit: (def: string) => string): OptionField[] => [
  { key: 'minVersion', label: 'Oldest TLS version', kind: 'select', unset: inherit('TLS 1.2'), options: TLS_VERSIONS },
  { key: 'maxVersion', label: 'Newest TLS version', kind: 'select', unset: inherit('TLS 1.3'), options: TLS_VERSIONS },
  { key: 'alpn', label: 'HTTP versions', kind: 'choices', options: [{ value: 'h2', label: 'HTTP/2' }, { value: 'http/1.1', label: 'HTTP/1.1' }], hint: `None selected: ${inherit('both')}. HTTP/3 is a listener setting.` },
  { key: 'curves', label: 'Key exchange groups', kind: 'choices', options: ['x25519mlkem768', 'x25519', 'secp256r1', 'secp384r1', 'secp521r1'].map((value) => ({ value })), hint: `None selected: ${inherit('x25519mlkem768, x25519 and secp256r1')}.` },
  { key: 'cipherSuites', label: 'Cipher suites for TLS 1.2', kind: 'choices', options: CIPHERS, hint: `None selected: ${inherit('Caddy’s secure selection')}. TLS 1.3 always uses its own suites. RSA certificates need the RSA suites.` },
];

export const TLS_FIELDS: OptionField[] = [
  ...handshake((d) => `Caddy default (${d})`),
  { key: 'defaultSni', label: 'Certificate for clients without a name', kind: 'text', placeholder: 'www.example.com', hint: 'Clients that connect by IP address send no server name. They get this host’s certificate.' },
  { key: 'fallbackSni', label: 'Certificate for unknown names', kind: 'text', placeholder: 'www.example.com', hint: 'Used when no certificate matches the requested name, for example behind a CDN.' },
  { key: 'strictSniHost', label: 'Require the same name in TLS and HTTP', kind: 'tristate', unset: 'Caddy default (off)', hint: 'Refuses requests for another host over the same connection (421). Turn it on when hosts have different TLS options.' },
  { key: 'onDemandPermissionUrl', label: 'Permission URL for on-demand certificates', kind: 'text', wide: true, placeholder: 'http://app.corp.local/allowed', hint: 'Caddy asks this URL of your application (?domain=name) before it obtains a certificate for a name it has not seen. Any 2xx answer allows it. Hosts can only use on-demand certificates when it is set.' },
  { key: 'echPublicName', label: 'Encrypted ClientHello: public name', kind: 'text', wide: true, placeholder: 'ech.example.com', hint: 'Hides the real host name from the network. Only this name stays visible. It must point to this server, and Caddy obtains a certificate for it.' },
  { key: 'echPublish', label: 'Publish the Encrypted ClientHello keys in DNS', kind: 'switch', hint: 'Caddy adds HTTPS records through the DNS provider of the ACME challenge section. Browsers use Encrypted ClientHello only with these records.' },
  { key: 'echDomains', label: 'Names to publish the keys for', kind: 'chips', placeholder: 'www.example.com', hint: 'Empty: every public name of the enabled HTTPS hosts. The DNS provider must manage their zones.' },
];

export const HOST_TLS_FIELDS: OptionField[] = [
  ...handshake(() => 'as in Settings › Caddy'),
  { key: 'keyType', label: 'Key type of the certificate', kind: 'select', unset: 'As in Settings › Caddy', options: KEY_TYPES },
];

export const CERTIFICATE_FIELDS: OptionField[] = [
  { key: 'keyType', label: 'Key type', kind: 'select', unset: 'Caddy default (ECDSA P-256)', options: KEY_TYPES, hint: 'Applies to new certificates and at the next renewal.' },
  { key: 'acmeProfile', label: 'ACME profile', kind: 'text', placeholder: 'shortlived', hint: 'A certificate type the CA offers. Let’s Encrypt: classic, tlsserver, shortlived.' },
  { key: 'acmeLifetimeHours', label: 'Requested lifetime (hours)', kind: 'number', min: 1, max: 9552, hint: 'For private ACME CAs. Let’s Encrypt refuses it; use a profile there.' },
  seconds('acmeTimeoutSeconds', 'ACME timeout', 3600, 'None', 'Give up a request to the CA after this time.', 10),
  { key: 'dnsOverrideDomain', label: 'DNS challenge domain', kind: 'text', wide: true, placeholder: '_acme-challenge.validation.example.net', hint: 'Caddy creates the challenge record here instead of in each host’s zone. Point _acme-challenge.<host> to it with a CNAME.' },
  { key: 'preferSmallestChain', label: 'Prefer the smallest certificate chain', kind: 'switch' },
  { key: 'preferredRoots', label: 'Preferred root certificates', kind: 'lines', placeholder: 'ISRG Root X1', hint: 'Common names, one per line. Chooses among the chains the CA offers.' },
  { key: 'preferredIssuers', label: 'Preferred issuers in the chain', kind: 'lines', hint: 'Common names, one per line. Matches any certificate in the chain.' },
  { key: 'renewalWindowPercent', label: 'Renew when this much lifetime is left (%)', kind: 'number', min: 5, max: 90, placeholder: '33' },
  { key: 'renewCheckMinutes', label: 'Check for renewals every (minutes)', kind: 'number', min: 1, max: 1440, placeholder: '10' },
  { key: 'storageCleanHours', label: 'Clean up the storage every (hours)', kind: 'number', min: 1, max: 720, placeholder: '24', hint: 'Removes expired certificates. Choose a longer time for large shared storage.' },
  { key: 'ocspCheckMinutes', label: 'Refresh OCSP answers every (minutes)', kind: 'number', min: 5, max: 1440, placeholder: '60' },
  { key: 'reusePrivateKeys', label: 'Keep the private key at renewal', kind: 'switch', hint: 'Only for clients that pin the key. A new key per certificate is safer, and Caddy may remove this option.' },
  { key: 'disableOcspStapling', label: 'Turn off OCSP stapling', kind: 'switch', hint: 'For servers that cannot reach the CA’s OCSP responder.' },
  { key: 'ocspResponders', label: 'OCSP responder replacements', kind: 'map', placeholder: 'http://ocsp.ca.example = http://proxy.corp.local/ocsp', hint: 'One per line: URL in the certificate = URL to use. Leave the right side empty to not ask that responder.' },
];

export const INTERNAL_CA_FIELDS: OptionField[] = [
  { key: 'name', label: 'Name of the CA', kind: 'text', mono: false, placeholder: 'Caddy Local Authority' },
  { key: 'certificateLifetimeHours', label: 'Certificate lifetime (hours)', kind: 'number', min: 1, max: 8760, placeholder: '12', hint: 'For hosts with Internal TLS. Must be shorter than the intermediate’s lifetime.' },
  { key: 'rootCommonName', label: 'Common name of the root', kind: 'text', mono: false, placeholder: 'Caddy Local Authority - ECC Root', hint: 'Used when a root is created. An existing root keeps its name.' },
  { key: 'intermediateCommonName', label: 'Common name of the intermediate', kind: 'text', mono: false, placeholder: 'Caddy Local Authority - ECC Intermediate', hint: 'Used from the next intermediate on.' },
  { key: 'intermediateLifetimeDays', label: 'Intermediate lifetime (days)', kind: 'number', min: 1, max: 1825, placeholder: '7' },
  { key: 'renewalWindowPercent', label: 'Renew it when this much lifetime is left (%)', kind: 'number', min: 5, max: 90, placeholder: '20' },
  { key: 'maintenanceMinutes', label: 'Check it every (minutes)', kind: 'number', min: 1, max: 1440, placeholder: '10' },
];

export const ACME_SERVER_FIELDS: OptionField[] = [
  { key: 'acmeServerHost', label: 'ACME server: host name', kind: 'text', wide: true, placeholder: 'ca.corp.local', hint: 'Other servers can then request certificates from the internal CA over ACME, at https://<name>/acme/local/directory. They must trust its root. Empty: off.' },
  { key: 'acmeServerClients', label: 'Clients that may use it', kind: 'chips', placeholder: '10.0.0.0/8', hint: 'IP addresses or ranges. Empty: private networks.' },
  { key: 'acmeServerAllow', label: 'Names it may issue', kind: 'chips', placeholder: '*.corp.local', hint: 'Names, *. wildcards and IP ranges. Empty: every name whose challenge succeeds.' },
  { key: 'acmeServerDeny', label: 'Names it must not issue', kind: 'chips', placeholder: 'dc01.corp.local' },
  { key: 'acmeServerChallenges', label: 'Challenges', kind: 'choices', options: ['http-01', 'dns-01', 'tls-alpn-01'].map((value) => ({ value })), hint: 'None selected: all.' },
  { key: 'acmeServerWildcards', label: 'Allow wildcard certificates', kind: 'switch' },
  { key: 'acmeServerLifetimeHours', label: 'Lifetime of issued certificates (hours)', kind: 'number', min: 1, max: 8760, placeholder: '12' },
];

export const SERVER_FIELDS: OptionField[] = [
  { key: 'proxyProtocolSources', label: 'Load balancers that use the PROXY protocol', kind: 'chips', placeholder: '10.0.0.10', hint: 'Caddy takes the client’s address from the PROXY header of these addresses only. Applies to HTTP and HTTPS, not to HTTP/3.' },
  seconds('proxyProtocolTimeoutSeconds', 'Wait for the PROXY header', 60, '5', 'Only with the load balancers above.'),
  { key: 'clientIpHeaders', label: 'Headers with the client’s address', kind: 'chips', placeholder: 'CF-Connecting-IP', hint: 'Read from trusted proxies only, in this order. Empty: X-Forwarded-For.' },
  seconds('readHeaderTimeoutSeconds', 'Request header timeout', 600, '60', 'Time a client has to send its request headers.'),
  seconds('idleTimeoutSeconds', 'Keep-alive timeout', 86400, '300', 'Close a connection that waits this long for its next request.'),
  seconds('readTimeoutSeconds', 'Longest upload', 86400, 'None', 'Ends every upload after this time, also one that makes progress.'),
  seconds('writeTimeoutSeconds', 'Longest response', 86400, 'None', 'Ends every response after this time, including large downloads and streams.'),
  seconds('keepAliveIntervalSeconds', 'TCP keep-alive interval', 3600, '15', '0 turns the probes off.', 0),
  seconds('keepAliveIdleSeconds', 'First TCP keep-alive after', 7200, '15', 'Idle time before the first probe.'),
  { key: 'keepAliveCount', label: 'TCP keep-alive probes', kind: 'number', min: 1, max: 50, placeholder: '9', hint: 'Unanswered probes before the connection is closed.' },
  { key: 'fullDuplex', label: 'Full duplex for HTTP/1', kind: 'switch', hint: 'Lets an application answer while it still reads the request. Some older clients hang with it.' },
  { key: 'metrics', label: 'Collect metrics (Prometheus)', kind: 'switch', hint: 'Readable on this server at /metrics of the admin API.' },
  { key: 'metricsPerHost', label: 'Separate metrics for each host', kind: 'switch', hint: 'Uses more memory with many hosts.' },
  { key: 'metricsListen', label: 'Metrics address for other servers', kind: 'text', placeholder: '10.0.0.5:9180', hint: 'An extra address that serves only /metrics.' },
  { key: 'metricsClients', label: 'Clients that may read the metrics', kind: 'chips', placeholder: '10.0.0.20', hint: 'Required when the address above is reachable from the network.' },
  { key: 'metricsExport', label: 'Send the metrics to the OpenTelemetry collector', kind: 'switch', hint: 'Uses the collector of the Tracing section.' },
];

export const LOG_FIELDS: OptionField[] = [
  { key: 'keepIpv4Bits', label: 'Keep this many bits of IPv4 addresses', kind: 'number', min: 0, max: 32, placeholder: '32', hint: '24 turns 192.0.2.77 into 192.0.2.0 in access logs.' },
  { key: 'keepIpv6Bits', label: 'Keep this many bits of IPv6 addresses', kind: 'number', min: 0, max: 128, placeholder: '128' },
  { key: 'redactedQueryParameters', label: 'Query parameters to hide', kind: 'chips', placeholder: 'token', hint: 'Access logs show REDACTED instead of the value.' },
  { key: 'omittedHeaders', label: 'Headers to leave out', kind: 'chips', placeholder: 'X-Api-Key', hint: 'Request and response headers that access logs do not contain.' },
  { key: 'fileSizeMb', label: 'Start a new log file at (MB)', kind: 'number', min: 1, max: 10240, placeholder: '20' },
  { key: 'filesKept', label: 'Old log files to keep', kind: 'number', min: 1, max: 1000, placeholder: '10' },
  { key: 'fileKeepDays', label: 'Delete old log files after (days)', kind: 'number', min: 1, max: 3650, placeholder: '90' },
  { key: 'compression', label: 'Compression of old log files', kind: 'select', unset: 'Caddy default (gzip)', options: [{ value: 'gzip', label: 'gzip' }, { value: 'zstd', label: 'Zstandard' }, { value: 'none', label: 'None' }] },
  { key: 'rollAt', label: 'Start new access logs at', kind: 'chips', placeholder: '00:00', hint: 'Times of day, in UTC unless local time is on.' },
  { key: 'localTime', label: 'Local time in log file names and times of day', kind: 'switch' },
  { key: 'forwardTo', label: 'Send a copy of the logs to', kind: 'text', wide: true, placeholder: 'tcp/logs.corp.local:5170', hint: 'A log server that accepts JSON lines over tcp/ or udp/. The connection is not encrypted. Lines are lost while the server is down.' },
  { key: 'forwardAccessLogs', label: 'Forward access logs', kind: 'switch', hint: 'Of hosts with an access log, without what is hidden above.' },
  { key: 'forwardProcessLog', label: 'Forward Caddy’s own log', kind: 'switch' },
  { key: 'forwardFields', label: 'Fields added to forwarded lines', kind: 'map', placeholder: 'site = hq', hint: 'One name = value per line.' },
];

export const TRACING_FIELDS: OptionField[] = [
  { key: 'enabled', label: 'Trace requests (OpenTelemetry)', kind: 'switch', hint: 'Sends one span per request to a collector and passes the trace on to the upstream.' },
  { key: 'endpoint', label: 'Collector address', kind: 'text', placeholder: 'http://otel.corp.local:4318' },
  { key: 'protocol', label: 'Protocol', kind: 'select', unset: 'OTLP over HTTP (usually port 4318)', options: [{ value: 'grpc', label: 'OTLP over gRPC (usually port 4317)' }] },
  { key: 'serviceName', label: 'Service name', kind: 'text', placeholder: 'caddy' },
  { key: 'samplePercent', label: 'Requests to trace (%)', kind: 'number', min: 0, max: 100, placeholder: '100', hint: 'Requests that already carry a trace keep the client’s decision.' },
];
