// POST /api/files/browse of the mock: a small Windows server. The rules (what a website may use, who may see what) are the
// server's; here only their outcome for these folders is imitated.
import type { BrowseInput, BrowseResult } from '../src/api/types.ts';
import type { Ctx, MockHelpers, Result } from './plugin.ts';

const FILES = [
  'C:\\Program Files\\Caddy Proxy Manager\\CaddyManager.exe',
  'C:\\ProgramData\\CaddyProxyManager\\backups\\',
  'C:\\ProgramData\\CaddyProxyManager\\certificates\\',
  'C:\\ProgramData\\CaddyProxyManager\\ui.pfx',
  'C:\\ProgramData\\pki\\intermediate.crt',
  'C:\\ProgramData\\pki\\readme.txt',
  'C:\\ProgramData\\pki\\root.pem',
  'C:\\ProgramData\\win-acme\\certificates\\app.example.com.pfx',
  'C:\\Users\\Public\\',
  'C:\\Windows\\System32\\',
  'D:\\Backups\\',
  'D:\\Certificates\\shop\\fullchain.pem',
  'D:\\Certificates\\shop\\privkey.key',
  'D:\\Sites\\downloads\\setup.zip',
  'D:\\Sites\\errors\\404.html',
  'D:\\Sites\\errors\\503.html',
  'D:\\Sites\\intranet\\css\\',
  'D:\\Sites\\intranet\\index.html',
  'D:\\Sites\\templates\\listing.html',
  '\\\\fileserver\\pki\\web01\\fullchain.pem',
  '\\\\fileserver\\pki\\web01\\privkey.pem',
];
const PROTECTED = ['C:\\Windows', 'C:\\Program Files', 'C:\\ProgramData\\CaddyProxyManager'];
const DRIVES = [
  { name: 'C:\\', path: 'C:\\', folder: true },
  { name: 'D:\\ (Data)', path: 'D:\\', folder: true },
];

const within = (path: string, folder: string) => path === folder || path.startsWith(folder.replace(/\\$/, '') + '\\');
const parentOf = (path: string) => {
  if (/^[A-Z]:\\$/.test(path) || /^\\\\[^\\]+\\[^\\]+$/.test(path)) return '';
  const up = path.slice(0, path.lastIndexOf('\\'));
  return up.endsWith(':') ? `${up}\\` : up;
};
const isFolder = (path: string) => DRIVES.some((d) => d.path === path) || FILES.some((f) => f !== path && within(f, path));

export function browseFiles({ HttpError, ok }: MockHelpers, isAdmin: boolean, c: Ctx): Result {
  const input = c.body as BrowseInput;
  if (!isAdmin && !input.website) throw new HttpError(403, 'Not allowed for your role', 'Only administrators can browse every folder on this server.');
  let path = input.path.length > 3 ? input.path.replace(/\\$/, '') : input.path;
  if (path.startsWith('\\\\') && !isAdmin) throw new HttpError(403, 'Not allowed for your role', 'Only administrators can browse a network share (UNC path).');
  const refused = input.website && PROTECTED.find((p) => within(path, p));
  if (refused) throw new HttpError(400, 'Invalid request', `The root folder '${path}' is inside a protected folder (${refused}).`);
  if (FILES.includes(path)) path = parentOf(path);
  if (input.nearest) while (path && !isFolder(path)) path = parentOf(path);
  const result = (r: BrowseResult) => ok(r);
  if (!path) return result({ path: '', problem: 'Choose a drive first.', entries: DRIVES, truncated: false });
  if (!isFolder(path)) throw new HttpError(422, 'Folder not available', `${path} was not found on this server.${input.extensions ? '' : ' If you will create it later, select Cancel and type the path in the field.'}`);
  const problem = !input.website ? null : /^.:\\$/.test(path) ? `The root folder '${path}' is a drive root. Choose a dedicated folder such as D:\\www\\example.` : PROTECTED.some((p) => within(p, path)) ? `The root folder '${path}' is a parent of a protected folder.` : null;
  const base = path.replace(/\\$/, '') + '\\';
  const entries = new Map<string, BrowseResult['entries'][number]>();
  for (const f of FILES.filter((x) => x.startsWith(base) && x !== base)) {
    const name = f.slice(base.length).split('\\')[0];
    const folder = f.slice(base.length).includes('\\');
    if (folder ? input.website && PROTECTED.includes(base + name) : !input.extensions || problem || (input.extensions.length && !input.extensions.some((e) => name.toLowerCase().endsWith(e)))) continue;
    entries.set(name, { name, path: base + name, folder });
  }
  return result({ path, parent: parentOf(path), problem, entries: [...entries.values()].sort((a, b) => Number(b.folder) - Number(a.folder) || a.name.localeCompare(b.name)), truncated: false });
}
