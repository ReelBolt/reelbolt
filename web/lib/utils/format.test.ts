import { afterEach, describe, expect, it, vi } from 'vitest';
import { formatDate, formatDuration, formatDurationLong, formatFileSize } from './format';

afterEach(() => vi.restoreAllMocks());

describe('format helpers', () => {
  it('Given no locale, When a date is formatted, Then it stays en-US', () => {
    expect(formatDate('2026-10-27T14:05:00Z')).toBe(new Date('2026-10-27T14:05:00Z').toLocaleDateString('en-US', { year: 'numeric', month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' }));
  });

  it('Given an Italian locale, When a date is formatted, Then the month is Italian', () => {
    expect(formatDate('2026-10-27T14:05:00Z', 'it')).toContain('ott');
  });

  it('Given any call, When formatting, Then nothing is logged', () => {
    const log = vi.spyOn(console, 'log').mockImplementation(() => undefined);
    formatDate('2026-10-27T14:05:00Z');
    formatFileSize(2048);
    formatDuration(1500);
    formatDurationLong(65000);
    expect(log).not.toHaveBeenCalled();
  });
});
