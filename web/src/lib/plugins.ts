import type { BinaryOverview } from '../api/types.ts';

/** Package path without a version suffix ("github.com/a/b@v1.2.3" → "github.com/a/b"), lower case for comparison. */
const packageKey = (pkg: string) => pkg.trim().split('@')[0].toLowerCase();

/** True when the package is part of the tested Caddy build with plugins that ships with this manager version. */
export function isBundledPlugin(overview: Pick<BinaryOverview, 'bundledPlugins'> | undefined, pkg: string): boolean {
  const key = packageKey(pkg);
  return (overview?.bundledPlugins ?? []).some((p) => packageKey(p) === key);
}

/** The packages of `plugins` that only a Caddy you build yourself can provide. */
export function pluginsOutsideBuild(overview: BinaryOverview | undefined, plugins: string[]): string[] {
  return overview ? plugins.filter((p) => !isBundledPlugin(overview, p)) : [];
}
