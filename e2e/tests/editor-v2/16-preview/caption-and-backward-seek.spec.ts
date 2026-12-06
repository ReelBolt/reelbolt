import { test, expect, type EditorPage } from '../../../fixtures/editor-v2/lane-a-test';
import { PAIR, clipsTimeline } from '../../../fixtures/editor-v2/lane-a';
import { distance, GRID_H, GRID_W, sampleElement, type Grid } from '../../../fixtures/editor-v2/pixels';
import { runOn } from '../../../fixtures/editor-v2/rows';

/**
 * T-004 preview correctness: a caption is drawn on every due frame (and only there), and a backward
 * seek always resolves to a picture instead of a hole that never retries.
 */

test.use({ serviceWorkers: 'block' });

const CAPTION_IN = 30;
const CAPTION_OUT = 60;

const railLuma = (grid: Grid): number => {
  let sum = 0;
  let n = 0;
  for (let y = 14; y < GRID_H; y += 1) {
    for (let x = 4; x < GRID_W - 4; x += 1) {
      const i = (y * GRID_W + x) * 3;
      sum += 0.2126 * grid[i] + 0.7152 * grid[i + 1] + 0.0722 * grid[i + 2];
      n += 1;
    }
  }
  return sum / n;
};

async function openLive(ed: EditorPage): Promise<void> {
  await expect(ed.page.getByTestId('program-viewer')).toHaveAttribute('data-session-kind', 'live', { timeout: 30_000 });
}

async function seekAndSettle(ed: EditorPage, frame: number): Promise<void> {
  await ed.seek(frame);
  await ed.page.waitForTimeout(300);
}

interface PresentedFrame {
  frame: number;
  count: number;
  repeats: number;
}

async function presentedNow(ed: EditorPage): Promise<PresentedFrame> {
  const data = await ed.viewer.evaluate((el) => {
    const canvas = el as HTMLCanvasElement;
    return { frame: canvas.dataset.presentedFrame, count: canvas.dataset.presentedCount, repeats: canvas.dataset.presentedRepeats };
  });
  return { frame: Number(data.frame ?? -1), count: Number(data.count ?? 0), repeats: Number(data.repeats ?? -1) };
}

async function seekToFreshFrame(ed: EditorPage, frame: number, afterCount: number): Promise<void> {
  await ed.seek(frame);
  await expect
    .poll(
      async () => {
        const now = await presentedNow(ed);
        const notice = await ed.page.getByTestId('preview-notice').count();
        return now.count > afterCount && now.frame === frame && now.repeats === 0 && notice === 0;
      },
      { message: `a NEW frame ${frame} was presented, not a repeat and not a hole`, timeout: 10_000, intervals: [100, 250] },
    )
    .toBe(true);
}

test('R04 a caption is drawn on every due frame over a static picture and absent outside its window', async ({ freshTimeline, openEditor, api, seed }) => {
  runOn('desktop', 'pixel7');
  test.setTimeout(180_000);
  const timeline = await clipsTimeline(freshTimeline, api, seed, PAIR, {
    mutate: (doc) => {
      const v = doc.tracks.find((t) => t.kind === 'video')!;
      v.items = [];
      doc.tracks.push({
        ...structuredClone(v),
        id: crypto.randomUUID(),
        name: 'White plate',
        items: [{ id: crypto.randomUUID(), name: 'white', type: 'generatorClip', recordIn: 0, recordOut: 120, generatorType: 'color', generatorConfig: { color: '#ffffff' }, enabled: true }] as never,
      });
      doc.tracks.push({
        ...structuredClone(v),
        id: crypto.randomUUID(),
        name: 'Captions',
        items: [{ id: crypto.randomUUID(), name: 'c', type: 'caption', recordIn: CAPTION_IN, recordOut: CAPTION_OUT, text: 'Caption on every due frame', language: 'en', enabled: true }] as never,
      });
    },
  });
  const ed = await openEditor(timeline);
  await openLive(ed);

  const outside = [18, 25, 28, 62, 70];
  const inside = [CAPTION_IN, 34, 42, 50, 57, CAPTION_OUT - 1];
  const outsideLuma: number[] = [];
  for (const frame of outside) {
    await seekAndSettle(ed, frame);
    const luma = railLuma(await sampleElement(ed.page, ed.viewer));
    expect(luma, `no caption at frame ${frame}: the white plate is clean`).toBeGreaterThan(230);
    outsideLuma.push(luma);
  }
  const clean = outsideLuma.reduce((a, b) => a + b, 0) / outsideLuma.length;
  for (const frame of inside) {
    await seekAndSettle(ed, frame);
    const luma = railLuma(await sampleElement(ed.page, ed.viewer));
    expect(luma, `the caption is drawn at frame ${frame} (rail ${luma.toFixed(1)} vs clean ${clean.toFixed(1)})`).toBeLessThan(clean - 20);
  }
});

test('R04 a backward seek always resolves to a picture, never "no picture"', async ({ freshTimeline, openEditor, api, seed }) => {
  runOn('desktop', 'pixel7');
  test.setTimeout(240_000);
  const ed = await openEditor(await clipsTimeline(freshTimeline, api, seed, PAIR));
  await openLive(ed);

  const referenceFrames = [90, 45, 12, 1, 0];
  const references = new Map<number, Grid>();
  let count = (await presentedNow(ed)).count;
  for (const frame of referenceFrames) {
    await seekToFreshFrame(ed, frame, count);
    count = (await presentedNow(ed)).count;
    references.set(frame, await sampleElement(ed.page, ed.viewer));
  }
  expect(distance(references.get(0)!, references.get(90)!), 'the sampled frame content differs between the two clips').toBeGreaterThan(20);

  const backward = [90, 45, 12, 1, 0, 45, 12, 90, 1, 45];
  for (const frame of backward) {
    await seekToFreshFrame(ed, frame, count);
    count = (await presentedNow(ed)).count;
    const picture = await sampleElement(ed.page, ed.viewer);
    expect(distance(references.get(frame)!, picture), `frame ${frame} shows its own picture, not a repeat of the previous position`).toBeLessThan(12);
    await expect(ed.page.getByTestId('preview-notice'), `no hole stays over frame ${frame}`).toHaveCount(0);
  }
});
