/** @vitest-environment node */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { FakeContext } from './fake-audio-context';

const state = vi.hoisted(() => ({ samples: [] as unknown[], disposed: 0 }));

vi.mock('mediabunny', () => ({
  ALL_FORMATS: [],
  UrlSource: class {
    onread: unknown = null;
  },
  Input: class {
    async getPrimaryAudioTrack() {
      return { canDecode: async () => true };
    }
    dispose() {
      state.disposed += 1;
    }
  },
  AudioSampleSink: class {
    async *samples() {
      for (const s of state.samples) yield s;
    }
  },
}));

const pcm = (frames: number): AudioBuffer =>
  ({ length: frames, sampleRate: 48000, numberOfChannels: 2, duration: frames / 48000, getChannelData: () => new Float32Array(frames) }) as unknown as AudioBuffer;

function sample(timestamp: number, frames: number, fail = false) {
  return {
    timestamp,
    closed: 0,
    toAudioBuffer() {
      if (fail) throw new Error('convert');
      return pcm(frames);
    },
    close() {
      this.closed += 1;
    },
  };
}

function context(): AudioContext {
  const ctx = new FakeContext() as unknown as { createBuffer: (c: number, l: number, r: number) => AudioBuffer };
  ctx.createBuffer = (_c, l) => pcm(l);
  return ctx as unknown as AudioContext;
}

beforeEach(() => {
  state.disposed = 0;
  vi.stubGlobal('AudioDecoder', class {});
});
afterEach(() => vi.unstubAllGlobals());

describe('decodeSpanWithDemuxer', () => {
  it('concatenates the samples, reports the first timestamp, and closes every sample and the input', async () => {
    const { decodeSpanWithDemuxer } = await import('../audio-span');
    const a = sample(9.4, 100);
    const b = sample(9.5, 50);
    state.samples = [a, b];
    const out = await decodeSpanWithDemuxer('/a.mp4', { startSec: 9.5, endSec: 13.5 }, context());
    expect(out?.originSec).toBe(9.4);
    expect(out?.buffer.length).toBe(150);
    expect([a.closed, b.closed]).toEqual([1, 1]);
    expect(state.disposed).toBe(1);
  });
  it('closes the sample whose conversion throws and falls back to null', async () => {
    const { decodeSpanWithDemuxer } = await import('../audio-span');
    const a = sample(9.4, 100);
    const b = sample(9.5, 50, true);
    state.samples = [a, b];
    expect(await decodeSpanWithDemuxer('/a.mp4', { startSec: 9.5, endSec: 13.5 }, context())).toBeNull();
    expect([a.closed, b.closed]).toEqual([1, 1]);
    expect(state.disposed).toBe(1);
  });
  it('is null when the span holds no samples', async () => {
    const { decodeSpanWithDemuxer } = await import('../audio-span');
    state.samples = [];
    expect(await decodeSpanWithDemuxer('/a.mp4', { startSec: 0, endSec: 1 }, context())).toBeNull();
  });
});
