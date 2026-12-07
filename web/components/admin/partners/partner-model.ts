import type { EarnMode, PartnerTerms } from '@/lib/types/affiliate-partners';

export function currencyDigits(currencyCode: string): number {
  try {
    return new Intl.NumberFormat('en', { style: 'currency', currency: currencyCode }).resolvedOptions().maximumFractionDigits ?? 2;
  } catch {
    return 2;
  }
}

export function minorToMajor(amountMinor: number, currencyCode: string): number {
  return amountMinor / 10 ** currencyDigits(currencyCode);
}

export function majorToMinor(major: number, currencyCode: string): number {
  return Math.round(major * 10 ** currencyDigits(currencyCode));
}

export function bpsToPercent(bps: number): number {
  return bps / 100;
}

export function percentToBps(percent: number): number {
  return Math.round(percent * 100);
}

export interface TermsValues {
  effectiveFrom: string;
  commissionPercent: string;
  monthsPerPeriod: string;
  anchorDay: string;
  payoutDelayDays: string;
  earnMode: EarnMode;
  recurringMonths: string;
  attributionWindowDays: string;
}

export type TermsField = keyof TermsValues;

export function todayIso(now: Date = new Date()): string {
  return now.toISOString().slice(0, 10);
}

export function emptyTerms(now: Date = new Date()): TermsValues {
  return {
    effectiveFrom: todayIso(now),
    commissionPercent: '20',
    monthsPerPeriod: '3',
    anchorDay: '1',
    payoutDelayDays: '30',
    earnMode: 'first_payment',
    recurringMonths: '',
    attributionWindowDays: '30',
  };
}

const whole = (raw: string): number | null => (/^\d+$/.test(raw.trim()) ? Number(raw.trim()) : null);
const inRange = (n: number | null, min: number, max: number): n is number => n !== null && n >= min && n <= max;

export function validateTerms(v: TermsValues): TermsField[] {
  const bad: TermsField[] = [];
  const percent = Number(v.commissionPercent);
  if (v.commissionPercent.trim() === '' || !Number.isFinite(percent) || percent < 0 || percent > 100) bad.push('commissionPercent');
  if (![1, 3, 6, 12].includes(Number(v.monthsPerPeriod))) bad.push('monthsPerPeriod');
  if (!inRange(whole(v.anchorDay), 1, 28)) bad.push('anchorDay');
  if (!inRange(whole(v.payoutDelayDays), 0, 90)) bad.push('payoutDelayDays');
  if (!inRange(whole(v.attributionWindowDays), 1, 90)) bad.push('attributionWindowDays');
  if (!/^\d{4}-\d{2}-\d{2}$/.test(v.effectiveFrom)) bad.push('effectiveFrom');
  if (v.earnMode === 'recurring' && v.recurringMonths.trim() !== '' && !inRange(whole(v.recurringMonths), 1, 120)) {
    bad.push('recurringMonths');
  }
  return bad;
}

export function termsOf(v: TermsValues): PartnerTerms {
  const day = String(Number(v.anchorDay)).padStart(2, '0');
  return {
    effectiveFrom: v.effectiveFrom,
    commissionBps: percentToBps(Number(v.commissionPercent)),
    monthsPerPeriod: Number(v.monthsPerPeriod),
    anchorDate: `${v.effectiveFrom.slice(0, 8)}${day}`,
    payoutDelayDays: Number(v.payoutDelayDays),
    earnMode: v.earnMode,
    recurringMonths: v.earnMode === 'recurring' && v.recurringMonths.trim() !== '' ? Number(v.recurringMonths) : null,
    attributionWindowDays: Number(v.attributionWindowDays),
  };
}
