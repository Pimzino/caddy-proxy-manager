import type { ReactNode } from 'react';
import { Plus, Trash2 } from 'lucide-react';
import { useCertificates } from '@/api/hooks';
import type { DynamicUpstreams, HeaderOp, PassiveHealthCheck, ProxyBalancing, SiteHostFields, Upstream, UpstreamOptions } from '@/api/types';
import { useAuth } from '@/auth';
import { countSet, OptionFields, OptionGroup, type OptionField } from '@/components/OptionFields';
import { Button, Callout, Field, Input, KeyValueEditor, NumberInput, Select, SwitchField, Textarea } from '@/components/ui';
import type { FieldErrors } from '@/lib/validation';
import {
  CONNECTION_FIELDS,
  FALLBACK_POLICIES,
  HEALTH_FIELDS,
  newBalancing,
  newDynamicUpstreams,
  newPassiveHealthCheck,
  newUpstreamOptions,
  optionPatch,
  optionValues,
  PASSIVE_FIELDS,
  retryFields,
  REWRITE_FIELDS,
  STREAMING_FIELDS,
  tlsFields,
} from './upstreamOptions';

const hasError = (errors: FieldErrors, prefix: string, keys: string[]) => Object.keys(errors).some((e) => keys.some((k) => e === `${prefix}.${k}` || e.startsWith(`${prefix}.${k}.`)));

/** A collapsed group whose fields all belong to `value`. */
function Fields<T extends object>({
  title,
  summary,
  fields,
  value,
  onChange,
  errors,
  prefix,
  children,
  extra = 0,
  extraKeys = [],
}: {
  title: string;
  summary: string;
  fields: OptionField[];
  value: T;
  onChange: (patch: Partial<T>) => void;
  errors: FieldErrors;
  prefix: string;
  /** Fields that need more than OptionFields offers, below the others. */
  children?: ReactNode;
  extra?: number;
  extraKeys?: string[];
}) {
  const values = optionValues(value);
  return (
    <OptionGroup title={title} summary={summary} count={countSet(fields, values) + extra} error={hasError(errors, prefix, [...fields.map((f) => f.key), ...extraKeys])}>
      <OptionFields fields={fields} values={values} onChange={(k, v) => onChange(optionPatch(k, v) as Partial<T>)} errors={errors} prefix={prefix} />
      {children}
    </OptionGroup>
  );
}

/** Password-like value: stored encrypted, never shown; undefined/null = unchanged, "" = remove. */
function StoredSecret({ label, removeLabel, hint, stored, value, onChange, error }: { label: string; removeLabel: string; hint: ReactNode; stored?: boolean; value?: string | null; onChange: (v: string | null) => void; error?: string }) {
  return (
    <>
      <Field label={label} error={error} hint={hint}>
        <Input type="password" autoComplete="new-password" placeholder={stored ? 'unchanged' : 'none'} value={value ?? ''} onChange={(e) => onChange(e.target.value || null)} />
      </Field>
      {stored && <SwitchField label={removeLabel} checked={value === ''} onChange={(v) => onChange(v ? '' : null)} />}
    </>
  );
}

// ---------------------------------------------------------------- load balancing

type HostSetter = <K extends keyof SiteHostFields>(key: K, value: SiteHostFields[K]) => void;

/** Fields that belong to the chosen load balancing policy. */
export function PolicyFields({ form, set, errors }: { form: SiteHostFields; set: HostSetter; errors: FieldErrors }) {
  const b = form.balancing ?? newBalancing();
  const update = (patch: Partial<ProxyBalancing>) => set('balancing', { ...b, ...patch });
  const policy = form.loadBalancing;
  const what = { header: 'header', query: 'parameter', cookie: 'cookie' }[policy as string];
  const fields: OptionField[] =
    policy === 'randomChoose'
      ? [{ key: 'randomChoose', label: 'Upstreams to compare', kind: 'number', min: 2, max: 100, placeholder: '2', hint: 'This many random upstreams are picked; the one with the fewest open requests gets the request.' }]
      : !what
        ? []
        : [
            ...(policy === 'cookie'
              ? ([
                  { key: 'cookieName', label: 'Cookie name', kind: 'text', placeholder: 'lb' },
                  { key: 'cookieMaxAgeSeconds', label: 'Cookie lifetime (seconds)', kind: 'number', min: 1, max: 31536000, placeholder: 'until the browser closes' },
                ] as OptionField[])
              : ([
                  { key: 'hashKey', label: policy === 'header' ? 'Request header' : 'Query parameter', kind: 'text', placeholder: policy === 'header' ? 'X-Tenant' : 'session', hint: 'Requests with the same value go to the same upstream.' },
                ] as OptionField[])),
            { key: 'fallback', label: `Without the ${what}`, kind: 'select', unset: 'Random', options: FALLBACK_POLICIES },
          ];
  if (!fields.length) return null;
  return (
    <>
      <OptionFields fields={fields} values={b as unknown as Record<string, unknown>} onChange={(k, v) => update({ [k]: v })} errors={errors} prefix="balancing" />
      {policy === 'cookie' && (
        <div className="grid gap-4 sm:grid-cols-2">
          <StoredSecret
            label="Cookie secret"
            removeLabel="Remove the stored secret"
            hint="The cookie names an upstream. With a secret, visitors cannot work out which one, or choose one themselves. Changing it gives everyone a new upstream once."
            stored={b.hasCookieSecret}
            value={b.cookieSecret}
            onChange={(v) => update({ cookieSecret: v })}
            error={errors['balancing.cookieSecret']}
          />
        </div>
      )}
    </>
  );
}

export function RetryOptions({ form, set, errors, several }: { form: SiteHostFields; set: HostSetter; errors: FieldErrors; several: boolean }) {
  const b = form.balancing ?? newBalancing();
  return (
    <Fields title="Retries" summary="when an upstream cannot be reached or fails" fields={retryFields(several)} value={b} onChange={(patch) => set('balancing', { ...b, ...patch })} errors={errors} prefix="balancing" />
  );
}

// ---------------------------------------------------------------- health checks

export function HealthCheckDetails({ form, set, errors }: { form: SiteHostFields; set: HostSetter; errors: FieldErrors }) {
  const h = form.healthCheck;
  const update = (patch: Partial<SiteHostFields['healthCheck']>) => set('healthCheck', { ...h, ...patch });
  return (
    <Fields
      title="More check options"
      summary="method, port, headers, expected text, number of results"
      fields={HEALTH_FIELDS}
      value={h}
      onChange={update}
      errors={errors}
      prefix="healthCheck"
      extra={(h.headers?.length ? 1 : 0) + (h.body ? 1 : 0)}
      extraKeys={['headers', 'body']}
    >
      <Field label="Request headers" hint="Every signed-in user of this console can read these values.">
        <KeyValueEditor<HeaderOp> rows={h.headers ?? []} onChange={(v) => update({ headers: v })} newRow={() => ({ action: 'set', name: '', value: '' })} nameLabel="Header" namePlaceholder="X-Probe" addLabel="Add header" errors={errors} errorPrefix="healthCheck.headers" />
      </Field>
      <Field label="Request body" error={errors['healthCheck.body']}>
        <Textarea mono rows={2} value={h.body ?? ''} onChange={(e) => update({ body: e.target.value })} />
      </Field>
    </Fields>
  );
}

export function PassiveCheckOptions({ form, set, errors }: { form: SiteHostFields; set: HostSetter; errors: FieldErrors }) {
  const p = form.passiveHealthCheck ?? newPassiveHealthCheck();
  const update = (patch: Partial<PassiveHealthCheck>) => set('passiveHealthCheck', { ...p, ...patch });
  return (
    <OptionGroup title="Passive health check" summary="take an upstream out after failed requests" count={p.enabled ? 1 : 0} error={hasError(errors, 'passiveHealthCheck', PASSIVE_FIELDS.map((f) => f.key))}>
      <SwitchField label="Count failed requests" checked={p.enabled} onChange={(v) => update({ enabled: v })} />
      <Callout tone="warning" title="Visitors can trigger this check">
        A request that makes a healthy backend drop the connection counts as a failure. Someone who repeats such a request can take every
        upstream out, and the host then answers 503 until the failures are forgotten. Prefer the active health check; if you use this one,
        keep the number of failures high.{form.upstreams.length === 1 && ' With a single upstream there is nothing to fail over to.'}
      </Callout>
      {p.enabled && <OptionFields fields={PASSIVE_FIELDS} values={optionValues(p)} onChange={(k, v) => update(optionPatch(k, v))} errors={errors} prefix="passiveHealthCheck" />}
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
  const certs = useCertificates();
  const o = value ?? newUpstreamOptions();
  const update = (patch: Partial<UpstreamOptions>) => onChange({ ...o, ...patch });
  const e = (key: string) => errors[`${prefix}.${key}`];
  const https = o.dynamic ? o.dynamic.scheme === 'https' : upstreams.some((u) => u.scheme === 'https');
  const certificates = (certs.data ?? []).filter((c) => c.kind === 'custom').map((c) => ({ value: c.id, label: c.name }));
  if (o.clientCertificateId && !certificates.some((c) => c.value === o.clientCertificateId)) certificates.push({ value: o.clientCertificateId, label: '(deleted certificate)' });
  const tls = tlsFields(certificates, insecure);
  const shared = { value: o, onChange: update, errors, prefix };

  return (
    <div className="flex flex-col gap-2">
      <Fields {...shared} title="Connection" summary="timeouts, limits, HTTP version, PROXY protocol, DNS servers" fields={CONNECTION_FIELDS} />
      {(https || hasError(errors, prefix, tls.map((f) => f.key))) && <Fields {...shared} title="TLS to the upstreams" summary="own CA, client certificate, server name" fields={tls} />}

      <OptionGroup title="Forward proxy" summary="reach the upstreams through another proxy" count={o.forwardProxy === 'environment' ? 0 : 1} error={hasError(errors, prefix, ['forwardProxyUrl', 'forwardProxyPassword', 'forwardProxy'])}>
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
            <StoredSecret
              label="Proxy password"
              removeLabel="Remove the stored password"
              hint="Stored encrypted and never shown again. Changing the URL removes the stored password."
              stored={o.hasForwardProxyPassword}
              value={o.forwardProxyPassword}
              onChange={(v) => update({ forwardProxyPassword: v })}
              error={e('forwardProxyPassword')}
            />
          </div>
        )}
      </OptionGroup>

      <Fields {...shared} title="Streaming and buffers" summary="event streams, WebSockets, slow clients" fields={STREAMING_FIELDS} />
      <Fields {...shared} title="Rewrite the request" summary="another method or path for the upstream" fields={REWRITE_FIELDS} />
      <DnsUpstreams o={o} update={update} errors={errors} prefix={prefix} />
    </div>
  );
}

function DnsUpstreams({ o, update, errors, prefix }: { o: UpstreamOptions; update: (patch: Partial<UpstreamOptions>) => void; errors: FieldErrors; prefix: string }) {
  const d = o.dynamic;
  const more = d ? o.additionalDynamic : [];
  return (
    <OptionGroup title="Upstreams from DNS" summary="look the upstreams up while requests are served" count={d ? 1 + more.length : 0} error={hasError(errors, prefix, ['dynamic', 'additionalDynamic'])}>
      <DnsSource
        label="Find the upstreams with"
        value={d}
        onChange={(v) => update(v ? { dynamic: v } : { dynamic: null, additionalDynamic: [] })}
        errors={errors}
        prefix={`${prefix}.dynamic`}
        unset="The list above"
      >
        {d && (
          <Field label="Scheme" error={errors[`${prefix}.dynamic.scheme`]}>
            <Select value={d.scheme} onChange={(ev) => update({ dynamic: { ...d, scheme: ev.target.value as DynamicUpstreams['scheme'] } })}>
              <option value="http">http</option>
              <option value="https">https</option>
            </Select>
          </Field>
        )}
      </DnsSource>
      {more.map((m, i) => (
        <div key={i} className="flex flex-col gap-3 rounded-md border border-border p-3">
          <DnsSource
            label={`And with (${i + 2})`}
            value={m}
            onChange={(v) => v && update({ additionalDynamic: more.map((x, j) => (j === i ? v : x)) })}
            errors={errors}
            prefix={`${prefix}.additionalDynamic.${i}`}
          />
          <div>
            <Button size="sm" variant="danger-ghost" icon={<Trash2 size={14} />} onClick={() => update({ additionalDynamic: more.filter((_, j) => j !== i) })}>
              Remove this name
            </Button>
          </div>
        </div>
      ))}
      {errors[`${prefix}.additionalDynamic`] && <p className="text-xs text-danger">{errors[`${prefix}.additionalDynamic`]}</p>}
      {d && (
        <>
          <div>
            <Button size="sm" icon={<Plus size={14} />} onClick={() => update({ additionalDynamic: [...more, newDynamicUpstreams()] })}>
              Add another DNS name
            </Button>
          </div>
          <p className="text-xs text-fg-subtle">
            {more.length
              ? 'The upstreams of all names are used together. The list above must be empty: with several names Caddy never uses it. '
              : 'The upstreams in the list above are used only while the lookup fails; the list may be empty. '}
            The active health check does not run for upstreams from DNS.
          </p>
        </>
      )}
    </OptionGroup>
  );
}

function DnsSource({
  label,
  value: d,
  onChange,
  errors,
  prefix,
  unset,
  children,
}: {
  label: string;
  value: DynamicUpstreams | null | undefined;
  onChange: (v: DynamicUpstreams | null) => void;
  errors: FieldErrors;
  prefix: string;
  unset?: string;
  children?: ReactNode;
}) {
  const { isAdmin } = useAuth();
  const patch = (p: Partial<DynamicUpstreams>) => d && onChange({ ...d, ...p });
  const fields: OptionField[] = [
    ...(d?.kind === 'srv'
      ? ([{ key: 'gracePeriodSeconds', label: 'Keep the last answer for (seconds)', kind: 'number', min: 1, max: 86400, placeholder: 'off', hint: 'When a lookup fails.' }] as OptionField[])
      : []),
    { key: 'refreshSeconds', label: 'Look up again after (seconds)', kind: 'number', min: 1, max: 86400, placeholder: '60' },
  ];
  return (
    <>
      <Field label={label} className="max-w-md" hint={isAdmin ? undefined : 'Only administrators can use SRV records.'}>
        <Select
          value={d?.kind ?? ''}
          onChange={(ev) => onChange(ev.target.value ? { ...(d ?? newDynamicUpstreams()), kind: ev.target.value as DynamicUpstreams['kind'] } : null)}
        >
          {unset && <option value="">{unset}</option>}
          <option value="a">All addresses of a name (A and AAAA records)</option>
          <option value="srv" disabled={!isAdmin && d?.kind !== 'srv'}>
            SRV records
          </option>
        </Select>
      </Field>
      {d && (
        <>
          <div className="grid gap-4 sm:grid-cols-2">
            <Field label="DNS name" required error={errors[`${prefix}.name`]}>
              <Input mono placeholder={d.kind === 'srv' ? '_http._tcp.app.corp.local' : 'app.corp.local'} value={d.name} onChange={(ev) => patch({ name: ev.target.value })} />
            </Field>
            {children}
            {d.kind === 'a' && (
              <>
                <Field label="Port" required error={errors[`${prefix}.port`]}>
                  <NumberInput min={1} max={65535} value={d.port} onValueChange={(v) => patch({ port: v })} />
                </Field>
                <Field label="Addresses">
                  <Select value={d.ipVersion} onChange={(ev) => patch({ ipVersion: ev.target.value as DynamicUpstreams['ipVersion'] })}>
                    <option value="any">IPv4 and IPv6</option>
                    <option value="v4">IPv4 only</option>
                    <option value="v6">IPv6 only</option>
                  </Select>
                </Field>
              </>
            )}
          </div>
          <OptionFields fields={fields} values={d as unknown as Record<string, unknown>} onChange={(k, v) => patch({ [k]: v })} errors={errors} prefix={prefix} />
        </>
      )}
    </>
  );
}
