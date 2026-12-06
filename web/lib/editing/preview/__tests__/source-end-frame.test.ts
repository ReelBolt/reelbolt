import { describe, expect, it } from 'vitest';
import { endFrameFromDuration } from '../source-end-frame';

describe('endFrameFromDuration', () => {
  it('rounds duration times fps to the nearest frame', () => {
    expect(endFrameFromDuration(4, 30)).toBe(120);
    expect(endFrameFromDuration(1.016, 30)).toBe(30);
    expect(endFrameFromDuration(1.017, 30)).toBe(31);
  });

  it('is undefined when the duration is unknown, zero, negative or not a number', () => {
    for (const duration of [null, undefined, 0, -3, Number.NaN, Number.POSITIVE_INFINITY]) {
      expect(endFrameFromDuration(duration, 30)).toBeUndefined();
    }
  });
});
