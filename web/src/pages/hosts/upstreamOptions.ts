import type { DynamicUpstreams, HealthCheck, LoadBalancingPolicy, PassiveHealthCheck, ProxyBalancing, SiteHostFields, UpstreamOptions } from '@/api/types';
import type { FieldErrors } from '@/lib/validation';

/** Policies for requests without the header, parameter or cookie (ModelValidation). */
export const FALLBACK_POLICIES: { value: LoadBalancingPolicy; label: string }[] = [
  { value: 'random', label: 'Random' },
  { value: 'roundRobin', label: 'Round robin' },
  { value: 'leastConn', label: 'Least connections' },
  { value: 'first', label: 'First available' },
  { value: 'ipHash', label: 'Client IP hash' },
];

/** CaddyConfigGenerator.RetryableMethods. */
export const RETRY_METHODS = ['HEAD', 'OPTIONS', 'PUT', 'DELETE'];

export const newBalancing = (): ProxyBalancing => ({ retryMethods: [], retryStatuses: [] });
export const newPassiveHealthCheck = (): PassiveHealthCheck => ({ enabled: false, failDurationSeconds: 30, maxFails: 3, unhealthyStatus: [] });
export const newDynamicUpstreams = (): DynamicUpstreams => ({ kind: 'a', scheme: 'http', name: '', port: 80, ipVersion: 'any' });
export const newUpstreamOptions = (): UpstreamOptions => ({
  httpVersion: 'auto',
  disableKeepAlive: false,
  disableCompression: false,
  proxyProtocol: 'none',
  resolvers: [],
  renegotiation: 'never',
  forwardProxy: 'environment',
});

/** Values that mean "not set" in the option objects. */
const UNSET: unknown[] = [undefined, null, '', false, 'auto', 'none', 'never', 'environment'];

/** How many of the fields differ from the default (shown on the collapsed group). */
export function countSet<T extends object>(value: T, keys: readonly (keyof T)[]): number {
  return keys.filter((k) => {
    const v = value[k];
    return Array.isArray(v) ? v.length > 0 : !UNSET.includes(v);
  }).length;
}

/** Fills members the server left out because they were null or empty. */
export const toUpstreamOptions = (o: UpstreamOptions | null | undefined): UpstreamOptions | null => (o ? { ...newUpstreamOptions(), ...o, resolvers: o.resolvers ?? [] } : null);

/** Copy for a duplicated host: the stored proxy password stays with the original. */
export const withoutStoredPassword = (o: UpstreamOptions | null | undefined) => (o ? { ...o, hasForwardProxyPassword: false } : o);

const inRange = (v: number | null | undefined, min: number, max: number) => v == null || (Number.isInteger(v) && v >= min && v <= max);

/** Client-side mirror of the most common mistakes (ModelValidation.ValidateProxyOptions checks everything). */
export function validateProxyOptions(h: SiteHostFields, e: FieldErrors) {
  if ((h.loadBalancing === 'header' || h.loadBalancing === 'query') && !h.balancing?.hashKey?.trim())
    e['balancing.hashKey'] = h.loadBalancing === 'header' ? 'Enter the name of the request header.' : 'Enter the name of the query parameter.';
  if (h.loadBalancing === 'weightedRoundRobin' && h.upstreams.length > 0 && h.upstreams.every((u) => u.weight === 0)) e.upstreams = 'At least one upstream needs a weight above 0.';
  const b = h.balancing;
  if (b && !inRange(b.retries, 0, 100)) e['balancing.retries'] = 'Enter 0 to 100, or leave empty.';
  if (b && !inRange(b.tryDurationSeconds, 0, 600)) e['balancing.tryDurationSeconds'] = 'Enter 0 to 600 seconds, or leave empty.';
  if (h.healthCheck.enabled && h.upstreamOptions?.dynamic) e['healthCheck.enabled'] = 'Caddy does not run active health checks for upstreams found in DNS. Turn off the check, or list the upstreams.';
  if (h.healthCheck.enabled && h.upstreamOptions && h.upstreamOptions.proxyProtocol !== 'none')
    e['healthCheck.enabled'] = 'The active health check always fails with the PROXY protocol. Turn off one of them, or use the passive health check.';
  const p = h.passiveHealthCheck;
  if (p?.enabled && !(Number.isInteger(p.maxFails) && p.maxFails >= 1)) e['passiveHealthCheck.maxFails'] = 'Enter 1 or more.';
  if (p?.enabled && !(Number.isInteger(p.failDurationSeconds) && p.failDurationSeconds >= 1)) e['passiveHealthCheck.failDurationSeconds'] = 'Enter 1 to 86400 seconds.';
  validateUpstreamOptions(h.upstreamOptions, 'upstreamOptions', e);
  h.locations.forEach((l, i) => validateUpstreamOptions(l.upstreamOptions, `locations.${i}.upstreamOptions`, e));
}

function validateUpstreamOptions(o: UpstreamOptions | null | undefined, prefix: string, e: FieldErrors) {
  if (!o) return;
  if (o.dynamic && !o.dynamic.name.trim()) e[`${prefix}.dynamic.name`] = 'Enter the DNS name to look up.';
  if (o.dynamic?.kind === 'a' && !inRange(o.dynamic.port ?? Number.NaN, 1, 65535)) e[`${prefix}.dynamic.port`] = 'Port must be between 1 and 65535.';
  if (o.forwardProxy === 'url' && !/^(https?|socks5):\/\/[^\s/]+\/?$/i.test(o.forwardProxyUrl?.trim() ?? '')) e[`${prefix}.forwardProxyUrl`] = 'Enter the proxy as a URL, for example http://proxy.corp.local:8080.';
  if (o.rewriteUri?.trim() && !/^[/?{]\S*$/.test(o.rewriteUri.trim())) e[`${prefix}.rewriteUri`] = 'Start with / or ?, without spaces.';
  if (o.trustedCaPem?.trim() && !o.trustedCaPem.includes('-----BEGIN CERTIFICATE-----')) e[`${prefix}.trustedCaPem`] = 'Paste the CA certificate in PEM form (-----BEGIN CERTIFICATE-----).';
}

export const healthDetails = (h: HealthCheck): HealthCheck => ({ ...h, headers: (h.headers ?? []).map((o) => ({ ...o, name: o.name.trim() })) });
