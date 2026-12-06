/**
 * Sampled, allocation-free performance telemetry for the live preview (T-008). A sampled session
 * keeps fixed numeric counters and histogram buckets only: `recordFrame` is pure arithmetic, so the
 * frame path pays nothing beyond the counters. One aggregate summary leaves the browser per session,
 * on `visibilitychange` (hidden), `pagehide`, or disposal. Nothing is serialised per frame.
 *
 * A session installs nothing at all unless the build has telemetry on, the person granted consent
 * and the session was sampled by `NEXT_PUBLIC_EDITOR_PERF_TELEMETRY_RATE` (default 0.05, clamped
 * 0..1). The frame loop only ever sees a null check when the session was not sampled.
 */

import { telemetryEnabled } from '../../telemetry/config';
import { readTelemetryConsent } from '../../telemetry/consent';
import type { EditTimeline } from '../types';
import type { PlaybackStats } from './session';

export const PERF_SUMMARY_EVENT = 'editor.perf_summary';
export const TELEMETRY_EVENTS_PATH = '/api/v1/telemetry/events';
export const DEFAULT_PERF_TELEMETRY_RATE = 0.05;

/** Where decoding ran: a Web Worker, or the main thread (mediabunny's fallback). */
export type DecodePath = 'worker' | 'main';

/** The exact metrics payload of `editor.perf_summary`; no ids, names, routes or GL renderer. */
export interface EditorPerfMetrics {
  sessionId: string;
  sampledFraction: number;
  durationSec: number;
  framesPresented: number;
  framesDropped: number;
  achievedFps: number;
  frameTimeMsP50: number;
  frameTimeMsP95: number;
  layersVisibleAvg: number;
  layersDrawnAvg: number;
  decodePath: DecodePath;
  softwareGl: boolean;
  governorSteps: number;
  governorStartScale: number;
  governorEndScale: number;
  seeks: number;
  seekFailures: number;
  seekLatencyMsP50: number;
  seekLatencyMsP95: number;
  e2eLagMsP50: number;
  e2eLagMsP95: number;
  tracks: number;
  videoTracks: number;
  audioTracks: number;
  clips: number;
  captionClips: number;
}

export interface PerfAggregatorContext {
  doc: EditTimeline;
  softwareGl: boolean;
  decodePath?: DecodePath;
  getStats?: () => PlaybackStats;
}

const FRAME_TIME_BOUNDS = [1, 2, 3, 4, 5, 6, 8, 10, 13, 16, 20, 25, 33, 42, 50, 66, 83, 100, 150, 250, 500, 1000, 2000, 5000, 10000] as const;
const E2E_LAG_BOUNDS = [1, 2, 4, 8, 16, 33, 50, 100, 200, 500, 1000, 2000, 5000, 10000, 30000, 60000] as const;
const SEEK_LATENCY_BOUNDS = [1, 2, 4, 8, 16, 33, 50, 100, 250, 500, 1000, 2000, 5000, 10000, 30000, 60000] as const;

const MAX_DURATION_SEC = 86400;
const MAX_FPS = 240;
const MAX_FRAME_TIME_MS = 10000;
const MAX_LAYERS = 64;
const MAX_LATENCY_MS = 60000;

function clamp(value: number, min: number, max: number): number {
  if (!Number.isFinite(value)) return min;
  return Math.min(max, Math.max(min, value));
}

function round(value: number, digits: number): number {
  const factor = 10 ** digits;
  return Math.round(value * factor) / factor;
}

function pushSample(buckets: Uint32Array, bounds: readonly number[], value: number): void {
  const v = Number.isFinite(value) ? value : 0;
  let index = 0;
  while (index < bounds.length - 1 && v > bounds[index]!) index += 1;
  buckets[index] = buckets[index]! + 1;
}

function percentile(buckets: Uint32Array, bounds: readonly number[], total: number, p: number): number {
  if (total <= 0) return 0;
  const rank = Math.min(total - 1, Math.max(0, Math.ceil(p * total) - 1));
  let seen = 0;
  for (let i = 0; i < buckets.length; i += 1) {
    seen += buckets[i]!;
    if (rank < seen) return bounds[i]!;
  }
  return bounds[bounds.length - 1]!;
}

let fallbackCounter = 0;

function randomUuid(): string {
  const cryptoScope = globalThis.crypto as
    | { randomUUID?: () => string; getRandomValues?: (a: Uint8Array) => Uint8Array }
    | undefined;
  if (cryptoScope && typeof cryptoScope.randomUUID === 'function') return cryptoScope.randomUUID();
  const bytes = new Uint8Array(16);
  if (cryptoScope && typeof cryptoScope.getRandomValues === 'function') {
    cryptoScope.getRandomValues(bytes);
  } else {
    fallbackCounter += 1;
    let seed = (Math.floor(now() * 1000) + fallbackCounter * 2654435761) >>> 0;
    for (let i = 0; i < bytes.length; i += 1) {
      seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0;
      bytes[i] = seed >>> 24;
    }
  }
  bytes[6] = (bytes[6]! & 0x0f) | 0x40;
  bytes[8] = (bytes[8]! & 0x3f) | 0x80;
  const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

function now(): number {
  return typeof performance !== 'undefined' ? performance.now() : Date.now();
}

/** Reads the build-time sampling rate, defaulting to 0.05 and clamped to 0..1. */
export function readPerfTelemetryRate(): number {
  const raw = process.env.NEXT_PUBLIC_EDITOR_PERF_TELEMETRY_RATE;
  const parsed = raw === undefined || raw.trim() === '' ? Number.NaN : Number(raw);
  return clamp(Number.isFinite(parsed) ? parsed : DEFAULT_PERF_TELEMETRY_RATE, 0, 1);
}

/** The fixed-accumulator aggregator; construct it directly only in tests. */
export class PerfAggregator {
  readonly sampledFraction: number;
  private readonly startedAt = now();
  private readonly sessionId = randomUuid();
  private readonly frameTimeBuckets = new Uint32Array(FRAME_TIME_BOUNDS.length);
  private frameTimeSamples = 0;
  private readonly e2eLagBuckets = new Uint32Array(E2E_LAG_BOUNDS.length);
  private readonly seekLatencyBuckets = new Uint32Array(SEEK_LATENCY_BOUNDS.length);
  private readonly tracks: number;
  private readonly videoTracks: number;
  private readonly audioTracks: number;
  private readonly clips: number;
  private readonly captionClips: number;
  private readonly governorStartScale: number;
  private decodePath: DecodePath;
  private softwareGl: boolean;
  private presented = 0;
  private dropped = 0;
  private workTimeTotal = 0;
  private layersVisibleTotal = 0;
  private layersDrawnTotal = 0;
  private governorSteps = 0;
  private governorEndScale = 1;
  private seeks = 0;
  private seekFailures = 0;
  private readonly getStats?: () => PlaybackStats;

  constructor(context: PerfAggregatorContext, sampledFraction = DEFAULT_PERF_TELEMETRY_RATE) {
    this.sampledFraction = clamp(sampledFraction, 0, 1);
    this.decodePath = context.decodePath ?? 'main';
    this.softwareGl = context.softwareGl;
    this.getStats = context.getStats;
    this.tracks = context.doc.tracks.length;
    let videoTracks = 0;
    let audioTracks = 0;
    let clips = 0;
    let captionClips = 0;
    for (const track of context.doc.tracks) {
      if (track.kind === 'video') videoTracks += 1;
      else if (track.kind === 'audio') audioTracks += 1;
      for (const item of track.items) {
        clips += 1;
        if (item.type === 'caption') captionClips += 1;
      }
    }
    this.videoTracks = videoTracks;
    this.audioTracks = audioTracks;
    this.clips = clips;
    this.captionClips = captionClips;
    this.governorStartScale = 1;
    this.governorEndScale = 1;
  }

  /** One presented playback frame. Numbers only; no allocation, no strings, no JSON. */
  recordFrame(frameTimeMs: number | null, workTimeMs: number, layersVisible: number, layersDrawn: number, e2eLagMs: number): void {
    this.presented += 1;
    this.workTimeTotal += workTimeMs;
    this.layersVisibleTotal += layersVisible;
    this.layersDrawnTotal += layersDrawn;
    if (frameTimeMs !== null) {
      this.frameTimeSamples += 1;
      pushSample(this.frameTimeBuckets, FRAME_TIME_BOUNDS, frameTimeMs);
    }
    pushSample(this.e2eLagBuckets, E2E_LAG_BOUNDS, e2eLagMs);
  }

  /** A frame-rate governor step (already counted by the live session). */
  recordGovernorStep(scale: number): void {
    this.governorSteps += 1;
    this.governorEndScale = scale;
  }

  /** One `seek()` call, with the latency until its frame was presented and whether it came up short. */
  recordSeek(latencyMs: number, failed: boolean): void {
    this.seeks += 1;
    if (failed) this.seekFailures += 1;
    pushSample(this.seekLatencyBuckets, SEEK_LATENCY_BOUNDS, latencyMs);
  }

  /** The decode path becomes known when the first source opens. */
  setDecodePath(path: DecodePath): void {
    this.decodePath = path;
  }

  /** The one body that leaves the browser: a snapshot of the fixed counters. */
  summary(): EditorPerfMetrics {
    const durationSec = clamp((now() - this.startedAt) / 1000, 0, MAX_DURATION_SEC);
    const stats = this.getStats?.();
    const presented = this.presented;
    const dropped = stats ? stats.droppedFrames : this.dropped;
    const achievedFps = clamp(stats ? stats.achievedFps : durationSec > 0 ? presented / durationSec : 0, 0, MAX_FPS);
    const frameTimeTotal = this.frameTimeSamples;
    return {
      sessionId: this.sessionId,
      sampledFraction: this.sampledFraction,
      durationSec: round(durationSec, 3),
      framesPresented: presented,
      framesDropped: Math.max(0, Math.round(dropped)),
      achievedFps: round(achievedFps, 2),
      frameTimeMsP50: round(clamp(percentile(this.frameTimeBuckets, FRAME_TIME_BOUNDS, frameTimeTotal, 0.5), 0, MAX_FRAME_TIME_MS), 2),
      frameTimeMsP95: round(clamp(percentile(this.frameTimeBuckets, FRAME_TIME_BOUNDS, frameTimeTotal, 0.95), 0, MAX_FRAME_TIME_MS), 2),
      layersVisibleAvg: round(clamp(presented > 0 ? this.layersVisibleTotal / presented : 0, 0, MAX_LAYERS), 2),
      layersDrawnAvg: round(clamp(presented > 0 ? this.layersDrawnTotal / presented : 0, 0, MAX_LAYERS), 2),
      decodePath: this.decodePath,
      softwareGl: this.softwareGl,
      governorSteps: this.governorSteps,
      governorStartScale: this.governorStartScale,
      governorEndScale: this.governorEndScale,
      seeks: this.seeks,
      seekFailures: this.seekFailures,
      seekLatencyMsP50: round(clamp(percentile(this.seekLatencyBuckets, SEEK_LATENCY_BOUNDS, this.seeks, 0.5), 0, MAX_LATENCY_MS), 2),
      seekLatencyMsP95: round(clamp(percentile(this.seekLatencyBuckets, SEEK_LATENCY_BOUNDS, this.seeks, 0.95), 0, MAX_LATENCY_MS), 2),
      e2eLagMsP50: round(clamp(percentile(this.e2eLagBuckets, E2E_LAG_BOUNDS, presented, 0.5), 0, MAX_LATENCY_MS), 2),
      e2eLagMsP95: round(clamp(percentile(this.e2eLagBuckets, E2E_LAG_BOUNDS, presented, 0.95), 0, MAX_LATENCY_MS), 2),
      tracks: this.tracks,
      videoTracks: this.videoTracks,
      audioTracks: this.audioTracks,
      clips: this.clips,
      captionClips: this.captionClips,
    };
  }
}

/** What the live session holds from an installed sampled session. */
export interface PerfTelemetryHandle {
  readonly sampledFraction: number;
  recordFrame(frameTimeMs: number | null, workTimeMs: number, layersVisible: number, layersDrawn: number, e2eLagMs: number): void;
  recordGovernorStep(scale: number): void;
  recordSeek(latencyMs: number, failed: boolean): void;
  setDecodePath(path: DecodePath): void;
  summary(): EditorPerfMetrics;
  dispose(): void;
}

export interface InstallPerfTelemetryOptions extends PerfAggregatorContext {
  /** Test override; production reads the build-time variable. */
  rate?: number;
}

function sendSummary(metrics: EditorPerfMetrics): void {
  const body = JSON.stringify({ events: [{ name: PERF_SUMMARY_EVENT, metrics }] });
  let beaconed = false;
  try {
    const nav = typeof navigator !== 'undefined' ? navigator : undefined;
    if (nav && typeof nav.sendBeacon === 'function') {
      beaconed = nav.sendBeacon(TELEMETRY_EVENTS_PATH, new Blob([body], { type: 'application/json' }));
    }
  } catch {
    beaconed = false;
  }
  if (beaconed) return;
  try {
    void fetch(TELEMETRY_EVENTS_PATH, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body,
      keepalive: true,
    }).catch(() => undefined);
  } catch {
    return;
  }
}

/**
 * Installs the aggregator and its one-summary listeners, or returns null when telemetry is off, the
 * person has not consented, or this session was not sampled (including rate 0). A null return means
 * nothing at all runs on the frame path for this session.
 */
export function installPerfTelemetry(options: InstallPerfTelemetryOptions): PerfTelemetryHandle | null {
  if (typeof window === 'undefined') return null;
  if (!telemetryEnabled()) return null;
  if (readTelemetryConsent() !== 'granted') return null;
  const rate = clamp(options.rate ?? readPerfTelemetryRate(), 0, 1);
  if (!(Math.random() < rate)) return null;

  const aggregator = new PerfAggregator(options, rate);
  let sent = false;
  const remove = () => {
    window.removeEventListener('visibilitychange', onVisibility);
    window.removeEventListener('pagehide', send);
  };
  function send(): void {
    if (sent) return;
    sent = true;
    remove();
    sendSummary(aggregator.summary());
  }
  const onVisibility = () => {
    if (document.visibilityState === 'hidden') send();
  };
  window.addEventListener('visibilitychange', onVisibility);
  window.addEventListener('pagehide', send);

  return {
    sampledFraction: rate,
    recordFrame: (frameTimeMs, workTimeMs, layersVisible, layersDrawn, e2eLagMs) =>
      aggregator.recordFrame(frameTimeMs, workTimeMs, layersVisible, layersDrawn, e2eLagMs),
    recordGovernorStep: (scale) => aggregator.recordGovernorStep(scale),
    recordSeek: (latencyMs, failed) => aggregator.recordSeek(latencyMs, failed),
    setDecodePath: (path) => aggregator.setDecodePath(path),
    summary: () => aggregator.summary(),
    dispose: send,
  };
}
