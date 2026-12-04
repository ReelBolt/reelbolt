'use client';

import React, { useState } from 'react';
import { Alert, Button, Checkbox, Group, Modal, NumberInput, Select, Stack, Text } from '@mantine/core';
import { IconWaveSine } from '@tabler/icons-react';
import { ApiError } from '@/lib/api/client';
import { describeError } from '@/lib/api/describe-error';
import type { EditTimeline } from '@/lib/editing/types';
import type { EditorStore } from '@/lib/editing/store';
import { mediaRefOf } from '@/lib/editing/preview';
import { getEditTimeline } from '@/lib/editing/sync/api';
import {
  DEFAULT_SILENCE_POLICY,
  silenceTrimRefusal,
  trimSilence,
  type SilenceSides,
  type SilenceTrimMode,
  type SilenceTrimPolicy,
  type SilenceTrimReport,
  type SilenceTrimScope,
} from '@/lib/editing/api/silence-trim';
import { silenceReportSentence } from '@/lib/editing/silence/report-sentence';
import { useFormat, useT } from '@/i18n';

const MODES: readonly SilenceTrimMode[] = ['Remove', 'Cap', 'Pad', 'Mute'];
const SIDES: readonly SilenceSides[] = ['Both', 'Before', 'After'];

/** The full catalogue keys, as literals, so the catalogue's used-keys scan can see them. */
const MODE_LABEL: Record<SilenceTrimMode, string> = {
  Remove: 'editor.panels.silenceTrim.mode_Remove',
  Cap: 'editor.panels.silenceTrim.mode_Cap',
  Pad: 'editor.panels.silenceTrim.mode_Pad',
  Mute: 'editor.panels.silenceTrim.mode_Mute',
};
const SIDE_LABEL: Record<SilenceSides, string> = {
  Both: 'editor.panels.silenceTrim.side_Both',
  Before: 'editor.panels.silenceTrim.side_Before',
  After: 'editor.panels.silenceTrim.side_After',
};

export interface SilenceTrimDialogProps {
  opened: boolean;
  onClose: () => void;
  projectId: string;
  timelineId: string;
  doc: EditTimeline;
  /** The store the trim is made from and, on success, installed into as one undo step. */
  store: EditorStore;
  /** The selected clip ids: the optional scope narrows to their sources. */
  selection: readonly string[];
  readOnly: boolean;
  /** Other edits are not saved yet; the trim would drop them, so Apply waits. */
  dirty: boolean;
}

/**
 * The silence-trim dialog: the shared planner's policy in plain words (Remove, Cap, Pad, Mute; the
 * minimum silence, the pad, the cap and the sides), optionally narrowed to the selected clips'
 * sources. Apply posts the store's revision to the route, which plans and commits the change as one
 * revision; the returned document is installed as one undo step and the planner's report is shown as
 * a sentence. The route has no dry run, so the dialog says plainly that nothing changes until Apply.
 */
export function SilenceTrimDialog({ opened, onClose, projectId, timelineId, doc, store, selection, readOnly, dirty }: SilenceTrimDialogProps) {
  const tx = useT('editor.panels.silenceTrim');
  const tAll = useT();
  const f = useFormat();
  const [mode, setMode] = useState<SilenceTrimMode>(DEFAULT_SILENCE_POLICY.mode);
  const [minSilenceMs, setMinSilenceMs] = useState<number>(DEFAULT_SILENCE_POLICY.minSilenceMs);
  const [padMs, setPadMs] = useState<number>(DEFAULT_SILENCE_POLICY.padMs);
  const [maxGapMs, setMaxGapMs] = useState<number>(DEFAULT_SILENCE_POLICY.maxGapMs);
  const [sides, setSides] = useState<SilenceSides>(DEFAULT_SILENCE_POLICY.sides);
  const [scopeOnly, setScopeOnly] = useState(false);
  const [busy, setBusy] = useState(false);
  const [report, setReport] = useState<SilenceTrimReport | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [stale, setStale] = useState(false);

  const selectedMediaRefs = Array.from(new Set(
    doc.tracks
      .flatMap((track) => track.items)
      .filter((item) => selection.includes(item.id) && item.type === 'mediaClip')
      .map((item) => (item.type === 'mediaClip' ? mediaRefOf(item.assetRef) : null))
      .filter((ref): ref is string => ref !== null),
  ));
  const canScope = selectedMediaRefs.length > 0;
  const scoped = scopeOnly && canScope;

  const policy: SilenceTrimPolicy = {
    mode,
    minSilenceMs: Math.max(0, Math.trunc(minSilenceMs)),
    padMs: Math.max(0, Math.trunc(padMs)),
    maxGapMs: Math.max(0, Math.trunc(maxGapMs)),
    sides,
  };

  const apply = async () => {
    setBusy(true);
    setError(null);
    setStale(false);
    try {
      const scope: SilenceTrimScope | undefined = scoped ? { mediaRefs: selectedMediaRefs } : undefined;
      const response = await trimSilence(projectId, timelineId, {
        baseRevision: store.getState().revision,
        policy,
        ...(scope ? { scope } : {}),
      });
      if (response.applied) {
        const latest = await getEditTimeline(projectId, timelineId);
        store.adoptServerDocument(latest.document, latest.revision, tx('undoLabel'));
      }
      setReport(response.report);
    } catch (caught) {
      if (caught instanceof ApiError && caught.status === 409) {
        await refresh();
        setStale(true);
      } else {
        setError(silenceTrimRefusal(caught instanceof ApiError ? caught.body : undefined) ?? describeError(tAll, caught));
      }
    } finally {
      setBusy(false);
    }
  };

  const refresh = async () => {
    try {
      const latest = await getEditTimeline(projectId, timelineId);
      store.replaceDocument(latest.document, latest.revision);
    } catch (caught) {
      setError(describeError(tAll, caught));
    }
  };

  const blocked = readOnly || dirty || busy;

  return (
    <Modal opened={opened} onClose={onClose} title={tx('title')} size="md" data-testid="silence-trim-dialog">
      <Stack gap="sm">
        <Select
          label={tx('mode')}
          description={tx('modeHint')}
          data={MODES.map((value) => ({ value, label: tAll(MODE_LABEL[value]) }))}
          value={mode}
          onChange={(value) => value && setMode(value as SilenceTrimMode)}
          allowDeselect={false}
          disabled={readOnly}
          data-testid="silence-trim-mode"
        />
        <Group grow align="flex-start">
          <NumberInput label={tx('minSilence')} description={tx('minSilenceHint')} min={0} value={minSilenceMs} onChange={(value) => setMinSilenceMs(typeof value === 'number' ? value : 0)} disabled={readOnly} data-testid="silence-trim-min" />
          <NumberInput label={tx('pad')} description={tx('padHint')} min={0} value={padMs} onChange={(value) => setPadMs(typeof value === 'number' ? value : 0)} disabled={readOnly} data-testid="silence-trim-pad" />
        </Group>
        <Group grow align="flex-start">
          <NumberInput label={tx('maxGap')} description={tx('maxGapHint')} min={0} value={maxGapMs} onChange={(value) => setMaxGapMs(typeof value === 'number' ? value : 0)} disabled={readOnly} data-testid="silence-trim-max" />
          <Select
            label={tx('sides')}
            data={SIDES.map((value) => ({ value, label: tAll(SIDE_LABEL[value]) }))}
            value={sides}
            onChange={(value) => value && setSides(value as SilenceSides)}
            allowDeselect={false}
            disabled={readOnly}
            data-testid="silence-trim-sides"
          />
        </Group>
        <Checkbox
          label={tx('scope')}
          description={canScope ? tx('scopeHint') : tx('scopeNoSelection')}
          checked={scoped}
          disabled={readOnly || !canScope}
          onChange={(event) => setScopeOnly(event.currentTarget.checked)}
          data-testid="silence-trim-scope"
        />
        {!report && !error && !stale && (
          <Text size="xs" c="dimmed" data-testid="silence-trim-preview">
            {tx('previewNote')}
          </Text>
        )}
        {stale && (
          <Alert color="yellow" data-testid="silence-trim-stale">
            {tx('stale')}
          </Alert>
        )}
        {error && (
          <Alert color="red" data-testid="silence-trim-error">
            {error}
          </Alert>
        )}
        {report && (
          <Text size="sm" fw={500} data-testid="silence-trim-report">
            {silenceReportSentence(tAll, f, report)}
          </Text>
        )}
        {dirty && (
          <Text size="xs" c="dimmed" data-testid="silence-trim-dirty">
            {tx('dirtyNote')}
          </Text>
        )}
        <Group justify="space-between">
          <Text size="xs" c="dimmed">
            {tx('appliesAsOneStep')}
          </Text>
          <Group gap="xs">
            <Button variant="subtle" onClick={onClose} data-testid="silence-trim-cancel">
              {tx('cancel')}
            </Button>
            <Button onClick={() => void apply()} loading={busy} disabled={blocked} leftSection={<IconWaveSine size={15} stroke={1.7} />} data-testid="silence-trim-apply">
              {tx('apply')}
            </Button>
          </Group>
        </Group>
      </Stack>
    </Modal>
  );
}
