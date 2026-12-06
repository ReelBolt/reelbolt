/** A source is opened at least this long before its clip comes on screen. */
export const PREWARM_BASE_SEC = 1.2;
/** The longest look-ahead: a source that took longer than this to open still starts no earlier. */
export const PREWARM_MAX_SEC = 6;
/** Idle sources stay open when the timeline uses them within this window. */
export const WANTED_WINDOW_SEC = 30;
const COST_MARGIN = 1.5;
const FINE_STEP_SEC = 0.6;

/** How far ahead of its clip a source is opened: 1.5 times what its last open took, never less than {@link PREWARM_BASE_SEC}. */
export function prewarmHorizonSec(openMs: number | null): number {
  if (openMs === null || !Number.isFinite(openMs)) return PREWARM_BASE_SEC;
  return Math.min(PREWARM_MAX_SEC, Math.max(PREWARM_BASE_SEC, (openMs * COST_MARGIN) / 1000));
}

/** The look-ahead points the planner samples, up to `maxSec`: the fixed ones, then every 0.6 s out to the longest. */
export function prewarmSamplesSec(maxSec: number): number[] {
  const samples = [0.4, 0.8, PREWARM_BASE_SEC];
  for (let at = PREWARM_BASE_SEC + FINE_STEP_SEC; at < maxSec - 1e-9; at += FINE_STEP_SEC) samples.push(Number(at.toFixed(3)));
  if (maxSec > PREWARM_BASE_SEC + 1e-9) samples.push(maxSec);
  return samples;
}

/** The frames from `target` that the timeline is looked at for assets to keep open. */
export function wantedWindowFrames(target: number, fps: number): [number, number] {
  return [target, target + Math.round(WANTED_WINDOW_SEC * fps)];
}
