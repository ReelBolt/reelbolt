/**
 * The frame the render tick presents for a clock reading.
 *
 * With one render tick per timeline slot (a 60 fps timeline on a display of about 60 Hz) the tick's phase sits near a
 * slot boundary for seconds, and a millisecond of callback jitter flips the floored frame between "same frame" and
 * "frame + 2". The cadence lock turns that pair into two consecutive frames: a frame that would be skipped is presented
 * one slot later when the clock is less than {@link CADENCE_LOCK} of a slot into it, and a frame that would repeat is
 * presented one slot early when the clock is within {@link CADENCE_LOCK} of the next one. It never moves the target by
 * more than one slot, so a real stall of two slots or more is still a counted skip.
 */

export const CADENCE_LOCK = 0.35;

/** The lock applies only while ticks arrive about once per slot; a display much faster or slower than the timeline is left alone. */
export const CADENCE_MIN_TICK_SLOTS = 0.7;
export const CADENCE_MAX_TICK_SLOTS = 1.3;

export interface CadenceInput {
  /** The clock in timeline frames, fractional. */
  clockFrame: number;
  /** The governor's frame step (1 = every frame). */
  step: number;
  /** The frame presented last, or a negative number when none was. */
  last: number;
  /** Time since the previous tick in slots, or null when there was no previous tick. */
  sinceTickSlots: number | null;
}

export function cadenceTarget({ clockFrame, step, last, sinceTickSlots }: CadenceInput): number {
  const raw = Math.floor(clockFrame / step) * step;
  if (last < 0 || sinceTickSlots === null || sinceTickSlots < CADENCE_MIN_TICK_SLOTS || sinceTickSlots > CADENCE_MAX_TICK_SLOTS) return raw;
  const into = (clockFrame - raw) / step;
  if (raw === last + 2 * step && into < CADENCE_LOCK) return last + step;
  if (raw === last && into >= 1 - CADENCE_LOCK) return last + step;
  return raw;
}
