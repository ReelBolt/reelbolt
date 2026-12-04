import { describe, expect, it } from 'vitest';
import { applyBatch, applyAll } from '../../engine';
import { standardDoc } from '../../__tests__/fixtures';
import type { TimelineAnchor } from '../../sync/api';
import { anchorOutputFrame, attachAnchorOps, attachedAnchorIds, detachAnchorOps, intentKindFor } from '../attach';

function anchorAt(outputStartSec: number | null): TimelineAnchor {
  return {
    id: 'event:0123456789abcdef:e1',
    kind: 'event',
    label: 'Hook',
    source: { mediaRef: 'file:one', startSec: 0, endSec: 2 },
    output: outputStartSec === null ? null : { startSec: outputStartSec, endSec: outputStartSec + 1 },
  };
}

const item = (doc: ReturnType<typeof standardDoc>, id: string) =>
  doc.tracks.flatMap((track) => track.items).find((candidate) => candidate.id === id)!;

describe('anchors: attach ops', () => {
  it('writes the namespaced id on intent and the resolved output frame', () => {
    const doc = standardDoc();
    const ops = attachAnchorOps(doc, ['t1'], anchorAt(3));
    expect(ops).toHaveLength(2);
    expect(ops[0]).toEqual({
      type: 'setProperty',
      itemId: 't1',
      key: 'intent',
      value: { kind: 'title', anchorId: 'event:0123456789abcdef:e1' },
    });
    expect(ops[1]).toEqual({ type: 'move', itemId: 't1', toTrackId: 'track-v2', toRecordIn: 90 });

    const result = applyBatch(doc, ops).doc;
    expect(item(result, 't1').intent?.anchorId).toBe('event:0123456789abcdef:e1');
    expect([item(result, 't1').recordIn, item(result, 't1').recordOut]).toEqual([90, 150]);
  });

  it('keeps a namespaced id through a save and reload', () => {
    const attached = applyBatch(standardDoc(), attachAnchorOps(standardDoc(), ['t1'], anchorAt(3))).doc;
    const reloaded = JSON.parse(JSON.stringify(attached)) as ReturnType<typeof standardDoc>;
    expect(item(reloaded, 't1').intent?.anchorId).toBe('event:0123456789abcdef:e1');
    expect(item(reloaded, 't1').recordIn).toBe(90);
  });

  it('does not move an item already at the resolved frame', () => {
    const ops = attachAnchorOps(standardDoc(), ['c1'], anchorAt(0));
    expect(ops).toHaveLength(1);
    expect(ops[0].type).toBe('setProperty');
  });

  it('detaches in one undo step that restores the anchor', () => {
    const attached = applyBatch(standardDoc(), attachAnchorOps(standardDoc(), ['t1'], anchorAt(3))).doc;
    expect(attachedAnchorIds(attached, ['t1'])).toEqual(['event:0123456789abcdef:e1']);

    const detached = applyBatch(attached, detachAnchorOps(attached, ['t1']));
    expect(detached.inverses).toHaveLength(1);
    expect(item(detached.doc, 't1').intent?.anchorId).toBeUndefined();

    const restored = applyAll(detached.doc, detached.inverses.flat(), { inverse: true });
    expect(item(restored, 't1').intent?.anchorId).toBe('event:0123456789abcdef:e1');
  });

  it('cannot attach an anchor the cut does not place, and resolves no frame for it', () => {
    expect(anchorOutputFrame(standardDoc(), anchorAt(null))).toBeNull();
    expect(attachAnchorOps(standardDoc(), ['t1'], anchorAt(null))).toEqual([]);
  });

  it('derives the intent kind from the item when it carries none', () => {
    const doc = standardDoc();
    expect(intentKindFor(item(doc, 't1'), 'video')).toBe('title');
    expect(intentKindFor(item(doc, 'c1'), 'video')).toBe('note');
    expect(intentKindFor(item(doc, 'a1'), 'audio')).toBe('sfx');
  });

  it('leaves an item with no anchor untouched when there is nothing to detach', () => {
    expect(detachAnchorOps(standardDoc(), ['c1'])).toEqual([]);
  });
});
