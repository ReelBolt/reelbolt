/** @vitest-environment node */
import { afterEach, describe, expect, it, vi } from 'vitest';
import { HARDWARE_MIN_LINES, hardwareHintFor } from '../decoder-hint';

const config = { codec: 'vp09.00.10.08' } as VideoDecoderConfig;

describe('hardwareHintFor', () => {
  it('asks only for a source of at least 1080 lines, and only passes the hint when the browser says it is supported', async () => {
    const supported = vi.fn(async () => ({ supported: true }));
    const track = (lines: number) => ({ displayWidth: lines * 2, displayHeight: lines, getDecoderConfig: async () => config });
    expect(await hardwareHintFor(track(540), { isConfigSupported: supported })).toBeNull();
    expect(supported).not.toHaveBeenCalled();
    expect(await hardwareHintFor(track(HARDWARE_MIN_LINES), { isConfigSupported: supported })).toBe('prefer-hardware');
    expect(supported).toHaveBeenCalledWith({ ...config, hardwareAcceleration: 'prefer-hardware' });
    expect(await hardwareHintFor(track(2160), { isConfigSupported: async () => ({ supported: false }) })).toBeNull();
    expect(await hardwareHintFor(track(1080), { isConfigSupported: async () => { throw new Error('no'); } })).toBeNull();
    expect(await hardwareHintFor(track(1080), undefined)).toBeNull();
    expect(await hardwareHintFor(track(1080), { isConfigSupported: async () => ({}) })).toBeNull();
  });

  it('uses the shorter side, so a portrait source counts by its width', async () => {
    const supported = async () => ({ supported: true });
    expect(await hardwareHintFor({ displayWidth: 1080, displayHeight: 1920, getDecoderConfig: async () => config }, { isConfigSupported: supported })).toBe('prefer-hardware');
    expect(await hardwareHintFor({ displayWidth: 720, displayHeight: 1920, getDecoderConfig: async () => config }, { isConfigSupported: supported })).toBeNull();
  });
});

interface SinkRecord {
  hardware: string | undefined;
}

function installFakes(options: { lines: number; supported: boolean; hardwareFails: boolean }) {
  const sinks: SinkRecord[] = [];
  const frame = { displayWidth: 1920, displayHeight: 1080, close() {} };
  vi.stubGlobal('VideoDecoder', class {
    static async isConfigSupported() {
      return { supported: options.supported };
    }
  });
  vi.doMock('mediabunny', () => ({
    Input: class {
      dispose() {}
      async getPrimaryVideoTrack() {
        return {
          displayWidth: options.lines * 2,
          displayHeight: options.lines,
          canDecode: async () => true,
          getDecoderConfig: async () => ({ codec: 'vp09.00.10.08' }),
          getDurationFromMetadata: async () => 4,
        };
      }
    },
    UrlSource: class {},
    ALL_FORMATS: [],
    EncodedPacketSink: class {},
    VideoSampleSink: class {
      private readonly hardware: string | undefined;
      constructor(_track: unknown, sinkOptions: { hardwareAcceleration?: string }) {
        this.hardware = sinkOptions.hardwareAcceleration;
        sinks.push({ hardware: this.hardware });
      }
      async *samples() {
        if (this.hardware && options.hardwareFails) throw new Error('decoder error');
        yield { timestamp: 0, rotation: 0, flip: false, displayWidth: 1920, displayHeight: 1080, toVideoFrame: () => frame, draw() {}, close() {} };
      }
    },
  }));
  return { sinks, frame };
}

describe('the sink hint', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.doUnmock('mediabunny');
    vi.resetModules();
  });

  async function open() {
    vi.resetModules();
    const mod = await import('../mediabunny-reader');
    return mod.openMediabunnyInput('http://x/y.mp4');
  }

  it('creates the sink with prefer-hardware for a supported 1080-line source and reports it', async () => {
    const { sinks, frame } = installFakes({ lines: 1080, supported: true, hardwareFails: false });
    const input = (await open())!;
    const reader = input.newReader();
    expect(await reader.read(0)).toBe(frame);
    expect(sinks).toEqual([{ hardware: 'prefer-hardware' }]);
    expect(reader.diagnostics.decoderConfig).toContain('"hardwareAcceleration":"prefer-hardware"');
  });

  it('leaves the default for a small source or an unsupported config', async () => {
    const small = installFakes({ lines: 540, supported: true, hardwareFails: false });
    await (await open())!.newReader().read(0);
    expect(small.sinks).toEqual([{ hardware: undefined }]);
    vi.doUnmock('mediabunny');
    const unsupported = installFakes({ lines: 1080, supported: false, hardwareFails: false });
    await (await open())!.newReader().read(0);
    expect(unsupported.sinks).toEqual([{ hardware: undefined }]);
  });

  it('falls back to no hint once when the accepted hardware decoder fails mid-stream, and keeps it off for the next reader', async () => {
    const { sinks, frame } = installFakes({ lines: 1080, supported: true, hardwareFails: true });
    const input = (await open())!;
    const first = input.newReader();
    expect(await first.read(0)).toBe(frame);
    expect(sinks).toEqual([{ hardware: 'prefer-hardware' }, { hardware: undefined }]);
    const second = input.newReader();
    expect(await second.read(0)).toBe(frame);
    expect(sinks[2]).toEqual({ hardware: undefined });
    expect(first.diagnostics.decoderConfig).not.toContain('prefer-hardware');
    expect(second.diagnostics.decoderConfig).not.toContain('prefer-hardware');
  });
});
