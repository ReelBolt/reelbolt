import { test } from 'node:test';
import assert from 'node:assert/strict';

import {
  classifyCliFile,
  classifyRunnerFile,
  isGithubDownloadUrl,
  parseGithubReleases,
  resolveReleasesUrl,
  revalidateDownloads,
  RELEASES_API_URL,
} from './github-releases.ts';
import { cliRelease, downloadAvailable, filesFor, operatingSystems, runnerGithubRelease } from './downloads.ts';
import { runnerReleaseFromGithub, runnerDownloadAvailable, runnerRelease } from './runner-downloads.ts';

const DL = 'https://github.com/ReelBolt/reelbolt/releases/download';
const HASH = 'b'.repeat(64);

function asset(tag: string, name: string, extra: Record<string, unknown> = {}) {
  return { name, browser_download_url: `${DL}/${tag}/${name}`, size: 1000, state: 'uploaded', digest: `sha256:${HASH}`, ...extra };
}
function release(tag: string, names: string[], extra: Record<string, unknown> = {}) {
  return { tag_name: tag, draft: false, prerelease: true, published_at: '2026-12-01T10:00:00Z', assets: names.map((n) => asset(tag, n)), ...extra };
}
const CLI_FILES = [
  'reelbolt_1.2.3_linux_amd64.tar.gz',
  'reelbolt_1.2.3_linux_arm64.tar.gz',
  'reelbolt_1.2.3_darwin_arm64.tar.gz',
  'reelbolt_1.2.3_windows_amd64.zip',
  'reelbolt_1.2.3_linux_amd64.deb',
  'reelbolt_1.2.3_linux_amd64.rpm',
  'SHA256SUMS',
  'SHA256SUMS.sig',
  'SHA256SUMS.sigstore.bundle',
  'install.sh',
  'reelbolt_1.2.3_linux_amd64.tar.gz.sigstore.json',
];
const RUNNER_FILES = [
  'reelbolt-runner_1.0.0_amd64.deb',
  'reelbolt-runner-1.0.0-linux-amd64.tar.gz',
  'reelbolt-runner-1.0.0-windows-amd64.msi',
  'reelbolt-runner-1.0.0-windows-amd64.exe.sig',
  'notes.txt',
];

test('the newest non-draft cli/v* and runner-v* releases are picked', () => {
  const found = parseGithubReleases([
    release('cli/v1.2.3', CLI_FILES),
    release('cli/v1.3.0', CLI_FILES.map((n) => n.replace('1.2.3', '1.3.0')), { draft: true }),
    release('cli/v1.1.0', CLI_FILES.map((n) => n.replace('1.2.3', '1.1.0')), { published_at: '2026-11-01T10:00:00Z' }),
    release('runner-v1.0.0', RUNNER_FILES),
    release('v9.9.9', CLI_FILES),
  ]);
  assert.equal(found.cli?.version, '1.2.3');
  assert.equal(found.cli?.releaseUrl, 'https://github.com/ReelBolt/reelbolt/releases/tag/cli/v1.2.3');
  assert.equal(found.runner?.version, '1.0.0');
});

test('CLI assets map by file name; unknown files are ignored and SHA256SUMS is kept aside', () => {
  const cli = parseGithubReleases([release('cli/v1.2.3', CLI_FILES)]).cli;
  assert.ok(cli);
  assert.deepEqual(
    cli.files.map((f) => `${f.os}/${f.arch}/${f.format}`).sort(),
    ['linux/amd64/deb', 'linux/amd64/rpm', 'linux/amd64/tar.gz', 'linux/arm64/tar.gz', 'macos/arm64/tar.gz', 'windows/amd64/zip'],
  );
  assert.equal(cli.checksumsUrl, `${DL}/cli/v1.2.3/SHA256SUMS`);
  assert.equal(cli.signatureUrl, `${DL}/cli/v1.2.3/SHA256SUMS.sigstore.bundle`);
  assert.deepEqual(operatingSystems(cli), ['windows', 'linux', 'macos']);
  assert.equal(filesFor(cli, 'windows')[0].name, 'reelbolt_1.2.3_windows_amd64.zip');
});

test('runner assets map by prefix, platform words and extension; the rest is ignored', () => {
  const runner = parseGithubReleases([release('runner-v1.0.0', RUNNER_FILES)]).runner;
  assert.ok(runner);
  assert.deepEqual(
    runner.files.map((f) => `${f.os}/${f.arch}/${f.format}`).sort(),
    ['linux/amd64/deb', 'linux/amd64/tar.gz', 'windows/amd64/msi'],
  );
  assert.equal(classifyRunnerFile('reelbolt-runner-1.0.0-linux-arm64.AppImage')?.arch, 'arm64');
  assert.equal(classifyRunnerFile('reelbolt-runner-setup-1.0.0-win-x64.exe')?.os, 'windows');
  assert.equal(classifyRunnerFile('reelbolt-runner-1.0.0-darwin-arm64.tar.gz'), null);
  assert.equal(classifyRunnerFile('other-1.0.0-linux-amd64.tar.gz'), null);
  assert.equal(classifyCliFile('reelbolt-runner_1.0.0_amd64.deb'), null);
  assert.equal(classifyCliFile('reelbolt_1.0.0_windows_arm64.zip'), null);
});

test('a digest is shown only when GitHub reports a valid sha256', () => {
  const rel = release('cli/v1.2.3', []);
  rel.assets = [
    asset('cli/v1.2.3', 'reelbolt_1.2.3_linux_amd64.tar.gz'),
    asset('cli/v1.2.3', 'reelbolt_1.2.3_linux_arm64.tar.gz', { digest: null }),
    asset('cli/v1.2.3', 'reelbolt_1.2.3_windows_amd64.zip', { digest: 'sha1:abc' }),
  ];
  const files = parseGithubReleases([rel]).cli?.files ?? [];
  assert.deepEqual(files.map((f) => f.sha256), [HASH, null, null]);
});

test('URLs: only the pinned repository, https, matching tag and name', () => {
  const tag = 'cli/v1.2.3';
  const name = 'reelbolt_1.2.3_linux_amd64.tar.gz';
  for (const url of [
    `http://github.com/ReelBolt/reelbolt/releases/download/${tag}/${name}`,
    `https://evil.example/ReelBolt/reelbolt/releases/download/${tag}/${name}`,
    `https://github.com.evil.example/ReelBolt/reelbolt/releases/download/${tag}/${name}`,
    `https://github.com/Other/repo/releases/download/${tag}/${name}`,
    `https://github.com/ReelBolt/reelbolt/releases/download/cli/v9.9.9/${name}`,
    `${DL}/${tag}/${name}?x=1`,
    `https://user@github.com/ReelBolt/reelbolt/releases/download/${tag}/${name}`,
  ]) {
    const rel = release(tag, []);
    rel.assets = [{ ...asset(tag, name), browser_download_url: url }];
    assert.equal(parseGithubReleases([rel]).cli, null, url);
  }
  assert.equal(isGithubDownloadUrl(`${DL}/cli/v1.2.3/x.zip`), true);
  assert.equal(isGithubDownloadUrl('https://github.com/Other/repo/releases/download/t/x.zip'), false);
});

test('invalid data fails closed (null)', () => {
  for (const v of [null, 'x', 1, {}, [], [null], [{ tag_name: 'cli/v1.0.0', draft: false }], [release('cli/vX', CLI_FILES)]]) {
    assert.deepEqual(parseGithubReleases(v), { cli: null, runner: null });
  }
  const bad = release('cli/v1.2.3', CLI_FILES);
  bad.assets = bad.assets.map((a) => ({ ...a, size: 0 }));
  assert.equal(parseGithubReleases([bad]).cli, null);
});

test('the API URL is pinned; the override is only honoured for localhost', () => {
  assert.equal(RELEASES_API_URL, 'https://api.github.com/repos/ReelBolt/reelbolt/releases?per_page=100');
  assert.equal(resolveReleasesUrl(undefined), RELEASES_API_URL);
  assert.equal(resolveReleasesUrl('http://localhost:8123/r.json'), 'http://localhost:8123/r.json');
  for (const bad of ['https://evil.example/r.json', 'https://api.github.com/x', 'http://localhost.evil.example/', 'nonsense']) {
    assert.throws(() => resolveReleasesUrl(bad), bad);
  }
});

test('a stored release is re-validated and a hand-edited file cannot turn a download on', () => {
  const found = parseGithubReleases([release('cli/v1.2.3', CLI_FILES), release('runner-v1.0.0', RUNNER_FILES)]);
  assert.deepEqual(revalidateDownloads(found), found);
  const tampered = structuredClone(found);
  tampered.cli!.files[0].url = 'https://evil.example/x.tar.gz';
  assert.notEqual(revalidateDownloads(tampered).cli?.files.length, found.cli?.files.length);
  assert.deepEqual(revalidateDownloads(null), { cli: null, runner: null });
});

test('the runner page can list the GitHub runner files, without macOS and with no invented checksum', () => {
  const runner = parseGithubReleases([release('runner-v1.0.0', RUNNER_FILES)]).runner;
  const mapped = runnerReleaseFromGithub(runner);
  assert.ok(mapped);
  assert.equal(mapped.source, 'github');
  assert.deepEqual(mapped.artifacts.map((a) => a.platform), ['windows-x64', 'linux-x64', 'linux-x64']);
  assert.equal(runnerReleaseFromGithub(null), null);
});

test('the page switches follow the data, and the committed data is the empty state', () => {
  assert.equal(downloadAvailable(), cliRelease !== null || runnerGithubRelease !== null);
  assert.equal(runnerDownloadAvailable(), runnerRelease !== null);
});

test('a runner/v* tag and a SHA256SUMS.sigstore.bundle signature are recognised', () => {
  const files = [...RUNNER_FILES, 'SHA256SUMS', 'SHA256SUMS.sigstore.bundle'];
  const found = parseGithubReleases([release('runner/v1.0.1', files), release('cli/v1.2.3', [...CLI_FILES, 'SHA256SUMS.sigstore.bundle'])]);
  assert.equal(found.runner?.tag, 'runner/v1.0.1');
  assert.equal(found.runner?.signatureUrl, `${DL}/runner/v1.0.1/SHA256SUMS.sigstore.bundle`);
  assert.deepEqual(revalidateDownloads(found), found);
});
