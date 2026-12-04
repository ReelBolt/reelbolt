/** @vitest-environment node */
import { describe, expect, it } from 'vitest';
import { rasterizeOverlays } from '../overlay-raster';
import type { Item } from '../../types';

function fakeCtx(width: number, height: number) {
  const calls: Array<[string, ...unknown[]]> = [];
  const ctx = {
    canvas: { width, height },
    fillStyle: '' as string,
    strokeStyle: '',
    lineWidth: 1,
    font: '',
    textAlign: 'left' as CanvasTextAlign,
    textBaseline: 'top' as CanvasTextBaseline,
    globalAlpha: 1,
    clearRect: () => {},
    fillRect: (...a: number[]) => calls.push(['fillRect', ...a, ctx.fillStyle, ctx.globalAlpha]),
    strokeRect: () => {},
    fillText: (...a: unknown[]) => calls.push(['fillText', ...a, ctx.font]),
  };
  return { ctx, calls };
}

const bandTitle = (extra: Record<string, unknown> = {}): Item =>
  ({ id: 't', type: 'titleClip', name: 'T', recordIn: 0, recordOut: 30, text: 'Hello', color: '#FFFFFF', band: { x: 0, y: 0.6667, w: 1, h: 0.3333, edge: 'bottom', textHeight: 0.05 }, box: { color: '#112233', opacity: 0.5, padding: 0.02, widthPct: 70, heightPct: 20 }, ...extra }) as unknown as Item;

describe('a band title in the preview', () => {
  it('draws the accent box where the render draws it and the text centred in it', () => {
    const { ctx, calls } = fakeCtx(1920, 1080);
    expect(rasterizeOverlays(ctx, [{ item: bandTitle(), layerIndex: 0 }])).toBe(1);
    expect(calls[0]).toEqual(['fillRect', 288, 864, 1344, 216, '#112233', 0.5]);
    const text = calls.find((c) => c[0] === 'fillText')!;
    expect(text[1]).toBe('Hello');
    expect(text[2]).toBe(960);
    expect(text[5]).toContain('54px');
  });

  it('moves with the band and puts the subtext under the text at 0.7 of the size', () => {
    const { ctx, calls } = fakeCtx(1920, 1080);
    rasterizeOverlays(ctx, [{ item: bandTitle({ subtext: 'Second', band: { x: 0, y: 0, w: 1, h: 0.3333, edge: 'top', textHeight: 0.05 } }), layerIndex: 0 }]);
    expect(calls[0].slice(1, 3)).toEqual([288, 0]);
    const texts = calls.filter((c) => c[0] === 'fillText');
    expect(texts[1][1]).toBe('Second');
    expect(texts[1][5]).toContain('38px');
    expect(texts[1][3] as number).toBeGreaterThan(texts[0][3] as number);
  });
});
