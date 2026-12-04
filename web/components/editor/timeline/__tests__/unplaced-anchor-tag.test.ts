/** @vitest-environment node */
/** T-010a: a clip whose attached anchor was cut away wears a warning tag and never moves. */

import { describe, expect, it } from 'vitest';
import { doc, media, track } from '@/lib/editing/__tests__/fixtures';
import type { UnplacedAnchor } from '@/lib/editing/sync/api';
import { unplacedAnchorsByItem } from '@/lib/editing/unplaced-anchors';
import { DARK_THEME, paintTimeline, type PaintContext, type PaintUi, type Viewport } from '../paint';
import { CLIP_FALLBACK, withClipColors } from '../editorTheme';

const theme = withClipColors(DARK_THEME, CLIP_FALLBACK.dark);

function paint(read: UnplacedAnchor[] | undefined) {
  const texts: string[] = [];
  const fills: Array<{ x: number; y: number; w: number; h: number; fill: string }> = [];
  const ctx: Record<string, unknown> & { fillStyle: string } = {
    canvas: { width: 800, height: 300 },
    save: () => {}, restore: () => {}, setTransform: () => {}, clearRect: () => {}, strokeRect: () => {},
    fillText: (s: string) => { texts.push(s); },
    beginPath: () => {}, moveTo: () => {}, lineTo: () => {}, stroke: () => {}, rect: () => {}, clip: () => {},
    fillStyle: '', strokeStyle: '', lineWidth: 1, font: '', textAlign: 'left', textBaseline: 'top', globalAlpha: 1,
    fillRect: (x: number, y: number, w: number, h: number) => { fills.push({ x, y, w, h, fill: ctx.fillStyle }); },
  };
  const byItem = unplacedAnchorsByItem(read);
  const ui: PaintUi = {
    playheadFrame: 0, selection: new Set(), inFrame: null, outFrame: null, rationaleFrames: [], parityOf: () => 'faithful',
    trackFlags: (t) => ({ locked: t.locked, enabled: t.enabled, mute: t.mute, solo: t.solo, collapsed: false }),
    unplacedOf: (itemId) => byItem.get(itemId),
  };
  const d = doc([track('v', 'video', [media('wide', 0, 100, 0), media('narrow', 120, 130, 0)])]);
  const before = d.tracks.flatMap((t) => t.items.map((i) => [i.id, i.recordIn, i.recordOut] as const));
  const viewport: Viewport = { width: 800, height: 300, scrollFrame: 0, pixelsPerFrame: 4, devicePixelRatio: 1 };
  paintTimeline(ctx as unknown as PaintContext, d, viewport, ui, theme);
  const after = d.tracks.flatMap((t) => t.items.map((i) => [i.id, i.recordIn, i.recordOut] as const));
  return { texts, fills, before, after };
}

const read: UnplacedAnchor[] = [{ itemId: 'wide', anchorId: 'word:0123456789abcdef:w7', reason: 'anchor_cut_away' }];
const tags = (fills: ReturnType<typeof paint>['fills']) => fills.filter((f) => f.h === 14 && f.fill === theme.approximate);

describe('unplaced clip tag', () => {
  it('draws the tag only for the item the read flagged', () => {
    const { texts } = paint(read);
    expect(texts).toContain('Unplaced');
    expect(paint(undefined).texts).not.toContain('Unplaced');
    expect(paint([]).texts).not.toContain('Unplaced');
  });

  it('a flagged clip too narrow for the word keeps a small amber mark', () => {
    const narrowRead: UnplacedAnchor[] = [{ itemId: 'narrow', anchorId: 'shot:0123456789abcdef:s1', reason: 'anchor_cut_away' }];
    const { texts, fills } = paint(narrowRead);
    expect(texts).not.toContain('Unplaced');
    expect(fills.some((f) => f.w === 6 && f.h === 6 && f.fill === theme.approximate)).toBe(true);
  });

  it('painting the tag never moves the clip', () => {
    const { before, after } = paint(read);
    expect(after).toEqual(before);
    expect(tags(paint(read).fills)).toHaveLength(1);
  });
});
