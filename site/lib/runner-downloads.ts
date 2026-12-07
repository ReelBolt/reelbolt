// The desktop runner's downloads, fed by the published latest.json and fail-closed.
//
// `scripts/fetch-runner-latest.mjs` (run by `build` and `build:pages`) fetches
// https://downloads.reelbolt.ai/runner/stable/latest.json, validates it strictly
// (`lib/runner-latest.ts`) and writes `runner-latest.generated.json`. Nothing is written by hand.
// When the fetch fails or the data is invalid the generated release is null, the list below is
// empty and `/runner` renders its honest "not available yet" state, noindex, absent from
// `sitemap.xml` and `llms.txt` (decision D25: a page goes live only once what it describes does;
// H5: no invented facts). `RUNNER_DOWNLOADS_REQUIRED=true` makes the build fail instead.
//
// Platforms are decision D26's: Windows x64 and Linux x64/arm64. No macOS key exists.

import generated from './runner-latest.generated.json' with { type: 'json' };
import githubGenerated from './downloads.generated.json' with { type: 'json' };
import { revalidateDownloads, type DownloadFile, type ProductRelease } from './github-releases.ts';
import { parseRunnerLatest, type RunnerArtifact, type RunnerPlatform, type RunnerRelease } from './runner-latest.ts';

export type { RunnerArtifact, RunnerPlatform, RunnerRelease };

const stored = (generated as unknown as { release: RunnerRelease | null }).release;

const r2Release: RunnerRelease | null = stored
  ? parseRunnerLatest({ ...stored, artifacts: stored.artifacts.map((a) => ({ ...a, kind: 'installer' })) })
  : null;

const FORMAT_LABEL: Record<DownloadFile['format'], string> = {
  'tar.gz': 'archive (.tar.gz)',
  zip: 'archive (.zip)',
  deb: 'package (.deb)',
  rpm: 'package (.rpm)',
  msi: 'installer (.msi)',
  exe: 'installer (.exe)',
  appimage: 'AppImage',
};
const FORMAT_RANK: Record<DownloadFile['format'], number> = { msi: 0, exe: 1, deb: 2, appimage: 3, rpm: 4, 'tar.gz': 5, zip: 6 };

/** The runner files of a public GitHub release, as the runner page's own artifact shape. */
export function runnerReleaseFromGithub(release: ProductRelease | null): RunnerRelease | null {
  if (!release) return null;
  const artifacts = release.files
    .filter((f) => f.os !== 'macos')
    .sort((a, b) => FORMAT_RANK[a.format] - FORMAT_RANK[b.format])
    .map((f): RunnerArtifact => ({
      platform: f.os === 'windows' ? 'windows-x64' : f.arch === 'arm64' ? 'linux-arm64' : 'linux-x64',
      label: `${f.os === 'windows' ? 'Windows' : 'Linux'} ${FORMAT_LABEL[f.format]}`,
      url: f.url,
      sha256: f.sha256,
      size: f.size,
      recommended: false,
    }));
  if (artifacts.length === 0) return null;
  return { version: release.version, publishedAt: release.publishedAt, artifacts, source: 'github', releaseUrl: release.releaseUrl };
}

const githubRunner = runnerReleaseFromGithub(revalidateDownloads(githubGenerated).runner);

/** The signed download host wins when its latest.json is valid; otherwise the public GitHub release. */
export const runnerRelease: RunnerRelease | null = r2Release ?? githubRunner;

export const runnerArtifacts: readonly RunnerArtifact[] = runnerRelease?.artifacts ?? [];

/** Whether `/runner` has anything real to hand out. Drives the page, its indexing and the sitemap. */
export function runnerDownloadAvailable(): boolean {
  return runnerArtifacts.length > 0;
}

/** The artifacts for one platform, so the page can lead with the visitor's own OS. */
export function runnerArtifactsFor(platform: RunnerPlatform): readonly RunnerArtifact[] {
  return runnerArtifacts.filter((artifact) => artifact.platform === platform);
}
