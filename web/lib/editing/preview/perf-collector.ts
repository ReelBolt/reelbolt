/**
 * Debug-only instrumentation for the live preview: the numbers the frame-budget report is built from.
 *
 * It is inert unless a page opts in, either with `?perf=1` or by setting `window.__rbPreviewPerf = true`
 * before the viewer opens. When enabled, `window.__rbPreviewPerf` becomes a hub over every preview session
 * the page created, and its `report()` returns the counters of the session that is playing (else the one that
 * last did, even if it has been disposed), with the list of all sessions beside it: presented frames and the ledger's fps/drops, layers active vs
 * drawn, texture uploads and draw calls, rolling stage timings, the resolution governor's scale over
 * time, and the decode path (worker/main, mediabunny's chosen config, the first frame's format).
 *
 * Timings are taken at coarse boundaries (`performance.now()` around whole stages), never per draw,
 * so the collector does not itself distort the budget it measures.
 */

import type { DecodeOpenRecord, DecoderPoolConfig, LaneGauges } from './decoder-pool';
import type { PlaybackStats } from './session';

export type PerfStage = 'scheduler' | 'prewarm' | 'decodeWait' | 'upload' | 'composite' | 'overlayRaster' | 'overlaySignature';

export const PERF_STAGES: readonly PerfStage[] = ['scheduler', 'prewarm', 'decodeWait', 'upload', 'composite', 'overlayRaster', 'overlaySignature'];

export interface StageSummary {
  n: number;
  p50: number;
  p95: number;
  max: number;
  last: number;
}

export interface FrameSample {
  frame: number;
  t: number;
  activeLayers: number;
  drawnLayers: number;
  undrawn: UndrawnReasons;
  repeats: number;
  uploads: number;
  drawCalls: number;
  governorScale: number;
}

/** Why an active layer was not drawn on a frame: its overlay raster came out empty, or the compositor had no picture for it. */
export interface UndrawnReasons {
  overlayNotRastered: number;
  noPicture: number;
}

export interface FrameRecord {
  frame: number;
  activeLayers: number;
  drawnLayers: number;
  undrawn?: UndrawnReasons;
  repeats: number;
  uploads: number;
  drawCalls: number;
  governorScale: number;
  ledger?: PlaybackStats;
}

export interface DecodeSourceInfo {
  path: 'worker' | 'main';
  codec: string | null;
  decoderConfig: string | null;
  codecParameterString: string | null;
}

export interface FirstFrameEvidence {
  kind: 'VideoFrame' | 'ImageBitmap' | 'CanvasImageSource';
  format: string | null;
  codedWidth: number | null;
  codedHeight: number | null;
  timestamp: number | null;
}

export interface DecodeSourceEvidence {
  assetKind?: 'proxy' | 'original' | 'unknown';
  keyframeDistanceSec?: number | null;
  path: 'worker' | 'main' | 'unknown';
  codec: string | null;
  decoderConfig: string | null;
  support: Record<string, boolean | null> | null;
}

export interface DecodePathReport {
  videoDecoder: boolean;
  /** `worker` when the demux/decode ran in a Web Worker; `main` when the browser had no usable worker. */
  path: 'worker' | 'main' | 'unknown';
  /** True when the source ran in a worker. */
  worker: boolean;
  /** mediabunny's chosen codec (`InputVideoTrack.getDecoderConfig().codec`). */
  codec: string | null;
  /** The decoder config's primitive fields, as JSON (description bytes omitted). */
  decoderConfig: string | null;
  codecParameterString: string | null;
  /** The first decoded frame's format evidence. A VideoFrame carries no hardware flag. */
  firstFrame: FirstFrameEvidence | null;
  /** `VideoDecoder.isConfigSupported` for this codec and size per `hardwareAcceleration` hint; null until probed or when WebCodecs is absent. Support is not proof a frame is hardware-backed. */
  support: Record<string, boolean | null> | null;
  /** One entry per distinct source decoder the session opened; `codec`, `decoderConfig` and `support` above describe the last one. */
  sources: DecodeSourceEvidence[];
  opens: readonly DecodeOpenRecord[];
  lateFrames: LateFramesReport;
  lanes: LanesReport;
  /** `unknown`: WebCodecs exposes no hardware-backing flag. Never guessed. */
  hardwareBacked: 'unknown';
  /**
   * mediabunny's `VideoSinkDecoderOptions.hardwareAcceleration` is a real option (checked in its
   * typings). This build leaves it unset, so the browser's default (`no-preference`) applies.
   */
  mediabunnyHardwareHint: {
    supported: boolean;
    option: 'hardwareAcceleration';
    values: readonly string[];
    configured: string | null;
  };
}

export type DropCause = 'phase' | 'mainThread' | 'other' | 'repeat';

export interface DropCauseCounts {
  phase: number;
  mainThread: number;
  other: number;
  repeat: number;
}

export interface ClockReport {
  timelineFps: number | null;
  rafHz: number;
  rafGapP95Ms: number;
  rafGapMaxMs: number;
}

export interface LongFramesReport {
  count: number;
  totalBlockingMs: number;
  top: readonly { durationMs: number; script: string | null }[];
}

export interface LateFramesReport {
  count: number;
  p50Ms: number;
  p95Ms: number;
}

export interface LanesReport {
  samples: number;
  bufferedAvg: number;
  inFlightAvg: number;
  oldestInFlightMsP95: number;
  evictedUndisplayed: number;
}

export interface SeekRecord {
  kind: 'user' | 'loop' | 'wrap';
  stallMs: number;
  prerollMs: number;
  timedOut: boolean;
}

export interface AudioReport {
  buffers: number;
  secondsDecoded: number;
  bytesFetched: number;
  clockResyncs: number;
  fullFile: number;
}

export interface ResizesReport {
  count: number;
  msP95: number;
}

export interface AudioBufferRecord {
  seconds: number;
  bytes: number;
}

export interface PerfReport {
  enabled: true;
  startedAt: number;
  durationMs: number;
  /** `lost`/`failed` means the WebGL context could not draw, so uploads and draw calls are meaningless. */
  context: 'live' | 'lost' | 'failed';
  frames: {
    presented: number;
    repeated: number;
    droppedSlots: number;
    achievedFps: number;
    activeLayersAvg: number;
    drawnLayersAvg: number;
    undrawnLayers: UndrawnReasons;
    uploadsPerFrame: number;
    drawCallsPerFrame: number;
    samples: readonly FrameSample[];
  };
  stages: Record<PerfStage, StageSummary>;
  governor: {
    scale: number;
    stepDowns: number;
    samples: readonly { t: number; scale: number }[];
  };
  decode: DecodePathReport;
  gl: { renderer: string | null; software: boolean | null };
  session: PerfSessionInfo;
  sessions: readonly PerfSessionSummary[];
  drops: { byCause: DropCauseCounts };
  clock: ClockReport;
  longFrames: LongFramesReport;
  seeks: readonly SeekRecord[];
  audio: AudioReport;
  resizes: ResizesReport;
}

/** Only the live (WebGL) session has a collector; the Simple preview creates none. */
export type PerfSessionPath = 'live';

export interface PerfSessionInfo {
  /** 1-based, in the order the page created its preview sessions. */
  id: number;
  path: PerfSessionPath;
  /** `performance.now()` when the session was created, ms since the page's time origin. */
  startedAt: number;
  playing: boolean;
  disposed: boolean;
  /** Picture-size changes: by the resolution governor while playing, or by the viewer's display size. */
  sizeChanges: { governor: number; display: number };
}

export interface PerfSessionSummary extends PerfSessionInfo {
  presented: number;
}

export interface PreviewPerfSink {
  readonly enabled: boolean;
  recordFrame(sample: FrameRecord): void;
  recordStage(stage: PerfStage, ms: number): void;
  recordGovernorStep(): void;
  recordSizeChange(source: 'governor' | 'display'): void;
  setPlaying(playing: boolean): void;
  dispose(): void;
  recordContext(state: 'live' | 'lost' | 'failed'): void;
  setGl(renderer: string | null, software: boolean | null): void;
  setDecode(info: DecodeSourceInfo): void;
  sampleDecodedFrame(image: CanvasImageSource | null): void;
  recordDrops(cause: DropCause, count: number): void;
  recordRafGap(ms: number): void;
  setTimelineFps(fps: number): void;
  recordOpen(record: DecodeOpenRecord): void;
  recordLateFrame(ms: number): void;
  recordLanes(gauges: readonly LaneGauges[]): void;
  recordSeek(record: SeekRecord): void;
  recordAudioBuffer(record: AudioBufferRecord): void;
  recordClockResync(): void;
  recordAudioFullFile(): void;
  recordResize(ms: number): void;
  setSourceProbe(info: DecodeSourceInfo, probe: { assetKind: 'proxy' | 'original' | 'unknown'; keyframeDistanceSec: number | null }): void;
  report(): PerfReport | null;
}

const MAX_DECODE_SOURCES = 16;
const MAX_OPENS = 64;
const MAX_SEEKS = 64;
const MAX_LONG_FRAMES_TOP = 5;
export const MAX_OVERRIDE_LOOK_AHEAD = 60;
export const MAX_OVERRIDE_CEILING = 120;

interface LongFrameEntry {
  duration: number;
  blockingDuration?: number;
  scripts?: readonly { sourceURL?: string; name?: string; invoker?: string }[];
}

function clockReport(gaps: readonly number[], timelineFps: number | null): ClockReport {
  const median = p50(gaps);
  return {
    timelineFps,
    rafHz: median > 0 ? 1000 / median : 0,
    rafGapP95Ms: p95(gaps),
    rafGapMaxMs: gaps.length === 0 ? 0 : Math.max(...gaps),
  };
}

/** Only where a script came from, never which file or query: `same-origin`, `extension`, the host of a third party, or `unknown`. */
export function scriptOrigin(sourceUrl: string | undefined): string {
  if (!sourceUrl) return 'unknown';
  try {
    const url = new URL(sourceUrl, globalThis.location?.href);
    if (/^(chrome|moz|safari-web)-extension:$|^safari-extension:$/.test(url.protocol)) return 'extension';
    if (url.protocol !== 'http:' && url.protocol !== 'https:') return 'unknown';
    const page = globalThis.location?.origin;
    return page && url.origin === page ? 'same-origin' : url.hostname || 'unknown';
  } catch {
    return 'unknown';
  }
}

/** Why a slot was skipped: the tick came on time but the clock jumped (phase), the tick came late with little of our own work in it or a long frame overlapped the gap while our work stayed under a slot (main thread), or the session's own work was long (other). */
export function classifyDrop(input: { gapMs: number; slotMs: number; ownWorkMs: number; longFrameOverlap?: boolean }): Exclude<DropCause, 'repeat'> {
  if (input.gapMs <= input.slotMs * 1.5) return 'phase';
  if (input.longFrameOverlap && input.ownWorkMs < input.slotMs) return 'mainThread';
  return input.ownWorkMs < input.slotMs / 4 ? 'mainThread' : 'other';
}

/** `?perf=1&lookAhead=N&ceiling=M`: both must be whole numbers with ceiling >= lookAhead + 2; anything else is ignored. */
export function poolConfigOverride(search: string | undefined, base: DecoderPoolConfig): DecoderPoolConfig | null {
  if (!search) return null;
  const params = new URLSearchParams(search);
  if (params.get('perf') !== '1') return null;
  const read = (key: string): number | null => {
    const raw = params.get(key);
    if (raw === null || !/^\d+$/.test(raw)) return null;
    return Number(raw);
  };
  const lookAhead = read('lookAhead');
  const ceiling = read('ceiling');
  if (lookAhead === null && ceiling === null) return null;
  if ((lookAhead !== null && lookAhead > MAX_OVERRIDE_LOOK_AHEAD) || (ceiling !== null && ceiling > MAX_OVERRIDE_CEILING)) return null;
  const next = { lookAheadFrames: lookAhead ?? base.lookAheadFrames, maxDecodedBufferedFrames: ceiling ?? base.maxDecodedBufferedFrames };
  if (next.maxDecodedBufferedFrames < next.lookAheadFrames + 2 || next.maxDecodedBufferedFrames < 1) return null;
  return next;
}
const MAX_FRAME_SAMPLES = 4096;
const MAX_STAGE_SAMPLES = 2048;

/** Nearest-rank percentile (0 when there are no samples). */
export function p50(values: readonly number[]): number {
  return percentile(values, 0.5);
}

export function p95(values: readonly number[]): number {
  return percentile(values, 0.95);
}

function percentile(values: readonly number[], p: number): number {
  if (values.length === 0) return 0;
  const sorted = [...values].sort((a, b) => a - b);
  const index = Math.min(sorted.length - 1, Math.max(0, Math.ceil(p * sorted.length) - 1));
  return sorted[index]!;
}

function stageSummary(values: readonly number[]): StageSummary {
  if (values.length === 0) return { n: 0, p50: 0, p95: 0, max: 0, last: 0 };
  return { n: values.length, p50: p50(values), p95: p95(values), max: Math.max(...values), last: values[values.length - 1]! };
}

function now(): number {
  return typeof performance !== 'undefined' ? performance.now() : Date.now();
}

function defaultDecodePath(): DecodePathReport {
  return {
    videoDecoder: typeof (globalThis as { VideoDecoder?: unknown }).VideoDecoder !== 'undefined',
    path: 'unknown',
    worker: false,
    codec: null,
    decoderConfig: null,
    codecParameterString: null,
    firstFrame: null,
    support: null,
    sources: [],
    opens: [],
    lateFrames: { count: 0, p50Ms: 0, p95Ms: 0 },
    lanes: { samples: 0, bufferedAvg: 0, inFlightAvg: 0, oldestInFlightMsP95: 0, evictedUndisplayed: 0 },
    hardwareBacked: 'unknown',
    mediabunnyHardwareHint: {
      supported: true,
      option: 'hardwareAcceleration',
      values: ['no-preference', 'prefer-hardware', 'prefer-software'],
      configured: null,
    },
  };
}

class InertPerfCollector implements PreviewPerfSink {
  readonly enabled = false;
  recordFrame(): void {}
  recordStage(): void {}
  recordGovernorStep(): void {}
  recordSizeChange(): void {}
  setPlaying(): void {}
  dispose(): void {}
  recordContext(): void {}
  setGl(): void {}
  setDecode(): void {}
  sampleDecodedFrame(): void {}
  recordDrops(): void {}
  recordRafGap(): void {}
  setTimelineFps(): void {}
  recordOpen(): void {}
  recordLateFrame(): void {}
  recordLanes(): void {}
  recordSeek(): void {}
  recordAudioBuffer(): void {}
  recordClockResync(): void {}
  recordAudioFullFile(): void {}
  recordResize(): void {}
  setSourceProbe(): void {}
  report(): null {
    return null;
  }
}

const INERT = new InertPerfCollector();

export class PreviewPerfCollector implements PreviewPerfSink {
  readonly enabled = true;
  private readonly startedAt = now();
  private readonly frames: FrameSample[] = [];
  private readonly stageSamples = new Map<PerfStage, number[]>();
  private readonly governorSamples: { t: number; scale: number }[] = [];
  private stepDowns = 0;
  private context: 'live' | 'lost' | 'failed' = 'live';
  private gl: { renderer: string | null; software: boolean | null } = { renderer: null, software: null };
  private decode = defaultDecodePath();
  private latestLedger: PlaybackStats | null = null;

  private readonly hub: PerfHub;
  private readonly path: PerfSessionPath = 'live';
  readonly sessionId: number;
  private playing = false;
  private disposed = false;
  private lastActiveAt = 0;
  private readonly sizeChanges = { governor: 0, display: 0 };
  private readonly dropCauses: DropCauseCounts = { phase: 0, mainThread: 0, other: 0, repeat: 0 };
  private readonly rafGaps: number[] = [];
  private timelineFps: number | null = null;
  private readonly opens: DecodeOpenRecord[] = [];
  private readonly lateMs: number[] = [];
  private lateCount = 0;
  private laneSamples = 0;
  private laneBuffered = 0;
  private laneInFlight = 0;
  private readonly laneOldest: number[] = [];
  private laneEvicted = 0;
  private readonly seeks: SeekRecord[] = [];
  private readonly audio: AudioReport = { buffers: 0, secondsDecoded: 0, bytesFetched: 0, clockResyncs: 0, fullFile: 0 };
  private readonly resizeMs: number[] = [];
  private resizeCount = 0;
  private longCount = 0;
  private longBlockingMs = 0;
  private longTop: { durationMs: number; script: string | null }[] = [];
  private observer: { disconnect(): void } | null = null;

  constructor() {
    for (const stage of PERF_STAGES) this.stageSamples.set(stage, []);
    this.hub = PerfHub.install();
    this.sessionId = this.hub.register(this);
  }

  get activity(): { playing: boolean; disposed: boolean; lastActiveAt: number; presented: number } {
    return { playing: this.playing, disposed: this.disposed, lastActiveAt: this.lastActiveAt, presented: this.frames.length };
  }

  info(): PerfSessionInfo {
    return { id: this.sessionId, path: this.path, startedAt: this.startedAt, playing: this.playing, disposed: this.disposed, sizeChanges: { ...this.sizeChanges } };
  }

  summary(): PerfSessionSummary {
    return { ...this.info(), presented: this.frames.length };
  }

  setPlaying(playing: boolean): void {
    if (playing === this.playing) return;
    this.playing = playing;
    this.lastActiveAt = now();
    if (playing) this.observeLongFrames();
    else this.stopObserving();
  }

  private observeLongFrames(): void {
    const Observer = (globalThis as { PerformanceObserver?: typeof PerformanceObserver }).PerformanceObserver;
    if (!Observer || this.observer) return;
    const supported = Observer.supportedEntryTypes ?? [];
    const type = supported.includes('long-animation-frame') ? 'long-animation-frame' : supported.includes('longtask') ? 'longtask' : null;
    if (!type) return;
    try {
      const observer = new Observer((list) => {
        for (const entry of list.getEntries()) this.recordLongFrame(entry as LongFrameEntry);
      });
      observer.observe({ type, buffered: false });
      this.observer = observer;
    } catch {
      this.observer = null;
    }
  }

  private stopObserving(): void {
    this.observer?.disconnect();
    this.observer = null;
  }

  recordLongFrame(entry: LongFrameEntry): void {
    const blocking = typeof entry.blockingDuration === 'number' ? entry.blockingDuration : Math.max(0, entry.duration - 50);
    this.longCount += 1;
    this.longBlockingMs += blocking;
    const script = entry.scripts?.[0];
    const name = script ? scriptOrigin(script.sourceURL) : null;
    this.longTop.push({ durationMs: entry.duration, script: name });
    this.longTop.sort((a, b) => b.durationMs - a.durationMs);
    if (this.longTop.length > MAX_LONG_FRAMES_TOP) this.longTop.length = MAX_LONG_FRAMES_TOP;
  }

  recordDrops(cause: DropCause, count: number): void {
    if (count > 0) this.dropCauses[cause] += count;
  }

  recordRafGap(ms: number): void {
    this.rafGaps.push(ms);
    if (this.rafGaps.length > MAX_STAGE_SAMPLES) this.rafGaps.shift();
  }

  setTimelineFps(fps: number): void {
    this.timelineFps = fps;
  }

  recordOpen(record: DecodeOpenRecord): void {
    this.opens.push(record);
    if (this.opens.length > MAX_OPENS) this.opens.shift();
  }

  recordLateFrame(ms: number): void {
    this.lateCount += 1;
    this.lateMs.push(ms);
    if (this.lateMs.length > MAX_STAGE_SAMPLES) this.lateMs.shift();
  }

  recordLanes(gauges: readonly LaneGauges[]): void {
    for (const gauge of gauges) {
      this.laneSamples += 1;
      this.laneBuffered += gauge.buffered;
      this.laneInFlight += gauge.inFlight;
      this.laneOldest.push(gauge.oldestInFlightMs);
      if (this.laneOldest.length > MAX_STAGE_SAMPLES) this.laneOldest.shift();
      this.laneEvicted = Math.max(this.laneEvicted, gauge.evictedUndisplayed);
    }
  }

  recordSeek(record: SeekRecord): void {
    this.seeks.push(record);
    if (this.seeks.length > MAX_SEEKS) this.seeks.shift();
  }

  recordAudioBuffer(record: AudioBufferRecord): void {
    this.audio.buffers += 1;
    this.audio.secondsDecoded += record.seconds;
    this.audio.bytesFetched += record.bytes;
  }

  recordClockResync(): void {
    this.audio.clockResyncs += 1;
  }

  recordAudioFullFile(): void {
    this.audio.fullFile += 1;
  }

  recordResize(ms: number): void {
    this.resizeCount += 1;
    this.resizeMs.push(ms);
    if (this.resizeMs.length > MAX_STAGE_SAMPLES) this.resizeMs.shift();
  }

  setSourceProbe(info: DecodeSourceInfo, probe: { assetKind: 'proxy' | 'original' | 'unknown'; keyframeDistanceSec: number | null }): void {
    this.decode = {
      ...this.decode,
      sources: this.decode.sources.map((source) => (source.codec === info.codec && source.decoderConfig === info.decoderConfig ? { ...source, ...probe } : source)),
    };
  }

  dispose(): void {
    this.setPlaying(false);
    this.stopObserving();
    this.disposed = true;
    this.hub.retire();
  }

  recordSizeChange(source: 'governor' | 'display'): void {
    this.sizeChanges[source] += 1;
  }

  recordFrame(sample: FrameRecord): void {
    const { ledger, ...rest } = sample;
    this.frames.push({ ...rest, undrawn: rest.undrawn ?? { overlayNotRastered: 0, noPicture: 0 }, t: now() });
    if (this.frames.length > MAX_FRAME_SAMPLES) this.frames.shift();
    this.governorSamples.push({ t: this.frames[this.frames.length - 1]!.t, scale: sample.governorScale });
    if (this.governorSamples.length > MAX_FRAME_SAMPLES) this.governorSamples.shift();
    this.lastActiveAt = this.frames[this.frames.length - 1]!.t;
    if (ledger) this.latestLedger = ledger;
  }

  recordStage(stage: PerfStage, ms: number): void {
    const values = this.stageSamples.get(stage);
    if (!values) return;
    values.push(ms);
    if (values.length > MAX_STAGE_SAMPLES) values.shift();
  }

  recordGovernorStep(): void {
    this.stepDowns += 1;
  }

  recordContext(state: 'live' | 'lost' | 'failed'): void {
    this.context = state;
  }

  setGl(renderer: string | null, software: boolean | null): void {
    this.gl = { renderer, software };
  }

  setDecode(info: DecodeSourceInfo): void {
    this.decode = {
      ...this.decode,
      path: info.path,
      worker: info.path === 'worker',
      codec: info.codec,
      decoderConfig: info.decoderConfig,
      codecParameterString: info.codecParameterString,
    };
    const known = this.decode.sources.some((source) => source.codec === info.codec && source.decoderConfig === info.decoderConfig);
    if (!known) this.decode = { ...this.decode, sources: [...this.decode.sources, { path: info.path, codec: info.codec, decoderConfig: info.decoderConfig, support: null }].slice(-MAX_DECODE_SOURCES) };
    void this.probeSupport(info);
  }

  private async probeSupport(info: DecodeSourceInfo): Promise<void> {
    const decoder = (globalThis as { VideoDecoder?: { isConfigSupported(config: unknown): Promise<{ supported?: boolean }> } }).VideoDecoder;
    if (!decoder || !info.codec) return;
    let size: { codedWidth?: number; codedHeight?: number } = {};
    try {
      const parsed = info.decoderConfig ? (JSON.parse(info.decoderConfig) as { codedWidth?: number; codedHeight?: number }) : {};
      size = { codedWidth: parsed.codedWidth, codedHeight: parsed.codedHeight };
    } catch {
      size = {};
    }
    const support: Record<string, boolean | null> = {};
    for (const hint of ['prefer-hardware', 'no-preference', 'prefer-software']) {
      try {
        support[hint] = (await decoder.isConfigSupported({ codec: info.codec, ...size, hardwareAcceleration: hint })).supported === true;
      } catch {
        support[hint] = null;
      }
    }
    this.decode = {
      ...this.decode,
      support,
      sources: this.decode.sources.map((source) => (source.codec === info.codec && source.decoderConfig === info.decoderConfig ? { ...source, support } : source)),
    };
  }

  sampleDecodedFrame(image: CanvasImageSource | null): void {
    if (!image || this.decode.firstFrame) return;
    const VideoFrameCtor = (globalThis as { VideoFrame?: new (...args: never[]) => unknown }).VideoFrame;
    const asFrame = VideoFrameCtor && image instanceof VideoFrameCtor ? (image as unknown as { format?: string; codedWidth?: number; codedHeight?: number; timestamp?: number }) : null;
    if (asFrame) {
      this.decode = {
        ...this.decode,
        firstFrame: {
          kind: 'VideoFrame',
          format: typeof asFrame.format === 'string' ? asFrame.format : null,
          codedWidth: typeof asFrame.codedWidth === 'number' ? asFrame.codedWidth : null,
          codedHeight: typeof asFrame.codedHeight === 'number' ? asFrame.codedHeight : null,
          timestamp: typeof asFrame.timestamp === 'number' ? asFrame.timestamp : null,
        },
      };
      return;
    }
    const sized = image as { width?: number; height?: number };
    this.decode = {
      ...this.decode,
      firstFrame: {
        kind: typeof (globalThis as { ImageBitmap?: unknown }).ImageBitmap !== 'undefined' && image instanceof ImageBitmap ? 'ImageBitmap' : 'CanvasImageSource',
        format: null,
        codedWidth: typeof sized.width === 'number' ? sized.width : null,
        codedHeight: typeof sized.height === 'number' ? sized.height : null,
        timestamp: null,
      },
    };
  }

  report(): PerfReport {
    const n = this.frames.length;
    const sum = (pick: (s: FrameSample) => number) => this.frames.reduce((acc, s) => acc + pick(s), 0);
    const stages = Object.fromEntries(PERF_STAGES.map((stage) => [stage, stageSummary(this.stageSamples.get(stage) ?? [])])) as Record<PerfStage, StageSummary>;
    const last = this.frames[this.frames.length - 1];
    const achievedFps = this.latestLedger?.achievedFps ?? achievedFpsFrom(this.frames);
    return {
      enabled: true,
      startedAt: this.startedAt,
      durationMs: now() - this.startedAt,
      context: this.context,
      frames: {
        presented: n,
        repeated: this.latestLedger?.repeatedFrames ?? sum((s) => s.repeats),
        droppedSlots: this.latestLedger?.droppedFrames ?? 0,
        achievedFps,
        activeLayersAvg: n === 0 ? 0 : sum((s) => s.activeLayers) / n,
        drawnLayersAvg: n === 0 ? 0 : sum((s) => s.drawnLayers) / n,
        undrawnLayers: { overlayNotRastered: sum((s) => s.undrawn.overlayNotRastered), noPicture: sum((s) => s.undrawn.noPicture) },
        uploadsPerFrame: n === 0 ? 0 : sum((s) => s.uploads) / n,
        drawCallsPerFrame: n === 0 ? 0 : sum((s) => s.drawCalls) / n,
        samples: [...this.frames],
      },
      stages,
      governor: {
        scale: last?.governorScale ?? 1,
        stepDowns: this.stepDowns,
        samples: [...this.governorSamples],
      },
      decode: {
        ...this.decode,
        opens: this.opens.map((open) => ({ ...open })),
        lateFrames: { count: this.lateCount, p50Ms: p50(this.lateMs), p95Ms: p95(this.lateMs) },
        lanes: {
          samples: this.laneSamples,
          bufferedAvg: this.laneSamples === 0 ? 0 : this.laneBuffered / this.laneSamples,
          inFlightAvg: this.laneSamples === 0 ? 0 : this.laneInFlight / this.laneSamples,
          oldestInFlightMsP95: p95(this.laneOldest),
          evictedUndisplayed: this.laneEvicted,
        },
      },
      gl: this.gl,
      session: this.info(),
      sessions: this.hub.summaries(),
      drops: { byCause: { ...this.dropCauses } },
      clock: clockReport(this.rafGaps, this.timelineFps),
      longFrames: { count: this.longCount, totalBlockingMs: this.longBlockingMs, top: this.longTop.map((entry) => ({ ...entry })) },
      seeks: this.seeks.map((seek) => ({ ...seek })),
      audio: { ...this.audio },
      resizes: { count: this.resizeCount, msP95: p95(this.resizeMs) },
    };
  }
}

const MAX_RETIRED_SESSIONS = 8;

type PerfActivity = { playing: boolean; disposed: boolean; lastActiveAt: number; presented: number };

/** The session to report: one that is playing, else one that presented frames, then the most recently active. */
function outranks(a: PerfActivity, b: PerfActivity): boolean {
  if (a.playing !== b.playing) return a.playing;
  if (a.presented > 0 !== b.presented > 0) return a.presented > 0;
  return a.lastActiveAt >= b.lastActiveAt;
}

/**
 * What `window.__rbPreviewPerf` is: one object over every preview session of the page. A page can create more
 * than one session (the viewer rebuilds it when its inputs change), and a session created later must not hide the
 * one that is playing. `report()` answers for the session that is playing; else for one that presented frames
 * (the most recently active); else for the latest. A session that never played is never chosen over one that did.
 */
class PerfHub {
  readonly enabled = true;
  private readonly collectors: PreviewPerfCollector[] = [];
  private nextId = 1;

  static install(): PerfHub {
    const scope = globalThis as { __rbPreviewPerf?: unknown };
    const existing = scope.__rbPreviewPerf;
    if (existing instanceof PerfHub) return existing;
    const hub = new PerfHub();
    scope.__rbPreviewPerf = hub;
    return hub;
  }

  register(collector: PreviewPerfCollector): number {
    this.collectors.push(collector);
    return this.nextId++;
  }

  retire(): void {
    const disposed = this.collectors.filter((collector) => collector.activity.disposed);
    const surplus = disposed.length - MAX_RETIRED_SESSIONS;
    if (surplus <= 0) return;
    const idleFirst = [...disposed].sort((a, b) => Number(a.activity.presented > 0) - Number(b.activity.presented > 0) || a.sessionId - b.sessionId);
    for (const collector of idleFirst.slice(0, surplus)) this.collectors.splice(this.collectors.indexOf(collector), 1);
  }

  summaries(): PerfSessionSummary[] {
    return this.collectors.map((collector) => collector.summary());
  }

  report(): PerfReport | null {
    let pick: PreviewPerfCollector | null = null;
    for (const collector of this.collectors) {
      if (!pick || outranks(collector.activity, pick.activity)) pick = collector;
    }
    return pick ? pick.report() : null;
  }
}

function achievedFpsFrom(frames: readonly FrameSample[]): number {
  if (frames.length < 2) return 0;
  const span = frames[frames.length - 1]!.t - frames[0]!.t;
  return span > 0 ? ((frames.length - 1) * 1000) / span : 0;
}

/** True when the page opted in with `?perf=1` or `window.__rbPreviewPerf = true`. */
export function isPreviewPerfEnabled(): boolean {
  const scope = globalThis as { __rbPreviewPerf?: unknown; location?: { search?: string } };
  if (scope.__rbPreviewPerf === true) return true;
  if (typeof scope.__rbPreviewPerf === 'object' && scope.__rbPreviewPerf !== null && (scope.__rbPreviewPerf as { enabled?: boolean }).enabled === true) return true;
  return /(?:^|[?&])perf=1(?:&|$)/.test(scope.location?.search ?? '');
}

export function createPreviewPerfCollector(): PreviewPerfSink {
  return isPreviewPerfEnabled() ? new PreviewPerfCollector() : INERT;
}
