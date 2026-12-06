import type { MediaClip } from '../types';

export const AUDIO_SPAN_MARGIN_SEC = 0.5;

export interface AudioSpan {
  startSec: number;
  endSec: number;
}

export interface DecodedSpan {
  buffer: AudioBuffer;
  originSec: number;
  bytes: number;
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

export const decodeSpanWithDemuxer: SpanDecoder = async (url, span, context) => {
  if (typeof globalThis.AudioDecoder === 'undefined') return null;
  let input: { dispose(): void } | null = null;
  try {
    const mediabunny = await import('mediabunny');
    const source = new mediabunny.UrlSource(url);
    let bytes = 0;
    source.onread = (start, end) => {
      bytes += Math.max(0, end - start);
    };
    const opened = new mediabunny.Input({ source, formats: mediabunny.ALL_FORMATS });
    input = opened;
    const track = await opened.getPrimaryAudioTrack();
    if (!track || !(await track.canDecode())) return null;
    const sink = new mediabunny.AudioSampleSink(track);
    const parts: (AudioBuffer | null)[] = [];
    let originSec = span.startSec;
    for await (const sample of sink.samples(span.startSec, span.endSec)) {
      try {
        if (parts.length === 0) originSec = sample.timestamp;
        parts.push(sample.toAudioBuffer());
      } finally {
        sample.close();
      }
    }
    const first = parts[0];
    if (!first) return null;
    const channels = first.numberOfChannels;
    const total = parts.reduce((n, p) => n + (p ? p.length : 0), 0);
    const out = context.createBuffer(channels, total, first.sampleRate);
    let at = 0;
    for (let i = 0; i < parts.length; i++) {
      const p = parts[i]!;
      for (let c = 0; c < channels; c++) out.getChannelData(c).set(p.getChannelData(Math.min(c, p.numberOfChannels - 1)), at);
      at += p.length;
      parts[i] = null;
    }
    return { buffer: out, originSec, bytes };
  } catch {
    return null;
  } finally {
    input?.dispose();
  }
};
