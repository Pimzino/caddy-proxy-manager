// End-to-end checks of the web UI (web/src) against the mock API (web/mock) in headless Google Chrome.
//
//   cd web && node mock/e2e/run.ts [scenario…]        (Node 22.18+ / 24 runs the TypeScript directly)
//
// Each scenario starts its own mock server (the `pnpm dev:mock` dev server with a fresh in-memory state and its
// environment switches) and a fresh browser tab in a fixed time zone and locale, drives the real UI (clicks, typing,
// saving) and checks both what the page shows and what reached the mock API. Output: report.json plus screenshots in
// $CPM_E2E_ARTIFACTS or mock/e2e/artifacts (git-ignored); the exit code is 1 when a check fails. CHROME=<path> selects the
// browser; CPM_E2E_DEBUG=1 logs every DevTools command. Checks that need PowerShell (pwsh) to parse the copied commands
// are skipped, not failed, without it.
//
// How this harness could fail, and the guard for each:
// - Vite or Chrome never become ready → bounded waits that report what was awaited; both are killed in `finally`.
// - A check passes because an element was missing → every page locator (window.__e2e, cdp.ts) throws when nothing matches.
// - React ignores programmatic input → values go through the native setter plus input/change events.
// - Background polling races an assertion → waits poll for the expected state with a timeout, never a fixed sleep.
// - The host's time zone or locale leaks into the expectations → each tab runs in en-US / America/New_York (UTC−4/−5),
//   where a UTC day and the local day differ, and expected labels are computed for that zone explicitly.
// - An interception leaks into a later step → each one is removed right after its step.
// - A scenario's state leaks into the next → one mock server (fresh state) per scenario.
import { spawnSync } from 'node:child_process';
import { mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import type { AccessList, BinaryOverview, BinarySettings, CaddySettings, ManagerUpdateInfo, RegenerateTokenResult, ServerSummary, SiteHost, TrafficReport } from '../../src/api/types.ts';
import { allPages, unpublishedDocs } from '../../src/docs/manifest.ts';
import { Browser, type Page, until } from './cdp.ts';
import { Mock, WEB } from './mock-server.ts';

const ARTIFACTS = process.env.CPM_E2E_ARTIFACTS || join(WEB, 'mock', 'e2e', 'artifacts');
const TZ = 'America/New_York';
const EXE = 'C:\\Program Files\\Caddy Proxy Manager\\CaddyManager.exe';

interface Check {
  scenario: string;
  ids: string[];
  check: string;
  result: 'pass' | 'fail' | 'skip';
  detail?: string;
}
const checks: Check[] = [];
const screenshots: string[] = [];

// ---------------------------------------------------------------- scenario plumbing

async function scenario(name: string, env: Record<string, string>, body: (ctx: { mock: Mock; page: Page; browser: Browser }) => Promise<void>) {
  const only = process.argv.slice(2);
  if (only.length && !only.includes(name)) return;
  console.log(`\n▶ ${name}`);
  const mock = await Mock.start(env);
  const browser = await Browser.launch();
  const page = await browser.newPage({ timeZone: TZ });
  try {
    await body({ mock, page, browser });
  } catch (err) {
    checks.push({ scenario: name, ids: [], check: 'scenario completed', result: 'fail', detail: (err as Error).stack ?? String(err) });
    console.log(`  ✗ scenario aborted: ${(err as Error).message}`);
    try {
      screenshots.push(await page.screenshot(ARTIFACTS, `${name}-failure`));
    } catch {
      /* no page */
    }
  } finally {
    await browser.close();
    mock.stop();
  }
}

/** Records one check; `fn` throws (or returns a string explaining the failure) when it does not hold. */
async function check(scenarioName: string, ids: string[], what: string, fn: () => Promise<string | void> | string | void) {
  try {
    const problem = await fn();
    if (problem) throw new Error(problem);
    checks.push({ scenario: scenarioName, ids, check: what, result: 'pass' });
    console.log(`  ✓ [${ids.join(', ')}] ${what}`);
  } catch (err) {
    checks.push({ scenario: scenarioName, ids, check: what, result: 'fail', detail: (err as Error).message });
    console.log(`  ✗ [${ids.join(', ')}] ${what}\n      ${(err as Error).message}`);
  }
}

function skip(scenarioName: string, ids: string[], what: string, why: string) {
  checks.push({ scenario: scenarioName, ids, check: what, result: 'skip', detail: why });
  console.log(`  - [${ids.join(', ')}] ${what} (skipped: ${why})`);
}

function eq(actual: unknown, expected: unknown, what: string): string | void {
  const a = JSON.stringify(actual);
  const e = JSON.stringify(expected);
  if (a !== e) return `${what}: expected ${e}, got ${a}`;
}

const js = (v: unknown) => JSON.stringify(v);
async function shot(page: Page, name: string) {
  screenshots.push(await page.screenshot(ARTIFACTS, name));
}

/** Command elements of each PowerShell command in `script`, parsed by PowerShell itself (null when pwsh is missing). */
function pwshCommands(script: string): { invocation: string; elements: string[] }[] | null {
  const ps = `
$errs = $null; $toks = $null
$ast = [System.Management.Automation.Language.Parser]::ParseInput($env:CPM_SCRIPT, [ref]$toks, [ref]$errs)
if ($errs.Count) { throw ($errs | ForEach-Object Message) -join '; ' }
$cmds = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true)
ConvertTo-Json -Depth 4 -Compress @($cmds | ForEach-Object { [pscustomobject]@{ invocation = "$($_.InvocationOperator)"; elements = @($_.CommandElements | ForEach-Object { $v = $_.SafeGetValue(); if ($null -eq $v) { $_.Extent.Text } else { "$v" } }) } })`;
  const r = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', ps], { env: { ...process.env, CPM_SCRIPT: script }, encoding: 'utf8' });
  if (r.error) return null;
  if (r.status !== 0) throw new Error(`pwsh could not parse the command: ${r.stderr}`);
  return JSON.parse(r.stdout) as { invocation: string; elements: string[] }[];
}

/** Arguments of a Windows command line (CommandLineToArgvW rules for quotes; the commands contain no backslash-quote). */
function argv(line: string): string[] {
  const out: string[] = [];
  let cur = '';
  let quoted = false;
  let any = false;
  for (const ch of line) {
    if (ch === '"') {
      quoted = !quoted;
      any = true;
    } else if (/\s/.test(ch) && !quoted) {
      if (any || cur) out.push(cur);
      cur = '';
      any = false;
    } else cur += ch;
  }
  if (any || cur) out.push(cur);
  return out;
}

// ---------------------------------------------------------------- scenarios

/** WEB-5 / TEL-6 (UTC day buckets) and WEB-4 (integer count axes) on the Traffic page. */
async function trafficScenario() {
  const S = 'traffic';
  await scenario(S, {}, async ({ mock, page }) => {
    const month = await mock.api<TrafficReport>('GET', '/api/servers/local/traffic?range=month');
    await page.goto(`${mock.base}/traffic?range=month`, `!!__e2e.card('Unique clients').querySelector('path.viz-mark')`, 'the 30-day traffic view');
    await shot(page, 'traffic-30d-new-york');

    const newest = Date.parse(month.series[month.series.length - 1].at);
    const utcLabel = `${new Intl.DateTimeFormat('en-US', { weekday: 'short', month: 'short', day: 'numeric', timeZone: 'UTC' }).format(newest)} (UTC)`;
    const localLabel = new Intl.DateTimeFormat('en-US', { weekday: 'short', month: 'short', day: 'numeric', timeZone: TZ }).format(newest);

    await check(S, ['WEB-5', 'TEL-6'], 'day buckets start at 00:00 UTC in the API (precondition)', () =>
      month.series.every((p) => p.at.endsWith('T00:00:00.000Z') || p.at.endsWith('T00:00:00Z')) ? undefined : `bucket starts: ${month.series.slice(-2).map((p) => p.at).join(', ')}`,
    );
    await check(S, ['WEB-5', 'TEL-6'], 'the 30-day view states that days are UTC calendar days', async () =>
      (await page.eval<boolean>(`__e2e.has('Days are UTC calendar days (00:00–24:00 UTC)')`)) ? undefined : 'no UTC note',
    );
    await check(S, ['WEB-5', 'TEL-6'], `newest 30-day bucket is labelled with its UTC date "${utcLabel}" (the local date west of UTC is "${localLabel}")`, async () => {
      await page.eval(`(() => { const card = __e2e.card('Requests'); __e2e.click('button[aria-label="Show data table"]', undefined, card); })()`);
      const first = await page.waitFor<string>('the data table', `(() => { const card = __e2e.card('Requests'); const td = card.querySelector('tbody tr td'); return td && td.textContent; })()`);
      await page.eval(`__e2e.click('button[aria-label="Show chart"]', undefined, __e2e.card('Requests'))`);
      return eq(first, utcLabel, 'first row of the Requests data table');
    });
    await check(S, ['WEB-5', 'TEL-6'], 'every 30-day x-axis tick sits on a bucket start and names that bucket’s UTC date', async () => {
      const c = await page.eval<{ time: { x: number; label: string }[]; xs: number[] }>(`__e2e.chart('Unique clients')`);
      if (c.time.length < 2 || c.xs.length !== month.series.length) return `ticks ${js(c.time)}, points ${c.xs.length}`;
      const md = new Intl.DateTimeFormat('en-US', { month: 'short', day: 'numeric', timeZone: 'UTC' });
      for (const t of c.time) {
        const i = c.xs.findIndex((x) => Math.abs(x - t.x) < 0.6);
        if (i < 0) return `tick "${t.label}" at x=${t.x} is between buckets (bucket x: ${c.xs.slice(0, 4).join(', ')}, …)`;
        const expected = md.format(Date.parse(month.series[i].at));
        if (t.label !== expected) return `tick at bucket ${month.series[i].at} reads "${t.label}", expected "${expected}"`;
      }
    });
    await check(S, ['WEB-5', 'TEL-6'], 'the 24-hour view states that times are local (America/New_York)', async () => {
      await page.goto(`${mock.base}/traffic`, `!!__e2e.card('Requests').querySelector('path.viz-mark')`, 'the 24-hour traffic view');
      const ok = await page.eval<boolean>(`__e2e.has('Times in your time zone (America/New_York, UTC−0')`);
      return ok ? undefined : 'no local time zone note';
    });

    // WEB-4: a quiet server. The 1-hour report is rewritten to at most 2 requests and 10 clients per minute.
    const stop = await page.intercept('*/api/servers/local/traffic?range=hour*', 'Response', (r) => {
      if (!r.body) return null;
      const rep = JSON.parse(r.body) as TrafficReport;
      rep.series = rep.series.map((p, i) => ({ ...p, requests: i % 3, uniqueClients: i % 11, status4xx: 0, status5xx: 0 }));
      return { status: 200, body: JSON.stringify(rep) };
    });
    await page.goto(`${mock.base}/traffic?range=hour`, `!!document.querySelector('svg[role="img"]')`, 'the 1-hour traffic view');
    await page.waitFor('the Requests chart', `!!__e2e.card('Requests').querySelector('path.viz-mark')`);
    await stop();
    await shot(page, 'traffic-1h-low-counts');
    await check(S, ['WEB-4'], 'requests axis (peak 2/min) reads 0, 1, 2', async () => eq((await page.eval<{ value: string[] }>(`__e2e.chart('Requests')`)).value, ['0', '1', '2'], 'value ticks'));
    await check(S, ['WEB-4'], 'unique clients axis (peak 10/min) reads 0, 5, 10', async () =>
      eq((await page.eval<{ value: string[] }>(`__e2e.chart('Unique clients')`)).value, ['0', '5', '10'], 'value ticks'),
    );
    await check(S, ['WEB-4'], 'status class columns (peak 2/min) read 0, 1, 2', async () =>
      eq((await page.eval<{ value: string[] }>(`__e2e.chart('Responses by status class')`)).value, ['0', '1', '2'], 'value ticks'),
    );
  });
}

/** WEB-1: the DNS challenge has no CNAME delegation any more — neither the host editor nor Settings › Caddy offers it. */
async function hostsScenario() {
  const S = 'hosts';
  await scenario(S, {}, async ({ mock, page }) => {
    const find = async () => (await mock.api<SiteHost[]>('GET', '/api/hosts')).find((h) => h.domains.includes('shop.example.com'))!;
    await check(S, ['WEB-1'], 'precondition: shop.example.com uses the DNS challenge', async () => eq((await find()).acmeChallenge, 'dns', 'acmeChallenge'));

    await page.goto(`${mock.base}/hosts/proxy`, `__e2e.has('shop.example.com')`, 'the proxy hosts list');
    await page.eval(`__e2e.one('tr', 'shop.example.com').click()`);
    await page.waitFor('the host editor', `!!__e2e.dialog() && __e2e.withText('[role="tab"]', 'TLS').length > 0`);
    await page.eval(`__e2e.click('[role="tab"]', 'TLS', __e2e.dialog())`);
    await page.waitFor('the ACME challenge field', `!!__e2e.control('ACME challenge', __e2e.dialog())`);
    await shot(page, 'host-dns-challenge-no-delegation');
    await check(S, ['WEB-1'], 'the TLS tab of a DNS-01 host shows no delegation select and no CNAME records', async () => {
      const shown = await page.eval<boolean>(
        `__e2e.has('Challenge delegation') || __e2e.has('_acme-challenge.shop.example.com') || __e2e.has('Check DNS')`,
      );
      return shown ? 'delegation UI still shown' : undefined;
    });
    await page.eval(`__e2e.click('button[type="submit"]', 'Save', __e2e.dialog())`);
    await page.waitFor('the editor to close after saving', `!document.querySelector('[aria-modal="true"]')`, 10_000);
    await check(S, ['WEB-1'], 'the saved host carries no delegation fields', async () => {
      const saved = (await find()) as unknown as Record<string, unknown>;
      return eq(['dnsDelegation' in saved, 'dnsOverrideDomain' in saved, saved.acmeChallenge], [false, false, 'dns'], 'saved host');
    });

    await page.goto(`${mock.base}/settings`, `__e2e.has('ACME challenge')`, 'Settings › Caddy');
    await shot(page, 'settings-acme-challenge-no-delegation');
    await check(S, ['WEB-1'], 'Settings › Caddy shows no challenge delegation panel', async () =>
      (await page.eval<boolean>(`__e2e.has('Challenge delegation') || __e2e.has('Default delegation name')`)) ? 'delegation panel still shown' : undefined,
    );
    await check(S, ['WEB-1'], 'the delegation-check endpoint is gone', async () => {
      try {
        await mock.api('POST', '/api/dns/delegation-check', { domains: ['shop.example.com'] });
        return 'POST /api/dns/delegation-check still answers';
      } catch {
        return undefined;
      }
    });
  });
}

/** WEB-2 control (no DNS-01: both challenges off is refused) and WEB-10 (membership card follows a storage save). */
async function settingsScenario() {
  const S = 'settings';
  await scenario(S, {}, async ({ mock, page }) => {
    await page.goto(`${mock.base}/settings`, `__e2e.has('Disable HTTP-01 challenge')`, 'Settings › Caddy');
    await page.eval(`__e2e.control('Disable HTTP-01 challenge').click(); __e2e.control('Disable TLS-ALPN-01 challenge').click()`);
    await page.eval(`__e2e.click('button[type="submit"]', 'Save')`);
    await check(S, ['WEB-2'], 'without DNS-01, disabling both HTTP-01 and TLS-ALPN-01 is still refused before saving', async () => {
      // The warning turns into an error (a role="alert" danger callout) when the save is refused.
      await page.waitFor('the challenge error', `__e2e.withText('[role="alert"]', 'TLS-ALPN-01').length > 0`);
      const s = await mock.api<CaddySettings>('GET', '/api/settings/caddy');
      return eq([s.disableHttpChallenge, s.disableTlsAlpnChallenge], [false, false], 'stored challenges');
    });
    await check(S, ['WEB-2'], 'the error says DNS-01 as the default challenge is the alternative', async () =>
      (await page.eval<boolean>(`__e2e.has('Keep HTTP-01 or TLS-ALPN-01 enabled, or make DNS-01 (with a DNS provider) the default challenge')`)) ? undefined : 'old wording',
    );
    await shot(page, 'settings-no-challenge-left');

    await page.goto(`${mock.base}/settings?tab=cluster`, `__e2e.has('Cluster membership') && __e2e.has('Storage backend')`, 'Settings › Cluster');
    await check(S, ['WEB-10'], 'precondition: the membership card shows local storage', async () => eq(await page.eval(`__e2e.dd('Caddy storage')`), 'Local folder', 'Caddy storage'));
    await page.eval(`__e2e.click('[role="radio"]', 'Shared folder')`);
    await page.waitFor('the folder field', `!!__e2e.control('Folder')`);
    await page.eval(`__e2e.setLabel('Folder', '\\\\\\\\fs01\\\\caddy$\\\\storage')`);
    await page.eval(`__e2e.click('button[type="submit"]', 'Save')`);
    await until('the storage save', async () => (await mock.api<CaddySettings>('GET', '/api/settings/caddy')).storageBackend === 'fileSystem', 10_000);
    await check(S, ['WEB-10'], 'after saving, the membership card shows the shared folder without a reload', async () => {
      await page.waitFor('the membership card to follow', `__e2e.dd('Caddy storage') === 'Shared folder'`, 5_000);
    });
    await shot(page, 'settings-cluster-shared-storage');
  });
}

/**
 * URL pattern locations in the host editor (Caddy v2.11.6+ url_pattern matcher).
 * Ways it could fail: an existing pattern location opens as a path prefix; switching "Match by" keeps the strip-prefix
 * option or the old pattern; an empty or malformed pattern is saved; the saved location lacks the pattern or its
 * ignore-case flag.
 */
async function urlPatternScenario() {
  const S = 'url-pattern';
  await scenario(S, {}, async ({ mock, page }) => {
    const find = async () => (await mock.api<SiteHost[]>('GET', '/api/hosts')).find((h) => h.domains.includes('api.example.com'))!;
    await page.goto(`${mock.base}/hosts/proxy`, `__e2e.has('api.example.com')`, 'the proxy hosts list');
    await page.eval(`__e2e.one('tr', 'api.example.com').click()`);
    await page.waitFor('the host editor', `!!__e2e.dialog() && __e2e.withText('[role="tab"]', 'Locations').length > 0`);
    await page.eval(`__e2e.click('[role="tab"]', 'Locations', __e2e.dialog())`);
    await page.waitFor('the locations', `__e2e.all('label', __e2e.dialog()).some((l) => __e2e.norm(l.textContent).startsWith('URL pattern'))`);
    await check(S, ['PATTERN-1'], 'the stored locations open as one path prefix and one URL pattern, the latter without “Strip path prefix”', async () =>
      eq(
        await page.eval(
          `[__e2e.control('Path prefix', __e2e.dialog()).value, __e2e.control('URL pattern', __e2e.dialog()).value, __e2e.withText('label', 'Strip path prefix', __e2e.dialog()).length]`,
        ),
        ['/v2', '/files/:id', 1],
        'fields',
      ),
    );

    await page.eval(`__e2e.setLabel('URL pattern', 'files/:id', __e2e.dialog())`);
    await page.eval(`__e2e.click('button[type="submit"]', 'Save', __e2e.dialog())`);
    await check(S, ['PATTERN-2'], 'a pattern without a leading / or scheme is refused before saving', async () => {
      await page.waitFor('the pattern error', `__e2e.has('Start the pattern with / (any host), or with a scheme and host.')`);
      return eq((await find()).locations[1].urlPattern, '/files/:id', 'stored pattern');
    });

    await page.eval(`__e2e.setLabel('URL pattern', '/files/:id/*', __e2e.dialog())`);
    // Advanced tab: this host's own idle timeouts.
    await page.eval(`__e2e.click('[role="tab"]', 'Advanced', __e2e.dialog())`);
    await page.waitFor('the idle timeout fields', `!!__e2e.control('Upload idle timeout (seconds)', __e2e.dialog())`);
    await check(S, ['TIMEOUT-1'], 'the host’s idle timeouts are empty and show the global values (60 s) as placeholders', async () =>
      eq(
        await page.eval(
          `['Upload idle timeout (seconds)', 'Download idle timeout (seconds)'].map((l) => [__e2e.control(l, __e2e.dialog()).value, __e2e.control(l, __e2e.dialog()).placeholder])`,
        ),
        [['', '60'], ['', '60']],
        'value and placeholder',
      ),
    );
    await page.eval(`__e2e.setLabel('Upload idle timeout (seconds)', '5000', __e2e.dialog())`);
    await page.eval(`__e2e.click('button[type="submit"]', 'Save', __e2e.dialog())`);
    await check(S, ['TIMEOUT-2'], 'a timeout above an hour is refused before saving', async () => {
      await page.waitFor('the timeout error', `__e2e.has('Enter 1 to 3600 seconds, or leave empty.')`);
      return eq((await find()).readIdleTimeoutSeconds ?? null, null, 'stored timeout');
    });
    await page.eval(`__e2e.setLabel('Upload idle timeout (seconds)', '300', __e2e.dialog())`);
    await page.eval(`__e2e.setLabel('Minimum upload rate (bytes/s)', '0', __e2e.dialog())`);
    await page.eval(`__e2e.setLabel('Largest write (KiB)', '16', __e2e.dialog())`);
    await page.eval(`__e2e.click('[role="tab"]', 'Locations', __e2e.dialog())`);
    await page.waitFor('the locations', `!!__e2e.control('URL pattern', __e2e.dialog())`);
    await page.eval(`__e2e.control('Ignore case', __e2e.dialog()).click()`);
    await shot(page, 'host-url-pattern-location');
    await page.eval(`__e2e.click('button[type="submit"]', 'Save', __e2e.dialog())`);
    await page.waitFor('the editor to close after saving', `!document.querySelector('[aria-modal="true"]')`, 10_000);
    await check(S, ['PATTERN-3'], 'the saved host carries the pattern, its ignore-case flag, no strip prefix and its own upload idle timeout', async () => {
      const l = (await find()).locations;
      return eq(
        [l[0].path, l[0].urlPattern ?? null, l[1].urlPattern, l[1].urlPatternIgnoreCase, l[1].stripPrefix, (await find()).readIdleTimeoutSeconds, (await find()).writeIdleTimeoutSeconds ?? null],
        ['/v2', null, '/files/:id/*', true, false, 300, null],
        'saved locations',
      );
    });
    await check(S, ['TIMEOUT-3'], 'the saved host carries its own rates (0 = no minimum) and largest write, and leaves the other rate empty', async () => {
      const h = await find();
      return eq([h.readMinRateBytes, h.writeMinRateBytes ?? null, h.maxWriteChunkKb], [0, null, 16], 'saved limits');
    });
  });
}

/**
 * Advanced upstream options in the host editor.
 * Ways it could fail: saving a host without touching the options stores some; the groups open by default and bury the ordinary
 * fields; a value lands on the wrong field; an error in a collapsed group is not visible; policy fields or weights show for other
 * policies; a stored proxy password is shown, lost, or copied to a duplicate; a location edits the host's options.
 */
async function upstreamOptionsScenario() {
  const S = 'upstream-options';
  await scenario(S, {}, async ({ mock, page }) => {
    const find = async () => (await mock.api<SiteHost[]>('GET', '/api/hosts')).find((h) => h.domains.includes('grafana.example.com'))!;
    const open = async () => {
      await page.eval(`__e2e.one('tr', 'grafana.example.com').click()`);
      await page.waitFor('the host editor', `!!__e2e.dialog() && __e2e.has('Advanced upstream options')`);
    };
    const save = async () => {
      await page.eval(`__e2e.click('button[type="submit"]', 'Save', __e2e.dialog())`);
      await page.waitFor('the editor to close after saving', `!document.querySelector('[aria-modal="true"]')`, 10_000);
    };
    const group = (title: string) => page.eval(`__e2e.click('summary', ${js(title)}, __e2e.dialog())`);
    await page.goto(`${mock.base}/hosts/proxy`, `__e2e.has('grafana.example.com')`, 'the proxy hosts list');
    await open();
    await check(S, ['UPOPT-1'], 'every group of advanced options is collapsed, and saving an untouched host stores none', async () => {
      const expanded = await page.eval(`__e2e.all('details[open]', __e2e.dialog()).length`);
      await save();
      const h = await find();
      return eq([expanded, h.balancing ?? null, h.passiveHealthCheck ?? null, h.upstreamOptions ?? null], [0, null, null, null], 'stored options');
    });

    await open();
    await page.eval(`__e2e.setLabel('Load balancing', 'weightedRoundRobin', __e2e.dialog())`);
    await page.waitFor('the weights', `!!document.querySelector('[aria-label="Upstream 2 weight"]')`);
    await page.eval(`__e2e.set(document.querySelector('[aria-label="Upstream 2 weight"]'), '3')`);
    await group('Retries');
    await page.eval(`__e2e.setLabel('Most retries', '2', __e2e.dialog())`);
    await page.eval(`__e2e.control('PUT', __e2e.dialog()).click()`);
    await group('Connection');
    await page.eval(`__e2e.setLabel('Response timeout (seconds)', '30', __e2e.dialog())`);
    await group('Forward proxy');
    await page.eval(`__e2e.setLabel('Connect', 'url', __e2e.dialog())`);
    await group('Forward proxy');
    await page.eval(`__e2e.click('button[type="submit"]', 'Save', __e2e.dialog())`);
    await check(S, ['UPOPT-2'], 'an error in a collapsed group opens it', async () => {
      await page.waitFor('the proxy error', `__e2e.has('Enter the proxy as a URL')`);
      return eq(await page.eval(`!!__e2e.control('Proxy URL', __e2e.dialog())`), true, 'field visible');
    });
    await page.eval(`__e2e.setLabel('Proxy URL', 'http://svc@proxy.lan:3128', __e2e.dialog())`);
    await page.eval(`__e2e.setLabel('Proxy password', 'geheim', __e2e.dialog())`);
    await shot(page, 'host-upstream-options');
    await save();
    await check(S, ['UPOPT-3'], 'the saved host carries the values and no password', async () => {
      const h = await find();
      return eq(
        [h.loadBalancing, h.upstreams.map((u) => u.weight ?? null), h.balancing?.retries, h.balancing?.retryMethods, h.upstreamOptions?.responseHeaderTimeoutSeconds, h.upstreamOptions?.hasForwardProxyPassword, JSON.stringify(h).includes('geheim')],
        ['weightedRoundRobin', [null, 3], 2, ['PUT'], 30, true, false],
        'saved options',
      );
    });

    await open();
    await check(S, ['UPOPT-4'], 'the collapsed groups say how much is set, and the password is not shown', async () => {
      const counts = await page.eval(`__e2e.all('summary', __e2e.dialog()).map((b) => __e2e.norm(b.textContent)).filter((t) => / set$/.test(t)).map((t) => t.split(/[A-Z]/)[1] && t.match(/\\d+ set$/)[0])`);
      await group('Forward proxy');
      const password = await page.eval(`[__e2e.control('Proxy password', __e2e.dialog()).value, __e2e.control('Proxy password', __e2e.dialog()).placeholder]`);
      return eq([counts, password], [['2 set', '1 set', '1 set'], ['', 'unchanged']], 'groups');
    });
    await page.eval(`__e2e.setLabel('Load balancing', 'header', __e2e.dialog())`);
    await page.eval(`__e2e.setLabel('Request header', 'X-Tenant', __e2e.dialog())`);
    await check(S, ['UPOPT-5'], 'a header policy asks for the header, not for weights', async () => eq(await page.eval(`!!document.querySelector('[aria-label="Upstream 2 weight"]')`), false, 'weights shown'));
    await save();
    await open();
    await page.eval(`__e2e.setLabel('Load balancing', 'cookie', __e2e.dialog())`);
    await page.eval(`__e2e.setLabel('Cookie secret', 'geheim', __e2e.dialog())`);
    await group('Upstreams from DNS');
    await page.eval(`__e2e.setLabel('Find the upstreams with', 'a', __e2e.dialog())`);
    await page.eval(`__e2e.click('button', 'Add another DNS name', __e2e.dialog())`);
    await page.waitFor('the second name', `__e2e.has('And with (2)')`);
    await page.eval(`__e2e.setLabel('Find the upstreams with', '', __e2e.dialog())`);
    await save();
    await check(S, ['UPOPT-7'], 'the cookie secret is stored but not returned, and going back to the list removes every DNS name', async () => {
      const h = await find();
      return eq([h.balancing?.hasCookieSecret, JSON.stringify(h).includes('geheim'), h.upstreamOptions?.dynamic ?? null, h.upstreamOptions?.additionalDynamic], [true, false, null, []], 'saved options');
    });
    await check(S, ['UPOPT-6'], 'the password survives a save, and the header is stored', async () => {
      const h = await find();
      return eq([h.balancing?.hashKey, h.upstreamOptions?.hasForwardProxyPassword], ['X-Tenant', true], 'saved options');
    });
  });
}

/**
 * "Log level by path" on the host editor's Advanced tab (Caddy v2.11.8+ log_level).
 * Ways it could fail: the field shows while the access log is off, or is missing while it is on; an empty path, a path
 * without a leading / or *, or the same path twice (in another case) is saved; the chosen level is not saved, or the
 * rules come back in another order; the stored rules do not show when the host is opened again.
 */
async function logLevelsScenario() {
  const S = 'log-levels';
  await scenario(S, {}, async ({ mock, page }) => {
    const find = async () => (await mock.api<SiteHost[]>('GET', '/api/hosts')).find((h) => h.domains.includes('app.example.com'))!;
    const path = (i: number) => `__e2e.one('input[aria-label="Path of log level rule ${i}"]', undefined, __e2e.dialog())`;
    const level = (i: number) => `__e2e.one('select[aria-label="Level of log level rule ${i}"]', undefined, __e2e.dialog())`;
    const save = async () => page.eval(`__e2e.click('button[type="submit"]', 'Save', __e2e.dialog())`);
    const open = async () => {
      await page.goto(`${mock.base}/hosts/proxy`, `__e2e.has('app.example.com')`, 'the proxy hosts list');
      await page.eval(`__e2e.one('tr', 'app.example.com').click()`);
      await page.waitFor('the host editor', `!!__e2e.dialog() && __e2e.withText('[role="tab"]', 'Advanced').length > 0`);
      await page.eval(`__e2e.click('[role="tab"]', 'Advanced', __e2e.dialog())`);
      await page.waitFor('the Advanced tab', `__e2e.withText('label', 'Access log', __e2e.dialog()).length > 0`);
    };
    await open();
    await check(S, ['LOGLEVEL-1'], 'with the access log on, the field shows with no rules; it hides when the access log is turned off', async () => {
      const on = await page.eval(`[__e2e.withText('label', 'Log level by path', __e2e.dialog()).length, __e2e.all('input[aria-label^="Path of log level rule"]', __e2e.dialog()).length]`);
      await page.eval(`__e2e.control('Access log', __e2e.dialog()).click()`);
      await page.waitFor('the field to hide', `__e2e.withText('label', 'Log level by path', __e2e.dialog()).length === 0`);
      await page.eval(`__e2e.control('Access log', __e2e.dialog()).click()`);
      await page.waitFor('the field to come back', `__e2e.withText('label', 'Log level by path', __e2e.dialog()).length === 1`);
      return eq(on, [1, 0], 'label count, rule count');
    });

    await page.eval(`__e2e.click('button', 'Add rule', __e2e.dialog())`);
    await page.eval(`__e2e.set(${path(1)}, 'healthz')`);
    await save();
    await check(S, ['LOGLEVEL-2'], 'a path without a leading / or * is refused before saving', async () => {
      await page.waitFor('the path error', `__e2e.has('Start the path with / (or * to match the end of paths, e.g. *.php).')`);
      return eq((await find()).accessLogLevels ?? [], [], 'stored rules');
    });
    await page.eval(`__e2e.set(${path(1)}, '/healthz')`);
    await page.eval(`__e2e.click('button', 'Add rule', __e2e.dialog())`);
    await page.eval(`__e2e.set(${path(2)}, '/HEALTHZ')`);
    await save();
    await check(S, ['LOGLEVEL-3'], 'the same path twice, in another case, is refused before saving', async () => {
      await page.waitFor('the duplicate error', `__e2e.has('The path /HEALTHZ has more than one rule.')`);
      return eq((await find()).accessLogLevels ?? [], [], 'stored rules');
    });
    await page.eval(`__e2e.set(${path(2)}, ' /api/* ')`);
    await page.eval(`__e2e.set(${level(2)}, 'warn')`);
    await page.eval(`__e2e.click('button', 'Add rule', __e2e.dialog())`);
    await page.eval(`__e2e.set(${path(3)}, '')`);
    await save();
    await check(S, ['LOGLEVEL-4'], 'an empty path is refused before saving', async () => {
      await page.waitFor('the empty path error', `__e2e.has('Enter a path, for example /healthz or /api/*.')`);
      return eq((await find()).accessLogLevels ?? [], [], 'stored rules');
    });
    await page.eval(`__e2e.click('button[aria-label="Remove log level rule 3"]', undefined, __e2e.dialog())`);
    await save();
    await page.waitFor('the editor to close after saving', `!document.querySelector('[aria-modal="true"]')`, 10_000);
    await check(S, ['LOGLEVEL-5'], 'the saved host carries the rules in order, with trimmed paths and their levels', async () =>
      eq((await find()).accessLogLevels, [{ path: '/healthz', level: 'debug' }, { path: '/api/*', level: 'warn' }], 'stored rules'),
    );
    await open();
    await check(S, ['LOGLEVEL-6'], 'opening the host again shows the stored rules', async () =>
      eq(await page.eval(`[[${path(1)}.value, ${level(1)}.value], [${path(2)}.value, ${level(2)}.value]]`), [['/healthz', 'debug'], ['/api/*', 'warn']], 'rules in the editor'),
    );
  });
}

/**
 * "Time format of plain-text listings" on a static site's Details tab (Caddy v2.11.9+ browse plain_time_format).
 * Ways it could fail: the field shows while directory browsing is off, or is missing while it is on; a format without
 * any element of Go's reference time (printed literally by Caddy) is saved; the saved format is not trimmed, or
 * browsing is not saved with it; the stored format does not show when the site is opened again.
 */
async function browseTimeFormatScenario() {
  const S = 'browse-time-format';
  await scenario(S, {}, async ({ mock, page }) => {
    const LABEL = 'Time format of plain-text listings';
    const find = async () => (await mock.api<SiteHost[]>('GET', '/api/hosts')).find((h) => h.domains.includes('docs.example.com'))!;
    const field = `__e2e.control(${js(LABEL)}, __e2e.dialog())`;
    const shown = `__e2e.withText('label', ${js(LABEL)}, __e2e.dialog()).length`;
    const save = async () => page.eval(`__e2e.click('button[type="submit"]', 'Save', __e2e.dialog())`);
    const open = async () => {
      await page.goto(`${mock.base}/hosts/static`, `__e2e.has('docs.example.com')`, 'the static sites list');
      await page.eval(`__e2e.one('tr', 'docs.example.com').click()`);
      await page.waitFor('the site editor', `!!__e2e.dialog() && __e2e.withText('label', 'Root folder', __e2e.dialog()).length > 0`);
    };
    await open();
    await check(S, ['BROWSEFMT-1'], 'the field is hidden while directory browsing is off and shows when it is turned on', async () => {
      const off = await page.eval(shown);
      await page.eval(`__e2e.control('Directory browsing', __e2e.dialog()).click()`);
      await page.waitFor('the field to show', `${shown} === 1`);
      return eq([off, await page.eval(`${field}.value`)], [0, ''], 'label count while off, value when shown');
    });

    await page.eval(`__e2e.set(${field}, 'YYYY-MM-DD')`);
    await save();
    await check(S, ['BROWSEFMT-2'], 'a format without an element of the reference time is refused before saving', async () => {
      await page.waitFor('the format error', `__e2e.has("Write the format with Go's reference time Mon Jan 2 15:04:05 MST 2006, for example 2006-01-02 15:04.")`);
      const h = await find();
      return eq([h.browse, h.browsePlainTimeFormat ?? null], [false, null], 'stored browse, format');
    });

    await page.eval(`__e2e.set(${field}, ' 2006-01-02 15:04 ')`);
    await save();
    await page.waitFor('the editor to close after saving', `!document.querySelector('[aria-modal="true"]')`, 10_000);
    await check(S, ['BROWSEFMT-3'], 'the saved site has browsing on and the trimmed format', async () => {
      const h = await find();
      return eq([h.browse, h.browsePlainTimeFormat], [true, '2006-01-02 15:04'], 'stored browse, format');
    });
    await open();
    await check(S, ['BROWSEFMT-4'], 'opening the site again shows the stored format', async () =>
      eq(await page.eval(`${field}.value`), '2006-01-02 15:04', 'format in the editor'),
    );
  });
}

/**
 * Settings › Caddy › Request limits and headers (server options of Caddy v2.11.6+).
 * Ways it could fail: the section is missing; the placeholders do not show Caddy's defaults; out-of-range numbers or a
 * header name Caddy would refuse reach the API; valid values are not saved as typed; an emptied field is not sent as
 * "use the default" (null).
 */
async function requestLimitsScenario() {
  const S = 'request-limits';
  await scenario(S, {}, async ({ mock, page }) => {
    const stored = () => mock.api<CaddySettings>('GET', '/api/settings/caddy');
    const addHeader = (name: string) =>
      page.eval(
        `(() => { const el = __e2e.control('Request headers to keep'); el.scrollIntoView({ block: 'center' }); __e2e.set(el, ${js(name)}); el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })); return true; })()`,
      );
    await page.goto(
      `${mock.base}/settings`,
      `__e2e.has('Request limits and headers') && !!__e2e.control('Request header limit (KiB)')`,
      'Settings › Caddy',
    );
    await check(S, ['LIMITS-1'], 'empty fields show Caddy’s defaults (16 KiB, 60 s, 60 s) as placeholders', async () =>
      eq(
        await page.eval(
          `['Request header limit (KiB)', 'Upload idle timeout (seconds)', 'Download idle timeout (seconds)'].map((l) => [__e2e.control(l).value, __e2e.control(l).placeholder])`,
        ),
        [['', '16'], ['', '60'], ['', '60']],
        'value and placeholder',
      ),
    );

    await page.eval(`__e2e.setLabel('Request header limit (KiB)', '2000')`);
    await page.eval(`__e2e.setLabel('Upload idle timeout (seconds)', '0')`);
    await page.eval(`__e2e.click('button[type="submit"]', 'Save')`);
    await check(S, ['LIMITS-2'], 'out-of-range limits are refused before saving', async () => {
      await page.waitFor('the range errors', `__e2e.has('Enter 4 to 1024 KiB, or leave empty.') && __e2e.has('Enter 1 to 3600 seconds, or leave empty.')`);
      const s = await stored();
      return eq([s.maxRequestHeaderKb ?? null, s.readIdleTimeoutSeconds ?? null], [null, null], 'stored limits');
    });

    await addHeader('X-Normal');
    await check(S, ['LIMITS-3'], 'a header name without an underscore or a dot is not added', async () => {
      await page.waitFor('the entry error', `__e2e.has('X-Normal: no underscore or dot')`);
    });
    await addHeader('SM_USER');
    await addHeader('webhook_*');
    await page.eval(`__e2e.setLabel('Proxy-Status name', 'bad"name')`);
    await page.eval(`__e2e.setLabel('Rotate access logs every (days)', '400')`);
    await page.eval(`__e2e.click('button[type="submit"]', 'Save')`);
    await check(S, ['LIMITS-6'], 'a Proxy-Status name with a quote and a rotation above a year are refused before saving', async () => {
      await page.waitFor('the errors', `__e2e.has('without quotes or backslashes') && __e2e.has('Enter 1 to 365 days, or leave empty.')`);
      const s = await stored();
      return eq([s.proxyStatusName ?? null, s.accessLogRollDays ?? null], [null, null], 'stored');
    });
    await page.eval(`__e2e.setLabel('Proxy-Status name', 'edge01.example.com')`);
    await page.eval(`__e2e.setLabel('Minimum upload rate (bytes/s)', '500')`);
    await page.eval(`__e2e.setLabel('Largest write (KiB)', '32')`);
    await page.eval(
      `(() => { const el = __e2e.control('Certificates without a site'); for (const n of ['bad..name', 'mail.example.com']) { __e2e.set(el, n); el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })); } return true; })()`,
    );
    await page.eval(`__e2e.setLabel('Rotate access logs every (days)', '7')`);
    await page.eval(
      `(() => { const el = __e2e.control('Cookies hashed in access logs'); for (const n of ['a=b', 'ASP.NET_SessionId']) { __e2e.set(el, n); el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })); } return true; })()`,
    );
    await page.eval(`__e2e.setLabel('Request header limit (KiB)', '64')`);
    await page.eval(`__e2e.setLabel('Upload idle timeout (seconds)', '120')`);
    await page.eval(`__e2e.setLabel('Download idle timeout (seconds)', '30')`);
    await shot(page, 'settings-request-limits');
    await page.eval(`__e2e.click('button[type="submit"]', 'Save')`);
    await check(S, ['LIMITS-4'], 'valid limits and header names are saved as typed', async () => {
      await until('the save', async () => (await stored()).maxRequestHeaderKb === 64, 8_000);
      const s = await stored();
      return eq(
        [s.maxRequestHeaderKb, s.readIdleTimeoutSeconds, s.writeIdleTimeoutSeconds, s.keptRequestHeaders, s.proxyStatusName, s.accessLogRollDays, s.accessLogHashedCookies, s.readMinRateBytes, s.writeMinRateBytes ?? null, s.maxWriteChunkKb, s.certificateNames],
        [64, 120, 30, ['SM_USER', 'webhook_*'], 'edge01.example.com', 7, ['ASP.NET_SessionId'], 500, null, 32, ['mail.example.com']],
        'stored settings',
      );
    });

    // The form is disabled while the save is pending.
    await page.waitFor('the form to accept input again', `__e2e.has('Settings saved and applied') && !__e2e.control('Request header limit (KiB)').matches(':disabled')`);
    await page.eval(`__e2e.setLabel('Request header limit (KiB)', '')`);
    await page.waitFor('unsaved changes', `__e2e.has('Unsaved changes')`);
    await page.eval(`__e2e.click('button[type="submit"]', 'Save')`);
    await check(S, ['LIMITS-5'], 'emptying a limit returns it to Caddy’s default and keeps the others', async () => {
      await until('the cleared limit', async () => (await stored()).maxRequestHeaderKb == null, 8_000);
      const s = await stored();
      return eq([s.readIdleTimeoutSeconds, s.keptRequestHeaders], [120, ['SM_USER', 'webhook_*']], 'other settings');
    });
  });
}

/**
 * Browse buttons of path fields. Ways this can fail: (1) a choice does not reach the field or the API; (2) a file field
 * offers other files, or a folder that may not be served can be chosen; (3) choosing something submits or closes the form
 * behind the picker; (4) an error leaves the picker stuck; (5) a path field has no Browse button; (6) an operator gets one
 * where the server refuses.
 */
async function filePickerScenario() {
  const S = 'file-picker';
  const names = `[...__e2e.dialog().querySelectorAll('li button')].map((b) => b.textContent)`;
  const helpers = (page: Page) => ({
    openAt: async (label: string) => {
      await page.eval(`__e2e.control(${js(label)}).parentElement.querySelector('button[aria-haspopup="dialog"]').click()`);
      await page.waitFor('the picker', `__e2e.dialog().textContent.includes('on the server') && !!__e2e.dialog().querySelector('[aria-busy="false"]')`);
    },
    into: async (name: string, then: string) => {
      await page.eval(`__e2e.click('li button', ${js(name)}, __e2e.dialog())`);
      await page.waitFor(`the folder ${then}`, `__e2e.dialog().querySelector('[aria-label="Folder"]').value === ${js(then)} && ${names}.length > 0`);
    },
    type: async (path: string) => {
      await page.eval(`__e2e.set(__e2e.dialog().querySelector('[aria-label="Folder"]'), ${js(path)})`);
      await page.eval(`__e2e.click('button', 'Go', __e2e.dialog())`);
    },
    use: `[...__e2e.dialog().querySelectorAll('button')].find((b) => b.textContent === 'Use this folder')`,
    value: (label: string) => page.eval(`__e2e.control(${js(label)}).value`),
  });
  await scenario(S, {}, async ({ mock, page }) => {
    const h = helpers(page);
    await page.goto(`${mock.base}/hosts/static`, `__e2e.has('downloads.corp.example.com')`, 'the static sites');
    await page.eval(`__e2e.click('button', 'Add static site')`);
    await page.waitFor('the editor', `!!__e2e.dialog()`);
    await page.eval(`__e2e.set(__e2e.dialog().querySelector('input'), 'picked.example.com')`);
    await h.openAt('Root folder');
    await check(S, ['FILES-1'], 'an empty field starts at the drives, which cannot be chosen', async () =>
      eq(await page.eval(`[${names}, ${h.use}.disabled]`), [['C:\\', 'D:\\ (Data)'], true], 'picker'));
    await h.into('C:', 'C:\\');
    await check(S, ['FILES-2'], 'a website is not offered protected folders', async () => eq(await page.eval(names), ['ProgramData', 'Users'], 'folders'));
    await h.type('D:\\Nowhere');
    await page.waitFor('the error', `__e2e.has('was not found on this server')`);
    await check(S, ['FILES-13'], 'Go tries the same path again after an error, and the path box is not tied to the field behind it', async () => {
      let asked = 0;
      const off = await page.intercept('*/api/files/browse', 'Request', () => { asked++; return null; });
      await page.eval(`__e2e.click('button', 'Go', __e2e.dialog())`);
      await until('a second request', async () => asked === 1, 5_000);
      await off();
      await page.waitFor('its answer', `!!__e2e.dialog().querySelector('[aria-busy="false"]') && !!__e2e.dialog().querySelector('[aria-label="Show drives"]')`);
      return eq(await page.eval(`__e2e.dialog().querySelector('[aria-label="Folder"]').id === __e2e.control('Root folder').id`), false, 'same id');
    });
    await page.eval(`__e2e.click('[aria-label="Show drives"]', undefined, __e2e.dialog())`);
    await page.waitFor('the drives', `${names}.length === 2`);
    await h.into('D:', 'D:\\');
    await h.into('Sites', 'D:\\Sites');
    await h.into('intranet', 'D:\\Sites\\intranet');
    await page.eval(`__e2e.set(__e2e.dialog().querySelector('[aria-label="Folder"]'), 'D:\\\\Sites\\\\errors')`);
    await check(S, ['FILES-12'], 'a path that was typed but not opened cannot be chosen by mistake', async () => eq(await page.eval(`${h.use}.disabled`), true, 'Use this folder disabled'));
    await h.type('D:\\Sites\\intranet');
    await page.waitFor('the folder again', `!${h.use}.disabled`);
    await page.eval(`${h.use}.click()`);
    await check(S, ['FILES-3'], 'after a wrong path the picker goes on; the chosen folder is in the field and the editor is still open', async () =>
      eq([await h.value('Root folder'), await page.eval(`document.querySelectorAll('[aria-modal="true"]').length`)], ['D:\\Sites\\intranet', 1], 'field and dialogs'));
    await h.openAt('Root folder');
    await check(S, ['FILES-4'], 'a filled field opens where it points', async () => eq(await page.eval(`__e2e.dialog().querySelector('[aria-label="Folder"]').value`), 'D:\\Sites\\intranet', 'folder'));
    await page.send('Input.dispatchKeyEvent', { type: 'keyDown', key: 'Escape', code: 'Escape', windowsVirtualKeyCode: 27 });
    await check(S, ['FILES-5'], 'Escape closes only the picker', async () => eq(await page.eval(`document.querySelectorAll('[aria-modal="true"]').length`), 1, 'dialogs'));

    await page.eval(`__e2e.set(__e2e.control('Root folder'), 'D:\\\\Sites\\\\new\\\\')`);
    await h.openAt('Root folder');
    await check(S, ['FILES-14'], 'a folder that does not exist yet: the picker says that it shows another one, and Cancel keeps the path', async () => {
      await page.waitFor('the notice', `__e2e.has('does not exist yet. Showing D:\\\\Sites.')`);
      await page.eval(`__e2e.click('button', 'Cancel', __e2e.dialog())`);
      return eq(await h.value('Root folder'), 'D:\\Sites\\new\\', 'field');
    });
    await page.eval(`__e2e.set(__e2e.control('Root folder'), 'D:\\\\Sites\\\\')`);
    await h.openAt('Root folder');
    await page.eval(`__e2e.click('li button', 'downloads', __e2e.dialog())`);
    await page.waitFor('the empty folder', `__e2e.has('No subfolders.')`);
    await check(S, ['FILES-15'], 'a folder without subfolders can be used; no notice for a path that exists; the open folder has a name', async () =>
      eq(await page.eval(`[__e2e.has('No subfolders. Files are not shown here. You can use this folder.'), __e2e.has('does not exist yet'), ${h.use}.disabled, __e2e.dialog().querySelector('[role="region"]').getAttribute('aria-label')]`), [true, false, false, 'Contents of D:\\Sites\\downloads'], 'picker'));
    await page.eval(`__e2e.click('button', 'Cancel', __e2e.dialog())`);

    await page.goto(`${mock.base}/certificates`, `__e2e.has('Legacy intranet (Sectigo)')`, 'the certificates');
    await page.eval(`__e2e.click('button', 'Add certificate')`);
    await page.waitFor('the dialog', `!!__e2e.dialog()`);
    await page.eval(`__e2e.click('[role="tab"]', 'File path', __e2e.dialog())`);
    await h.openAt('Certificate path');
    await h.type('C:\\ProgramData\\pki');
    await page.waitFor('the files', `${names}.length > 0`);
    await check(S, ['FILES-6'], 'a file field lists only the files it accepts', async () => eq(await page.eval(names), ['intermediate.crt', 'root.pem'], 'files'));
    await h.type('\\\\fileserver\\pki\\web01');
    await page.waitFor('the share', `${names}.includes('fullchain.pem')`);
    await page.eval(`__e2e.click('li button', 'fullchain.pem', __e2e.dialog())`);
    await check(S, ['FILES-7'], 'an admin can choose a file on a share', async () => eq(await h.value('Certificate path'), '\\\\fileserver\\pki\\web01\\fullchain.pem', 'field'));

    await page.goto(`${mock.base}/settings?tab=backup`, `__e2e.has('Backups to keep')`, 'the backup settings');
    await h.openAt('Folder');
    await h.type('D:\\Backups');
    await page.waitFor('the folder', `!!${h.use} && !${h.use}.disabled && __e2e.dialog().querySelector('[aria-label="Folder"]').value === 'D:\\\\Backups'`);
    await page.eval(`${h.use}.click()`);
    await page.eval(`__e2e.click('button', 'Save')`);
    await check(S, ['FILES-8'], 'the chosen backup folder is saved', async () => {
      await until('the saved folder', async () => (await mock.api<{ directory?: string }>('GET', '/api/settings/backup')).directory === 'D:\\Backups', 10_000);
    });
    await page.goto(`${mock.base}/settings?tab=caddy`, `__e2e.has('Certificate store path')`, 'the Caddy settings');
    await h.openAt('Certificate store path');
    await page.goto(`${mock.base}/settings?tab=ui`, `__e2e.has('About this installation') && __e2e.all('[role="switch"]').some((x) => x.getAttribute('aria-checked') === 'false')`, 'the UI settings');
    await page.eval(`(() => { const s = __e2e.all('[role="switch"]').find((x) => x.getAttribute('aria-checked') === 'false'); s.click(); return true; })()`);
    await page.waitFor('the PFX field', `__e2e.has('PFX certificate path')`);
    await h.openAt('PFX certificate path');
    await check(S, ['FILES-9'], 'the certificate store and the console certificate can be browsed too', () => undefined);
  });
  await scenario(S, { MOCK_ROLE: 'operator' }, async ({ mock, page }) => {
    const h = helpers(page);
    await page.goto(`${mock.base}/hosts/static`, `__e2e.has('downloads.corp.example.com')`, 'the static sites');
    await page.eval(`__e2e.one('tr', 'downloads.corp.example.com').click()`);
    await page.waitFor('the editor', `!!__e2e.dialog()`);
    await h.openAt('Root folder');
    await h.type('\\\\fileserver\\pki');
    await check(S, ['FILES-10'], 'an operator can browse for a website, but not a share', async () => {
      await page.waitFor('the refusal', `__e2e.has('Only administrators can browse a network share')`);
    });
    await page.goto(`${mock.base}/settings?tab=caddy`, `__e2e.has('Certificate store path')`, 'the Caddy settings');
    await check(S, ['FILES-11'], 'settings an operator can only read have no Browse button', async () => eq(await page.eval(`__e2e.all('button').filter((b) => b.textContent.trim() === 'Browse').length`), 0, 'buttons'));
  });
}

/**
 * Sign-in services and client certificates. Ways this can fail: (1) choosing a product does not fill in what it needs, or
 * loses the address; (2) a list with only a service cannot be saved, or its options do not reach the API; (3) a server error
 * of a collapsed field is hidden; (4) an untouched host stores client certificates; (5) required certificates without a CA
 * can be saved; (6) switching the feature off keeps it.
 */
async function signInScenario() {
  const S = 'sign-in';
  await scenario(S, {}, async ({ mock, page }) => {
    const lists = () => mock.api<AccessList[]>('GET', '/api/access-lists');
    const label = (l: string, v: string) => page.eval(`__e2e.setLabel(${js(l)}, ${js(v)}, __e2e.dialog())`);
    const group = (title: string) => page.eval(`(() => { const d = [...__e2e.dialog().querySelectorAll('details')].find((x) => x.querySelector('summary').textContent.startsWith(${js(title)})); if (!d.open) d.querySelector('summary').click(); return true; })()`);
    const submit = (text: string) => page.eval(`__e2e.click('button[type="submit"]', ${js(text)}, __e2e.dialog())`);
    const closed = () => page.waitFor('the dialog to close', `!document.querySelector('[aria-modal="true"]')`, 10_000);
    await page.goto(`${mock.base}/access-lists`, `__e2e.has('Company sign-in')`, 'the access lists');
    await page.eval(`__e2e.click('button', 'Add access list')`);
    await page.waitFor('the editor', `!!__e2e.dialog()`);
    await label('Name', 'SSO');
    await label('Service', 'authentik');
    await label('Address', 'outpost.corp.local');
    await label('Service', 'oAuth2Proxy');
    await group('Login options');
    await label('Paths without login', '/public/*\n/ping');
    await label('Hash of new passwords', 'argon2id');
    await submit('Create');
    await closed();
    await check(S, ['SIGNIN-1'], 'a product fills in its settings and keeps the address; the options reach the API', async () => {
      const l = (await lists()).find((x) => x.name === 'SSO')!;
      return eq(
        [l.signIn?.host, l.signIn?.port, l.signIn?.verifyUri, l.signIn?.servicePath, l.signIn?.acceptedStatus, l.signIn?.copiedHeaders.includes('X-Authentik-Uid'), l.bypassPaths, l.hashAlgorithm],
        ['outpost.corp.local', 4180, '/oauth2/auth', '/oauth2', 202, false, ['/public/*', '/ping'], 'argon2id'],
        'stored list',
      );
    });
    await page.eval(`__e2e.one('tr', 'Company sign-in').click()`);
    await page.waitFor('the editor', `!!__e2e.dialog()`);
    await label('Address', '');
    await submit('Save');
    await check(S, ['SIGNIN-2'], 'a service without an address is refused at the field', async () => eq(await page.eval(`__e2e.has('Enter the address of the service.')`), true, 'error'));
    await label('Service', '');
    await submit('Save');
    await closed();
    await check(S, ['SIGNIN-3'], 'choosing None removes the service', async () => eq((await lists()).find((x) => x.name === 'Company sign-in')!.signIn ?? null, null, 'stored service'));

    const host = async () => (await mock.api<SiteHost[]>('GET', '/api/hosts')).find((h) => h.domains.includes('app.example.com'))!;
    const open = async () => {
      await page.eval(`__e2e.one('tr', 'app.example.com').click()`);
      await page.waitFor('the host editor', `!!__e2e.dialog()`);
      await page.eval(`__e2e.click('[role="tab"]', 'TLS', __e2e.dialog())`);
    };
    await page.goto(`${mock.base}/hosts/proxy`, `__e2e.has('app.example.com')`, 'the proxy hosts');
    await open();
    await submit('Save');
    await closed();
    await check(S, ['MTLS-1'], 'saving an untouched host stores no client certificates', async () => eq((await host()).clientCertificates ?? null, null, 'stored'));
    await open();
    await group('Client certificates');
    await label('Certificate of the visitor', 'required');
    await submit('Save');
    await check(S, ['MTLS-2'], 'required certificates need something to trust', async () => {
      await page.waitFor('the error', `__e2e.has('Choose which certificates to trust')`);
      return eq((await host()).clientCertificates ?? null, null, 'stored');
    });
    await label('Trusted CA (PEM)', '-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----');
    await page.eval(`__e2e.click('button', 'Add header', __e2e.dialog())`);
    await page.eval(`__e2e.set(document.querySelector('[aria-label="Header 1 name"]'), 'X-Client-Subject')`);
    await shot(page, 'host-client-certificates');
    await submit('Save');
    await closed();
    await check(S, ['MTLS-3'], 'mode, CA and header are stored', async () => {
      const c = (await host()).clientCertificates;
      return eq([c?.mode, c?.trustedCaPem?.startsWith('-----BEGIN'), c?.headers], ['required', true, [{ name: 'X-Client-Subject', field: 'subject' }]], 'stored');
    });
  });
}

/**
 * "More Caddy options" (Settings › Caddy) and the TLS options and log fields of a host.
 * Ways this can fail: (1) the groups are open, or claim something is set, on a fresh server; (2) a value of any field type
 * does not reach the API in its shape, or an untouched one is sent as set; (3) a server error of a nested field is not
 * shown at the field, or in a closed group; (4) clearing a field keeps the old value; (5) the collector headers come back
 * from the API; (6) a host cannot use on-demand certificates once the permission URL is set, or can before.
 */
async function caddyOptionsScenario() {
  const S = 'caddy-options';
  await scenario(S, {}, async ({ mock, page }) => {
    const stored = () => mock.api<CaddySettings>('GET', '/api/settings/caddy');
    const group = (title: string) => `[...document.querySelectorAll('details')].find((d) => d.querySelector('summary').textContent.startsWith(${js(title)}))`;
    const open = (title: string) => page.eval(`(() => { const d = ${group(title)}; if (!d.open) d.querySelector('summary').click(); return true; })()`);
    const chip = (label: string, value: string) =>
      page.eval(`(() => { const el = __e2e.control(${js(label)}); __e2e.set(el, ${js(value)}); el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })); return true; })()`);
    const save = () => page.eval(`__e2e.click('button[type="submit"]', 'Save')`);
    await page.goto(`${mock.base}/settings`, `__e2e.has('More Caddy options')`, 'Settings › Caddy');
    await check(S, ['OPTIONS-1'], 'on a fresh server every group is closed and none says that something is set', async () =>
      eq(
        await page.eval(`[...document.querySelectorAll('details')].filter((d) => /^(TLS|Certificate options|Internal CA|Connections|Logs|Tracing|Error pages)/.test(d.textContent)).map((d) => [d.open, / set$/.test(d.querySelector('summary').textContent)])`),
        Array.from({ length: 7 }, () => [false, false]),
        'open and badge',
      ),
    );
    await open('TLS');
    await page.eval(`__e2e.setLabel('Oldest TLS version', 'tls1.3')`);
    await page.eval(`__e2e.setLabel('Newest TLS version', 'tls1.2')`);
    await page.eval(`__e2e.control('secp384r1').click()`);
    await page.eval(`__e2e.setLabel('Require the same name in TLS and HTTP', 'true')`);
    await page.eval(`__e2e.setLabel('Permission URL for on-demand certificates', 'http://app.corp.local/allowed')`);
    await open('Certificate options');
    await page.eval(`__e2e.setLabel('Preferred root certificates', 'ISRG Root X1\\nISRG Root X2')`);
    await page.eval(`__e2e.setLabel('OCSP responder replacements', 'http://ocsp.example.com?a=b = http://proxy/ocsp\\nhttp://off.example.com')`);
    await open('Connections and metrics');
    await chip('Load balancers that use the PROXY protocol', '10.0.0.10');
    await page.eval(`__e2e.setLabel('TCP keep-alive interval (seconds)', '0')`);
    await open('Tracing');
    await page.eval(`__e2e.control('Trace requests (OpenTelemetry)').click()`);
    await page.eval(`__e2e.setLabel('Collector headers', 'x-api-key=c0llect0r')`);
    await page.eval(`${group('TLS')}.querySelector('summary').click()`);
    await save();
    await check(S, ['OPTIONS-3'], 'errors of nested fields are shown at the field, and open its group', async () => {
      await page.waitFor('both errors', `__e2e.has('must not be older than the oldest one') && __e2e.has('Enter the address of the OpenTelemetry collector.') && ${group('TLS')}.open`);
      return eq((await stored()).tls.minVersion ?? null, null, 'stored version');
    });
    await page.eval(`__e2e.setLabel('Newest TLS version', '')`);
    await page.eval(`__e2e.setLabel('Collector address', 'http://otel.corp.local:4318')`);
    await shot(page, 'settings-caddy-options');
    await save();
    await check(S, ['OPTIONS-2'], 'every kind of field is saved in its shape, and untouched ones stay unset', async () => {
      await until('the save', async () => (await stored()).tls.minVersion === 'tls1.3', 8_000);
      const s = await stored();
      return eq(
        [s.tls.maxVersion ?? null, s.tls.curves, s.tls.strictSniHost, s.certificates.preferredRoots, s.certificates.ocspResponders, s.server.proxyProtocolSources, s.server.keepAliveIntervalSeconds, s.server.metrics, s.logs.forwardAccessLogs, s.tracing],
        [null, ['secp384r1'], true, ['ISRG Root X1', 'ISRG Root X2'], { 'http://ocsp.example.com?a=b': 'http://proxy/ocsp', 'http://off.example.com': '' }, ['10.0.0.10'], 0, false, true, { enabled: true, endpoint: 'http://otel.corp.local:4318' }],
        'stored options',
      );
    });
    await check(S, ['OPTIONS-5'], 'the collector headers are stored but never returned', async () => {
      const s = await stored();
      return eq([s.hasTracingHeaders, JSON.stringify(s).includes('c0llect0r')], [true, false], 'headers');
    });
    await page.waitFor('the form to accept input again', `__e2e.has('Settings saved and applied') && !__e2e.control('Oldest TLS version').matches(':disabled')`);
    await page.eval(`__e2e.setLabel('Oldest TLS version', '')`);
    await page.eval(`__e2e.setLabel('Preferred root certificates', '')`);
    await page.waitFor('unsaved changes', `__e2e.has('Unsaved changes')`);
    await save();
    await check(S, ['OPTIONS-4'], 'clearing a field returns it to Caddy’s default', async () => {
      await until('the save', async () => !(await stored()).tls.minVersion, 8_000);
      return eq((await stored()).certificates.preferredRoots, [], 'preferred roots');
    });

    const find = async () => (await mock.api<SiteHost[]>('GET', '/api/hosts')).find((h) => h.domains.includes('api.example.com'))!;
    await page.goto(`${mock.base}/hosts/proxy`, `__e2e.has('api.example.com')`, 'the proxy hosts');
    await page.eval(`__e2e.click('tr', 'api.example.com')`);
    await page.waitFor('the editor', `!!document.querySelector('[aria-modal="true"]')`);
    await page.eval(`__e2e.click('[role="tab"]', 'TLS', __e2e.dialog())`);
    await page.waitFor('the TLS options group', `__e2e.has('TLS options of this host')`);
    await open('TLS options of this host');
    await page.waitFor('the on-demand switch to be available', `!__e2e.control('Obtain certificates on demand', __e2e.dialog()).disabled`);
    await page.eval(`__e2e.setLabel('Oldest TLS version', 'tls1.2', __e2e.dialog())`);
    await page.eval(`__e2e.setLabel('Key type of the certificate', 'rsa2048', __e2e.dialog())`);
    await page.eval(`__e2e.control('Obtain certificates on demand', __e2e.dialog()).click()`);
    await shot(page, 'host-tls-options');
    await page.eval(`__e2e.click('[role="tab"]', 'Advanced', __e2e.dialog())`);
    await page.waitFor('the log fields', `__e2e.has('Extra log fields')`);
    await page.eval(`__e2e.click('button', 'Add field', __e2e.dialog())`);
    await page.eval(`(() => { const [n, v] = ['request_id', '{http.request.uuid}'].map((p) => [...__e2e.dialog().querySelectorAll('input')].find((i) => i.placeholder === p)); __e2e.set(n, 'rid'); __e2e.set(v, '{http.request.uuid}'); return true; })()`);
    await page.eval(`__e2e.click('button[type="submit"]', 'Save', __e2e.dialog())`);
    await page.waitFor('the editor to close after saving', `!document.querySelector('[aria-modal="true"]')`, 10_000);
    await check(S, ['OPTIONS-6'], 'a host keeps its own TLS options, on-demand switch and log fields', async () => {
      const h = await find();
      return eq(
        [h.tlsOptions?.minVersion, h.tlsOptions?.maxVersion ?? null, h.tlsOptions?.keyType, h.tlsOptions?.onDemand, h.accessLogFields],
        ['tls1.2', null, 'rsa2048', true, [{ name: 'rid', value: '{http.request.uuid}' }]],
        'saved host',
      );
    });
  });
}

/**
 * Website options (Core Models/WebsiteOptions.cs) of static sites, hosts and Settings › Caddy.
 * Ways it could fail: PHP is on without anybody asking for it; turning it off forgets the settings (and with them the
 * protection of script files); contradictory switches reach the API; list entries lose their order or their nested values;
 * the warning that PHP does not answer is not shown; an error inside a collapsed group stays invisible.
 */
async function websiteOptionsScenario() {
  const S = 'website-options';
  await scenario(S, {}, async ({ mock, page }) => {
    const find = async (domain = 'docs.example.com') => (await mock.api<SiteHost[]>('GET', '/api/hosts')).find((h) => h.domains.includes(domain))!;
    const group = (title: string) => `[...document.querySelectorAll('details')].find((d) => d.querySelector('summary').textContent.startsWith(${js(title)}))`;
    const open = (title: string) => page.eval(`(() => { const d = ${group(title)}; if (!d.open) d.querySelector('summary').click(); return true; })()`);
    const chip = (label: string, value: string) =>
      page.eval(`(() => { const el = __e2e.control(${js(label)}); __e2e.set(el, ${js(value)}); el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })); return true; })()`);
    const saveDialog = () => page.eval(`__e2e.click('button[type="submit"]', 'Save', __e2e.dialog())`);
    const closed = () => page.waitFor('the editor to close after saving', `!document.querySelector('[aria-modal="true"]')`, 10_000);
    const edit = async () => {
      await page.goto(`${mock.base}/hosts/static`, `__e2e.has('docs.example.com')`, 'the static sites list');
      await page.eval(`__e2e.one('tr', 'docs.example.com').click()`);
      await page.waitFor('the site editor', `!!__e2e.dialog() && !!${group('PHP')}`);
    };
    await edit();
    await check(S, ['WEBSITE-1'], 'nothing is set on an existing site and every group is closed', async () =>
      eq(await page.eval(`['PHP', 'File options', 'Templates', 'Compression options'].map((t) => [...document.querySelectorAll('details')].find((d) => d.querySelector('summary').textContent.startsWith(t))).map((d) => [d.open, / set$/.test(d.querySelector('summary').textContent)])`), Array.from({ length: 4 }, () => [false, false]), 'open and badge'),
    );
    await open('PHP');
    await page.eval(`__e2e.control('Run PHP scripts').click()`);
    await saveDialog();
    await check(S, ['WEBSITE-2'], 'PHP together with the single-page fallback is refused before saving', async () => {
      await page.waitFor('the error', `__e2e.has('PHP already passes unknown paths to its index script.')`);
      return eq((await find()).php ?? null, null, 'stored PHP');
    });
    await page.eval(`__e2e.control('Single-page application fallback').click()`);
    await chip('PHP address', '127.0.0.1:9100');
    await page.eval(`__e2e.setLabel('Variables for PHP', 'APP_ENV = production')`);
    await page.eval(`__e2e.setLabel('Longest script run (seconds)', '120')`);
    await shot(page, 'website-php');
    await open('File options');
    await chip('Hidden files', '*.bak');
    await page.eval(`__e2e.control('Brotli (.br)').click()`);
    await page.eval(`__e2e.click('[role="tab"]', 'Advanced', __e2e.dialog())`);
    await page.waitFor('the rules group', `!!${group('Rewrites and redirects')}`);
    await open('Rewrites and redirects');
    for (let i = 0; i < 2; i++) await page.eval(`__e2e.click('button', 'Add rule', __e2e.dialog())`);
    await page.eval(`(() => { const [a, b] = [...__e2e.dialog().querySelectorAll('input')].filter((i) => i.placeholder.startsWith('https://new.example.com')); __e2e.set(a, '/first'); return !!b; })()`);
    await saveDialog();
    await check(S, ['WEBSITE-3'], 'an error in a collapsed rule names the field', async () => {
      await page.waitFor('the error', `__e2e.has('Enter a URL (http:// or https://) or a path starting with /.')`);
    });
    await page.eval(`(() => { const list = [...__e2e.dialog().querySelectorAll('input')].filter((i) => i.placeholder.startsWith('https://new.example.com')); __e2e.set(list[1], 'https://second.example.com'); return true; })()`);
    await page.eval(`__e2e.dialog().querySelector('[aria-label="Move Rule 2 up"]').click()`);
    await open('Error pages');
    await page.eval(`__e2e.click('button', 'Add error page', __e2e.dialog())`);
    await page.eval(`__e2e.setLabel('Content', '<h1>Not here</h1>', __e2e.dialog())`);
    await page.eval(`__e2e.setLabel('Largest request body (KiB)', '10240', __e2e.dialog())`);
    await shot(page, 'website-rules');
    await saveDialog();
    await closed();
    await check(S, ['WEBSITE-4'], 'saved in the shape of the API, rules in their new order', async () => {
      const h = await find();
      return eq(
        [h.spaFallback, h.php?.enabled, h.php?.addresses, h.php?.env, h.php?.readTimeoutSeconds, h.files?.hidden, h.files?.precompressed, h.urlRules.map((r) => r.target), h.errorPages.map((p) => [p.status, p.kind, p.body]), h.maxRequestBodyKb],
        [false, true, ['127.0.0.1:9000', '127.0.0.1:9100'], { APP_ENV: 'production' }, 120, ['*.bak'], ['br'], ['https://second.example.com', '/first'], [['404', 'text', '<h1>Not here</h1>']], 10240],
        'stored site',
      );
    });
    await check(S, ['WEBSITE-5'], 'the warning that PHP does not answer is shown after saving', async () => {
      await page.waitFor('the warning', `__e2e.has('PHP at 127.0.0.1:9100 cannot be reached')`);
    });
    await edit();
    await open('PHP');
    await page.eval(`__e2e.control('Run PHP scripts').click()`);
    await saveDialog();
    await closed();
    await check(S, ['WEBSITE-6'], 'turning PHP off keeps its settings, which keep script files protected', async () => {
      const h = await find();
      return eq([h.php?.enabled, h.php?.addresses.length], [false, 2], 'stored PHP');
    });

    await edit();
    await page.eval(`__e2e.click('[role="tab"]', 'Advanced', __e2e.dialog())`);
    await page.waitFor('the rules group', `!!${group('Rewrites and redirects')}`);
    await open('Rewrites and redirects');
    await page.eval(`__e2e.setLabel('Action', 'rewrite', __e2e.dialog())`);
    await page.eval(`(() => { __e2e.set([...__e2e.dialog().querySelectorAll('input')].find((i) => i.placeholder.startsWith('/index.php')), ''); return true; })()`);
    await page.waitFor('the changes group', `!!${group('Changes to the address')}`);
    await open('Changes to the address');
    await check(S, ['WEBSITE-8'], 'replacements and query changes only take space once they are added', async () =>
      eq(await page.eval(`['Find', 'Parameter'].map((l) => [...__e2e.dialog().querySelectorAll('label')].some((x) => x.textContent.trim() === l))`), [false, false], 'fields'),
    );
    for (const name of ['Add replacement', 'Add replacement', 'Add query change', 'Add query change']) await page.eval(`__e2e.click('button', ${js(name)}, __e2e.dialog())`);
    const item = (title: string) => `[...__e2e.dialog().querySelectorAll('div.rounded-md')].filter((d) => d.firstElementChild?.firstElementChild?.textContent === ${js(title)}).at(-1)`;
    const fill = (title: string, label: string, value: string) => page.eval(`(() => { __e2e.setLabel(${js(label)}, ${js(value)}, ${item(title)}); return true; })()`);
    await fill('Replacement 1', 'Find', '/docs/');
    await fill('Replacement 1', 'Replace with', '/v1/docs/');
    await fill('Replacement 1', 'Only the first', '1');
    await fill('Query change 1', 'Change', 'rename');
    await fill('Query change 1', 'Parameter', 'id');
    await fill('Query change 1', 'New name', 'page');
    await fill('Query change 2', 'Change', 'replace');
    await fill('Query change 2', 'Parameter', '*');
    await fill('Query change 2', 'Find in the value', '([0-9]+)');
    await fill('Query change 2', 'Replace with', 'n$1');
    await page.eval(`(() => { ${item('Query change 2')}.querySelector('[role="switch"]').click(); return true; })()`);
    await saveDialog();
    await page.waitFor('the empty replacement to be refused', `__e2e.has('Enter what to replace.')`);
    await fill('Replacement 2', 'Replace', 'regex');
    await fill('Replacement 2', 'Find', '/{2,}');
    await fill('Replacement 2', 'Replace with', '/');
    await shot(page, 'website-rule-changes');
    await saveDialog();
    await closed();
    await check(S, ['WEBSITE-9'], 'several replacements and query changes are saved in the shape of the API', async () => {
      const r = (await find()).urlRules[0];
      return eq(
        [r.action, r.replacements.map((x) => [x.regex, x.find, x.replace, x.limit ?? null]), r.queryChanges.map((x) => [x.kind, x.name, x.value, x.find ?? null, x.regex])],
        ['rewrite', [[false, '/docs/', '/v1/docs/', 1], [true, '/{2,}', '/', null]], [['rename', 'id', 'page', null, false], ['replace', '*', 'n$1', '([0-9]+)', true]]],
        'stored rule',
      );
    });

    await page.goto(`${mock.base}/settings`, `__e2e.has('More Caddy options')`, 'Settings › Caddy');
    await page.eval(`__e2e.setLabel('Largest request body (KiB)', '2048')`);
    await open('Error pages');
    await page.eval(`__e2e.click('button', 'Add error page')`);
    await page.eval(`__e2e.setLabel('Errors', '5xx')`);
    await page.eval(`__e2e.setLabel('Show', 'redirect')`);
    await page.waitFor('the redirect field', `!!__e2e.control('Redirect to')`);
    await page.eval(`__e2e.setLabel('Redirect to', 'https://status.example.com')`);
    await page.eval(`__e2e.click('button[type="submit"]', 'Save')`);
    await check(S, ['WEBSITE-7'], 'the pages and the body limit for every host are saved', async () => {
      await until('the save', async () => (await mock.api<CaddySettings>('GET', '/api/settings/caddy')).errorPages.length === 1, 8_000);
      const s = await mock.api<CaddySettings>('GET', '/api/settings/caddy');
      return eq([s.maxRequestBodyKb, s.errorPages[0].status, s.errorPages[0].kind, s.errorPages[0].redirectUrl], [2048, '5xx', 'redirect', 'https://status.example.com'], 'stored settings');
    });
  });
}

/** WEB-2: a DNS-only configuration saves, on a standalone/primary server and on a managed node (node-local fields). */
async function dnsOnlyScenarios() {
  for (const role of ['primary', 'node'] as const) {
    const S = `dns-only-${role}`;
    await scenario(S, { MOCK_DNS_ONLY: '1', MOCK_CLUSTER_ROLE: role }, async ({ mock, page }) => {
      const port = role === 'node' ? '8081' : '8080';
      await page.goto(`${mock.base}/settings`, `__e2e.has('Listeners') && !!__e2e.control('HTTP port')`, 'Settings › Caddy');
      await page.eval(`__e2e.setLabel('HTTP port', '${port}')`);
      await page.eval(`__e2e.click('button[type="submit"]', 'Save')`);
      await check(S, ['WEB-2'], `DNS-01 by default with HTTP-01 and TLS-ALPN-01 disabled: changing the HTTP port saves${role === 'node' ? ' on a managed node' : ''}`, async () => {
        await until('the saved port', async () => (await mock.api<CaddySettings>('GET', '/api/settings/caddy')).httpPort === Number(port), 8_000);
        const blocked = await page.eval<boolean>(`__e2e.has('Keep HTTP-01 or TLS-ALPN-01 enabled')`);
        return blocked ? 'the challenge error is shown' : undefined;
      });
      await shot(page, `settings-dns-only-${role}`);
      if (role === 'node') {
        await page.goto(`${mock.base}/`, `__e2e.has('Run readiness checks')`, 'the dashboard');
        await check(S, ['WEB-8'], 'the dashboard of a managed node has no “Add proxy host” shortcut (readiness checks stay)', async () =>
          (await page.eval<boolean>(`__e2e.withText('button', 'Add proxy host').length > 0`)) ? '“Add proxy host” is shown' : undefined,
        );
      }
    });
  }
}

/** WEB-3 (stale data on failed refresh), WEB-6/WEB-9/SEC-3/CL-8 (key rotation and join commands), WEB-7/WEB-8 (dashboard). */
async function serversScenario() {
  const S = 'servers';
  const online = 'n-7f3a91c2e4b5';
  const offline = 'n-2b8e4d6f1a09';
  await scenario(S, {}, async ({ mock, page }) => {
    /** Row menu → the join token / key action → confirm; waits for the dialog that shows the new token. */
    const rotate = async (name: string) => {
      await page.eval(`__e2e.click('button[aria-label="Actions for ${name}"]')`);
      await page.eval(`__e2e.click('[role="menuitem"]', 'join token')`);
      await page.waitFor('the confirmation', `!!__e2e.dialog() && __e2e.all('button', __e2e.dialog()).length > 1`);
      await page.eval(`__e2e.all('button', __e2e.dialog()).filter((b) => /Rotate key|Create new token/.test(b.textContent))[0].click()`);
      await page.waitFor('the new token', `!!__e2e.dialog().querySelector('pre code')`);
    };

    await page.goto(`${mock.base}/`, `__e2e.has('Run readiness checks')`, 'the dashboard');
    await check(S, ['WEB-8'], 'the dashboard of a primary keeps “Add proxy host”', async () => ((await page.eval<boolean>(`__e2e.withText('button', 'Add proxy host').length > 0`)) ? undefined : 'missing'));
    // Only cards that need attention carry a coloured edge; healthy cards stay plain. The mock has expiring
    // certificates, a failed readiness check, an unhealthy upstream and an offline node; Caddy and traffic are fine.
    await check(S, ['WEB-11'], 'dashboard cards get a red or amber edge only when they need attention', async () => {
      await page.waitFor('the Traffic and Servers cards', `__e2e.has('requests') && __e2e.has('online')`, 10_000);
      const bars = await page.eval<Record<string, string | null>>(`(() => {
        const colour = (v) => { const p = document.createElement('span'); p.style.background = 'var(' + v + ')'; document.body.append(p); const c = getComputedStyle(p).backgroundColor; p.remove(); return c; };
        const red = colour('--danger'), amber = colour('--warning');
        const cards = [...document.querySelectorAll('main a.group')];
        return Object.fromEntries(cards.map((a) => {
          const bar = a.querySelector(':scope > span.absolute');
          const c = bar && getComputedStyle(bar).backgroundColor;
          return [__e2e.norm(a.querySelector('div').textContent), !bar ? null : c === red ? 'red' : c === amber ? 'amber' : c];
        }));
      })()`);
      return eq(bars, {
        'Caddy service': null,
        'Caddy version': null,
        Sites: null,
        Certificates: 'amber',
        'Server readiness': 'red',
        'Upstream health': 'red',
        'Traffic (24 h)': null,
        Servers: 'red',
      }, 'card edges');
    });
    await shot(page, 'dashboard-attention-bars');

    // Rotate the key of an online node: acknowledged.
    await page.goto(`${mock.base}/servers`, `__e2e.has('WEB-PROXY02') && __e2e.has('WEB-PROXY03')`, 'the Servers page');
    await rotate('WEB-PROXY02');
    await check(S, ['SEC-3', 'CL-8', 'WEB-9'], 'rotating an online node reports that it confirmed the new key', async () => {
      await page.waitFor('the rotation result', `__e2e.has('WEB-PROXY02 now uses the new key')`, 3_000);
    });
    await shot(page, 'servers-key-rotated');
    const codes = await page.eval<string[]>(`Array.from(__e2e.dialog().querySelectorAll('pre code')).map((c) => c.textContent)`);
    const token = codes[0];
    await check(S, ['SEC-3', 'CL-8', 'WEB-9'], 'the result shows the new token for re-joining', () => (/^cpmj1\.[A-Za-z0-9_-]+$/.test(token) ? undefined : `token block: ${token}`));
    await check(S, ['WEB-6', 'CL-8'], 'PowerShell commands: stop the service, join by full path with the quoted token, start the service', () =>
      eq(codes[1].split('\n'), ['net stop CaddyProxyManager', `& '${EXE}' cluster join '${token}'`, 'net start CaddyProxyManager'], 'commands'),
    );
    const parsed = pwshCommands(codes[1]);
    if (parsed === null) skip(S, ['WEB-6'], 'PowerShell parses the copied commands as intended', 'pwsh is not installed');
    else
      await check(S, ['WEB-6'], 'PowerShell parses the copied commands as net stop / & <exe> cluster join <token> / net start', () =>
        eq(parsed, [
          { invocation: 'Unknown', elements: ['net', 'stop', 'CaddyProxyManager'] },
          { invocation: 'Ampersand', elements: [EXE, 'cluster', 'join', token] },
          { invocation: 'Unknown', elements: ['net', 'start', 'CaddyProxyManager'] },
        ], 'parsed commands'),
      );
    await check(S, ['WEB-6', 'CL-8'], 'Command Prompt commands quote the exe path and the token with double quotes', async () => {
      await page.eval(`__e2e.click('[role="radio"]', 'Command Prompt', __e2e.dialog())`);
      const cmd = await page.waitFor<string>('the Command Prompt variant', `(() => { const c = __e2e.dialog().querySelectorAll('pre code')[1].textContent; return c.includes('"') && c; })()`, 3_000);
      const lines = cmd.split('\n');
      return eq(lines, ['net stop CaddyProxyManager', `"${EXE}" cluster join "${token}"`, 'net start CaddyProxyManager'], 'commands') ?? eq(argv(lines[1]), [EXE, 'cluster', 'join', token], 'arguments of the join line');
    });
    await shot(page, 'servers-join-command-cmd');
    await page.eval(`__e2e.click('button', 'Done', __e2e.dialog())`);

    // Rotate the key of an offline node: pending.
    await rotate('WEB-PROXY03');
    await check(S, ['SEC-3', 'CL-8', 'WEB-9'], 'rotating an unreachable node says the rotation is pending and the old key still works there', async () => {
      await page.waitFor('the pending result', `__e2e.has('Key rotation pending — WEB-PROXY03 could not be reached')`);
    });
    await shot(page, 'servers-key-rotation-pending');
    await page.eval(`__e2e.click('button', 'Done', __e2e.dialog())`);
    await check(S, ['SEC-3'], 'the Servers list marks the unreachable node “Key rotation pending”', async () => {
      await page.waitFor('the badge', `__e2e.withText('tr', 'WEB-PROXY03').some((r) => r.textContent.includes('Key rotation pending'))`, 5_000);
    });
    await check(S, ['SEC-3'], 'POST /api/servers/{id}/token of the mock: {joinToken, rotated} and keyRotationPending in the list', async () => {
      const r = await mock.api<RegenerateTokenResult>('POST', `/api/servers/${online}/token`);
      const list = await mock.api<ServerSummary[]>('GET', '/api/servers');
      return (
        eq([typeof r.joinToken, r.rotated], ['string', true], 'online node result') ??
        eq([list.find((s) => s.id === online)?.keyRotationPending ?? false, list.find((s) => s.id === offline)?.keyRotationPending], [false, true], 'keyRotationPending')
      );
    });
    await page.eval(`__e2e.click('button[aria-label="Actions for WEB-PROXY03"]')`);
    await page.eval(`__e2e.click('[role="menuitem"]', 'Remove')`);
    await check(S, ['SEC-3'], 'removing an unreachable node warns that it keeps trusting the key until `cluster leave` runs on it', async () => {
      await page.waitFor('the removal warning', `__e2e.has('keeps trusting this cluster’s key until you run CaddyManager.exe cluster leave')`);
    });
    await page.eval(`__e2e.click('button', 'Cancel', __e2e.dialog())`);

    // WEB-3: failed background refreshes keep the page.
    await page.goto(`${mock.base}/servers/${online}`, `__e2e.has('Resource usage') && __e2e.has('WEB-PROXY02')`, 'the server detail page');
    let stop = await page.intercept(`*/api/servers/${online}`, 'Request', () => ({ status: 503, body: JSON.stringify({ title: 'Service Unavailable', status: 503, detail: 'The manager is restarting.' }) }));
    await check(S, ['WEB-3'], 'a failing refresh of the detail page shows a warning and keeps the server (no “Server not found”)', async () => {
      await page.waitFor('the refresh warning', `__e2e.has('Could not refresh this server')`, 45_000);
      const lost = await page.eval<boolean>(`__e2e.has('Server not found') || !__e2e.has('Resource usage')`);
      return lost ? 'the detail page was replaced' : undefined;
    });
    await shot(page, 'server-detail-refresh-failed');
    await stop();
    await check(S, ['WEB-3'], 'the warning clears once the server answers again', async () => {
      await page.waitFor('the recovery', `!__e2e.has('Could not refresh this server')`, 30_000);
    });

    await page.goto(`${mock.base}/servers`, `__e2e.has('WEB-PROXY02')`, 'the Servers page');
    stop = await page.intercept('*/api/servers', 'Request', () => ({ status: 503, body: JSON.stringify({ title: 'Service Unavailable', status: 503 }) }));
    await check(S, ['WEB-3'], 'a failing refresh of the Servers list keeps the table and shows a warning', async () => {
      await page.waitFor('the list warning', `__e2e.has('Could not refresh the server list')`, 45_000);
      const lost = await page.eval<boolean>(`__e2e.has('Could not load servers') || __e2e.withText('tr', 'WEB-PROXY02').length === 0`);
      return lost ? 'the table was replaced' : undefined;
    });
    await shot(page, 'servers-refresh-failed');
    await stop();

    // WEB-7: a node that has not joined yet is neither online nor in sync.
    await mock.api('DELETE', `/api/servers/${offline}`);
    await mock.api('POST', '/api/servers', { name: 'WEB-PROXY04', url: 'https://web-proxy04.corp.example.com:8443' });
    await page.goto(`${mock.base}/`, `__e2e.has('Servers')`, 'the dashboard');
    await check(S, ['WEB-7'], 'the dashboard Servers card counts a node waiting to join as not online and names it', async () => {
      await page.waitFor('the Servers card', `__e2e.has('WEB-PROXY04 waiting to join')`, 10_000);
      const card = await page.eval<string>(`__e2e.norm(__e2e.one('a[href="/servers"]', 'online').textContent)`);
      return card.includes('2/3 online') ? undefined : `card: ${card}`;
    });
    await shot(page, 'dashboard-waiting-to-join');
  });
}

/**
 * Branding: the raster logo (docs/brand/logo-concepts) replaced the old inline SVG everywhere in the UI.
 * Failure modes checked: an image that 404s or fails to decode (naturalWidth 0), both theme variants showing at
 * once (or neither), the collapsed sidebar still trying to fit the lockup, the sign-in page without the logo, the
 * favicon link pointing at a missing or non-ICO file, and a leftover SVG logo/favicon.
 */
async function brandingScenario() {
  const S = 'branding';
  await scenario(S, {}, async ({ mock, page }) => {
    // one entry per <img> of the logo that is actually displayed
    const shown = `[...document.querySelectorAll('img[alt="Caddy Proxy Manager"]')].filter((i) => i.getClientRects().length)
      .map((i) => ({ src: new URL(i.src).pathname, ok: i.complete && i.naturalWidth > 0, h: Math.round(i.getBoundingClientRect().height) }))`;
    type Shown = { src: string; ok: boolean; h: number }[];
    const setTheme = async (theme: 'light' | 'dark', sidebar: 'collapsed' | null, path: string, ready: string, what: string, logoVisible = true) => {
      await page.eval(`localStorage.setItem('cpm.theme', ${js(theme)}); ${sidebar ? `localStorage.setItem('cpm.sidebar', 'collapsed')` : `localStorage.removeItem('cpm.sidebar')`}`);
      await page.goto(`${mock.base}${path}`, ready, what);
      if (logoVisible) await page.waitFor(`${what}: logo images decoded`, `(${shown}).length > 0 && (${shown}).every((i) => i.ok)`);
    };
    const oneLockup = (variant: 'light' | 'dark', minH: number) => async () => {
      const imgs = await page.eval<Shown>(shown);
      if (imgs.length !== 1) return `expected exactly one visible logo, got ${js(imgs)}`;
      if (!/\/logo-(light|dark)(-[\w-]+)?\.png$/.test(imgs[0].src)) return `not the lockup PNG: ${imgs[0].src}`;
      if (!imgs[0].src.includes(`logo-${variant}`)) return `expected the ${variant} lockup, got ${imgs[0].src}`;
      if (imgs[0].h < minH) return `lockup only ${imgs[0].h}px tall (want ≥ ${minH}px so “Proxy Manager” stays legible)`;
    };
    const sidebarReady = `!!document.querySelector('aside img[alt="Caddy Proxy Manager"]')`;

    await page.goto(`${mock.base}/`, sidebarReady, 'the dashboard');
    await setTheme('light', null, '/', sidebarReady, 'the dashboard (light)');
    await shot(page, 'branding-sidebar-light');
    await check(S, ['WEB-BRAND'], 'light theme: the sidebar shows only the light lockup, loaded, ≥ 64px tall', oneLockup('light', 64));

    await setTheme('dark', null, '/', sidebarReady, 'the dashboard (dark)');
    await shot(page, 'branding-sidebar-dark');
    await check(S, ['WEB-BRAND'], 'dark theme: the sidebar shows only the dark lockup, loaded, ≥ 64px tall', oneLockup('dark', 64));

    await setTheme('light', 'collapsed', '/', sidebarReady, 'the dashboard (collapsed sidebar)');
    await shot(page, 'branding-sidebar-collapsed');
    await check(S, ['WEB-BRAND'], 'collapsed sidebar: the square mark replaces the lockup', async () => {
      const imgs = await page.eval<Shown>(shown);
      if (imgs.length !== 1 || !/\/mark(-[\w-]+)?\.png$/.test(imgs[0].src)) return `expected only the mark, got ${js(imgs)}`;
    });

    // phone width: the navigation drawer shows the lockup with the close button beside it
    await page.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 844, deviceScaleFactor: 2, mobile: true });
    await setTheme('light', null, '/', `!!document.querySelector('button[aria-label="Open navigation"]')`, 'the dashboard (phone)', false);
    await page.eval(`document.querySelector('button[aria-label="Open navigation"]').click()`);
    await page.waitFor('the navigation drawer', `!!document.querySelector('button[aria-label="Close navigation"]') && (${shown}).length > 0 && (${shown}).every((i) => i.ok) && document.getAnimations().every((x) => x.playState !== 'running')`);
    await shot(page, 'branding-drawer-phone');
    await check(S, ['WEB-BRAND'], 'phone drawer: the lockup and the close button sit side by side without overlapping', async () => {
      const r = await page.eval<{ logo: number[]; close: number[] } | null>(`(() => {
        const logo = [...document.querySelectorAll('img[alt="Caddy Proxy Manager"]')].find((i) => i.getClientRects().length && !i.closest('aside'));
        const close = document.querySelector('button[aria-label="Close navigation"]');
        if (!logo || !close) return null;
        const a = logo.getBoundingClientRect(), b = close.getBoundingClientRect();
        return { logo: [a.left, a.right], close: [b.left, b.right] };
      })()`);
      if (!r) return 'drawer logo or close button not found';
      if (r.logo[1] > r.close[0]) return `logo (right edge ${r.logo[1]}) overlaps the close button (left edge ${r.close[0]})`;
    });
    await page.send('Emulation.setDeviceMetricsOverride', { width: 1440, height: 1000, deviceScaleFactor: 1, mobile: false });

    await check(S, ['WEB-BRAND'], 'the favicon link serves an ICO (Vite-processed, so hashed in builds), and no SVG logo is left', async () => {
      const r = await page.eval<{ href: string; status: number; magic: number[]; svgs: number; apple: number }>(`(async () => {
        const href = document.querySelector('link[rel="icon"]').getAttribute('href');
        const res = await fetch(href);
        const buf = new Uint8Array(await res.arrayBuffer());
        const apple = (await fetch(document.querySelector('link[rel="apple-touch-icon"]').getAttribute('href'))).status;
        return { href, status: res.status, magic: [...buf.slice(0, 4)], svgs: document.querySelectorAll('svg[viewBox="0 0 32 32"] rect.fill-accent, link[type="image/svg+xml"]').length, apple };
      })()`);
      if (r.status !== 200) return `favicon ${r.href} → HTTP ${r.status}`;
      if (js(r.magic) !== js([0, 0, 1, 0])) return `favicon is not an ICO (first bytes ${js(r.magic)})`;
      if (!/favicon(-[\w-]+)?\.ico$/.test(r.href) || r.href === '/favicon.ico') return `favicon is not the Vite-processed asset: ${r.href}`;
      if (r.apple !== 200) return `apple-touch-icon → HTTP ${r.apple}`;
      if (r.svgs) return `${r.svgs} SVG logo element(s)/favicon link(s) still present`;
    });

    // sign-in page: sign out first (the mock starts signed in)
    await mock.api('POST', '/api/auth/logout');
    const loginReady = `!!document.querySelector('input[type="password"]')`;
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(theme, null, '/login', loginReady, `the sign-in page (${theme})`);
      await shot(page, `branding-login-${theme}`);
      await check(S, ['WEB-BRAND'], `sign-in page (${theme}): the ${theme} lockup is shown above the form, ≥ 80px tall`, oneLockup(theme, 80));
    }
  });
}

/**
 * Caddy Proxy Manager self-update check (MOCK_MANAGER_UPDATE, mock/manager-update.ts): installed 1.0.1, GitHub has
 * 1.1.0 and 1.0.2 (the recorded GitHub response in tests/…/github-releases-caddy-proxy-manager.json).
 * Failure modes checked: no notice while an update exists; the dialog linking the wrong asset or page; GitHub's HTML
 * shown as raw text (literal <details>) or losing its structure (tables, details, commit links); releases missing or
 * the installed one listed; untrusted HTML that runs script, keeps handlers or dangerous links; “Check now” not
 * reaching the API; a failed check not shown; the notice surviving “check off”; viewers offered “Check now”; the
 * dashboard notice not staying dismissed while the top-bar pill must stay.
 */
interface GhRelease {
  tag_name: string;
  html_url: string;
  assets: { name: string; browser_download_url: string; digest?: string }[];
}
const recorded = JSON.parse(
  readFileSync(join(WEB, '..', 'tests', 'CaddyManager.Platform.Tests', 'Fixtures', 'github-releases-caddy-proxy-manager.json'), 'utf8'),
) as GhRelease[];
const PILL = `document.querySelector('[data-testid="manager-update-pill"]')`;
const settled = `document.getAnimations().every((x) => x.playState !== 'running')`;

async function managerUpdateScenarios() {
  let S = 'manager-update';
  await scenario(S, {}, async ({ mock, page }) => {
    const gh = recorded.find((r) => r.tag_name === 'v1.1.0')!;
    const msi = gh.assets.find((a) => a.name.endsWith('.msi'))!;
    const zip = gh.assets.find((a) => a.name.endsWith('.zip'))!;

    await page.goto(`${mock.base}/`, `!!window.__e2e`, 'the app');
    await page.eval(`localStorage.setItem('cpm.theme', 'light')`);
    await page.goto(`${mock.base}/?light`, `location.search === '?light' && !!${PILL} && __e2e.has('Caddy Proxy Manager v1.1.0 is available')`, 'the dashboard with the update notice');
    await shot(page, 'manager-update-header-pill');
    await check(S, ['MU-1'], 'the top bar shows “Update available v1.1.0”', async () => eq(await page.eval(`__e2e.norm(${PILL}.innerText)`), 'Update available v1.1.0', 'pill text'));

    await page.eval(`__e2e.click('button[aria-label="Hide this notice for v1.1.0"]')`);
    await check(S, ['MU-8'], 'the dashboard notice can be hidden for this version; the top-bar pill stays, also after a reload', async () => {
      await page.waitFor('the notice to go', `!__e2e.has('Caddy Proxy Manager v1.1.0 is available')`, 3_000);
      await page.goto(`${mock.base}/?reloaded`, `location.search === '?reloaded' && __e2e.has('Run readiness checks') && !!${PILL}`, 'the dashboard after a reload');
      if (await page.eval<boolean>(`__e2e.has('Caddy Proxy Manager v1.1.0 is available')`)) return 'the notice is back after a reload';
    });

    await page.eval(`${PILL}.click()`);
    await page.waitFor('the update dialog', `!!document.querySelector('[aria-modal="true"] [data-testid="installed-version"]') && !!document.querySelector('[data-release-notes="1.1.0"] table')`);
    const dlg = `__e2e.dialog()`;
    await check(S, ['MU-2'], 'the dialog is titled for v1.1.0 and shows installed v1.0.1 → v1.1.0', async () =>
      eq(
        await page.eval(`[${dlg}.querySelector('h2').textContent, ${dlg}.querySelector('[data-testid="installed-version"]').textContent, __e2e.norm(${dlg}.querySelector('[data-testid="latest-version"]').textContent)]`),
        ['Caddy Proxy Manager v1.1.0 is available', 'v1.0.1', 'v1.1.0'],
        'title, installed, latest',
      ),
    );
    await check(S, ['MU-3'], 'download links are the recorded MSI and zip assets; “View on GitHub” is the release page', async () =>
      eq(
        await page.eval(`['download-msi', 'download-zip', 'view-on-github'].map((t) => ${dlg}.querySelector('[data-testid="' + t + '"]').getAttribute('href'))`),
        [msi.browser_download_url, zip.browser_download_url, gh.html_url],
        'hrefs',
      ) ?? ((await page.eval<string>(`__e2e.norm(${dlg}.querySelector('[data-testid="download-msi"]').textContent)`)).includes('MB') ? undefined : 'no size on the MSI button'),
    );
    await check(S, ['MU-3'], 'the MSI SHA-256 is the recorded asset digest', async () =>
      eq(await page.eval(`${dlg}.querySelector('[data-testid="msi-sha256"]').textContent`), msi.digest!.replace('sha256:', ''), 'sha256'),
    );
    await check(S, ['MU-4'], '“What’s changed” lists 1.1.0 (open) and 1.0.2 (collapsed), not the installed 1.0.1', async () =>
      eq(await page.eval(`[...${dlg}.querySelectorAll('details[data-release]')].map((d) => [d.dataset.release, d.open])`), [['1.1.0', true], ['1.0.2', false]], 'releases'),
    );
    await check(S, ['MU-5'], 'the 1.1.0 notes render GitHub’s HTML: a real table, a <details>, commit links labelled with the short SHA in <code>', async () => {
      const r = await page.eval<{ rows: number; details: string | null; commit: [string, string, string] | null; raw: boolean; codeLinks: number }>(`(() => {
        const n = document.querySelector('[data-release-notes="1.1.0"]');
        const a = [...n.querySelectorAll('a')].find((x) => x.href.includes('/commit/4ba3c3676d699cba140fea8ac54be580662151a0'));
        const d = n.querySelector('details');
        return {
          rows: n.querySelectorAll('table tbody tr').length,
          details: d && __e2e.norm(d.querySelector('summary').textContent),
          commit: a && [a.textContent, a.firstElementChild && a.firstElementChild.localName, a.target + ' ' + a.rel],
          raw: /<\\/?details|&lt;details|<summary/i.test(n.innerText),
          codeLinks: [...n.querySelectorAll('a[href*="/commit/"]')].filter((x) => /^[0-9a-f]{7}$/.test(x.textContent) && x.querySelector('code')).length,
        };
      })()`);
      if (r.raw) return 'literal <details>/<summary> text is shown';
      return eq([r.rows, r.details, r.commit], [2, 'SHA-256 checksums', ['4ba3c36', 'code', '_blank noopener noreferrer']], 'table rows, details summary, commit link') ?? (r.codeLinks < 20 ? `only ${r.codeLinks} commit links with a <code> SHA` : undefined);
    });
    await page.waitFor('the dialog animation', settled);
    await shot(page, 'manager-update-dialog');

    // The hostile HTML is appended to the 1.0.2 notes by the mock (HOSTILE_NOTES_HTML).
    await page.eval(`${dlg}.querySelector('details[data-release="1.0.2"] > summary').click()`);
    await page.waitFor('the 1.0.2 notes', `!!document.querySelector('[data-release-notes="1.0.2"]') && __e2e.has('Custom element text is kept')`);
    await page.eval(`(() => { const n = document.querySelector('[data-release-notes="1.0.2"]'); n.querySelectorAll('*').forEach((e) => { e.dispatchEvent(new MouseEvent('click', { bubbles: true })); e.dispatchEvent(new MouseEvent('mouseover', { bubbles: true })); }); })()`);
    await check(S, ['MU-6', 'SEC'], 'untrusted release HTML: no handlers, scripts, frames, forms, SVG, styles or images; only http(s) links; nothing ran', async () => {
      const r = await page.eval<{ onAttr: string[]; bad: string[]; hrefs: string[]; attrs: string[]; pwned: unknown; fixed: number }>(`(() => {
        const n = document.querySelector('[data-release-notes="1.0.2"]');
        const all = [...n.querySelectorAll('*')];
        return {
          onAttr: all.flatMap((e) => [...e.attributes].filter((a) => /^on/i.test(a.name)).map((a) => e.localName + '[' + a.name + ']')),
          bad: all.filter((e) => /^(script|iframe|object|embed|form|input|button|svg|style|img|custom-widget|link|meta)$/.test(e.localName)).map((e) => e.localName),
          hrefs: [...n.querySelectorAll('[href]')].map((e) => e.getAttribute('href')).filter((h) => !/^https?:\\/\\//.test(h)),
          attrs: [...new Set(all.flatMap((e) => [...e.attributes].map((a) => a.name)))].filter((a) => !['class', 'href', 'target', 'rel', 'open', 'align', 'start', 'role', 'aria-label', 'data-release-notes'].includes(a)),
          pwned: window.__pwned,
          fixed: all.filter((e) => getComputedStyle(e).position === 'fixed').length,
        };
      })()`);
      return eq(r, { onAttr: [], bad: [], hrefs: [], attrs: [], pwned: undefined, fixed: 0 }, 'sanitized notes');
    });
    await check(S, ['MU-6'], 'harmless parts survive: link texts, the image as a link labelled by its alt text, task-list boxes as ☑/☐', async () => {
      const r = await page.eval<{ texts: boolean; img: string | null; boxes: string }>(`(() => {
        const n = document.querySelector('[data-release-notes="1.0.2"]');
        const t = __e2e.norm(n.textContent);
        const img = [...n.querySelectorAll('a')].find((a) => a.textContent === '[Screenshot of the dashboard]');
        return { texts: ['javascript link', 'data link', 'relative link', 'Overlay attempt', '[broken image]'].every((x) => t.includes(x)), img: img && img.getAttribute('href'), boxes: [...n.querySelectorAll('[role="img"]')].map((e) => e.textContent).join('') };
      })()`);
      return eq(r, { texts: true, img: 'https://github.com/user-attachments/assets/screenshot.png', boxes: '☑☐' }, 'kept content');
    });
    await page.eval(`__e2e.one('h3', 'Security test content', document.querySelector('[data-release-notes="1.0.2"]')).scrollIntoView({ block: 'start' })`);
    await shot(page, 'manager-update-hostile-notes');

    const seen: string[] = [];
    const stop = await page.intercept('*/api/system/manager-update/check', 'Request', (req) => {
      seen.push(req.method);
      return null;
    });
    await page.eval(`__e2e.click('button', 'Check now', ${dlg})`);
    await check(S, ['MU-7'], '“Check now” sends POST /api/system/manager-update/check and the footer says “Checked just now”', async () => {
      await until('the check request', () => seen.length > 0, 5_000);
      await page.waitFor('the footer', `__e2e.norm(${dlg}.textContent).includes('Checked just now · repo Pimzino/caddy-proxy-manager (official)')`, 5_000);
      return eq(seen, ['POST'], 'requests');
    });
    await stop();

    // Dark theme
    await page.eval(`localStorage.setItem('cpm.theme', 'dark')`);
    await page.goto(`${mock.base}/caddy/service`, `location.pathname === '/caddy/service' && !!${PILL} && __e2e.has('Release notes — v2.11.9')`, 'Service & Updates (dark)');
    await check(S, ['MU-8'], 'Service & Updates shows the (not dismissible) manager notice and Caddy’s release notes', async () => {
      const r = await page.eval<{ notice: boolean; dismiss: boolean; dark: boolean }>(`({ notice: __e2e.has('Caddy Proxy Manager v1.1.0 is available'), dismiss: !!document.querySelector('button[aria-label^="Hide this notice"]'), dark: document.documentElement.classList.contains('dark') })`);
      return eq(r, { notice: true, dismiss: false, dark: true }, 'service page');
    });
    await page.waitFor('animations to settle', settled);
    await shot(page, 'manager-update-service-page-dark');
    await page.eval(`${PILL}.click()`);
    await page.waitFor('the dialog (dark)', `!!document.querySelector('[data-release-notes="1.1.0"] table') && ${settled}`);
    await shot(page, 'manager-update-dialog-dark');
    await page.eval(`localStorage.setItem('cpm.theme', 'light')`);

    // Settings: switch the check off → the pill goes.
    await page.goto(`${mock.base}/settings?tab=updates`, `!!__e2e.control('Check for Caddy Proxy Manager updates') && !!${PILL}`, 'Settings › Updates');
    await shot(page, 'manager-update-settings');
    await check(S, ['MU-9'], 'the repository field shows the official repository as placeholder and explains the fork option', async () =>
      eq(
        await page.eval(`[__e2e.control('Release repository').placeholder, __e2e.has('Leave empty to use the official repository; set it to follow an internal fork.')]`),
        ['Pimzino/caddy-proxy-manager', true],
        'placeholder, hint',
      ),
    );
    await page.eval(`__e2e.control('Check for Caddy Proxy Manager updates').click()`);
    await check(S, ['MU-9'], 'turning the check off disables the repository field', async () => ((await page.eval<boolean>(`__e2e.control('Release repository').disabled`)) ? undefined : 'still enabled'));
    await page.eval(`__e2e.click('button[type="submit"]', 'Save')`);
    await check(S, ['MU-9'], 'after saving “check off”, the setting is stored and the top-bar pill disappears', async () => {
      await until('the saved setting', async () => (await mock.api<BinarySettings>('GET', '/api/settings/binary')).checkManagerUpdates === false, 8_000);
      await page.waitFor('the pill to go', `!${PILL}`, 8_000);
    });
    await page.eval(`__e2e.click('button', 'View update status')`);
    await check(S, ['MU-9'], 'the dialog then says the check is off and offers no “Check now”', async () => {
      await page.waitFor('the dialog', `${dlg}.querySelector('h2').textContent === 'Update check is off'`, 5_000);
      return (await page.eval<boolean>(`__e2e.withText('button', 'Check now', ${dlg}).length > 0`)) ? '“Check now” shown' : undefined;
    });
    await page.waitFor('animations to settle', settled);
    await shot(page, 'manager-update-settings-off');
  });

  S = 'manager-update-error';
  await scenario(S, { MOCK_MANAGER_UPDATE: 'error' }, async ({ mock, page }) => {
    await page.goto(`${mock.base}/settings?tab=updates`, `__e2e.has('Manager updates')`, 'Settings › Updates');
    await check(S, ['MU-10'], 'no top-bar pill when GitHub could not be asked', async () => ((await page.eval<boolean>(`!!${PILL}`)) ? 'pill shown' : undefined));
    await page.eval(`__e2e.click('button', 'Check now')`);
    await check(S, ['MU-10'], '“Check now” opens the dialog with the GitHub error', async () => {
      await page.waitFor('the error', `__e2e.dialog().querySelector('h2').textContent === 'Could not check for updates' && __e2e.withText('[role="alert"]', '403 Forbidden', __e2e.dialog()).length > 0`, 8_000);
      const api = await mock.api<ManagerUpdateInfo>('GET', '/api/system/manager-update');
      return api.error ? undefined : 'the API reports no error';
    });
    await page.waitFor('animations to settle', settled);
    await shot(page, 'manager-update-error');
  });

  S = 'manager-update-none';
  await scenario(S, { MOCK_MANAGER_UPDATE: 'none' }, async ({ mock, page }) => {
    await page.goto(`${mock.base}/settings?tab=updates`, `__e2e.has('Manager updates')`, 'Settings › Updates');
    await page.eval(`__e2e.click('button', 'Check now')`);
    await check(S, ['MU-11'], 'up to date: no pill, the dialog says “You’re up to date” for v1.1.0', async () => {
      await page.waitFor('the dialog', `__e2e.dialog().querySelector('h2').textContent === 'You’re up to date' && __e2e.has('Installed: v1.1.0')`, 8_000);
      return (await page.eval<boolean>(`!!${PILL}`)) ? 'pill shown' : undefined;
    });
    await page.waitFor('animations to settle', settled);
    await shot(page, 'manager-update-up-to-date');
  });

  S = 'manager-update-viewer';
  await scenario(S, { MOCK_ROLE: 'viewer' }, async ({ mock, page }) => {
    await page.goto(`${mock.base}/`, `!!${PILL}`, 'the dashboard (viewer)');
    await page.eval(`${PILL}.click()`);
    await check(S, ['MU-12'], 'a viewer sees the pill and the dialog but no “Check now”', async () => {
      await page.waitFor('the dialog', `!!document.querySelector('[data-release-notes="1.1.0"]')`);
      return (await page.eval<boolean>(`__e2e.withText('button', 'Check now', __e2e.dialog()).length > 0`)) ? '“Check now” shown to a viewer' : undefined;
    });
    await page.waitFor('animations to settle', settled);
    await shot(page, 'manager-update-viewer');

    // Markdown fallback: the same releases without GitHub's HTML rendering (notesHtml removed from the response).
    await page.eval(`__e2e.click('button[aria-label="Close"]', undefined, __e2e.dialog())`);
    const stop = await page.intercept('*/api/system/manager-update', 'Response', (r) => {
      if (!r.body) return null;
      const info = JSON.parse(r.body) as ManagerUpdateInfo;
      for (const x of [info.latest, ...info.newerReleases]) if (x) delete x.notesHtml;
      return { status: 200, body: JSON.stringify(info) };
    });
    await page.goto(`${mock.base}/?markdown`, `location.search === '?markdown' && !!${PILL}`, 'the dashboard (Markdown notes)');
    await stop();
    await page.eval(`${PILL}.click()`);
    await check(S, ['MU-5'], 'Markdown fallback: the table, the commit links with <code> SHAs and the checksum block render; no raw <details>/<summary>', async () => {
      await page.waitFor('the notes', `!!document.querySelector('[data-release-notes="1.1.0"] table')`);
      const r = await page.eval<{ rows: number; commit: string | null; raw: boolean; summary: boolean; pre: boolean }>(`(() => {
        const n = document.querySelector('[data-release-notes="1.1.0"]');
        const a = [...n.querySelectorAll('a')].find((x) => x.href.includes('/commit/4ba3c36'));
        return {
          rows: n.querySelectorAll('table tbody tr').length,
          commit: a && a.innerHTML.includes('<code') ? a.textContent : null,
          raw: /<\\/?(details|summary)/i.test(n.innerText),
          summary: n.innerText.includes('SHA-256 checksums'),
          pre: [...n.querySelectorAll('pre')].some((p) => p.textContent.includes('CaddyProxyManager-1.1.0-x64.msi')),
        };
      })()`);
      return eq(r, { rows: 2, commit: '4ba3c36', raw: false, summary: true, pre: true }, 'Markdown rendering');
    });
    await page.waitFor('animations to settle', settled);
    await page.eval(`__e2e.one('table', undefined, document.querySelector('[data-release-notes="1.1.0"]')).scrollIntoView({ block: 'center' })`);
    await shot(page, 'manager-update-markdown-fallback');
    await check(S, ['MU-12'], 'the check endpoint refuses a viewer (403)', async () => {
      try {
        await mock.api('POST', '/api/system/manager-update/check');
        return 'accepted';
      } catch (err) {
        return /→ 403/.test((err as Error).message) ? undefined : (err as Error).message;
      }
    });
  });
}

/**
 * Product documentation at /docs (web/src/docs, content from the repository's docs/ folder).
 * Ways it could fail, and the check for each:
 * - The auth guard catches /docs (signed out → /login, first run → /setup) → opened signed out and in setup mode.
 * - The docs call the API (a 401 would bounce readers to /login) → no /api request while reading every page.
 * - A manifest page has no Markdown file or renders empty → every sidebar page has a title and real content.
 * - A link points at a page or heading that does not exist → every /docs link and #anchor is resolved.
 * - Markdown syntax leaks into the text (**, ](, [!NOTE], table rules, ```) → checked outside code on every page.
 * - Search finds nothing or opens the wrong place → Ctrl+K, query, Enter lands on the hit's heading, in view.
 * - A deep link does not scroll to its heading → /docs/<page>#<heading> puts the heading below the top bar.
 * - The console's Help button maps a screen to a missing or wrong page → every console route checked.
 * - Phone layout scrolls sideways or the drawer does not navigate → every page at 390 px, drawer used.
 * - The console becomes public along with the docs → a console route signed out still goes to /login.
 */
interface DocCrawl {
  path: string;
  images: { src: string; alt: string; sized: boolean }[];
  title: string;
  blocks: number;
  textLength: number;
  ids: string[];
  links: string[];
  leaks: string[];
}
/**
 * The Caddy version comes with the manager (Service & Updates, Plugins).
 *
 * How it could fail: a way to pick another version is still offered; an older or a newer installed Caddy looks fine;
 * the install request names a version; a plugin outside the tested build can be "installed" and the request then fails;
 * the upload dialog does not say which version is tested; the settings still offer automatic Caddy updates.
 */
async function pinnedCaddyScenarios() {
  let S = 'pinned-caddy';
  const ready = `location.pathname === '/caddy/service' && __e2e.has('Supported version')`;
  await scenario(S, {}, async ({ mock, page }) => {
    await page.goto(`${mock.base}/caddy/service`, `${ready} && __e2e.has('Caddy v2.11.9 is the supported version')`, 'Service & Updates');
    await check(S, ['PIN-1'], 'an older Caddy: “Update to v2.11.9” is offered, no “Check now” and no way to pick a version', async () => {
      await page.eval(`document.querySelector('button[aria-label="More binary actions"]').click()`);
      await page.waitFor('the menu', `__e2e.has('Upload binary (offline)…')`);
      return eq(
        await page.eval(`[__e2e.withText('main button', 'Update to v2.11.9').length, __e2e.withText('main button', 'Check now').length, __e2e.has('Install specific version')]`),
        [1, 0, false],
        'update button, check button, version picker',
      );
    });
    await shot(page, 'pinned-caddy-older');
    await page.eval(`__e2e.click('[role="menuitem"]', 'Upload binary (offline)…')`);
    await check(S, ['PIN-2'], 'the upload dialog names the tested version and warns about any other', async () => {
      await page.waitFor('the dialog', `!!document.querySelector('[aria-modal="true"]')`);
      const t = await page.eval<string>(`__e2e.norm(__e2e.dialog().textContent)`);
      return t.includes('Use Caddy v2.11.9') && t.includes('Any other version is untested') ? undefined : t;
    });
    await page.waitFor('animations to settle', settled);
    await shot(page, 'pinned-caddy-upload');
    await page.eval(`__e2e.click('button', 'Cancel', __e2e.dialog())`);

    await page.eval(`(() => { const f = window.fetch; window.__installBodies = []; window.fetch = (u, o) => { if (String(u).endsWith('/api/caddy/binary/install')) window.__installBodies.push(o && o.body); return f(u, o); }; })()`);
    await page.eval(`__e2e.click('main button', 'Update to v2.11.9')`);
    await page.waitFor('the confirmation', `__e2e.has('Update Caddy to v2.11.9?')`);
    await page.eval(`__e2e.click('button', 'Update', __e2e.dialog())`);
    await check(S, ['PIN-3'], 'the install request names no version; afterwards the card says “Supported”', async () => {
      await until('the installed version', async () => (await mock.api<BinaryOverview>('GET', '/api/caddy/binary')).installed?.version === 'v2.11.9', 60_000);
      const bodies = await page.eval(`window.__installBodies`);
      await page.goto(`${mock.base}/caddy/service?done`, `location.search === '?done' && __e2e.has('Reinstall v2.11.9')`, 'the page after the update');
      return eq(bodies, ['{}'], 'request bodies');
    });

    await page.goto(`${mock.base}/settings?tab=updates`, `__e2e.has('Supported Caddy version')`, 'Settings › Updates');
    await check(S, ['PIN-4'], 'the settings offer no automatic Caddy updates', async () => ((await page.eval<boolean>(`__e2e.has('Install updates automatically')`)) ? 'the switch is still there' : undefined));

    await page.goto(`${mock.base}/caddy/plugins?q=l4`, `__e2e.has('In the tested build')`, 'Plugins');
    await page.eval(`(() => { const i = document.querySelector('input[aria-label="Package path"]'); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(i, 'github.com/hslatman/caddy-crowdsec-bouncer/http'); i.dispatchEvent(new Event('input', { bubbles: true })); })()`);
    await page.eval(`__e2e.one('main button', 'Add', document.querySelector('input[aria-label="Package path"]').closest('.border-t')).click()`);
    await check(S, ['PIN-5'], 'a plugin outside the tested build: a notice explains the upload and “Save & install” is off, “Save list” is on', async () => {
      await page.waitFor('the notice', `__e2e.has('These plugins need a Caddy you build yourself')`, 5_000);
      return eq(
        await page.eval(`[__e2e.one('main button', 'Save & install').disabled, __e2e.one('main button', 'Save list').disabled, __e2e.has('Needs your own build')]`),
        [true, false, true],
        'install disabled, save disabled, badge',
      );
    });
    await shot(page, 'pinned-caddy-plugin-outside');
    await page.eval(`__e2e.click('main button', 'Save list')`);
    await until('the saved list', async () => (await mock.api<BinaryOverview>('GET', '/api/caddy/binary')).pluginsNeedingUpload.length === 1, 8_000);
    await page.goto(`${mock.base}/caddy/service`, `${ready} && __e2e.has('Your plugins need a Caddy you build yourself')`, 'Service & Updates with an outside plugin');
    await check(S, ['PIN-6'], 'Service & Updates then offers the upload, not an install', async () =>
      eq(await page.eval(`[__e2e.withText('main button', 'Upload binary…').length, __e2e.withText('main button', 'Reinstall').length]`), [1, 0], 'upload, reinstall'),
    );
  });

  S = 'pinned-caddy-newer';
  await scenario(S, { MOCK_CADDY: 'newer' }, async ({ mock, page }) => {
    await page.goto(`${mock.base}/caddy/service`, `${ready} && __e2e.has('Caddy v2.12.0 is not tested with this manager')`, 'Service & Updates');
    await check(S, ['PIN-7'], 'a newer Caddy is marked untested, also in the top bar; going to the supported version is offered', async () =>
      eq(
        await page.eval(`[__e2e.withText('main button', 'Install supported version v2.11.9').length, !!document.querySelector('a[aria-label^="Caddy: "][aria-label$="untested version"]')]`),
        [1, true],
        'button, top bar',
      ),
    );
    await shot(page, 'pinned-caddy-newer');
  });

  S = 'pinned-caddy-no-build';
  await scenario(S, { MOCK_CADDY: 'noBuild' }, async ({ mock, page }) => {
    await page.goto(`${mock.base}/caddy/service`, `${ready} && __e2e.has('No tested build with plugins for this manager version')`, 'Service & Updates');
    await check(S, ['PIN-8'], 'without a published plugin build no install is offered while plugins are selected', async () =>
      eq(await page.eval(`__e2e.withText('main button', 'Update to').length`), 0, 'update buttons'),
    );
  });

  S = 'manager-update-security';
  await scenario(S, { MOCK_MANAGER_UPDATE: 'security' }, async ({ mock, page }) => {
    await page.goto(`${mock.base}/`, `!!${PILL} && __e2e.has('Caddy Proxy Manager v1.1.0 is available with Caddy security fixes')`, 'the dashboard');
    await check(S, ['PIN-9'], 'a release with Caddy security fixes says so in the top bar and in the dialog, with the Caddy version', async () => {
      const pill = await page.eval<string>(`__e2e.norm(${PILL}.innerText)`);
      await page.eval(`${PILL}.click()`);
      await page.waitFor('the dialog', `!!document.querySelector('[data-testid="caddy-security-fixes"]')`);
      const t = await page.eval<string>(`__e2e.norm(document.querySelector('[data-testid="caddy-security-fixes"]').textContent)`);
      return eq([pill, t.includes('installs Caddy v2.11.9, which fixes security problems')], ['Security update v1.1.0', true], 'pill, dialog');
    });
    await page.waitFor('animations to settle', settled);
    await shot(page, 'manager-update-security');
  });
}

async function docsScenarios() {
  let S = 'docs';
  await scenario(S, { MOCK_ANON: '1' }, async ({ mock, page }) => {
    await check(S, ['DOCS-CONTENT'], 'every Markdown file in docs/ is either a published page or listed as unpublished, and every page has a file', () => {
      // Dot files (macOS ._* metadata) are not matched by the bundler's glob either.
      const files = readdirSync(join(WEB, '..', 'docs')).filter((f) => f.endsWith('.md') && !f.startsWith('.')).map((f) => f.slice(0, -3));
      const slugs = allPages.map((p) => p.slug);
      const stray = files.filter((f) => !slugs.includes(f) && !unpublishedDocs.includes(f));
      const missing = slugs.filter((s) => !files.includes(s));
      if (stray.length) return `not in the manifest or unpublishedDocs: ${stray.join(', ')}`;
      if (missing.length) return `manifest pages without a file: ${missing.join(', ')}`;
    });
    const article = `document.querySelector('main#doc-content article')`;
    const rendered = (path: string) =>
      `document.querySelector('aside[aria-label="Documentation"] nav a[aria-current="page"]')?.getAttribute('href') === ${js(path)}`;
    await page.goto(`${mock.base}/docs`, `!!${article} && !!document.querySelector('#doc-title')`, 'the documentation home (signed out)');
    await page.eval(`localStorage.setItem('cpm.theme', 'light')`);
    await page.goto(`${mock.base}/docs`, `!!${article}`, 'the documentation home (light)');
    await shot(page, 'docs-home-light');
    await check(S, ['DOCS-PUBLIC'], 'signed out, /docs shows the documentation instead of redirecting to /login', async () => {
      const r = await page.eval<{ path: string; title: string }>(`({ path: location.pathname, title: document.querySelector('#doc-title').textContent })`);
      if (r.path !== '/docs') return `redirected to ${r.path}`;
      if (!r.title.trim()) return 'no page title';
    });

    const sidebar = await page.eval<{ path: string; label: string }[]>(
      `[...document.querySelectorAll('aside[aria-label="Documentation"] nav a')].map((a) => ({ path: a.getAttribute('href'), label: a.textContent.trim() }))`,
    );
    await check(S, ['DOCS-NAV'], `the sidebar lists the documentation pages (${sidebar.length})`, () =>
      sidebar.length >= 30 ? undefined : `only ${sidebar.length} pages in the sidebar`,
    );

    // Read every page through client-side navigation, as a reader clicking the sidebar would.
    await page.eval(`performance.clearResourceTimings(); performance.setResourceTimingBufferSize(10000)`);
    const crawl: DocCrawl[] = [];
    for (const item of sidebar) {
      await page.eval(`history.pushState({}, '', ${js(item.path)}); dispatchEvent(new PopStateEvent('popstate'))`);
      // Rendered state, not just the URL: pushState changes location before React re-renders.
      await page.waitFor(`the page ${item.path}`, `${rendered(item.path)} && !!${article} && !!document.querySelector('#doc-title')`);
      crawl.push(
        await page.eval<DocCrawl>(`(() => {
          const a = ${article};
          const prose = a.cloneNode(true);
          prose.querySelectorAll('pre, code').forEach((e) => e.remove());
          const text = prose.innerText;
          return {
            path: location.pathname,
            title: document.querySelector('#doc-title').textContent.trim(),
            blocks: a.querySelectorAll('p, li, table, pre, aside, h2, h3').length,
            textLength: a.innerText.length,
            ids: [...document.querySelectorAll('[id]')].map((e) => e.id),
            links: [...a.querySelectorAll('a[href]')].map((l) => l.getAttribute('href')),
            images: [...a.querySelectorAll('img')].map((i) => ({ src: i.getAttribute('src'), alt: i.getAttribute('alt') || '', sized: !!(i.getAttribute('width') && i.getAttribute('height')) })),
            leaks: [text],
          };
        })()`),
      );
    }
    // Markdown syntax that should have been rendered, looked for in the prose (code removed) of each page.
    const leakPatterns: [string, RegExp][] = [
      ['**', /\*\*/],
      ['](', /\]\(/],
      ['[!ALERT]', /\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\]/i],
      ['table rule', /(^|\n)\s*\|?\s*:?-{3,}:?\s*\|/],
      ['heading #', /(^|\n)#{1,6} /],
      ['fence', /```/],
      ['image', /!\[/],
      ['missing image', /Missing image:/],
    ];
    for (const c of crawl) {
      const text = c.leaks[0];
      c.leaks = leakPatterns.filter(([, re]) => re.test(text)).map(([name, re]) => `${name}: ${text.match(re)?.[0]}`);
    }
    const pagesByPath = new Map(crawl.map((c) => [c.path, c]));
    await check(S, ['DOCS-CONTENT'], 'every page has a title and real content (≥ 8 blocks, ≥ 1,200 characters)', () => {
      const thin = crawl.filter((c) => !c.title || c.title === 'Page not found' || c.blocks < 8 || c.textLength < 1200);
      return thin.length ? `thin or missing: ${thin.map((c) => `${c.path} (${c.blocks} blocks, ${c.textLength} chars)`).join(', ')}` : undefined;
    });
    await check(S, ['DOCS-CONTENT'], 'no Markdown syntax leaks into the rendered text of any page', () => {
      const bad = crawl.filter((c) => c.leaks.length);
      return bad.length ? bad.map((c) => `${c.path}: ${c.leaks.join('; ')}`).join(' | ') : undefined;
    });
    const linkReport: { from: string; href: string; ok: boolean; why?: string }[] = [];
    for (const c of crawl) {
      for (const href of c.links) {
        if (/^https?:/.test(href)) {
          linkReport.push({ from: c.path, href, ok: true });
          continue;
        }
        const [pathPart, hash] = href.startsWith('#') ? [c.path, href.slice(1)] : [href.split('#')[0], href.split('#')[1]];
        let why: string | undefined;
        if (pathPart.startsWith('/docs')) {
          const target = pagesByPath.get(pathPart);
          if (!target) why = 'no such documentation page';
          else if (hash && !target.ids.includes(decodeURIComponent(hash))) why = `no heading #${hash} on ${pathPart}`;
        } else if (!pathPart.startsWith('/')) why = 'relative link that is not a documentation page';
        linkReport.push({ from: c.path, href, ok: !why, why });
      }
    }
    writeFileSync(join(ARTIFACTS, 'docs-links.json'), JSON.stringify({ pages: crawl.map(({ ids: _ids, ...rest }) => rest), links: linkReport }, null, 2));
    await check(S, ['DOCS-LINKS'], `every link between documentation pages resolves to a page and heading (${linkReport.length} links)`, () => {
      const broken = linkReport.filter((l) => !l.ok);
      return broken.length ? broken.map((l) => `${l.from} → ${l.href} (${l.why})`).join('; ') : undefined;
    });
    // Screenshots (docs/images, generated by mock/e2e/docs-screenshots.ts)
    const imageFiles = readdirSync(join(WEB, '..', 'docs', 'images')).filter((f) => f.endsWith('.webp'));
    const used = crawl.flatMap((c) => c.images.map((i) => ({ page: c.path, ...i })));
    await check(S, ['DOCS-IMAGES'], `every screenshot on the pages is served as an image, has alt text and a reserved size (${used.length} images)`, async () => {
      const bad: string[] = [];
      for (const img of used) {
        if (!img.alt.trim()) bad.push(`${img.page}: ${img.src} has no alt text`);
        // Without a reserved size, images loading above an anchor push it out of view (docs/images/images.json).
        if (!img.sized) bad.push(`${img.page}: ${img.src} has no width/height (missing from docs/images/images.json)`);
        const r = await fetch(new URL(img.src, mock.base));
        const type = r.headers.get('content-type') ?? '';
        if (!r.ok || !type.startsWith('image/webp')) bad.push(`${img.page}: ${img.src} → ${r.status} ${type}`);
      }
      return bad.length ? bad.join('; ') : undefined;
    });
    await check(S, ['DOCS-IMAGES'], 'every screenshot file is used by a page and has a light and a dark variant', () => {
      const light = imageFiles.filter((f) => !f.endsWith('.dark.webp'));
      const noDark = light.filter((f) => !imageFiles.includes(f.replace(/\.webp$/, '.dark.webp')));
      const orphanDark = imageFiles.filter((f) => f.endsWith('.dark.webp') && !imageFiles.includes(f.replace(/\.dark\.webp$/, '.webp')));
      // Dev server: /…/images/<name>.webp; build: /assets/<name>-<hash>.webp.
      const isFile = (src: string, f: string) => new RegExp(`/${f.replace(/\.webp$/, '').replace(/\./g, '\\.')}(-[\\w-]{8})?\\.webp$`).test(src);
      const unused = light.filter((f) => !used.some((u) => isFile(u.src, f)));
      const problems = [
        ...noDark.map((f) => `${f} has no dark variant`),
        ...orphanDark.map((f) => `${f} has no light variant`),
        ...unused.map((f) => `${f} is not used by any page`),
      ];
      return problems.length ? problems.join('; ') : undefined;
    });
    await check(S, ['DOCS-PUBLIC'], 'reading every page made no API request (works signed out and with the service down)', async () => {
      const api = await page.eval<string[]>(`performance.getEntriesByType('resource').map((e) => e.name).filter((n) => new URL(n).pathname.startsWith('/api/'))`);
      return api.length ? `API requests: ${api.join(', ')}` : undefined;
    });

    // Deep link to a heading
    const target = crawl.find((c) => c.path === '/docs/acme') ?? crawl[1];
    const anchor = target.ids.find((id) => id === 'dns-01') ?? target.ids.find((id) => /^[a-z]/.test(id) && !['doc-title', 'doc-content', 'root'].includes(id))!;
    await page.goto(`${mock.base}${target.path}#${anchor}`, `!!document.getElementById(${js(anchor)})`, `the deep link ${target.path}#${anchor}`);
    await check(S, ['DOCS-ANCHOR'], `a deep link (${target.path}#${anchor}) scrolls its heading just below the top bar`, async () => {
      const top = await page.waitFor<number>('the heading scrolled into view', `(() => { const t = document.getElementById(${js(anchor)}).getBoundingClientRect().top; return t >= 40 && t <= 160 ? t : 0; })()`);
      return top ? undefined : 'heading not in view';
    });

    // Search: Ctrl+K, type, Enter
    await page.goto(`${mock.base}/docs`, `!!${article}`, 'the documentation home');
    await page.eval(`document.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', ctrlKey: true, bubbles: true }))`);
    await page.waitFor('the search dialog', `!!document.querySelector('[role="dialog"][aria-label="Search the documentation"] input')`);
    await page.eval(`__e2e.set(document.querySelector('[role="dialog"] input[type="search"]'), 'wildcard certificate')`);
    await page.waitFor('search results', `document.querySelectorAll('#doc-search-results [role="option"]').length > 0 && ${settled}`);
    await shot(page, 'docs-search');
    const first = await page.eval<{ page: string; heading: string }>(`(() => {
      const o = document.querySelector('#doc-search-results [role="option"]');
      const spans = o.querySelectorAll('p:first-child span');
      return { page: spans[0].textContent, heading: spans[1] ? spans[1].textContent : '' };
    })()`);
    await check(S, ['DOCS-SEARCH'], `searching "wildcard certificate" finds the ACME page among the results (first: ${first.page} › ${first.heading})`, async () => {
      const titles = await page.eval<string[]>(`[...document.querySelectorAll('#doc-search-results [role="option"] p:first-child span:first-child')].map((s) => s.textContent)`);
      const acme = crawl.find((c) => c.path === '/docs/acme')?.title;
      return acme && titles.includes(acme) ? undefined : `results: ${titles.join(', ')}`;
    });
    await page.eval(`document.querySelector('[role="dialog"] input[type="search"]').dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }))`);
    await check(S, ['DOCS-SEARCH'], 'Enter opens the first result at its heading and closes the search', async () => {
      const r = await page.waitFor<{ path: string; hash: string; heading: string; top: number } | null>('the result page', `(() => {
        if (document.querySelector('[role="dialog"][aria-label="Search the documentation"]')) return null;
        const id = decodeURIComponent(location.hash.slice(1));
        const h = id ? document.getElementById(id) : document.querySelector('#doc-title');
        if (!h) return null;
        return { path: location.pathname, hash: id, heading: h.textContent.trim(), top: h.getBoundingClientRect().top };
      })()`);
      if (!r) return 'did not navigate';
      if (first.heading && !r.heading.startsWith(first.heading)) return `landed on "${r.heading}", expected "${first.heading}"`;
      if (r.top < 0 || r.top > 200) return `heading at ${Math.round(r.top)}px, not in view`;
    });

    await page.goto(`${mock.base}/docs/does-not-exist`, `__e2e.has('Page not found')`, 'an unknown documentation page');
    await check(S, ['DOCS-NAV'], 'an unknown page shows "Page not found" with a way back', async () =>
      (await page.eval<boolean>(`!!document.querySelector('main a[href="/docs"]')`)) ? undefined : 'no link back to the documentation home',
    );

    // Dark theme rendering of a page with tables, code and callouts
    await page.eval(`localStorage.setItem('cpm.theme', 'dark')`);
    await page.goto(`${mock.base}/docs/acme`, `!!${article} && document.documentElement.classList.contains('dark')`, 'a page in the dark theme');
    await page.eval(`document.querySelector('main#doc-content aside')?.scrollIntoView({ block: 'center' })`);
    await shot(page, 'docs-page-dark');
    await check(S, ['DOCS-IMAGES'], 'the dark theme shows the dark screenshot; selecting it opens it full size and Escape closes it', async () => {
      const shown = await page.eval<string[]>(`[...document.querySelectorAll('main#doc-content figure img')].filter((i) => i.getClientRects().length).map((i) => i.getAttribute('src'))`);
      if (!shown.length) return 'no visible screenshot on the page';
      if (!shown.every((src) => /\.dark(-[\w-]+)?\.webp$/.test(src))) return `light image shown in the dark theme: ${shown.join(', ')}`;
      await page.eval(`document.querySelector('main#doc-content figure button').scrollIntoView({ block: 'center' }); document.querySelector('main#doc-content figure button').click()`);
      await page.waitFor('the full-size view', `!!document.querySelector('[role="dialog"][aria-modal="true"] img') && ${settled}`);
      await shot(page, 'docs-image-full-size');
      await page.eval(`document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))`);
      const closed = await page.waitFor<boolean>('the full-size view to close', `!document.querySelector('[role="dialog"][aria-modal="true"]')`);
      return closed ? undefined : 'did not close';
    });

    // Phone width: no sideways scrolling on any page; the drawer navigates.
    await page.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 844, deviceScaleFactor: 2, mobile: true });
    await page.eval(`localStorage.setItem('cpm.theme', 'light')`);
    await page.goto(`${mock.base}/docs`, `!!${article}`, 'the documentation on a phone');
    const wide: string[] = [];
    for (const c of crawl) {
      await page.eval(`history.pushState({}, '', ${js(c.path)}); dispatchEvent(new PopStateEvent('popstate'))`);
      await page.waitFor(`${c.path} on a phone`, `${rendered(c.path)} && !!${article}`);
      const w = await page.eval<{ scroll: number; view: number }>(`({ scroll: document.documentElement.scrollWidth, view: window.innerWidth })`);
      if (w.scroll > w.view) wide.push(`${c.path} (${w.scroll}px > ${w.view}px)`);
    }
    await check(S, ['DOCS-MOBILE'], 'at 390 px no page scrolls sideways (tables and code scroll inside their boxes)', () => (wide.length ? wide.join(', ') : undefined));
    await page.goto(`${mock.base}/docs/proxy-hosts`, `!!${article}`, 'a page on a phone');
    await shot(page, 'docs-phone');
    await page.eval(`document.querySelector('button[aria-label="Open documentation navigation"]').click()`);
    await page.waitFor('the navigation drawer', `!!document.querySelector('[role="dialog"][aria-label="Documentation navigation"]') && ${settled}`);
    await shot(page, 'docs-phone-drawer');
    await page.eval(`__e2e.click('[role="dialog"] nav a', 'Certificates')`);
    await check(S, ['DOCS-MOBILE'], 'choosing a page in the drawer opens it and closes the drawer', async () => {
      const ok = await page.waitFor<boolean>('the certificates page', `location.pathname === '/docs/certificates' && !document.querySelector('[role="dialog"][aria-label="Documentation navigation"]')`);
      return ok ? undefined : 'drawer did not navigate';
    });
    await page.send('Emulation.setDeviceMetricsOverride', { width: 1440, height: 1000, deviceScaleFactor: 1, mobile: false });

    // The console itself stays private, and the sign-in page links to the docs.
    await page.goto(`${mock.base}/hosts/proxy`, `location.pathname === '/login' && !!document.querySelector('input[type="password"]')`, 'a console page signed out');
    await check(S, ['DOCS-PUBLIC'], 'signed out, console pages still redirect to the sign-in page', async () => eq(await page.eval(`location.pathname`), '/login', 'path'));
    await check(S, ['DOCS-HELP'], 'the sign-in page links to the documentation', async () =>
      (await page.eval<boolean>(`[...document.querySelectorAll('a[href="/docs"]')].some((a) => a.textContent.trim() === 'Documentation')`)) ? undefined : 'no Documentation link',
    );
  });

  S = 'docs-setup';
  await scenario(S, { MOCK_SETUP: '1' }, async ({ mock, page }) => {
    await page.goto(`${mock.base}/docs/installation`, `!!document.querySelector('#doc-title') || location.pathname === '/setup'`, 'the documentation before setup');
    await check(S, ['DOCS-PUBLIC'], 'before first-run setup, /docs is readable instead of redirecting to /setup', async () =>
      eq(await page.eval(`location.pathname`), '/docs/installation', 'path'),
    );
  });

  S = 'docs-help';
  await scenario(S, {}, async ({ mock, page }) => {
    await page.goto(`${mock.base}/`, `!!document.querySelector('a[aria-label^="Help for this page"]')`, 'the dashboard');
    await shot(page, 'docs-help-button');
    const routes = await page.eval<string[]>(`[...document.querySelectorAll('aside nav[aria-label="Main"] a')].map((a) => a.getAttribute('href'))`);
    const extra = ['/settings?tab=caddy', '/settings?tab=cluster', '/settings?tab=updates', '/settings?tab=ui', '/settings?tab=ldap', '/settings?tab=backup'];
    const help: Record<string, string> = {};
    for (const route of [...routes, ...extra]) {
      // A full load per screen: the link then reflects that screen from the first render (no stale read).
      await page.goto(`${mock.base}${route}`, `!!document.querySelector('a[aria-label^="Help for this page"]')`, `the Help link on ${route}`);
      help[route] = await page.eval<string>(`document.querySelector('a[aria-label^="Help for this page"]').getAttribute('href')`);
    }
    await page.goto(`${mock.base}/docs`, `!!document.querySelector('aside[aria-label="Documentation"] nav a')`, 'the documentation');
    const docPages = new Set(await page.eval<string[]>(`[...document.querySelectorAll('aside[aria-label="Documentation"] nav a')].map((a) => a.getAttribute('href'))`));
    writeFileSync(join(ARTIFACTS, 'docs-help-map.json'), JSON.stringify(help, null, 2));
    await check(S, ['DOCS-HELP'], `every console screen's Help button opens an existing documentation page for that screen (${Object.keys(help).length} screens)`, () => {
      const bad = Object.entries(help).filter(([, href]) => !docPages.has(href) || href === '/docs');
      return bad.length ? bad.map(([r, h]) => `${r} → ${h}`).join(', ') : undefined;
    });
    await check(S, ['DOCS-HELP'], 'the Help button follows the screen: proxy hosts, dashboard and the Directory settings tab', () =>
      eq([help['/hosts/proxy'], help['/'], help['/settings?tab=ldap']], ['/docs/proxy-hosts', '/docs/dashboard', '/docs/directory-sign-in'], 'help targets'),
    );
    await check(S, ['DOCS-HELP'], 'the Help button opens the documentation in a new tab', async () =>
      eq(await page.goto(`${mock.base}/hosts/proxy`, `!!document.querySelector('a[aria-label^="Help for this page"]')`, 'proxy hosts').then(() =>
        page.eval(`document.querySelector('a[aria-label^="Help for this page"]').getAttribute('target')`)), '_blank', 'target'),
    );
  });
}

// ---------------------------------------------------------------- main

const started = new Date();
try {
  await trafficScenario();
  await hostsScenario();
  await settingsScenario();
  await requestLimitsScenario();
  await caddyOptionsScenario();
  await signInScenario();
  await urlPatternScenario();
  await upstreamOptionsScenario();
  await logLevelsScenario();
  await browseTimeFormatScenario();
  await websiteOptionsScenario();
  await filePickerScenario();
  await dnsOnlyScenarios();
  await serversScenario();
  await brandingScenario();
  await managerUpdateScenarios();
  await pinnedCaddyScenarios();
  await docsScenarios();
} finally {
  mkdirSync(ARTIFACTS, { recursive: true });
  const failed = checks.filter((c) => c.result === 'fail').length;
  const report = {
    test: 'web-ui-e2e',
    utc: started.toISOString(),
    durationMs: Date.now() - started.getTime(),
    node: process.version,
    browser: 'headless Google Chrome (CDP)',
    timeZone: TZ,
    passed: checks.filter((c) => c.result === 'pass').length,
    failed,
    skipped: checks.filter((c) => c.result === 'skip').length,
    checks,
    screenshots: screenshots.map((s) => s.slice(ARTIFACTS.length + 1)),
  };
  const file = join(ARTIFACTS, 'report.json');
  writeFileSync(file, JSON.stringify(report, null, 2));
  console.log(`\n${report.passed} passed, ${failed} failed, ${report.skipped} skipped — ${file}`);
  process.exitCode = failed ? 1 : 0;
}
