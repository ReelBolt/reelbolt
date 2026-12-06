// The command line's and the desktop runner's public GitHub releases, fed by
// `scripts/fetch-downloads.mjs` (run by `build` and `build:pages`) and fail-closed. Nothing is
// written by hand: when the fetch fails or the data is invalid both are null and `/download`
// renders its honest "not available yet" state, noindex and absent from `sitemap.xml` and
// `llms.txt` (decision D25: a page goes live only once what it describes does).
// `DOWNLOADS_REQUIRED=true` makes the build fail instead.

import generated from './downloads.generated.json' with { type: 'json' };
import { revalidateDownloads, type DownloadFile, type DownloadOs, type ProductRelease } from './github-releases.ts';

export type { DownloadFile, DownloadOs, ProductRelease };

const stored = revalidateDownloads(generated);

export const cliRelease: ProductRelease | null = stored.cli;
export const runnerGithubRelease: ProductRelease | null = stored.runner;

/** Whether `/download` has anything real to hand out. Drives the page, its indexing and the sitemap. */
export function downloadAvailable(): boolean {
  return cliRelease !== null || runnerGithubRelease !== null;
}

const OS_ORDER: readonly DownloadOs[] = ['windows', 'linux', 'macos'];
const FORMAT_ORDER: readonly string[] = ['msi', 'exe', 'zip', 'tar.gz', 'deb', 'rpm', 'appimage'];

/** The release's files for one operating system, installers and archives before packages. */
export function filesFor(release: ProductRelease, os: DownloadOs): DownloadFile[] {
  return release.files
    .filter((f) => f.os === os)
    .sort((a, b) => FORMAT_ORDER.indexOf(a.format) - FORMAT_ORDER.indexOf(b.format) || a.arch.localeCompare(b.arch));
}

export function operatingSystems(release: ProductRelease): DownloadOs[] {
  return OS_ORDER.filter((os) => release.files.some((f) => f.os === os));
}
