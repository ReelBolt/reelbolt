/** @vitest-environment node */
/** C2: the TS flattener shifts generator opacity keys and insert plate quads by the compound clip's offset, as the C# TimelineFlattener does (paired test: EditTimelineParityFieldsTests.The_flattener_shifts_keys_by_the_compound_offset). */
import { describe, expect, it } from 'vitest';
import { doc, track, TRACKS } from '../../__tests__/fixtures';
import { flattenTimeline } from '../flatten';
import type { GeneratorClip, InsertClip, QuadCorners } from '../../types';

const pt = (x: number, y: number) => ({ x, y });
const quad: QuadCorners = { topLeft: pt(0.1, 0.1), topRight: pt(0.9, 0.1), bottomRight: pt(0.9, 0.9), bottomLeft: pt(0.1, 0.9) };

describe('flatten shifts the C2 keyed fields', () => {
  it('moves generator opacity keys and plate quad keys by the compound offset', () => {
    const generator: GeneratorClip = { id: 'g', type: 'generatorClip', name: 'flash', recordIn: 0, recordOut: 20, generatorType: 'flash', opacity: { value: 1, keys: [{ frame: 0, value: 1, interp: 'linear' }, { frame: 8, value: 0, interp: 'linear' }] } };
    const insert: InsertClip = { id: 'i', type: 'insertClip', name: 'ins', recordIn: 20, recordOut: 40, plates: [{ quad: { value: quad, keys: [{ frame: 20, value: quad, interp: 'linear' }, { frame: 25, value: quad, interp: 'linear' }] } }] };
    const d = {
      ...doc([track(TRACKS.v1, 'video', [{ id: 'cc', type: 'compoundClip', name: 'Nest', recordIn: 100, recordOut: 140, sequenceId: 'q', sourceIn: 0, enabled: true }])]),
      sequences: [{ id: 'q', name: 'Q', tracks: [track('qt', 'video', [generator, insert])] }],
    };
    const items = flattenTimeline(d).tracks.flatMap((t) => t.items);
    const g = items.find((i) => i.type === 'generatorClip') as GeneratorClip;
    const ins = items.find((i) => i.type === 'insertClip') as InsertClip;
    expect(g.opacity?.keys?.map((k) => k.frame)).toEqual([100, 108]);
    expect(ins.plates?.[0].quad?.keys?.map((k) => k.frame)).toEqual([120, 125]);
  });
});
