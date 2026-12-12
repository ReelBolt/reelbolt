/** @vitest-environment node */
/**
 * The live session against a recording WebGL2 fake: what the compositor actually draws when a
 * track cuts between two sources and the second one is not decoded yet. The picture of the clip
 * BEFORE the cut must never stand in for the clip after it, and the badge must not say "faithful".
 */

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createLivePreviewSession } from '../live-session';
import { pinInverseColumnMajor } from '../live-geometry';
import { __resetImageSourceCacheForTests } from '../image-source';
import type { DecodedFrame, FrameSource } from '../decoder-pool';
import { previewBadge, viewerNotice, PREPARING_PREVIEW } from '../honesty';
import { parityAtFrame } from '../parity';
import { FakeContext } from './fake-audio-context';
import { assetRef, caption, doc, media, title, track } from '../../__tests__/fixtures';
import type { EditTimeline, MediaClip } from '../../types';

const endFrameCalls = vi.hoisted(() => ({ n: 0 }));
vi.mock('../../transport/navigation', async (importOriginal) => {
  const original = await importOriginal<typeof import('../../transport/navigation')>();
  return {
    ...original,
    timelineEndFrame: (...args: Parameters<typeof original.timelineEndFrame>) => {
      endFrameCalls.n += 1;
      return original.timelineEndFrame(...args);
    },
  };
});

const telemetryFrames = vi.hoisted(() => ({ calls: [] as number[][], on: false }));
vi.mock('../perf-telemetry', async (importOriginal) => {
  const original = await importOriginal<typeof import('../perf-telemetry')>();
  return {
    ...original,
    installPerfTelemetry: (options: Parameters<typeof original.installPerfTelemetry>[0]) =>
      telemetryFrames.on
        ? { sampledFraction: 1, recordFrame: (...args: number[]) => telemetryFrames.calls.push(args), recordGovernorStep: () => undefined, recordSeek: () => undefined, dispose: () => undefined }
        : original.installPerfTelemetry(options),
  };
});

interface Recorder {
  events: string[];
  uploads?: string[];
  storage?: string[];
}

/** A WebGL2 context that records clears and which uploaded picture each quad drew. */
function fakeGl(recorder: Recorder): WebGL2RenderingContext {
  let nextId = 0;
  let bound: { id: number } | null = null;
  const uploaded = new Map<{ id: number }, string>();
  const handlers: Record<string, (...args: unknown[]) => unknown> = {
    createTexture: () => ({ id: ++nextId }),
    bindTexture: (_target, texture) => {
      bound = (texture as { id: number } | null) ?? null;
    },
    texImage2D: (...args) => {
      const image = args[5] as { tag?: string };
      if (bound) uploaded.set(bound, image.tag ?? '?');
      recorder.uploads?.push(image.tag ?? '?');
    },
    texStorage2D: (...args) => {
      recorder.storage?.push(`${args[3]}x${args[4]}`);
    },
    texSubImage2D: (...args) => {
      const image = args[6] as { tag?: string };
      if (bound) uploaded.set(bound, image.tag ?? '?');
      recorder.uploads?.push(image.tag ?? '?');
    },
    clear: () => {
      recorder.events.push('clear');
    },
    drawArrays: () => {
      recorder.events.push(`draw:${bound ? (uploaded.get(bound) ?? 'empty') : 'none'}`);
    },
    getShaderParameter: () => true,
    getProgramParameter: () => true,
    getAttribLocation: () => 0,
    getUniformLocation: (_program, name) => name,
    uniform1f: (name, value) => {
      if (name === 'uMatteFeather') recorder.events.push(`feather:${value}`);
    },
    uniform3f: (name, r, g, b) => {
      if (name === 'uKeyColor') recorder.events.push(`key:${r},${g},${b}`);
    },
    uniformMatrix3fv: (name, _transpose, value) => {
      if (name === 'uInv') recorder.events.push(`pin:${Array.from(value as Float32Array).join(',')}`);
    },
    uniform2f: (name, x, y) => {
      if (name === 'uScale') recorder.events.push(`scale:${x},${y}`);
    },
  };
  return new Proxy({} as WebGL2RenderingContext, {
    get(_target, prop: string) {
      return handlers[prop] ?? (() => ({}));
    },
  });
}

function fakeCanvas(recorder: Recorder): HTMLCanvasElement {
  const gl = fakeGl(recorder);
  return { width: 320, height: 180, getContext: () => gl } as unknown as HTMLCanvasElement;
}

/** A source whose frames carry `tag`; `ready: false` = the decoder never delivers a frame. */
function taggedSource(tag: string, ready = true): FrameSource {
  return {
    getFrame(sourceFrame: number): Promise<DecodedFrame | null> {
      if (!ready) return new Promise(() => undefined);
      return Promise.resolve({ sourceFrame, image: { tag } as unknown as CanvasImageSource, close: () => undefined });
    },
    dispose: () => undefined,
  };
}

const flush = async () => {
  for (let i = 0; i < 10; i++) await new Promise((resolve) => setTimeout(resolve, 0));
};

const montage = doc([
  track('v1', 'video', [
    media('clipA', 0, 30, 0, { assetRef: assetRef(1) }),
    media('clipB', 30, 60, 0, { assetRef: assetRef(2) }),
  ]),
]);
const urlFor = (clip: MediaClip) => `/proxy/${clip.id}`;
const flags = (t: { locked: boolean; enabled: boolean; mute: boolean; solo: boolean }) => ({ locked: t.locked, enabled: t.enabled, mute: t.mute, solo: t.solo });

function playingSession(openB: () => Promise<FrameSource | null>) {
  const recorder: Recorder = { events: [] };
  let clock = 0;
  let pending: ((t: number) => void) | null = null;
  const session = createLivePreviewSession({
    canvas: fakeCanvas(recorder),
    getDoc: () => montage,
    flags,
    proxyUrlFor: urlFor,
    openSource: (url) => (url.endsWith('clipA') ? Promise.resolve(taggedSource('A')) : openB()),
    audioContext: null,
    requestFrame: (cb) => {
      pending = cb;
      return 1;
    },
    cancelFrame: () => {
      pending = null;
    },
    now: () => clock,
  })!;
  return {
    session,
    recorder,
    /** Advances the wall clock to `frame` (30 fps, playing from `from`) and runs one render tick. */
    tickTo(frame: number, from: number) {
      clock = ((frame - from) / 30) * 1000 + 0.5;
      const cb = pending;
      pending = null;
      cb?.(clock);
    },
  };
}

beforeEach(() => {
  vi.stubGlobal('document', { createElement: () => ({ width: 0, height: 0, getContext: () => null }) });
});
afterEach(() => {
  vi.unstubAllGlobals();
});

describe('live session across a cut to another source', () => {
  for (const [name, openB] of [
    ['B still opening', () => new Promise<FrameSource | null>(() => undefined)],
    ['B open, no frame decoded yet', () => Promise.resolve(taggedSource('B', false))],
  ] as const) {
    it(`never draws clip A's picture for clip B and is not "faithful" (${name})`, async () => {
      const { session, recorder, tickTo } = playingSession(openB);
      session.seek(25);
      await flush();
      expect(recorder.events).toContain('draw:A');

      session.play(1);
      await flush();
      tickTo(35, 25);
      await flush();

      const lastClear = recorder.events.lastIndexOf('clear');
      const sinceCut = recorder.events.slice(lastClear + 1);
      expect(lastClear).toBeGreaterThan(recorder.events.indexOf('draw:A'));
      expect(sinceCut).not.toContain('draw:A');

      const missing = session.missingLayers!();
      expect(missing.map((m) => m.itemId)).toEqual(['clipB']);
      const badge = previewBadge(parityAtFrame(montage, 35), { sessionKind: 'live', sessionReason: null, missing, notReady: [] });
      expect(badge.kind).not.toBe('faithful');
      expect(viewerNotice(montage, missing, () => ({ state: 'proxy', url: '/p' }))).toBe(PREPARING_PREVIEW);
      session.dispose();
    });
  }
});

describe('live session over an A/B/A/B montage on one track', () => {
  it('opens each source once however often the track cuts back to it', async () => {
    const abab = doc([
      track('v1', 'video', [
        media('a1', 0, 30, 0, { assetRef: assetRef(1) }),
        media('b1', 30, 60, 0, { assetRef: assetRef(2) }),
        media('a2', 60, 90, 30, { assetRef: assetRef(1) }),
        media('b2', 90, 120, 30, { assetRef: assetRef(2) }),
      ]),
    ]);
    const opens: string[] = [];
    const recorder: Recorder = { events: [] };
    const session = createLivePreviewSession({
      canvas: fakeCanvas(recorder),
      getDoc: () => abab,
      flags,
      proxyUrlFor: (clip) => `/proxy/${clip.assetRef.kind === 'projectFile' ? clip.assetRef.projectFileId : 'x'}`,
      openSource: (url) => {
        opens.push(url);
        return Promise.resolve(taggedSource(url));
      },
      audioContext: null,
      requestFrame: () => 1,
      cancelFrame: () => undefined,
      now: () => 0,
    })!;
    for (const frame of [5, 35, 65, 95, 10, 40]) {
      session.seek(frame);
      await flush();
    }
    expect(opens.length).toBe(2);
    expect(new Set(opens).size).toBe(2);
    session.dispose();
  });
});

describe('live session with a source that fails to open', () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  it('says why in plain words, then retries on its own and shows the clip once it opens', async () => {
    vi.useFakeTimers();
    let clock = 0;
    let failOnce = true;
    const one = doc([track('v1', 'video', [media('clipA', 0, 30, 0, { assetRef: assetRef(1) })])]);
    const recorder: Recorder = { events: [] };
    const session = createLivePreviewSession({
      canvas: fakeCanvas(recorder),
      getDoc: () => one,
      flags,
      proxyUrlFor: urlFor,
      openSource: () => {
        if (failOnce) {
          failOnce = false;
          return Promise.resolve(null);
        }
        return Promise.resolve(taggedSource('A'));
      },
      audioContext: null,
      requestFrame: () => 1,
      cancelFrame: () => undefined,
      now: () => clock,
    })!;
    session.seek(5);
    await vi.advanceTimersByTimeAsync(0);
    const missing = session.missingLayers!();
    expect(missing.map((m) => m.cause)).toEqual(['openFailed']);
    expect(viewerNotice(one, missing, () => ({ state: 'proxy', url: '/p' }))).toMatch(/could not be opened/);
    expect(recorder.events).not.toContain('draw:A');

    clock = 60_000;
    await vi.advanceTimersByTimeAsync(60_000);
    expect(session.missingLayers!()).toEqual([]);
    expect(recorder.events).toContain('draw:A');
    session.dispose();
  });
});

describe('live session with an object mask the render would refuse', () => {
  const run = async (coverageEndSec: number) => {
    const masked = doc([track('v1', 'video', [{ ...media('m', 0, 60, 0, { assetRef: assetRef(1) }), mask: { kind: 'segmentation', analysisStepResultId: 'a1', trackIds: ['g1'], invert: false, featherPx: 0 } } as unknown as MediaClip])]);
    const tracks = [{ trackId: 'g1', label: 'p', firstFrame: 0, lastFrame: 20, fps: 30, coverageEndSec, boxKeyframes: [{ t: 0, x: 0.1, y: 0.1, w: 0.5, h: 0.5 }] }];
    const recorder: Recorder = { events: [] };
    const session = createLivePreviewSession({
      canvas: fakeCanvas(recorder),
      getDoc: () => masked,
      flags,
      proxyUrlFor: urlFor,
      openSource: () => Promise.resolve(taggedSource('M')),
      audioContext: null,
      segmentationTracksFor: (id) => (id === 'a1' ? tracks : undefined),
    })!;
    session.seek(10);
    await flush();
    session.dispose();
    return recorder.events;
  };
  it('draws the clip when the mask covers its whole source span (60 frames = 2 s)', async () => {
    expect(await run(2)).toContain('draw:M');
  });
  it('draws no picture for the clip when the mask ends before its span does', async () => {
    const events = await run(1);
    expect(events.some((e) => e.startsWith('draw:'))).toBe(false);
  });
});

describe('the source width reaches the mask feather', () => {
  const feather = async (sourceWidthFor?: (clip: MediaClip) => number | null) => {
    const masked = doc([track('v1', 'video', [{ ...media('m', 0, 60, 0, { assetRef: assetRef(1) }), mask: { kind: 'segmentation', analysisStepResultId: 'a1', trackIds: ['g1'], invert: false, featherPx: 10 } } as unknown as MediaClip])]);
    const tracks = [{ trackId: 'g1', label: 'p', firstFrame: 0, lastFrame: 59, fps: 30, coverageEndSec: 2, boxKeyframes: [{ t: 0, x: 0.1, y: 0.1, w: 0.5, h: 0.5 }] }];
    const recorder: Recorder = { events: [] };
    const session = createLivePreviewSession({
      canvas: fakeCanvas(recorder),
      getDoc: () => masked,
      flags,
      proxyUrlFor: urlFor,
      openSource: () => Promise.resolve({ getFrame: (sourceFrame: number) => Promise.resolve({ sourceFrame, image: { width: 960, height: 540 } as unknown as CanvasImageSource, close: () => undefined }), dispose: () => undefined }),
      audioContext: null,
      segmentationTracksFor: (id) => (id === 'a1' ? tracks : undefined),
      sourceWidthFor,
    })!;
    session.seek(10);
    await flush();
    session.dispose();
    return recorder.events.filter((e) => e.startsWith('feather:')).map((e) => Number(e.slice(8)));
  };
  it('scales the feather ramp from source pixels to the decoded proxy (960 of 1920 = half)', async () => {
    expect(await feather(() => 1920)).toContain(16); // 3.2 x 10 x 960/1920
  });
  it('leaves it unscaled when the probe width is unknown', async () => {
    expect(await feather(() => null)).toContain(32);
    expect(await feather()).toContain(32);
  });
});

describe('a segmentation-masked layer without a usable matte is shown unmasked (dimmed), not hidden', () => {
  const draws = async (lookup: (id: string) => unknown) => {
    const masked = doc([track('v1', 'video', [{ ...media('m', 0, 60, 0, { assetRef: assetRef(1) }), mask: { kind: 'segmentation', analysisStepResultId: 'a1', trackIds: ['g1'], invert: false, featherPx: 0 } } as unknown as MediaClip])]);
    const recorder: Recorder = { events: [] };
    const session = createLivePreviewSession({
      canvas: fakeCanvas(recorder),
      getDoc: () => masked,
      flags,
      proxyUrlFor: urlFor,
      openSource: () => Promise.resolve(taggedSource('M')),
      audioContext: null,
      segmentationTracksFor: lookup as never,
    })!;
    session.seek(10);
    await flush();
    session.dispose();
    return recorder.events.some((e) => e.startsWith('draw:'));
  };
  const track1 = (boxKeyframes: unknown[]) => [{ trackId: 'g1', label: 'p', firstFrame: 0, lastFrame: 59, fps: 30, coverageEndSec: 2, boxKeyframes }];
  const box = { t: 0, x: 0.1, y: 0.1, w: 0.5, h: 0.5 };

  it('still draws the picture while the tracks are loading (or the fetch failed)', async () => {
    expect(await draws(() => undefined)).toBe(true);
  });
  it('still draws the picture when the tracks carry no box keyframes', async () => {
    expect(await draws((id) => (id === 'a1' ? track1([]) : undefined))).toBe(true);
  });
  it('still draws the layer when the binding is unknown (no coverage served)', async () => {
    expect(await draws((id) => (id === 'a1' ? [{ ...track1([box])[0], coverageEndSec: undefined }] : undefined))).toBe(true);
  });
  it('draws the layer once the tracked boxes are loaded', async () => {
    expect(await draws((id) => (id === 'a1' ? track1([box]) : undefined))).toBe(true);
  });
});

describe('source rotation reaches the decoder', () => {
  it('keys assets by rotation only when non-zero', async () => {
    const { joinAssetKey, splitAssetKey } = await import('../live-session');
    expect(joinAssetKey('/u', 30)).toBe('30|/u');
    expect(joinAssetKey('/u', 30, 0)).toBe('30|/u');
    expect(joinAssetKey('/u', 30, null)).toBe('30|/u');
    expect(joinAssetKey('/u', 30, 90)).toBe('30@90|/u');
    expect(splitAssetKey('30|/u')).toEqual(['/u', '30', 0]);
    expect(splitAssetKey('29.97@270|/a|b')).toEqual(['/a|b', '29.97', 270]);
  });

  const rotationsOpened = async (sourceRotation?: 90) => {
    const clip = { ...media('m', 0, 60, 0, { assetRef: assetRef(1) }), ...(sourceRotation ? { sourceRotation } : {}) } as MediaClip;
    const d = doc([track('v1', 'video', [clip])]);
    const opened: Array<number | undefined> = [];
    const session = createLivePreviewSession({
      canvas: fakeCanvas({ events: [] }),
      getDoc: () => d,
      flags,
      proxyUrlFor: urlFor,
      openSource: (_url, _fps, _w, rotation) => {
        opened.push(rotation);
        return Promise.resolve(taggedSource('M'));
      },
      audioContext: null,
    })!;
    session.seek(10);
    await flush();
    session.dispose();
    return opened;
  };
  it('opens the decoder with the clip rotation', async () => {
    expect(await rotationsOpened(90)).toContain(90);
  });
  it('opens with rotation 0 when the clip has none', async () => {
    const opened = await rotationsOpened();
    expect(opened.length).toBeGreaterThan(0);
    expect(opened.every((r) => r === 0)).toBe(true);
  });
});

describe('adaptive picture size (every effect stays on; the picture gets smaller, then full size again on pause)', () => {
  const longDoc = doc([track('v1', 'video', [media('clipA', 0, 3000, 0, { assetRef: assetRef(1) })])]);

  function adaptiveSession(overrides: Partial<Parameters<typeof createLivePreviewSession>[0]> = {}) {
    const recorder: Recorder = { events: [] };
    const canvas = fakeCanvas(recorder);
    let clock = 0;
    let pending: ((t: number) => void) | null = null;
    let costing = false;
    let costPerCall = 5;
    const session = createLivePreviewSession({
      canvas,
      getDoc: () => longDoc,
      flags,
      proxyUrlFor: urlFor,
      openSource: () => Promise.resolve(taggedSource('A')),
      audioContext: null,
      playbackResolution: 'half',
      requestFrame: (cb) => {
        pending = cb;
        return 1;
      },
      cancelFrame: () => {
        pending = null;
      },
      now: () => {
        const value = clock;
        if (costing) clock += costPerCall;
        return value;
      },
      ...overrides,
    })!;
    let frame = 0;
    let idleMs = 0;
    return {
      session,
      canvas,
      /** Lets wall time pass with nothing playing. */
      idle(ms: number) {
        idleMs += ms;
        clock = (frame / 30) * 1000 + idleMs;
      },
      /** Runs one tick at an exact wall time. */
      async at(ms: number) {
        clock = ms;
        const cb = pending;
        pending = null;
        cb?.(clock);
        await Promise.resolve();
      },
      /** Presents the next frame, `skip` slots after the last one (skip > 0 = that many slots were missed). */
      async step(skip = 0) {
        frame += 1 + skip;
        clock = (frame / 30) * 1000 + idleMs + 0.5;
        const cb = pending;
        pending = null;
        const sampled = clock;
        costPerCall = 5;
        costing = true;
        cb?.(sampled);
        await Promise.resolve();
        costing = false;
      },
      /** Runs one tick at an exact wall time in which the session's own work is long. */
      async heavyAt(ms: number, perCallMs = 5) {
        clock = ms;
        costPerCall = perCallMs;
        const cb = pending;
        pending = null;
        costing = true;
        cb?.(ms);
        await Promise.resolve();
        costing = false;
      },
    };
  }

  describe('the size governor only sees fill-bound skips', () => {
    type Instruments = { report(): { frames: { droppedSlots: number }; drops: { byCause: { phase: number; mainThread: number; other: number } } } };
    const instruments = () => (globalThis as unknown as { __rbPreviewPerf: Instruments }).__rbPreviewPerf.report();
    const slot = 1000 / 30;

    beforeEach(() => {
      (globalThis as unknown as { __rbPreviewPerf?: unknown }).__rbPreviewPerf = true;
    });
    afterEach(() => {
      delete (globalThis as unknown as { __rbPreviewPerf?: unknown }).__rbPreviewPerf;
    });

    it('keeps the picture size through many main-thread stalls, while every skip is still counted', async () => {
      const a = adaptiveSession();
      a.session.seek(0);
      await flush();
      a.session.play(1);
      await flush();
      let at = 0;
      for (let i = 0; i < 120; i++) {
        at += 3.05 * slot;
        await a.at(at);
      }
      expect(a.canvas.width).toBe(960);
      const report = instruments();
      expect(report.drops.byCause.mainThread).toBeGreaterThan(100);
      expect(report.drops.byCause.other).toBe(0);
      expect(report.frames.droppedSlots).toBe(report.drops.byCause.phase + report.drops.byCause.mainThread + report.drops.byCause.other);
    });

    it('still steps down when the session own work is what fills the slots', async () => {
      const a = adaptiveSession();
      a.session.seek(0);
      await flush();
      a.session.play(1);
      await flush();
      let at = 0;
      for (let i = 0; i < 120 && a.canvas.width === 960; i++) {
        at += 3.05 * slot;
        await a.heavyAt(at);
      }
      expect(a.canvas.width).toBeLessThan(960);
      expect(instruments().drops.byCause.other).toBeGreaterThan(0);
    });

    it('counts the stalled slots as time, so a few fill-bound skips among many stalls stay under the bad fraction', async () => {
      const a = adaptiveSession();
      a.session.seek(0);
      await flush();
      a.session.play(1);
      await flush();
      let at = 0;
      for (let cycle = 0; cycle < 60; cycle++) {
        at += 3.05 * slot;
        await a.heavyAt(at);
        for (let i = 0; i < 9; i++) {
          at += 3.05 * slot;
          await a.at(at);
        }
      }
      expect(instruments().drops.byCause.other).toBeGreaterThan(0);
      expect(a.canvas.width).toBe(960);
    });

    it('asks the long-frame watch about exactly the span between the previous tick and this one', async () => {
      const span = 3.05 * slot;
      let tickAt = 0;
      const watch = {
        start: () => undefined,
        stop: () => undefined,
        overlaps: (from: number, to: number) => Math.abs(to - from - span) < 1e-6 && Math.abs(to - tickAt) < 1e-6,
      };
      const a = adaptiveSession({ longFrameWatch: watch });
      a.session.seek(0);
      await flush();
      a.session.play(1);
      await flush();
      let at = 0;
      for (let i = 0; i < 120; i++) {
        at += span;
        tickAt = at;
        await a.heavyAt(at, 1);
      }
      expect(a.canvas.width).toBe(960);
    });

    it('does not step down for a long-animation-frame that covers the gap, even when the tick was busy under a slot', async () => {
      const watch = { start: () => undefined, stop: () => undefined, overlaps: () => true };
      const a = adaptiveSession({ longFrameWatch: watch });
      a.session.seek(0);
      await flush();
      a.session.play(1);
      await flush();
      let at = 0;
      for (let i = 0; i < 120; i++) {
        at += 3.05 * slot;
        await a.heavyAt(at, 1);
      }
      expect(a.canvas.width).toBe(960);
    });
  });

  it('a fixed pick is an exact fraction of the timeline', async () => {
    const { canvas } = adaptiveSession();
    expect([canvas.width, canvas.height]).toEqual([960, 540]);
  });

  it('steps the canvas down while frames are skipped, says so, and is back at full size on pause', async () => {
    const { session, canvas, step } = adaptiveSession();
    session.seek(0);
    await flush();
    session.play(1);
    await flush();
    expect(session.adaptiveQuality).toMatchObject({ scale: 1, atFloor: false });
    // Sustained skips: every presented frame follows two missed slots.
    for (let i = 0; i < 80 && canvas.width === 960; i++) await step(2);
    expect(canvas.width).toBe(720);
    expect(canvas.height).toBe(406);
    expect(session.adaptiveQuality?.scale).toBe(0.75);
    expect(session.reducedQuality).toMatch(/smaller size/);

    session.pause();
    await flush();
    expect([canvas.width, canvas.height]).toEqual([960, 540]);
    expect(session.adaptiveQuality?.scale).toBe(1);
    expect(session.reducedQuality).toBeNull();

    // The next play starts at the size the device needed, without stuttering through the same seconds again.
    session.play(1);
    await flush();
    expect(canvas.width).toBe(720);
  });

  it('keeps the full size while playback keeps up', async () => {
    const { session, canvas, step } = adaptiveSession();
    session.seek(0);
    await flush();
    session.play(1);
    await flush();
    for (let i = 0; i < 300; i++) await step(0);
    expect(canvas.width).toBe(960);
    expect(session.reducedQuality).toBeNull();
  });

  it('adaptive: false pins the size', async () => {
    const { session, canvas, step } = adaptiveSession({ adaptive: false });
    session.seek(0);
    await flush();
    session.play(1);
    await flush();
    for (let i = 0; i < 200; i++) await step(2);
    expect(canvas.width).toBe(960);
    expect(session.adaptiveQuality).toMatchObject({ scale: 1, atFloor: true });
  });

  describe('the page-level perf report', () => {
    type Hub = { report(): { session: { id: number; playing: boolean; disposed: boolean; sizeChanges: { governor: number; display: number } }; frames: { presented: number } } };
    const hub = () => (globalThis as unknown as { __rbPreviewPerf: Hub }).__rbPreviewPerf;

    beforeEach(() => {
      (globalThis as unknown as { __rbPreviewPerf?: unknown }).__rbPreviewPerf = true;
    });
    afterEach(() => {
      delete (globalThis as unknown as { __rbPreviewPerf?: unknown }).__rbPreviewPerf;
    });

    type Instruments = {
      report(): {
        drops: { byCause: { phase: number; mainThread: number; other: number; repeat: number } };
        clock: { timelineFps: number | null; rafGapMaxMs: number };
        seeks: { kind: string; stallMs: number }[];
        resizes: { count: number };
        stages: { overlaySignature: { n: number } };
        decode: { lateFrames: { count: number }; lanes: { samples: number } };
      };
    };
    const instruments = () => (globalThis as unknown as { __rbPreviewPerf: Instruments }).__rbPreviewPerf.report();

    it('records the timeline rate, tick gaps, the signature stage, a cause for every skipped slot, and the resizes that followed', async () => {
      const a = adaptiveSession();
      a.session.seek(0);
      await flush();
      a.session.play(1);
      await flush();
      for (let i = 0; i < 80 && a.canvas.width === 960; i++) await a.step(2);
      const report = instruments();
      expect(report.clock.timelineFps).toBe(30);
      expect(report.clock.rafGapMaxMs).toBeGreaterThan(0);
      expect(report.stages.overlaySignature.n).toBeGreaterThan(0);
      const causes = report.drops.byCause;
      expect(causes.phase + causes.mainThread + causes.other).toBeGreaterThan(0);
      expect(report.resizes.count).toBeGreaterThan(0);
    });

    it('counts a late source frame as a repeat, and times it when it finally arrives', async () => {
      const release: Array<() => void> = [];
      const open = (): Promise<FrameSource> =>
        Promise.resolve({
          getFrame: (n: number) =>
            n < 8
              ? Promise.resolve({ sourceFrame: n, image: { tag: 'A' } as unknown as CanvasImageSource, close: () => undefined })
              : new Promise<DecodedFrame | null>((resolve) => release.push(() => resolve({ sourceFrame: n, image: { tag: 'A' } as unknown as CanvasImageSource, close: () => undefined }))),
          dispose: () => undefined,
        });
      const a = adaptiveSession({ openSource: open });
      a.session.seek(0);
      await flush();
      a.session.play(1);
      await flush();
      for (let i = 0; i < 14; i++) await a.step(0);
      for (const done of release.splice(0)) done();
      await flush();
      expect(instruments().drops.byCause.repeat).toBeGreaterThan(0);
      expect(instruments().decode.lateFrames.count).toBeGreaterThan(0);
      expect(instruments().decode.lanes.samples).toBeGreaterThan(0);
    });

    it('counts a source that cannot be span-decoded in audio.fullFile', async () => {
      vi.stubGlobal('fetch', async () => ({ ok: true, arrayBuffer: async () => new ArrayBuffer(8) }));
      const ctx = new FakeContext() as unknown as { decodeAudioData: () => Promise<unknown> };
      ctx.decodeAudioData = async () => ({ duration: 2, numberOfChannels: 2, sampleRate: 48000, length: 96000 });
      const timeline = doc([
        track('v1', 'video', [media('clipA', 0, 60, 0, { assetRef: assetRef(1) })]),
        track('a1', 'audio', [media('aud1', 0, 60, 0)]),
      ]);
      const session = createLivePreviewSession({
        canvas: fakeCanvas({ events: [] }),
        getDoc: () => timeline,
        flags,
        proxyUrlFor: urlFor,
        openSource: () => Promise.resolve(taggedSource('A')),
        audioContext: ctx as unknown as AudioContext,
        requestFrame: () => 1,
        cancelFrame: () => undefined,
        now: () => 0,
      })!;
      await flush();
      const report = instruments() as unknown as { audio: { fullFile: number; buffers: number } };
      session.dispose();
      expect(report.audio.fullFile).toBe(1);
      expect(report.audio.buffers).toBe(1);
    });

    it('does not count as a phase skip what the cadence lock removes, and still counts a real stall', async () => {
      const slot = 1000 / 30;
      const a = adaptiveSession();
      a.session.seek(0);
      await flush();
      a.session.play(1);
      await flush();
      await a.at(1.9 * slot);
      await a.at(3.05 * slot);
      await a.at(3.95 * slot);
      let report = instruments();
      expect(report.drops.byCause).toMatchObject({ phase: 0, mainThread: 0, other: 0 });
      await a.at(7.1 * slot);
      report = instruments();
      expect(report.drops.byCause.phase + report.drops.byCause.mainThread + report.drops.byCause.other).toBe(3);
      expect(report.drops.byCause.mainThread).toBe(3);
      expect(report.clock.rafGapMaxMs).toBeCloseTo(3.15 * slot, 1);
    });

    it('does not count the time a session was paused as a tick gap after it resumes', async () => {
      const slot = 1000 / 30;
      const a = adaptiveSession();
      a.session.seek(0);
      await flush();
      a.session.play(1);
      await flush();
      await a.at(1.9 * slot);
      await a.at(3.05 * slot);
      a.session.pause();
      await a.at(5000);
      a.session.play(1);
      await flush();
      await a.at(5000 + 1.2 * slot);
      await a.at(5000 + 2.2 * slot);
      const report = instruments();
      expect(report.clock.rafGapMaxMs).toBeLessThan(2 * slot);
      const causes = report.drops.byCause;
      expect(causes.phase + causes.mainThread + causes.other).toBe(0);
    });

    it('records a seek made while playing, away from a loop wrap, as a user seek', async () => {
      const a = adaptiveSession();
      a.session.seek(0);
      await flush();
      a.session.play(1);
      await flush();
      a.session.seek(10);
      await flush();
      a.session.pause();
      a.session.seek(20);
      await flush();
      expect(instruments().seeks.map((seek) => seek.kind)).toEqual(['user', 'user', 'user']);
    });

    it('reads the look-ahead and ceiling override once, only with ?perf=1', async () => {
      const search = (value: string) => Object.defineProperty(globalThis, 'location', { value: { search: value }, configurable: true, writable: true });
      const seen: number[] = [];
      const open = (): Promise<FrameSource> => {
        const source = taggedSource('A');
        return Promise.resolve({
          ...source,
          getFrame: (n: number) => {
            seen.push(n);
            return source.getFrame(n);
          },
        });
      };
      search('?perf=1&lookAhead=2&ceiling=4');
      const a = adaptiveSession({ openSource: open });
      a.session.seek(0);
      await flush();
      await flush();
      expect(Math.max(...seen)).toBeLessThanOrEqual(3);
      search('');
    });

    it('covers the session that is playing even when another session is created afterwards', async () => {
      const playing = adaptiveSession();
      playing.session.seek(0);
      await flush();
      playing.session.play(1);
      await flush();
      for (let i = 0; i < 20; i++) await playing.step(0);
      const playingId = hub().report().session.id;
      const other = adaptiveSession();
      other.session.seek(0);
      await flush();
      const report = hub().report();
      expect(report.session.id).toBe(playingId);
      expect(report.session.playing).toBe(true);
      expect(report.frames.presented).toBeGreaterThan(0);
    });

    it('still reports a session after it was disposed, and no longer calls it playing', async () => {
      const a = adaptiveSession();
      a.session.seek(0);
      await flush();
      a.session.play(1);
      await flush();
      for (let i = 0; i < 10; i++) await a.step(0);
      a.session.dispose();
      const report = hub().report();
      expect(report.frames.presented).toBeGreaterThan(0);
      expect(report.session.playing).toBe(false);
    });

    it('says a session is no longer playing once it is paused, and disposed once it is disposed', async () => {
      const a = adaptiveSession();
      a.session.seek(0);
      await flush();
      a.session.play(1);
      await flush();
      for (let i = 0; i < 5; i++) await a.step(0);
      expect(hub().report().session.playing).toBe(true);
      a.session.pause();
      await flush();
      expect(hub().report().session.playing).toBe(false);
      expect(hub().report().session.disposed).toBe(false);
      a.session.dispose();
      expect(hub().report().session.disposed).toBe(true);
    });

    it('keeps reporting the session that played after it is paused and two idle sessions come and go', async () => {
      const played = adaptiveSession();
      played.session.seek(0);
      await flush();
      played.session.play(1);
      await flush();
      for (let i = 0; i < 8; i++) await played.step(0);
      played.session.pause();
      await flush();
      const first = adaptiveSession();
      played.session.dispose();
      const second = adaptiveSession();
      first.session.dispose();
      second.session.pause();
      expect(hub().report().frames.presented).toBeGreaterThan(0);
    });

    it('separates a size change from the viewer display size from one by the governor', async () => {
      const a = adaptiveSession({ playbackResolution: 'quarter', fitDisplay: { maxLongSide: 854 } });
      a.session.setDisplayLongSide?.(700);
      await flush();
      expect(hub().report().session.sizeChanges).toEqual({ governor: 0, display: 1 });
      a.session.seek(0);
      await flush();
      a.session.play(1);
      await flush();
      for (let i = 0; i < 200 && hub().report().session.sizeChanges.governor === 0; i++) await a.step(2);
      expect(hub().report().session.sizeChanges.governor).toBeGreaterThan(0);
      expect(hub().report().session.sizeChanges.display).toBe(1);
    });
  });

  describe('the step-up wait across restarts of playback', () => {
    type Adaptive = ReturnType<typeof adaptiveSession>;

    async function stepsUntil(a: Adaptive, skip: number, reached: () => boolean, limit: number): Promise<number | null> {
      for (let i = 1; i <= limit; i++) {
        await a.step(skip);
        if (reached()) return i;
      }
      return null;
    }

    async function playUntilSteppedDownTwice(a: Adaptive) {
      a.session.seek(0);
      await flush();
      a.session.play(1);
      await flush();
      expect(await stepsUntil(a, 2, () => a.canvas.width === 720, 200)).not.toBeNull();
      expect(await stepsUntil(a, 0, () => a.canvas.width === 960, 300)).not.toBeNull();
      expect(await stepsUntil(a, 2, () => a.canvas.width === 720, 200)).not.toBeNull();
    }

    const KEPT_WAIT_STEPS_WITHOUT_STEP_UP = 300;
    const STEPS_WITHIN_ONE_BASE_WAIT = 290;

    it('a play that starts right after a stop keeps the wait the failed step-up earned', async () => {
      const a = adaptiveSession();
      await playUntilSteppedDownTwice(a);
      a.session.pause();
      await flush();
      a.idle(0);
      a.session.play(1);
      await flush();
      expect(await stepsUntil(a, 0, () => a.canvas.width === 960, KEPT_WAIT_STEPS_WITHOUT_STEP_UP)).toBeNull();
      expect(await stepsUntil(a, 0, () => a.canvas.width === 960, 300)).not.toBeNull();
    });

    it('a play that starts long after a stop starts the wait over', async () => {
      const a = adaptiveSession();
      await playUntilSteppedDownTwice(a);
      a.session.pause();
      await flush();
      a.idle(5000);
      a.session.play(1);
      await flush();
      expect(await stepsUntil(a, 0, () => a.canvas.width === 960, STEPS_WITHIN_ONE_BASE_WAIT)).not.toBeNull();
    });

    it('a speed change while playing keeps the wait', async () => {
      const a = adaptiveSession();
      await playUntilSteppedDownTwice(a);
      a.idle(0);
      a.session.play(1);
      await flush();
      expect(await stepsUntil(a, 0, () => a.canvas.width === 960, KEPT_WAIT_STEPS_WITHOUT_STEP_UP)).toBeNull();
      expect(await stepsUntil(a, 0, () => a.canvas.width === 960, 300)).not.toBeNull();
    });
  });

  it('Auto draws no larger than the viewer shows the picture, under the device ceiling', async () => {
    const { session, canvas } = adaptiveSession({ playbackResolution: 'quarter', fitDisplay: { maxLongSide: 854 } });
    // Before the viewer is measured: the starting fraction.
    expect([canvas.width, canvas.height]).toEqual([480, 270]);
    session.setDisplayLongSide?.(700);
    await flush();
    expect([canvas.width, canvas.height]).toEqual([800, 450]);
    session.setDisplayLongSide?.(3000);
    await flush();
    expect([canvas.width, canvas.height]).toEqual([854, 480]);
    session.setDisplayLongSide?.(200);
    await flush();
    expect([canvas.width, canvas.height]).toEqual([320, 180]);
  });

  it('a fixed pick ignores the viewer size', async () => {
    const { session, canvas } = adaptiveSession();
    session.setDisplayLongSide?.(300);
    await flush();
    expect(canvas.width).toBe(960);
  });
});

describe('an insert with a chroma matte', () => {
  const quad = { topLeft: { x: 0.1, y: 0.1 }, topRight: { x: 0.9, y: 0.1 }, bottomRight: { x: 0.9, y: 0.9 }, bottomLeft: { x: 0.1, y: 0.9 } };
  async function keyEventsFor(matte: { color: string } | null): Promise<string[]> {
    const insert = { id: 'i1', name: 'Screen', type: 'insertClip', recordIn: 0, recordOut: 30, assetRef: assetRef(1), enabled: true, quad: { value: quad }, matte };
    const withInsert = doc([track('v1', 'video', [insert as never])]);
    const recorder: Recorder = { events: [] };
    const session = createLivePreviewSession({
      canvas: fakeCanvas(recorder),
      getDoc: () => withInsert,
      flags,
      proxyUrlFor: () => '/proxy/insert',
      // A sized picture: the grade pass (where the keyer runs) needs the source's size.
      openSource: () => Promise.resolve({ getFrame: (sourceFrame: number) => Promise.resolve({ sourceFrame, image: { tag: 'I', width: 960, height: 540 } as unknown as CanvasImageSource, close: () => undefined }), dispose: () => undefined }),
      audioContext: null,
      requestFrame: () => 1,
      cancelFrame: () => undefined,
      now: () => 0,
    })!;
    session.seek(5);
    await flush();
    session.dispose();
    return recorder.events.filter((e) => e.startsWith('key:'));
  }

  it('is keyed in the preview with the matte colour, before the warp (as the export does)', async () => {
    expect(await keyEventsFor({ color: '#00ff00' })).toContain('key:0,1,0');
  });
  it('an opaque insert runs no keyer', async () => {
    expect(await keyEventsFor(null)).toEqual([]);
  });
});

describe('a solid-fill insert', () => {
  const quad = { topLeft: { x: 0.1, y: 0.1 }, topRight: { x: 0.9, y: 0.1 }, bottomRight: { x: 0.9, y: 0.9 }, bottomLeft: { x: 0.1, y: 0.9 } };
  async function eventsFor(extra: Record<string, unknown>): Promise<string[]> {
    const insert = { id: 'i1', name: 'Guard', type: 'insertClip', recordIn: 0, recordOut: 30, contentFill: '#102030', enabled: true, quad: { value: quad }, ...extra };
    const withInsert = doc([track('v1', 'video', [insert as never])]);
    const recorder: Recorder = { events: [] };
    const session = createLivePreviewSession({
      canvas: fakeCanvas(recorder),
      getDoc: () => withInsert,
      flags,
      proxyUrlFor: () => null,
      openSource: () => Promise.reject(new Error('no file')),
      audioContext: null,
      requestFrame: () => 1,
      cancelFrame: () => undefined,
      now: () => 0,
    })!;
    session.seek(5);
    await flush();
    session.dispose();
    return recorder.events;
  }

  it('is drawn warped into its quad without opening any file', async () => {
    vi.stubGlobal('document', {
      createElement: () => {
        const canvas = { width: 0, height: 0, tag: 'blank' };
        const ctx = {
          set fillStyle(color: string) {
            canvas.tag = `fill:${color}`;
          },
          fillRect: () => undefined,
        };
        return Object.assign(canvas, { getContext: () => ctx });
      },
    });
    const events = await eventsFor({});
    const inverse = pinInverseColumnMajor([[0.1, 0.1], [0.9, 0.1], [0.9, 0.9], [0.1, 0.9]]);
    expect(inverse).not.toBeNull();
    const warp = `pin:${Array.from(inverse as Float32Array).join(',')}`;
    expect(events).toContain('draw:fill:#102030');
    expect(events).toContain(warp);
  });
  it('is keyed with its matte like an insert with media', async () => {
    expect(await eventsFor({ matte: { color: '#00ff00' } })).toContain('key:0,1,0');
  });
});

describe('a seek while playing keeps the adaptive size (a loop wrap must not resize twice)', () => {
  it('stays at the reduced size across the seek and is full size only on a real pause', async () => {
    const longDoc = doc([track('v1', 'video', [media('clipA', 0, 3000, 0, { assetRef: assetRef(1) })])]);
    const recorder: Recorder = { events: [] };
    const canvas = fakeCanvas(recorder);
    let clock = 0;
    let costing = false;
    let pending: ((t: number) => void) | null = null;
    const session = createLivePreviewSession({
      canvas,
      getDoc: () => longDoc,
      flags,
      proxyUrlFor: urlFor,
      openSource: () => Promise.resolve(taggedSource('A')),
      audioContext: null,
      playbackResolution: 'half',
      requestFrame: (cb) => {
        pending = cb;
        return 1;
      },
      cancelFrame: () => {
        pending = null;
      },
      now: () => {
        const value = clock;
        if (costing) clock += 5;
        return value;
      },
    })!;
    session.seek(0);
    await flush();
    session.play(1);
    await flush();
    let frame = 0;
    for (let i = 0; i < 80 && canvas.width === 960; i++) {
      frame += 3;
      clock = (frame / 30) * 1000 + 0.5;
      const cb = pending;
      pending = null;
      const sampled = clock;
      costing = true;
      (cb as ((t: number) => void) | null)?.(sampled);
      await Promise.resolve();
      costing = false;
    }
    expect(canvas.width).toBe(720);
    const widths: number[] = [];
    const watch = Object.getOwnPropertyDescriptor(canvas, 'width');
    let width = canvas.width;
    Object.defineProperty(canvas, 'width', { configurable: true, get: () => width, set: (v: number) => { width = v; widths.push(v); } });
    session.seek(10);
    await flush();
    expect(widths, 'the seek did not go to full size and back').toEqual([]);
    expect(session.isPlaying()).toBe(true);
    session.pause();
    await flush();
    expect(width).toBe(960);
    if (watch) Object.defineProperty(canvas, 'width', watch);
  });
});

interface OverlayCanvas {
  width: number;
  height: number;
  tag: string;
  nonEmpty: boolean;
  getContext(kind: string): unknown;
}

function fake2dCanvasFactory() {
  const created: OverlayCanvas[] = [];
  const createElement = () => {
    const canvas: OverlayCanvas = {
      width: 0,
      height: 0,
      tag: `overlay-${created.length}`,
      nonEmpty: false,
      getContext: (kind) => (kind === '2d' ? ctx : null),
    };
    const ctx = {
      canvas,
      clearRect: () => {
        canvas.nonEmpty = false;
      },
      fillRect: () => undefined,
      strokeRect: () => undefined,
      fillText: (text: string) => {
        if (text.length > 0) canvas.nonEmpty = true;
      },
      measureText: (text: string) => ({ width: text.length * 8 }),
      save: () => undefined,
      restore: () => undefined,
      translate: () => undefined,
      rotate: () => undefined,
      scale: () => undefined,
      font: '',
      fillStyle: '',
      strokeStyle: '',
      lineWidth: 1,
      globalAlpha: 1,
      textAlign: 'left',
      textBaseline: 'alphabetic',
      lineJoin: 'miter',
    };
    created.push(canvas);
    return canvas;
  };
  return { created, createElement };
}

function overlaySession(
  timeline: EditTimeline,
  options: { source?: FrameSource; fitDisplay?: { maxLongSide: number }; playbackResolution?: 'full' | 'half' | 'quarter'; probeFor?: () => unknown; openSource?: (url: string) => Promise<FrameSource | null> } = {},
) {
  const recorder: Recorder = { events: [], uploads: [] };
  const canvas = fakeCanvas(recorder);
  const documentFake = fake2dCanvasFactory();
  vi.stubGlobal('document', { createElement: documentFake.createElement });
  let clock = 0;
  let costing = false;
  let pending: ((t: number) => void) | null = null;
  const session = createLivePreviewSession({
    canvas,
    getDoc: () => timeline,
    flags,
    proxyUrlFor: urlFor,
    probeFor: options.probeFor as never,
    openSource: options.openSource ?? (() => Promise.resolve(options.source ?? taggedSource('A'))),
    audioContext: null,
    playbackResolution: options.playbackResolution,
    fitDisplay: options.fitDisplay,
    requestFrame: (cb) => {
      pending = cb;
      return 1;
    },
    cancelFrame: () => {
      pending = null;
    },
    now: () => {
      const value = clock;
      if (costing) clock += 5;
      return value;
    },
  })!;
  const tickTo = (target: number, from: number) => {
    clock = ((target - from) / 30) * 1000 + 0.5;
    const cb = pending;
    pending = null;
    const sampled = clock;
    costing = true;
    cb?.(sampled);
    costing = false;
  };
  return { session, recorder, canvas, documentFake, tickTo };
}

const captionLines = doc([
  track('v1', 'video', [media('clipA', 0, 120, 0, { assetRef: assetRef(1) })]),
  track('v2', 'video', [caption('c1', 30, 60, 'Hello')]),
]);

describe('a caption is drawn on every due frame', () => {
  it('is on the compositor on each frame of its window and absent outside it', async () => {
    const { session, recorder, documentFake } = overlaySession(captionLines);
    const overlayTag = documentFake.created[0]!.tag;
    for (let frame = 25; frame <= 65; frame += 1) {
      const before = recorder.events.length;
      session.seek(frame);
      await flush();
      const drewCaption = recorder.events.slice(before).includes(`draw:${overlayTag}`);
      expect(drewCaption, `caption layer at frame ${frame}`).toBe(frame >= 30 && frame < 60);
    }
    session.dispose();
  });

  it('keeps drawing it across a resolution step and uploads the fresh raster', async () => {
    const longCaption = doc([
      track('v1', 'video', [media('clipA', 0, 300, 0, { assetRef: assetRef(1) })]),
      track('v2', 'video', [caption('c1', 0, 300, 'Hello')]),
    ]);
    const { session, recorder, canvas, documentFake, tickTo } = overlaySession(longCaption);
    const overlayTag = documentFake.created[0]!.tag;
    session.seek(0);
    await flush();
    session.play(1);
    await flush();
    let frame = 0;
    for (let i = 0; i < 80 && canvas.width === 960; i += 1) {
      frame += 3;
      tickTo(frame, 0);
      await flush();
    }
    expect(canvas.width, 'the resolution governor stepped down').toBe(720);
    const uploads = recorder.uploads!.filter((tag) => tag === overlayTag).length;
    expect(uploads, 'the re-rasterised caption was uploaded after the size change').toBeGreaterThan(1);
    const before = recorder.events.length;
    tickTo(frame + 3, 0);
    await flush();
    expect(recorder.events.slice(before), 'the next due frame still has the caption').toContain(`draw:${overlayTag}`);
    session.dispose();
  });
});

describe('a paused backward seek always resolves to a picture', () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  const clipDoc = doc([track('v1', 'video', [media('clipA', 0, 120, 0, { assetRef: assetRef(1) })])]);

  it('draws after a transient null frame and never calls it a source with no picture', async () => {
    vi.useFakeTimers();
    const missOnce = new Set([50]);
    const source: FrameSource = {
      endFrame: 120,
      getFrame(sourceFrame) {
        if (missOnce.delete(sourceFrame)) return Promise.resolve(null);
        return Promise.resolve({ sourceFrame, image: { tag: 'A' } as unknown as CanvasImageSource, close: () => undefined });
      },
      dispose: () => undefined,
    };
    const { session, recorder } = overlaySession(clipDoc, { source });
    session.seek(50);
    await vi.advanceTimersByTimeAsync(0);
    expect(session.missingLayers!().map((m) => m.cause)).toEqual(['notDecoded']);
    expect(recorder.events).not.toContain('draw:A');
    await vi.advanceTimersByTimeAsync(500);
    expect(session.missingLayers!()).toEqual([]);
    expect(recorder.events).toContain('draw:A');
    session.dispose();
  });

  it('draws after backward seeks into the middle, the first frame and just after a keyframe, each after one transient miss', async () => {
    vi.useFakeTimers();
    const targets = [80, 10, 40, 0, 33, 5];
    const missed = new Set<number>();
    const source: FrameSource = {
      endFrame: 120,
      getFrame(sourceFrame) {
        if (targets.includes(sourceFrame) && !missed.has(sourceFrame)) {
          missed.add(sourceFrame);
          return Promise.resolve(null);
        }
        return Promise.resolve({ sourceFrame, image: { tag: 'A' } as unknown as CanvasImageSource, close: () => undefined });
      },
      dispose: () => undefined,
    };
    const { session, recorder } = overlaySession(clipDoc, { source });
    for (const frame of targets) {
      const before = recorder.events.length;
      session.seek(frame);
      await vi.advanceTimersByTimeAsync(0);
      await vi.advanceTimersByTimeAsync(500);
      expect(session.missingLayers!(), `no hole after seeking to ${frame}`).toEqual([]);
      expect(recorder.events.slice(before), `a picture after seeking to ${frame}`).toContain('draw:A');
    }
    session.dispose();
  });

  it('calls a request past the source end noFrame, never a transient miss', async () => {
    vi.useFakeTimers();
    const source: FrameSource = {
      endFrame: 30,
      getFrame(sourceFrame) {
        if (sourceFrame >= 30) return Promise.resolve(null);
        return Promise.resolve({ sourceFrame, image: { tag: 'A' } as unknown as CanvasImageSource, close: () => undefined });
      },
      dispose: () => undefined,
    };
    const { session } = overlaySession(clipDoc, { source });
    session.seek(20);
    await vi.advanceTimersByTimeAsync(0);
    expect(session.missingLayers!()).toEqual([]);
    session.seek(40);
    await vi.advanceTimersByTimeAsync(0);
    expect(session.missingLayers!().map((m) => m.cause)).toEqual(['noFrame']);
    await vi.advanceTimersByTimeAsync(2000);
    expect(session.missingLayers!().map((m) => m.cause)).toEqual(['noFrame']);
    session.dispose();
  });
});

describe('a still image clip', () => {
  const stillDoc = doc([
    track('v1', 'video', [media('png', 0, 60, 0, {
      assetRef: assetRef(1),
      transform: { scale: { value: 0.5 } },
      grade: { nodes: [{ id: 'n1', primaries: { exposure: 0.2 } }] },
      effects: [{ type: 'mono', amount: 0.5, enabled: true }],
    })]),
  ]);

  afterEach(() => {
    __resetImageSourceCacheForTests();
  });

  it('draws its decoded picture across its whole span, through the fit/transform/grade/effects lane, and decodes it once', async () => {
    const bitmap = { tag: 'PNG', width: 960, height: 540 };
    const fetchMock = vi.fn(async () => ({ ok: true, blob: async () => ({}) }));
    const decodeMock = vi.fn(async () => bitmap);
    vi.stubGlobal('fetch', fetchMock);
    vi.stubGlobal('createImageBitmap', decodeMock);
    const recorder: Recorder = { events: [] };
    const session = createLivePreviewSession({
      canvas: fakeCanvas(recorder),
      getDoc: () => stillDoc,
      flags,
      proxyUrlFor: () => '/api/png',
      isStillClip: () => true,
      audioContext: null,
      requestFrame: () => 1,
      cancelFrame: () => undefined,
      now: () => 0,
    })!;
    session.seek(5);
    await flush();
    expect(recorder.events).toContain('draw:PNG');
    expect(recorder.events).toContain('scale:0.5,0.5');
    recorder.events.length = 0;
    session.seek(55);
    await flush();
    expect(recorder.events).toContain('draw:PNG');
    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(decodeMock).toHaveBeenCalledTimes(1);
    session.dispose();
  });

  it('draws nothing and reports openFailed when the still cannot be decoded', async () => {
    const fetchMock = vi.fn(async () => ({ ok: true, blob: async () => ({}) }));
    const decodeMock = vi.fn(async () => { throw new Error('decode failed'); });
    vi.stubGlobal('fetch', fetchMock);
    vi.stubGlobal('createImageBitmap', decodeMock);
    const recorder: Recorder = { events: [] };
    const session = createLivePreviewSession({
      canvas: fakeCanvas(recorder),
      getDoc: () => stillDoc,
      flags,
      proxyUrlFor: () => '/api/png',
      isStillClip: () => true,
      audioContext: null,
      requestFrame: () => 1,
      cancelFrame: () => undefined,
      now: () => 0,
    })!;
    session.seek(5);
    await flush();
    expect(session.missingLayers?.()).toContainEqual({ itemId: 'png', trackId: 'v1', cause: 'openFailed' });
    expect(recorder.events).not.toContain('draw:PNG');
    session.dispose();
  });
});

describe('live session occlusion cull under an opaque full-frame cover', () => {
  const stack = doc([
    track('v1', 'video', [media('low', 0, 60, 0, { assetRef: assetRef(1) })]),
    track('v2', 'video', [media('cover', 0, 60, 0, { assetRef: assetRef(2) })]),
  ]);
  const probe = {
    durationSec: 2, fpsNum: 30, fpsDen: 1, width: stack.settings.width, height: stack.settings.height, videoCodec: 'vp9',
    audioCodec: null, container: 'webm', audioChannels: null, audioSampleRateHz: null, bitrateBps: 1, pixFmt: 'yuv420p',
  };

  function coverSession(openCover: () => Promise<FrameSource | null>) {
    const recorder: Recorder = { events: [] };
    const lowFrames: number[] = [];
    const lowSource: FrameSource = {
      getFrame(sourceFrame) {
        lowFrames.push(sourceFrame);
        return Promise.resolve({ sourceFrame, image: { tag: 'low' } as unknown as CanvasImageSource, close: () => undefined });
      },
      dispose: () => undefined,
    };
    const session = createLivePreviewSession({
      canvas: fakeCanvas(recorder),
      getDoc: () => stack,
      flags,
      proxyUrlFor: urlFor,
      probeFor: () => probe,
      openSource: (url) => (url.endsWith('cover') ? openCover() : Promise.resolve(lowSource)),
      audioContext: null,
      requestFrame: () => 1,
      cancelFrame: () => undefined,
      now: () => 0,
    })!;
    return { session, recorder, lowFrames };
  }

  it('draws and decodes every layer while the cover lane is still opening', async () => {
    const { session, lowFrames } = coverSession(() => new Promise<FrameSource | null>(() => undefined));
    session.seek(5);
    await flush();
    expect(lowFrames.length).toBeGreaterThan(0);
    session.dispose();
  });

  it('draws and decodes every layer while the cover lane is open but holds no frame', async () => {
    const { session, lowFrames } = coverSession(() => Promise.resolve(taggedSource('cover', false)));
    session.seek(5);
    await flush();
    session.seek(40);
    await flush();
    expect(lowFrames).toContain(40);
    session.dispose();
  });

  it('neither draws nor decodes the culled lane once the cover holds the frame', async () => {
    const { session, recorder, lowFrames } = coverSession(() => Promise.resolve(taggedSource('cover')));
    session.seek(5);
    await flush();
    session.seek(5);
    await flush();
    recorder.events.length = 0;
    const decodedBefore = lowFrames.length;
    session.seek(5);
    await flush();
    expect(recorder.events).toContain('draw:cover');
    expect(recorder.events).not.toContain('draw:low');
    expect(lowFrames.length).toBe(decodedBefore);
    session.dispose();
  });
});

describe('the perf collector sees a caption layer that is active but not drawn', () => {
  afterEach(() => {
    delete (globalThis as { __rbPreviewPerf?: unknown }).__rbPreviewPerf;
  });

  const perfReportFor = async (timeline: EditTimeline, frame: number, withContext2d = true, source: FrameSource = taggedSource('A')) => {
    (globalThis as { __rbPreviewPerf?: unknown }).__rbPreviewPerf = true;
    const recorder: Recorder = { events: [] };
    let clock = 0;
    let pending: ((t: number) => void) | null = null;
    const documentFake = fake2dCanvasFactory();
    vi.stubGlobal('document', withContext2d ? { createElement: documentFake.createElement } : { createElement: () => ({ width: 0, height: 0, getContext: () => null }) });
    const session = createLivePreviewSession({
      canvas: fakeCanvas(recorder),
      getDoc: () => timeline,
      flags,
      proxyUrlFor: urlFor,
      openSource: () => Promise.resolve(source),
      audioContext: null,
      requestFrame: (cb) => {
        pending = cb;
        return 1;
      },
      cancelFrame: () => {
        pending = null;
      },
      now: () => clock,
    })!;
    session.seek(frame);
    await flush();
    session.play(1);
    await flush();
    clock = 100;
    (pending as ((t: number) => void) | null)?.(clock);
    await flush();
    const report = (globalThis as { __rbPreviewPerf?: { report(): { frames: { activeLayersAvg: number; drawnLayersAvg: number; undrawnLayers: { overlayNotRastered: number; noPicture: number }; samples: readonly { activeLayers: number; drawnLayers: number; undrawn: { overlayNotRastered: number; noPicture: number } }[] } } } }).__rbPreviewPerf!.report();
    session.dispose();
    return report.frames;
  };

  it('counts a drawn caption as drawn', async () => {
    const frames = await perfReportFor(doc([track('v1', 'video', [media('clipA', 0, 120, 0, { assetRef: assetRef(1) })]), track('v2', 'video', [caption('c1', 0, 120, 'Hello')])]), 1);
    expect(frames.activeLayersAvg).toBe(2);
    expect(frames.drawnLayersAvg).toBe(2);
    expect(frames.undrawnLayers.overlayNotRastered).toBe(0);
  });

  it('counts a caption that has no 2D raster surface as active but undrawn', async () => {
    const frames = await perfReportFor(doc([track('v1', 'video', [media('clipA', 0, 120, 0, { assetRef: assetRef(1) })]), track('v2', 'video', [caption('c1', 0, 120, 'Hello')])]), 1, false);
    expect(frames.activeLayersAvg).toBe(2);
    expect(frames.drawnLayersAvg).toBe(1);
    expect(frames.undrawnLayers.overlayNotRastered).toBeGreaterThan(0);
  });

  it('counts every layer of an undrawn overlay run (caption and title) as undrawn', async () => {
    const frames = await perfReportFor(
      doc([
        track('v1', 'video', [media('clipA', 0, 120, 0, { assetRef: assetRef(1) })]),
        track('v2', 'video', [caption('c1', 0, 120, 'Hello')]),
        track('v3', 'video', [title('t1', 0, 120, 'Title')]),
      ]),
      1,
      false,
    );
    expect(frames.samples.length).toBeGreaterThan(0);
    for (const sample of frames.samples) {
      expect(sample.activeLayers).toBe(3);
      expect(sample.undrawn.overlayNotRastered).toBe(2);
      expect(sample.drawnLayers).toBe(1);
    }
  });

  it('counts a clip with no decoded picture as undrawn for no picture', async () => {
    const frames = await perfReportFor(doc([track('v1', 'video', [media('clipA', 0, 120, 0, { assetRef: assetRef(1) })]), track('v2', 'video', [caption('c1', 0, 120, 'Hello')])]), 1, true, { getFrame: () => Promise.resolve(null), dispose: () => undefined });
    expect(frames.undrawnLayers.noPicture).toBeGreaterThan(0);
    for (const sample of frames.samples) {
      expect(sample.undrawn.noPicture).toBe(1);
      expect(sample.drawnLayers).toBe(sample.activeLayers - 1);
    }
  });

  it('passes the drawn count without the undrawn overlay layers to the telemetry', async () => {
    telemetryFrames.on = true;
    telemetryFrames.calls.length = 0;
    try {
      await perfReportFor(doc([track('v1', 'video', [media('clipA', 0, 120, 0, { assetRef: assetRef(1) })]), track('v2', 'video', [caption('c1', 0, 120, 'Hello')])]), 1, false);
    } finally {
      telemetryFrames.on = false;
    }
    expect(telemetryFrames.calls.length).toBeGreaterThan(0);
    for (const [, , visible, drawn] of telemetryFrames.calls) {
      expect(visible).toBe(2);
      expect(drawn).toBe(1);
    }
  });
});

describe('a caption on the top track is drawn on the first presented frame', () => {
  const threeTracks = doc([
    track('v1', 'video', [media('clipA', 0, 120, 0, { assetRef: assetRef(1) })]),
    track('v2', 'video', [media('clipB', 0, 120, 0, { assetRef: assetRef(2) })]),
    track('v3', 'video', [caption('c1', 0, 120, 'Hello')]),
  ]);
  const probe = {
    durationSec: 4, fpsNum: 30, fpsDen: 1, width: threeTracks.settings.width, height: threeTracks.settings.height, videoCodec: 'vp9',
    audioCodec: null, container: 'webm', audioChannels: null, audioSampleRateHz: null, bitrateBps: 1, pixFmt: 'yuv420p',
  };

  for (const [name, withProbe] of [['no cover probed', false], ['an opaque cover under it', true]] as const) {
    it(`uploads and draws it on the first seek, with no toggle (${name})`, async () => {
      const { session, recorder, documentFake } = overlaySession(threeTracks, { probeFor: withProbe ? () => probe : undefined, openSource: (url) => Promise.resolve(taggedSource(url.endsWith('clipA') ? 'low' : 'cover')) });
      const overlayTag = documentFake.created[0]!.tag;
      session.seek(0);
      await flush();
      expect(recorder.uploads, 'the caption canvas reached a texture on the first seek').toContain(overlayTag);
      expect(recorder.events, 'the caption layer was drawn on the first seek').toContain(`draw:${overlayTag}`);
      session.seek(0);
      await flush();
      recorder.events.length = 0;
      recorder.uploads!.length = 0;
      session.seek(0);
      await flush();
      expect(recorder.events, 'the caption layer was drawn').toContain(`draw:${overlayTag}`);
      expect(recorder.events.includes('draw:low'), withProbe ? 'the layer under the cover was not drawn' : 'the layer under is drawn without a cover').toBe(!withProbe);
      session.dispose();
    });
  }
});

describe('texture uploads keep one storage and skip a picture already on the texture', () => {
  const clipDoc = doc([track('v1', 'video', [media('clipA', 0, 120, 0, { assetRef: assetRef(1) })])]);
  const stampedSource = (stampOf: (sourceFrame: number) => number, size: [number, number] = [64, 36]): FrameSource => ({
    getFrame: (sourceFrame) =>
      Promise.resolve({ sourceFrame, image: { tag: 'S', timestamp: stampOf(sourceFrame), displayWidth: size[0], displayHeight: size[1] } as unknown as CanvasImageSource, close: () => undefined }),
    dispose: () => undefined,
  });
  const run = async (source: FrameSource, frames: number[]) => {
    const recorder: Recorder = { events: [], uploads: [], storage: [] };
    const session = createLivePreviewSession({
      canvas: fakeCanvas(recorder),
      getDoc: () => clipDoc,
      flags,
      proxyUrlFor: urlFor,
      openSource: () => Promise.resolve(source),
      audioContext: null,
      requestFrame: () => 1,
      cancelFrame: () => undefined,
      now: () => 0,
    })!;
    for (const frame of frames) {
      session.seek(frame);
      await flush();
    }
    session.dispose();
    return recorder;
  };

  it('uploads a new picture into the same storage', async () => {
    const recorder = await run(stampedSource((f) => f * 1000), [1, 2, 3]);
    expect(recorder.uploads).toHaveLength(3);
    expect(recorder.storage).toEqual(['64x36']);
  });

  it('does not upload again a decoded frame with the same timestamp and size', async () => {
    const recorder = await run(stampedSource(() => 5000), [1, 2, 3]);
    expect(recorder.uploads).toHaveLength(1);
  });

  it('uploads a frame with the same timestamp but another size, in new storage', async () => {
    let size: [number, number] = [64, 36];
    const recorder = await run(
      {
        getFrame: (frame) => {
          const next = frame >= 2 ? ([128, 72] as [number, number]) : size;
          size = next;
          return stampedSource(() => 5000, next).getFrame(frame);
        },
        dispose: () => undefined,
      },
      [1, 2],
    );
    expect(recorder.uploads).toHaveLength(2);
    expect(recorder.storage).toEqual(['64x36', '128x72']);
  });
});

describe('the render tick samples the clock at the animation frame timestamp', () => {
  it('presents the frame of the timestamp it is given, not of the moment it runs', async () => {
    const clipDoc = doc([track('v1', 'video', [media('clipA', 0, 300, 0, { assetRef: assetRef(1) })])]);
    let pending: ((t: number) => void) | null = null;
    const session = createLivePreviewSession({
      canvas: fakeCanvas({ events: [] }),
      getDoc: () => clipDoc,
      flags,
      proxyUrlFor: urlFor,
      openSource: () => Promise.resolve(taggedSource('A')),
      audioContext: null,
      requestFrame: (cb) => {
        pending = cb;
        return 1;
      },
      cancelFrame: () => {
        pending = null;
      },
      now: () => 0,
    })!;
    session.seek(0);
    await flush();
    session.play(1);
    await flush();
    const cb = pending as ((t: number) => void) | null;
    pending = null;
    cb?.(500);
    await flush();
    expect(session.currentFrame()).toBe(15);
    session.dispose();
  });
});

describe('the tick keeps per-frame work off the main thread', () => {
  const clipDoc = doc([track('v1', 'video', [media('clipA', 0, 300, 0, { assetRef: assetRef(1) })])]);
  afterEach(() => {
    delete (globalThis as { __rbE2e?: unknown }).__rbE2e;
  });

  async function playedSession(dataset: Record<string, string>) {
    let pending: ((t: number) => void) | null = null;
    const canvas = Object.assign(fakeCanvas({ events: [] }), { dataset });
    const session = createLivePreviewSession({
      canvas,
      getDoc: () => clipDoc,
      flags,
      proxyUrlFor: urlFor,
      openSource: () => Promise.resolve(taggedSource('A')),
      audioContext: null,
      requestFrame: (cb) => {
        pending = cb;
        return 1;
      },
      cancelFrame: () => {
        pending = null;
      },
      now: () => 0,
    })!;
    session.seek(0);
    await flush();
    session.play(1);
    await flush();
    return {
      session,
      tickAt: async (ms: number) => {
        const cb = pending as ((t: number) => void) | null;
        pending = null;
        cb?.(ms);
        await flush();
      },
    };
  }

  it('walks the document for its end once per document, not once per tick', async () => {
    const { session, tickAt } = await playedSession({});
    endFrameCalls.n = 0;
    for (const ms of [40, 80, 120, 160, 200]) await tickAt(ms);
    expect(endFrameCalls.n).toBe(1);
    session.dispose();
  });

  it('writes the presented-frame attributes only when the e2e flag is on', async () => {
    const off: Record<string, string> = {};
    const first = await playedSession(off);
    await first.tickAt(100);
    expect(off).toEqual({});
    first.session.dispose();

    (globalThis as { __rbE2e?: boolean }).__rbE2e = true;
    const on: Record<string, string> = {};
    const second = await playedSession(on);
    await second.tickAt(100);
    expect(Number(on.presentedCount)).toBeGreaterThan(0);
    expect(on.presentedFrame).toBeDefined();
    second.session.dispose();
  });
});

describe('a hard cut inside one file reuses the outgoing source', () => {
  async function playAcrossCut(secondSourceIn: number) {
    const timeline = doc([
      track('v1', 'video', [
        media('clipA', 0, 60, 0, { assetRef: assetRef(1) }),
        media('clipB', 60, 120, secondSourceIn, { assetRef: assetRef(1) }),
      ]),
    ]);
    const opened: string[] = [];
    const source: FrameSource = {
      getFrame: (sourceFrame) => Promise.resolve({ sourceFrame, image: { tag: `S${sourceFrame}` } as unknown as CanvasImageSource, close: () => undefined }),
      dispose: () => undefined,
    };
    const recorder: Recorder = { events: [] };
    let clock = 0;
    let pending: ((t: number) => void) | null = null;
    const session = createLivePreviewSession({
      canvas: fakeCanvas(recorder),
      getDoc: () => timeline,
      flags,
      proxyUrlFor: () => '/proxy/same',
      openSource: (url) => {
        opened.push(url);
        return Promise.resolve(source);
      },
      audioContext: null,
      requestFrame: (cb) => {
        pending = cb;
        return 1;
      },
      cancelFrame: () => {
        pending = null;
      },
      now: () => clock,
    })!;
    session.seek(40);
    await flush();
    session.play(1);
    await flush();
    const holes: number[] = [];
    for (let target = 41; target <= 75; target += 1) {
      clock = ((target - 40) / 30) * 1000 + 0.5;
      const cb = pending as ((t: number) => void) | null;
      pending = null;
      cb?.(clock);
      await flush();
      if (target >= 60 && (session.missingLayers?.().length ?? 0) > 0) holes.push(target);
    }
    session.dispose();
    return { opened, holes };
  }

  it('opens the file once and shows the incoming clip from its first frame when the cut continues the source', async () => {
    const { opened, holes } = await playAcrossCut(60);
    expect(opened).toHaveLength(1);
    expect(holes).toEqual([]);
  });

  it('opens the incoming clip itself when it jumps ahead in the file beyond what the outgoing lane buffers', async () => {
    const { opened } = await playAcrossCut(60 + 40);
    expect(opened).toHaveLength(2);
  });
});

describe('prewarm follows the measured open time', () => {
  async function openCountsAt(frames: number[], openMs: number) {
    const timeline = doc([
      track('v1', 'video', [media('clipA', 0, 600, 0, { assetRef: assetRef(1) })]),
      track('v2', 'video', [media('clipB', 240, 600, 0, { assetRef: assetRef(1) })]),
    ]);
    let clock = 0;
    let pending: ((t: number) => void) | null = null;
    let opens = 0;
    const session = createLivePreviewSession({
      canvas: fakeCanvas({ events: [] }),
      getDoc: () => timeline,
      flags,
      proxyUrlFor: () => '/proxy/same',
      openSource: () => {
        opens += 1;
        clock += openMs;
        return Promise.resolve(taggedSource('A'));
      },
      audioContext: null,
      requestFrame: (cb) => {
        pending = cb;
        return 1;
      },
      cancelFrame: () => {
        pending = null;
      },
      now: () => clock,
    })!;
    session.seek(90);
    await flush();
    session.play(1);
    await flush();
    const counts: number[] = [];
    const base = clock;
    for (const target of frames) {
      clock = base + ((target - 90) / 30) * 1000 + 0.5;
      const cb = pending as ((t: number) => void) | null;
      pending = null;
      cb?.(clock);
      await flush();
      counts.push(opens);
    }
    session.dispose();
    return counts;
  }

  it('opens each source at its own horizon, not at the slowest one', async () => {
    const timeline = doc([
      track('v1', 'video', [media('clipA', 0, 600, 0, { assetRef: assetRef(1) })]),
      track('v2', 'video', [media('clipB', 240, 600, 0, { assetRef: assetRef(2) })]),
    ]);
    let clock = 0;
    let pending: ((t: number) => void) | null = null;
    const opened: string[] = [];
    const session = createLivePreviewSession({
      canvas: fakeCanvas({ events: [] }),
      getDoc: () => timeline,
      flags,
      proxyUrlFor: urlFor,
      openSource: (url) => {
        opened.push(url);
        clock += url.endsWith('clipA') ? 3000 : 40;
        return Promise.resolve(taggedSource('A'));
      },
      audioContext: null,
      requestFrame: (cb) => {
        pending = cb;
        return 1;
      },
      cancelFrame: () => {
        pending = null;
      },
      now: () => clock,
    })!;
    session.seek(90);
    await flush();
    session.play(1);
    await flush();
    const base = clock;
    const seen: number[] = [];
    for (const target of [150, 200, 210]) {
      clock = base + ((target - 90) / 30) * 1000 + 0.5;
      const cb = pending as ((t: number) => void) | null;
      pending = null;
      cb?.(clock);
      await flush();
      seen.push(opened.filter((url) => url.endsWith('clipB')).length);
    }
    session.dispose();
    expect(seen).toEqual([0, 0, 1]);
  });

  it('opens a slow source earlier than a quick one', async () => {
    const quick = await openCountsAt([100, 150, 200, 210], 40);
    expect(quick).toEqual([1, 1, 1, 2]);
    const slow = await openCountsAt([100, 150, 200, 210], 3000);
    expect(slow[1]).toBe(2);
  });
});

describe('a loop wrap during play skips the paused present and the pre-roll when the loop-in frames are ready', () => {
  afterEach(() => {
    delete (globalThis as { __rbPreviewPerf?: unknown }).__rbPreviewPerf;
  });

  async function loopSession(tickFrames: number[]) {
    (globalThis as { __rbPreviewPerf?: unknown }).__rbPreviewPerf = true;
    const timeline = doc([
      track('v1', 'video', [media('clipA', 0, 60, 0, { assetRef: assetRef(1) }), media('clipB', 60, 120, 0, { assetRef: assetRef(2) })]),
    ]);
    const recorder: Recorder = { events: [] };
    let clock = 0;
    let pending: ((t: number) => void) | null = null;
    let cancelled = 0;
    const session = createLivePreviewSession({
      canvas: fakeCanvas(recorder),
      getDoc: () => timeline,
      flags,
      proxyUrlFor: urlFor,
      getPlayRange: () => ({ inFrame: 0, outFrame: 110, loop: true }),
      openSource: (url) => Promise.resolve(taggedSource(url.endsWith('clipA') ? 'A' : 'B')),
      audioContext: null,
      requestFrame: (cb) => {
        pending = cb;
        return 1;
      },
      cancelFrame: () => {
        cancelled += 1;
        pending = null;
      },
      now: () => clock,
    })!;
    session.seek(70);
    await flush();
    session.play(1);
    await flush();
    const base = clock;
    for (const target of tickFrames) {
      clock = base + ((target - 70) / 30) * 1000 + 0.5;
      const cb = pending as ((t: number) => void) | null;
      pending = null;
      cb?.(clock);
      await flush();
    }
    return { session, recorder, cancelled: () => cancelled };
  }

  const seeksOf = () => (globalThis as { __rbPreviewPerf?: { report(): { seeks: Array<{ kind: string; stallMs: number; prerollMs: number }> } } }).__rbPreviewPerf!.report().seeks;

  it('presents the loop-in frame at once and keeps playing', async () => {
    const { session, recorder, cancelled } = await loopSession([75, 80]);
    const before = recorder.events.length;
    const cancelledBefore = cancelled();
    session.seek(0);
    expect(recorder.events.slice(before)).toContain('draw:A');
    expect(session.isPlaying()).toBe(true);
    expect(cancelled()).toBe(cancelledBefore);
    await flush();
    const loops = seeksOf().filter((seek) => seek.kind === 'loop');
    expect(loops.length).toBeGreaterThan(0);
    expect(loops[loops.length - 1]).toMatchObject({ prerollMs: 0 });
    session.dispose();
  });

  it('takes the stop path when the loop-in lane is open but has not decoded the loop-in frame', async () => {
    (globalThis as { __rbPreviewPerf?: unknown }).__rbPreviewPerf = true;
    const timeline = doc([track('v1', 'video', [media('clipA', 0, 60, 0, { assetRef: assetRef(1) }), media('clipB', 60, 120, 0, { assetRef: assetRef(2) })])]);
    let clock = 0;
    let pending: ((t: number) => void) | null = null;
    let cancelled = 0;
    const withoutFirstFrame = (): FrameSource => ({
      getFrame: (sourceFrame) => (sourceFrame === 0 ? new Promise(() => undefined) : Promise.resolve({ sourceFrame, image: { tag: 'A' } as unknown as CanvasImageSource, close: () => undefined })),
      dispose: () => undefined,
    });
    const session = createLivePreviewSession({
      canvas: fakeCanvas({ events: [] }),
      getDoc: () => timeline,
      flags,
      proxyUrlFor: urlFor,
      getPlayRange: () => ({ inFrame: 0, outFrame: 110, loop: true }),
      openSource: (url) => Promise.resolve(url.endsWith('clipA') ? withoutFirstFrame() : taggedSource('B')),
      audioContext: null,
      requestFrame: (cb) => {
        pending = cb;
        return 1;
      },
      cancelFrame: () => {
        cancelled += 1;
        pending = null;
      },
      now: () => clock,
    })!;
    session.seek(70);
    await flush();
    session.play(1);
    await flush();
    for (const target of [75, 80]) {
      clock = ((target - 70) / 30) * 1000 + 0.5;
      const cb = pending as ((t: number) => void) | null;
      pending = null;
      cb?.(clock);
      await flush();
    }
    const before = cancelled;
    session.seek(0);
    expect(cancelled).toBeGreaterThan(before);
    session.dispose();
  });

  it('records a seek inside the loop that is not the wrap as a user seek', async () => {
    const { session } = await loopSession([75, 80]);
    session.seek(1);
    await flush();
    const kinds = seeksOf().map((seek) => seek.kind);
    expect(kinds[kinds.length - 1]).not.toBe('loop');
    session.dispose();
  });

  it('takes the stop, present and pre-roll path when the loop-in frames are not ready', async () => {
    const { session, recorder, cancelled } = await loopSession([72]);
    const before = recorder.events.length;
    const cancelledBefore = cancelled();
    session.seek(0);
    expect(recorder.events.slice(before)).not.toContain('draw:A');
    expect(cancelled()).toBeGreaterThan(cancelledBefore);
    await flush();
    expect(recorder.events.slice(before)).toContain('draw:A');
    expect(session.isPlaying()).toBe(true);
    session.dispose();
  });
});

describe('a starved tick that jumps past the end of the timeline while looping', () => {
  it('restarts from the loop-in frame and keeps advancing instead of sticking at the last frame', async () => {
    const timeline = doc([track('v1', 'video', [media('clipA', 0, 60, 0, { assetRef: assetRef(1) }), media('clipB', 60, 120, 0, { assetRef: assetRef(2) })])]);
    let clock = 0;
    let pending: ((t: number) => void) | null = null;
    const session = createLivePreviewSession({
      canvas: fakeCanvas({ events: [] }),
      getDoc: () => timeline,
      flags,
      proxyUrlFor: urlFor,
      getPlayRange: () => ({ inFrame: 20, outFrame: 50, loop: true }),
      openSource: (url) => Promise.resolve(taggedSource(url.endsWith('clipA') ? 'A' : 'B')),
      audioContext: null,
      requestFrame: (cb) => {
        pending = cb;
        return 1;
      },
      cancelFrame: () => {
        pending = null;
      },
      now: () => clock,
    })!;
    session.subscribe(() => {
      if (session.isPlaying()) return;
      session.seek(20);
      session.play(1);
    });
    const tickAt = async (ms: number) => {
      clock = ms;
      const cb = pending as ((t: number) => void) | null;
      pending = null;
      cb?.(clock);
      await flush();
    };
    session.seek(47);
    await flush();
    session.play(1);
    await flush();
    await tickAt(10_000);
    await flush();
    expect(session.isPlaying()).toBe(true);
    expect(session.currentFrame()).toBeLessThan(50);
    const restartedAt = clock;
    await tickAt(restartedAt + 500);
    expect(session.currentFrame()).toBeGreaterThan(20);
    expect(session.currentFrame()).toBeLessThan(50);
    session.dispose();
  });
});

describe('pausing on a frame that was never decoded while playing', () => {
  it('draws the frame once it decodes instead of leaving the viewer on its black placeholder', async () => {
    const timeline = doc([track('v1', 'video', [media('clipA', 0, 120, 0, { assetRef: assetRef(1) })])]);
    const recorder: Recorder = { events: [] };
    let clock = 0;
    let pending: ((t: number) => void) | null = null;
    const waiting: Array<() => void> = [];
    let starved = true;
    const source: FrameSource = {
      getFrame: (sourceFrame) =>
        starved && sourceFrame >= 30
          ? new Promise((resolve) => waiting.push(() => resolve({ sourceFrame, image: { tag: 'A' } as unknown as CanvasImageSource, close: () => undefined })))
          : Promise.resolve({ sourceFrame, image: { tag: 'A' } as unknown as CanvasImageSource, close: () => undefined }),
      dispose: () => undefined,
    };
    const session = createLivePreviewSession({
      canvas: fakeCanvas(recorder),
      getDoc: () => timeline,
      flags,
      proxyUrlFor: urlFor,
      openSource: () => Promise.resolve(source),
      audioContext: null,
      requestFrame: (cb) => {
        pending = cb;
        return 1;
      },
      cancelFrame: () => {
        pending = null;
      },
      now: () => clock,
    })!;
    session.seek(0);
    await flush();
    session.play(1);
    await flush();
    recorder.events.length = 0;
    for (const ms of [1200, 1500]) {
      clock = ms;
      const cb = pending as ((t: number) => void) | null;
      pending = null;
      cb?.(clock);
      await flush();
    }
    session.pause();
    const drawsAtPause = recorder.events.filter((event) => event === 'draw:A').length;
    starved = false;
    for (const release of waiting.splice(0)) release();
    await flush();
    expect(recorder.events.filter((event) => event === 'draw:A').length).toBeGreaterThan(drawsAtPause);
    session.dispose();
  });
});

