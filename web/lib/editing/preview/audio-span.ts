import type { MediaClip } from '../types';
import { decodeSpanPcm, type SpanPcm } from './audio-span-pcm';

export const AUDIO_SPAN_MARGIN_SEC = 0.5;

export interface AudioSpan {
  startSec: number;
  endSec: number;
}

export interface DecodedSpan {
  buffer: AudioBuffer;
  originSec: number;
  bytes: number;
  viaWorker?: boolean;
}

export type SpanDecoder = (url: string, span: AudioSpan, context: AudioContext) => Promise<DecodedSpan | null>;

export type FullFileReason = 'no-span-plan' | 'span-decode-unavailable';

export function planAudioSpan(clip: MediaClip, fps: number): AudioSpan | null {
  if (clip.speedRamp) return null;
  if (!(fps > 0)) return null;
  const sourceIn = typeof clip.sourceIn === 'number' ? clip.sourceIn : 0;
  const rate = typeof clip.playbackRate === 'number' && clip.playbackRate > 0 ? clip.playbackRate : 1;
  const usedFrames = (clip.recordOut - clip.recordIn) * rate;
  if (!(usedFrames > 0)) return null;
  const startSec = Math.max(0, Math.floor(((sourceIn / fps) - AUDIO_SPAN_MARGIN_SEC) * 1000) / 1000);
  const endSec = Math.ceil((((sourceIn + usedFrames) / fps) + AUDIO_SPAN_MARGIN_SEC) * 1000) / 1000;
  return { startSec, endSec };
}

export function spanKey(url: string, span: AudioSpan): string {
  return JSON.stringify([url, span.startSec, span.endSec]);
}

function spawnSpanWorker(): Worker | undefined {
  if (typeof Worker === 'undefined') return undefined;
  try {
    return new Worker(new URL('./decode-worker.ts', import.meta.url), { type: 'module' });
  } catch {
    return undefined;
  }
}

export const SPAN_WORKER_TIMEOUT_MS = 45_000;
export const MAX_SPAN_WORKERS = 3;

let activeWorkers = 0;
const waitingForWorker: Array<() => void> = [];

function takeWorkerSlot(): Promise<void> {
  if (activeWorkers < MAX_SPAN_WORKERS) {
    activeWorkers += 1;
    return Promise.resolve();
  }
  return new Promise((resolve) => waitingForWorker.push(resolve));
}

function freeWorkerSlot(): void {
  const next = waitingForWorker.shift();
  if (next) next();
  else activeWorkers -= 1;
}

function pcmInWorker(worker: Worker, url: string, span: AudioSpan): Promise<SpanPcm | null> {
  return new Promise((resolve) => {
    const timer = setTimeout(() => resolve(null), SPAN_WORKER_TIMEOUT_MS);
    const done = (pcm: SpanPcm | null) => {
      clearTimeout(timer);
      resolve(pcm);
    };
    let asked = false;
    worker.onmessage = (event: MessageEvent<{ type?: string; ready?: true; pcm?: SpanPcm | null }>) => {
      const data = event.data;
      if (data.type === 'audioSpan') done(data.pcm ?? null);
      else if (data.ready === true && !asked) {
        asked = true;
        worker.postMessage({ type: 'audioSpan', url, startSec: span.startSec, endSec: span.endSec });
      }
    };
    worker.onerror = () => done(null);
    worker.onmessageerror = () => done(null);
  });
}

function toDecodedSpan(pcm: SpanPcm, context: AudioContext): DecodedSpan {
  const length = pcm.channels[0]?.length ?? 0;
  const buffer = context.createBuffer(pcm.channels.length, length, pcm.sampleRate);
  pcm.channels.forEach((plane, c) => buffer.copyToChannel(plane as Float32Array<ArrayBuffer>, c));
  return { buffer, originSec: pcm.originSec, bytes: pcm.bytes };
}

/**
 * Decodes the span in a dedicated worker, so a page busy with the viewer cannot starve the range reads and the decoder.
 * Where workers are unavailable the same decode runs on the page.
 */
export const decodeSpanWithDemuxer: SpanDecoder = async (url, span, context) => {
  if (typeof Worker === 'undefined') {
    const pcm = await decodeSpanPcm(url, span).catch(() => null);
    return pcm && pcm.channels.length > 0 ? { ...toDecodedSpan(pcm, context), viaWorker: false } : null;
  }
  await takeWorkerSlot();
  const worker = spawnSpanWorker();
  try {
    const pcm = worker ? await pcmInWorker(worker, url, span) : await decodeSpanPcm(url, span);
    if (!pcm || pcm.channels.length === 0) return null;
    return { ...toDecodedSpan(pcm, context), viaWorker: worker !== undefined };
  } catch {
    return null;
  } finally {
    worker?.terminate();
    freeWorkerSlot();
  }
};
