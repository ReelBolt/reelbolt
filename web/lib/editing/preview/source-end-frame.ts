/** The source's last frame count from its container duration; undefined when the duration is unknown or not positive. */
export function endFrameFromDuration(durationSec: number | null | undefined, fps: number): number | undefined {
  if (durationSec === null || durationSec === undefined || !Number.isFinite(durationSec) || durationSec <= 0) return undefined;
  return Math.round(durationSec * fps);
}
