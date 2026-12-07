/** @vitest-environment node */
import { describe, expect, it } from 'vitest';
import { cadenceTarget } from '../cadence';

interface Run {
  targets: number[];
  skips: number;
}

function simulate(options: { fps: number; displayHz: number; jitterMs: number; seconds: number; stallAtTick?: { tick: number; slots: number }; locked: boolean }): Run {
  const slotMs = 1000 / options.fps;
  const intervalMs = 1000 / options.displayHz;
  let seed = 12345;
  const jitter = () => {
    seed = (seed * 1664525 + 1013904223) % 4294967296;
    return (seed / 4294967296 - 0.5) * 2 * options.jitterMs;
  };
  const targets: number[] = [];
  let last = -1;
  let previousTick: number | null = null;
  let skips = 0;
  const ticks = Math.floor((options.seconds * 1000) / intervalMs);
  let stallMs = 0;
  for (let k = 1; k <= ticks; k += 1) {
    if (options.stallAtTick && options.stallAtTick.tick === k) stallMs = options.stallAtTick.slots * slotMs;
    const at = k * intervalMs + stallMs + jitter();
    const clockFrame = at / slotMs;
    const sinceTickSlots = previousTick === null ? null : (at - previousTick) / slotMs;
    previousTick = at;
    const target = options.locked ? cadenceTarget({ clockFrame, step: 1, last, sinceTickSlots }) : Math.floor(clockFrame);
    if (last >= 0 && target !== last) skips += Math.max(0, Math.abs(target - last) - 1);
    if (target !== last) {
      targets.push(target);
      last = target;
    }
  }
  return { targets, skips };
}

describe('cadence lock', () => {
  const sixty = { fps: 60, displayHz: 60.02, jitterMs: 1, seconds: 20 };

  it('without the lock a 60 fps timeline at 60 Hz skips slots from phase alone', () => {
    expect(simulate({ ...sixty, locked: false }).skips).toBeGreaterThan(0);
  });

  it('with the lock a 60 fps timeline at 60.02 Hz presents every slot once and skips none', () => {
    const run = simulate({ ...sixty, locked: true });
    expect(run.skips).toBe(0);
    for (let i = 1; i < run.targets.length; i += 1) expect(run.targets[i]! - run.targets[i - 1]!).toBe(1);
  });

  it('with the lock a display slightly slower than the timeline stays free of phase skips over a short run', () => {
    expect(simulate({ ...sixty, displayHz: 59.99, seconds: 5, locked: true }).skips).toBe(0);
  });

  it('still counts a real stall of several slots as skipped slots', () => {
    const stalled = simulate({ ...sixty, stallAtTick: { tick: 200, slots: 4.5 }, locked: true });
    expect(stalled.skips).toBeGreaterThanOrEqual(3);
    expect(stalled.skips).toBeLessThanOrEqual(5);
  });

  it('moves the target by at most one slot', () => {
    const base = { step: 1, last: 10, sinceTickSlots: 1 };
    expect(cadenceTarget({ ...base, clockFrame: 12.1 })).toBe(11);
    expect(cadenceTarget({ ...base, clockFrame: 12.4 })).toBe(12);
    expect(cadenceTarget({ ...base, clockFrame: 13.1 })).toBe(13);
    expect(cadenceTarget({ ...base, clockFrame: 10.9 })).toBe(11);
    expect(cadenceTarget({ ...base, clockFrame: 10.5 })).toBe(10);
  });

  it('leaves a 30 fps timeline at 60 Hz alone (two ticks per slot)', () => {
    const base = { step: 1, last: 10 };
    expect(cadenceTarget({ ...base, clockFrame: 10.7, sinceTickSlots: 0.5 })).toBe(10);
    expect(cadenceTarget({ ...base, clockFrame: 12.1, sinceTickSlots: 0.5 })).toBe(12);
  });

  it('does nothing before a frame has been presented or a tick measured', () => {
    expect(cadenceTarget({ clockFrame: 5.2, step: 1, last: -1, sinceTickSlots: null })).toBe(5);
    expect(cadenceTarget({ clockFrame: 12.1, step: 1, last: 10, sinceTickSlots: null })).toBe(12);
  });

  it('works in units of the governor step', () => {
    expect(cadenceTarget({ clockFrame: 14.2, step: 2, last: 10, sinceTickSlots: 1 })).toBe(12);
    expect(cadenceTarget({ clockFrame: 14.9, step: 2, last: 10, sinceTickSlots: 1 })).toBe(14);
  });
});
