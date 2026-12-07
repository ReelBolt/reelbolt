import { describe, expect, it } from 'vitest';
import { openBetaEnabled } from './config';

describe('openBetaEnabled', () => {
  it('defaults to off', () => {
    expect(openBetaEnabled({})).toBe(false);
    expect(openBetaEnabled({ OPEN_BETA_ENABLED: '' })).toBe(false);
    expect(openBetaEnabled({ OPEN_BETA_ENABLED: 'false' })).toBe(false);
  });
  it('is on for true in any case', () => {
    expect(openBetaEnabled({ OPEN_BETA_ENABLED: 'true' })).toBe(true);
    expect(openBetaEnabled({ OPEN_BETA_ENABLED: ' True ' })).toBe(true);
  });
});
