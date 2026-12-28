import type { OptionField } from '@/components/OptionFields';
import type { DynamicUpstreams, HealthCheck, LoadBalancingPolicy, PassiveHealthCheck, ProxyBalancing, SiteHostFields, UpstreamOptions } from '@/api/types';
import type { FieldErrors } from '@/lib/validation';

// The optional upstream settings of a proxy host (Core Models/ProxyOptions.cs) as data for OptionFields. Bounds mirror
// ModelValidation.ValidateProxyOptions; the server decides.

const n = (key: string, label: string, min: number, max: number, placeholder: string, hint?: string): OptionField => ({ key, label, kind: 'number', min, max, placeholder, hint });

export const FALLBACK_POLICIES: { value: LoadBalancingPolicy; label: string }[] = [
  { value: 'roundRobin', label: 'Round robin' },
  { value: 'leastConn', label: 'Least connections' },
  { value: 'first', label: 'First available' },
  { value: 'ipHash', label: 'Client IP hash' },
];

export const retryFields = (several: boolean): OptionField[] => [
  n('tryDurationSeconds', 'Try for (seconds)', 0, 600, several ? '5' : 'no retries', '0 = no time limit is set; without a number of retries, nothing is retried.'),
  n('retries', 'Most retries', 0, 100, 'no limit'),
  n('tryIntervalMs', 'Wait between tries (ms)', 1, 60000, '250'),
  {
    key: 'retryMethods', label: 'Also retry these methods after a broken connection', kind: 'choices', options: ['HEAD', 'OPTIONS', 'PUT', 'DELETE'].map((value) => ({ value })),
    hint: 'GET is always retried, and so is any request that never reached an upstream. POST and PATCH are not offered: the upstream may already have carried them out. A request body can only be sent again when it fits into the request buffer (Streaming and buffers).',
  },
  { key: 'retryStatuses', label: 'Also retry on these status codes', kind: 'chips', placeholder: '503', hint: 'For GET and the methods above. 429 and 500–599, for example 502 and 503. Needs Caddy v2.11.3 or later.' },
];

export const HEALTH_FIELDS: OptionField[] = [
  { key: 'method', label: 'Method', kind: 'text', placeholder: 'GET' },
  n('port', 'Port', 1, 65535, "the upstream's port"),
  n('fails', 'Failed checks before “down”', 1, 100, '1'),
  n('passes', 'Passed checks before “up”', 1, 100, '1'),
  { key: 'expectBody', label: 'Expected text (regular expression)', kind: 'text', hint: 'The response body must match, for example status: (ok|ready).' },
  n('maxSizeKb', 'Read at most (KiB)', 1, 102400, 'no limit'),
  { key: 'followRedirects', label: 'Follow redirects', kind: 'switch', hint: 'Judge the page a redirect leads to instead of the redirect. The request still goes to the same upstream.' },
];

export const PASSIVE_FIELDS: OptionField[] = [
  n('maxFails', 'Failures before “down”', 1, 10000, '3'),
  n('failDurationSeconds', 'Forget a failure after (seconds)', 1, 86400, '30'),
  n('unhealthyLatencyMs', 'Slower than this is a failure (ms)', 1, 3600000, 'off'),
  n('maxRequests', 'Most open requests per upstream', 1, 1000000, 'no limit', 'An upstream with this many open requests gets no more until some finish.'),
  { key: 'unhealthyStatus', label: 'Status codes that count as failures', kind: 'chips', placeholder: '503', hint: 'Codes such as 503, or 5 for any 5xx. Empty = only broken connections.' },
];

export const CONNECTION_FIELDS: OptionField[] = [
  {
    key: 'httpVersion', label: 'HTTP version', kind: 'select', unset: 'Automatic (1.1; 2 with https)',
    options: [
      { value: 'http1', label: 'HTTP/1.1 only' },
      { value: 'h2c', label: 'HTTP/2 without TLS (h2c)' },
      { value: 'http3', label: 'HTTP/3 only (experimental in Caddy)' },
    ],
  },
  {
    key: 'proxyProtocol', label: 'PROXY protocol', kind: 'select', unset: 'Off', options: [{ value: 'v1', label: 'Version 1 (text)' }, { value: 'v2', label: 'Version 2 (binary)' }],
    hint: "Tells the upstream the client's address before the request. The upstream must expect it, or every request fails.",
  },
  n('dialTimeoutSeconds', 'Connect timeout (seconds)', 1, 600, '3'),
  n('responseHeaderTimeoutSeconds', 'Response timeout (seconds)', 1, 86400, 'none', 'Until the upstream starts to answer. The client then gets 504.'),
  n('readTimeoutSeconds', 'Read timeout (seconds)', 1, 86400, 'none', 'Longest pause while the upstream sends. Also cuts quiet WebSockets and event streams.'),
  n('writeTimeoutSeconds', 'Write timeout (seconds)', 1, 86400, 'none'),
  n('maxConnsPerHost', 'Most connections per upstream', 1, 100000, 'no limit', 'Further requests wait for a free connection.'),
  n('maxIdleConnsPerHost', 'Idle connections kept per upstream', 1, 100000, '32'),
  n('maxIdleConns', 'Idle connections kept in total', 1, 100000, 'no limit'),
  n('keepAliveIdleSeconds', 'Close idle connections after (seconds)', 1, 86400, '120', 'Set it below the idle timeout of the upstream if requests sometimes fail with 502.'),
  n('keepAliveProbeSeconds', 'TCP probe every (seconds)', -1, 86400, '30', 'Keeps firewalls from forgetting quiet connections. -1 = no probes.'),
  n('expectContinueTimeoutSeconds', 'Wait for “100 Continue” (seconds)', 1, 600, 'do not wait', 'Only for requests with “Expect: 100-continue”: how long the body waits for the upstream to accept the request.'),
  n('dialFallbackDelayMs', 'Head start of IPv6 (ms)', -1, 60000, '300', 'For names with IPv6 and IPv4 addresses. -1 = try IPv4 only after IPv6 has failed.'),
  n('maxResponseHeaderKb', 'Largest response headers (KiB)', 1, 102400, '10240'),
  { key: 'localAddress', label: 'Source address', kind: 'text', placeholder: 'chosen by Windows', hint: 'IP address of this server the connections come from.' },
  { key: 'resolvers', label: 'DNS servers', kind: 'chips', placeholder: '10.0.0.10', hint: 'Used for the names of these upstreams instead of the DNS servers of Windows.' },
  { key: 'disableKeepAlive', label: 'New connection for every request', kind: 'switch', hint: 'Turns keep-alive off. Slower; only for upstreams that cannot reuse connections.' },
  { key: 'disableCompression', label: 'Do not ask the upstream for compression', kind: 'switch', hint: 'Caddy asks for gzip when the client did not, and unpacks the answer. Turn this on for upstreams that compress wrongly.' },
];

export const tlsFields = (certificates: { value: string; label: string }[], insecure: boolean): OptionField[] => [
  { key: 'serverName', label: 'Server name', kind: 'text', placeholder: "the upstream's host name", hint: 'Sent as SNI, and the name the certificate must be valid for.' },
  { key: 'clientCertificateId', label: 'Client certificate', kind: 'select', unset: 'None', options: certificates, hint: 'For upstreams that ask for one. Add it under Certificates.' },
  { key: 'clientCertificateName', label: 'Client certificate by name', kind: 'text', placeholder: 'proxy.corp.internal', hint: 'Instead of the field on the left: Caddy obtains and renews a certificate for this name itself, usually from its internal CA.' },
  {
    key: 'renegotiation', label: 'Renegotiation', kind: 'select', unset: 'Never', options: [{ value: 'once', label: 'Once' }, { value: 'freely', label: 'Any number of times' }],
    hint: 'TLS 1.2 only. IIS needs “Once” when it asks for a client certificate for a part of a site.',
  },
  n('tlsHandshakeTimeoutSeconds', 'Handshake timeout (seconds)', 1, 600, 'none'),
  { key: 'plainHttpPorts', label: 'Ports without TLS', kind: 'chips', placeholder: '8080', hint: 'Upstreams on these ports are contacted over plain HTTP although the others use https.' },
  { key: 'tlsCurves', label: 'Key exchange groups', kind: 'choices', options: ['x25519mlkem768', 'x25519', 'secp256r1', 'secp384r1', 'secp521r1'].map((value) => ({ value })), hint: 'None selected: Caddy’s default. For upstreams that fail with some of them.' },
  {
    key: 'trustedCaPem', label: 'Trusted CA certificates (PEM)', kind: 'textarea', placeholder: '-----BEGIN CERTIFICATE-----', wide: true,
    hint: insecure
      ? 'Has no effect while “Skip upstream certificate verification” is on.'
      : 'The upstream certificate must come from one of these CAs, instead of those Windows trusts. A self-signed certificate can be pasted here as well.',
  },
];

export const STREAMING_FIELDS: OptionField[] = [
  n('flushIntervalMs', 'Send to the client every (ms)', -1, 60000, 'when a buffer is full', '-1 = pass on every write at once. Event streams and responses of unknown length are always passed on at once.'),
  n('requestBuffersKb', 'Request buffer (KiB)', 1, 1048576, 'none', 'The upstream gets the request only when it is complete or the buffer is full. Uses memory.'),
  n('responseBuffersKb', 'Response buffer (KiB)', 1, 1048576, 'none', 'Frees the upstream quickly when clients are slow. Delays event streams.'),
  n('streamTimeoutSeconds', 'Close WebSockets after (seconds)', 1, 2592000, 'never'),
  n('streamCloseDelaySeconds', 'Keep WebSockets open after a change (seconds)', 1, 2592000, 'closed at once', 'Otherwise every saved change disconnects them.'),
  n('streamBufferKb', 'WebSocket buffer (KiB)', 1, 16384, '32', 'Needs Caddy v2.11.3 or later.'),
  n('readBufferKb', 'Read buffer per connection (KiB)', 1, 16384, '4'),
  n('writeBufferKb', 'Write buffer per connection (KiB)', 1, 16384, '4'),
  { key: 'verboseLogs', label: 'Log every step of proxied requests', kind: 'switch', hint: 'Many extra lines in the Caddy log, and only while Caddy log level is Debug (Settings › Caddy). For troubleshooting.' },
];

export const REWRITE_FIELDS: OptionField[] = [
  { key: 'rewriteMethod', label: 'Method', kind: 'text', placeholder: 'unchanged', hint: 'With GET or HEAD the request body is not sent.' },
  { key: 'rewriteUri', label: 'Path and query', kind: 'text', placeholder: '/v2{http.request.uri}', hint: '{http.request.uri} is the original path and query.' },
];

export const newBalancing = (): ProxyBalancing => ({ retryMethods: [], retryStatuses: [] });
export const newPassiveHealthCheck = (): PassiveHealthCheck => ({ enabled: false, failDurationSeconds: 30, maxFails: 3, unhealthyStatus: [] });
export const newDynamicUpstreams = (kind: DynamicUpstreams['kind'] = 'a'): DynamicUpstreams => ({ kind, scheme: 'http', name: '', port: 80, ipVersion: 'any' });

/** Members that are never null on the server: what an empty field stands for. */
const DEFAULTS = {
  httpVersion: 'auto', proxyProtocol: 'none', renegotiation: 'never', forwardProxy: 'environment', disableKeepAlive: false, disableCompression: false, verboseLogs: false,
} as const;

export const newUpstreamOptions = (): UpstreamOptions => ({ ...DEFAULTS, resolvers: [], plainHttpPorts: [], tlsCurves: [], additionalDynamic: [] });

/** The options as OptionFields expects them: a default is an empty field. */
export const optionValues = (o: object): Record<string, unknown> =>
  Object.fromEntries(Object.entries(o).map(([k, v]) => [k, k in DEFAULTS && v === DEFAULTS[k as keyof typeof DEFAULTS] ? null : v]));

const NUMBER_LISTS = ['plainHttpPorts', 'retryStatuses', 'unhealthyStatus'];

/** The other way round. Entries of number lists that are no whole number are dropped. */
export const optionPatch = (key: string, value: unknown): Record<string, unknown> => {
  if (value == null && key in DEFAULTS) return { [key]: DEFAULTS[key as keyof typeof DEFAULTS] };
  if (NUMBER_LISTS.includes(key)) return { [key]: (value as (string | number)[]).map(Number).filter((x) => Number.isInteger(x)) };
  return { [key]: value };
};

/** Fills members the server left out because they were null or empty. */
export const toUpstreamOptions = (o: UpstreamOptions | null | undefined): UpstreamOptions | null =>
  o ? { ...newUpstreamOptions(), ...o, resolvers: o.resolvers ?? [], plainHttpPorts: o.plainHttpPorts ?? [], tlsCurves: o.tlsCurves ?? [], additionalDynamic: o.additionalDynamic ?? [] } : null;

/** Copies for a duplicated host: stored secrets stay with the original. */
export const withoutStoredPassword = (o: UpstreamOptions | null | undefined) => (o ? { ...o, hasForwardProxyPassword: false } : o);
export const withoutStoredSecret = (b: ProxyBalancing | null | undefined) => (b ? { ...b, hasCookieSecret: false } : b);

const inRange = (v: number | null | undefined, min: number, max: number) => v == null || (Number.isInteger(v) && v >= min && v <= max);

/** Client-side mirror of the most common mistakes (ModelValidation.ValidateProxyOptions checks everything). */
export function validateProxyOptions(h: SiteHostFields, e: FieldErrors) {
  if ((h.loadBalancing === 'header' || h.loadBalancing === 'query') && !h.balancing?.hashKey?.trim())
    e['balancing.hashKey'] = h.loadBalancing === 'header' ? 'Enter the name of the request header.' : 'Enter the name of the query parameter.';
  if (h.loadBalancing === 'weightedRoundRobin' && h.upstreams.length > 0 && h.upstreams.every((u) => u.weight === 0)) e.upstreams = 'At least one upstream needs a weight above 0.';
  checkRanges(retryFields(true), h.balancing, 'balancing', e);
  if (h.healthCheck.enabled) checkRanges(HEALTH_FIELDS, h.healthCheck, 'healthCheck', e);
  if (h.healthCheck.enabled && h.upstreamOptions?.dynamic) e['healthCheck.enabled'] = 'Caddy does not run active health checks for upstreams found in DNS. Turn off the check, or list the upstreams.';
  if (h.healthCheck.enabled && h.upstreamOptions && h.upstreamOptions.proxyProtocol !== 'none')
    e['healthCheck.enabled'] = 'The active health check always fails with the PROXY protocol. Turn off one of them, or use the passive health check.';
  if (h.passiveHealthCheck?.enabled) checkRanges(PASSIVE_FIELDS, h.passiveHealthCheck, 'passiveHealthCheck', e, ['maxFails', 'failDurationSeconds']);
  validateUpstreamOptions(h.upstreamOptions, 'upstreamOptions', e);
  h.locations.forEach((l, i) => validateUpstreamOptions(l.upstreamOptions, `locations.${i}.upstreamOptions`, e));
}

function checkRanges(fields: OptionField[], values: object | null | undefined, prefix: string, e: FieldErrors, required: string[] = []) {
  if (!values) return;
  for (const f of fields) {
    if (f.kind !== 'number') continue;
    const v = (values as Record<string, unknown>)[f.key] as number | null | undefined;
    if (!inRange(v, f.min, f.max) || (v == null && required.includes(f.key))) e[`${prefix}.${f.key}`] = `Enter ${f.min} to ${f.max}${required.includes(f.key) ? '' : ', or leave empty'}.`;
  }
}

function validateUpstreamOptions(o: UpstreamOptions | null | undefined, prefix: string, e: FieldErrors) {
  if (!o) return;
  for (const fields of [CONNECTION_FIELDS, tlsFields([], false), STREAMING_FIELDS]) checkRanges(fields, o, prefix, e);
  [o.dynamic, ...(o.dynamic ? (o.additionalDynamic ?? []) : [])].forEach((d, i) => {
    if (!d) return;
    const p = `${prefix}.${i === 0 ? 'dynamic' : `additionalDynamic.${i - 1}`}`;
    if (!d.name.trim()) e[`${p}.name`] = 'Enter the DNS name to look up.';
    if (d.kind === 'a' && !(Number.isInteger(d.port) && d.port >= 1 && d.port <= 65535)) e[`${p}.port`] = 'Port must be between 1 and 65535.';
  });
  if (o.forwardProxy === 'url' && !/^(https?|socks5):\/\/[^\s/]+\/?$/i.test(o.forwardProxyUrl?.trim() ?? '')) e[`${prefix}.forwardProxyUrl`] = 'Enter the proxy as a URL, for example http://proxy.corp.local:8080.';
  if (o.rewriteUri?.trim() && !/^[/?{]\S*$/.test(o.rewriteUri.trim())) e[`${prefix}.rewriteUri`] = 'Start with / or ?, without spaces.';
  if (o.trustedCaPem?.trim() && !o.trustedCaPem.includes('-----BEGIN CERTIFICATE-----')) e[`${prefix}.trustedCaPem`] = 'Paste the CA certificate in PEM form (-----BEGIN CERTIFICATE-----).';
}

export const healthDetails = (h: HealthCheck): HealthCheck => ({ ...h, headers: (h.headers ?? []).map((o) => ({ ...o, name: o.name.trim() })) });
