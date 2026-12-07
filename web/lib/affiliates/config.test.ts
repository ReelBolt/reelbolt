import { describe, expect, it } from 'vitest';
import { affiliatesEnabled } from './config';

describe('affiliatesEnabled', () => {
  it('is on only for the literal true', () => {
    expect(affiliatesEnabled({ AFFILIATES_ENABLED: 'true' })).toBe(true);
    expect(affiliatesEnabled({ AFFILIATES_ENABLED: 'false' })).toBe(false);
    expect(affiliatesEnabled({ AFFILIATES_ENABLED: '1' })).toBe(false);
    expect(affiliatesEnabled({})).toBe(false);
  });
});
