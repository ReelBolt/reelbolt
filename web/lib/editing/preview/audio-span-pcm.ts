import type { AudioSpan } from './audio-span';

export interface SpanPcm {
  channels: Float32Array[];
  sampleRate: number;
  originSec: number;
  bytes: number;
}

/**
 * Reads one span of a file's audio with the demuxer and returns it as planar float PCM. It touches no Web Audio object, so it
 * runs unchanged in a worker (where there is no AudioBuffer) and on the page. Null when the file has no decodable audio.
 */
export async function decodeSpanPcm(url: string, span: AudioSpan): Promise<SpanPcm | null> {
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
    const planes: Float32Array[][] = [];
    let originSec = span.startSec;
    let sampleRate = 0;
    let channelCount = 0;
    let total = 0;
    for await (const sample of sink.samples(span.startSec, span.endSec)) {
      try {
        if (planes.length === 0) {
          originSec = sample.timestamp;
          sampleRate = sample.sampleRate;
          channelCount = sample.numberOfChannels;
        }
        const frames = sample.numberOfFrames;
        const parts: Float32Array[] = [];
        for (let c = 0; c < channelCount; c++) {
          const plane = new Float32Array(frames);
          sample.copyTo(plane, { planeIndex: Math.min(c, sample.numberOfChannels - 1), format: 'f32-planar' });
          parts.push(plane);
        }
        planes.push(parts);
        total += frames;
      } finally {
        sample.close();
      }
    }
    if (planes.length === 0) return null;
    const channels: Float32Array[] = [];
    for (let c = 0; c < channelCount; c++) {
      const joined = new Float32Array(total);
      let at = 0;
      for (const parts of planes) {
        joined.set(parts[c]!, at);
        at += parts[c]!.length;
      }
      channels.push(joined);
    }
    return { channels, sampleRate, originSec, bytes };
  } catch {
    return null;
  } finally {
    input?.dispose();
  }
}
