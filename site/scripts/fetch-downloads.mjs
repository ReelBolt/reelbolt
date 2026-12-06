// Build-time fetch of the public GitHub Releases for the command line and the desktop runner ->
// lib/downloads.generated.json. Run by `build` and `build:pages`. Fails closed: a fetch error or
// invalid data writes `{ "cli": null, "runner": null }`, so /download stays in its "not available
// yet" state. Set DOWNLOADS_REQUIRED=true (after launch) to make the build fail instead.
// DOWNLOADS_API_URL may point at http://localhost (a test fixture) only.
import { writeFileSync } from 'node:fs';
import { parseGithubReleases, resolveReleasesUrl } from '../lib/github-releases.ts';

const out = new URL('../lib/downloads.generated.json', import.meta.url);
const required = process.env.DOWNLOADS_REQUIRED === 'true';

async function load() {
  const url = resolveReleasesUrl(process.env.DOWNLOADS_API_URL);
  const res = await fetch(url, {
    signal: AbortSignal.timeout(15000),
    redirect: 'error',
    headers: { Accept: 'application/vnd.github+json', 'User-Agent': 'reelbolt-site-build' },
  });
  if (!res.ok) throw new Error(`${url} answered ${res.status}`);
  const found = parseGithubReleases(await res.json());
  if (!found.cli && !found.runner) throw new Error(`${url} lists no cli/v* or runner-v* release with downloads`);
  return found;
}

let found = { cli: null, runner: null };
try {
  found = await load();
  console.log(`downloads: cli ${found.cli?.version ?? 'none'}, runner ${found.runner?.version ?? 'none'}`);
} catch (err) {
  const msg = err instanceof Error ? err.message : String(err);
  if (required) {
    console.error(`downloads: REQUIRED but unavailable: ${msg}`);
    process.exit(1);
  }
  console.warn(`downloads: none (${msg}); /download ships its not-available state`);
}
writeFileSync(out, JSON.stringify(found, null, 2) + '\n');
