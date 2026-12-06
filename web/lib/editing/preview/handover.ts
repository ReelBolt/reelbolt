import type { MediaClip } from '../types';
import { sourceFrameFor } from './scheduler';

/** A hard cut hands the outgoing source to the incoming clip when the incoming one starts within this many seconds of where the outgoing one ends. */
export const HANDOVER_MAX_GAP_SEC = 3;

/**
 * For two clips on one track that meet at a hard cut (no transition between them), the number of source frames
 * between the last frame the outgoing clip shows and the first frame the incoming one shows (0 = the cut continues
 * the source). null when the cut is not one the outgoing clip's source can serve: other clips, a gap or overlap on
 * the timeline, reverse or hold, a different speed, or a source jump backwards or beyond {@link HANDOVER_MAX_GAP_SEC}.
 */
export function hardCutGapFrames(outgoing: MediaClip, incoming: MediaClip, timelineFps: number): number | null {
  if (outgoing.id === incoming.id || outgoing.recordOut !== incoming.recordIn) return null;
  if (outgoing.reverse === true || incoming.reverse === true || outgoing.hold === true || incoming.hold === true) return null;
  if ((outgoing.playbackRate ?? 1) !== (incoming.playbackRate ?? 1)) return null;
  const gap = sourceFrameFor(incoming, incoming.recordIn) - (sourceFrameFor(outgoing, outgoing.recordOut - 1) + 1);
  if (gap < 0 || gap > HANDOVER_MAX_GAP_SEC * timelineFps) return null;
  return gap;
}
