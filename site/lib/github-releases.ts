// Strict parsing of the public GitHub Releases API for the command line and the desktop runner
// (https://api.github.com/repos/ReelBolt/reelbolt/releases). Pure and import-free so both
// `scripts/fetch-downloads.mjs` (Node type stripping) and the unit tests can use it. Anything that
// does not validate is dropped, and no release means `null`: the page then fails closed.

export type DownloadOs = 'windows' | 'linux' | 'macos';
export type DownloadArch = 'amd64' | 'arm64';
export type DownloadFormat = 'tar.gz' | 'zip' | 'deb' | 'rpm' | 'msi' | 'exe' | 'appimage';

export interface DownloadFile {
  name: string;
  url: string;
  /** Bytes. */
  size: number;
  /** Lowercase hex from the release asset's `digest`; null when GitHub reports none. */
  sha256: string | null;
  os: DownloadOs;
  arch: DownloadArch;
  format: DownloadFormat;
}

export interface ProductRelease {
  tag: string;
  version: string;
  /** The release page on github.com. */
  releaseUrl: string;
  /** ISO timestamp, or '' when the release carries none. */
  publishedAt: string;
  prerelease: boolean;
  files: DownloadFile[];
  /** The release's SHA256SUMS asset, when it has one. */
  checksumsUrl: string | null;
  /** The release's SHA256SUMS.sigstore.bundle (or legacy SHA256SUMS.sig) asset, a signature of SHA256SUMS, when it has one. */
  signatureUrl: string | null;
}

export interface GithubDownloads {
  cli: ProductRelease | null;
  runner: ProductRelease | null;
}

export const GITHUB_API_HOST = 'api.github.com';
export const GITHUB_REPO = 'ReelBolt/reelbolt';
export const RELEASES_API_URL = `https://${GITHUB_API_HOST}/repos/${GITHUB_REPO}/releases?per_page=100`;
export const RELEASE_DOWNLOAD_PREFIX = `https://github.com/${GITHUB_REPO}/releases/download/`;
export const RELEASE_PAGE_PREFIX = `https://github.com/${GITHUB_REPO}/releases/tag/`;

const CLI_TAG = /^cli\/v(\d+\.\d+\.\d+(?:-[0-9A-Za-z.]+)?)$/;
const RUNNER_TAG = /^runner[-/]v(\d+\.\d+\.\d+(?:-[0-9A-Za-z.]+)?)$/;
const FILE_NAME = /^[A-Za-z0-9._+-]+$/;
const CLI_FILE = /^reelbolt_[^_]+_(linux|darwin|windows)_(amd64|arm64)\.(tar\.gz|zip|deb|rpm)$/;

function isRecord(v: unknown): v is Record<string, unknown> {
  return typeof v === 'object' && v !== null && !Array.isArray(v);
}

/** True for an https github.com release-download URL of the pinned repository for `tag` and `name`. */
export function isReleaseDownloadUrl(value: string, tag: string, name: string): boolean {
  try {
    const u = new URL(value);
    return (
      u.protocol === 'https:' &&
      u.hostname === 'github.com' &&
      u.port === '' &&
      !u.username &&
      !u.password &&
      !u.search &&
      !u.hash &&
      decodeURIComponent(u.pathname) === `/${GITHUB_REPO}/releases/download/${tag}/${name}`
    );
  } catch {
    return false;
  }
}

/** True for a GitHub release-download URL of the pinned repository with a plain file name. */
export function isGithubDownloadUrl(value: string): boolean {
  try {
    const u = new URL(value);
    const last = u.pathname.split('/').pop() ?? '';
    return (
      u.protocol === 'https:' &&
      u.hostname === 'github.com' &&
      u.port === '' &&
      !u.username &&
      !u.password &&
      value.startsWith(RELEASE_DOWNLOAD_PREFIX) &&
      FILE_NAME.test(last) &&
      last !== '.' &&
      last !== '..'
    );
  } catch {
    return false;
  }
}

function formatOf(ext: string): DownloadFormat | null {
  switch (ext.toLowerCase()) {
    case 'tar.gz':
    case 'zip':
    case 'deb':
    case 'rpm':
    case 'msi':
    case 'exe':
      return ext.toLowerCase() as DownloadFormat;
    case 'appimage':
      return 'appimage';
    default:
      return null;
  }
}

/** Classify a CLI asset by its file name. Anything else (checksums, bundles, SBOMs) is null. */
export function classifyCliFile(name: string): { os: DownloadOs; arch: DownloadArch; format: DownloadFormat } | null {
  const m = CLI_FILE.exec(name);
  if (!m) return null;
  const format = formatOf(m[3]);
  if (!format) return null;
  if (m[1] === 'windows' && (m[2] !== 'amd64' || format !== 'zip')) return null;
  if (m[1] === 'darwin' && format !== 'tar.gz') return null;
  return { os: m[1] === 'darwin' ? 'macos' : (m[1] as DownloadOs), arch: m[2] as DownloadArch, format };
}

const RUNNER_EXT = /\.(tar\.gz|zip|deb|rpm|msi|exe|AppImage)$/;

/**
 * Classify a runner asset by the prefix `reelbolt-runner`, the platform words and the extension.
 * Tolerant of the exact separators; a file that matches nothing is null and ignored.
 */
export function classifyRunnerFile(name: string): { os: DownloadOs; arch: DownloadArch; format: DownloadFormat } | null {
  if (!/^reelbolt-runner[-_.]/i.test(name)) return null;
  const ext = RUNNER_EXT.exec(name);
  if (!ext) return null;
  const format = formatOf(ext[1]);
  if (!format) return null;
  const words = name.slice(0, ext.index).toLowerCase().split(/[^a-z0-9]+/);
  const has = (...w: string[]) => w.some((x) => words.includes(x));
  let os: DownloadOs | null = null;
  if (has('windows', 'win', 'win64') || format === 'msi' || format === 'exe') os = 'windows';
  else if (has('linux') || format === 'deb' || format === 'rpm' || format === 'appimage') os = 'linux';
  if (os === null || has('darwin', 'macos', 'mac')) return null;
  const arch: DownloadArch | null = has('arm64', 'aarch64') ? 'arm64' : has('amd64', 'x86', 'x64', 'x8664') ? 'amd64' : null;
  if (arch === null) return null;
  if (os === 'windows' && arch !== 'amd64') return null;
  return { os, arch, format };
}

function digestOf(value: unknown): string | null {
  if (typeof value !== 'string') return null;
  const m = /^sha256:([0-9a-fA-F]{64})$/.exec(value);
  return m ? m[1].toLowerCase() : null;
}

function releaseFrom(
  r: Record<string, unknown>,
  tag: string,
  version: string,
  classify: (name: string) => { os: DownloadOs; arch: DownloadArch; format: DownloadFormat } | null,
): ProductRelease | null {
  const assets = Array.isArray(r.assets) ? r.assets : [];
  const files: DownloadFile[] = [];
  let checksumsUrl: string | null = null;
  let signatureUrl: string | null = null;
  for (const a of assets) {
    if (!isRecord(a) || typeof a.name !== 'string' || typeof a.browser_download_url !== 'string') continue;
    if (!FILE_NAME.test(a.name) || !isReleaseDownloadUrl(a.browser_download_url, tag, a.name)) continue;
    if (a.name === 'SHA256SUMS') {
      checksumsUrl = a.browser_download_url;
      continue;
    }
    if (a.name === 'SHA256SUMS.sigstore.bundle' || (a.name === 'SHA256SUMS.sig' && signatureUrl === null)) {
      signatureUrl = a.browser_download_url;
      continue;
    }
    const kind = classify(a.name);
    if (!kind) continue;
    if (typeof a.size !== 'number' || !Number.isInteger(a.size) || a.size <= 0) continue;
    if (a.state !== undefined && a.state !== 'uploaded') continue;
    files.push({ name: a.name, url: a.browser_download_url, size: a.size, sha256: digestOf(a.digest), ...kind });
  }
  if (files.length === 0) return null;
  const stamp = typeof r.published_at === 'string' ? r.published_at : '';
  return {
    tag,
    version,
    releaseUrl: `${RELEASE_PAGE_PREFIX}${tag}`,
    publishedAt: stamp && !Number.isNaN(Date.parse(stamp)) ? stamp : '',
    prerelease: r.prerelease === true,
    files,
    checksumsUrl,
    signatureUrl,
  };
}

function newest(list: Array<{ r: Record<string, unknown>; tag: string; version: string }>) {
  const when = (r: Record<string, unknown>) => {
    const t = Date.parse(typeof r.published_at === 'string' ? r.published_at : typeof r.created_at === 'string' ? r.created_at : '');
    return Number.isNaN(t) ? 0 : t;
  };
  return [...list].sort((a, b) => when(b.r) - when(a.r));
}

/**
 * The newest non-draft `cli/v*` release and the newest non-draft `runner/v*` (or legacy `runner-v*`) release with at least
 * one recognisable file. A malformed document yields nothing for either.
 */
export function parseGithubReleases(doc: unknown): GithubDownloads {
  const out: GithubDownloads = { cli: null, runner: null };
  if (!Array.isArray(doc)) return out;
  const cli: Array<{ r: Record<string, unknown>; tag: string; version: string }> = [];
  const runner: typeof cli = [];
  for (const r of doc) {
    if (!isRecord(r) || r.draft !== false || typeof r.tag_name !== 'string') continue;
    const c = CLI_TAG.exec(r.tag_name);
    if (c) cli.push({ r, tag: r.tag_name, version: c[1] });
    const n = RUNNER_TAG.exec(r.tag_name);
    if (n) runner.push({ r, tag: r.tag_name, version: n[1] });
  }
  for (const c of newest(cli)) {
    out.cli = releaseFrom(c.r, c.tag, c.version, classifyCliFile);
    if (out.cli) break;
  }
  for (const n of newest(runner)) {
    out.runner = releaseFrom(n.r, n.tag, n.version, classifyRunnerFile);
    if (out.runner) break;
  }
  return out;
}

/** The API URL is pinned; the override is only honoured for a localhost test fixture. */
export function resolveReleasesUrl(override: string | undefined): string {
  if (!override) return RELEASES_API_URL;
  try {
    const u = new URL(override);
    if (u.protocol === 'http:' && (u.hostname === 'localhost' || u.hostname === '127.0.0.1')) return override;
  } catch {
    // fall through
  }
  throw new Error(`DOWNLOADS_API_URL must be http://localhost: ${override}`);
}

function asApiRelease(r: ProductRelease): Record<string, unknown> {
  return {
    tag_name: r.tag,
    draft: false,
    prerelease: r.prerelease,
    published_at: r.publishedAt,
    assets: [
      ...r.files.map((f) => ({
        name: f.name,
        browser_download_url: f.url,
        size: f.size,
        digest: f.sha256 ? `sha256:${f.sha256}` : null,
      })),
      ...(r.checksumsUrl ? [{ name: 'SHA256SUMS', browser_download_url: r.checksumsUrl, size: 1, digest: null }] : []),
      ...(r.signatureUrl ? [{ name: r.signatureUrl.endsWith('/SHA256SUMS.sigstore.bundle') ? 'SHA256SUMS.sigstore.bundle' : 'SHA256SUMS.sig', browser_download_url: r.signatureUrl, size: 1, digest: null }] : []),
    ],
  };
}

/** Re-validate what the build wrote, so a hand-edited generated file cannot turn a download on. */
export function revalidateDownloads(stored: unknown): GithubDownloads {
  if (!isRecord(stored)) return { cli: null, runner: null };
  const pick = (v: unknown) => (isRecord(v) && Array.isArray(v.files) ? [asApiRelease(v as unknown as ProductRelease)] : []);
  return {
    cli: parseGithubReleases([...pick(stored.cli)]).cli,
    runner: parseGithubReleases([...pick(stored.runner)]).runner,
  };
}
