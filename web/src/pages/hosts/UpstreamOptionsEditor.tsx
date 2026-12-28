import { useState, type ReactNode } from 'react';
import { ChevronRight } from 'lucide-react';
import { useCertificates } from '@/api/hooks';
import type { DynamicUpstreams, HeaderOp, PassiveHealthCheck, ProxyBalancing, SiteHostFields, Upstream, UpstreamOptions } from '@/api/types';
import { useAuth } from '@/auth';
import { Badge, Callout, ChipInput, Field, Input, KeyValueEditor, NumberInput, Select, SwitchField, Textarea } from '@/components/ui';
import { cn } from '@/lib/cn';
import type { FieldErrors } from '@/lib/validation';
import { countSet, FALLBACK_POLICIES, newBalancing, newDynamicUpstreams, newPassiveHealthCheck, newUpstreamOptions, RETRY_METHODS } from './upstreamOptions';

/** Collapsed group of optional fields. Shows how many are set, and opens by itself when one of them has an error. */
export function OptionGroup({ title, description, set, error, children }: { title: string; description?: ReactNode; set: number; error?: boolean; children: ReactNode }) {
  const [open, setOpen] = useState(false);
  // Opened by an error, it stays open when the error is gone: the field being corrected must not disappear.
  if (error && !open) setOpen(true);
  return (
    <div className="rounded-md border border-border">
      <button
        type="button"
        aria-expanded={open}
        onClick={() => setOpen(!open)}
        className="flex w-full items-center gap-2 rounded-md px-3 py-2 text-left hover:bg-surface-2"
      >
        <ChevronRight size={14} aria-hidden className={cn('shrink-0 text-fg-subtle transition-transform', open && 'rotate-90')} />
        <span className="text-sm font-medium text-fg">{title}</span>
        {description && <span className="hidden min-w-0 truncate text-xs text-fg-subtle sm:inline">{description}</span>}
        <span className="flex-1" />
        {error ? <Badge tone="danger">Check</Badge> : set > 0 && <Badge tone="info">{set} set</Badge>}
      </button>
      {open && <div className="flex flex-col gap-4 border-t border-border p-3">{children}</div>}
    </div>
  );
}

const hasError = (errors: FieldErrors, prefix: string, keys: string[]) => Object.keys(errors).some((e) => keys.some((k) => e === `${prefix}.${k}` || e.startsWith(`${prefix}.${k}.`)));

/** Number that may stay empty (null = the default shown as placeholder). */
function OptionalNumber({ label, value, onChange, placeholder, hint, error }: { label: string; value?: number | null; onChange: (v: number | null) => void; placeholder?: string; hint?: ReactNode; error?: string }) {
  return (
    <Field label={label} hint={hint} error={error}>
      <NumberInput placeholder={placeholder} value={value} onValueChange={(v) => onChange(Number.isNaN(v) ? null : v)} />
    </Field>
  );
}

const codes = (list: string[]) => list.map(Number).filter((n) => Number.isInteger(n));

// ---------------------------------------------------------------- load balancing

type HostSetter = <K extends keyof SiteHostFields>(key: K, value: SiteHostFields[K]) => void;

/** Fields that belong to the chosen load balancing policy. */
export function PolicyFields({ form, set, errors }: { form: SiteHostFields; set: HostSetter; errors: FieldErrors }) {
  const b = form.balancing ?? newBalancing();
  const update = (patch: Partial<ProxyBalancing>) => set('balancing', { ...b, ...patch });
  const policy = form.loadBalancing;
  const keyed = policy === 'header' || policy === 'query';
  if (policy === 'randomChoose')
    return (
      <div className="max-w-sm">
        <OptionalNumber label="Upstreams to compare" placeholder="2" value={b.randomChoose} onChange={(v) => update({ randomChoose: v })} error={errors['balancing.randomChoose']} hint="This many random upstreams are picked; the one with the fewest open requests gets the request." />
      </div>
    );
  if (!keyed && policy !== 'cookie') return null;
  return (
    <div className="grid gap-4 sm:grid-cols-2">
      {keyed && (
        <Field label={policy === 'header' ? 'Request header' : 'Query parameter'} required error={errors['balancing.hashKey']} hint="Requests with the same value go to the same upstream.">
          <Input mono placeholder={policy === 'header' ? 'X-Tenant' : 'session'} value={b.hashKey ?? ''} onChange={(e) => update({ hashKey: e.target.value })} />
        </Field>
      )}
      {policy === 'cookie' && (
        <>
          <Field label="Cookie name" error={errors['balancing.cookieName']}>
            <Input mono placeholder="lb" value={b.cookieName ?? ''} onChange={(e) => update({ cookieName: e.target.value })} />
          </Field>
          <OptionalNumber label="Cookie lifetime (seconds)" placeholder="until the browser closes" value={b.cookieMaxAgeSeconds} onChange={(v) => update({ cookieMaxAgeSeconds: v })} error={errors['balancing.cookieMaxAgeSeconds']} />
        </>
      )}
      <Field label={`Without the ${policy === 'cookie' ? 'cookie' : policy === 'header' ? 'header' : 'parameter'}`} error={errors['balancing.fallback']}>
        <Select value={b.fallback ?? 'random'} onChange={(e) => update({ fallback: e.target.value === 'random' ? null : (e.target.value as ProxyBalancing['fallback']) })}>
          {FALLBACK_POLICIES.map((p) => (
            <option key={p.value} value={p.value}>
              {p.label}
            </option>
          ))}
        </Select>
      </Field>
    </div>
  );
}

export function RetryOptions({ form, set, errors, several }: { form: SiteHostFields; set: HostSetter; errors: FieldErrors; several: boolean }) {
  const b = form.balancing ?? newBalancing();
  const update = (patch: Partial<ProxyBalancing>) => set('balancing', { ...b, ...patch });
  const keys = ['retries', 'tryDurationSeconds', 'tryIntervalMs', 'retryMethods', 'retryStatuses'] as const;
  return (
    <OptionGroup title="Retries" description="When an upstream cannot be reached or fails" set={countSet(b, keys)} error={hasError(errors, 'balancing', [...keys])}>
      <div className="grid gap-4 sm:grid-cols-3">
        <OptionalNumber label="Try for (seconds)" placeholder={several ? '5' : 'no retries'} value={b.tryDurationSeconds} onChange={(v) => update({ tryDurationSeconds: v })} error={errors['balancing.tryDurationSeconds']} hint="0 = no time limit is set; without a number of retries, nothing is retried." />
        <OptionalNumber label="Most retries" placeholder="no limit" value={b.retries} onChange={(v) => update({ retries: v })} error={errors['balancing.retries']} />
        <OptionalNumber label="Wait between tries (ms)" placeholder="250" value={b.tryIntervalMs} onChange={(v) => update({ tryIntervalMs: v })} error={errors['balancing.tryIntervalMs']} />
      </div>
      <Field label="Also retry these methods after a broken connection" error={errors['balancing.retryMethods']} hint="GET is always retried, and so is any request that never reached an upstream. POST and PATCH are not offered: the upstream may already have carried them out. A request body can only be sent again when it fits into the request buffer (Streaming and buffers).">
        <div className="flex flex-wrap gap-4 text-sm text-fg">
          {RETRY_METHODS.map((m) => (
            <label key={m} className="flex items-center gap-2">
              <input
                type="checkbox"
                className="accent-accent"
                checked={b.retryMethods.includes(m)}
                onChange={(e) => update({ retryMethods: e.target.checked ? [...b.retryMethods, m] : b.retryMethods.filter((x) => x !== m) })}
              />
              <span className="mono">{m}</span>
            </label>
          ))}
        </div>
      </Field>
      <Field label="Also retry on these status codes" error={errors['balancing.retryStatuses']} hint="For GET and the methods above. 429 and 500–599, for example 502 and 503. Needs Caddy v2.11.3 or later.">
        <ChipInput value={b.retryStatuses.map(String)} onChange={(v) => update({ retryStatuses: codes(v) })} placeholder="503" validate={(s) => (/^(429|5\d\d)$/.test(s) ? null : 'only 429 and 500–599')} />
      </Field>
    </OptionGroup>
  );
}

// ---------------------------------------------------------------- health checks

export function HealthCheckDetails({ form, set, errors }: { form: SiteHostFields; set: HostSetter; errors: FieldErrors }) {
  const h = form.healthCheck;
  const update = (patch: Partial<SiteHostFields['healthCheck']>) => set('healthCheck', { ...h, ...patch });
  const keys = ['method', 'port', 'headers', 'body', 'expectBody', 'maxSizeKb', 'followRedirects', 'passes', 'fails'] as const;
  return (
    <OptionGroup title="More check options" description="Method, port, headers, expected text, number of results" set={countSet(h, keys)} error={hasError(errors, 'healthCheck', [...keys])}>
      <div className="grid gap-4 sm:grid-cols-2">
        <Field label="Method" error={errors['healthCheck.method']}>
          <Input mono placeholder="GET" value={h.method ?? ''} onChange={(e) => update({ method: e.target.value })} />
        </Field>
        <OptionalNumber label="Port" placeholder="the upstream's port" value={h.port} onChange={(v) => update({ port: v })} error={errors['healthCheck.port']} />
        <OptionalNumber label="Failed checks before “down”" placeholder="1" value={h.fails} onChange={(v) => update({ fails: v })} error={errors['healthCheck.fails']} />
        <OptionalNumber label="Passed checks before “up”" placeholder="1" value={h.passes} onChange={(v) => update({ passes: v })} error={errors['healthCheck.passes']} />
        <Field label="Expected text (regular expression)" error={errors['healthCheck.expectBody']} hint="The response body must match, for example status: (ok|ready).">
          <Input mono value={h.expectBody ?? ''} onChange={(e) => update({ expectBody: e.target.value })} />
        </Field>
        <OptionalNumber label="Read at most (KiB)" placeholder="no limit" value={h.maxSizeKb} onChange={(v) => update({ maxSizeKb: v })} error={errors['healthCheck.maxSizeKb']} />
      </div>
      <Field label="Request headers" hint="Every signed-in user of this console can read these values.">
        <KeyValueEditor<HeaderOp> rows={h.headers ?? []} onChange={(v) => update({ headers: v })} newRow={() => ({ action: 'set', name: '', value: '' })} nameLabel="Header" namePlaceholder="X-Probe" addLabel="Add header" errors={errors} errorPrefix="healthCheck.headers" />
      </Field>
      <Field label="Request body" error={errors['healthCheck.body']}>
        <Textarea mono rows={2} value={h.body ?? ''} onChange={(e) => update({ body: e.target.value })} />
      </Field>
      <SwitchField label="Follow redirects" description="Judge the page a redirect leads to instead of the redirect. The request still goes to the same upstream." checked={!!h.followRedirects} onChange={(v) => update({ followRedirects: v })} />
    </OptionGroup>
  );
}

export function PassiveCheckOptions({ form, set, errors }: { form: SiteHostFields; set: HostSetter; errors: FieldErrors }) {
  const p = form.passiveHealthCheck ?? newPassiveHealthCheck();
  const update = (patch: Partial<PassiveHealthCheck>) => set('passiveHealthCheck', { ...p, ...patch });
  return (
    <OptionGroup title="Passive health check" description="Take an upstream out after failed requests" set={p.enabled ? 1 : 0} error={hasError(errors, 'passiveHealthCheck', ['failDurationSeconds', 'maxFails', 'unhealthyStatus', 'unhealthyLatencyMs', 'maxRequests'])}>
      <SwitchField label="Count failed requests" checked={p.enabled} onChange={(v) => update({ enabled: v })} />
      <Callout tone="warning" title="Visitors can trigger this check">
        A request that makes a healthy backend drop the connection counts as a failure. Someone who repeats such a request can take every
        upstream out, and the host then answers 503 until the failures are forgotten. Prefer the active health check; if you use this one,
        keep the number of failures high.{form.upstreams.length === 1 && ' With a single upstream there is nothing to fail over to.'}
      </Callout>
      {p.enabled && (
        <div className="grid gap-4 sm:grid-cols-2">
          <Field label="Failures before “down”" error={errors['passiveHealthCheck.maxFails']}>
            <NumberInput min={1} value={p.maxFails} onValueChange={(v) => update({ maxFails: v })} />
          </Field>
          <Field label="Forget a failure after (seconds)" error={errors['passiveHealthCheck.failDurationSeconds']}>
            <NumberInput min={1} value={p.failDurationSeconds} onValueChange={(v) => update({ failDurationSeconds: v })} />
          </Field>
          <Field label="Status codes that count as failures" error={errors['passiveHealthCheck.unhealthyStatus']} hint="Codes such as 503, or 5 for any 5xx. Empty = only broken connections.">
            <ChipInput value={p.unhealthyStatus.map(String)} onChange={(v) => update({ unhealthyStatus: codes(v) })} placeholder="503" validate={(s) => (/^([1-5]|[1-5]\d\d)$/.test(s) ? null : 'a code 100–599, or 1–5')} />
          </Field>
          <OptionalNumber label="Slower than this is a failure (ms)" placeholder="off" value={p.unhealthyLatencyMs} onChange={(v) => update({ unhealthyLatencyMs: v })} error={errors['passiveHealthCheck.unhealthyLatencyMs']} />
          <OptionalNumber label="Most open requests per upstream" placeholder="no limit" value={p.maxRequests} onChange={(v) => update({ maxRequests: v })} error={errors['passiveHealthCheck.maxRequests']} hint="An upstream with this many open requests gets no more until some finish." />
        </div>
      )}
    </OptionGroup>
  );
}

// ---------------------------------------------------------------- upstream options (host or location)

export function UpstreamOptionsEditor({
  value,
  onChange,
  upstreams,
  insecure,
  errors,
  prefix,
}: {
  value: UpstreamOptions | null | undefined;
  onChange: (next: UpstreamOptions) => void;
  upstreams: Upstream[];
  insecure: boolean;
  errors: FieldErrors;
  prefix: string;
}) {
  const { isAdmin } = useAuth();
  const certs = useCertificates();
  const o = value ?? newUpstreamOptions();
  const update = (patch: Partial<UpstreamOptions>) => onChange({ ...o, ...patch });
  const e = (key: string) => errors[`${prefix}.${key}`];
  const num = (key: NumberKey, label: string, placeholder?: string, hint?: ReactNode) => (
    <OptionalNumber key={key} label={label} placeholder={placeholder} hint={hint} value={o[key]} onChange={(v) => update({ [key]: v })} error={e(key)} />
  );
  const d = o.dynamic;
  const updateDynamic = (patch: Partial<DynamicUpstreams>) => update({ dynamic: { ...(d ?? newDynamicUpstreams()), ...patch } });
  const https = d ? d.scheme === 'https' : upstreams.some((u) => u.scheme === 'https');
  const custom = (certs.data ?? []).filter((c) => c.kind === 'custom');

  const connection = ['httpVersion', 'dialTimeoutSeconds', 'responseHeaderTimeoutSeconds', 'readTimeoutSeconds', 'writeTimeoutSeconds', 'disableKeepAlive', 'keepAliveIdleSeconds', 'maxIdleConnsPerHost', 'maxConnsPerHost', 'maxResponseHeaderKb', 'disableCompression', 'proxyProtocol', 'localAddress', 'resolvers'] as const;
  const tls = ['trustedCaPem', 'clientCertificateId', 'serverName', 'tlsHandshakeTimeoutSeconds', 'renegotiation'] as const;
  const streaming = ['flushIntervalMs', 'requestBuffersKb', 'responseBuffersKb', 'streamTimeoutSeconds', 'streamCloseDelaySeconds', 'streamBufferKb'] as const;
  const rewrite = ['rewriteMethod', 'rewriteUri'] as const;
  const err = (keys: readonly string[]) => hasError(errors, prefix, [...keys]);

  return (
    <div className="flex flex-col gap-2">
      <OptionGroup title="Connection" description="Timeouts, limits, HTTP version, PROXY protocol, DNS servers" set={countSet(o, connection)} error={err(connection)}>
        <div className="grid gap-4 sm:grid-cols-2">
          <Field label="HTTP version" error={e('httpVersion')}>
            <Select value={o.httpVersion} onChange={(ev) => update({ httpVersion: ev.target.value as UpstreamOptions['httpVersion'] })}>
              <option value="auto">Automatic (1.1; 2 with https)</option>
              <option value="http1">HTTP/1.1 only</option>
              <option value="h2c">HTTP/2 without TLS (h2c)</option>
              <option value="http3">HTTP/3 only (experimental in Caddy)</option>
            </Select>
          </Field>
          <Field label="PROXY protocol" error={e('proxyProtocol')} hint="Tells the upstream the client's address before the request. The upstream must expect it, or every request fails.">
            <Select value={o.proxyProtocol} onChange={(ev) => update({ proxyProtocol: ev.target.value as UpstreamOptions['proxyProtocol'] })}>
              <option value="none">Off</option>
              <option value="v1">Version 1 (text)</option>
              <option value="v2">Version 2 (binary)</option>
            </Select>
          </Field>
          {num('dialTimeoutSeconds', 'Connect timeout (seconds)', '3')}
          {num('responseHeaderTimeoutSeconds', 'Response timeout (seconds)', 'none', 'Until the upstream starts to answer. The client then gets 504.')}
          {num('readTimeoutSeconds', 'Read timeout (seconds)', 'none', 'Longest pause while the upstream sends. Also cuts quiet WebSockets and event streams.')}
          {num('writeTimeoutSeconds', 'Write timeout (seconds)', 'none')}
          {num('maxConnsPerHost', 'Most connections per upstream', 'no limit', 'Further requests wait for a free connection.')}
          {num('maxIdleConnsPerHost', 'Idle connections kept per upstream', '32')}
          {num('keepAliveIdleSeconds', 'Close idle connections after (seconds)', '120', 'Set it below the idle timeout of the upstream if requests sometimes fail with 502.')}
          {num('maxResponseHeaderKb', 'Largest response headers (KiB)', '10240')}
          <Field label="Source address" error={e('localAddress')} hint="IP address of this server the connections come from.">
            <Input mono placeholder="chosen by Windows" value={o.localAddress ?? ''} onChange={(ev) => update({ localAddress: ev.target.value })} />
          </Field>
          <Field label="DNS servers" error={e('resolvers')} hint="Used for the names of these upstreams instead of the DNS servers of Windows.">
            <ChipInput value={o.resolvers} onChange={(v) => update({ resolvers: v })} placeholder="10.0.0.10" />
          </Field>
        </div>
        <SwitchField label="New connection for every request" description="Turns keep-alive off. Slower; only for upstreams that cannot reuse connections." checked={o.disableKeepAlive} onChange={(v) => update({ disableKeepAlive: v })} />
        <SwitchField label="Do not ask the upstream for compression" description="Caddy asks for gzip when the client did not, and unpacks the answer. Turn this on for upstreams that compress wrongly." checked={o.disableCompression} onChange={(v) => update({ disableCompression: v })} />
      </OptionGroup>

      {(https || err(tls)) && (
        <OptionGroup title="TLS to the upstreams" description="Own CA, client certificate, server name" set={countSet(o, tls)} error={err(tls)}>
          <Field label="Trusted CA certificates (PEM)" error={e('trustedCaPem')} hint={insecure ? 'Has no effect while “Skip upstream certificate verification” is on.' : 'The upstream certificate must come from one of these CAs, instead of those Windows trusts. A self-signed certificate can be pasted here as well.'}>
            <Textarea mono rows={4} spellCheck={false} placeholder="-----BEGIN CERTIFICATE-----" value={o.trustedCaPem ?? ''} onChange={(ev) => update({ trustedCaPem: ev.target.value })} />
          </Field>
          <div className="grid gap-4 sm:grid-cols-2">
            <Field label="Server name" error={e('serverName')} hint="Sent as SNI, and the name the certificate must be valid for.">
              <Input mono placeholder="the upstream's host name" value={o.serverName ?? ''} onChange={(ev) => update({ serverName: ev.target.value })} />
            </Field>
            <Field label="Client certificate" error={e('clientCertificateId')} hint="For upstreams that ask for one. Add it under Certificates.">
              <Select value={o.clientCertificateId ?? ''} onChange={(ev) => update({ clientCertificateId: ev.target.value || null })}>
                <option value="">None</option>
                {custom.map((c) => (
                  <option key={c.id} value={c.id}>
                    {c.name}
                  </option>
                ))}
                {o.clientCertificateId && !custom.some((c) => c.id === o.clientCertificateId) && <option value={o.clientCertificateId}>(deleted certificate)</option>}
              </Select>
            </Field>
            <Field label="Renegotiation" error={e('renegotiation')} hint="TLS 1.2 only. IIS needs “Once” when it asks for a client certificate for a part of a site.">
              <Select value={o.renegotiation} onChange={(ev) => update({ renegotiation: ev.target.value as UpstreamOptions['renegotiation'] })}>
                <option value="never">Never</option>
                <option value="once">Once</option>
                <option value="freely">Any number of times</option>
              </Select>
            </Field>
            {num('tlsHandshakeTimeoutSeconds', 'Handshake timeout (seconds)', 'none')}
          </div>
        </OptionGroup>
      )}

      <OptionGroup title="Forward proxy" description="Reach the upstreams through another proxy" set={o.forwardProxy === 'environment' ? 0 : 1} error={err(['forwardProxyUrl', 'forwardProxyPassword', 'forwardProxy'])}>
        <Field label="Connect" className="max-w-md">
          <Select value={o.forwardProxy} onChange={(ev) => update({ forwardProxy: ev.target.value as UpstreamOptions['forwardProxy'] })}>
            <option value="environment">As set under Settings › Updates</option>
            <option value="none">Always directly</option>
            <option value="url">Through this proxy</option>
          </Select>
        </Field>
        {o.forwardProxy === 'url' && (
          <div className="grid gap-4 sm:grid-cols-2">
            <Field label="Proxy URL" required error={e('forwardProxyUrl')} hint="http, https or socks5. Put a user name before an @.">
              <Input mono placeholder="http://user@proxy.corp.local:8080" value={o.forwardProxyUrl ?? ''} onChange={(ev) => update({ forwardProxyUrl: ev.target.value })} />
            </Field>
            <Field label="Proxy password" error={e('forwardProxyPassword')} hint="Stored encrypted and never shown again. Changing the URL removes the stored password.">
              <Input type="password" autoComplete="new-password" placeholder={o.hasForwardProxyPassword ? 'unchanged' : 'none'} value={o.forwardProxyPassword ?? ''} onChange={(ev) => update({ forwardProxyPassword: ev.target.value || null })} />
            </Field>
            {o.hasForwardProxyPassword && (
              <SwitchField label="Remove the stored password" checked={o.forwardProxyPassword === ''} onChange={(v) => update({ forwardProxyPassword: v ? '' : null })} />
            )}
          </div>
        )}
      </OptionGroup>

      <OptionGroup title="Streaming and buffers" description="Event streams, WebSockets, slow clients" set={countSet(o, streaming)} error={err(streaming)}>
        <div className="grid gap-4 sm:grid-cols-2">
          {num('flushIntervalMs', 'Send to the client every (ms)', 'when a buffer is full', '-1 = pass on every write at once. Event streams and responses of unknown length are always passed on at once.')}
          {num('requestBuffersKb', 'Request buffer (KiB)', 'none', 'The upstream gets the request only when it is complete or the buffer is full. Uses memory.')}
          {num('responseBuffersKb', 'Response buffer (KiB)', 'none', 'Frees the upstream quickly when clients are slow. Delays event streams.')}
          {num('streamTimeoutSeconds', 'Close WebSockets after (seconds)', 'never')}
          {num('streamCloseDelaySeconds', 'Keep WebSockets open after a change (seconds)', 'closed at once', 'Otherwise every saved change disconnects them.')}
          {num('streamBufferKb', 'WebSocket buffer (KiB)', '32', 'Needs Caddy v2.11.3 or later.')}
        </div>
      </OptionGroup>

      <OptionGroup title="Rewrite the request" description="Another method or path for the upstream" set={countSet(o, rewrite)} error={err(rewrite)}>
        <div className="grid gap-4 sm:grid-cols-2">
          <Field label="Method" error={e('rewriteMethod')} hint="With GET or HEAD the request body is not sent.">
            <Input mono placeholder="unchanged" value={o.rewriteMethod ?? ''} onChange={(ev) => update({ rewriteMethod: ev.target.value })} />
          </Field>
          <Field label="Path and query" error={e('rewriteUri')} hint="{http.request.uri} is the original path and query.">
            <Input mono placeholder="/v2{http.request.uri}" value={o.rewriteUri ?? ''} onChange={(ev) => update({ rewriteUri: ev.target.value })} />
          </Field>
        </div>
      </OptionGroup>

      <OptionGroup title="Upstreams from DNS" description="Look the upstreams up while requests are served" set={d ? 1 : 0} error={err(['dynamic'])}>
        <Field label="Find the upstreams with" className="max-w-md" hint={isAdmin ? undefined : 'Only administrators can use SRV records.'}>
          <Select value={d?.kind ?? ''} onChange={(ev) => (ev.target.value ? updateDynamic({ kind: ev.target.value as DynamicUpstreams['kind'] }) : update({ dynamic: null }))}>
            <option value="">The list above</option>
            <option value="a">All addresses of a name (A and AAAA records)</option>
            <option value="srv" disabled={!isAdmin && d?.kind !== 'srv'}>
              SRV records
            </option>
          </Select>
        </Field>
        {d && (
          <>
            <div className="grid gap-4 sm:grid-cols-2">
              <Field label="DNS name" required error={e('dynamic.name')}>
                <Input mono placeholder={d.kind === 'srv' ? '_http._tcp.app.corp.local' : 'app.corp.local'} value={d.name} onChange={(ev) => updateDynamic({ name: ev.target.value })} />
              </Field>
              <Field label="Scheme" error={e('dynamic.scheme')}>
                <Select value={d.scheme} onChange={(ev) => updateDynamic({ scheme: ev.target.value as DynamicUpstreams['scheme'] })}>
                  <option value="http">http</option>
                  <option value="https">https</option>
                </Select>
              </Field>
              {d.kind === 'a' ? (
                <>
                  <Field label="Port" required error={e('dynamic.port')}>
                    <NumberInput min={1} max={65535} value={d.port} onValueChange={(v) => updateDynamic({ port: v })} />
                  </Field>
                  <Field label="Addresses">
                    <Select value={d.ipVersion} onChange={(ev) => updateDynamic({ ipVersion: ev.target.value as DynamicUpstreams['ipVersion'] })}>
                      <option value="any">IPv4 and IPv6</option>
                      <option value="v4">IPv4 only</option>
                      <option value="v6">IPv6 only</option>
                    </Select>
                  </Field>
                </>
              ) : (
                <OptionalNumber label="Keep the last answer for (seconds)" placeholder="off" value={d.gracePeriodSeconds} onChange={(v) => updateDynamic({ gracePeriodSeconds: v })} error={e('dynamic.gracePeriodSeconds')} hint="When a lookup fails." />
              )}
              <OptionalNumber label="Look up again after (seconds)" placeholder="60" value={d.refreshSeconds} onChange={(v) => updateDynamic({ refreshSeconds: v })} error={e('dynamic.refreshSeconds')} />
            </div>
            <p className="text-xs text-fg-subtle">
              The upstreams in the list above are used only while the lookup fails; the list may be empty. The active health check does not
              run for upstreams from DNS.
            </p>
          </>
        )}
      </OptionGroup>
    </div>
  );
}

type NumberKey = {
  [K in keyof UpstreamOptions]-?: NonNullable<UpstreamOptions[K]> extends number ? K : never;
}[keyof UpstreamOptions];
