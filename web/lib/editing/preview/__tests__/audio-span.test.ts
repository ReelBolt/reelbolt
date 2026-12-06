/** @vitest-environment node */
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AudioGraph } from '../audio-graph';
import { AUDIO_SPAN_MARGIN_SEC, decodeSpanWithDemuxer, planAudioSpan, spanKey, type DecodedSpan, type SpanDecoder } from '../audio-span';
import { FakeContext } from './fake-audio-context';
import { doc, media, track, TRACKS } from '../../__tests__/fixtures';
import type { MediaClip } from '../../types';

afterEach(() => vi.unstubAllGlobals());

const flags = () => ({ enabled: true, mute: false, solo: false, locked: false });

function fakeBuffer(duration: number) {
  const length = Math.round(duration * 48000);
  const data = [new Float32Array(Math.min(length, 8)), new Float32Array(Math.min(length, 8))];
  return { duration, length, sampleRate: 48000, numberOfChannels: 2, getChannelData: (c: number) => data[c] } as unknown as AudioBuffer;
}

function rig(decodeSpan: SpanDecoder, extra: { fullDuration?: number; cacheLimits?: { entries: number; bytes: number } } = {}) {
  const ctx = new FakeContext() as FakeContext & { createBuffer: (c: number, l: number, r: number) => AudioBuffer };
  const starts: { when: number; offset: number; duration: number | undefined }[] = [];
  ctx.createBufferSource = function (this: FakeContext) {
    const node = (FakeContext.prototype.createBufferSource as unknown as () => Record<string, unknown>).call(this);
    node.start = (when: number, offset: number, duration?: number) => starts.push({ when, offset, duration });
    return node as never;
  } as never;
  ctx.createBuffer = (_c, length) => fakeBuffer(length / 48000);
  (ctx as unknown as { decodeAudioData: () => Promise<unknown> }).decodeAudioData = async () => fakeBuffer(extra.fullDuration ?? 20);
  const fetchMock = vi.fn(async () => ({ ok: true, arrayBuffer: async () => new ArrayBuffer(64) }));
  vi.stubGlobal('fetch', fetchMock);
  const onBuffer = vi.fn();
  const onFullFile = vi.fn();
  const decode = vi.fn(decodeSpan);
  const graph = new AudioGraph(ctx as unknown as AudioContext, {
    urlFor: () => '/a.mp4',
    flags,
    dspSupport: { nodes: true, worklet: false },
    decodeSpan: decode,
    onBuffer,
    onFullFile,
    ...(extra.cacheLimits ? { cacheLimits: extra.cacheLimits } : {}),
  });
  return { ctx, graph, starts, fetchMock, onBuffer, onFullFile, decode };
}

const spanResult = (originSec: number, duration: number, bytes = 1234): DecodedSpan => ({ buffer: fakeBuffer(duration), originSec, bytes });
const clip = (extra: Partial<MediaClip> = {}, recordIn = 0, recordOut = 90, sourceIn = 300) => media('c1', recordIn, recordOut, sourceIn, extra);
const play = async (graph: AudioGraph, clips: MediaClip[], from = 0) => graph.play(doc([track(TRACKS.a1, 'audio', clips)]), from, 1);

describe('planAudioSpan', () => {
  it('covers the source the clip uses plus the margin on each side, in whole milliseconds', () => {
    expect(planAudioSpan(clip(), 30)).toEqual({ startSec: 10 - AUDIO_SPAN_MARGIN_SEC, endSec: 13 + AUDIO_SPAN_MARGIN_SEC });
  });
  it('clamps the start at zero', () => {
    expect(planAudioSpan(clip({}, 0, 30, 0), 30)).toEqual({ startSec: 0, endSec: 1 + AUDIO_SPAN_MARGIN_SEC });
  });
  it('scales the used source by the playback rate', () => {
    expect(planAudioSpan(clip({ playbackRate: 2 }), 30)?.endSec).toBe(16.5);
  });
  it('has no plan for a speed ramp, a missing rate or an empty clip', () => {
    expect(planAudioSpan(clip({ speedRamp: { points: [] } as never }), 30)).toBeNull();
    expect(planAudioSpan(clip(), 0)).toBeNull();
    expect(planAudioSpan(clip({}, 10, 10), 30)).toBeNull();
  });
  it('keys by url and span', () => {
    expect(spanKey('/a', { startSec: 1, endSec: 2 })).not.toBe(spanKey('/a', { startSec: 1, endSec: 3 }));
    expect(spanKey('/a', { startSec: 1, endSec: 2 })).not.toBe(spanKey('/b', { startSec: 1, endSec: 2 }));
  });
});

describe('span decoding in the graph', () => {
  it('starts a forward clip at the source position minus the span origin, and never fetches the whole file', async () => {
    const r = rig(async () => spanResult(9.5, 4));
    await play(r.graph, [clip({}, 90, 180, 300)], 90);
    expect(r.starts).toHaveLength(1);
    expect(r.starts[0].offset).toBeCloseTo(0.5, 6);
    expect(r.starts[0].when).toBeCloseTo(0.05, 6);
    expect(r.starts[0].duration).toBeCloseTo(3, 6);
    expect(r.fetchMock).not.toHaveBeenCalled();
    expect(r.onFullFile).not.toHaveBeenCalled();
    expect(r.onBuffer).toHaveBeenCalledWith({ seconds: 4, bytes: 1234 });
  });
  it('joins mid-clip at the same source position as a whole-file decode would', async () => {
    const spanned = rig(async () => spanResult(9.5, 4));
    await play(spanned.graph, [clip()], 30);
    const whole = rig(async () => null);
    await play(whole.graph, [clip()], 30);
    expect(spanned.starts[0].offset + 9.5).toBeCloseTo(whole.starts[0].offset, 6);
    expect(spanned.starts[0].when).toBeCloseTo(whole.starts[0].when, 9);
  });
  it('starts a reversed clip from the reversed span, matching the whole-file reversed offset', async () => {
    const spanned = rig(async () => spanResult(9.5, 4));
    await play(spanned.graph, [clip({ reverse: true })]);
    expect(spanned.starts[0].offset).toBeCloseTo(0.5, 6);
    const whole = rig(async () => null);
    await play(whole.graph, [clip({ reverse: true })]);
    expect(whole.starts[0].offset).toBeCloseTo(20 - 13, 6);
  });
  it('decodes once per (url, span): a replay is cached, a different span decodes again', async () => {
    const r = rig(async () => spanResult(0, 4));
    await play(r.graph, [clip()]);
    await play(r.graph, [clip()]);
    expect(r.decode).toHaveBeenCalledTimes(1);
    await play(r.graph, [clip({}, 0, 90, 600)]);
    expect(r.decode).toHaveBeenCalledTimes(2);
    expect(r.decode.mock.calls[1][1]).toEqual({ startSec: 19.5, endSec: 23.5 });
  });
  it('preload decodes the span, not the file', async () => {
    const r = rig(async () => spanResult(9.5, 4));
    r.graph.preload(doc([track(TRACKS.a1, 'audio', [clip()])]));
    await vi.waitFor(() => expect(r.decode).toHaveBeenCalledTimes(1));
    expect(r.decode.mock.calls[0][1]).toEqual({ startSec: 9.5, endSec: 13.5 });
    expect(r.fetchMock).not.toHaveBeenCalled();
  });
});

describe('a decode that lands after the clock started', () => {
  const lateRig = (landsAtSec: number) => {
    const r = rig(async () => {
      r.ctx.currentTime = landsAtSec;
      return spanResult(9.5, 4);
    });
    return r;
  };
  it('starts the part of the clip still due, at the source position the clock has reached', async () => {
    const r = lateRig(1.5);
    await play(r.graph, [clip()], 0);
    expect(r.starts).toHaveLength(1);
    expect(r.starts[0].offset).toBeCloseTo(0.5 + 1.5, 1);
    expect(r.starts[0].duration).toBeLessThan(1.6);
    expect(r.starts[0].duration).toBeGreaterThan(1.4);
  });
  it('starts nothing when the whole clip has already passed', async () => {
    const r = lateRig(4);
    await play(r.graph, [clip()], 0);
    expect(r.starts).toHaveLength(0);
  });
});

describe('the buffer cache is bounded', () => {
  const docOf = (...clips: MediaClip[]) => doc([track(TRACKS.a1, 'audio', clips)]);
  const other = () => clip({}, 0, 90, 900);

  it('preload drops buffers no clip of the document uses any more, so they decode again when needed', async () => {
    const r = rig(async () => spanResult(0, 4));
    await play(r.graph, [clip()]);
    expect(r.decode).toHaveBeenCalledTimes(1);
    r.graph.preload(docOf(other()));
    await vi.waitFor(() => expect(r.decode).toHaveBeenCalledTimes(2));
    await play(r.graph, [clip()]);
    expect(r.decode).toHaveBeenCalledTimes(3);
  });
  it('keeps what the document still uses', async () => {
    const r = rig(async () => spanResult(0, 4));
    await play(r.graph, [clip()]);
    r.graph.preload(docOf(clip(), other()));
    await vi.waitFor(() => expect(r.decode).toHaveBeenCalledTimes(2));
    await play(r.graph, [clip()]);
    expect(r.decode).toHaveBeenCalledTimes(2);
  });
  it('drops the reversed copy with the clip that used it', async () => {
    const r = rig(async () => spanResult(0, 4));
    const createBuffer = vi.spyOn(r.ctx, 'createBuffer');
    await play(r.graph, [clip({ reverse: true })]);
    expect(createBuffer).toHaveBeenCalledTimes(1);
    r.graph.preload(docOf(other()));
    await play(r.graph, [clip({ reverse: true })]);
    expect(createBuffer).toHaveBeenCalledTimes(2);
  });
  it('evicts the least recently used entry past the entry limit, even when the document uses it', async () => {
    const r = rig(async () => spanResult(0, 4), { cacheLimits: { entries: 2, bytes: Number.MAX_SAFE_INTEGER } });
    const clips = [clip({}, 0, 90, 0), clip({}, 0, 90, 300), clip({}, 0, 90, 600)];
    await play(r.graph, clips);
    expect(r.decode).toHaveBeenCalledTimes(3);
    await vi.waitFor(() => undefined);
    await play(r.graph, clips);
    expect(r.decode).toHaveBeenCalledTimes(4);
  });
  it('keeps the reversed copy of a clip the document still uses', async () => {
    const r = rig(async () => spanResult(0, 4));
    const createBuffer = vi.spyOn(r.ctx, 'createBuffer');
    await play(r.graph, [clip({ reverse: true })]);
    r.graph.preload(docOf(clip({ reverse: true })));
    await play(r.graph, [clip({ reverse: true })]);
    expect(createBuffer).toHaveBeenCalledTimes(1);
  });
  it('a lookup refreshes an entry, so the eviction takes the one used longest ago', async () => {
    const r = rig(async () => spanResult(0, 4), { cacheLimits: { entries: 2, bytes: Number.MAX_SAFE_INTEGER } });
    const [c0, c1, c2] = [clip({}, 0, 90, 0), clip({}, 0, 90, 300), clip({}, 0, 90, 600)];
    await play(r.graph, [c0, c1]);
    await play(r.graph, [c1, c0, c2]);
    expect(r.decode).toHaveBeenCalledTimes(3);
    await play(r.graph, [c0, c2]);
    expect(r.decode).toHaveBeenCalledTimes(3);
  });
  it('evicts past the byte limit', async () => {
    const r = rig(async () => spanResult(0, 4), { cacheLimits: { entries: 99, bytes: 1 } });
    await play(r.graph, [clip()]);
    await play(r.graph, [clip()]);
    expect(r.decode).toHaveBeenCalledTimes(2);
  });
  it('enforces the byte limit when a decode settles, not only on the next retain', async () => {
    const r = rig(async () => spanResult(0, 4), { cacheLimits: { entries: 99, bytes: 1 } });
    const lookup = (r.graph as unknown as { bufferFor: (c: MediaClip, reversed: boolean, fps: number) => Promise<unknown> }).bufferFor.bind(r.graph);
    await lookup(clip(), false, 30);
    await vi.waitFor(() => undefined);
    await lookup(clip(), false, 30);
    expect(r.decode).toHaveBeenCalledTimes(2);
  });
  it('evicts an entry the document does not use before one it does, when the limit is passed', async () => {
    const r = rig(async () => spanResult(0, 4), { cacheLimits: { entries: 2, bytes: Number.MAX_SAFE_INTEGER } });
    const used = [clip({}, 0, 90, 0), clip({}, 0, 90, 300)];
    const unused = clip({}, 0, 90, 600);
    r.graph.preload(docOf(...used));
    await vi.waitFor(() => expect(r.decode).toHaveBeenCalledTimes(2));
    await Promise.resolve();
    await (r.graph as unknown as { bufferFor: (c: MediaClip, reversed: boolean, fps: number) => Promise<unknown> }).bufferFor(unused, false, 30);
    await vi.waitFor(() => undefined);
    r.graph.preload(docOf(...used));
    expect(r.decode).toHaveBeenCalledTimes(3);
  });
  it('keys cannot collide through a crafted url', () => {
    expect(spanKey('/a@1-2', { startSec: 3, endSec: 4 })).not.toBe(spanKey('/a', { startSec: 1, endSec: 2 }));
    expect(spanKey('/a', { startSec: 1, endSec: 2 })).not.toBe('/a@1-2');
    expect(spanKey('/a#reversed', { startSec: 0, endSec: 1 })).not.toBe(JSON.stringify(['reversed', spanKey('/a', { startSec: 0, endSec: 1 })]));
  });
});

describe('the named whole-file fallback', () => {
  it('after a source fails to span-decode, later spans of it go straight to the whole file', async () => {
    const r = rig(async () => null);
    await play(r.graph, [clip()]);
    await play(r.graph, [clip({}, 0, 90, 600)]);
    expect(r.decode).toHaveBeenCalledTimes(1);
    expect(r.fetchMock).toHaveBeenCalledTimes(1);
  });
  it('counts a span decoder that cannot decode, then plays from the whole file', async () => {
    const r = rig(async () => null);
    await play(r.graph, [clip()]);
    expect(r.onFullFile).toHaveBeenCalledTimes(1);
    expect(r.onFullFile).toHaveBeenCalledWith('span-decode-unavailable');
    expect(r.fetchMock).toHaveBeenCalledTimes(1);
    expect(r.starts[0].offset).toBeCloseTo(10, 6);
    expect(r.onBuffer).toHaveBeenCalledWith({ seconds: 20, bytes: 64 });
  });
  it('counts a thrown decoder the same way', async () => {
    const r = rig(async () => {
      throw new Error('boom');
    });
    await play(r.graph, [clip()]);
    expect(r.onFullFile).toHaveBeenCalledWith('span-decode-unavailable');
    expect(r.starts).toHaveLength(1);
  });
  it('counts a clip with no span plan (speed ramp) and never calls the span decoder', async () => {
    const r = rig(async () => spanResult(0, 4));
    await play(r.graph, [clip({ speedRamp: { points: [] } as never })]);
    expect(r.decode).not.toHaveBeenCalled();
    expect(r.onFullFile).toHaveBeenCalledWith('no-span-plan');
  });
  it('shares one whole-file load per url across clips', async () => {
    const r = rig(async () => null);
    await play(r.graph, [clip(), clip({}, 90, 180, 600)]);
    expect(r.fetchMock).toHaveBeenCalledTimes(1);
    expect(r.onFullFile).toHaveBeenCalledTimes(1);
  });
  it('the default demuxer decoder declines when AudioDecoder is missing', async () => {
    vi.stubGlobal('AudioDecoder', undefined);
    expect(await decodeSpanWithDemuxer('/a.mp4', { startSec: 0, endSec: 1 }, new FakeContext() as unknown as AudioContext)).toBeNull();
  });
});
