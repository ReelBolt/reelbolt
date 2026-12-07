/** @vitest-environment jsdom */

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createPreviewPerfCollector, isPreviewPerfEnabled, p50, p95 } from '../perf-collector';

/**
 * The preview perf collector is debug-only: with `?perf=1` or `window.__rbPreviewPerf = true` it
 * exposes `window.__rbPreviewPerf` and counts what the live session measures; with neither it is
 * inert and publishes nothing.
 */

const env = globalThis as unknown as {
  __rbPreviewPerf?: unknown;
  location?: { search?: string };
};

beforeEach(() => {
  delete env.__rbPreviewPerf;
  Object.defineProperty(env, 'location', { value: { search: '' }, configurable: true, writable: true });
});

afterEach(() => {
  delete env.__rbPreviewPerf;
  Object.defineProperty(env, 'location', { value: { search: '' }, configurable: true, writable: true });
});

describe('preview perf collector', () => {
  it('is inert and publishes nothing when neither the query parameter nor the global is set', () => {
    const perf = createPreviewPerfCollector();
    expect(perf.enabled).toBe(false);
    expect(env.__rbPreviewPerf).toBeUndefined();
    expect(() => {
      perf.recordFrame({ frame: 0, activeLayers: 9, drawnLayers: 3, repeats: 0, uploads: 3, drawCalls: 9, governorScale: 1 });
      perf.recordStage('scheduler', 12);
      perf.recordGovernorStep();
      perf.sampleDecodedFrame({} as CanvasImageSource);
      perf.setGl('SwiftShader', true);
      perf.setDecode({ path: 'worker', codec: 'avc1.42E01E', decoderConfig: null, codecParameterString: null });
    }).not.toThrow();
    expect(perf.report()).toBeNull();
  });

  it('enables from ?perf=1 and counts layers, uploads, draws and stage percentiles', () => {
    env.location = { search: '?foo=bar&perf=1' };
    expect(isPreviewPerfEnabled()).toBe(true);
    const perf = createPreviewPerfCollector();
    expect(perf.enabled).toBe(true);
    expect((env.__rbPreviewPerf as { report(): { session: { id: number } } }).report().session.id).toBe(perf.report()!.session.id);

    const fakeLayers = [true, true, false, true, false];
    perf.recordFrame({ frame: 0, activeLayers: fakeLayers.length, drawnLayers: fakeLayers.filter(Boolean).length, repeats: 0, uploads: 3, drawCalls: 5, governorScale: 1 });
    perf.recordFrame({ frame: 1, activeLayers: fakeLayers.length, drawnLayers: fakeLayers.filter(Boolean).length, repeats: 1, uploads: 3, drawCalls: 5, governorScale: 0.75 });
    for (const ms of [1, 2, 3, 4, 100]) perf.recordStage('scheduler', ms);
    perf.setGl('ANGLE (NVIDIA RTX)', false);

    const report = perf.report()!;
    expect(report.frames.presented).toBe(2);
    expect(report.frames.repeated).toBe(1);
    expect(report.frames.activeLayersAvg).toBe(5);
    expect(report.frames.drawnLayersAvg).toBe(3);
    expect(report.frames.uploadsPerFrame).toBe(3);
    expect(report.frames.drawCallsPerFrame).toBe(5);
    expect(report.frames.samples[1]).toMatchObject({ frame: 1, activeLayers: 5, drawnLayers: 3, repeats: 1 });
    expect(report.stages.scheduler).toMatchObject({ n: 5, p50: 3, p95: 100, max: 100 });
    expect(report.governor.scale).toBe(0.75);
    expect(report.gl).toEqual({ renderer: 'ANGLE (NVIDIA RTX)', software: false });
  });

  it('counts active layers that were not drawn, by reason', () => {
    env.location = { search: '?perf=1' };
    const perf = createPreviewPerfCollector();
    perf.recordFrame({ frame: 0, activeLayers: 3, drawnLayers: 2, undrawn: { overlayNotRastered: 2, noPicture: 0 }, repeats: 0, uploads: 2, drawCalls: 2, governorScale: 1 });
    perf.recordFrame({ frame: 1, activeLayers: 3, drawnLayers: 2, undrawn: { overlayNotRastered: 1, noPicture: 5 }, repeats: 0, uploads: 2, drawCalls: 2, governorScale: 1 });
    expect(perf.report()!.frames.undrawnLayers).toEqual({ overlayNotRastered: 3, noPicture: 5 });
  });

  it('enables from window.__rbPreviewPerf = true', () => {
    env.__rbPreviewPerf = true;
    expect(isPreviewPerfEnabled()).toBe(true);
    const perf = createPreviewPerfCollector();
    expect(perf.enabled).toBe(true);
    expect((env.__rbPreviewPerf as { enabled?: boolean }).enabled).toBe(true);
  });

  it('records governor step-downs and decode-path evidence without guessing hardware', () => {
    env.location = { search: '?perf=1' };
    const perf = createPreviewPerfCollector();
    perf.recordFrame({ frame: 0, activeLayers: 5, drawnLayers: 5, repeats: 0, uploads: 3, drawCalls: 6, governorScale: 1 });
    perf.recordGovernorStep();
    perf.recordGovernorStep();
    perf.recordFrame({ frame: 1, activeLayers: 5, drawnLayers: 5, repeats: 0, uploads: 3, drawCalls: 6, governorScale: 0.5 });
    perf.setDecode({ path: 'worker', codec: 'avc1.640028', decoderConfig: '{"codec":"avc1.640028"}', codecParameterString: '...' });

    const report = perf.report()!;
    expect(report.governor.stepDowns).toBe(2);
    expect(report.governor.samples.map((s) => s.scale)).toEqual([1, 0.5]);
    expect(report.decode.path).toBe('worker');
    expect(report.decode.codec).toBe('avc1.640028');
    expect(report.decode.hardwareBacked).toBe('unknown');
    expect(report.decode.mediabunnyHardwareHint.supported).toBe(true);
    expect(report.decode.mediabunnyHardwareHint.configured).toBeNull();
  });

  it('nearest-rank percentiles', () => {
    expect(p50([3, 1, 2])).toBe(2);
    expect(p95(Array.from({ length: 100 }, (_, i) => i + 1))).toBe(95);
    expect(p50([])).toBe(0);
  });

  it('probes whether the browser can decode the codec in hardware, per hint, and reports it', async () => {
    env.__rbPreviewPerf = true;
    const asked: string[] = [];
    (globalThis as unknown as { VideoDecoder: unknown }).VideoDecoder = {
      isConfigSupported: async (config: { codec: string; hardwareAcceleration: string }) => {
        asked.push(`${config.codec}/${config.hardwareAcceleration}`);
        return { supported: config.hardwareAcceleration !== 'prefer-hardware' };
      },
    };
    try {
      const perf = createPreviewPerfCollector();
      perf.setDecode({ path: 'worker', codec: 'avc1.640028', decoderConfig: '{"codec":"avc1.640028","codedWidth":1280,"codedHeight":720}', codecParameterString: null });
      await new Promise((resolve) => setTimeout(resolve, 0));
      const report = perf.report()!;
      expect(asked.sort()).toEqual(['avc1.640028/no-preference', 'avc1.640028/prefer-hardware', 'avc1.640028/prefer-software']);
      expect(report.decode.support).toEqual({ 'prefer-hardware': false, 'no-preference': true, 'prefer-software': true });
    } finally {
      delete (globalThis as { VideoDecoder?: unknown }).VideoDecoder;
    }
  });

  describe('decode evidence per source', () => {
    it('keeps one entry per distinct source decoder, with its own support answers', async () => {
      env.__rbPreviewPerf = true;
      (globalThis as unknown as { VideoDecoder: unknown }).VideoDecoder = {
        isConfigSupported: async (config: { codec: string; hardwareAcceleration: string }) => ({ supported: config.codec.startsWith('vp09') ? config.hardwareAcceleration !== 'prefer-software' : true }),
      };
      try {
        const perf = createPreviewPerfCollector();
        perf.setDecode({ path: 'worker', codec: 'vp09.00.40.08.01.02.02.02.00', decoderConfig: '{"codec":"vp09.00.40.08.01.02.02.02.00","codedWidth":1920,"codedHeight":1080}', codecParameterString: null });
        perf.setDecode({ path: 'worker', codec: 'avc1.64001f', decoderConfig: '{"codec":"avc1.64001f","codedWidth":960,"codedHeight":544}', codecParameterString: null });
        perf.setDecode({ path: 'worker', codec: 'avc1.64001f', decoderConfig: '{"codec":"avc1.64001f","codedWidth":960,"codedHeight":544}', codecParameterString: null });
        await new Promise((resolve) => setTimeout(resolve, 0));
        const sources = perf.report()!.decode.sources;
        expect(sources.map((source) => source.codec)).toEqual(['vp09.00.40.08.01.02.02.02.00', 'avc1.64001f']);
        expect(sources[0]!.support).toEqual({ 'prefer-hardware': true, 'no-preference': true, 'prefer-software': false });
        expect(sources[1]!.support).toEqual({ 'prefer-hardware': true, 'no-preference': true, 'prefer-software': true });
        expect(sources[0]!.decoderConfig).toContain('1920');
      } finally {
        delete (globalThis as { VideoDecoder?: unknown }).VideoDecoder;
      }
    });
  });

  describe('decode support probe failure paths', () => {
    const probe = async (decoder: unknown, decoderConfig: string | null = '{"codec":"avc1.640028"}') => {
      env.__rbPreviewPerf = true;
      const holder = globalThis as unknown as { VideoDecoder?: unknown };
      if (decoder === undefined) delete holder.VideoDecoder;
      else holder.VideoDecoder = decoder;
      try {
        const perf = createPreviewPerfCollector();
        perf.setDecode({ path: 'worker', codec: 'avc1.640028', decoderConfig, codecParameterString: null });
        await new Promise((resolve) => setTimeout(resolve, 0));
        return perf.report()!.decode.support;
      } finally {
        delete holder.VideoDecoder;
      }
    };

    it('stays null when the browser has no VideoDecoder', async () => {
      expect(await probe(undefined)).toBeNull();
    });

    it('records null for a hint whose probe rejects, and keeps the others', async () => {
      const support = await probe({
        isConfigSupported: async (config: { hardwareAcceleration: string }) => {
          if (config.hardwareAcceleration === 'prefer-hardware') throw new Error('not allowed');
          return { supported: true };
        },
      });
      expect(support).toEqual({ 'prefer-hardware': null, 'no-preference': true, 'prefer-software': true });
    });

    it('records null when isConfigSupported throws synchronously', async () => {
      const support = await probe({
        isConfigSupported: () => {
          throw new TypeError('bad config');
        },
      });
      expect(support).toEqual({ 'prefer-hardware': null, 'no-preference': null, 'prefer-software': null });
    });

    it('probes without a size when the decoder config is not valid JSON', async () => {
      const asked: unknown[] = [];
      const support = await probe(
        {
          isConfigSupported: async (config: unknown) => {
            asked.push(config);
            return { supported: false };
          },
        },
        '{not json',
      );
      expect(support).toEqual({ 'prefer-hardware': false, 'no-preference': false, 'prefer-software': false });
      expect(asked).toHaveLength(3);
    });

    it('does not probe when there is no codec', async () => {
      env.__rbPreviewPerf = true;
      const asked: unknown[] = [];
      (globalThis as unknown as { VideoDecoder: unknown }).VideoDecoder = { isConfigSupported: async (config: unknown) => (asked.push(config), { supported: true }) };
      try {
        const perf = createPreviewPerfCollector();
        perf.setDecode({ path: 'main', codec: null, decoderConfig: null, codecParameterString: null });
        await new Promise((resolve) => setTimeout(resolve, 0));
        expect(asked).toEqual([]);
        expect(perf.report()!.decode.support).toBeNull();
      } finally {
        delete (globalThis as { VideoDecoder?: unknown }).VideoDecoder;
      }
    });
  });

  describe('the page-level report covers the session that is playing', () => {
    const frame = (n: number) => ({ frame: n, activeLayers: 3, drawnLayers: 3, repeats: 0, uploads: 1, drawCalls: 2, governorScale: 1 });
    const pageReport = () => (env.__rbPreviewPerf as { report(): import('../perf-collector').PerfReport }).report();

    beforeEach(() => {
      env.location = { search: '?perf=1' };
      let tick = 0;
      vi.spyOn(performance, 'now').mockImplementation(() => ++tick);
    });

    afterEach(() => {
      vi.restoreAllMocks();
    });

    it('keeps reporting the playing session after a second, idle session is created', () => {
      const playing = createPreviewPerfCollector();
      playing.setPlaying(true);
      for (let i = 0; i < 5; i++) playing.recordFrame(frame(i));
      const idle = createPreviewPerfCollector();
      idle.recordStage('scheduler', 0.1);
      const report = pageReport();
      expect(report.frames.presented).toBe(5);
      expect(report.session.id).toBe(playing.report()!.session.id);
      expect(report.session.playing).toBe(true);
      expect(report.sessions.map((entry) => entry.id)).toEqual([playing.report()!.session.id, idle.report()!.session.id]);
    });

    it('follows playback to the session that starts playing later', () => {
      const first = createPreviewPerfCollector();
      first.setPlaying(true);
      first.recordFrame(frame(0));
      first.setPlaying(false);
      const second = createPreviewPerfCollector();
      second.setPlaying(true);
      second.recordFrame(frame(0));
      second.recordFrame(frame(1));
      expect(pageReport().session.id).toBe(second.report()!.session.id);
      expect(pageReport().frames.presented).toBe(2);
    });

    it('still reports a session that was disposed while it was the last one to play', () => {
      const played = createPreviewPerfCollector();
      played.setPlaying(true);
      for (let i = 0; i < 4; i++) played.recordFrame(frame(i));
      played.dispose();
      const idle = createPreviewPerfCollector();
      idle.recordStage('scheduler', 0.1);
      const report = pageReport();
      expect(report.frames.presented).toBe(4);
      expect(report.session.disposed).toBe(true);
    });

    it('prefers a live playing session over a disposed one', () => {
      const old = createPreviewPerfCollector();
      old.setPlaying(true);
      old.recordFrame(frame(0));
      old.dispose();
      const next = createPreviewPerfCollector();
      next.setPlaying(true);
      next.recordFrame(frame(0));
      next.recordFrame(frame(1));
      expect(pageReport().session.id).toBe(next.report()!.session.id);
    });

    it('keeps reporting the session that played after it paused and the viewer rebuilt twice', () => {
      const played = createPreviewPerfCollector();
      played.setPlaying(true);
      for (let i = 0; i < 6; i++) played.recordFrame(frame(i));
      played.setPlaying(false);
      const rebuiltOnce = createPreviewPerfCollector();
      played.dispose();
      const rebuiltTwice = createPreviewPerfCollector();
      rebuiltOnce.dispose();
      rebuiltTwice.setPlaying(false);
      const report = pageReport();
      expect(report.frames.presented).toBe(6);
      expect(report.session.id).toBe(played.report()!.session.id);
    });

    it('keeps reporting the session that played when an idle session is paused', () => {
      const played = createPreviewPerfCollector();
      played.setPlaying(true);
      for (let i = 0; i < 6; i++) played.recordFrame(frame(i));
      played.setPlaying(false);
      const idle = createPreviewPerfCollector();
      idle.setPlaying(false);
      idle.dispose();
      expect(pageReport().frames.presented).toBe(6);
    });

    it('answers for the playing session even when a stopped session was active more recently', () => {
      const playing = createPreviewPerfCollector();
      playing.setPlaying(true);
      playing.recordFrame(frame(0));
      const stopped = createPreviewPerfCollector();
      stopped.setPlaying(true);
      stopped.recordFrame(frame(0));
      stopped.recordFrame(frame(1));
      stopped.setPlaying(false);
      const report = pageReport();
      expect(report.session.id).toBe(playing.report()!.session.id);
      expect(report.session.playing).toBe(true);
    });

    it('reports the later of two sessions that played when the earlier one is disposed after both stopped', () => {
      const a = createPreviewPerfCollector();
      a.setPlaying(true);
      a.recordFrame(frame(0));
      a.setPlaying(false);
      const b = createPreviewPerfCollector();
      b.setPlaying(true);
      b.recordFrame(frame(0));
      b.setPlaying(false);
      a.dispose();
      expect(pageReport().session.id).toBe(b.report()!.session.id);
    });

    it('reports a session that played without presenting a frame over an idle session that was only paused', () => {
      const a = createPreviewPerfCollector();
      a.setPlaying(true);
      a.setPlaying(false);
      const b = createPreviewPerfCollector();
      b.setPlaying(false);
      expect(pageReport().session.id).toBe(a.report()!.session.id);
    });

    it('a session that presented frames beats a more recently active one that presented none, when neither is playing', () => {
      const presented = createPreviewPerfCollector();
      presented.setPlaying(true);
      presented.recordFrame(frame(0));
      presented.setPlaying(false);
      const empty = createPreviewPerfCollector();
      empty.setPlaying(true);
      empty.setPlaying(false);
      const report = pageReport();
      expect(report.session.id).toBe(presented.report()!.session.id);
      expect(report.frames.presented).toBe(1);
    });

    it('a session that stopped playing is no longer reported as playing', () => {
      const perf = createPreviewPerfCollector();
      perf.setPlaying(true);
      perf.recordFrame(frame(0));
      perf.setPlaying(false);
      expect(perf.report()!.session.playing).toBe(false);
    });

    it('a disposed session says so', () => {
      const perf = createPreviewPerfCollector();
      perf.recordFrame(frame(0));
      perf.dispose();
      expect(perf.report()!.session.disposed).toBe(true);
    });

    it('keeps at most 8 disposed sessions and drops the idle ones before one that played', () => {
      const played = createPreviewPerfCollector();
      played.setPlaying(true);
      for (let i = 0; i < 3; i++) played.recordFrame(frame(i));
      played.setPlaying(false);
      played.dispose();
      for (let i = 0; i < 12; i++) createPreviewPerfCollector().dispose();
      const report = pageReport();
      expect(report.sessions.filter((entry) => entry.disposed).length).toBeLessThanOrEqual(8);
      expect(report.frames.presented).toBe(3);
      expect(report.sessions.some((entry) => entry.id === played.report()!.session.id)).toBe(true);
    });

    it('only live sessions exist today, and the report says so', () => {
      const perf = createPreviewPerfCollector();
      expect(perf.report()!.session.path).toBe('live');
    });

    it('names the path, the start time and where each size change came from', () => {
      const perf = createPreviewPerfCollector();
      perf.recordSizeChange('governor');
      perf.recordSizeChange('governor');
      perf.recordSizeChange('display');
      const report = perf.report()!;
      expect(report.session.path).toBe('live');
      expect(report.session.startedAt).toBeGreaterThanOrEqual(0);
      expect(report.session.sizeChanges).toEqual({ governor: 2, display: 1 });
    });

    it('numbers sessions in the order they were created', () => {
      const a = createPreviewPerfCollector();
      const b = createPreviewPerfCollector();
      expect(b.report()!.session.id).toBe(a.report()!.session.id + 1);
    });
  });
});
