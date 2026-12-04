/**
 * Attaching an item to a published anchor. The write is the engine's own `setProperty` on
 * `intent` (the namespaced catalogue id in `Item.intent.anchorId`) plus a `move` to the anchor's
 * resolved output frame, mirroring the MCP attach and the server's `TimelineAnchorAttachment`
 * reconcile. Nothing here invents an op or a document field.
 */

import type { EditOp } from '../engine';
import type { ItemIntent, EditTimeline, Item, IntentKind, Track } from '../types';
import type { TimelineAnchor, TimelineAnchorOutput } from '../sync/api';

interface Located {
  item: Item;
  track: Track;
}

function locate(doc: EditTimeline, itemId: string): Located | null {
  for (const track of doc.tracks) {
    const item = track.items.find((candidate) => candidate.id === itemId);
    if (item) return { item, track };
  }
  return null;
}

/** The output frame an anchor resolves to on this document, or null when the cut does not place it. */
export function anchorOutputFrame(doc: EditTimeline, anchor: Pick<TimelineAnchor, 'output'>): number | null {
  return anchor.output ? outputFrame(doc, anchor.output) : null;
}

function outputFrame(doc: EditTimeline, output: TimelineAnchorOutput): number {
  const { num, den } = doc.settings.rate;
  const fps = den > 0 ? num / den : 0;
  return Math.round(output.startSec * (fps > 0 ? fps : 30));
}

/** The intent kind the attach writes when the item carries none, matching the MCP tool's kind words. */
export function intentKindFor(item: Item, trackKind: Track['kind']): IntentKind {
  switch (item.type) {
    case 'titleClip':
      return 'title';
    case 'generatorClip':
      return 'flash';
    case 'transition':
      return 'transition';
    case 'mediaClip':
      return trackKind === 'audio' ? 'sfx' : 'note';
    default:
      return 'note';
  }
}

/** The selected items that currently carry a namespaced anchor id. */
export function attachedAnchorIds(doc: EditTimeline, itemIds: readonly string[]): string[] {
  const ids: string[] = [];
  for (const itemId of itemIds) {
    const anchorId = locate(doc, itemId)?.item.intent?.anchorId;
    if (typeof anchorId === 'string' && anchorId.includes(':')) ids.push(anchorId);
  }
  return ids;
}

/**
 * The ops that attach every selected item to one anchor: the namespaced id on `intent`, then the
 * anchor's resolved output frame. A lost anchor (no placement through the cut) is not attachable.
 */
export function attachAnchorOps(doc: EditTimeline, itemIds: readonly string[], anchor: TimelineAnchor): EditOp[] {
  const frame = anchorOutputFrame(doc, anchor);
  if (frame === null) return [];

  const ops: EditOp[] = [];
  for (const itemId of itemIds) {
    const located = locate(doc, itemId);
    if (!located) continue;
    const previous = located.item.intent;
    const intent: ItemIntent = {
      kind: previous?.kind ?? intentKindFor(located.item, located.track.kind),
      ...(previous?.text ? { text: previous.text } : {}),
      anchorId: anchor.id,
    };
    ops.push({ type: 'setProperty', itemId, key: 'intent', value: intent });
    if (frame !== located.item.recordIn) {
      ops.push({ type: 'move', itemId, toTrackId: located.track.id, toRecordIn: frame });
    }
  }
  return ops;
}

/**
 * The ops that detach every selected item from its anchor. The item keeps its frame and its
 * intent kind; an intent that carried nothing but the anchor is removed.
 */
export function detachAnchorOps(doc: EditTimeline, itemIds: readonly string[]): EditOp[] {
  const ops: EditOp[] = [];
  for (const itemId of itemIds) {
    const intent = locate(doc, itemId)?.item.intent;
    if (!intent || intent.anchorId === undefined || intent.anchorId === null) continue;
    const remaining = intent.text ? { kind: intent.kind, text: intent.text } : undefined;
    ops.push({ type: 'setProperty', itemId, key: 'intent', value: remaining });
  }
  return ops;
}
