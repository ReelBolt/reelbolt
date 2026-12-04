'use client';

import React, { useMemo, useState } from 'react';
import { Alert, Box, Button, Divider, Group, Modal, NumberInput, Select, Stack, Text, TextInput } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { IconPin } from '@tabler/icons-react';
import type { EditOp } from '@/lib/editing/engine';
import type { EditTimeline, InsertContentRef, MediaClip } from '@/lib/editing/types';
import { useProjectFiles } from '@/lib/hooks/use-files';
import { isMissingMedia, quadAtPlayhead, useInsertRegions, type InsertRegion } from '@/lib/editing/api/insert-regions';
import {
  PIN_SCREEN_WORD_DEFAULTS,
  REGION_ID,
  buildPinScreenOps,
  contentForFile,
  documentFps,
  parseContentRef,
  pinWindowFor,
  type PinScreenRefusal,
  type PinScreenWords,
} from '@/lib/editing/media/pin-screen';
import { mediaRefOf } from '@/lib/editing/preview/scheduler';
import { newGuid } from '@/lib/editing/ids';
import { useT } from '@/i18n';

export interface PinScreenControlProps {
  doc: EditTimeline;
  clip: MediaClip;
  projectId: string;
  readOnly: boolean;
  /** Applies the one undoable action; false when the editor refused it (void when the host reports its own refusal). */
  onApply: (ops: readonly EditOp[], label: string) => boolean | void;
  /** The frame the approximate quad is drawn for (absent: the clip's start). */
  playheadFrame?: number;
  testPrefix?: string;
}

const IMAGE_OR_VIDEO = /^(image|video)\//i;

function seconds(value: number): string {
  return `${value.toFixed(1)}s`;
}

/** The content refs the person can type: a project file or a rendered step result (a run step has no history here). */
function contentRefOf(fileId: string | null, text: string): { content: InsertContentRef | null; refusal: 'none' | 'step-content' | 'no-content' } {
  if (text.trim().length > 0) {
    const parsed = parseContentRef(text);
    if (parsed.content) return { content: parsed.content, refusal: 'none' };
    return { content: null, refusal: parsed.refusal === 'step-content' ? 'step-content' : 'no-content' };
  }
  if (!fileId) return { content: null, refusal: 'none' };
  const content = contentForFile(fileId);
  return content ? { content, refusal: 'none' } : { content: null, refusal: 'no-content' };
}

function sourceFrameAt(clip: MediaClip, playheadFrame: number, fps: number): number {
  const sourceIn = clip.sourceIn ?? 0;
  const rate = clip.playbackRate && clip.playbackRate > 0 ? clip.playbackRate : 1;
  const length = clip.hold ? 1 : Math.max(1, Math.round((clip.recordOut - clip.recordIn) * rate));
  const progress = clip.recordOut > clip.recordIn ? Math.min(1, Math.max(0, (playheadFrame - clip.recordIn) / (clip.recordOut - clip.recordIn))) : 0;
  const source = clip.reverse ? sourceIn + length - progress * length : sourceIn + progress * length;
  return Math.round(source);
}

function QuadPreview({ region, sourceFrame }: { region: InsertRegion; sourceFrame: number }) {
  const t = useT('editor-misc.pinScreen');
  const key = quadAtPlayhead(region, sourceFrame);
  if (!key || key.corners.length < 4) {
    return (
      <Alert color="gray" p="xs" data-testid="pin-screen-no-quad">
        {t('noQuad')}
      </Alert>
    );
  }
  const [tl, tr, bl, br] = key.corners;
  const points = [tl, tr, br, bl].map((c) => `${c.x * 100},${c.y * 100}`).join(' ');
  return (
    <Box data-testid="pin-screen-preview">
      <svg viewBox="0 0 100 100" preserveAspectRatio="none" style={{ width: '100%', maxWidth: 320, aspectRatio: '16 / 9', background: 'var(--rb-ed-well, #111)', border: '1px solid var(--rb-ed-border, #333)' }} role="img" aria-label={t('previewLabel')}>
        <polygon points={points} fill="rgba(64, 160, 255, 0.25)" stroke="#4aa3ff" strokeWidth="1" vectorEffect="non-scaling-stroke" />
      </svg>
      <Text size="xs" c="dimmed" data-testid="pin-screen-approximate">
        {t('previewApproximate')}
      </Text>
    </Box>
  );
}

/**
 * "Pin a screen": reads the clip's tracked regions, lets the person pick one and the content, and creates ONE
 * undoable action — `addTrack` Inserts (when absent) plus `placeOnTop` of an insert clip that carries only the
 * insert intent. The quad drawn here is the tracked region as read, marked approximate: the render resolves it.
 */
export function PinScreenControl({ doc, clip, projectId, readOnly, onApply, playheadFrame, testPrefix = '' }: PinScreenControlProps) {
  const t = useT('editor-misc.pinScreen');
  const [open, setOpen] = useState(false);
  const [regionId, setRegionId] = useState<string | null>(null);
  const [fileId, setFileId] = useState<string | null>(null);
  const [contentText, setContentText] = useState('');
  const [words, setWords] = useState<PinScreenWords>(PIN_SCREEN_WORD_DEFAULTS);
  const [problem, setProblem] = useState<PinScreenRefusal | 'step-content' | 'no-content' | null>(null);

  const mediaRef = mediaRefOf(clip.assetRef);
  const { data, error, isLoading } = useInsertRegions(open ? projectId : null, mediaRef);
  const { data: files } = useProjectFiles(projectId);

  const regions = useMemo(() => (data?.regions ?? []).filter((r) => REGION_ID.test(r.id)), [data]);
  const region = regions.find((r) => r.id === regionId) ?? null;
  const fps = documentFps(doc);
  const sourceFrame = sourceFrameAt(clip, playheadFrame ?? clip.recordIn, fps);

  const contentOptions = useMemo(
    () =>
      (files ?? [])
        .filter((f) => IMAGE_OR_VIDEO.test(f.mimeType))
        .map((f) => ({ value: f.id, label: f.originalFileName })),
    [files],
  );

  const chosen = contentRefOf(fileId, contentText);
  const window = region ? pinWindowFor(clip, region, fps) : null;
  const canCreate = !readOnly && !!region && !!chosen.content && !!window?.window;

  const choose = (value: string | null) => {
    setRegionId(value);
    setProblem(null);
  };

  const create = () => {
    if (!region) return;
    const plan = buildPinScreenOps({ doc, clip, region, content: chosen.content, words, newId: newGuid, newTrackId: newGuid });
    if (plan.refusal) {
      setProblem(plan.refusal);
      return;
    }
    if (onApply(plan.ops, t('actionLabel', { region: region.id })) === false) return;
    notifications.show({ color: 'green', message: t('created') });
    setOpen(false);
    setProblem(null);
  };

  const refusalText = (code: PinScreenRefusal | 'step-content' | 'no-content'): string => {
    switch (code) {
      case 'not-media': return t('refusalNotMedia');
      case 'no-region': return t('refusalNoRegion');
      case 'region-outside-clip': return t('refusalOutside');
      case 'no-window': return t('refusalNoWindow');
      case 'no-content': return t('refusalNoContent');
      case 'step-content': return t('refusalStepContent');
    }
  };

  const noAnalysis = !isLoading && (!data || !data.analysed || regions.length === 0);
  const analysisReason = error ? (isMissingMedia(error) ? null : (error as Error).message) : data?.reason ?? null;

  return (
    <>
      <Button size="compact-sm" fz="xs" variant="light" leftSection={<IconPin size={14} />} disabled={readOnly} onClick={() => setOpen(true)} data-testid={`${testPrefix}pin-screen-open`}>
        {t('button')}
      </Button>
      <Modal opened={open} onClose={() => setOpen(false)} title={t('title')} size="lg" withinPortal data-testid={`${testPrefix}pin-screen-dialog`}>
        <Stack gap="sm">
          <Text size="xs" c="dimmed">
            {t('intro')}
          </Text>

          {isLoading && <Text size="sm">{t('loading')}</Text>}

          {noAnalysis && (
            <Alert color="yellow" p="xs" title={t('analysisNeededTitle')} data-testid="pin-screen-analysis-needed">
              <Text size="sm">{t('analysisHowTo')}</Text>
              {analysisReason && <Text size="xs" c="dimmed" mt={4}>{analysisReason}</Text>}
            </Alert>
          )}

          {!isLoading && !noAnalysis && (
            <Select
              label={t('regionLabel')}
              description={t('regionHint')}
              data={regions.map((r) => ({ value: r.id, label: t('regionOption', { id: r.id, start: seconds(r.sourceInSec), end: seconds(r.sourceOutSec) }) }))}
              value={regionId}
              onChange={choose}
              allowDeselect={false}
              disabled={readOnly}
              data-testid={`${testPrefix}pin-screen-region`}
            />
          )}

          {region && (
            <>
              <Divider label={t('previewSection')} labelPosition="left" />
              <QuadPreview region={region} sourceFrame={sourceFrame} />
              {window && !window.window && (
                <Alert color="orange" p="xs" data-testid="pin-screen-outside">
                  {t('refusalOutside')}
                </Alert>
              )}
              <Group gap="sm" align="flex-end" wrap="wrap">
                <Select
                  label={t('surfaceLabel')}
                  data={[{ value: 'auto', label: t('surfaceAuto') }, { value: 'flat', label: t('surfaceFlat') }, { value: 'mesh', label: t('surfaceMesh') }]}
                  value={words.surface}
                  onChange={(v) => v && setWords({ ...words, surface: v as PinScreenWords['surface'] })}
                  allowDeselect={false}
                  disabled={readOnly}
                  w={160}
                  data-testid={`${testPrefix}pin-screen-surface`}
                />
                <Select
                  label={t('matteLabel')}
                  data={[{ value: 'inherit', label: t('wordInherit') }, { value: 'none', label: t('wordNone') }]}
                  value={words.matte}
                  onChange={(v) => v && setWords({ ...words, matte: v as PinScreenWords['matte'] })}
                  allowDeselect={false}
                  disabled={readOnly}
                  w={140}
                  data-testid={`${testPrefix}pin-screen-matte`}
                />
                <Select
                  label={t('reflectionsLabel')}
                  data={[{ value: 'inherit', label: t('wordInherit') }, { value: 'none', label: t('wordNone') }]}
                  value={words.reflections}
                  onChange={(v) => v && setWords({ ...words, reflections: v as PinScreenWords['reflections'] })}
                  allowDeselect={false}
                  disabled={readOnly}
                  w={140}
                  data-testid={`${testPrefix}pin-screen-reflections`}
                />
                <Select
                  label={t('fitLabel')}
                  data={[{ value: 'auto', label: t('fitAuto') }, { value: 'contain', label: t('fitContain') }, { value: 'cover', label: t('fitCover') }, { value: 'stretch', label: t('fitStretch') }]}
                  value={words.fit ?? 'auto'}
                  onChange={(v) => v && setWords({ ...words, fit: v as PinScreenWords['fit'] })}
                  allowDeselect={false}
                  disabled={readOnly}
                  w={170}
                  data-testid={`${testPrefix}pin-screen-fit`}
                />
                <NumberInput
                  label={t('overscanLabel')}
                  value={words.overscan ?? 0.02}
                  onChange={(v) => setWords({ ...words, overscan: typeof v === 'number' ? v : null })}
                  min={0}
                  max={0.1}
                  step={0.01}
                  decimalScale={2}
                  disabled={readOnly}
                  w={130}
                  data-testid={`${testPrefix}pin-screen-overscan`}
                />
              </Group>
            </>
          )}

          {!isLoading && !noAnalysis && (
            <>
              <Divider label={t('contentSection')} labelPosition="left" />
              <Select
                label={t('contentLabel')}
                data={contentOptions}
                value={fileId}
                onChange={(v) => { setFileId(v); setProblem(null); }}
                searchable
                clearable
                disabled={readOnly}
                data-testid={`${testPrefix}pin-screen-content`}
              />
              <TextInput
                label={t('contentRefLabel')}
                description={t('contentRefHint')}
                value={contentText}
                onChange={(e) => { setContentText(e.currentTarget.value); setProblem(null); }}
                disabled={readOnly}
                data-testid={`${testPrefix}pin-screen-content-ref`}
              />
            </>
          )}

          {(problem || chosen.refusal === 'step-content' || chosen.refusal === 'no-content') && (
            <Alert color="red" p="xs" data-testid={`${testPrefix}pin-screen-problem`}>
              {refusalText(problem ?? (chosen.refusal as 'step-content' | 'no-content'))}
            </Alert>
          )}

          <Group justify="flex-end">
            <Button variant="default" onClick={() => setOpen(false)}>
              {t('cancel')}
            </Button>
            <Button onClick={create} disabled={!canCreate} data-testid={`${testPrefix}pin-screen-create`}>
              {t('create')}
            </Button>
          </Group>
        </Stack>
      </Modal>
    </>
  );
}
