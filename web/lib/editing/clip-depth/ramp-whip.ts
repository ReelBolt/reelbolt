import { MAX_WHIP_BLUR_SIGMA, MAX_WHIP_FRAMES, MAX_WHIP_OFFSET } from '../engine/parity';
import type { ClipWhip, SpeedRamp } from '../types';

export const RAMP_RATE_MIN = 0.1;
export const RAMP_RATE_MAX = 16;
export const DEFAULT_WHIP_FRAMES = 6;
export const DEFAULT_WHIP_BLUR_SIGMA = 14;
export const DEFAULT_WHIP_OFFSET = 0.5;
export const WHIP_LIMITS = { frames: MAX_WHIP_FRAMES, offset: MAX_WHIP_OFFSET, sigma: MAX_WHIP_BLUR_SIGMA } as const;

export type WhipSide = ClipWhip['side'];

const round2 = (value: number): number => Math.round(value * 100) / 100;

export function defaultWhip(side: WhipSide): ClipWhip {
  return {
    side,
    frames: DEFAULT_WHIP_FRAMES,
    fromOffset: side === 'in' ? -DEFAULT_WHIP_OFFSET : DEFAULT_WHIP_OFFSET,
    toOffset: 0,
    blurSigma: DEFAULT_WHIP_BLUR_SIGMA,
    easing: 'linear',
  };
}

export function whipOnSide(whips: readonly ClipWhip[] | null | undefined, side: WhipSide): ClipWhip | undefined {
  return whips?.find((whip) => whip.side === side);
}

export function withWhip(whips: readonly ClipWhip[] | null | undefined, side: WhipSide, whip: ClipWhip | null): ClipWhip[] | undefined {
  const rest = (whips ?? []).filter((w) => w.side !== side);
  if (whip === null) return rest.length > 0 ? rest : undefined;
  return [...rest, whip].sort((a, b) => (a.side === 'in' ? -1 : 1) - (b.side === 'in' ? -1 : 1));
}

export function updateWhip(whips: readonly ClipWhip[] | null | undefined, side: WhipSide, patch: Partial<ClipWhip>): ClipWhip[] | undefined {
  const current = whipOnSide(whips, side);
  if (!current) return whips ? [...whips] : undefined;
  return withWhip(whips, side, { ...current, ...patch, side });
}

/** A symmetric ramp around the clip's own rate, so the pair averages to it and the clip's length does not move. */
export function defaultSpeedRamp(rate: number): SpeedRamp {
  const delta = Math.max(0, Math.min(rate * 0.5, RAMP_RATE_MAX - rate, rate - RAMP_RATE_MIN));
  return { fromRate: round2(rate - delta), toRate: round2(rate + delta), easing: 'linear' };
}

function easingWeight(easing: SpeedRamp['easing'], t: number): number {
  switch (easing) {
    case 'easeIn':
      return t * t;
    case 'easeOut':
      return 1 - (1 - t) * (1 - t);
    case 'easeInOut':
      return t * t * (3 - 2 * t);
    default:
      return t;
  }
}

/** The easing's average weight (its own `RampAverageRate`). */
function averageWeight(easing: SpeedRamp['easing']): number {
  switch (easing) {
    case 'easeIn':
      return 1 / 3;
    case 'easeOut':
      return 2 / 3;
    default:
      return 1 / 2;
  }
}

/** The pair after moving one edge, keeping the ramp's average at the clip's rate; null when the other edge would leave the bounds. */
export function rampWithAverage(ramp: SpeedRamp, edge: 'from' | 'to', value: number, average: number): SpeedRamp | null {
  const weight = averageWeight(ramp.easing ?? 'linear');
  const fromRate = edge === 'from' ? value : round2((average - value * weight) / (1 - weight));
  const toRate = edge === 'to' ? value : round2((average - value * (1 - weight)) / weight);
  if (fromRate < RAMP_RATE_MIN || fromRate > RAMP_RATE_MAX || toRate < RAMP_RATE_MIN || toRate > RAMP_RATE_MAX) return null;
  return { ...ramp, fromRate: round2(fromRate), toRate: round2(toRate) };
}

export function rateAt(ramp: SpeedRamp, t: number): number {
  const clamped = Math.max(0, Math.min(1, t));
  return ramp.fromRate + (ramp.toRate - ramp.fromRate) * easingWeight(ramp.easing ?? 'linear', clamped);
}

/** The ramp's rate over its span, normalized to a 0..1 box for the curve preview. */
export function speedRampCurve(ramp: SpeedRamp, samples = 24): { x: number; y: number }[] {
  const floor = Math.min(ramp.fromRate, ramp.toRate);
  const span = Math.max(Math.abs(ramp.toRate - ramp.fromRate), 0.0001);
  return Array.from({ length: samples + 1 }, (_, i) => {
    const t = i / samples;
    return { x: t, y: (rateAt(ramp, t) - floor) / span };
  });
}
