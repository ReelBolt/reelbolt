/**
 * The main-thread side of a decode worker: a `FrameSource` whose demux and decode live in
 * `decode-worker.ts`. Frames arrive as transferred `VideoFrame`s (no copy); each `DecodedFrame` owns
 * its frame and closes it. Returns null when the source cannot be opened, and `undefined` when a worker
 * cannot be created at all (the caller then decodes on the main thread).
 *
 * Booting a worker (its script and the mediabunny chunks) costs the main thread 70-180 ms, which at a
 * cut in the middle of playback was a visible stall (profiled). Workers are therefore kept in a small
 * pool: a few are booted ahead (`warmDecodeWorkers`, called when a preview session opens, while paused),
 * a finished source's worker goes back to the pool instead of being terminated, and the pool is topped up
 * whenever the session pauses (never in the middle of a play).
 */

import type { DecodedFrame, FrameSource, FrameSourceDiagnostics } from './decoder-pool';
import type { DecodeWorkerRequest, DecodeWorkerResponse } from './decode-worker';
import type { FrameImage, MediabunnyDecoderDiagnostics } from './mediabunny-reader';
import { endFrameFromDuration } from './source-end-frame';

/** A source whose shorter side is at most this is taken for a proxy (the proxy targets 540 lines). */
export const PROXY_SHORT_SIDE_MAX = 576;
/** Idle, booted workers kept ready when the document does not say how many sources are coming. */
const SPARE_WORKERS = 4;
const MIN_SPARE_WORKERS = 2;
const MAX_SPARE_WORKERS = 8;
/** How long an open waits for a spare while playing before it gives up and leaves the layer a hole. */
export const PLAYING_ACQUIRE_WAIT_MS = 1500;
/** Request ids are unique across every source, so a late reply to a recycled worker can never be taken for the next owner's. */
let nextRequestId = 1;
const idle: Worker[] = [];
let warming: ReturnType<typeof setTimeout> | null = null;
let playing = false;
let spareTarget = SPARE_WORKERS;
const waiters: Array<(worker: Worker | undefined, booted: boolean) => void> = [];

function spawn(): Worker | undefined {
  if (typeof Worker === 'undefined') return undefined;
  try {
    return new Worker(new URL('./decode-worker.ts', import.meta.url), { type: 'module' });
  } catch {
    return undefined;
  }
}

/** Sizes the spare pool from the document: the distinct sources about to be on screen, plus two. */
export function planDecodeWorkers(distinctSources: number): void {
  const wanted = Math.max(0, Math.floor(distinctSources)) + 2;
  spareTarget = Math.min(MAX_SPARE_WORKERS, Math.max(MIN_SPARE_WORKERS, wanted));
  warmDecodeWorkers();
}

/** While playing, no worker is booted: an open takes a spare, waits for one, or fails to a hole. */
export function setDecodeWorkersPlaying(value: boolean): void {
  playing = value;
  if (value) return;
  for (const waiter of waiters.splice(0)) {
    const spare = idle.pop();
    if (spare) waiter(spare, false);
    else waiter(spawn(), true);
  }
  warmDecodeWorkers();
}

/** Boots spare workers in the background, one per task, so no single task carries the whole boot cost. Never while playing. */
export function warmDecodeWorkers(): void {
  if (playing || warming !== null || idle.length >= spareTarget) return;
  warming = setTimeout(() => {
    warming = null;
    if (playing) return;
    const worker = spawn();
    if (!worker) return;
    idle.push(worker);
    warmDecodeWorkers();
  }, 0);
}

interface Acquired {
  worker: Worker | undefined | null;
  booted: boolean;
}

/** Takes a booted worker if one is idle; boots one on the spot only while paused. Playing, it waits for a release, then gives up (null). */
function acquire(): Promise<Acquired> {
  const spare = idle.pop();
  if (spare) return Promise.resolve({ worker: spare, booted: false });
  if (!playing) return Promise.resolve({ worker: spawn(), booted: true });
  if (typeof Worker === 'undefined') return Promise.resolve({ worker: undefined, booted: false });
  return new Promise((resolve) => {
    const take = (worker: Worker | undefined, booted: boolean) => {
      clearTimeout(timer);
      resolve({ worker, booted });
    };
    const timer = setTimeout(() => {
      const at = waiters.indexOf(take);
      if (at >= 0) waiters.splice(at, 1);
      resolve({ worker: null, booted: false });
    }, PLAYING_ACQUIRE_WAIT_MS);
    waiters.push(take);
  });
}

function release(worker: Worker): void {
  worker.onmessage = null;
  worker.onerror = null;
  const waiter = waiters.shift();
  if (waiter) waiter(worker, false);
  else if (idle.length < Math.max(spareTarget, SPARE_WORKERS)) idle.push(worker);
  else worker.terminate();
}

function toSourceDiagnostics(path: 'worker' | 'main', diagnostics: MediabunnyDecoderDiagnostics): FrameSourceDiagnostics {
  return { path, codec: diagnostics.codec, decoderConfig: diagnostics.decoderConfig, codecParameterString: diagnostics.codecParameterString };
}

interface SharedWorker {
  worker: Worker;
  active: number;
  handlers: Map<number, (message: DecodeWorkerResponse) => void>;
  failures: Map<number, () => void>;
  dead: boolean;
}

/** One worker per asset URL and rotation: a second clip cut from the same file asks the same worker for a new reader. */
const sharedWorkers = new Map<string, SharedWorker>();
let nextReaderId = 1;

function closeFrame(message: DecodeWorkerResponse): void {
  if (message.type === 'frame') message.frame?.close();
}

function route(shared: SharedWorker, message: DecodeWorkerResponse): void {
  const handler = shared.handlers.get(message.readerId);
  if (handler) handler(message);
  else closeFrame(message);
}

export async function openWorkerSource(url: string, fps: number, scaleToWidth?: number, rotation?: number): Promise<FrameSource | null | undefined> {
  const openStartedAt = performance.now();
  const absoluteUrl = new URL(url, globalThis.location?.href).href;
  const shareKey = `${absoluteUrl}\u0000${rotation ?? 0}`;
  let shared = sharedWorkers.get(shareKey);
  const sharedWorker = shared !== undefined;
  let booted = false;
  if (shared) {
    shared.active += 1;
  } else {
    const acquired = await acquire();
    if (acquired.worker === null) return null;
    if (!acquired.worker) return undefined;
    booted = acquired.booted;
    const raced = sharedWorkers.get(shareKey);
    if (raced) {
      release(acquired.worker);
      shared = raced;
      shared.active += 1;
    } else {
      const created: SharedWorker = { worker: acquired.worker, active: 1, handlers: new Map(), failures: new Map(), dead: false };
      created.worker.onmessage = (event: MessageEvent<DecodeWorkerResponse>) => route(created, event.data);
      created.worker.onerror = () => {
        created.dead = true;
        if (sharedWorkers.get(shareKey) === created) sharedWorkers.delete(shareKey);
        for (const fail of [...created.failures.values()]) fail();
        created.worker.terminate();
      };
      sharedWorkers.set(shareKey, created);
      shared = created;
    }
  }
  const entry = shared;
  const worker = entry.worker;
  const readerId = nextReaderId++;
  const post = (message: DecodeWorkerRequest) => worker.postMessage(message);
  const pending = new Map<number, (frame: FrameImage | null) => void>();
  let disposed = false;
  let broken = false;
  let diagnostics: MediabunnyDecoderDiagnostics | undefined;
  let durationSec: number | null = null;
  let shortSide: number | null = null;
  const emptyStats = { restarts: 0, keyframeDistanceSec: null };
  const statsWaiters: Array<(stats: { restarts: number; keyframeDistanceSec: number | null }) => void> = [];
  const answerStatsEmpty = () => {
    for (const waiter of statsWaiters.splice(0)) waiter(emptyStats);
  };

  const leave = (immediately: boolean) => {
    entry.handlers.set(readerId, closeFrame);
    entry.failures.delete(readerId);
    const finish = () => {
      entry.handlers.delete(readerId);
      entry.active -= 1;
      if (entry.active <= 0 && sharedWorkers.get(shareKey) === entry) {
        sharedWorkers.delete(shareKey);
        if (!entry.dead) release(worker);
      }
    };
    if (immediately) finish();
    else setTimeout(finish, 250);
  };

  const opened = await new Promise<boolean | undefined>((resolve) => {
    entry.handlers.set(readerId, (message) => {
      if (message.type === 'stats') {
        statsWaiters.shift()?.({ restarts: message.restarts, keyframeDistanceSec: message.keyframeDistanceSec });
      } else if (message.type === 'opened') {
        if (typeof message.shortSide === 'number') shortSide = message.shortSide;
        if (message.diagnostics) diagnostics = message.diagnostics;
        if (typeof message.durationSec === 'number') durationSec = message.durationSec;
        resolve(message.ok);
      } else {
        const done = pending.get(message.id);
        pending.delete(message.id);
        if (done) done(message.frame);
        else message.frame?.close();
      }
    });
    entry.failures.set(readerId, () => {
      broken = true;
      answerStatsEmpty();
      resolve(undefined);
      for (const done of pending.values()) done(null);
      pending.clear();
    });
    post({ type: 'open', readerId, url: absoluteUrl, scaleToWidth, ...(rotation ? { rotation } : {}) });
  });
  if (opened !== true) {
    if (opened === false) {
      post({ type: 'dispose', readerId });
      leave(true);
      return null;
    }
    entry.failures.delete(readerId);
    entry.handlers.delete(readerId);
    return undefined;
  }

  const fpsValue = fps > 0 ? fps : 30;
  const endFrame = endFrameFromDuration(durationSec, fpsValue);
  return {
    ...(endFrame !== undefined ? { endFrame } : {}),
    diagnostics: diagnostics ? toSourceDiagnostics('worker', diagnostics) : undefined,
    openInfo: {
      workerBooted: booted,
      assetKind: shortSide === null ? 'unknown' : shortSide <= PROXY_SHORT_SIDE_MAX ? 'proxy' : 'original',
      openMs: performance.now() - openStartedAt,
      ...(sharedWorker ? { sharedWorker: true } : {}),
    },
    stats(): Promise<{ restarts: number; keyframeDistanceSec: number | null }> {
      if (disposed || broken) return Promise.resolve(emptyStats);
      return new Promise((resolve) => {
        statsWaiters.push(resolve);
        post({ type: 'stats', readerId });
      });
    },
    getFrame(sourceFrame: number): Promise<DecodedFrame | null> {
      if (disposed || broken) return Promise.resolve(null);
      const timestamp = (sourceFrame + 0.5) / fpsValue;
      return new Promise((resolve) => {
        const id = nextRequestId++;
        pending.set(id, (frame) => {
          if (!frame) {
            resolve(null);
            return;
          }
          let closed = false;
          resolve({
            sourceFrame,
            image: frame,
            close() {
              if (closed) return;
              closed = true;
              frame.close();
            },
          });
        });
        post({ type: 'frame', readerId, id, timestamp });
      });
    },
    dispose() {
      if (disposed) return;
      disposed = true;
      answerStatsEmpty();
      post({ type: 'dispose', readerId });
      for (const done of pending.values()) done(null);
      pending.clear();
      leave(false);
    },
  };
}
