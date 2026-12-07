/**
 * The decode worker: one worker per open asset URL (`worker-source.ts` is the main-thread side). The worker holds one
 * container (`Input`) and one sequential reader per `readerId`, so a second clip cut from the same file asks for a new
 * reader instead of fetching and parsing the file again.
 *
 *   main -> worker   { type: 'open', readerId, url }             worker -> main  { type: 'opened', readerId, ok }
 *   main -> worker   { type: 'frame', readerId, id, timestamp }  worker -> main  { type: 'frame', readerId, id, frame }  (VideoFrame, transferred)
 *   main -> worker   { type: 'stats', readerId }                 worker -> main  { type: 'stats', readerId, ... }
 *   main -> worker   { type: 'audioSpan', url, startSec, endSec}  worker -> main  { type: 'audioSpan', pcm }  (the channel planes are transferred; null when the file has no decodable audio)
 *   main -> worker   { type: 'dispose', readerId }               (the reader closes; the container closes with its last reader)
 *
 * Requests of one reader are answered in the order that reader serialises them. A frame that cannot be read is `null`.
 */

import { decodeSpanPcm, type SpanPcm } from './audio-span-pcm';
import { answerCubeLut, type CubeLutWorkerResponse } from '../color/cube-lut-worker';
import { openMediabunnyInput, type FrameImage, type MediabunnyDecoderDiagnostics, type MediabunnyInput, type MediabunnyReader } from './mediabunny-reader';

export type DecodeWorkerRequest =
  | { type: 'open'; readerId: number; url: string; scaleToWidth?: number; rotation?: number }
  | { type: 'frame'; readerId: number; id: number; timestamp: number }
  | { type: 'stats'; readerId: number }
  | { type: 'dispose'; readerId: number }
  | { type: 'audioSpan'; url: string; startSec: number; endSec: number };

export type DecodeWorkerResponse =
  | { type: 'opened'; readerId: number; ok: boolean; durationSec?: number | null; shortSide?: number | null; diagnostics?: MediabunnyDecoderDiagnostics }
  | { type: 'stats'; readerId: number; restarts: number; keyframeDistanceSec: number | null }
  | { type: 'frame'; readerId: number; id: number; frame: FrameImage | null };

export interface AudioSpanReply {
  type: 'audioSpan';
  pcm: SpanPcm | null;
}

interface WorkerScope {
  postMessage(message: DecodeWorkerResponse | CubeLutWorkerResponse | AudioSpanReply, transfer?: Transferable[]): void;
  onmessage: ((event: MessageEvent<DecodeWorkerRequest | string>) => void) | null;
}

interface ReaderEntry {
  reader: Promise<MediabunnyReader | null>;
  scaleToWidth: number | undefined;
  extraRotation: 0 | 90 | 180 | 270;
}

const scope = self as unknown as WorkerScope;
void import('mediabunny').catch(() => undefined);

const entries = new Map<number, ReaderEntry>();
let shared: { url: string; input: Promise<MediabunnyInput | null> } | null = null;

scope.onmessage = (event) => {
  const message = event.data;
  if (typeof message === 'string') {
    // The viewing LUT parser shares this module (see cube-lut-worker.ts): a bare string is the text of a .cube.
    const { reply, transfer } = answerCubeLut(message);
    scope.postMessage(reply, transfer);
    return;
  }
  if (message.type === 'open') {
    const { readerId, url } = message;
    if (!shared || shared.url !== url) shared = { url, input: openMediabunnyInput(url).catch(() => null) };
    const input = shared.input;
    const reader = input.then((opened) => (opened ? opened.newReader() : null));
    entries.set(readerId, {
      reader,
      scaleToWidth: message.scaleToWidth,
      extraRotation: message.rotation === 90 || message.rotation === 180 || message.rotation === 270 ? message.rotation : 0,
    });
    void reader.then((opened) => {
      scope.postMessage({ type: 'opened', readerId, ok: opened !== null, durationSec: opened?.durationSec ?? null, shortSide: opened?.shortSide ?? null, diagnostics: opened?.diagnostics });
    });
  } else if (message.type === 'frame') {
    const { readerId, id, timestamp } = message;
    const entry = entries.get(readerId);
    void (entry ? entry.reader : Promise.resolve(null)).then(async (opened) => {
      const frame = opened && entry ? await opened.read(timestamp, entry.scaleToWidth, entry.extraRotation) : null;
      if (frame) scope.postMessage({ type: 'frame', readerId, id, frame }, [frame as unknown as Transferable]);
      else scope.postMessage({ type: 'frame', readerId, id, frame: null });
    });
  } else if (message.type === 'audioSpan') {
    void decodeSpanPcm(message.url, { startSec: message.startSec, endSec: message.endSec }).then((pcm) => {
      scope.postMessage({ type: 'audioSpan', pcm }, pcm ? pcm.channels.map((plane) => plane.buffer) : []);
    });
  } else if (message.type === 'stats') {
    const { readerId } = message;
    const entry = entries.get(readerId);
    void (entry ? entry.reader : Promise.resolve(null)).then(async (opened) => {
      scope.postMessage({ type: 'stats', readerId, restarts: opened?.restarts ?? 0, keyframeDistanceSec: opened ? await opened.keyframeDistanceSec() : null });
    });
  } else {
    const entry = entries.get(message.readerId);
    entries.delete(message.readerId);
    if (entries.size === 0) shared = null;
    void entry?.reader.then((opened) => opened?.dispose());
  }
};

// Handshake for the LUT loader: it sends the text only once this arrives. The decode client ignores it (no reader id).
scope.postMessage({ ready: true });
