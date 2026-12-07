import { describe, expect, it } from 'vitest';
import { hasAlpha, isAlphaDecodable } from '../alpha';

describe('hasAlpha mirrors AlphaPixelFormats.HasAlpha', () => {
  it('recognises alpha-carrying pixel formats, case and padding included', () => {
    for (const pixFmt of ['yuva420p', 'yuva444p10le', 'rgba', 'bgra', 'gbrap', 'ya8', 'YUVA420P']) {
      expect(hasAlpha(pixFmt), pixFmt).toBe(true);
    }
  });

  it('rejects opaque or unknown formats', () => {
    for (const pixFmt of ['yuv420p', 'yuv444p', 'h264', 'nv12', '', null, undefined]) {
      expect(hasAlpha(pixFmt), String(pixFmt)).toBe(false);
    }
  });

  it('a VP9/WebM alpha side stream reports plain yuv420p, so the alpha_mode tag decides', () => {
    expect(hasAlpha('yuv420p', '1')).toBe(true);
    expect(hasAlpha('yuv420p', ' 1 ')).toBe(true);
    for (const tag of [null, undefined, '', '0', '2', 'yes']) expect(hasAlpha('yuv420p', tag), String(tag)).toBe(false);
  });
});

describe('isAlphaDecodable', () => {
  it('accepts only the alpha-preserving codec proven in a real browser (vp9)', () => {
    for (const codec of ['vp9', 'VP9']) expect(isAlphaDecodable(codec), codec).toBe(true);
    for (const codec of ['vp8', 'av1']) expect(isAlphaDecodable(codec), codec).toBe(false);
  });

  it('rejects alpha-carrying codecs WebCodecs cannot decode, so their proxy is kept', () => {
    for (const codec of ['prores', 'prores_ks', 'qtrle', 'png', 'h264', '', null, undefined]) expect(isAlphaDecodable(codec), String(codec)).toBe(false);
  });
});
