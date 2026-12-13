import { describe, expect, it } from 'vitest';
import { isWebKitEngine } from '../webkit-engine';
import { paddingRound } from '../webkit-decoder-guard';

describe('isWebKitEngine', () => {
  it('is true for Safari and WebKitGTK, false for Chromium-based browsers and when unknown', () => {
    expect(isWebKitEngine('Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15')).toBe(true);
    expect(isWebKitEngine('Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.4 Safari/605.1.15')).toBe(true);
    expect(isWebKitEngine('Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36')).toBe(false);
    expect(isWebKitEngine('Mozilla/5.0 (Windows NT 10.0) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36 Edg/130.0')).toBe(false);
    expect(isWebKitEngine('Mozilla/5.0 (X11; Linux x86_64; rv:130.0) Gecko/20100101 Firefox/130.0')).toBe(false);
    expect(isWebKitEngine('Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) CriOS/130.0 Mobile/15E148 Safari/604.1')).toBe(true);
    expect(isWebKitEngine('Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) EdgiOS/130.0 Mobile/15E148 Safari/605.1.15')).toBe(true);
    expect(isWebKitEngine('')).toBe(false);
    expect(isWebKitEngine('Mozilla/5.0 (linux) AppleWebKit/537.36 (KHTML, like Gecko) jsdom/26.0.0')).toBe(false);
  });
});

describe('paddingRound', () => {
  it('feeds nothing when no frame is missing', () => {
    expect(paddingRound(0, 0)).toBe(0);
  });

  it('feeds a round while frames are missing', () => {
    expect(paddingRound(7, 0)).toBe(4);
    expect(paddingRound(3, 4)).toBe(4);
  });

  it('never feeds past the cap in all', () => {
    expect(paddingRound(7, 18)).toBe(2);
    expect(paddingRound(7, 20)).toBe(0);
    expect(paddingRound(7, 25)).toBe(0);
  });
});
