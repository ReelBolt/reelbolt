/** @vitest-environment node */
import { describe, expect, it } from 'vitest';
import { DecoderPool, MAX_WANTED_PARKED, type DecodedFrame, type FrameSource } from '../decoder-pool';
import { PREWARM_BASE_SEC, PREWARM_MAX_SEC, prewarmHorizonSec, prewarmSamplesSec, wantedWindowFrames } from '../prewarm-plan';

describe('prewarm horizon', () => {
  it('is the base for an unknown or quick open and 1.5 times a slow one, capped', () => {
    expect(prewarmHorizonSec(null)).toBe(PREWARM_BASE_SEC);
    expect(prewarmHorizonSec(300)).toBe(PREWARM_BASE_SEC);
    expect(prewarmHorizonSec(3100)).toBeCloseTo(4.65, 5);
    expect(prewarmHorizonSec(60_000)).toBe(PREWARM_MAX_SEC);
  });

  it('samples the fixed points, then fine steps out to the horizon', () => {
    expect(prewarmSamplesSec(1.2)).toEqual([0.4, 0.8, 1.2]);
    const long = prewarmSamplesSec(3);
    expect(long.slice(0, 3)).toEqual([0.4, 0.8, 1.2]);
    expect(long[long.length - 1]).toBe(3);
    for (let i = 1; i < long.length; i += 1) expect(long[i]! - long[i - 1]!).toBeLessThanOrEqual(0.61);
  });
});

function source(): FrameSource {
  return {
    getFrame: (sourceFrame) => Promise.resolve({ sourceFrame, image: {} as CanvasImageSource, close: () => undefined } as DecodedFrame),
    dispose: () => undefined,
  };
}

describe('the pool measures opens and keeps wanted idle sources', () => {
  it('records how long each asset took to open on its own clock', async () => {
    let clock = 0;
    const pool = new DecoderPool(async (key) => {
      clock += key === 'slow' ? 2000 : 40;
      return source();
    }, undefined, { now: () => clock });
    expect(pool.openCostMs('slow')).toBeNull();
    await pool.lane('a', 'slow');
    await pool.lane('b', 'fast');
    expect(pool.openCostMs('slow')).toBe(2000);
    expect(pool.openCostMs('fast')).toBe(40);
    expect(pool.slowestOpenMs()).toBe(2000);
  });

  it('keeps an idle source the next seconds of the timeline use past the count and time limits, and drops the rest', async () => {
    let clock = 0;
    const disposed: string[] = [];
    const pool = new DecoderPool(async (key) => ({ ...source(), dispose: () => disposed.push(key) }), undefined, { now: () => clock, parkedLanes: 1, parkMs: 1000 });
    pool.setWantedAssets(new Set(['w1', 'w2', 'w3']));
    for (const [layer, key] of [['l1', 'w1'], ['l2', 'w2'], ['l3', 'w3'], ['l4', 'x1'], ['l5', 'x2']] as const) await pool.lane(layer, key);
    pool.retainOnly(new Set());
    expect(disposed.sort()).toEqual(['x1']);
    clock = 60_000;
    pool.retainOnly(new Set());
    expect(disposed.sort()).toEqual(['x1', 'x2']);
    const again = await pool.lane('n1', 'w1');
    expect(again).not.toBeNull();
    expect(pool.openCostMs('w1')).toBe(0);
  });
});

describe('the wanted window', () => {
  it('reaches 30 seconds ahead of the playhead: a clip at 29 s is in it, one at 31 s is not', () => {
    const [from, until] = wantedWindowFrames(100, 30);
    expect(from).toBe(100);
    expect(from + 29 * 30).toBeLessThan(until);
    expect(from + 31 * 30).toBeGreaterThan(until);
  });
});

describe('the most idle wanted sources kept open', () => {
  it('keeps at most the cap, dropping the oldest', async () => {
    let clock = 0;
    const disposed: string[] = [];
    const pool = new DecoderPool(async (key) => ({ ...source(), dispose: () => disposed.push(key) }), undefined, { now: () => clock, parkedLanes: 1, parkMs: 1000 });
    const keys = Array.from({ length: MAX_WANTED_PARKED + 3 }, (_, i) => `w${i}`);
    pool.setWantedAssets(new Set(keys));
    for (const [i, key] of keys.entries()) {
      clock += 1;
      await pool.lane(`l${i}`, key);
    }
    pool.retainOnly(new Set());
    expect(disposed.sort()).toEqual(keys.slice(0, 3).sort());
  });
});
