'use client';

import React, { useState } from 'react';
import { Button, Group, NumberInput, Select, Stack, Text } from '@mantine/core';
import type { AspectPolicy, EditTimelineSettings, ProgramFades, ProgramGrade, ProgramIntent } from '@/lib/editing/types';
import { GRADE_HIGHLIGHT_TONES, GRADE_LOOKS, GRADE_SHADOW_TONES, GRADE_STRENGTHS } from '@/lib/editing/types';
import { describeFrameRate, formatForSize, FRAME_RATE_CHOICES, TIMELINE_FORMATS } from '@/lib/editing/time';
import { TimecodeInput } from '../shell/TimecodeInput';
import { EditorPanel } from '../ui/EditorPanel';
import { useFormat, useT } from '@/i18n';

/** Why the frame-rate control is disabled once the timeline holds clips (their frames are not re-timed). */
export const FRAME_RATE_LOCKED_REASON = "The frame rate can't be changed once there are clips on the timeline. Start a new timeline at the frame rate you want.";

/** True when any track (including the tracks inside compound clips) holds an item. */
export function timelineHasClips(doc: { tracks: { items: unknown[] }[]; sequences?: { tracks: { items: unknown[] }[] }[] | null }): boolean {
  return doc.tracks.some((t) => t.items.length > 0) || (doc.sequences ?? []).some((q) => q.tracks.some((t) => t.items.length > 0));
}

const CUSTOM_FORMAT = 'custom';
const CUSTOM_RATE = 'custom';

/** The longest program fade the engine accepts, in milliseconds (its contract refuses more). */
export const PROGRAM_FADE_MAX_MS = 600000;
type FadeField = 'videoInMs' | 'videoOutMs' | 'audioInMs' | 'audioOutMs';

export interface TimelineSettingsPanelProps {
  settings: EditTimelineSettings;
  /**
   * P4: apply a settings patch as one `setTimelineSettings` op. Absent (or `readOnly`) renders the
   * P3 read-only view, so a conflicted timeline still shows its settings without offering an edit
   * the server would refuse.
   */
  onChange?: (patch: Partial<EditTimelineSettings>) => void;
  readOnly?: boolean;
  /** Whether the timeline holds clips; when true the frame-rate control is disabled with a visible reason. */
  hasClips?: boolean;
}

const ASPECT_OPTIONS: { value: AspectPolicy }[] = [{ value: 'fit' }, { value: 'fill' }, { value: 'stretch' }];

/**
 * Timeline settings: resolution, rational rate, sample rate, pixel aspect, aspect policy, start
 * timecode. Read-only until P4; since P4 the fields edit a local draft and **Apply** dispatches
 * exactly the keys that changed as ONE `setTimelineSettings` op (one undo step), so a slip of the
 * mouse on a number input never becomes a document revision by itself.
 */
export function TimelineSettingsPanel({ settings, onChange, readOnly = false, hasClips }: TimelineSettingsPanelProps) {
  const tx = useT('editor.panels.timelineSettingsPanel');
  const nf = useFormat();
  const fps = settings.rate.den === 0 ? 0 : settings.rate.num / settings.rate.den;
  const editable = Boolean(onChange) && !readOnly;
  // The draft is an overlay of edited keys over the live settings, so an undo or a remote change
  // shows through immediately and no effect has to copy props into state.
  const [overrides, setOverrides] = useState<Partial<EditTimelineSettings>>({});
  const [fadeError, setFadeError] = useState<string | null>(null);
  const draft: EditTimelineSettings = { ...settings, ...overrides };
  const setDraft = (next: EditTimelineSettings) => setOverrides(next);
  const draftFades: ProgramFades = draft.program?.fades ?? {};

  const commitFades = (next: ProgramFades) => {
    const rest: ProgramIntent = { ...(draft.program ?? {}) };
    delete rest.fades;
    const program: ProgramIntent = Object.keys(next).length > 0 ? { ...rest, fades: next } : rest;
    setDraft({ ...draft, program: Object.keys(program).length > 0 ? program : null });
  };
  const setFadeMs = (field: FadeField, value: string | number) => {
    if (value === '') {
      const next: ProgramFades = { ...draftFades };
      delete next[field];
      setFadeError(null);
      commitFades(next);
      return;
    }
    if (typeof value !== 'number' || !Number.isFinite(value)) return;
    if (!Number.isInteger(value)) {
      setFadeError(tx('fadeWholeMs'));
      return;
    }
    if (value < 0) {
      setFadeError(tx('fadeNegative'));
      return;
    }
    if (value > PROGRAM_FADE_MAX_MS) {
      setFadeError(tx('fadeCap', { max: PROGRAM_FADE_MAX_MS }));
      return;
    }
    setFadeError(null);
    commitFades({ ...draftFades, [field]: value });
  };
  const setFadeColor = (value: string | null) => {
    const next: ProgramFades = { ...draftFades };
    if (value === 'black' || value === 'white') next.color = value;
    else delete next.color;
    commitFades(next);
  };

  const draftGrade: ProgramGrade = draft.program?.grade ?? {};
  const commitGrade = (next: ProgramGrade | null) => {
    const rest: ProgramIntent = { ...(draft.program ?? {}) };
    if (next !== null && Object.keys(next).length > 0) rest.grade = next;
    else delete rest.grade;
    setDraft({ ...draft, program: Object.keys(rest).length > 0 ? rest : null });
  };
  const setGradeLook = (value: string | null) => {
    if (value === null || value === 'none') {
      commitGrade(null);
      return;
    }
    commitGrade({ ...draftGrade, look: value as (typeof GRADE_LOOKS)[number] });
  };
  const setGradeTone = (field: 'strength' | 'shadowTone' | 'highlightTone', value: string | null) => {
    const next: ProgramGrade = { ...draftGrade };
    if (value === null) delete next[field];
    else if (field === 'strength') next.strength = value as (typeof GRADE_STRENGTHS)[number];
    else if (field === 'shadowTone') next.shadowTone = value as (typeof GRADE_SHADOW_TONES)[number];
    else next.highlightTone = value as (typeof GRADE_HIGHLIGHT_TONES)[number];
    commitGrade(Object.keys(next).length > 0 ? next : null);
  };
  const gradeLook = draftGrade.look ?? 'none';
  const gradeChosen = gradeLook !== 'none';

  const row = (label: string, value: string, testId: string) => (
    <Group justify="space-between" key={label}>
      <Text size="xs" c="dimmed">
        {label}
      </Text>
      <Text size="xs" ff="monospace" data-testid={testId}>
        {value}
      </Text>
    </Group>
  );

  if (!editable) {
    return (
      <EditorPanel title={tx('timelineSettings')} testId="timeline-settings-panel">
      <Stack gap={4}>
        {row(tx('resolution'), `${settings.width}×${settings.height}`, 'settings-resolution') /* eslint-disable-line i18next/no-literal-string -- ids, units and test ids, not copy */}
        {row(tx('frameRate2'), `${settings.rate.num}/${settings.rate.den} (${nf.number(fps, { minimumFractionDigits: 3, maximumFractionDigits: 3 })} fps)`, 'settings-rate') /* eslint-disable-line i18next/no-literal-string -- ids, units and test ids, not copy */}
        {row(tx('sampleRate'), `${settings.sampleRate} Hz`, 'settings-sample-rate') /* eslint-disable-line i18next/no-literal-string -- ids, units and test ids, not copy */}
        {row(tx('pixelAspect'), `${settings.pixelAspect.num}:${settings.pixelAspect.den}`, 'settings-par') /* eslint-disable-line i18next/no-literal-string -- ids, units and test ids, not copy */}
        {row(tx('aspectPolicy2'), settings.aspectPolicy, 'settings-aspect-policy') /* eslint-disable-line i18next/no-literal-string -- ids, units and test ids, not copy */}
        {row(tx('startTimecode2'), `${settings.startTimecodeFrames} f`, 'settings-start-tc') /* eslint-disable-line i18next/no-literal-string -- ids, units and test ids, not copy */}
        <Text size="xs" c="dimmed">
          {readOnly ? tx('readOnlyWhileThis') : tx('readOnly')}
        </Text>
      </Stack>
      </EditorPanel>
    );
  }

  const patch: Partial<EditTimelineSettings> = {};
  if (draft.width !== settings.width) patch.width = draft.width;
  if (draft.height !== settings.height) patch.height = draft.height;
  if (draft.rate.num !== settings.rate.num || draft.rate.den !== settings.rate.den) patch.rate = { ...draft.rate };
  if (draft.sampleRate !== settings.sampleRate) patch.sampleRate = draft.sampleRate;
  if (draft.pixelAspect.num !== settings.pixelAspect.num || draft.pixelAspect.den !== settings.pixelAspect.den) patch.pixelAspect = { ...draft.pixelAspect };
  if (draft.aspectPolicy !== settings.aspectPolicy) patch.aspectPolicy = draft.aspectPolicy;
  if (draft.startTimecodeFrames !== settings.startTimecodeFrames) patch.startTimecodeFrames = draft.startTimecodeFrames;
  if (JSON.stringify(draft.program ?? null) !== JSON.stringify(settings.program ?? null)) patch.program = draft.program ?? null;
  const dirty = Object.keys(patch).length > 0;
  const rateLocked = hasClips === true;
  const rateChoice = draft.rate.den === 1 && FRAME_RATE_CHOICES.includes(draft.rate.num) ? String(draft.rate.num) : CUSTOM_RATE;
  const int = (v: string | number, fallback: number) => (typeof v === 'number' && Number.isInteger(v) ? v : fallback);

  return (
    <EditorPanel title={tx('timelineSettings')} testId="timeline-settings-panel">
    <Stack gap={6}>
      <Select
        label={tx('format')}
        size="xs"
        value={formatForSize(draft.width, draft.height)?.key ?? CUSTOM_FORMAT}
        allowDeselect={false}
        data={[...TIMELINE_FORMATS.map((f) => ({ value: f.key, label: f.label })), { value: CUSTOM_FORMAT, label: tx('customSize') }]}
        onChange={(v) => {
          const f = TIMELINE_FORMATS.find((x) => x.key === v);
          if (f) setDraft({ ...draft, width: f.width, height: f.height });
        }}
        comboboxProps={{ withinPortal: true }}
        data-testid="settings-format"
      />
      <Select
        label={tx('frameRate')}
        size="xs"
        value={rateChoice}
        allowDeselect={false}
        disabled={rateLocked}
        data={[
          ...FRAME_RATE_CHOICES.map((n) => ({ value: String(n), label: tx('framesPerSecond', { n }) })),
          ...(rateChoice === CUSTOM_RATE ? [{ value: CUSTOM_RATE, label: tx('framesPerSecond2', { v1: describeFrameRate(draft.rate) }) }] : []),
        ]}
        onChange={(v) => {
          const n = Number(v);
          if (Number.isFinite(n) && n > 0) setDraft({ ...draft, rate: { num: n, den: 1 } });
        }}
        comboboxProps={{ withinPortal: true }}
        data-testid="settings-fps"
      />
      {rateLocked ? (
        <Text size="xs" c="dimmed" data-testid="settings-rate-locked">
          {FRAME_RATE_LOCKED_REASON}
        </Text>
      ) : null}
      <Group grow>
        <NumberInput label={tx('width')} size="xs" min={16} value={draft.width} onChange={(v) => setDraft({ ...draft, width: int(v, draft.width) })} data-testid="settings-width" />
        <NumberInput label={tx('height')} size="xs" min={16} value={draft.height} onChange={(v) => setDraft({ ...draft, height: int(v, draft.height) })} data-testid="settings-height" />
      </Group>
      <Group grow>
        <NumberInput label={tx('rateNum')} size="xs" min={1} disabled={rateLocked} value={draft.rate.num} onChange={(v) => setDraft({ ...draft, rate: { ...draft.rate, num: int(v, draft.rate.num) } })} data-testid="settings-rate-num" />
        <NumberInput label={tx('rateDen')} size="xs" min={1} disabled={rateLocked} value={draft.rate.den} onChange={(v) => setDraft({ ...draft, rate: { ...draft.rate, den: int(v, draft.rate.den) } })} data-testid="settings-rate-den" />
      </Group>
      <Text size="xs" c="dimmed" data-testid="settings-rate">
        {`${draft.rate.num}/${draft.rate.den} = ${nf.number(draft.rate.den === 0 ? 0 : draft.rate.num / draft.rate.den, { minimumFractionDigits: 3, maximumFractionDigits: 3 })} fps`}
      </Text>
      <NumberInput label={tx('sampleRateHz')} size="xs" min={8000} value={draft.sampleRate} onChange={(v) => setDraft({ ...draft, sampleRate: int(v, draft.sampleRate) })} data-testid="settings-sample-rate" />
      <Group grow>
        <NumberInput label={tx('pixelAspectNum')} size="xs" min={1} value={draft.pixelAspect.num} onChange={(v) => setDraft({ ...draft, pixelAspect: { ...draft.pixelAspect, num: int(v, draft.pixelAspect.num) } })} />
        <NumberInput label={tx('pixelAspectDen')} size="xs" min={1} value={draft.pixelAspect.den} onChange={(v) => setDraft({ ...draft, pixelAspect: { ...draft.pixelAspect, den: int(v, draft.pixelAspect.den) } })} />
      </Group>
      <Select label={tx('aspectPolicy')} size="xs" data={ASPECT_OPTIONS.map((o) => ({ value: o.value, label: tx(`aspectOptions.${o.value}`) }))} value={draft.aspectPolicy} allowDeselect={false} onChange={(v) => v && setDraft({ ...draft, aspectPolicy: v as AspectPolicy })} data-testid="settings-aspect-policy" />
      <TimecodeInput label={tx('startTimecode')} size="xs" frames={draft.startTimecodeFrames} rate={draft.rate} onCommit={(frames) => setDraft({ ...draft, startTimecodeFrames: frames })} data-testid="settings-start-tc" />
      <Text size="xs" fw={600} data-testid="settings-program-fades-heading">
        {tx('programFades')}
      </Text>
      <Group grow>
        <NumberInput label={tx('videoFadeIn')} size="xs" min={0} max={PROGRAM_FADE_MAX_MS} clampBehavior="none" value={draftFades.videoInMs ?? ''} onChange={(v) => setFadeMs('videoInMs', v)} data-testid="settings-fade-video-in" />
        <NumberInput label={tx('videoFadeOut')} size="xs" min={0} max={PROGRAM_FADE_MAX_MS} clampBehavior="none" value={draftFades.videoOutMs ?? ''} onChange={(v) => setFadeMs('videoOutMs', v)} data-testid="settings-fade-video-out" />
      </Group>
      <Group grow>
        <NumberInput label={tx('audioFadeIn')} size="xs" min={0} max={PROGRAM_FADE_MAX_MS} clampBehavior="none" value={draftFades.audioInMs ?? ''} onChange={(v) => setFadeMs('audioInMs', v)} data-testid="settings-fade-audio-in" />
        <NumberInput label={tx('audioFadeOut')} size="xs" min={0} max={PROGRAM_FADE_MAX_MS} clampBehavior="none" value={draftFades.audioOutMs ?? ''} onChange={(v) => setFadeMs('audioOutMs', v)} data-testid="settings-fade-audio-out" />
      </Group>
      <Select
        label={tx('fadeColor')}
        size="xs"
        clearable
        placeholder={tx('fadeColorNone')}
        data={[{ value: 'black', label: tx('fadeColorBlack') }, { value: 'white', label: tx('fadeColorWhite') }]}
        value={draftFades.color ?? null}
        onChange={setFadeColor}
        comboboxProps={{ withinPortal: true }}
        data-testid="settings-fade-color"
      />
      {fadeError ? (
        <Text size="xs" c="red" data-testid="settings-fade-error">
          {fadeError}
        </Text>
      ) : null}
      <Text size="xs" c="dimmed">
        {tx('fadesHint', { max: PROGRAM_FADE_MAX_MS })}
      </Text>
      <Text size="xs" fw={600} data-testid="settings-program-grade-heading">
        {tx('programGrade')}
      </Text>
      <Select
        label={tx('gradeLook')}
        size="xs"
        allowDeselect={false}
        data={GRADE_LOOKS.map((look) => ({ value: look, label: tx(`gradeLooks.${look}`) }))}
        value={gradeLook}
        onChange={setGradeLook}
        comboboxProps={{ withinPortal: true }}
        data-testid="settings-grade-look"
      />
      {gradeChosen ? (
        <>
          <Group grow>
            <Select
              label={tx('gradeStrength')}
              size="xs"
              clearable
              placeholder={tx('gradeDefault')}
              data={GRADE_STRENGTHS.map((v) => ({ value: v, label: tx(`gradeStrengths.${v}`) }))}
              value={draftGrade.strength ?? null}
              onChange={(v) => setGradeTone('strength', v)}
              comboboxProps={{ withinPortal: true }}
              data-testid="settings-grade-strength"
            />
            <Select
              label={tx('gradeShadowTone')}
              size="xs"
              clearable
              placeholder={tx('gradeDefault')}
              data={GRADE_SHADOW_TONES.map((v) => ({ value: v, label: tx(`gradeShadowTones.${v}`) }))}
              value={draftGrade.shadowTone ?? null}
              onChange={(v) => setGradeTone('shadowTone', v)}
              comboboxProps={{ withinPortal: true }}
              data-testid="settings-grade-shadow"
            />
          </Group>
          <Select
            label={tx('gradeHighlightTone')}
            size="xs"
            clearable
            placeholder={tx('gradeDefault')}
            data={GRADE_HIGHLIGHT_TONES.map((v) => ({ value: v, label: tx(`gradeHighlightTones.${v}`) }))}
            value={draftGrade.highlightTone ?? null}
            onChange={(v) => setGradeTone('highlightTone', v)}
            comboboxProps={{ withinPortal: true }}
            data-testid="settings-grade-highlight"
          />
          <Text size="xs" c="dimmed">
            {tx('gradeHint')}
          </Text>
        </>
      ) : null}
      <Group justify="flex-end" gap={4}>
        <Button size="compact-xs" fz="xs" variant="subtle" disabled={!dirty} onClick={() => setOverrides({})}>
          {tx('revert')}
        </Button>
        <Button size="compact-xs" fz="xs" disabled={!dirty} onClick={() => { onChange?.(patch); setOverrides({}); }} data-testid="settings-apply">
          {tx('apply')}
        </Button>
      </Group>
      <Text size="xs" c="dimmed">
        {tx('applyWritesOneUndoable')}
      </Text>
    </Stack>
    </EditorPanel>
  );
}
