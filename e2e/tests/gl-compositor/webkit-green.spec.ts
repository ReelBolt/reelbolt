import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import http from 'node:http';
import type { AddressInfo } from 'node:net';
import { tmpdir } from 'node:os';
import path from 'node:path';

/**
 * WebKit paints solid green where a decoded frame was emptied (docs in `webkit-decoder-guard.ts`). Plays two
 * 3 s clips through the real session, decode worker and mediabunny, and reads every frame of a clip through the
 * real reader. No frame may be anything but the clip's own colour. Runs on the `webkit-gl` project only.
 */

const HERE = __dirname;
const BUILD_SCRIPT = path.join(HERE, 'build-bundle.mjs');
const FIXTURES = path.join(HERE, 'fixtures');
const BUNDLE_DIR = mkdtempSync(path.join(tmpdir(), 'webkit-green-'));
const BUNDLE_FILE = 'gl-compositor-harness.js';

let server: http.Server;
let baseUrl = '';

type Glc = {
  runPlayThrough: (a: string, b: string, start: number, seconds: number) => Promise<{ samples: Array<{ t: number; frame: number; px: number[] }> }>;
  runReadAll: (url: string, frames: number) => Promise<{ pixels: number[][]; missing: number[] }>;
};

function classify(px: number[]): 'red' | 'blue' | 'green' | 'black' | 'other' {
  const [r = 0, g = 0, b = 0] = px;
  if (r > 150 && g < 80 && b < 80) return 'red';
  if (b > 150 && r < 80 && g < 100) return 'blue';
  if (g > 100 && r < 8 && b < 8) return 'green';
  if (r + g + b < 30) return 'black';
  return 'other';
}

function bundleFilePath(requestUrl: string): string | null {
  if (requestUrl.includes('\\') || requestUrl.includes('\0')) return null;
  const relative = requestUrl.replace(/^\//, '');
  const segments = relative.split('/');
  if (segments.length === 0 || segments.some((segment) => segment === '' || segment === '..')) return null;
  const resolved = path.resolve(BUNDLE_DIR, relative);
  if (!resolved.startsWith(BUNDLE_DIR + path.sep)) return null;
  return resolved;
}

function serve(req: http.IncomingMessage, res: http.ServerResponse): void {
  const url = req.url ?? '/';
  if (url === '/page.html') {
    res.writeHead(200, { 'content-type': 'text/html' });
    res.end(`<body><script src="/${BUNDLE_FILE}"></script></body>`);
    return;
  }
  const clip = /^\/([ab])\.mp4$/.exec(url);
  const file = clip ? path.join(FIXTURES, clip[1] === 'a' ? 'webkit-a.mp4' : 'webkit-b.mp4') : bundleFilePath(url);
  if (file === null || !existsSync(file)) {
    res.writeHead(404);
    res.end();
    return;
  }
  const bytes = readFileSync(file);
  const type = clip ? 'video/mp4' : 'text/javascript';
  const range = /bytes=(\d+)-(\d*)/.exec(req.headers.range ?? '');
  if (range) {
    const start = Number(range[1]);
    const end = range[2] ? Number(range[2]) : bytes.length - 1;
    res.writeHead(206, { 'content-type': type, 'accept-ranges': 'bytes', 'content-range': `bytes ${start}-${end}/${bytes.length}`, 'content-length': end - start + 1 });
    res.end(bytes.subarray(start, end + 1));
    return;
  }
  res.writeHead(200, { 'content-type': type, 'accept-ranges': 'bytes', 'content-length': bytes.length });
  res.end(bytes);
}

test.beforeAll(async () => {
  execFileSync(process.execPath, [BUILD_SCRIPT, BUNDLE_DIR], { encoding: 'utf8', stdio: 'pipe' });
  server = http.createServer(serve);
  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
  baseUrl = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
});

test.afterAll(async () => {
  await new Promise<void>((resolve) => server.close(() => resolve()));
  rmSync(BUNDLE_DIR, { recursive: true, force: true });
});

async function openHarness(page: Page): Promise<void> {
  await page.goto(`${baseUrl}/page.html`);
  await page.waitForFunction(() => Boolean((window as { __glc?: unknown }).__glc));
}

test('playing across two clips never shows an emptied frame, and shows each clip its own colour', async ({ page }) => {
  await openHarness(page);
  const { samples } = await page.evaluate(
    ([a, b]) => (window as unknown as { __glc: Glc }).__glc.runPlayThrough(a as string, b as string, 0, 6.5),
    [`${baseUrl}/a.mp4`, `${baseUrl}/b.mp4`],
  );
  const playing = samples.filter((s) => s.t >= 0);
  const kinds = playing.map((s) => classify(s.px));
  console.log(`WEBKIT_PLAY ${kinds.join('').replace(/red/g, 'R').replace(/blue/g, 'B').replace(/green/g, 'G').replace(/black/g, 'k').replace(/other/g, '?')}`);
  expect(kinds.filter((k) => k === 'green'), 'no solid-green frame').toHaveLength(0);
  const early = playing.filter((s) => s.frame < 80).map((s) => classify(s.px));
  const late = playing.filter((s) => s.frame > 100).map((s) => classify(s.px));
  expect(new Set(early), 'clip A shows its own colour').toEqual(new Set(['red']));
  expect(new Set(late), 'clip B shows its own colour').toEqual(new Set(['blue']));
});

test('every frame of a clip, the last ones included, reads as the clip colour', async ({ page }) => {
  await openHarness(page);
  const { pixels, missing } = await page.evaluate(
    (url) => (window as unknown as { __glc: Glc }).__glc.runReadAll(url as string, 90),
    `${baseUrl}/a.mp4`,
  );
  const kinds = pixels.map(classify);
  expect(missing, 'no frame missing').toEqual([]);
  expect(kinds.filter((k) => k !== 'red').length, `frames that are not red: ${kinds.join(',')}`).toBe(0);
  expect(pixels).toHaveLength(90);
});
