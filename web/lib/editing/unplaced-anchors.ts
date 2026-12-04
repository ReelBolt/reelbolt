import type { UnplacedAnchor } from './sync/api';

/**
 * The anchor families the catalogue names, as the id's own prefix (`word:{mediaKey}:{localId}`,
 * `marker:{guid}`, ...). These are the words the editor shows in place of the raw kind.
 */
export type AnchorFamily =
  | 'event'
  | 'shot'
  | 'speech'
  | 'word'
  | 'beat'
  | 'downbeat'
  | 'silence'
  | 'gap'
  | 'subject'
  | 'insert'
  | 'region'
  | 'section'
  | 'marker';

const FAMILIES: ReadonlySet<string> = new Set<AnchorFamily>([
  'event', 'shot', 'speech', 'word', 'beat', 'downbeat', 'silence', 'gap', 'subject', 'insert', 'region', 'section', 'marker',
]);

/** The family a namespaced anchor id names, or null for an id that carries none (an engine id, junk). */
export function anchorFamilyOf(anchorId: string): AnchorFamily | null {
  const at = anchorId.indexOf(':');
  if (at <= 0) return null;
  const kind = anchorId.slice(0, at).toLowerCase();
  return FAMILIES.has(kind) ? (kind as AnchorFamily) : null;
}

/** The read's list, by the item it belongs to. The one lookup the timeline and the inspector share. */
export function unplacedAnchorsByItem(
  anchors: readonly UnplacedAnchor[] | null | undefined,
): ReadonlyMap<string, UnplacedAnchor> {
  const byItem = new Map<string, UnplacedAnchor>();
  for (const anchor of anchors ?? []) byItem.set(anchor.itemId, anchor);
  return byItem;
}

/** The unplaced flag for one item, from the read; undefined when it is placed (or the server did not say). */
export function unplacedAnchorFor(
  anchors: readonly UnplacedAnchor[] | null | undefined,
  itemId: string,
): UnplacedAnchor | undefined {
  return unplacedAnchorsByItem(anchors).get(itemId);
}
