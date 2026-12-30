import type { ReactNode } from 'react';
import { ArrowDown, ArrowUp, Plus, Trash2 } from 'lucide-react';
import type { ErrorPage, QueryChange, SiteHostFields, UrlReplacement, UrlRule } from '@/api/types';
import { useAuth } from '@/auth';
import { countSet, OptionFields, OptionGroup, type OptionField } from '@/components/OptionFields';
import { ServerPathInput } from '@/components/ServerPathInput';
import { Button, Field, Input, NumberInput, Select, SwitchField, Textarea } from '@/components/ui';
import type { FieldErrors } from '@/lib/validation';
import {
  BROWSE_FIELDS,
  COMPRESSION_FIELDS,
  FILE_FIELDS,
  newCompression,
  newErrorPage,
  newFiles,
  newPhp,
  newQueryChange,
  newReplacement,
  newTemplates,
  newUrlRule,
  PHP_FIELDS,
  RULE_CHANGES,
  RULE_CONDITIONS,
  RULE_MORE_CONDITIONS,
  TEMPLATE_FIELDS,
} from './websiteOptions';

type Setter = <K extends keyof SiteHostFields>(key: K, value: SiteHostFields[K]) => void;
type Props = { form: SiteHostFields; set: Setter; errors: FieldErrors };

const under = (errors: FieldErrors, prefix: string) => Object.keys(errors).some((k) => k === prefix || k.startsWith(`${prefix}.`));
const values = (o: object) => o as Record<string, unknown>;

// ---------------------------------------------------------------- static sites

export function PhpGroup({ form, set, errors }: Props) {
  const { isAdmin } = useAuth();
  const php = form.php ?? { ...newPhp(), enabled: false };
  const change = (key: string, v: unknown) => set('php', { ...php, [key]: v });
  // Which file PHP runs and its settings: administrators only (EndpointSecurity).
  const fields: OptionField[] = isAdmin ? PHP_FIELDS : PHP_FIELDS.filter((f) => f.key !== 'env' && f.key !== 'rootPath');
  return (
    <OptionGroup title="PHP" summary={php.enabled ? php.addresses.join(', ') : 'run scripts with a PHP on this server'} count={php.enabled ? 1 + countSet(PHP_FIELDS, values(php), ['addresses', 'frontController']) : 0} error={under(errors, 'php')}>
      <SwitchField
        label="Run PHP scripts"
        description="Passes scripts to a PHP you installed and keep running (php-cgi or PHP-FPM); PHP is not included. Script files are never sent as text, with or without PHP."
        checked={php.enabled}
        onChange={(v) => set('php', { ...(form.php ?? newPhp()), enabled: v })}
      />
      {php.enabled && <OptionFields fields={fields} values={values(php)} onChange={change} errors={errors} prefix="php" />}
      {!php.enabled && errors['php.addresses'] && <p className="text-xs text-danger">{errors['php.addresses']}</p>}
    </OptionGroup>
  );
}

export function FileOptionsGroup({ form, set, errors }: Props) {
  const files = form.files ?? newFiles();
  const fields = form.browse ? [...FILE_FIELDS, ...BROWSE_FIELDS] : FILE_FIELDS;
  return (
    <OptionGroup title="File options" summary="index files, hidden files, compressed copies, listings" count={countSet([...FILE_FIELDS, ...BROWSE_FIELDS], values(files))} error={under(errors, 'files')}>
      <OptionFields fields={fields} values={values(files)} onChange={(key, v) => set('files', { ...files, [key]: v })} errors={errors} prefix="files" />
    </OptionGroup>
  );
}

/** saved: templates are on in the stored host, so anyone may turn them back on after turning them off by mistake. */
export function TemplatesGroup({ form, set, errors, saved }: Props & { saved: boolean }) {
  const { isAdmin } = useAuth();
  const t = form.templates ?? newTemplates();
  const change = (key: string, v: unknown) => set('templates', { ...t, [key]: v });
  return (
    <OptionGroup title="Templates" summary="execute Go templates in text files" count={t.enabled ? 1 + countSet(TEMPLATE_FIELDS, values(t)) : 0} error={under(errors, 'templates')}>
      <SwitchField
        label="Execute templates"
        description="Text files can include other files, show request data and read environment variables of the Caddy service. Only for folders whose authors you trust. Only admins can turn this on."
        disabled={!isAdmin && !saved}
        checked={t.enabled}
        onChange={(v) => change('enabled', v)}
      />
      {errors['templates.enabled'] && <p className="text-xs text-danger">{errors['templates.enabled']}</p>}
      {t.enabled && <OptionFields fields={TEMPLATE_FIELDS} values={values(t)} onChange={change} errors={errors} prefix="templates" />}
    </OptionGroup>
  );
}

export function CompressionGroup({ form, set, errors }: Props) {
  const c = form.compressionOptions ?? newCompression();
  return (
    <OptionGroup title="Compression options" summary="formats, levels, sizes, content types" count={countSet(COMPRESSION_FIELDS, values(c))} error={under(errors, 'compressionOptions')}>
      <OptionFields fields={COMPRESSION_FIELDS} values={values(c)} onChange={(key, v) => set('compressionOptions', { ...c, [key]: v })} errors={errors} prefix="compressionOptions" />
    </OptionGroup>
  );
}

// ---------------------------------------------------------------- lists

/** One entry of an ordered list; the order matters because the first match is used. */
function Item({ title, detail, onRemove, onUp, onDown, disabled, children }: { title: string; detail: string; onRemove: () => void; onUp?: () => void; onDown?: () => void; disabled?: boolean; children: ReactNode }) {
  return (
    <div className="rounded-md border border-border">
      <div className="flex items-center gap-1 border-b border-border bg-surface-2/60 px-3 py-2">
        <span className="shrink-0 text-sm font-medium text-fg">{title}</span>
        <span className="mono ml-1 min-w-0 flex-1 truncate text-xs text-fg-subtle">{detail}</span>
        <Button size="sm" variant="ghost" iconOnly aria-label={`Move ${title} up`} icon={<ArrowUp size={14} />} disabled={disabled || !onUp} onClick={onUp} />
        <Button size="sm" variant="ghost" iconOnly aria-label={`Move ${title} down`} icon={<ArrowDown size={14} />} disabled={disabled || !onDown} onClick={onDown} />
        <Button size="sm" variant="danger-ghost" iconOnly aria-label={`Remove ${title}`} icon={<Trash2 size={14} />} disabled={disabled} onClick={onRemove} />
      </div>
      <div className="flex flex-col gap-4 p-3">{children}</div>
    </div>
  );
}

function moves<T>(list: T[], onChange: (l: T[]) => void, i: number) {
  const swap = (j: number) => () => {
    const next = [...list];
    [next[i], next[j]] = [next[j], next[i]];
    onChange(next);
  };
  return { onRemove: () => onChange(list.filter((_, j) => j !== i)), onUp: i > 0 ? swap(i - 1) : undefined, onDown: i < list.length - 1 ? swap(i + 1) : undefined };
}

const ACTIONS: { value: UrlRule['action']; label: string }[] = [
  { value: 'redirect', label: 'Redirect the visitor' },
  { value: 'rewrite', label: 'Rewrite inside the server' },
  { value: 'respond', label: 'Answer directly' },
];

export function UrlRulesGroup({ form, set, errors }: Props) {
  const rules = form.urlRules;
  const update = (i: number, patch: Partial<UrlRule>) => set('urlRules', rules.map((r, j) => (j === i ? { ...r, ...patch } : r)));
  return (
    <OptionGroup title="Rewrites and redirects" summary="by path, method, header or query" count={rules.length} error={under(errors, 'urlRules')}>
      <p className="text-sm text-fg-subtle">The first rule whose conditions all match is used. Rules run after the access list and before locations, files and PHP.</p>
      {errors.urlRules && <p className="text-xs text-danger">{errors.urlRules}</p>}
      {rules.map((r, i) => {
        const prefix = `urlRules.${i}`;
        const change = (key: string, v: unknown) => update(i, { [key]: v } as Partial<UrlRule>);
        const more = countSet(RULE_MORE_CONDITIONS, values(r));
        return (
          <Item key={i} title={`Rule ${i + 1}`} detail={`${r.paths.join(' ') || r.pathRegex || '*'} → ${r.action === 'respond' ? (r.statusCode ?? 403) : (r.target ?? '…')}`} {...moves(rules, (l) => set('urlRules', l), i)}>
            <OptionFields fields={RULE_CONDITIONS} values={values(r)} onChange={change} errors={errors} prefix={prefix} />
            <OptionGroup title="More conditions" summary="regular expression, method, header, query" count={more} error={RULE_MORE_CONDITIONS.some((f) => under(errors, `${prefix}.${f.key}`))}>
              <OptionFields fields={RULE_MORE_CONDITIONS} values={values(r)} onChange={change} errors={errors} prefix={prefix} />
            </OptionGroup>
            <div className="grid gap-4 sm:grid-cols-2">
              <Field label="Action">
                <Select value={r.action} onChange={(e) => update(i, { action: e.target.value as UrlRule['action'], statusCode: null })}>
                  {ACTIONS.map((a) => (
                    <option key={a.value} value={a.value}>
                      {a.label}
                    </option>
                  ))}
                </Select>
              </Field>
              {r.action === 'redirect' && (
                <Field label="Redirect code" error={errors[`${prefix}.statusCode`]}>
                  <Select value={r.statusCode ?? 302} onChange={(e) => update(i, { statusCode: Number(e.target.value) })}>
                    <option value={302}>302 Temporary</option>
                    <option value={301}>301 Permanent</option>
                    <option value={303}>303 See Other</option>
                    <option value={307}>307 Temporary (keeps method)</option>
                    <option value={308}>308 Permanent (keeps method)</option>
                  </Select>
                </Field>
              )}
              {r.action === 'respond' && (
                <Field label="Status" error={errors[`${prefix}.statusCode`]}>
                  <NumberInput min={200} max={599} placeholder="403" value={r.statusCode} onValueChange={(v) => update(i, { statusCode: Number.isNaN(v) ? null : v })} />
                </Field>
              )}
            </div>
            {r.action === 'respond' ? (
              <Field label="Text" error={errors[`${prefix}.body`]} hint="Plain text. Leave empty for no text.">
                <Textarea rows={2} value={r.body ?? ''} onChange={(e) => update(i, { body: e.target.value || null })} />
              </Field>
            ) : (
              <Field
                label={r.action === 'redirect' ? 'Redirect to' : 'New address'}
                error={errors[`${prefix}.target`]}
                hint={r.action === 'redirect' ? 'A URL, or a path of this host. {http.request.uri} stands for the requested path and query.' : 'A path, with a ?query if needed. The visitor does not see it. Leave empty to only make the changes below.'}
              >
                <Input mono spellCheck={false} placeholder={r.action === 'redirect' ? 'https://new.example.com{http.request.uri}' : '/index.php?page={http.regexp.rule.1}'} value={r.target ?? ''} onChange={(e) => update(i, { target: e.target.value || null })} />
              </Field>
            )}
            {r.action === 'rewrite' && (
              <OptionGroup title="Changes to the address" summary="remove, replace, query parameters" count={countSet(RULE_CHANGES, values(r)) + r.replacements.length + r.queryChanges.length} error={[...RULE_CHANGES.map((f) => f.key), 'replacements', 'queryChanges'].some((k) => under(errors, `${prefix}.${k}`))}>
                <OptionFields fields={RULE_CHANGES} values={values(r)} onChange={change} errors={errors} prefix={prefix} />
                <ChangeLists rule={r} onChange={(patch) => update(i, patch)} errors={errors} prefix={prefix} />
              </OptionGroup>
            )}
          </Item>
        );
      })}
      <div>
        <Button size="sm" icon={<Plus size={14} />} onClick={() => set('urlRules', [...rules, newUrlRule()])}>
          Add rule
        </Button>
      </div>
    </OptionGroup>
  );
}

/** Replacements and further query changes: only what was added is shown. */
function ChangeLists({ rule: r, onChange, errors, prefix }: { rule: UrlRule; onChange: (patch: Partial<UrlRule>) => void; errors: FieldErrors; prefix: string }) {
  const setReplacement = (i: number, patch: Partial<UrlReplacement>) => onChange({ replacements: r.replacements.map((x, j) => (j === i ? { ...x, ...patch } : x)) });
  const setQueryChange = (i: number, patch: Partial<QueryChange>) => onChange({ queryChanges: r.queryChanges.map((x, j) => (j === i ? { ...x, ...patch } : x)) });
  return (
    <>
      {r.replacements.map((x, i) => {
        const err = (field: string) => errors[`${prefix}.replacements.${i}.${field}`];
        return (
          <Item key={`r${i}`} title={`Replacement ${i + 1}`} detail={x.find && `${x.find} → ${x.replace}`} {...moves(r.replacements, (replacements) => onChange({ replacements }), i)}>
            <div className="grid gap-4 sm:grid-cols-2">
              <Field label="Replace">
                <Select value={x.regex ? 'regex' : 'text'} onChange={(e) => setReplacement(i, { regex: e.target.value === 'regex', limit: null })}>
                  <option value="text">Text in path and query</option>
                  <option value="regex">Regular expression in the path</option>
                </Select>
              </Field>
              {!x.regex && (
                <Field label="Only the first" error={err('limit')} hint="How many to replace. Empty: all.">
                  <NumberInput min={1} max={10000} placeholder="all" value={x.limit} onValueChange={(v) => setReplacement(i, { limit: Number.isNaN(v) ? null : v })} />
                </Field>
              )}
              <Field label="Find" className="sm:col-start-1" error={err('find')}>
                <Input mono spellCheck={false} placeholder={x.regex ? '/{2,}' : '/docs/'} value={x.find} onChange={(e) => setReplacement(i, { find: e.target.value })} />
              </Field>
              <Field label="Replace with" error={err('replace')} hint={x.regex ? 'Groups: $1, $2. Empty removes it.' : 'Empty removes it.'}>
                <Input mono spellCheck={false} placeholder={x.regex ? '/' : '/v1/docs/'} value={x.replace} onChange={(e) => setReplacement(i, { replace: e.target.value })} />
              </Field>
            </div>
          </Item>
        );
      })}
      {r.queryChanges.map((x, i) => {
        const err = (field: string) => errors[`${prefix}.queryChanges.${i}.${field}`];
        return (
          <Item key={`q${i}`} title={`Query change ${i + 1}`} detail={x.name} {...moves(r.queryChanges, (queryChanges) => onChange({ queryChanges }), i)}>
            <div className="grid gap-4 sm:grid-cols-2">
              <Field label="Change">
                <Select value={x.kind} onChange={(e) => setQueryChange(i, { kind: e.target.value as QueryChange['kind'], find: null, regex: false })}>
                  <option value="add">Add a value</option>
                  <option value="rename">Rename a parameter</option>
                  <option value="replace">Replace in the value</option>
                </Select>
              </Field>
              <Field label="Parameter" error={err('name')} hint={x.kind === 'replace' ? '* means every parameter.' : x.kind === 'add' ? 'Values it already has stay.' : undefined}>
                <Input mono spellCheck={false} placeholder={x.kind === 'replace' ? '*' : 'id'} value={x.name} onChange={(e) => setQueryChange(i, { name: e.target.value })} />
              </Field>
              {x.kind === 'replace' && (
                <Field label="Find in the value" error={err('find')}>
                  <Input mono spellCheck={false} value={x.find ?? ''} onChange={(e) => setQueryChange(i, { find: e.target.value })} />
                </Field>
              )}
              <Field label={x.kind === 'add' ? 'Value' : x.kind === 'rename' ? 'New name' : 'Replace with'} error={err('value')}>
                <Input mono spellCheck={false} value={x.value} onChange={(e) => setQueryChange(i, { value: e.target.value })} />
              </Field>
            </div>
            {x.kind === 'replace' && <SwitchField label="Regular expression" description="Groups can be used in the new text as $1, $2." checked={x.regex} onChange={(regex) => setQueryChange(i, { regex })} />}
          </Item>
        );
      })}
      <div className="flex flex-wrap gap-2">
        <Button size="sm" icon={<Plus size={14} />} onClick={() => onChange({ replacements: [...r.replacements, newReplacement()] })}>
          Add replacement
        </Button>
        <Button size="sm" icon={<Plus size={14} />} onClick={() => onChange({ queryChanges: [...r.queryChanges, newQueryChange()] })}>
          Add query change
        </Button>
      </div>
    </>
  );
}

export function ErrorPagesGroup({ form, set, errors }: Props) {
  return (
    <OptionGroup title="Error pages" summary="your own pages for 404, 502 and others" count={form.errorPages.length + (form.errorPagesForResponses ? 1 : 0)} error={under(errors, 'errorPages')}>
      <ErrorPagesEditor pages={form.errorPages} onChange={(pages) => set('errorPages', pages)} errors={errors} />
      {form.kind !== 'redirect' && (
        <SwitchField
          label="Also for errors the application sends"
          description="Replaces error responses of the backend or PHP, including those of an API. Off: only errors of Caddy itself, such as a missing file or a backend that is down. Applies to the pages from Settings › Caddy as well."
          checked={form.errorPagesForResponses}
          onChange={(v) => set('errorPagesForResponses', v)}
        />
      )}
    </OptionGroup>
  );
}

export function ErrorPagesEditor({ pages, onChange, errors, disabled }: { pages: ErrorPage[]; onChange: (pages: ErrorPage[]) => void; errors: FieldErrors; disabled?: boolean }) {
  const update = (i: number, patch: Partial<ErrorPage>) => onChange(pages.map((p, j) => (j === i ? { ...p, ...patch } : p)));
  return (
    <>
      <p className="text-sm text-fg-subtle">The first page whose status matches is shown. A host’s own pages come before the ones from Settings › Caddy.</p>
      {errors.errorPages && <p className="text-xs text-danger">{errors.errorPages}</p>}
      {pages.map((p, i) => {
        const err = (field: string) => errors[`errorPages.${i}.${field}`];
        return (
          <Item key={i} title={`Page ${i + 1}`} detail={p.status} disabled={disabled} {...moves(pages, onChange, i)}>
            <div className="grid gap-4 sm:grid-cols-2">
              <Field label="Errors" error={err('status')} hint="404, or several: 502, 503. 4xx and 5xx mean all of them.">
                <Input mono placeholder="404" value={p.status} onChange={(e) => update(i, { status: e.target.value })} disabled={disabled} />
              </Field>
              <Field label="Show">
                <Select value={p.kind} onChange={(e) => update(i, { kind: e.target.value as ErrorPage['kind'] })} disabled={disabled}>
                  <option value="text">Text entered here</option>
                  <option value="file">A file</option>
                  <option value="redirect">Another address (redirect)</option>
                </Select>
              </Field>
            </div>
            {p.kind === 'text' && (
              <>
                <Field label="Content" error={err('body')} hint="HTML, unless you change the content type. {http.error.status_code} stands for the error code.">
                  <Textarea mono rows={4} spellCheck={false} value={p.body ?? ''} onChange={(e) => update(i, { body: e.target.value })} disabled={disabled} />
                </Field>
                <Field label="Content type" error={err('contentType')}>
                  <Input mono value={p.contentType} onChange={(e) => update(i, { contentType: e.target.value })} disabled={disabled} />
                </Field>
              </>
            )}
            {p.kind === 'file' && (
              <Field label="File" error={err('filePath')} hint="Only this file is sent. Embed images and styles, or load them from an address that works.">
                <ServerPathInput website pick="file" placeholder="D:\Sites\errors\404.html" value={p.filePath} onValueChange={(v) => update(i, { filePath: v })} disabled={disabled} />
              </Field>
            )}
            {p.kind === 'redirect' ? (
              <Field label="Redirect to" error={err('redirectUrl')}>
                <Input mono placeholder="https://status.example.com" value={p.redirectUrl ?? ''} onChange={(e) => update(i, { redirectUrl: e.target.value })} disabled={disabled} />
              </Field>
            ) : (
              <Field label="Answer with another status" error={err('responseStatus')} hint="Empty: the error’s own status.">
                <NumberInput min={200} max={599} placeholder="As the error" value={p.responseStatus} onValueChange={(v) => update(i, { responseStatus: Number.isNaN(v) ? null : v })} disabled={disabled} />
              </Field>
            )}
          </Item>
        );
      })}
      <div>
        <Button size="sm" icon={<Plus size={14} />} onClick={() => onChange([...pages, newErrorPage()])} disabled={disabled}>
          Add error page
        </Button>
      </div>
    </>
  );
}
