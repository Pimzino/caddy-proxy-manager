import { useState, type ReactNode } from 'react';
import { ChevronDown } from 'lucide-react';
import { ServerPathInput } from '@/components/ServerPathInput';
import { Badge, ChipInput, Field, Input, NumberInput, Select, SwitchField, Textarea } from '@/components/ui';
import type { FieldErrors } from '@/lib/validation';

/**
 * Optional settings as data: a group of fields that all belong to one object of the form, shown in a collapsed section.
 * An unset field (null, "", false, empty list) leaves Caddy's default in place; a badge counts the ones that are set.
 */
export type OptionField = { key: string; label: string; hint?: ReactNode; wide?: boolean } & (
  | { kind: 'number'; min: number; max: number; placeholder?: string }
  | { kind: 'text'; placeholder?: string; mono?: boolean }
  /** Path of a file on the server that visitors get to see. */
  | { kind: 'websiteFile'; placeholder?: string }
  | { kind: 'switch' }
  /** unset / on / off */
  | { kind: 'tristate'; unset: string }
  | { kind: 'select'; unset: string; options: { value: string; label: string }[] }
  | { kind: 'textarea'; placeholder?: string }
  | { kind: 'chips'; placeholder?: string }
  /** Several of a fixed list, in the order of that list. */
  | { kind: 'choices'; options: { value: string; label?: string }[] }
  /** One entry per line (entries may contain spaces). */
  | { kind: 'lines'; placeholder?: string }
  /** "name = value" per line. */
  | { kind: 'map'; placeholder?: string }
);

type Values = Record<string, unknown>;

const isSet = (v: unknown) => !(v == null || v === '' || v === false || (typeof v === 'number' && Number.isNaN(v)) || (typeof v === 'object' && Object.keys(v as object).length === 0));

const messages = (errors: FieldErrors, key: string) => {
  const found = Object.entries(errors).filter(([k]) => k === key || k.startsWith(`${key}.`));
  return found.length ? found.map(([, m]) => m).join(' ') : undefined;
};

/** Fields that are on by default and only matter with another one do not count as "set". */
export function countSet(fields: OptionField[], values: Values, ignore: string[] = []): number {
  return fields.filter((f) => !ignore.includes(f.key) && isSet(values[f.key])).length;
}

export function OptionGroup({
  title,
  summary,
  count,
  error,
  children,
}: {
  title: string;
  summary: string;
  count: number;
  /** Opens the group. */
  error: boolean;
  children: ReactNode;
}) {
  const [open, setOpen] = useState(false);
  return (
    <details open={open || error} onToggle={(e) => setOpen(e.currentTarget.open)} className="group rounded-md border border-border">
      <summary className="flex cursor-pointer list-none items-center gap-2 px-4 py-2.5 text-sm font-medium text-fg select-none [&::-webkit-details-marker]:hidden">
        <ChevronDown size={14} className="shrink-0 -rotate-90 text-fg-subtle transition-transform group-open:rotate-0" aria-hidden />
        {title}
        <span className="min-w-0 truncate font-normal text-fg-subtle">{summary}</span>
        {count > 0 && <Badge className="ml-auto shrink-0">{count} set</Badge>}
      </summary>
      <div className="flex flex-col gap-4 border-t border-border p-4">{children}</div>
    </details>
  );
}

export function OptionFields({
  fields,
  values,
  onChange,
  errors,
  prefix,
  disabled,
}: {
  fields: OptionField[];
  values: Values;
  onChange: (key: string, value: unknown) => void;
  errors: FieldErrors;
  /** Error key of the object, e.g. "tls" for tls.minVersion. */
  prefix: string;
  disabled?: boolean;
}) {
  return (
    <div className="grid gap-4 sm:grid-cols-2">
      {fields.map((f) => (
        <div key={f.key} className={f.wide || ['switch', 'chips', 'choices', 'lines', 'map'].includes(f.kind) ? 'sm:col-span-2' : undefined}>
          <OptionInput field={f} value={values[f.key]} onChange={(v) => onChange(f.key, v)} error={messages(errors, `${prefix}.${f.key}`)} disabled={disabled} />
        </div>
      ))}
    </div>
  );
}

function OptionInput({ field: f, value, onChange, error, disabled }: { field: OptionField; value: unknown; onChange: (v: unknown) => void; error?: string; disabled?: boolean }) {
  if (f.kind === 'switch')
    return (
      <div>
        <SwitchField label={f.label} description={f.hint} checked={value === true} onChange={onChange} disabled={disabled} />
        {error && <p className="mt-1 text-xs text-danger">{error}</p>}
      </div>
    );
  if (f.kind === 'choices') {
    const chosen = (value as string[] | undefined) ?? [];
    return (
      <fieldset className="flex flex-col gap-1.5">
        <legend className="mb-1.5 text-sm font-medium text-fg">{f.label}</legend>
        <div className="flex flex-wrap gap-x-5 gap-y-1.5">
          {f.options.map((o) => (
            <label key={o.value} className="flex items-center gap-2 text-sm text-fg">
              <input
                type="checkbox"
                className="accent-accent"
                checked={chosen.includes(o.value)}
                disabled={disabled}
                onChange={(e) => onChange(f.options.map((x) => x.value).filter((x) => (x === o.value ? e.target.checked : chosen.includes(x))))}
              />
              <span className={o.label ? undefined : 'mono text-xs'}>{o.label ?? o.value}</span>
            </label>
          ))}
        </div>
        {error ? <p className="text-xs text-danger">{error}</p> : f.hint && <p className="text-xs text-fg-subtle">{f.hint}</p>}
      </fieldset>
    );
  }
  return (
    <Field label={f.label} error={error} hint={f.hint}>
      {f.kind === 'number' ? (
        <NumberInput min={f.min} max={f.max} placeholder={f.placeholder} value={value as number | null} onValueChange={(v) => onChange(Number.isNaN(v) ? null : v)} disabled={disabled} />
      ) : f.kind === 'text' ? (
        <Input mono={f.mono !== false} spellCheck={false} placeholder={f.placeholder} value={(value as string | null) ?? ''} onChange={(e) => onChange(e.target.value || null)} disabled={disabled} />
      ) : f.kind === 'websiteFile' ? (
        <ServerPathInput website pick="file" placeholder={f.placeholder} value={value as string | null} onValueChange={(v) => onChange(v || null)} disabled={disabled} />
      ) : f.kind === 'select' ? (
        <Select value={(value as string | null) ?? ''} onChange={(e) => onChange(e.target.value || null)} disabled={disabled}>
          <option value="">{f.unset}</option>
          {f.options.map((o) => (
            <option key={o.value} value={o.value}>
              {o.label}
            </option>
          ))}
        </Select>
      ) : f.kind === 'tristate' ? (
        <Select value={value == null ? '' : String(value)} onChange={(e) => onChange(e.target.value === '' ? null : e.target.value === 'true')} disabled={disabled}>
          <option value="">{f.unset}</option>
          <option value="true">On</option>
          <option value="false">Off</option>
        </Select>
      ) : f.kind === 'textarea' ? (
        <Textarea mono rows={4} spellCheck={false} placeholder={f.placeholder} value={(value as string | null) ?? ''} onChange={(e) => onChange(e.target.value || null)} disabled={disabled} />
      ) : f.kind === 'chips' ? (
        <ChipInput value={((value as (string | number)[] | undefined) ?? []).map(String)} onChange={onChange} placeholder={f.placeholder} disabled={disabled} />
      ) : f.kind === 'lines' ? (
        <LinesInput value={(value as string[] | undefined) ?? []} onChange={onChange} parse={parseLines} format={(v) => v.join('\n')} placeholder={f.placeholder} disabled={disabled} />
      ) : (
        <LinesInput value={(value as Record<string, string> | undefined) ?? {}} onChange={onChange} parse={parseMap} format={formatMap} placeholder={f.placeholder} disabled={disabled} />
      )}
    </Field>
  );
}

const parseLines = (text: string) => [...new Set(text.split('\n').map((l) => l.trim()).filter(Boolean))];

function parseMap(text: string): Record<string, string> {
  const map: Record<string, string> = {};
  for (const line of parseLines(text)) {
    const i = line.indexOf(' = ') >= 0 ? line.indexOf(' = ') + 1 : line.indexOf('=');
    const name = (i < 0 ? line : line.slice(0, i)).trim();
    if (name) map[name] = i < 0 ? '' : line.slice(i + 1).trim();
  }
  return map;
}

const formatMap = (v: Record<string, string>) =>
  Object.entries(v)
    .map(([k, x]) => `${k} = ${x}`.trimEnd())
    .join('\n');

/** Keeps the text as typed while it still means the current value (a reset of the form replaces it). */
function LinesInput<T>({ value, onChange, parse, format, placeholder, disabled }: { value: T; onChange: (v: unknown) => void; parse: (text: string) => T; format: (v: T) => string; placeholder?: string; disabled?: boolean }) {
  const [text, setText] = useState(() => format(value));
  const shown = JSON.stringify(parse(text)) === JSON.stringify(value) ? text : format(value);
  return (
    <Textarea
      mono
      rows={3}
      spellCheck={false}
      placeholder={placeholder}
      value={shown}
      onChange={(e) => {
        setText(e.target.value);
        onChange(parse(e.target.value));
      }}
      disabled={disabled}
    />
  );
}
