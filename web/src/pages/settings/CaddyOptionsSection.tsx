import { countSet, OptionFields, OptionGroup, type OptionField } from '@/components/OptionFields';
import { SecretInput } from '@/components/SecretInput';
import { Field, FormSection } from '@/components/ui';
import type { CaddySettings, CaddySettingsInput } from '@/api/types';
import { ErrorPagesEditor } from '@/pages/hosts/WebsiteOptionsEditor';
import type { FieldErrors } from '@/lib/validation';
import { ACME_SERVER_FIELDS, CERTIFICATE_FIELDS, INTERNAL_CA_FIELDS, LOG_FIELDS, SERVER_FIELDS, TLS_FIELDS, TRACING_FIELDS } from './caddyOptions';

type GroupKey = 'tls' | 'certificates' | 'internalCa' | 'server' | 'logs' | 'tracing';

/** Form fields of this section (the errors of their members are shown here). */
export const OPTION_FIELDS: string[] = ['tls', 'certificates', 'internalCa', 'server', 'logs', 'tracing', 'tracingHeaders', 'errorPages'];

const GROUPS: { key: GroupKey; title: string; summary: string; fields: OptionField[]; ignore?: string[] }[] = [
  { key: 'tls', title: 'TLS', summary: 'versions, ciphers, Encrypted ClientHello, on-demand certificates', fields: TLS_FIELDS },
  { key: 'certificates', title: 'Certificate options', summary: 'key type, ACME profile, chains, renewal, OCSP', fields: CERTIFICATE_FIELDS },
  { key: 'internalCa', title: 'Internal CA', summary: 'names, lifetimes, ACME server', fields: [...INTERNAL_CA_FIELDS, ...ACME_SERVER_FIELDS] },
  { key: 'server', title: 'Connections and metrics', summary: 'PROXY protocol, timeouts, keep-alive, Prometheus', fields: SERVER_FIELDS },
  { key: 'logs', title: 'Logs', summary: 'privacy, rotation, log server', fields: LOG_FIELDS, ignore: ['forwardAccessLogs', 'forwardProcessLog'] },
  { key: 'tracing', title: 'Tracing', summary: 'OpenTelemetry collector', fields: TRACING_FIELDS },
];

/** Settings most servers never need, in collapsed groups. Everything left empty keeps Caddy's default. */
export function CaddyOptionsSection({
  settings,
  form,
  set,
  errors,
  disabled,
}: {
  settings: CaddySettings;
  form: CaddySettingsInput;
  set: <K extends keyof CaddySettingsInput>(k: K, v: CaddySettingsInput[K]) => void;
  errors: FieldErrors;
  disabled: boolean;
}) {
  return (
    <FormSection title="More Caddy options" description="Optional settings. Leave a field empty to keep Caddy’s default.">
      {GROUPS.map((g) => {
        const values = form[g.key] as unknown as Record<string, unknown>;
        const hasError = Object.keys(errors).some((k) => k.startsWith(`${g.key}.`) || (g.key === 'tracing' && k === 'tracingHeaders'));
        const headers = g.key === 'tracing' && settings.hasTracingHeaders ? 1 : 0;
        return (
          <OptionGroup key={g.key} title={g.title} summary={g.summary} count={countSet(g.fields, values, g.ignore) + headers} error={hasError}>
            <OptionFields
              fields={g.fields}
              values={values}
              onChange={(key, value) => set(g.key, { ...form[g.key], [key]: value } as never)}
              errors={errors}
              prefix={g.key}
              disabled={disabled}
            />
            {g.key === 'tracing' && (
              <Field label="Collector headers" error={errors.tracingHeaders} hint="name=value, separated by commas, for example an API key. Stored encrypted. Caddy receives them as an environment variable; changing the collector restarts Caddy.">
                <SecretInput has={settings.hasTracingHeaders} value={form.tracingHeaders} onChange={(v) => set('tracingHeaders', v)} disabled={disabled} placeholder="x-api-key=…" aria-label="Collector headers" />
              </Field>
            )}
          </OptionGroup>
        );
      })}
      <OptionGroup title="Error pages" summary="for every host, after its own ones" count={form.errorPages.length} error={Object.keys(errors).some((k) => k.startsWith('errorPages'))}>
        <ErrorPagesEditor pages={form.errorPages} onChange={(pages) => set('errorPages', pages)} errors={errors} disabled={disabled} />
      </OptionGroup>
    </FormSection>
  );
}
