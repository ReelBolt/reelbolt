'use client';

import React from 'react';
import { NumberInput, SegmentedControl, Select, Stack, Text } from '@mantine/core';
import { OVERLAY_AUDIO_WORDS } from '@/lib/editing/types';
import type { MediaOverlay } from '@/lib/editing/types';
import { TEXT_POSITIONS } from '@/lib/editing/engine';
import { useT } from '@/i18n';

const FORM_NONE = 'none';
const ANCHOR_DEFAULT = 'bottomRight';
const SIZE_DEFAULT = 0.3;
const OPACITY_DEFAULT = 1;
const AUDIO_DEFAULT = 'mute';

const AUDIO_KEYS: Readonly<Record<string, string>> = {
  keep: 'audioWords.keep',
  mute: 'audioWords.mute',
  duck: 'audioWords.duck',
};

const POSITION_KEYS: Readonly<Record<string, string>> = {
  topLeft: 'positions.topLeft',
  topCenter: 'positions.topCenter',
  topRight: 'positions.topRight',
  middleLeft: 'positions.middleLeft',
  center: 'positions.center',
  middleRight: 'positions.middleRight',
  bottomLeft: 'positions.bottomLeft',
  bottomCenter: 'positions.bottomCenter',
  bottomRight: 'positions.bottomRight',
};

export interface OverlayFieldsProps {
  overlay?: MediaOverlay | null;
  readOnly: boolean;
  onChange: (next: MediaOverlay | undefined, label: string) => void;
  testPrefix?: string;
}

/**
 * The overlay fields a media clip carries (`MediaClip.overlay`): the form (card or picture-in-picture),
 * pad anchor, size, opacity, sound word and safe margin. Every change is one `setProperty` on the
 * whole overlay, so undo restores the previous object.
 */
export function OverlayFields({ overlay, readOnly, onChange, testPrefix = 'overlay' }: OverlayFieldsProps) {
  const t = useT('editor.panels.overlayFields');
  const pad = useT('editor.panels.captionLookPicker');
  const form = overlay?.form ?? FORM_NONE;
  const anchor = overlay?.anchor ?? ANCHOR_DEFAULT;
  const size = overlay?.size ?? SIZE_DEFAULT;
  const opacity = overlay?.opacity ?? OPACITY_DEFAULT;
  const audio = overlay?.audio ?? AUDIO_DEFAULT;

  const base = (): MediaOverlay => overlay ?? { form: 'card', anchor, size, opacity, audio };
  const write = (next: MediaOverlay) => onChange(next, t('label'));
  const writeField = (patch: Partial<MediaOverlay>) => write({ ...base(), ...patch });

  const finite = (value: string | number): number | null => {
    const n = typeof value === 'number' ? value : Number(value);
    return Number.isFinite(n) ? n : null;
  };

  return (
    <Stack gap={6}>
      <SegmentedControl
        size="xs"
        fullWidth
        value={form}
        disabled={readOnly}
        onChange={(value) => {
          if (value === FORM_NONE) {
            onChange(undefined, t('removeLabel'));
            return;
          }
          write({ ...base(), form: value as MediaOverlay['form'] });
        }}
        data={[
          { value: FORM_NONE, label: t('formNone') },
          { value: 'card', label: t('formCard') },
          { value: 'pictureInPicture', label: t('formPictureInPicture') },
        ]}
        data-testid={`${testPrefix}-overlay-form`}
      />
      {overlay && (
        <>
          <Select
            size="xs"
            label={t('anchor')}
            data={TEXT_POSITIONS.map((p) => ({ value: p, label: pad(POSITION_KEYS[p]) }))}
            value={anchor}
            allowDeselect={false}
            disabled={readOnly}
            onChange={(value) => value && writeField({ anchor: value })}
            data-testid={`${testPrefix}-overlay-anchor`}
          />
          <NumberInput
            size="xs"
            label={t('size')}
            min={0.01}
            max={1}
            step={0.01}
            value={size}
            disabled={readOnly}
            onChange={(value) => {
              const n = finite(value);
              if (n !== null && n > 0 && n <= 1) writeField({ size: n });
            }}
            data-testid={`${testPrefix}-overlay-size`}
          />
          <NumberInput
            size="xs"
            label={t('opacity')}
            min={0}
            max={1}
            step={0.01}
            value={opacity}
            disabled={readOnly}
            onChange={(value) => {
              const n = finite(value);
              if (n !== null && n >= 0 && n <= 1) writeField({ opacity: n });
            }}
            data-testid={`${testPrefix}-overlay-opacity`}
          />
          <Select
            size="xs"
            label={t('audio')}
            data={OVERLAY_AUDIO_WORDS.map((word) => ({ value: word, label: t(AUDIO_KEYS[word]) }))}
            value={audio}
            allowDeselect={false}
            disabled={readOnly}
            onChange={(value) => value && writeField({ audio: value as MediaOverlay['audio'] })}
            data-testid={`${testPrefix}-overlay-audio`}
          />
          <NumberInput
            size="xs"
            label={t('safeMargin')}
            description={t('safeMarginHint')}
            min={0}
            max={0.15}
            step={0.01}
            value={overlay.safeMargin ?? ''}
            disabled={readOnly}
            onChange={(value) => {
              if (value === '') {
                writeField({ safeMargin: null });
                return;
              }
              const n = finite(value);
              if (n !== null && n >= 0 && n <= 0.15) writeField({ safeMargin: n });
            }}
            data-testid={`${testPrefix}-overlay-safe-margin`}
          />
        </>
      )}
      <Text size="xs" c="dimmed" data-testid={`${testPrefix}-overlay-note`}>
        {t('rangeNote')}
      </Text>
    </Stack>
  );
}
