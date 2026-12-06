/** @vitest-environment jsdom */

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { classifyDrop, createPreviewPerfCollector, poolConfigOverride, scriptOrigin, PERF_STAGES } from '../perf-collector';
import { DecoderPool, DEFAULT_POOL_CONFIG, type DecodedFrame, type FrameSource } from '../decoder-pool';

const env = globalThis as unknown as { __rbPreviewPerf?: unknown; location?: { search?: string } };

beforeEach(() => {
  delete env.__rbPreviewPerf;
  Object.defineProperty(env, 'location', { value: { search: '?perf=1' }, configurable: true, writable: true });
});

afterEach(() => {
  delete env.__rbPreviewPerf;
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe('collector report shape', () => {
  it('reports every new field empty before anything is recorded', () => {
    const report = createPreviewPerfCollector().report()!;
    expect(report.drops.byCause).toEqual({ phase: 0, mainThread: 0, other: 0, repeat: 0 });
    expect(report.clock).toEqual({ timelineFps: null, rafHz: 0, rafGapP95Ms: 0, rafGapMaxMs: 0 });
    expect(report.longFrames).toEqual({ count: 0, totalBlockingMs: 0, top: [] });
    expect(report.decode.opens).toEqual([]);
    expect(report.decode.lateFrames).toEqual({ count: 0, p50Ms: 0, p95Ms: 0 });
    expect(report.decode.lanes).toEqual({ samples: 0, bufferedAvg: 0, inFlightAvg: 0, oldestInFlightMsP95: 0, evictedUndisplayed: 0 });
    expect(report.seeks).toEqual([]);
    expect(report.audio).toEqual({ buffers: 0, secondsDecoded: 0, bytesFetched: 0, clockResyncs: 0, fullFile: 0 });
    expect(report.resizes).toEqual({ count: 0, msP95: 0 });
    expect(PERF_STAGES).toContain('overlaySignature');
    expect(report.stages.overlaySignature.n).toBe(0);
  });

  it('counts drops by cause and derives the display rate from the animation-frame gaps', () => {
    const perf = createPreviewPerfCollector();
    perf.setTimelineFps(30);
    perf.recordDrops('phase', 2);
    perf.recordDrops('mainThread', 1);
    perf.recordDrops('other', 3);
    perf.recordDrops('repeat', 4);
    perf.recordDrops('phase', 0);
    for (const gap of [16.6, 16.7, 16.6, 50]) perf.recordRafGap(gap);
    const report = perf.report()!;
    expect(report.drops.byCause).toEqual({ phase: 2, mainThread: 1, other: 3, repeat: 4 });
    expect(report.clock.timelineFps).toBe(30);
    expect(report.clock.rafHz).toBeCloseTo(1000 / 16.6, 1);
    expect(report.clock.rafGapP95Ms).toBe(50);
    expect(report.clock.rafGapMaxMs).toBe(50);
  });

  it('summarises late frames, lane gauges, seeks, audio and resizes', () => {
    const perf = createPreviewPerfCollector();
    for (const ms of [10, 20, 30, 40]) perf.recordLateFrame(ms);
    perf.recordLanes([
      { buffered: 10, inFlight: 2, oldestInFlightMs: 5, evictedUndisplayed: 1 },
      { buffered: 20, inFlight: 4, oldestInFlightMs: 90, evictedUndisplayed: 3 },
    ]);
    perf.recordSeek({ kind: 'loop', stallMs: 300, prerollMs: 750, timedOut: true });
    perf.recordAudioBuffer({ seconds: 12.5, bytes: 1000 });
    perf.recordAudioBuffer({ seconds: 2.5, bytes: 500 });
    perf.recordClockResync();
    perf.recordAudioFullFile();
    perf.recordResize(4);
    perf.recordResize(9);
    perf.recordOpen({ assetKind: 'original', openMs: 120, firstFrameMs: null, reused: false, workerBooted: true, restarts: 0 });
    const report = perf.report()!;
    expect(report.decode.lateFrames).toEqual({ count: 4, p50Ms: 20, p95Ms: 40 });
    expect(report.decode.lanes).toEqual({ samples: 2, bufferedAvg: 15, inFlightAvg: 3, oldestInFlightMsP95: 90, evictedUndisplayed: 3 });
    expect(report.seeks).toEqual([{ kind: 'loop', stallMs: 300, prerollMs: 750, timedOut: true }]);
    expect(report.audio).toEqual({ buffers: 2, secondsDecoded: 15, bytesFetched: 1500, clockResyncs: 1, fullFile: 1 });
    expect(report.resizes).toEqual({ count: 2, msP95: 9 });
    expect(report.decode.opens).toEqual([{ assetKind: 'original', openMs: 120, firstFrameMs: null, reused: false, workerBooted: true, restarts: 0 }]);
  });

  it('keeps the new sink methods inert when the page did not opt in', () => {
    Object.defineProperty(env, 'location', { value: { search: '' }, configurable: true, writable: true });
    const perf = createPreviewPerfCollector();
    expect(() => {
      perf.recordDrops('phase', 1);
      perf.recordRafGap(16);
      perf.setTimelineFps(60);
      perf.recordOpen({ assetKind: 'proxy', openMs: 1, firstFrameMs: 1, reused: false, workerBooted: false, restarts: 0 });
      perf.recordLateFrame(1);
      perf.recordLanes([]);
      perf.recordSeek({ kind: 'user', stallMs: 0, prerollMs: 0, timedOut: false });
      perf.recordAudioBuffer({ seconds: 1, bytes: 1 });
      perf.recordClockResync();
      perf.recordResize(1);
    }).not.toThrow();
    expect(perf.report()).toBeNull();
  });
});

describe('long frames', () => {
  it('observes long-animation-frame entries only while playing, with the script that ran', () => {
    const observers: Array<{ cb: (list: { getEntries(): unknown[] }) => void; disconnected: boolean }> = [];
    class FakeObserver {
      static supportedEntryTypes = ['long-animation-frame', 'longtask'];
      private readonly record: { cb: (list: { getEntries(): unknown[] }) => void; disconnected: boolean };
      constructor(cb: (list: { getEntries(): unknown[] }) => void) {
        this.record = { cb, disconnected: false };
        observers.push(this.record);
      }
      observe(): void {}
      disconnect(): void {
        this.record.disconnected = true;
      }
    }
    vi.stubGlobal('PerformanceObserver', FakeObserver);
    const perf = createPreviewPerfCollector();
    expect(observers).toHaveLength(0);
    perf.setPlaying(true);
    expect(observers).toHaveLength(1);
    observers[0]!.cb({
      getEntries: () => [
        { duration: 120, blockingDuration: 70, scripts: [{ sourceURL: 'https://cdn.example.com/lib/app.js?token=SECRET123#frag' }] },
        { duration: 60, blockingDuration: 10, scripts: [] },
      ],
    });
    perf.setPlaying(false);
    expect(observers[0]!.disconnected).toBe(true);
    const report = perf.report()!;
    expect(report.longFrames.count).toBe(2);
    expect(report.longFrames.totalBlockingMs).toBe(80);
    expect(report.longFrames.top).toEqual([
      { durationMs: 120, script: 'cdn.example.com' },
      { durationMs: 60, script: null },
    ]);
    expect(JSON.stringify(report)).not.toMatch(/SECRET123|app\.js|\/lib\//);
  });

  it('falls back to longtask and tolerates a browser with neither', () => {
    const seen: string[] = [];
    class TaskOnly {
      static supportedEntryTypes = ['longtask'];
      observe(options: { type: string }): void {
        seen.push(options.type);
      }
      disconnect(): void {}
    }
    vi.stubGlobal('PerformanceObserver', TaskOnly);
    createPreviewPerfCollector().setPlaying(true);
    expect(seen).toEqual(['longtask']);
    class Nothing {
      static supportedEntryTypes: string[] = [];
      observe(): void {
        throw new Error('unsupported');
      }
      disconnect(): void {}
    }
    vi.stubGlobal('PerformanceObserver', Nothing);
    expect(() => createPreviewPerfCollector().setPlaying(true)).not.toThrow();
  });
});

describe('script origin', () => {
  it('keeps the kind or host of a script, never its path or query', () => {
    Object.defineProperty(env, 'location', { value: { search: '?perf=1', href: 'https://app.example.org/editor?x=1', origin: 'https://app.example.org' }, configurable: true, writable: true });
    expect(scriptOrigin('https://app.example.org/_next/static/chunk.js?v=9')).toBe('same-origin');
    expect(scriptOrigin('https://cdn.example.com:8443/a/b.js?token=SECRET')).toBe('cdn.example.com');
    expect(scriptOrigin('chrome-extension://abcdef/content.js')).toBe('extension');
    expect(scriptOrigin('moz-extension://abcdef/content.js')).toBe('extension');
    expect(scriptOrigin('')).toBe('unknown');
    expect(scriptOrigin(undefined)).toBe('unknown');
    expect(scriptOrigin('data:text/javascript,alert(1)')).toBe('unknown');
  });
});

describe('drop classification', () => {
  const slotMs = 1000 / 60;
  it('calls a skip with a regular tick a phase skip', () => {
    expect(classifyDrop({ gapMs: slotMs, slotMs, ownWorkMs: 1 })).toBe('phase');
    expect(classifyDrop({ gapMs: slotMs * 1.5, slotMs, ownWorkMs: 30 })).toBe('phase');
  });
  it('puts the boundary at 1.5 slots: exactly 1.5 is a phase skip, 1.6 is not, and 2.4 slots with little own work is still a stall', () => {
    expect(classifyDrop({ gapMs: slotMs * 1.5, slotMs, ownWorkMs: 0 })).toBe('phase');
    expect(classifyDrop({ gapMs: slotMs * 1.6, slotMs, ownWorkMs: 0 })).toBe('mainThread');
    expect(classifyDrop({ gapMs: slotMs * 1.6, slotMs, ownWorkMs: slotMs })).toBe('other');
    expect(classifyDrop({ gapMs: slotMs * 2.4, slotMs, ownWorkMs: 0 })).toBe('mainThread');
  });
  it('calls a gap a main-thread stall when a long frame overlaps it and the session work stayed under a slot', () => {
    expect(classifyDrop({ gapMs: slotMs * 3, slotMs, ownWorkMs: slotMs / 2, longFrameOverlap: true })).toBe('mainThread');
    expect(classifyDrop({ gapMs: slotMs * 3, slotMs, ownWorkMs: slotMs / 2, longFrameOverlap: false })).toBe('other');
    expect(classifyDrop({ gapMs: slotMs * 3, slotMs, ownWorkMs: slotMs, longFrameOverlap: true })).toBe('other');
    expect(classifyDrop({ gapMs: slotMs, slotMs, ownWorkMs: 0, longFrameOverlap: true })).toBe('phase');
  });
  it('calls a late tick with little session work a main-thread stall, and with a lot of it other', () => {
    expect(classifyDrop({ gapMs: slotMs * 3, slotMs, ownWorkMs: 2 })).toBe('mainThread');
    expect(classifyDrop({ gapMs: slotMs * 3, slotMs, ownWorkMs: slotMs / 4 })).toBe('other');
  });
});

describe('pool override', () => {
  it('reads look-ahead and ceiling from ?perf=1 and keeps ceiling >= look-ahead + 2', () => {
    expect(poolConfigOverride('?perf=1&lookAhead=6&ceiling=9', DEFAULT_POOL_CONFIG)).toEqual({ lookAheadFrames: 6, maxDecodedBufferedFrames: 9 });
    expect(poolConfigOverride('?perf=1&lookAhead=4', DEFAULT_POOL_CONFIG)).toEqual({ lookAheadFrames: 4, maxDecodedBufferedFrames: 18 });
    expect(poolConfigOverride('?perf=1&ceiling=20', DEFAULT_POOL_CONFIG)).toEqual({ lookAheadFrames: 12, maxDecodedBufferedFrames: 20 });
  });
  it('ignores invalid values and a missing perf flag', () => {
    expect(poolConfigOverride('?perf=1&lookAhead=6&ceiling=7', DEFAULT_POOL_CONFIG)).toBeNull();
    expect(poolConfigOverride('?perf=1&lookAhead=61&ceiling=120', DEFAULT_POOL_CONFIG)).toBeNull();
    expect(poolConfigOverride('?perf=1&lookAhead=60&ceiling=121', DEFAULT_POOL_CONFIG)).toBeNull();
    expect(poolConfigOverride('?perf=1&lookAhead=99999999&ceiling=100000001', DEFAULT_POOL_CONFIG)).toBeNull();
    expect(poolConfigOverride('?perf=1&lookAhead=60&ceiling=120', DEFAULT_POOL_CONFIG)).toEqual({ lookAheadFrames: 60, maxDecodedBufferedFrames: 120 });
    expect(poolConfigOverride('?perf=1&lookAhead=x&ceiling=9', DEFAULT_POOL_CONFIG)).toBeNull();
    expect(poolConfigOverride('?perf=1&lookAhead=-1&ceiling=9', DEFAULT_POOL_CONFIG)).toBeNull();
    expect(poolConfigOverride('?perf=1&lookAhead=2.5&ceiling=9', DEFAULT_POOL_CONFIG)).toBeNull();
    expect(poolConfigOverride('?lookAhead=6&ceiling=9', DEFAULT_POOL_CONFIG)).toBeNull();
    expect(poolConfigOverride('?perf=1', DEFAULT_POOL_CONFIG)).toBeNull();
    expect(poolConfigOverride(undefined, DEFAULT_POOL_CONFIG)).toBeNull();
  });
});

function fakeSource(options: { delayMs?: number } = {}): { source: FrameSource; resolvers: Array<() => void> } {
  const resolvers: Array<() => void> = [];
  const source: FrameSource = {
    openInfo: { workerBooted: true, assetKind: 'original', openMs: 42 },
    stats: () => Promise.resolve({ restarts: 3, keyframeDistanceSec: 2 }),
    getFrame: (sourceFrame) =>
      new Promise<DecodedFrame | null>((resolve) => {
        const done = () => resolve({ sourceFrame, image: {} as CanvasImageSource, close() {} });
        if (options.delayMs === undefined) resolvers.push(done);
        else done();
      }),
    dispose() {},
  };
  return { source, resolvers };
}

describe('pool instrumentation', () => {
  it('records an open with the worker boot, the first frame and the reader restarts, and a reuse from the parked lanes', async () => {
    let clock = 1000;
    const opens: unknown[] = [];
    const { source } = fakeSource({ delayMs: 0 });
    const pool = new DecoderPool(async () => source, DEFAULT_POOL_CONFIG, {
      now: () => clock,
      instrument: { now: () => clock, onOpen: (record) => opens.push(record), onLateFrame: () => {} },
    });
    const lane = await pool.lane('a', 'k1');
    clock += 50;
    lane!.prefetch(0);
    await Promise.resolve();
    await Promise.resolve();
    await Promise.resolve();
    expect(opens).toEqual([{ assetKind: 'original', openMs: 42, firstFrameMs: 50, reused: false, workerBooted: true, restarts: 3 }]);
    pool.retainOnly(new Set());
    await pool.lane('b', 'k1');
    expect(opens[1]).toEqual({ assetKind: 'unknown', openMs: 0, firstFrameMs: 0, reused: true, workerBooted: false, restarts: 0 });
  });

  it('times a frame the tick missed until it arrived, and gauges the lane', async () => {
    let clock = 0;
    const late: number[] = [];
    const { source, resolvers } = fakeSource();
    const pool = new DecoderPool(async () => source, DEFAULT_POOL_CONFIG, {
      now: () => clock,
      instrument: { now: () => clock, onOpen: () => {}, onLateFrame: (ms) => late.push(ms) },
    });
    const lane = (await pool.lane('a', 'k'))!;
    lane.prefetch(5);
    expect(lane.peek(5)).toBeNull();
    clock = 80;
    expect(pool.laneGauges()[0]).toMatchObject({ buffered: 0, oldestInFlightMs: 80 });
    expect(pool.laneGauges()[0]!.inFlight).toBeGreaterThan(0);
    clock = 120;
    for (const done of resolvers.splice(0)) done();
    await Promise.resolve();
    await Promise.resolve();
    expect(late).toEqual([120]);
    expect(lane.peek(5)).not.toBeNull();
  });
});

const created: FakeWorker[] = [];

class FakeWorker {
  static created = 0;
  onmessage: ((event: MessageEvent) => void) | null = null;
  onerror: (() => void) | null = null;
  lastReaderId = 0;
  constructor() {
    FakeWorker.created += 1;
    created.push(this);
  }
  postMessage(message: { type: string; readerId?: number }): void {
    if (message.readerId !== undefined) this.lastReaderId = message.readerId;
    if (message.type === 'open') queueMicrotask(() => this.onmessage?.({ data: { type: 'opened', readerId: message.readerId, ok: true, durationSec: 5, shortSide: 540 } } as MessageEvent));
  }
  terminate(): void {}
}

describe('worker pool while playing', () => {
  async function load() {
    vi.resetModules();
    FakeWorker.created = 0;
    created.length = 0;
    vi.stubGlobal('Worker', FakeWorker);
    vi.stubGlobal('URL', class {
      readonly href: string;
      constructor(value: string) {
        this.href = value;
      }
    });
    return import('../worker-source');
  }

  it('boots a worker for an open while paused and says so', async () => {
    const mod = await load();
    const source = await mod.openWorkerSource('http://x/a.mp4', 30);
    expect(FakeWorker.created).toBe(1);
    expect(source?.openInfo).toMatchObject({ workerBooted: true, assetKind: 'proxy' });
  });

  it('takes a spare booted while paused and boots nothing while playing', async () => {
    vi.useFakeTimers();
    const mod = await load();
    mod.planDecodeWorkers(1);
    await vi.advanceTimersByTimeAsync(10);
    const spares = FakeWorker.created;
    expect(spares).toBe(3);
    mod.setDecodeWorkersPlaying(true);
    const source = await mod.openWorkerSource('http://x/a.mp4', 30);
    expect(FakeWorker.created).toBe(spares);
    expect(source?.openInfo?.workerBooted).toBe(false);
  });

  it('waits for a released worker while playing and leaves a hole when none comes', async () => {
    vi.useFakeTimers();
    const mod = await load();
    mod.setDecodeWorkersPlaying(true);
    const hole = mod.openWorkerSource('http://x/a.mp4', 30);
    await vi.advanceTimersByTimeAsync(mod.PLAYING_ACQUIRE_WAIT_MS + 10);
    expect(await hole).toBeNull();
    expect(FakeWorker.created).toBe(0);
  });

  it('hands a worker released during play to the open that is waiting, never booting one', async () => {
    vi.useFakeTimers();
    const mod = await load();
    mod.setDecodeWorkersPlaying(false);
    const first = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    expect(FakeWorker.created).toBe(1);
    mod.setDecodeWorkersPlaying(true);
    const second = mod.openWorkerSource('http://x/b.mp4', 30);
    first.dispose();
    await vi.advanceTimersByTimeAsync(300);
    const opened = await second;
    expect(opened).not.toBeNull();
    expect(FakeWorker.created).toBe(1);
  });

  it('answers every concurrent stats request with its own reply, and all of them empty when the source closes', async () => {
    vi.useFakeTimers();
    const mod = await load();
    const source = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    const worker = created[0]!;
    const first = source.stats!();
    const second = source.stats!();
    worker.onmessage?.({ data: { type: 'stats', readerId: worker.lastReaderId, restarts: 2, keyframeDistanceSec: 4 } } as MessageEvent);
    worker.onmessage?.({ data: { type: 'stats', readerId: worker.lastReaderId, restarts: 5, keyframeDistanceSec: 8 } } as MessageEvent);
    expect(await first).toEqual({ restarts: 2, keyframeDistanceSec: 4 });
    expect(await second).toEqual({ restarts: 5, keyframeDistanceSec: 8 });
    const pendingOne = source.stats!();
    const pendingTwo = source.stats!();
    source.dispose();
    expect(await pendingOne).toEqual({ restarts: 0, keyframeDistanceSec: null });
    expect(await pendingTwo).toEqual({ restarts: 0, keyframeDistanceSec: null });
    expect(await source.stats!()).toEqual({ restarts: 0, keyframeDistanceSec: null });
  });

  it('wakes an open that waits for a spare when play stops, with a worker booted then', async () => {
    vi.useFakeTimers();
    const mod = await load();
    mod.setDecodeWorkersPlaying(true);
    const waiting = mod.openWorkerSource('http://x/a.mp4', 30);
    await vi.advanceTimersByTimeAsync(100);
    expect(FakeWorker.created).toBe(0);
    mod.setDecodeWorkersPlaying(false);
    const source = await waiting;
    expect(source?.openInfo?.workerBooted).toBe(true);
    expect(FakeWorker.created).toBeGreaterThan(0);
  });

  it('does not top up the spares while playing', async () => {
    vi.useFakeTimers();
    const mod = await load();
    mod.setDecodeWorkersPlaying(true);
    mod.planDecodeWorkers(3);
    await vi.advanceTimersByTimeAsync(50);
    expect(FakeWorker.created).toBe(0);
    mod.setDecodeWorkersPlaying(false);
    await vi.advanceTimersByTimeAsync(50);
    expect(FakeWorker.created).toBe(5);
  });
});
