import type { CompressionOptions, ErrorPage, PhpOptions, QueryChange, SiteHostFields, TemplateOptions, UrlReplacement, UrlRule, WebsiteFileOptions } from '@/api/types';
import type { OptionField } from '@/components/OptionFields';
import type { FieldErrors } from '@/lib/validation';

// The optional website settings (Core Models/WebsiteOptions.cs). Bounds and lists mirror WebsiteValidation; the server decides.

export const newPhp = (): PhpOptions => ({ enabled: true, addresses: ['127.0.0.1:9000'], frontController: true, extensions: [], env: {}, logErrors: false, resolveRootSymlink: false });
export const newFiles = (): WebsiteFileOptions => ({ precompressed: [], indexNames: [], hidden: [], etagExtensions: [], browseDescending: false, browseRevealSymlinks: false });
export const newTemplates = (): TemplateOptions => ({ enabled: false, mimeTypes: [] });
export const newCompression = (): CompressionOptions => ({ encodings: [], contentTypes: [] });
export const newErrorPage = (): ErrorPage => ({ status: '404', kind: 'text', body: '', contentType: 'text/html; charset=utf-8' });
export const newUrlRule = (): UrlRule => ({ paths: [], methods: [], headers: {}, query: {}, action: 'redirect', replacements: [], queryChanges: [], setQuery: {}, deleteQuery: [] });

export const newReplacement = (): UrlReplacement => ({ regex: false, find: '', replace: '' });
export const newQueryChange = (): QueryChange => ({ kind: 'add', name: '', value: '', regex: false });

// The server leaves out null and empty members.
export const toPhp = (o?: PhpOptions | null) => (o ? { ...newPhp(), ...o, addresses: o.addresses ?? [] } : null);
export const toFiles = (o?: WebsiteFileOptions | null) => (o ? { ...newFiles(), ...o } : null);
export const toTemplates = (o?: TemplateOptions | null) => (o ? { ...newTemplates(), ...o } : null);
export const toCompression = (o?: CompressionOptions | null) => (o ? { ...newCompression(), ...o } : null);
export const toErrorPages = (list?: ErrorPage[]) => (list ?? []).map((p) => ({ ...newErrorPage(), ...p }));
export const toUrlRules = (list?: UrlRule[]) => (list ?? []).map((r) => ({ ...newUrlRule(), ...r }));

const seconds = (key: string, label: string, placeholder: string, hint: string): OptionField => ({ key, label: `${label} (seconds)`, kind: 'number', min: 1, max: 86400, placeholder, hint });

export const PHP_FIELDS: OptionField[] = [
  { key: 'addresses', label: 'PHP address', kind: 'chips', placeholder: '127.0.0.1:9000', hint: 'Where php-cgi or PHP-FPM listens. With several addresses, the least busy one is used and a stopped one is skipped. The help page shows how to run PHP under Windows.' },
  { key: 'frontController', label: 'Send unknown addresses to the index script', kind: 'switch', hint: 'Needed by WordPress, Laravel and most other applications. Turn it off for single PHP files among HTML pages.' },
  { key: 'index', label: 'Index script', kind: 'text', placeholder: 'index.php' },
  { key: 'extensions', label: 'Script extensions', kind: 'chips', placeholder: '.php', hint: 'Empty: .php. Other script files, such as .phtml, are refused (404).' },
  { key: 'rootPath', label: 'Site folder as PHP sees it', kind: 'text', wide: true, placeholder: '/var/www/site', hint: 'Only when PHP runs on another computer or in a container. Administrators only.' },
  { key: 'env', label: 'Variables for PHP', kind: 'map', placeholder: 'APP_ENV = production', hint: 'One name = value per line, available in $_SERVER. Every signed-in user can read them, so do not enter passwords. Administrators only.' },
  seconds('readTimeoutSeconds', 'Longest script run', 'None', 'Visitors get an error when PHP sends nothing for this long.'),
  seconds('dialTimeoutSeconds', 'Connection timeout', '3', 'Time to connect to PHP.'),
  seconds('writeTimeoutSeconds', 'Upload timeout', 'None', 'Time to pass a request on to PHP.'),
  { key: 'requestBuffersKb', label: 'Uploads without a stated length up to (KiB)', kind: 'number', min: 1, max: 1048576, placeholder: '4', hint: 'PHP needs the length, so Caddy reads such an upload into memory first. A longer one gets the error 411. Browsers state the length.' },
  { key: 'logErrors', label: 'Write PHP errors to the Caddy log', kind: 'switch', hint: 'What PHP sends to its error output.' },
  { key: 'resolveRootSymlink', label: 'Pass the real folder when the root folder is a link', kind: 'switch', hint: 'For deployments that switch a link between versions.' },
];

export const FILE_FIELDS: OptionField[] = [
  { key: 'indexNames', label: 'Files shown for a folder', kind: 'chips', placeholder: 'default.htm', hint: 'In this order. Empty: index.html, index.txt.' },
  { key: 'hidden', label: 'Hidden files', kind: 'chips', placeholder: '*.bak', hint: 'Answered with 404 and not listed: a name or pattern (*.bak), or a path from the root folder (/private).' },
  { key: 'precompressed', label: 'Use compressed copies', kind: 'choices', options: [{ value: 'zstd', label: 'Zstandard (.zst)' }, { value: 'br', label: 'Brotli (.br)' }, { value: 'gzip', label: 'gzip (.gz)' }], hint: 'Sends app.js.br instead of app.js when that file exists and the browser supports it.' },
  { key: 'canonicalUris', label: 'Correct the slash at the end of addresses', kind: 'tristate', unset: 'Caddy default (on)', hint: 'Redirects /folder to /folder/ and /file/ to /file.' },
  { key: 'statusCode', label: 'Status of every file', kind: 'number', min: 200, max: 599, placeholder: '200', hint: '503 for a maintenance site, for example.' },
  { key: 'etagExtensions', label: 'Files with ETags', kind: 'chips', placeholder: '.etag', hint: 'Extension of files that contain the ETag, in quotes, of the file they are named after (app.js.etag).' },
];

export const BROWSE_FIELDS: OptionField[] = [
  { key: 'browseSort', label: 'Sort listings by', kind: 'select', unset: 'Caddy default (name)', options: [{ value: 'name', label: 'Name' }, { value: 'namedirfirst', label: 'Name, folders first' }, { value: 'size', label: 'Size' }, { value: 'time', label: 'Date' }] },
  { key: 'browseLimit', label: 'Most entries in a listing', kind: 'number', min: 1, max: 1000000, placeholder: '10000' },
  { key: 'browseDescending', label: 'Largest, newest or last first', kind: 'switch' },
  { key: 'browseRevealSymlinks', label: 'Show where links point to', kind: 'switch' },
  { key: 'browseTemplatePath', label: 'Listing page of your own', kind: 'websiteFile', wide: true, placeholder: 'D:\\Sites\\templates\\listing.html', hint: 'A Go HTML template used instead of Caddy’s listing.' },
];

export const TEMPLATE_FIELDS: OptionField[] = [
  { key: 'mimeTypes', label: 'Content types', kind: 'chips', placeholder: 'text/html', hint: 'Empty: text/html, text/plain and text/markdown.' },
  { key: 'openDelimiter', label: 'Opening delimiter', kind: 'text', placeholder: '{{' },
  { key: 'closeDelimiter', label: 'Closing delimiter', kind: 'text', placeholder: '}}' },
];

export const COMPRESSION_FIELDS: OptionField[] = [
  { key: 'encodings', label: 'Formats', kind: 'choices', options: [{ value: 'zstd', label: 'Zstandard' }, { value: 'gzip', label: 'gzip' }], hint: 'None selected: both, Zstandard first.' },
  { key: 'gzipLevel', label: 'gzip level', kind: 'number', min: 1, max: 9, placeholder: '5', hint: '1 is fastest, 9 is smallest.' },
  { key: 'zstdLevel', label: 'Zstandard level', kind: 'select', unset: 'Caddy default', options: ['fastest', 'default', 'better', 'best'].map((value) => ({ value, label: value[0].toUpperCase() + value.slice(1) })) },
  { key: 'minLengthBytes', label: 'Smallest response to compress (bytes)', kind: 'number', min: 1, max: 1073741824, placeholder: '512' },
  { key: 'zstdChecksum', label: 'Zstandard checksum', kind: 'tristate', unset: 'Caddy default (on)', hint: 'Off saves 4 bytes per response. Needs Caddy v2.11.4 or later.' },
  { key: 'contentTypes', label: 'Content types to compress', kind: 'chips', placeholder: 'application/*', hint: 'Empty: Caddy’s list of text formats. Your list replaces it.' },
];

export const HTTP_METHODS = ['GET', 'HEAD', 'POST', 'PUT', 'PATCH', 'DELETE', 'OPTIONS'];

export const RULE_CONDITIONS: OptionField[] = [
  { key: 'paths', label: 'Paths', kind: 'chips', placeholder: '/old/*', hint: 'One of them must match: /old (exactly), /old/* (below), *.asp (ending). Empty: every path.' },
];
export const RULE_MORE_CONDITIONS: OptionField[] = [
  { key: 'pathRegex', label: 'Path as a regular expression', kind: 'text', wide: true, placeholder: '^/blog/([0-9]+)/(.*)$', hint: 'Groups can be used below as {http.regexp.rule.1}, {http.regexp.rule.2} and so on.' },
  { key: 'methods', label: 'Methods', kind: 'choices', options: HTTP_METHODS.map((value) => ({ value })), hint: 'None selected: all.' },
  { key: 'headers', label: 'Request headers', kind: 'map', placeholder: 'User-Agent = *bot*', hint: 'One name = value per line. * alone means any value.' },
  { key: 'query', label: 'Query parameters', kind: 'map', placeholder: 'page = *', hint: 'One name = value per line. * alone means any value.' },
];
export const RULE_CHANGES: OptionField[] = [
  { key: 'stripPrefix', label: 'Remove from the beginning', kind: 'text', placeholder: '/api' },
  { key: 'stripSuffix', label: 'Remove from the end', kind: 'text', placeholder: '.html' },
  { key: 'setQuery', label: 'Set query parameters', kind: 'map', placeholder: 'lang = en' },
  { key: 'deleteQuery', label: 'Remove query parameters', kind: 'chips', placeholder: 'utm_source' },
];

export function validateErrorPages(pages: ErrorPage[], e: FieldErrors) {
  pages.forEach((p, i) => {
    const parts = p.status.split(/[\s,]+/).filter(Boolean);
    if (!parts.length || !parts.every((x) => /^([45]xx|[45]\d\d)$/i.test(x))) e[`errorPages.${i}.status`] = 'Enter codes from 400 to 599, 4xx or 5xx, separated by commas.';
    if (p.kind === 'file' && !p.filePath?.trim()) e[`errorPages.${i}.filePath`] = 'Enter the path of the file.';
    if (p.kind === 'redirect' && !p.redirectUrl?.trim()) e[`errorPages.${i}.redirectUrl`] = 'Enter a URL (http:// or https://) or a path starting with /.';
  });
}

/** Client-side mirror of the most common mistakes (WebsiteValidation checks everything). */
export function validateWebsite(h: SiteHostFields, e: FieldErrors) {
  validateErrorPages(h.errorPages, e);
  h.urlRules.forEach((r, i) => {
    const bad = r.paths.find((p) => !/^[/*]\S*$/.test(p));
    if (bad) e[`urlRules.${i}.paths`] = `'${bad}': start a path with / (or * to match the end of paths, such as *.asp).`;
    if (r.action === 'redirect' && !r.target?.trim()) e[`urlRules.${i}.target`] = 'Enter a URL (http:// or https://) or a path starting with /.';
    if (r.action === 'rewrite') {
      if (r.target && !/^[/?]\S*$/.test(r.target.trim())) e[`urlRules.${i}.target`] = 'Start the new address with / or, to change only the query, with ?.';
      else if (!r.target && !r.stripPrefix && !r.stripSuffix && !r.replacements.length && !r.queryChanges.length && !Object.keys(r.setQuery).length && !r.deleteQuery.length)
        e[`urlRules.${i}.target`] = 'Enter the new address, or at least one of the changes below it.';
      r.replacements.forEach((x, j) => {
        if (!x.find.trim()) e[`urlRules.${i}.replacements.${j}.find`] = 'Enter what to replace.';
      });
      r.queryChanges.forEach((x, j) => {
        const at = `urlRules.${i}.queryChanges.${j}`;
        if (!x.name.trim()) e[`${at}.name`] = 'Enter the name of the parameter.';
        if (x.kind === 'rename' && !x.value.trim()) e[`${at}.value`] = 'Enter the new name.';
        if (x.kind === 'replace' && !x.find?.trim()) e[`${at}.find`] = 'Enter what to replace.';
      });
    }
  });
  if (h.kind !== 'static') return;
  if (h.php?.enabled && !h.php.addresses.length) e['php.addresses'] = 'Enter the address PHP listens on, such as 127.0.0.1:9000.';
  if (h.php?.enabled && h.spaFallback) e.spaFallback = 'PHP already passes unknown paths to its index script. Turn one of the two off.';
  if (h.php?.enabled && h.templates?.enabled) e['templates.enabled'] = 'Templates cannot be used with PHP: text that visitors enter could be executed as a template.';
}
