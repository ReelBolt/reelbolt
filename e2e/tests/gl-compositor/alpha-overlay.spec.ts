import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import http from 'node:http';
import type { AddressInfo } from 'node:net';
import path from 'node:path';

const HERE = __dirname;
const BUILD_SCRIPT = path.join(HERE, 'build-bundle.mjs');
const BUNDLE_DIR = process.env.GL_COMPOSITOR_BUNDLE_DIR ?? '/tmp/alpha-overlay-bundle';
const BUNDLE = path.join(BUNDLE_DIR, 'gl-compositor-harness.js');
const FIXTURE = path.join(HERE, '..', '..', 'fixtures', 'alpha', 'alpha-overlay.webm');

let server: http.Server;
let baseUrl = '';
let bundle = '';

test.beforeAll(async () => {
  execFileSync(process.execPath, [BUILD_SCRIPT, BUNDLE_DIR], { encoding: 'utf8', stdio: 'pipe' });
  if (!existsSync(BUNDLE)) throw new Error(`harness bundle missing at ${BUNDLE}`);
  if (!existsSync(FIXTURE)) throw new Error(`alpha fixture missing at ${FIXTURE}`);
  bundle = readFileSync(BUNDLE, 'utf8');
  server = http.createServer((req, res) => {
    if (req.url === '/bundle.js') {
      res.writeHead(200, { 'content-type': 'text/javascript' });
      res.end(bundle);
      return;
    }
    res.writeHead(200, { 'content-type': 'text/html' });
    res.end('<!doctype html><html><body style="margin:0"><script src="/bundle.js"></script></body></html>');
  });
  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
  baseUrl = `http://127.0.0.1:${(server.address() as AddressInfo).port}/`;
});

test.afterAll(async () => {
  await new Promise<void>((resolve, reject) => server.close((error) => (error ? reject(error) : resolve())));
});

async function openHarness(page: Page): Promise<void> {
  await page.goto(baseUrl);
  await page.waitForFunction(() => Boolean((window as { __glc?: unknown }).__glc));
}

test('the real VP9 alpha overlay composites over the background, not as an opaque black rectangle', async ({ page }) => {
  const base64 = readFileSync(FIXTURE).toString('base64');
  await openHarness(page);
  const caps = await page.evaluate(() => ({ videoDecoder: typeof VideoDecoder }));
  console.log(`ALPHA_OVERLAY_CAPS ${JSON.stringify(caps)}`);
  expect(caps.videoDecoder).toBe('function');
  const result = (await page.evaluate(
    (data) => (window as unknown as { __glc: { runAlphaOverlay: (b: string) => Promise<unknown> } }).__glc.runAlphaOverlay(data),
    base64,
  )) as { transparent: number[]; opaque: number[]; missing: unknown[]; error: string | null };
  console.log(`ALPHA_OVERLAY_PIXELS ${JSON.stringify(result)}`);
  expect(result.error).toBeNull();
  expect(result.missing).toEqual([]);
  const [tr, tg, tb] = result.transparent;
  expect(tr, 'transparent pixel keeps the red background').toBeGreaterThan(200);
  expect(tg, 'transparent pixel keeps the red background').toBeLessThan(40);
  expect(tb, 'transparent pixel keeps the red background').toBeLessThan(40);
  const [or, og, ob] = result.opaque;
  expect(or, 'opaque pixel is the overlay magenta').toBeGreaterThan(200);
  expect(og, 'opaque pixel is the overlay magenta').toBeLessThan(40);
  expect(ob, 'opaque pixel is the overlay magenta').toBeGreaterThan(200);
});

test('a real VP9-with-alpha captions file keeps its alpha through the reader', async ({ page }) => {
  const real = process.env.ALPHA_REAL_FILE;
  test.skip(!real || !existsSync(real), 'set ALPHA_REAL_FILE to a real VP9/alpha WebM to run this');
  if (!real) return;
  const base64 = readFileSync(real).toString('base64');
  await openHarness(page);
  const result = (await page.evaluate(
    (data) => (window as unknown as { __glc: { runAlphaProbe: (b: string, t: number, p: number[][]) => Promise<unknown> } }).__glc.runAlphaProbe(data, 20, [[10, 10], [776, 972]]),
    base64,
  )) as { size: [number, number]; pixels: number[][]; error: string | null };
  console.log(`ALPHA_REAL_FILE_PIXELS ${JSON.stringify(result)}`);
  expect(result.error).toBeNull();
  const [tr, tg, tb] = result.pixels[0];
  expect(tr, 'transparent pixel keeps the red background').toBeGreaterThan(200);
  expect(tg, 'transparent pixel keeps the red background').toBeLessThan(40);
  expect(tb, 'transparent pixel keeps the red background').toBeLessThan(40);
  const [or, og, ob] = result.pixels[1];
  expect(or, 'opaque caption pixel is not fully transparent').toBeGreaterThan(0);
  expect(or, 'opaque caption pixel is not an opaque black box').toBeLessThan(255);
  expect(og, 'opaque caption pixel keeps the red channel').toBeLessThan(40);
  expect(ob, 'opaque caption pixel keeps the red channel').toBeLessThan(40);
});
