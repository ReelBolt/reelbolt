import { test, expect } from '../../../fixtures/editor-v2/lane-a-test';
import { runOn } from '../../../fixtures/editor-v2/rows';
import { RULER_HEIGHT, MARKER_LANE_HEIGHT } from '../../../fixtures/editor-v2/editor-page';
import { describeRect } from './canvas-pixels';

/**
 * T-002: a still has no probe and no filmstrip, but its length is the span the editor gave it — not a
 * probe question — so the clip must never say "Durata non verificata", and it must draw its own
 * picture. The canvas is the only place that text and picture land, so the spec records the timeline
 * canvas's `fillText` calls and samples the clip body's pixels. The phone clip strip paints through
 * the same `paintClipContent`, so the same assertions run there.
 */

const UNCHECKED = /Durata non verificata|Length not checked/;
const STILL = 'still.png';

type DrawnText = [text: string, x: number, y: number];

declare global {
  interface Window {
    __timelineText?: DrawnText[];
  }
}

test.describe('T-002 stills on the timeline', () => {
  test.use({ serviceWorkers: 'block' });

  test('the seeded still clip draws its picture and never says "Durata non verificata"', async ({ freshTimeline, openEditor, page }) => {
    runOn('desktop', 'pixel7', 'iphone14webkit');
    await page.addInitScript(() => {
      const log: DrawnText[] = (window.__timelineText = []);
      const proto = CanvasRenderingContext2D.prototype;
      const fillText = proto.fillText;
      const clearRect = proto.clearRect;
      const onTimeline = (ctx: CanvasRenderingContext2D) => (ctx.canvas.getAttribute('data-testid') ?? '') === 'timeline-canvas';
      proto.fillText = function (this: CanvasRenderingContext2D, text: string, x: number, y: number, maxWidth?: number) {
        if (onTimeline(this)) log.push([String(text), x, y]);
        return fillText.call(this, text, x, y, maxWidth);
      };
      proto.clearRect = function (this: CanvasRenderingContext2D, x: number, y: number, w: number, h: number) {
        if (onTimeline(this) && x === 0 && y === 0) log.length = 0;
        return clearRect.call(this, x, y, w, h);
      };
    });

    const ed = await openEditor(await freshTimeline('seeded'));
    const doc = (await ed.serverTimeline()).document;
    const trackIndex = doc.tracks.findIndex((t) => t.kind === 'video');
    const still = doc.tracks[trackIndex].items.find((i) => i.name === STILL);
    expect(still, `${STILL} is on the seeded video track`).toBeTruthy();

    if (ed.isPhone) {
      await ed.seek(Math.round((still!.recordIn + still!.recordOut) / 2));
      await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur());
    }
    const ppf = Number((await ed.canvas.getAttribute('data-ppf')) ?? 2);

    /** Left edge of the still clip in canvas CSS px, read from the rightmost "V" badge (the still is the last video clip). */
    const stillLeft = async (): Promise<number> => {
      const texts = (await page.evaluate(() => window.__timelineText ?? [])) as DrawnText[];
      const badges = texts.filter(([t]) => t === 'V').map(([, x]) => x);
      expect(badges.length, 'video clips are painted with their "V" badge').toBeGreaterThan(0);
      return Math.max(...badges) - 11;
    };

    const bodyRect = async () => {
      const cv = await ed.canvasBox();
      let top = cv.y + RULER_HEIGHT + MARKER_LANE_HEIGHT;
      for (let i = 0; i < trackIndex; i += 1) top += Math.max(56, Number(doc.tracks[i].height ?? 56));
      const x0 = await stillLeft();
      return { x: cv.x + x0 + 30, y: top + 4 + 18 + 6, width: 120, height: 30 };
    };
    const coloursNow = async () => (await describeRect(page, await bodyRect())).colours;
    await expect.poll(coloursNow, { timeout: 90_000, message: 'the still draws its original picture inside the clip body' }).toBeGreaterThan(20);

    const x0 = await stillLeft();
    const width = (still!.recordOut - still!.recordIn) * ppf;
    const texts = (await page.evaluate(() => window.__timelineText ?? [])) as DrawnText[];
    const note = texts.find(([t, x]) => UNCHECKED.test(t) && x >= x0 - 5 && x <= x0 + width + 5);
    expect(note, 'a still has no probe question: no "Durata non verificata" on its clip').toBeUndefined();
  });
});
