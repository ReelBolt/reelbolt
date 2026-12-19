import { describe, expect, it } from 'vitest';
import { formatFrameRate } from '../format';

describe('formatFrameRate', () => {
  it('Given an integer rate, When formatted, Then the decimal is not repeated', () => {
    expect(formatFrameRate(30, 1)).toBe('30 fps');
  });

  it('Given a fractional rate, When formatted, Then the decimal is shown', () => {
    expect(formatFrameRate(30000, 1001)).toBe('30000/1001 (29.97 fps)');
  });
});
