import { chromium, devices, type Browser } from '@playwright/test';
import * as fs from 'fs';
import * as os from 'os';
import { expect, test } from '../../../fixtures/editor-v2';
import { ignoreHTTPSErrorsFor, storageStatePath } from '../../../fixtures/editor-v2/env';
import { pinEditorShell } from '../../../fixtures/editor-shell';
import { stackedNineTrackTimeline } from '../../../fixtures/editor-v2/nine-tracks-stacked';

/**
 * T-003 measurement, not a threshold: opens the stacked 9-track fixture with the debug collector on
 * (`?perf=1`), plays 30 s of the 10 s timeline on Loop, and dumps `window.__rbPreviewPerf.report()` to
 * /tmp. It asserts only that the collector produced samples (layers, stages, decode path); performance
 * bounds are a later ticket.
 *
 * A display gets a HEADED browser on the machine's GPU; without one it runs headless on SwiftShader and
 * the report is labelled software. The JS-side stage times are machine-relevant in both cases.
 */

const HAS_DISPLAY = Boolean(process.env.DISPLAY || process.env.WAYLAND_DISPLAY);
const GPU_CHROME = process.env.EDITOR_E2E_PERF_CHROME;
const GPU_HEADLESS = Boolean(GPU_CHROME) && process.env.EDITOR_E2E_PERF_GL !== 'software';
const SOFTWARE_ONLY = !GPU_HEADLESS && (process.env.EDITOR_E2E_PERF_GL === 'software' || !HAS_DISPLAY);
const GPU_ARGS_OVERRIDE = process.env.EDITOR_E2E_PERF_ARGS?.split(/\s+/).filter(Boolean);
const ARGS = GPU_HEADLESS && GPU_ARGS_OVERRIDE
  ? ['--autoplay-policy=no-user-gesture-required', ...GPU_ARGS_OVERRIDE]
  : GPU_HEADLESS
  ? ['--use-angle=vulkan', '--enable-features=Vulkan,VaapiVideoDecoder,VaapiIgnoreDriverChecks', '--ignore-gpu-blocklist', '--enable-gpu-rasterization', '--autoplay-policy=no-user-gesture-required']
  : SOFTWARE_ONLY
  ? ['--enable-unsafe-swiftshader', '--ignore-gpu-blocklist', '--autoplay-policy=no-user-gesture-required']
  : ['--ignore-gpu-blocklist', '--autoplay-policy=no-user-gesture-required', '--disable-backgrounding-occluded-windows', '--disable-renderer-backgrounding'];

const PLAY_SECONDS = 30;

async function glRenderer(browser: Browser): Promise<string> {
  const context = await browser.newContext();
  try {
    const page = await context.newPage();
    page.on('console', (message) => {
      if (['error', 'warning'].includes(message.type())) console.log(`PERF-03 console.${message.type()} ${message.text().slice(0, 300)}`);
    });
    await page.goto('about:blank');
    return await page.evaluate(() => {
      const gl = document.createElement('canvas').getContext('webgl2');
      const ext = gl?.getExtension('WEBGL_debug_renderer_info');
      return gl && ext ? String(gl.getParameter(ext.UNMASKED_RENDERER_WEBGL)) : 'no webgl2';
    });
  } finally {
    await context.close();
  }
}

test('PERF-03 preview frame budget over 30 s on the stacked 9-track fixture', async ({ baseURL, seed, api, freshTimeline }, testInfo) => {
  test.setTimeout(180_000);
  const stacked = await stackedNineTrackTimeline(freshTimeline, api, seed);
  const browser = await chromium.launch({ args: ARGS, headless: SOFTWARE_ONLY || GPU_HEADLESS, executablePath: GPU_HEADLESS ? GPU_CHROME : undefined });
  try {
    const renderer = await glRenderer(browser);
    const softwareRenderer = /swiftshader|llvmpipe|softpipe|software/i.test(renderer);
    testInfo.annotations.push({ type: 'perf-gl', description: `${softwareRenderer ? 'software' : 'gpu'} (${SOFTWARE_ONLY || GPU_HEADLESS ? 'headless' : 'headed'}): ${renderer}` });
    const context = await browser.newContext({
      ...devices['Desktop Chrome'],
      viewport: { width: 1440, height: 900 },
      deviceScaleFactor: 1,
      baseURL: baseURL!,
      storageState: storageStatePath(baseURL!),
      ignoreHTTPSErrors: ignoreHTTPSErrorsFor(baseURL!),
    });
    await pinEditorShell(context, 'full');
    const page = await context.newPage();
    await page.addInitScript(() => {
      try {
        if (localStorage.getItem('reelbolt:editor:preview-quality') === null) localStorage.setItem('reelbolt:editor:preview-quality', 'half');
      } catch {
        return;
      }
    });
    const loadBefore = os.loadavg()[0]!;
    await page.goto(`/app/editor/${seed.projectId}/timeline/${stacked.timelineId}?perf=1`);
    await expect(page.getByTestId('editor-workspace')).toBeVisible({ timeout: 45_000 });
    await expect(page.getByTestId('session-kind')).toHaveText('Live preview', { timeout: 45_000 });
    await page.waitForTimeout(6000);

    const loop = page.getByRole('button', { name: 'Loop', exact: true });
    if ((await loop.getAttribute('aria-pressed')) !== 'true') await loop.click();
    await page.getByTestId('transport-play').click();
    await page.waitForTimeout(PLAY_SECONDS * 1000);
    await page.getByTestId('transport-play').click();

    const report = await page.evaluate(() => {
      const perf = (window as unknown as { __rbPreviewPerf?: { report?: () => unknown } }).__rbPreviewPerf;
      if (!perf || typeof perf.report !== 'function') throw new Error('preview perf collector missing: window.__rbPreviewPerf.report() is not available');
      return perf.report() as Record<string, unknown>;
    });
    const file = `/tmp/rb-preview-perf-${Date.now()}.json`;
    fs.writeFileSync(file, JSON.stringify(report, null, 2));
    testInfo.annotations.push({ type: 'perf-report', description: file });
    console.log(`PERF-03 gl=${softwareRenderer ? 'software' : 'gpu'} renderer=${renderer} report=${file}`);
    console.log(`PERF-03 ${JSON.stringify(report)}`);
    const loadAfter = os.loadavg()[0]!;
    testInfo.annotations.push({ type: 'perf-load', description: `loadavg1 before=${loadBefore.toFixed(2)} after=${loadAfter.toFixed(2)} cpus=${os.cpus().length}` });
    console.log(`PERF-03 load before=${loadBefore.toFixed(2)} after=${loadAfter.toFixed(2)}`);
    const measured = report.frames as { activeLayersAvg: number; drawnLayersAvg: number; uploadsPerFrame: number; drawCallsPerFrame: number; achievedFps: number };
    testInfo.annotations.push({
      type: 'perf-frames',
      description: `renderer=${renderer} active=${measured.activeLayersAvg} drawn=${measured.drawnLayersAvg} uploads/frame=${measured.uploadsPerFrame} drawCalls/frame=${measured.drawCallsPerFrame} fps=${measured.achievedFps}`,
    });

    const frames = report.frames as { presented: number; samples: unknown[]; activeLayersAvg: number; drawnLayersAvg: number; uploadsPerFrame: number; drawCallsPerFrame: number };
    const stages = report.stages as Record<string, { n: number }>;
    const decode = report.decode as { videoDecoder: boolean; path: string };
    expect(frames.presented, 'presented frames recorded by the collector').toBeGreaterThan(100);
    expect(frames.samples.length).toBeGreaterThan(0);
    expect(frames.activeLayersAvg, 'V1-V3 pictures + caption + title are active').toBeGreaterThanOrEqual(4);
    expect(report.context, 'the compositor context stayed live').toBe('live');
    expect(frames.drawnLayersAvg, 'the opaque cover hides the lower pictures').toBeLessThanOrEqual(3.5);
    expect(frames.drawnLayersAvg, 'the cover picture, caption and title draw').toBeGreaterThanOrEqual(2.5);
    expect(frames.uploadsPerFrame, 'the decoded layers are uploaded').toBeGreaterThanOrEqual(0.2);
    expect(frames.drawCallsPerFrame, 'something is drawn every frame').toBeGreaterThanOrEqual(1);
    expect(frames.uploadsPerFrame, 'at most one upload per drawn layer per frame').toBeLessThanOrEqual(frames.drawnLayersAvg);
    expect(frames.drawCallsPerFrame, 'draw calls follow drawn layers').toBeLessThanOrEqual(frames.drawnLayersAvg + 1);
    expect(stages.composite?.n ?? 0, 'compositor draw stage samples').toBeGreaterThan(0);
    expect(stages.scheduler?.n ?? 0, 'scheduler stage samples').toBeGreaterThan(0);
    expect(decode.videoDecoder).toBe(true);
    expect(['worker', 'main']).toContain(decode.path);
    await context.close();
  } finally {
    await browser.close();
  }
});
