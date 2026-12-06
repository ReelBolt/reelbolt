/** @vitest-environment node */
import { beforeEach, describe, expect, it, vi } from 'vitest';

interface Posted {
  type: string;
  readerId?: number;
  id?: number;
  timestamp?: number;
  url?: string;
}

class FakeWorker {
  static all: FakeWorker[] = [];
  onmessage: ((event: MessageEvent) => void) | null = null;
  onerror: (() => void) | null = null;
  static held = false;
  terminated = 0;
  posted: Posted[] = [];
  closed: string[] = [];
  constructor() {
    FakeWorker.all.push(this);
  }
  postMessage(message: Posted): void {
    this.posted.push(message);
    if (message.type === 'open') queueMicrotask(() => this.onmessage?.({ data: { type: 'opened', readerId: message.readerId, ok: true, durationSec: 5, shortSide: 540 } } as MessageEvent));
    if (message.type === 'stats') queueMicrotask(() => this.onmessage?.({ data: { type: 'stats', readerId: message.readerId, restarts: message.readerId, keyframeDistanceSec: 2 } } as MessageEvent));
    if (message.type === 'frame' && !FakeWorker.held) {
      const tag = `reader${message.readerId}@${message.timestamp}`;
      queueMicrotask(() => this.onmessage?.({ data: { type: 'frame', readerId: message.readerId, id: message.id, frame: { tag, close: () => this.closed.push(tag) } } } as MessageEvent));
    }
  }
  terminate(): void {
    this.terminated += 1;
  }
}

async function load() {
  vi.resetModules();
  FakeWorker.all = [];
  FakeWorker.held = false;
  vi.stubGlobal('Worker', FakeWorker);
  vi.stubGlobal('URL', class {
    readonly href: string;
    constructor(value: string) {
      this.href = value;
    }
  });
  return import('../worker-source');
}

const tagOf = (frame: { image: unknown } | null) => (frame?.image as { tag: string }).tag;

describe('one worker per asset URL, one reader per lane', () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });

  it('opens the second lane on the same file in the same worker, without a second container open', async () => {
    const mod = await load();
    const first = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    const second = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    expect(FakeWorker.all).toHaveLength(1);
    expect(second.openInfo).toMatchObject({ workerBooted: false, sharedWorker: true });
    expect(first.openInfo?.sharedWorker).toBeUndefined();
    const opens = FakeWorker.all[0]!.posted.filter((m) => m.type === 'open');
    expect(opens.map((m) => m.url)).toEqual(['http://x/a.mp4', 'http://x/a.mp4']);
    expect(new Set(opens.map((m) => m.readerId)).size).toBe(2);
  });

  it('keeps a different file, or the same file at another rotation, in its own worker', async () => {
    const mod = await load();
    await mod.openWorkerSource('http://x/a.mp4', 30);
    await mod.openWorkerSource('http://x/b.mp4', 30);
    await mod.openWorkerSource('http://x/a.mp4', 30, undefined, 90);
    expect(FakeWorker.all).toHaveLength(3);
  });

  it('delivers each reader only the frames it asked for', async () => {
    const mod = await load();
    const first = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    const second = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    const [a, b] = await Promise.all([first.getFrame(3), second.getFrame(3)]);
    const readers = FakeWorker.all[0]!.posted.filter((m) => m.type === 'open').map((m) => m.readerId);
    expect(tagOf(a)).toBe(`reader${readers[0]}@${3.5 / 30}`);
    expect(tagOf(b)).toBe(`reader${readers[1]}@${3.5 / 30}`);
  });

  it('closes a late frame of a reader that was disposed instead of handing it to the other one', async () => {
    const mod = await load();
    const first = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    const second = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    const late = first.getFrame(9);
    first.dispose();
    expect(await late).toBeNull();
    await Promise.resolve();
    await Promise.resolve();
    expect(FakeWorker.all[0]!.closed.length).toBeGreaterThan(0);
    expect(tagOf(await second.getFrame(4))).toContain('reader');
  });

  it('keeps the worker for the remaining reader and recycles it with the last one', async () => {
    const mod = await load();
    const first = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    const second = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    first.dispose();
    await vi.advanceTimersByTimeAsync(300);
    const third = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    expect(FakeWorker.all).toHaveLength(1);
    expect(third.openInfo?.sharedWorker).toBe(true);
    second.dispose();
    third.dispose();
    await vi.advanceTimersByTimeAsync(300);
    const fourth = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    expect(fourth.openInfo?.sharedWorker).toBeUndefined();
    expect(FakeWorker.all).toHaveLength(1);
  });

  it('answers every concurrent stats call of each reader, each with its own reader\'s numbers', async () => {
    const mod = await load();
    const first = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    const second = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    const [a1, a2, b1] = await Promise.all([first.stats!(), first.stats!(), second.stats!()]);
    const readers = FakeWorker.all[0]!.posted.filter((m) => m.type === 'open').map((m) => m.readerId!);
    expect([a1!.restarts, a2!.restarts]).toEqual([readers[0], readers[0]]);
    expect(b1!.restarts).toBe(readers[1]);
  });

  it('answers a pending stats call with empty stats when its reader is disposed', async () => {
    const mod = await load();
    const first = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    const pendingStats = first.stats!();
    first.dispose();
    expect(await pendingStats).toEqual({ restarts: 0, keyframeDistanceSec: null });
  });

  it('wakes an open waiting for a spare when playing stops, even with a shared worker present', async () => {
    const mod = await load();
    const held = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    mod.setDecodeWorkersPlaying(true);
    const waiting = mod.openWorkerSource('http://x/b.mp4', 30);
    mod.setDecodeWorkersPlaying(false);
    const opened = await waiting;
    expect(opened).not.toBeNull();
    expect(FakeWorker.all).toHaveLength(2);
    void held;
  });

  it('answers every reader of a worker that fails, terminates it once, and opens a fresh worker afterwards', async () => {
    const mod = await load();
    const first = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    const second = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    FakeWorker.held = true;
    const one = first.getFrame(3);
    const two = second.getFrame(4);
    const stats = second.stats!();
    FakeWorker.all[0]!.onerror?.();
    expect(await one).toBeNull();
    expect(await two).toBeNull();
    expect(await stats).toEqual({ restarts: 0, keyframeDistanceSec: null });
    expect(await first.getFrame(5)).toBeNull();
    expect(FakeWorker.all[0]!.terminated).toBe(1);
    first.dispose();
    second.dispose();
    await vi.advanceTimersByTimeAsync(300);
    FakeWorker.held = false;
    const fresh = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    expect(FakeWorker.all).toHaveLength(2);
    expect(fresh.openInfo?.sharedWorker).toBeUndefined();
    expect(FakeWorker.all[0]!.terminated).toBe(1);
  });

  it('does not terminate a worker that other readers still use when one reader leaves', async () => {
    const mod = await load();
    const first = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    const second = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    first.dispose();
    await vi.advanceTimersByTimeAsync(300);
    expect(FakeWorker.all[0]!.terminated).toBe(0);
    expect(tagOf(await second.getFrame(2))).toContain('reader');
  });

  it('closes a frame that arrives for a reader that has left, or one nobody knows', async () => {
    const mod = await load();
    const first = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    const second = (await mod.openWorkerSource('http://x/a.mp4', 30))!;
    const worker = FakeWorker.all[0]!;
    const leftId = worker.posted.filter((m) => m.type === 'open')[0]!.readerId;
    first.dispose();
    await vi.advanceTimersByTimeAsync(300);
    const late: string[] = [];
    const deliver = (readerId: number, tag: string) => worker.onmessage?.({ data: { type: 'frame', readerId, id: 99, frame: { tag, close: () => late.push(tag) } } } as MessageEvent);
    deliver(leftId!, 'left');
    deliver(9999, 'unknown');
    expect(late).toEqual(['left', 'unknown']);
    second.dispose();
  });
});
