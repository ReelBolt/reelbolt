import { expect, test } from '../../../fixtures/editor-v2';
import type { EditorPage } from '../../../fixtures/editor-v2/editor-page';
import { stackedNineTrackTimeline } from '../../../fixtures/editor-v2/nine-tracks-stacked';
import { runOn } from '../../../fixtures/editor-v2/rows';
import { rgbAt } from '../20-timeline-tracks/canvas-pixels';

/**
 * T-005: an opaque full-frame picture hides the layers below it (they are not decoded, uploaded or
 * drawn), and a click/tap on a transparent overlay pixel selects the picture underneath.
 *
 * The perf numbers are read from the T-003 debug collector (`?perf=1`); the threshold is only that
 * the drop happened, not a speed target.
 */

async function openWithPerf(ed: EditorPage): Promise<void> {
  await ed.page.goto(`${ed.url}?perf=1`);
  await expect(ed.page.getByTestId('editor-workspace')).toBeVisible({ timeout: 45_000 });
  await expect(ed.testId('program-canvas')).toBeVisible({ timeout: 45_000 });
  await expect(ed.page.getByTestId('session-kind')).toHaveText('Live preview', { timeout: 45_000 });
}

type Box = { x: number; y: number; width: number; height: number };

async function pickBox(ed: EditorPage): Promise<Box> {
  const box = await ed.page.getByTestId('viewer-pick-layer').boundingBox();
  if (!box) throw new Error('viewer-pick-layer is not on screen');
  return box;
}

async function tapDocPoint(ed: EditorPage, box: Box, width: number, height: number, docX: number, docY: number): Promise<void> {
  await ed.tapAt(box.x + (docX / width) * box.width, box.y + (docY / height) * box.height);
}

async function selectedId(ed: EditorPage): Promise<string | null> {
  if (ed.isPhone) await ed.openInspector();
  const id = await ed.testId('inspector-panel').locator('[data-item-id]').first().getAttribute('data-item-id', { timeout: 5_000 }).catch(() => null);
  if (ed.isPhone) await ed.tap(ed.testId('dock-edit'));
  return id;
}

test.describe('T-005 occlusion culling', () => {
  test('layers drawn per frame drops while the picture stays identical', async ({ seed, api, freshTimeline, openEditor }) => {
    runOn('desktop');
    test.setTimeout(180_000);
    const stacked = await stackedNineTrackTimeline(freshTimeline, api, seed);
    const ed = await openEditor(stacked.timelineId);
    await openWithPerf(ed);
    await ed.page.waitForTimeout(4_000);

    const loop = ed.page.getByRole('button', { name: 'Loop', exact: true });
    if ((await loop.getAttribute('aria-pressed')) !== 'true') await loop.click();
    await ed.tap(ed.page.getByTestId('transport-play'));
    type Perf = { frames: { activeLayersAvg: number; samples: { activeLayers: number; drawnLayers: number }[] }; gl?: { renderer: string | null; software: boolean | null } };
    const readPerf = (): Promise<Perf> => ed.page.evaluate(() => {
      const perf = (window as unknown as { __rbPreviewPerf?: { report?: () => unknown } }).__rbPreviewPerf;
      if (!perf || typeof perf.report !== 'function') throw new Error('preview perf collector missing');
      return perf.report() as Perf;
    });
    await expect.poll(async () => (await readPerf()).frames.samples.length, { message: 'the live preview presented frames', timeout: 60_000 }).toBeGreaterThanOrEqual(4);

    await expect.poll(async () => {
      const { samples } = (await readPerf()).frames;
      return samples.some((s) => s.activeLayers >= 5 && s.activeLayers - s.drawnLayers >= 2 && s.drawnLayers <= 3);
    }, { message: 'a presented frame draws only the cover picture, caption and title of the five active layers', timeout: 60_000, intervals: [500] }).toBe(true);
    const report = await readPerf();
    console.log(`T-005 ${JSON.stringify(report)}`);
    expect(report.frames.activeLayersAvg, 'the five-layer stack is active').toBeGreaterThanOrEqual(4.5);

    await ed.tap(ed.page.getByTestId('transport-play'));
    await ed.seek(60);
    await ed.page.waitForTimeout(800);
    const canvas = await ed.viewer.boundingBox();
    if (!canvas) throw new Error('program canvas has no box');
    const doc = (await ed.serverTimeline()).document;
    const centre = { x: canvas.x + canvas.width / 2, y: canvas.y + canvas.height / 2 };
    const edge = { x: canvas.x + canvas.width * 0.1, y: canvas.y + canvas.height * 0.5 };

    const centreBefore = await rgbAt(ed.page, centre.x, centre.y);
    const edgeBefore = await rgbAt(ed.page, edge.x, edge.y);
    await ed.tap(ed.testId(`track-enable-${stacked.pictureTrackIds[2]}`));
    await ed.seek(60);
    await ed.page.waitForTimeout(1000);
    const centreAfter = await rgbAt(ed.page, centre.x, centre.y);
    const edgeAfter = await rgbAt(ed.page, edge.x, edge.y);
    await ed.tap(ed.testId(`track-enable-${stacked.pictureTrackIds[2]}`));
    expect(centreAfter, 'picture identical at the centre with the cover track off').toEqual(centreBefore);
    expect(edgeAfter, 'picture identical at the edge with the cover track off').toEqual(edgeBefore);
    expect(doc.settings.width).toBeGreaterThan(0);
  });
});

test.describe('T-005 click-through on transparency', () => {
  test('a visible overlay pixel selects the overlay; a transparent pixel of the title box selects the picture below', async ({ seed, api, freshTimeline, openEditor }) => {
    runOn('desktop', 'pixel7');
    test.setTimeout(180_000);
    const stacked = await stackedNineTrackTimeline(freshTimeline, api, seed);
    const ed = await openEditor(stacked.timelineId);
    await expect(ed.page.getByTestId('session-kind')).toHaveText('Live preview', { timeout: 45_000 });
    await ed.page.waitForTimeout(3_000);
    await ed.seek(60);
    await ed.page.waitForTimeout(600);

    const doc = (await ed.serverTimeline()).document;
    const width = doc.settings.width;
    const height = doc.settings.height;
    const pictures = new Set<string>(stacked.pictureItemIds);
    const overlays = new Set<string>([stacked.captionItemId, stacked.titleItemId]);
    const hint = ed.testId('viewer-xform-hint-dismiss');
    if (await hint.isVisible().catch(() => false)) await ed.tap(hint);

    const box = await pickBox(ed);
    await tapDocPoint(ed, box, width, height, width / 2, height * 0.9);
    const onOverlay = await selectedId(ed);
    expect(overlays.has(onOverlay ?? ''), `a visible overlay box pixel selects the overlay (got ${onOverlay})`).toBe(true);

    const fontPx = Math.max(8, Math.round((64 / 1080) * height));
    const titleWidth = Math.min(fontPx * 0.55 * 'Stacked overlay'.length, width * 0.9);
    await tapDocPoint(ed, box, width, height, width / 2 - titleWidth / 2 + 3, height / 2);
    const onEmpty = await selectedId(ed);
    expect(pictures.has(onEmpty ?? ''), `the transparent title box falls through to a picture (got ${onEmpty})`).toBe(true);
  });
});
