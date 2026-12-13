/**
 * The demux + decode half of a source: mediabunny over a URL, read forward-sequentially
 * (`sequential-reader.ts`) so each packet is decoded once. It yields `VideoFrame`s.
 *
 * It runs in a Web Worker in the editor (`decode-worker.ts`): `VideoDecoder.configure`, the demuxer's
 * parsing and every decode callback then never wait for the React/UI thread (profiled: opening a decoder
 * at a cut blocked the main thread for 70-150 ms, which was a visible stall at every cut and dissolve),
 * and a busy UI thread cannot starve the decoders. It also runs on the main thread when workers are
 * unavailable (`mediabunny-source.ts` falls back to that). Browser-only, loaded lazily.
 */

import { guardVideoColorSpace } from './colorspace-guard';
import { hardwareHintFor, type HardwareHint } from './decoder-hint';
import { SequentialReader } from './sequential-reader';
import { isWebKitEngine } from './webkit-engine';

/** What a read yields: the decoded `VideoFrame`, or an `ImageBitmap` of it when it was scaled down. The caller closes it. */
export type FrameImage = VideoFrame | ImageBitmap;

export interface MediabunnyReader {
  /**
   * The frame covering `timestamp` (seconds); null when nothing is readable there. With `scaleToWidth`, a frame wider
   * than that is scaled down to it where the read happens (the worker), so a slow graphics stack uploads fewer pixels.
   * A container rotation/flip (phone clips) is honoured: such a frame comes back as a display-oriented `ImageBitmap`.
   * `extraRotation` (clockwise degrees) is applied after the container's, and `scaleToWidth` targets the rotated width.
   */
  read(timestamp: number, scaleToWidth?: number, extraRotation?: Rotation): Promise<FrameImage | null>;
  /** The video track's duration in seconds from container metadata; null when the container did not report one. */
  readonly durationSec: number | null;
  /** The shorter side of the coded picture in pixels; null when unknown. */
  readonly shortSide: number | null;
  /** How many times the sequential reader was (re)started. */
  readonly restarts: number;
  /** Seconds from the first keyframe to the next one; null when the track has a single keyframe or cannot say. */
  keyframeDistanceSec(): Promise<number | null>;
  /** What the browser reported about this source (the chosen decoder config and codec); for the debug perf report. */
  readonly diagnostics: MediabunnyDecoderDiagnostics;
  dispose(): void;
}

/** What is knowable about the decode path from mediabunny + WebCodecs. No hardware-backing flag exists. */
export interface MediabunnyDecoderDiagnostics {
  videoDecoder: boolean;
  codec: string | null;
  /** The chosen `VideoDecoderConfig`'s primitive fields, as JSON (the `description` bytes are omitted). */
  decoderConfig: string | null;
  codecParameterString: string | null;
}

export type Rotation = 0 | 90 | 180 | 270;

/** The slice of mediabunny's `VideoSample` the reader needs. */
interface VideoSampleLike {
  timestamp: number;
  rotation: Rotation;
  flip: boolean;
  displayWidth: number;
  displayHeight: number;
  toVideoFrame(): VideoFrame;
  draw(ctx: OffscreenCanvasRenderingContext2D, dx: number, dy: number, dw: number, dh: number): void;
  close(): void;
}

export interface OrientationPlan {
  /** Output bitmap size. */
  width: number;
  height: number;
  /** Size the sample (already container-oriented) is drawn at, before the extra rotation. */
  drawWidth: number;
  drawHeight: number;
}

/**
 * Whether a read needs an oriented redraw, and at what size. null = the raw VideoFrame path (no container
 * rotation/flip, and the extra rotation is a multiple of 360). `displayWidth/Height` are after container rotation.
 */
export function planOrientation(
  rotation: Rotation,
  flip: boolean,
  extraRotation: Rotation,
  displayWidth: number,
  displayHeight: number,
  scaleToWidth?: number,
): OrientationPlan | null {
  if (rotation === 0 && !flip && extraRotation === 0) return null;
  const swap = extraRotation === 90 || extraRotation === 270;
  const naturalW = swap ? displayHeight : displayWidth;
  const naturalH = swap ? displayWidth : displayHeight;
  const factor = scaleToWidth && scaleToWidth > 0 && naturalW > scaleToWidth * 1.1 ? Math.round(scaleToWidth) / naturalW : 1;
  const width = Math.max(1, Math.round(naturalW * factor));
  const height = Math.max(1, Math.round(naturalH * factor));
  return { width, height, drawWidth: swap ? height : width, drawHeight: swap ? width : height };
}

let warnedNoCanvas = false;

/**
 * The decode path as far as the browser tells it: mediabunny's chosen `VideoDecoderConfig` and codec. WebCodecs
 * exposes no hardware-backing flag, so this says nothing about hardware vs software beyond the config.
 */
async function decodeDiagnostics(hint: HardwareHint | null, track: {
  getDecoderConfig?: () => Promise<VideoDecoderConfig | null>;
  getCodecParameterString?: () => Promise<string | null>;
}): Promise<MediabunnyDecoderDiagnostics> {
  let config: VideoDecoderConfig | null = null;
  let codecParameterString: string | null = null;
  try {
    config = (await track.getDecoderConfig?.()) ?? null;
  } catch {
    config = null;
  }
  try {
    codecParameterString = (await track.getCodecParameterString?.()) ?? null;
  } catch {
    codecParameterString = null;
  }
  const primitive = config
    ? { codec: config.codec, codedWidth: config.codedWidth ?? null, codedHeight: config.codedHeight ?? null, hardwareAcceleration: hint ?? config.hardwareAcceleration ?? null, optimizeForLatency: config.optimizeForLatency ?? null }
    : null;
  return {
    videoDecoder: typeof globalThis.VideoDecoder !== 'undefined',
    codec: config?.codec ?? null,
    decoderConfig: primitive ? JSON.stringify(primitive) : null,
    codecParameterString,
  };
}

/** Draw the sample (container rotation/flip via mediabunny) onto a canvas, then rotate by `extra`; null when no canvas. */
function drawOriented(sample: VideoSampleLike, plan: OrientationPlan, extra: Rotation): ImageBitmap | null {
  if (typeof OffscreenCanvas === 'undefined') {
    if (!warnedNoCanvas) {
      warnedNoCanvas = true;
      console.warn('mediabunny-reader: OffscreenCanvas unavailable; frames are not rotated');
    }
    return null;
  }
  const canvas = new OffscreenCanvas(plan.width, plan.height);
  const ctx = canvas.getContext('2d', { alpha: true });
  if (!ctx) return null;
  if (extra === 90) {
    ctx.translate(plan.width, 0);
    ctx.rotate(Math.PI / 2);
  } else if (extra === 180) {
    ctx.translate(plan.width, plan.height);
    ctx.rotate(Math.PI);
  } else if (extra === 270) {
    ctx.translate(0, plan.height);
    ctx.rotate(-Math.PI / 2);
  }
  sample.draw(ctx, 0, 0, plan.drawWidth, plan.drawHeight);
  return canvas.transferToImageBitmap();
}

export interface MediabunnyInput {
  /** A new sequential reader over the one open container: no metadata fetch, no demux setup, only its own decoder. */
  newReader(): MediabunnyReader;
  readonly readers: number;
}

export async function openMediabunnyInput(url: string): Promise<MediabunnyInput | null> {
  if (typeof globalThis.VideoDecoder === 'undefined') return null;
  guardVideoColorSpace();
  const mediabunny = await import('mediabunny');
  const input = new mediabunny.Input({
    source: new mediabunny.UrlSource(url),
    formats: mediabunny.ALL_FORMATS,
  });

  let track: Awaited<ReturnType<typeof input.getPrimaryVideoTrack>>;
  try {
    track = await input.getPrimaryVideoTrack();
  } catch {
    input.dispose();
    return null;
  }
  if (!track || !(await track.canDecode())) {
    input.dispose();
    return null;
  }

  if (isWebKitEngine()) (await import('./webkit-decoder-guard')).installWebKitDecoderGuard();

  const hint = await hardwareHintFor(track);
  const diagnostics = await decodeDiagnostics(hint, track);
  const softwareDiagnostics = hint === null ? diagnostics : await decodeDiagnostics(null, track);
  let hardwareFailed = false;
  let durationSec: number | null = null;
  try {
    durationSec = (await track.getDurationFromMetadata()) ?? null;
  } catch {
    durationSec = null;
  }
  const shortSide = Math.min(track.displayWidth, track.displayHeight);
  const keyframeProbe = async (): Promise<number | null> => {
    try {
      const packets = new mediabunny.EncodedPacketSink(track);
      const first = await packets.getFirstPacket({ metadataOnly: true });
      if (!first) return null;
      const next = await packets.getNextKeyPacket(first, { metadataOnly: true });
      return next ? next.timestamp - first.timestamp : null;
    } catch {
      return null;
    }
  };
  let readers = 0;
  let inputDisposed = false;
  return {
    get readers() {
      return readers;
    },
    newReader() {
      let hardware = hint !== null && !hardwareFailed;
      let sink: InstanceType<typeof mediabunny.VideoSampleSink>;
      let reader: SequentialReader<VideoSampleLike>;
      let restartsBefore = 0;
      const build = () => {
        sink = new mediabunny.VideoSampleSink(track, { optimizeForLatency: true, ...(hardware ? { hardwareAcceleration: hint! } : {}) });
        const own = sink;
        reader = new SequentialReader<VideoSampleLike>((start) => own.samples(start));
      };
      build();
      readers += 1;
      let readerDisposed = false;
      return {
        durationSec,
        shortSide: Number.isFinite(shortSide) && shortSide > 0 ? shortSide : null,
        get restarts() {
          return restartsBefore + reader.restarts;
        },
        keyframeDistanceSec: keyframeProbe,
        get diagnostics() {
          return hardware ? diagnostics : softwareDiagnostics;
        },
        async read(timestamp, scaleToWidth, extraRotation = 0) {
          const attempt = async (): Promise<FrameImage | null> => {
            let oriented = false;
            const frame = await reader.read<FrameImage>(timestamp, (sample) => {
              const plan = planOrientation(sample.rotation, sample.flip, extraRotation, sample.displayWidth, sample.displayHeight, scaleToWidth);
              if (plan) {
                const bitmap = drawOriented(sample, plan, extraRotation);
                if (bitmap) {
                  oriented = true;
                  return bitmap;
                }
              }
              return sample.toVideoFrame();
            });
            return frame && scaleToWidth && !oriented ? await scaleDown(frame as VideoFrame, scaleToWidth) : frame;
          };
          try {
            return await attempt();
          } catch {
            if (!hardware) return null;
            hardware = false;
            hardwareFailed = true;
            restartsBefore += reader.restarts;
            reader.dispose();
            build();
            try {
              return await attempt();
            } catch {
              return null;
            }
          }
        },
        dispose() {
          if (readerDisposed) return;
          readerDisposed = true;
          reader.dispose();
          readers -= 1;
          if (readers === 0 && !inputDisposed) {
            inputDisposed = true;
            input.dispose();
          }
        },
      };
    },
  };
}

export async function openMediabunnyReader(url: string): Promise<MediabunnyReader | null> {
  const input = await openMediabunnyInput(url);
  return input ? input.newReader() : null;
}

/** A frame wider than ~1.1 x `width` as an ImageBitmap of `width`; otherwise (or when the browser cannot) the frame itself. */
async function scaleDown(frame: VideoFrame, width: number): Promise<FrameImage> {
  const sourceWidth = frame.displayWidth;
  if (width <= 0 || sourceWidth <= width * 1.1 || typeof createImageBitmap !== 'function') return frame;
  try {
    const bitmap = await createImageBitmap(frame, { resizeWidth: Math.round(width), resizeHeight: Math.max(1, Math.round((frame.displayHeight * width) / sourceWidth)), resizeQuality: 'low', premultiplyAlpha: 'none' });
    frame.close();
    return bitmap;
  } catch {
    return frame;
  }
}
