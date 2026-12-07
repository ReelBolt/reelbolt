/** @vitest-environment node */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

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

function sample(timestamp: number, frames: number, fail = false) {
  return {
    timestamp,
    sampleRate: 48000,
    numberOfChannels: 2,
    numberOfFrames: frames,
    closed: 0,
    copyTo(dest: Float32Array, options: { planeIndex: number }) {
      if (fail) throw new Error('convert');
      dest.fill(options.planeIndex + 1);
    },
    close() {
      this.closed += 1;
    },
  };
}

function context(): AudioContext {
  return {
    createBuffer: (channels: number, length: number, sampleRate: number) => {
      const planes = Array.from({ length: channels }, () => new Float32Array(length));
      return {
        length,
        sampleRate,
        numberOfChannels: channels,
        duration: length / sampleRate,
        getChannelData: (c: number) => planes[c]!,
        copyToChannel: (source: Float32Array, c: number) => planes[c]!.set(source),
      };
    },
  } as unknown as AudioContext;
}

beforeEach(() => {
  state.disposed = 0;
  vi.stubGlobal('AudioDecoder', class {});
});
afterEach(() => vi.unstubAllGlobals());

describe('decodeSpanWithDemuxer in a worker', () => {
  it('asks a worker for the span, rebuilds the buffer from the transferred planes and ends the worker', async () => {
    const posted: unknown[] = [];
    let terminated = 0;
    vi.stubGlobal(
      'Worker',
      class {
        onmessage: ((e: { data: unknown }) => void) | null = null;
        onerror: (() => void) | null = null;
        onmessageerror: (() => void) | null = null;
        constructor() {
          queueMicrotask(() => this.onmessage?.({ data: { ready: true } }));
        }
        postMessage(message: unknown) {
          posted.push(message);
          queueMicrotask(() =>
            this.onmessage?.({ data: { type: 'audioSpan', pcm: { channels: [new Float32Array([0.5, 0.25]), new Float32Array([1, 1])], sampleRate: 48000, originSec: 9.4, bytes: 77 } } }),
          );
        }
        terminate() {
          terminated += 1;
        }
      },
    );
    const { decodeSpanWithDemuxer } = await import('../audio-span');
    const out = await decodeSpanWithDemuxer('/a.mp4', { startSec: 9.5, endSec: 13.5 }, context());
    expect(posted).toEqual([{ type: 'audioSpan', url: '/a.mp4', startSec: 9.5, endSec: 13.5 }]);
    expect(out?.originSec).toBe(9.4);
    expect(out?.bytes).toBe(77);
    expect(Array.from(out!.buffer.getChannelData(0))).toEqual([0.5, 0.25]);
    expect(terminated).toBe(1);
    expect(state.disposed).toBe(0);
  });
  it('is null when the worker fails, and still ends it', async () => {
    let terminated = 0;
    vi.stubGlobal(
      'Worker',
      class {
        onmessage: unknown = null;
        onerror: (() => void) | null = null;
        onmessageerror: unknown = null;
        constructor() {
          queueMicrotask(() => this.onerror?.());
        }
        postMessage() {}
        terminate() {
          terminated += 1;
        }
      },
    );
    const { decodeSpanWithDemuxer } = await import('../audio-span');
    expect(await decodeSpanWithDemuxer('/a.mp4', { startSec: 0, endSec: 1 }, context())).toBeNull();
    expect(terminated).toBe(1);
  });
});

describe('decodeSpanWithDemuxer limits', () => {
  it('gives up on a worker that never answers, so the caller falls back', async () => {
    vi.useFakeTimers();
    let terminated = 0;
    vi.stubGlobal(
      'Worker',
      class {
        onmessage: unknown = null;
        onerror: unknown = null;
        onmessageerror: unknown = null;
        postMessage() {}
        terminate() {
          terminated += 1;
        }
      },
    );
    try {
      const { decodeSpanWithDemuxer, SPAN_WORKER_TIMEOUT_MS } = await import('../audio-span');
      const pending = decodeSpanWithDemuxer('/a.mp4', { startSec: 0, endSec: 1 }, context());
      await vi.advanceTimersByTimeAsync(SPAN_WORKER_TIMEOUT_MS + 1);
      expect(await pending).toBeNull();
      expect(terminated).toBe(1);
    } finally {
      vi.useRealTimers();
    }
  });
  it('runs at most MAX_SPAN_WORKERS workers at once and starts the next as one ends', async () => {
    const live: Array<{ answer(): void }> = [];
    let spawned = 0;
    vi.stubGlobal(
      'Worker',
      class {
        onmessage: ((e: { data: unknown }) => void) | null = null;
        onerror: unknown = null;
        onmessageerror: unknown = null;
        constructor() {
          spawned += 1;
          queueMicrotask(() => this.onmessage?.({ data: { ready: true } }));
          live.push({ answer: () => this.onmessage?.({ data: { type: 'audioSpan', pcm: { channels: [new Float32Array(2)], sampleRate: 48000, originSec: 0, bytes: 1 } } }) });
        }
        postMessage() {}
        terminate() {}
      },
    );
    const { decodeSpanWithDemuxer, MAX_SPAN_WORKERS } = await import('../audio-span');
    const all = Array.from({ length: MAX_SPAN_WORKERS + 2 }, (_, i) => decodeSpanWithDemuxer(`/${i}.mp4`, { startSec: 0, endSec: 1 }, context()));
    await Promise.resolve();
    await new Promise((r) => setTimeout(r, 0));
    expect(spawned).toBe(MAX_SPAN_WORKERS);
    live[0]!.answer();
    await new Promise((r) => setTimeout(r, 0));
    expect(spawned).toBe(MAX_SPAN_WORKERS + 1);
    while (live.length < all.length) await new Promise((r) => setTimeout(r, 0)), live.slice(0, spawned).forEach((w) => w.answer());
    live.forEach((w) => w.answer());
    expect((await Promise.all(all)).every((r) => r !== null)).toBe(true);
  });
});

describe('decodeSpanWithDemuxer', () => {
  it('concatenates the samples, reports the first timestamp, and closes every sample and the input', async () => {
    const { decodeSpanWithDemuxer } = await import('../audio-span');
    const a = sample(9.4, 100);
    const b = sample(9.5, 50);
    state.samples = [a, b];
    const out = await decodeSpanWithDemuxer('/a.mp4', { startSec: 9.5, endSec: 13.5 }, context());
    expect(out?.originSec).toBe(9.4);
    expect(out?.buffer.length).toBe(150);
    expect(out?.buffer.numberOfChannels).toBe(2);
    expect(out?.buffer.getChannelData(1)[149]).toBe(2);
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
