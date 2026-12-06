/** @vitest-environment node */
import { describe, expect, it } from 'vitest';
import { DecoderPool, type DecodedFrame, type FrameSource } from '../decoder-pool';
import { hardCutGapFrames } from '../handover';
import { media } from '../../__tests__/fixtures';

const settle = async () => {
  for (let i = 0; i < 6; i += 1) await Promise.resolve();
};

interface Fake {
  source: FrameSource;
  requested: number[];
  closed: number[];
  disposed: () => boolean;
  holdAll: () => void;
  release: () => void;
}

function fakeSource(tag = 'S'): Fake {
  const requested: number[] = [];
  const closed: number[] = [];
  let disposed = false;
  let held = false;
  const waiting: Array<() => void> = [];
  const source: FrameSource = {
    getFrame(sourceFrame) {
      requested.push(sourceFrame);
      const frame: DecodedFrame = { sourceFrame, image: { tag: `${tag}${sourceFrame}` } as unknown as CanvasImageSource, close: () => closed.push(sourceFrame) };
      if (!held) return Promise.resolve(frame);
      return new Promise((resolve) => waiting.push(() => resolve(frame)));
    },
    dispose: () => {
      disposed = true;
    },
  };
  return {
    source,
    requested,
    closed,
    disposed: () => disposed,
    holdAll: () => {
      held = true;
    },
    release: () => {
      held = false;
      for (const done of waiting.splice(0)) done();
    },
  };
}

describe('a hard cut hands the outgoing source to the incoming lane', () => {
  it('keeps the source open, moves the frames from the cut on and closes the earlier ones', async () => {
    const fake = fakeSource();
    let opens = 0;
    const pool = new DecoderPool(async () => {
      opens += 1;
      return fake.source;
    });
    const outgoing = (await pool.lane('out', 'k'))!;
    outgoing.prefetch(90);
    await settle();
    expect(outgoing.peek(95)).not.toBeNull();
    const incoming = pool.handover('out', 'in', 'k', 95)!;
    expect(incoming).not.toBeNull();
    expect(opens).toBe(1);
    expect(fake.disposed()).toBe(false);
    expect(incoming.peek(95)).not.toBeNull();
    expect(incoming.peek(90)).toBeNull();
    expect(outgoing.peek(95), 'a moved frame is in one lane only').toBeNull();
    expect(fake.closed).toContain(90);
    expect(fake.closed).not.toContain(95);
    expect(pool.ready('out', 'k')).toBeNull();
    expect(pool.ready('in', 'k')).toBe(incoming);
  });

  it('forwards a request still in flight at the cut to the incoming lane', async () => {
    const fake = fakeSource();
    const pool = new DecoderPool(async () => fake.source);
    const outgoing = (await pool.lane('out', 'k'))!;
    fake.holdAll();
    outgoing.prefetch(100);
    const incoming = pool.handover('out', 'in', 'k', 100)!;
    expect(incoming.peek(100)).toBeNull();
    fake.release();
    await settle();
    expect(incoming.peek(100)).not.toBeNull();
    expect(outgoing.peek(100)).toBeNull();
  });

  it('hands a request still in flight through two hard cuts in a row, to the last lane, open and with nothing left in flight', async () => {
    const fake = fakeSource();
    const pool = new DecoderPool(async () => fake.source);
    const first = (await pool.lane('a', 'k'))!;
    fake.holdAll();
    first.prefetch(100);
    const second = pool.handover('a', 'b', 'k', 100)!;
    const third = pool.handover('b', 'c', 'k', 100)!;
    fake.release();
    await settle();
    expect(third.peek(100)).not.toBeNull();
    expect(fake.closed).not.toContain(100);
    expect(third.gauges().inFlight).toBe(0);
    expect(second.peek(100)).toBeNull();
    expect(first.peek(100)).toBeNull();
    expect(await third.fetch(100)).not.toBeNull();
  });

  it('does not dispose the source when the finished outgoing lane goes away, and does when the incoming one does', async () => {
    const fake = fakeSource();
    const pool = new DecoderPool(async () => fake.source);
    await pool.lane('out', 'k');
    pool.handover('out', 'in', 'k', 0);
    pool.retainOnly(new Set(['in']));
    expect(fake.disposed()).toBe(false);
    pool.dispose();
    expect(fake.disposed()).toBe(true);
  });

  it('does nothing without an open outgoing lane for the same asset, or when the incoming layer already has a lane', async () => {
    const pool = new DecoderPool(async () => fakeSource().source);
    await pool.lane('out', 'k');
    expect(pool.handover('missing', 'in', 'k', 0)).toBeNull();
    expect(pool.handover('out', 'in', 'other', 0)).toBeNull();
    await pool.lane('in', 'k');
    expect(pool.handover('out', 'in', 'k', 0)).toBeNull();
  });
});

describe('lanes never show another lane\'s picture', () => {
  it('two layers on the same asset keep separate lanes, sources and frames', async () => {
    const sources = [fakeSource('A'), fakeSource('B')];
    let opens = 0;
    const pool = new DecoderPool(async () => sources[opens++]!.source);
    const first = (await pool.lane('layer1', 'k'))!;
    const second = (await pool.lane('layer2', 'k'))!;
    expect(first).not.toBe(second);
    first.prefetch(5);
    await settle();
    expect(first.peek(5)).not.toBeNull();
    expect(second.peek(5)).toBeNull();
    expect(sources[1]!.requested).toEqual([]);
  });

  it('a lane handed a clip of another asset opens that asset, never the outgoing source', async () => {
    const sources = [fakeSource('A'), fakeSource('B')];
    let opens = 0;
    const pool = new DecoderPool(async () => sources[opens++]!.source);
    await pool.lane('out', 'a');
    expect(pool.handover('out', 'in', 'b', 0)).toBeNull();
    const lane = (await pool.lane('in', 'b'))!;
    lane.prefetch(0);
    await settle();
    expect((lane.peek(0)!.image as unknown as { tag: string }).tag).toBe('B0');
  });
});

describe('hardCutGapFrames', () => {
  const clip = (id: string, recordIn: number, recordOut: number, sourceIn: number, over = {}) => media(id, recordIn, recordOut, sourceIn, over);

  it('is 0 when the cut continues the source', () => {
    expect(hardCutGapFrames(clip('a', 0, 60, 0), clip('b', 60, 120, 60), 30)).toBe(0);
  });

  it('counts the source frames skipped by a jump forward and refuses a jump back or a long one', () => {
    expect(hardCutGapFrames(clip('a', 0, 60, 0), clip('b', 60, 120, 70), 30)).toBe(10);
    expect(hardCutGapFrames(clip('a', 0, 60, 100), clip('b', 60, 120, 50), 30)).toBeNull();
    expect(hardCutGapFrames(clip('a', 0, 60, 0), clip('b', 60, 120, 60 + 3 * 30 + 1), 30)).toBeNull();
  });

  it('refuses clips that do not meet, reverse, hold or change speed', () => {
    expect(hardCutGapFrames(clip('a', 0, 60, 0), clip('b', 61, 120, 61), 30)).toBeNull();
    expect(hardCutGapFrames(clip('a', 0, 60, 0, { reverse: true }), clip('b', 60, 120, 60), 30)).toBeNull();
    expect(hardCutGapFrames(clip('a', 0, 60, 0), clip('b', 60, 120, 60, { hold: true }), 30)).toBeNull();
    expect(hardCutGapFrames(clip('a', 0, 60, 0), clip('b', 60, 120, 60, { playbackRate: 2 }), 30)).toBeNull();
  });
});

