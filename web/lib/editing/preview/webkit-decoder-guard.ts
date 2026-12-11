/**
 * Keeps a decoded picture real on WebKit engines (WebKitGTK, Playwright WebKit, and the WebKit-based
 * desktop webviews).
 *
 * Two behaviours of WebKit's `VideoDecoder` were measured (e2e `webkit-green.spec.ts`, raw WebCodecs):
 *
 *  1. A `VideoFrame` it hands out is not an independent picture. It aliases a pooled decoder buffer, and
 *     `flush()`, `reset()` and `close()` of ANY decoder in the process empty every frame still alive,
 *     clones included (`new VideoFrame(frame)` shares the buffer). An emptied NV12 frame is Y=0, U=V=0,
 *     which draws as solid green. The decoder pool keeps up to 18 decoded frames per lane, so one clip
 *     reaching its end (mediabunny flushes there) painted the frames waiting on screen, and on the next
 *     clip, green.
 *  2. The frames a decoder still holds when `flush()` is called (the last 3 to 7 of a stream) come out of
 *     that `flush()` already empty. Without `flush()` they stay inside the decoder.
 *
 * The decoder here wraps the native one and is registered with mediabunny only on a WebKit engine, only
 * after the track passed `canDecode()`:
 *
 *  - every decoded frame is copied at once into plain memory (`copyTo`, then a `VideoFrame` built from the bytes), so
 *    no frame the viewer holds can be emptied by a later flush, reset or close. A copy through a canvas or an
 *    `ImageBitmap` is not enough: those surfaces are pooled across workers, and clips swapped pictures;
 *  - `flush()` does not call the native `flush()`. It feeds the stream's own last packet again, with timestamps
 *    after the end, until every real packet has produced its frame, drops what the padding produced, then resets
 *    the decoder. Real frames arrive intact.
 *
 * Output order and timestamps follow mediabunny's own WebKit handling (a small reorder queue).
 */

import { isWebKitEngine } from './webkit-engine';
import { CustomVideoDecoder, EncodedPacket, VideoSample, registerDecoder } from 'mediabunny';

const MAX_PADDING_PACKETS = 20;
const PADDING_ROUND = 4;
const PADDING_ROUND_WAIT_MS = 40;
const FLUSH_TIMEOUT_MS = 2000;
const MAX_NATIVE_QUEUE = 3;
const FALLBACK_FRAME_DURATION_US = 33_333;

/** How many padding packets the next round feeds: a round while frames are missing, never past the cap in all. */
export function paddingRound(missingFrames: number, alreadyFed: number): number {
  if (missingFrames <= 0) return 0;
  return Math.max(0, Math.min(PADDING_ROUND, MAX_PADDING_PACKETS - alreadyFed));
}

type Sample = InstanceType<typeof VideoSample>;

let enabled = false;
let registered = false;

class DrainSafeVideoDecoder extends CustomVideoDecoder {
  static supports(): boolean {
    return enabled;
  }

  private decoder: VideoDecoder | null = null;
  private copying: Promise<void> = Promise.resolve();
  private queue: Sample[] = [];
  private packetsFed = 0;
  private framesBack = 0;
  private maxRealTimestampUs = -1;
  private last: EncodedPacket | null = null;
  private closed = false;
  private failed = false;
  private waiters: Array<() => void> = [];

  init(): void {
    this.build();
  }

  private build(): void {
    const decoder = new VideoDecoder({
      output: (frame) => this.onFrame(frame),
      error: (error) => {
        this.failed = true;
        this.onError(error);
        this.wake();
      },
    });
    decoder.addEventListener('dequeue', () => this.wake());
    decoder.configure(this.config);
    this.decoder = decoder;
  }

  private wake(): void {
    const waiting = this.waiters;
    this.waiters = [];
    for (const resume of waiting) resume();
  }

  private waitForEvent(ms: number): Promise<void> {
    return new Promise((resolve) => {
      const timer = setTimeout(resolve, ms);
      this.waiters.push(() => {
        clearTimeout(timer);
        resolve();
      });
    });
  }

  async decode(packet: EncodedPacket): Promise<void> {
    const decoder = this.decoder;
    if (!decoder || this.closed || this.failed) return;
    while (decoder.decodeQueueSize > MAX_NATIVE_QUEUE && !this.closed && !this.failed) await this.waitForEvent(100);
    if (this.closed || this.failed) return;
    this.last = packet;
    this.packetsFed += 1;
    this.maxRealTimestampUs = Math.max(this.maxRealTimestampUs, packet.microsecondTimestamp);
    decoder.decode(packet.toEncodedVideoChunk());
  }

  private isPaddingFrame(frame: VideoFrame): boolean {
    return this.maxRealTimestampUs >= 0 && frame.timestamp > this.maxRealTimestampUs;
  }

  private onFrame(frame: VideoFrame): void {
    if (this.closed || this.isPaddingFrame(frame)) {
      frame.close();
      return;
    }
    const copy = this.copyOf(frame);
    this.copying = this.copying.then(() => copy).then(
      (picture) => this.accept(picture),
      (error) => this.fail(error),
    );
  }

  private accept(picture: VideoFrame): void {
    if (this.closed) {
      picture.close();
      return;
    }
    this.framesBack += 1;
    this.enqueue(new VideoSample(picture));
    this.wake();
  }

  private fail(error: unknown): void {
    this.failed = true;
    this.onError(error);
    this.wake();
  }

  private enqueue(sample: Sample): void {
    const newest = this.queue[this.queue.length - 1];
    if (newest && sample.timestamp >= newest.timestamp) this.emitQueued();
    let at = this.queue.length;
    while (at > 0 && (this.queue[at - 1] as Sample).timestamp > sample.timestamp) at -= 1;
    this.queue.splice(at, 0, sample);
  }

  private async copyOf(frame: VideoFrame): Promise<VideoFrame> {
    try {
      const format = frame.format;
      if (!format) throw new Error('webkit-decoder-guard: a decoded frame without a pixel format cannot be copied');
      const bytes = new Uint8Array(frame.allocationSize());
      const layout = await frame.copyTo(bytes);
      const rect = frame.visibleRect;
      return new VideoFrame(bytes, {
        format,
        codedWidth: frame.codedWidth,
        codedHeight: frame.codedHeight,
        timestamp: frame.timestamp,
        duration: frame.duration ?? undefined,
        layout,
        visibleRect: rect ? { x: rect.x, y: rect.y, width: rect.width, height: rect.height } : undefined,
        displayWidth: frame.displayWidth,
        displayHeight: frame.displayHeight,
        colorSpace: frame.colorSpace,
      });
    } finally {
      frame.close();
    }
  }

  private emitQueued(): void {
    const ready = this.queue;
    this.queue = [];
    for (const sample of ready) this.onSample(sample);
  }

  private feedPadding(last: EncodedPacket, count: number, alreadyFed: number): void {
    const durationUs = last.microsecondDuration > 0 ? last.microsecondDuration : FALLBACK_FRAME_DURATION_US;
    for (let i = 1; i <= count; i += 1) {
      this.decoder?.decode(
        new EncodedVideoChunk({
          type: last.type,
          timestamp: this.maxRealTimestampUs + (alreadyFed + i) * durationUs,
          duration: durationUs,
          data: last.data,
        }),
      );
    }
  }

  async flush(): Promise<void> {
    const decoder = this.decoder;
    if (!decoder || this.closed) return;
    const started = performance.now();
    let padded = 0;
    await this.copying;
    while (!this.failed && !this.closed && this.framesBack < this.packetsFed && performance.now() - started < FLUSH_TIMEOUT_MS) {
      const last = this.last;
      const count = paddingRound(this.packetsFed - this.framesBack, padded);
      if (!last || count === 0) {
        await this.waitForEvent(PADDING_ROUND_WAIT_MS * 5);
        break;
      }
      this.feedPadding(last, count, padded);
      padded += count;
      await this.waitForEvent(PADDING_ROUND_WAIT_MS);
      await this.copying;
    }
    await this.copying;
    this.emitQueued();
    this.packetsFed = 0;
    this.framesBack = 0;
    this.maxRealTimestampUs = -1;
    this.last = null;
    if (this.failed || this.closed) return;
    decoder.reset();
    decoder.configure(this.config);
  }

  close(): void {
    this.closed = true;
    for (const sample of this.queue) sample.close();
    this.queue = [];
    this.wake();
    const decoder = this.decoder;
    this.decoder = null;
    if (decoder && decoder.state !== 'closed') decoder.close();
  }
}

/**
 * Registers the decoder with mediabunny on a WebKit engine. Call after `track.canDecode()` said yes: from then on
 * every mediabunny video decode in this realm (page or worker) goes through it. Returns whether it is active.
 */
export function installWebKitDecoderGuard(): boolean {
  if (typeof VideoDecoder === 'undefined' || !isWebKitEngine()) return false;
  enabled = true;
  if (!registered) {
    registered = true;
    registerDecoder(DrainSafeVideoDecoder);
  }
  return true;
}
