/** @vitest-environment node */
import { describe, expect, it } from 'vitest';
import { DEFAULT_POOL_CONFIG, DecoderPool, type DecodedFrame, type FrameSource } from '../decoder-pool';

const settle = async () => {
  for (let i = 0; i < 8; i += 1) await Promise.resolve();
};

function recordingSource() {
  const requested: number[] = [];
  const closed: number[] = [];
  const source: FrameSource = {
    getFrame(sourceFrame) {
      requested.push(sourceFrame);
      const frame: DecodedFrame = { sourceFrame, image: {} as unknown as CanvasImageSource, close: () => closed.push(sourceFrame) };
      return Promise.resolve(frame);
    },
    dispose: () => undefined,
  };
  return { source, requested, closed };
}

describe('a lane that jumps back (a loop restart) keeps its full look-ahead', () => {
  it('drops the frames of the old position instead of leaving the ceiling to them', async () => {
    const fake = recordingSource();
    const pool = new DecoderPool(async () => fake.source);
    const lane = (await pool.lane('a', 'k'))!;
    lane.prefetch(300);
    await settle();
    for (let i = 0; i <= DEFAULT_POOL_CONFIG.lookAheadFrames; i += 1) expect(lane.has(300 + i)).toBe(true);
    fake.requested.length = 0;

    lane.prefetch(0);
    await settle();

    const ahead = Array.from({ length: DEFAULT_POOL_CONFIG.lookAheadFrames + 1 }, (_, i) => i);
    expect(fake.requested.sort((a, b) => a - b)).toEqual(ahead);
    for (const frame of ahead) expect(lane.has(frame)).toBe(true);
    expect(fake.closed.some((frame) => frame >= 300)).toBe(true);
  });

  it('keeps the frames of the window ahead when playback moves on', async () => {
    const fake = recordingSource();
    const pool = new DecoderPool(async () => fake.source);
    const lane = (await pool.lane('a', 'k'))!;
    lane.prefetch(100);
    await settle();
    lane.prefetch(104);
    await settle();
    expect(fake.closed.every((frame) => frame < 103)).toBe(true);
    for (let frame = 103; frame <= 116; frame += 1) expect(lane.has(frame)).toBe(true);
  });
});
