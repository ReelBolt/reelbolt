import { describe, expect, it } from 'vitest';
import { bpsToPercent, emptyTerms, majorToMinor, minorToMajor, percentToBps, termsOf, validateTerms } from './partner-model';

describe('partner money and percentages', () => {
  it('converts minor units by the currency exponent', () => {
    expect(minorToMajor(12345, 'EUR')).toBe(123.45);
    expect(minorToMajor(500, 'JPY')).toBe(500);
    expect(majorToMinor(12.34, 'EUR')).toBe(1234);
    expect(majorToMinor(500, 'JPY')).toBe(500);
  });

  it('converts between percent and basis points', () => {
    expect(percentToBps(12.5)).toBe(1250);
    expect(bpsToPercent(1250)).toBe(12.5);
  });
});

describe('terms form', () => {
  const base = emptyTerms(new Date('2026-12-06T10:00:00Z'));

  it('starts valid and builds the API terms', () => {
    expect(validateTerms(base)).toEqual([]);
    expect(termsOf(base)).toEqual({
      effectiveFrom: '2026-12-06',
      commissionBps: 2000,
      monthsPerPeriod: 3,
      anchorDate: '2026-12-01',
      payoutDelayDays: 30,
      earnMode: 'first_payment',
      recurringMonths: null,
      attributionWindowDays: 30,
    });
  });

  it('flags out-of-range fields', () => {
    const bad = validateTerms({ ...base, commissionPercent: '101', monthsPerPeriod: '2', anchorDay: '29', payoutDelayDays: '91', attributionWindowDays: '0' });
    expect(bad).toEqual(['commissionPercent', 'monthsPerPeriod', 'anchorDay', 'payoutDelayDays', 'attributionWindowDays']);
  });

  it('treats an empty recurring length as lifetime', () => {
    expect(termsOf({ ...base, earnMode: 'recurring' }).recurringMonths).toBeNull();
    expect(termsOf({ ...base, earnMode: 'recurring', recurringMonths: '12' }).recurringMonths).toBe(12);
    expect(validateTerms({ ...base, earnMode: 'recurring', recurringMonths: '121' })).toEqual(['recurringMonths']);
  });
});
