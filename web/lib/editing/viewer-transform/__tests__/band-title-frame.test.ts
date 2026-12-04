/** @vitest-environment node */
import { describe, expect, it } from 'vitest';
import { bandBoxFor, bandValuesForBox, titleBoxFor, titleFrame } from '../hit-test';
import { applyDraft } from '../draft';
import { bandTitleWithTransform } from '../../engine/band-title';
import { apply } from '../../engine';
import type { EditTimeline, TitleClip } from '../../types';

const band = (extra: Record<string, unknown> = {}): TitleClip =>
  ({ id: 't', type: 'titleClip', name: 'T', recordIn: 0, recordOut: 30, text: 'Hello', band: { x: 0, y: 0.6667, w: 1, h: 0.3333, edge: 'bottom', textHeight: 0.05 }, box: { color: '#000000', opacity: 0.5, padding: 0.02, widthPct: 70, heightPct: 20 }, ...extra }) as unknown as TitleClip;
const canvas = { width: 1920, height: 1080 };

describe('a band title in the viewer', () => {
  it('frames the accent box the render draws, not the text box', () => {
    const f = titleFrame(band(), canvas);
    expect(f.w).toBe(1344);
    expect(f.h).toBe(216);
    expect(f.cx).toBe(960);
    expect(f.cy).toBeCloseTo(1080 - 216 / 2, 0);
  });

  it('a pad ghost moves the frame to that spot of the band', () => {
    const moved = { ...band(), band: { x: 0.1, y: 0.1, w: 0.5, h: 0.3, edge: 'center', textHeight: 0.05 } } as TitleClip;
    const top = titleFrame(moved, canvas, { position: 'topLeft' });
    expect(top.cx - top.w / 2).toBeCloseTo(0 + (0.5 * 1920 - top.w) / 2, 0);
  });

  it('turns box values into frames and back', () => {
    const base = titleFrame(band(), canvas);
    const values = { positionX: 0.1, positionY: -0.2, scale: 1.5, rotation: 0 };
    const box = bandBoxFor(base, values, canvas);
    expect(box.cx).toBeCloseTo(base.cx + 192, 6);
    expect(box.w).toBeCloseTo(base.w * 1.5, 6);
    expect(bandValuesForBox(base, box, values, canvas)).toMatchObject({ positionX: 0.1, positionY: -0.2, scale: 1.5 });
  });
});


const edged = (edge: string): TitleClip => band({ band: { x: 0, y: 0.6, w: 1, h: 0.4, edge, textHeight: 0.05 } });
const ch = (value: number) => ({ value, keys: null });
const bottomOf = (f: { cy: number; h: number }) => f.cy + f.h / 2;

describe('handles and the committed band agree on every edge', () => {
  it.each(['bottom', 'center', 'top'])('the top edge of a %s band dragged up 108 px lands where the handles show it', (edge) => {
    const t = edged(edge);
    const base = titleFrame(t, canvas);
    const values = { positionX: 0, positionY: -54 / 1080, scale: 1, scaleY: 1.5, rotation: 0 };
    const handle = bandBoxFor(base, values, canvas);
    const committed = titleFrame(bandTitleWithTransform(t as never, { positionY: ch(values.positionY), scaleY: ch(1.5) }) as TitleClip, canvas);
    expect(bottomOf(committed)).toBeCloseTo(bottomOf(handle), 0);
    expect(committed.cy - committed.h / 2).toBeCloseTo(handle.cy - handle.h / 2, 0);
  });

  it('a pure move follows the handles for every edge', () => {
    for (const edge of ['bottom', 'center', 'top']) {
      const t = { ...edged(edge), band: { x: 0.1, y: 0.2, w: 0.5, h: 0.4, edge, textHeight: 0.05 } } as TitleClip;
      const base = titleFrame(t, canvas);
      const handle = bandBoxFor(base, { positionX: 0.1, positionY: 0.1, scale: 1, rotation: 0 }, canvas);
      const committed = titleFrame(bandTitleWithTransform(t as never, { positionX: ch(0.1), positionY: ch(0.1) }) as TitleClip, canvas);
      expect(committed.cx).toBeCloseTo(handle.cx, 0);
      expect(committed.cy).toBeCloseTo(handle.cy, 0);
    }
  });
});

describe('the live drag preview', () => {
  const doc = (t: TitleClip): EditTimeline => ({ tracks: [{ id: 'v', kind: 'video', items: [t] }] }) as unknown as EditTimeline;

  it('draws the band title moved, not a transformed plain title', () => {
    const t = { ...edged('center'), band: { x: 0.1, y: 0.1, w: 0.5, h: 0.3, edge: 'center', textHeight: 0.05 } } as TitleClip;
    const drafted = applyDraft(doc(t), { itemId: 't', values: { positionX: 0.1, positionY: 0.3, scale: 1, rotation: 0 } }, 0).tracks[0].items[0] as unknown as { band: { x: number; y: number }; transform?: unknown };
    expect(drafted.band).toMatchObject({ x: 0.2, y: 0.4 });
    expect(drafted.transform).toBeUndefined();
  });
});

describe('a band title converted to a plain title does not jump', () => {
  const full = (extra: Record<string, unknown>) =>
    ({ schemaVersion: 2, id: 'd', projectId: 'p', name: 'T', markers: [], settings: { width: 1920, height: 1080, rate: { num: 30, den: 1 }, sampleRate: 48000, pixelAspect: { num: 1, den: 1 }, aspectPolicy: 'fit', startTimecodeFrames: 0 },
      tracks: [{ id: 'v', kind: 'video', name: 'V', color: null, height: 64, locked: false, enabled: true, mute: false, solo: false, busId: null, items: [{ ...band(extra) }] }] }) as unknown as EditTimeline;

  it('a rotation keeps the centre within a few pixels and the text height', () => {
    const before = full({ id: 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee02' });
    const was = titleFrame(before.tracks[0].items[0] as TitleClip, canvas);
    const after = apply(before, { type: 'setProperty', itemId: 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee02', key: 'transform', value: { rotation: ch(10) } } as never).doc.tracks[0].items[0] as unknown as TitleClip & { fontSize: number; transform: { positionX: { value: number }; positionY: { value: number } } };
    expect(after.fontSize).toBe(54);
    const base = titleFrame(after, canvas);
    const placed = titleBoxFor(base, { positionX: after.transform.positionX.value, positionY: after.transform.positionY.value, scale: 1, rotation: 10 }, canvas);
    expect(Math.abs(placed.cx - was.cx)).toBeLessThan(4);
    expect(Math.abs(placed.cy - was.cy)).toBeLessThan(4);
    expect(Math.round(0.05 * 1080)).toBe(after.fontSize);
  });

  it('a template lands on the nearest pad cell at the same size', () => {
    const before = full({ id: 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee02' });
    const after = apply(before, { type: 'setProperty', itemId: 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee02', key: 'template', value: 'boxed' } as never).doc.tracks[0].items[0] as unknown as TitleClip & { fontSize: number };
    expect(after.position).toBe('bottomCenter');
    expect(after.fontSize).toBe(54);
  });
});
