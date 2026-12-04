/** @vitest-environment node */
/** C2: a ripple (closing a gap) moves a flash generator's opacity keys and an insert's plate quad keys with their clips, like gain and quad keys. */
import { describe, expect, it } from 'vitest';
import { apply } from '../apply';
import { doc, title, track, TRACKS } from '../../__tests__/fixtures';
import type { GeneratorClip, InsertClip, QuadCorners } from '../../types';

const pt = (x: number, y: number) => ({ x, y });
const quad: QuadCorners = { topLeft: pt(0.1, 0.1), topRight: pt(0.9, 0.1), bottomRight: pt(0.9, 0.9), bottomLeft: pt(0.1, 0.9) };

describe('ripple shifts the C2 keyed fields', () => {
  it('moves generator opacity keys and plate quad keys by the closed gap', () => {
    const generator: GeneratorClip = { id: 'g', type: 'generatorClip', name: 'flash', recordIn: 100, recordOut: 120, generatorType: 'flash', opacity: { value: 1, keys: [{ frame: 100, value: 1, interp: 'linear' }, { frame: 108, value: 0, interp: 'linear' }] } };
    const insert: InsertClip = { id: 'i', type: 'insertClip', name: 'ins', recordIn: 120, recordOut: 160, plates: [{ quad: { value: quad, keys: [{ frame: 120, value: quad, interp: 'linear' }, { frame: 125, value: quad, interp: 'linear' }] } }] };
    const d = doc([track(TRACKS.v1, 'video', [title('t', 0, 50), generator, insert])]);
    const next = apply(d, { type: 'closeGaps', trackId: TRACKS.v1 }).doc;
    const g = next.tracks[0].items.find((i) => i.id === 'g') as GeneratorClip;
    const ins = next.tracks[0].items.find((i) => i.id === 'i') as InsertClip;
    expect(g.recordIn).toBe(50);
    expect(g.opacity?.keys?.map((k) => k.frame)).toEqual([50, 58]);
    expect(ins.plates?.[0].quad?.keys?.map((k) => k.frame)).toEqual([70, 75]);
  });
});
