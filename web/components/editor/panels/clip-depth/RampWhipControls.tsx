'use client';

import React from 'react';
import { Group, Select, Stack, Switch, Text } from '@mantine/core';
import { RAMP_EASINGS, type ClipWhip, type MediaClip, type SpeedRamp } from '@/lib/editing/types';
import { speedRampProblem, whipsProblem } from '@/lib/editing/engine/parity';
import {
  RAMP_RATE_MAX,
  RAMP_RATE_MIN,
  WHIP_LIMITS,
  defaultSpeedRamp,
  defaultWhip,
  rampWithAverage,
  speedRampCurve,
  updateWhip,
  whipOnSide,
  withWhip,
  type WhipSide,
} from '@/lib/editing/clip-depth';
import { useT } from '@/i18n';
import { CommitNumberInput } from '../../shell/CommitNumberInput';
import { useRefusalToast } from '../../shell/refusal-toast';

export type RampWhipKey = 'speedRamp' | 'whips';

export interface RampWhipControlsProps {
  clip: MediaClip;
  readOnly: boolean;
  /** One `setProperty` per change; `undefined` clears the field. */
  onSet: (key: RampWhipKey, value: SpeedRamp | ClipWhip[] | undefined, label: string) => void;
  /** Where a refused value's sentence goes; the inspector's toast by default (the phone sheet shows it inline). */
  onRefusal?: (sentence: string) => void;
}

const clamp = (value: number, min: number, max: number): number => Math.min(max, Math.max(min, value));
const round2 = (value: number): number => Math.round(value * 100) / 100;

const easingLabel = (t: (key: string) => string, easing: (typeof RAMP_EASINGS)[number]): string => {
  switch (easing) {
    case 'easeIn':
      return t('rampEasingEaseIn');
    case 'easeOut':
      return t('rampEasingEaseOut');
    case 'easeInOut':
      return t('rampEasingEaseInOut');
    default:
      return t('rampEasingLinear');
  }
};

/** The clip's speed ramp: a from/to rate pair and one of the closed easings, drawn as a rate curve. */
export function SpeedRampControl({ clip, readOnly, onSet, onRefusal }: RampWhipControlsProps) {
  const t = useT('editor.panels.clip-depth.clipControls');
  const { showRefusalMessage } = useRefusalToast();
  const refuse = onRefusal ?? showRefusalMessage;
  const ramp = clip.speedRamp ?? null;
  const average = clip.playbackRate ?? 1;
  const commit = (next: SpeedRamp) => {
    const problem = speedRampProblem(next, 'speedRamp', clip.hold === true, average, 'item');
    if (problem !== undefined) {
      refuse(problem.includes('average rate') ? t('rampMismatch', { rate: average }) : problem.includes('held clip') ? t('rampOnHold') : t('rampBounds', { min: RAMP_RATE_MIN, max: RAMP_RATE_MAX }));
      return;
    }
    onSet('speedRamp', next, t('speedRamp'));
  };
  const commitEdge = (edge: 'from' | 'to', value: number) => {
    const next = rampWithAverage(ramp as SpeedRamp, edge, value, average);
    if (next === null) {
      refuse(t('rampBounds', { min: RAMP_RATE_MIN, max: RAMP_RATE_MAX }));
      return;
    }
    commit(next);
  };
  const commitEasing = (easing: SpeedRamp['easing']) => {
    const next = rampWithAverage({ ...(ramp as SpeedRamp), easing }, 'from', (ramp as SpeedRamp).fromRate, average);
    if (next === null) {
      refuse(t('rampBounds', { min: RAMP_RATE_MIN, max: RAMP_RATE_MAX }));
      return;
    }
    commit(next);
  };
  const toggle = (on: boolean) => onSet('speedRamp', on ? defaultSpeedRamp(average) : undefined, t('speedRamp'));
  return (
    <Stack gap={4} id="inspector-speed-ramp" data-testid="speed-ramp-control">
      <Switch
        size="xs"
        label={t('speedRamp')}
        checked={ramp !== null}
        disabled={readOnly || clip.hold === true}
        onChange={(event) => toggle(event.currentTarget.checked)}
        data-testid="speed-ramp-toggle"
      />
      {ramp && (
        <>
          <Group grow align="flex-end" gap={4}>
            <CommitNumberInput
              size="xs"
              label={t('rampFrom')}
              value={ramp.fromRate}
              min={RAMP_RATE_MIN}
              max={RAMP_RATE_MAX}
              step={0.05}
              decimalScale={2}
              disabled={readOnly}
              onCommit={(value) => commitEdge('from', clamp(value, RAMP_RATE_MIN, RAMP_RATE_MAX))}
              data-testid="speed-ramp-from"
            />
            <CommitNumberInput
              size="xs"
              label={t('rampTo')}
              value={ramp.toRate}
              min={RAMP_RATE_MIN}
              max={RAMP_RATE_MAX}
              step={0.05}
              decimalScale={2}
              disabled={readOnly}
              onCommit={(value) => commitEdge('to', clamp(value, RAMP_RATE_MIN, RAMP_RATE_MAX))}
              data-testid="speed-ramp-to"
            />
          </Group>
          <Select
            size="xs"
            label={t('rampEasing')}
            data={RAMP_EASINGS.map((easing) => ({ value: easing, label: easingLabel(t, easing) }))}
            value={ramp.easing ?? 'linear'}
            allowDeselect={false}
            disabled={readOnly}
            onChange={(value) => value && commitEasing(value as SpeedRamp['easing'])}
            data-testid="speed-ramp-easing"
          />
          <RateCurve ramp={ramp} label={t('rampCurve')} />
          <Text size="12px" c="dimmed" data-testid="speed-ramp-average">
            {t('rampAverage', { rate: average })}
          </Text>
          <Text size="12px" c="dimmed" data-testid="speed-ramp-authority">
            {t('rampNotPreviewed')}
          </Text>
        </>
      )}
    </Stack>
  );
}

function RateCurve({ ramp, label }: { ramp: SpeedRamp; label: string }) {
  const points = speedRampCurve(ramp).map((point) => `${(point.x * 240).toFixed(1)},${(40 - point.y * 36).toFixed(1)}`).join(' ');
  return (
    <svg width={240} height={44} viewBox="0 0 240 44" role="img" aria-label={label} data-testid="speed-ramp-curve">
      <line x1={0} y1={22} x2={240} y2={22} stroke="var(--mantine-color-gray-4)" strokeWidth={1} strokeDasharray="2 3" />
      <polyline points={points} fill="none" stroke="var(--mantine-color-blue-5)" strokeWidth={2} />
    </svg>
  );
}

/** The clip's edge whips: one per side, whole frames, signed slide offsets, a blur sigma and the compile's linear easing. */
export function WhipControl({ clip, readOnly, onSet, onRefusal }: RampWhipControlsProps) {
  const t = useT('editor.panels.clip-depth.clipControls');
  const { showRefusalMessage } = useRefusalToast();
  const refuse = onRefusal ?? showRefusalMessage;
  const whips = clip.whips ?? null;
  const write = (next: ClipWhip[] | undefined) => {
    const problem = whipsProblem(next, 'whips');
    if (problem !== undefined) {
      refuse(problem.includes('.frames') ? t('whipFramesRange', { max: WHIP_LIMITS.frames }) : problem.includes('.fromOffset') ? t('whipOffsetRange', { max: WHIP_LIMITS.offset }) : problem.includes('.blurSigma') ? t('whipSigmaRange', { max: WHIP_LIMITS.sigma }) : problem);
      return;
    }
    onSet('whips', next, t('whips'));
  };
  return (
    <Stack gap={6} id="inspector-whips" data-testid="whips-control">
      <Text size="sm" fw={600}>
        {t('whips')}
      </Text>
      <Text size="12px" c="dimmed" data-testid="whip-sentence">
        {t('whipSentence')}
      </Text>
      {(['in', 'out'] as const).map((side) => {
        const whip = whipOnSide(whips, side);
        return (
          <Stack key={side} gap={4}>
            <Switch
              size="xs"
              label={side === 'in' ? t('whipIn') : t('whipOut')}
              checked={whip !== undefined}
              disabled={readOnly}
              onChange={(event) => write(withWhip(whips, side, event.currentTarget.checked ? defaultWhip(side) : null))}
              data-testid={`whip-${side}-toggle`}
            />
            {whip && <WhipFields side={side} whips={whips ?? [whip]} whip={whip} readOnly={readOnly} onWrite={write} />}
          </Stack>
        );
      })}
      <Text size="12px" c="dimmed" data-testid="whip-authority">
        {t('whipNotPreviewed')}
      </Text>
    </Stack>
  );
}

function WhipFields({ side, whips, whip, readOnly, onWrite }: { side: WhipSide; whips: readonly ClipWhip[]; whip: ClipWhip; readOnly: boolean; onWrite: (next: ClipWhip[] | undefined) => void }) {
  const t = useT('editor.panels.clip-depth.clipControls');
  const patch = (fields: Partial<ClipWhip>) => {
    const next = updateWhip(whips, side, fields);
    onWrite(next ?? undefined);
  };
  return (
    <>
      <CommitNumberInput
        size="xs"
        label={t('whipFrames')}
        value={whip.frames}
        min={1}
        max={WHIP_LIMITS.frames}
        step={1}
        decimalScale={0}
        disabled={readOnly}
        onCommit={(value) => patch({ frames: Math.round(clamp(value, 1, WHIP_LIMITS.frames)) })}
        data-testid={`whip-${side}-frames`}
      />
      <Group grow align="flex-end" gap={4}>
        <CommitNumberInput
          size="xs"
          label={t('whipFrom')}
          value={whip.fromOffset}
          min={-WHIP_LIMITS.offset}
          max={WHIP_LIMITS.offset}
          step={0.05}
          decimalScale={2}
          disabled={readOnly}
          onCommit={(value) => patch({ fromOffset: round2(clamp(value, -WHIP_LIMITS.offset, WHIP_LIMITS.offset)) })}
          data-testid={`whip-${side}-from`}
        />
        <CommitNumberInput
          size="xs"
          label={t('whipTo')}
          value={whip.toOffset}
          min={-WHIP_LIMITS.offset}
          max={WHIP_LIMITS.offset}
          step={0.05}
          decimalScale={2}
          disabled={readOnly}
          onCommit={(value) => patch({ toOffset: round2(clamp(value, -WHIP_LIMITS.offset, WHIP_LIMITS.offset)) })}
          data-testid={`whip-${side}-to`}
        />
      </Group>
      <CommitNumberInput
        size="xs"
        label={t('whipSigma')}
        value={whip.blurSigma}
        min={0}
        max={WHIP_LIMITS.sigma}
        step={1}
        decimalScale={0}
        disabled={readOnly}
        onCommit={(value) => patch({ blurSigma: Math.round(clamp(value, 0, WHIP_LIMITS.sigma)) })}
        data-testid={`whip-${side}-sigma`}
      />
      <Select
        size="xs"
        label={t('whipEasing')}
        data={[{ value: 'linear', label: t('whipLinear') }]}
        value="linear"
        allowDeselect={false}
        disabled
        data-testid={`whip-${side}-easing`}
      />
    </>
  );
}
