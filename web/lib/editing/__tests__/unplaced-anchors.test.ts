import { describe, expect, it } from 'vitest';
import { anchorFamilyOf, unplacedAnchorFor, unplacedAnchorsByItem } from '../unplaced-anchors';
import type { UnplacedAnchor } from '../sync/api';
import { standardDoc } from './fixtures';

const read: UnplacedAnchor[] = [
  { itemId: 'c1', anchorId: 'word:0123456789abcdef:w7', reason: 'anchor_cut_away' },
  { itemId: 'c2', anchorId: 'marker:2f9a1b6c-4d3e-4a2b-8c1d-0e5f6a7b8c9d', reason: 'anchor_cut_away' },
];

describe('unplaced anchors from the read', () => {
  it('flags exactly the items the read names, and nothing when the read names none', () => {
    const byItem = unplacedAnchorsByItem(read);
    expect([...byItem.keys()]).toEqual(['c1', 'c2']);
    expect(unplacedAnchorFor(read, 'c1')?.anchorId).toBe('word:0123456789abcdef:w7');
    expect(unplacedAnchorFor(read, 'c3')).toBeUndefined();
    expect(unplacedAnchorsByItem([]).size).toBe(0);
    expect(unplacedAnchorsByItem(undefined).size).toBe(0);
  });

  it('names the anchor family in words from the id prefix', () => {
    expect(anchorFamilyOf('word:0123456789abcdef:w7')).toBe('word');
    expect(anchorFamilyOf('speech:0123456789abcdef:s1')).toBe('speech');
    expect(anchorFamilyOf('shot:0123456789abcdef:sh2')).toBe('shot');
    expect(anchorFamilyOf('marker:2f9a1b6c-4d3e-4a2b-8c1d-0e5f6a7b8c9d')).toBe('marker');
    expect(anchorFamilyOf('beat:0123456789abcdef:b3')).toBe('beat');
    expect(anchorFamilyOf('e1')).toBeNull();
  });

  it('never moves the item: deriving the flag leaves every frame where it was', () => {
    const doc = standardDoc();
    const before = doc.tracks.flatMap((t) => t.items.map((i) => [i.id, i.recordIn, i.recordOut] as const));
    unplacedAnchorsByItem(read);
    unplacedAnchorFor(read, 'c1');
    const after = doc.tracks.flatMap((t) => t.items.map((i) => [i.id, i.recordIn, i.recordOut] as const));
    expect(after).toEqual(before);
  });
});
