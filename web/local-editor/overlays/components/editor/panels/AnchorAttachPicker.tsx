'use client';

import React, { useCallback, useMemo, useState } from 'react';
import { Alert, Badge, Button, Group, ScrollArea, Stack, Text } from '@mantine/core';
import useSWR from 'swr';
import { useT } from '@/i18n';
import type { EditOp } from '@/lib/editing/engine';
import type { EditTimeline } from '@/lib/editing/types';
import { useCapabilityOn } from '@/lib/editing/local/context';
import { listTimelineAnchors, type TimelineAnchor, type TimelineAnchorsResponse } from '@/lib/editing/sync/api';
import type { AnchorFamily } from '@/lib/editing/unplaced-anchors';
import { estimateMediaAnalysis, startMediaAnalysis, type AnalysisEstimate, type AnalysisKind } from '@/lib/editing/api/media-analysis';
import { anchorOutputFrame, attachAnchorOps, attachedAnchorIds, detachAnchorOps } from '@/lib/editing/anchors/attach';

export interface AnchorAttachPickerProps {
  projectId: string;
  timelineId: string;
  doc: EditTimeline;
  selection: readonly string[];
  readOnly: boolean;
  /** Apply the attach or detach ops as one undo step; `false` means the engine refused them. */
  onApply: (ops: EditOp[], label: string) => boolean | void;
}

const MAX_PAGE = 500;

function seconds(value: number): string {
  return `${value.toFixed(1)}s`;
}

/**
 * The catalogue picker: lists the timeline's published anchors with their kind, label, source and
 * output time and their honest not-analysed/unplaced state, and attaches the selection to one of
 * them through the engine's own `setProperty` + `move` ops. The list is the catalogue read, never a
 * second source of truth; whether an item is unplaced stays the document read's answer.
 */
export function AnchorAttachPicker({ projectId, timelineId, doc, selection, readOnly, onApply }: AnchorAttachPickerProps) {
  const tx = useT('editor.panels.anchorAttach');
  const { data, error, isLoading, mutate } = useSWR(
    useCapabilityOn('anchors') && projectId && timelineId ? `timeline-anchors:${projectId}:${timelineId}` : null,
    () => listTimelineAnchors(projectId, timelineId, { limit: MAX_PAGE }),
    {
      revalidateOnFocus: false,
      refreshInterval: (latest) => (hasWorkingKind(latest) ? 2000 : 0),
    },
  );
  const [more, setMore] = useState<TimelineAnchor[]>([]);
  const [cursor, setCursor] = useState<string | undefined>(undefined);
  const [loadingMore, setLoadingMore] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const [estimates, setEstimates] = useState<AnalysisEstimate[] | null>(null);
  const [analysisBusy, setAnalysisBusy] = useState(false);
  const [analysisStarted, setAnalysisStarted] = useState(false);
  const [analysisProblem, setAnalysisProblem] = useState<string | null>(null);

  const anchors = useMemo(() => [...(data?.anchors ?? []), ...more], [data, more]);
  const currentIds = useMemo(() => attachedAnchorIds(doc, selection), [doc, selection]);
  const allShareOne = currentIds.length === selection.length && new Set(currentIds).size === 1;

  const kindWords: Record<AnchorFamily, string> = {
    event: tx('kinds.event'),
    shot: tx('kinds.shot'),
    speech: tx('kinds.speech'),
    word: tx('kinds.word'),
    beat: tx('kinds.beat'),
    downbeat: tx('kinds.downbeat'),
    silence: tx('kinds.silence'),
    gap: tx('kinds.gap'),
    subject: tx('kinds.subject'),
    insert: tx('kinds.insert'),
    region: tx('kinds.region'),
    section: tx('kinds.section'),
    marker: tx('kinds.marker'),
  };
  const stateWords: Record<string, string> = {
    ready: tx('states.ready'),
    notAnalysed: tx('states.notAnalysed'),
    degraded: tx('states.degraded'),
    working: tx('states.working'),
    failed: tx('states.failed'),
    refused: tx('states.refused'),
    forbidden: tx('states.forbidden'),
    notFound: tx('states.notFound'),
    unavailable: tx('states.unavailable'),
  };
  const word = (kind: string): string => {
    const family = KIND_FAMILIES[kind];
    return family ? kindWords[family] : kind;
  };

  const apply = useCallback(
    (ops: EditOp[], label: string) => {
      if (ops.length === 0) return;
      setProblem(null);
      if (onApply(ops, label) === false) setProblem(tx('refused'));
    },
    [onApply, tx],
  );

  const attach = (anchor: TimelineAnchor) => {
    apply(attachAnchorOps(doc, selection, anchor), tx('attach'));
  };

  const detach = () => {
    apply(detachAnchorOps(doc, selection), tx('detach'));
  };

  const loadMore = async () => {
    const next = cursor ?? data?.nextCursor;
    if (!next || loadingMore) return;
    setLoadingMore(true);
    try {
      const page = await listTimelineAnchors(projectId, timelineId, { limit: MAX_PAGE, cursor: next });
      setMore((current) => [...current, ...page.anchors]);
      setCursor(page.nextCursor);
    } catch {
      setProblem(tx('loadFailed'));
    } finally {
      setLoadingMore(false);
    }
  };

  const notAnalysedKinds = useMemo(
    () => (data?.media ?? []).flatMap((report) => Object.values(report.kinds)).filter((state) => state.state !== 'ready'),
    [data],
  );

  const analysisTargets = useMemo(() => {
    const targets: Array<{ mediaRef: string; kinds: AnalysisKind[] }> = [];
    for (const report of data?.media ?? []) {
      const kinds: AnalysisKind[] = [];
      for (const state of Object.values(report.kinds)) {
        const kind = ANALYSIS_KIND_OF[state.kind];
        if (!kind || (state.state !== 'notAnalysed' && state.state !== 'failed') || kinds.includes(kind)) continue;
        kinds.push(kind);
      }
      if (kinds.length > 0) targets.push({ mediaRef: report.mediaRef, kinds });
    }
    return targets;
  }, [data]);

  const priceLine = (priced: readonly AnalysisEstimate[]): string => {
    if (priced.some((estimate) => estimate.unavailableReason)) return tx('analysisUnavailable');
    if (priced.every((estimate) => !estimate.billingEnabled || estimate.cached)) return tx('analysisFree');
    const credits = priced.reduce((sum, estimate) => sum + (estimate.cached ? 0 : (estimate.credits ?? 0)), 0);
    return credits > 0 ? tx('analysisCredits', { credits }) : tx('analysisFree');
  };
  const canStart = estimates !== null && estimates.every((estimate) => !estimate.unavailableReason && estimate.affordable);

  const priceAnalysis = async () => {
    setAnalysisBusy(true);
    setAnalysisProblem(null);
    try {
      setEstimates(
        await Promise.all(analysisTargets.map((target) => estimateMediaAnalysis(projectId, target.mediaRef, target.kinds))),
      );
    } catch {
      setAnalysisProblem(tx('analysisFailedTryAgain'));
    } finally {
      setAnalysisBusy(false);
    }
  };

  const runAnalysis = async () => {
    setAnalysisBusy(true);
    setAnalysisProblem(null);
    try {
      await Promise.all(analysisTargets.map((target) => startMediaAnalysis(projectId, target.mediaRef, target.kinds)));
      await mutate();
      setEstimates(null);
      setAnalysisStarted(true);
    } catch {
      setAnalysisProblem(tx('analysisFailedTryAgain'));
    } finally {
      setAnalysisBusy(false);
    }
  };

  return (
    <Stack gap={6} data-testid="anchor-picker">
      <Group justify="space-between" wrap="nowrap">
        <Text size="sm" fw={600}>
          {tx('title')}
        </Text>
        {currentIds.length > 0 && (
          <Button size="compact-xs" fz="xs" variant="subtle" color="red" disabled={readOnly} onClick={detach} data-testid="anchor-detach">
            {tx('detach')}
          </Button>
        )}
      </Group>
      {allShareOne && (
        <Text size="xs" c="dimmed" data-testid="anchor-current">
          {tx('attachedTo', { anchorId: currentIds[0] })}
        </Text>
      )}
      {!allShareOne && currentIds.length > 0 && (
        <Text size="xs" c="dimmed">{tx('someAttached')}</Text>
      )}
      <Text size="xs" c="dimmed">{tx('hint')}</Text>

      {isLoading && <Text size="xs" data-testid="anchor-picker-loading">{tx('loading')}</Text>}
      {error && (
        <Group gap="xs">
          <Text size="xs" c="red" data-testid="anchor-picker-error">{tx('loadFailed')}</Text>
          <Button size="compact-xs" fz="xs" variant="subtle" onClick={() => void mutate()}>{tx('retry')}</Button>
        </Group>
      )}
      {problem && <Text size="xs" c="red" data-testid="anchor-picker-problem">{problem}</Text>}

      {data && anchors.length === 0 && !isLoading && (
        <Text size="xs" c="dimmed" data-testid="anchor-picker-empty">{tx('empty')}</Text>
      )}

      {anchors.length > 0 && (
        <ScrollArea.Autosize mah={320} type="auto">
          <Stack gap={4}>
            {anchors.map((anchor) => {
              const frame = anchorOutputFrame(doc, anchor);
              const lost = frame === null;
              return (
                <Button
                  key={anchor.id}
                  variant="default"
                  justify="space-between"
                  h="auto"
                  py={6}
                  px={8}
                  disabled={readOnly || lost}
                  onClick={() => attach(anchor)}
                  data-testid={`anchor-option-${anchor.id}`}
                >
                  <Stack gap={0} align="flex-start" style={{ flex: 1 }}>
                    <Group gap={6} wrap="nowrap">
                      <Badge size="xs" fz="xs" variant="light" color={lost ? 'gray' : 'blue'}>{word(anchor.kind)}</Badge>
                      <Text size="xs" fw={500} lineClamp={1}>{anchor.label}</Text>
                    </Group>
                    <Text size="xs" c="dimmed">
                      {lost
                        ? tx('notPlaced')
                        : tx('times', { source: seconds(anchor.source.startSec), output: seconds(anchor.output!.startSec) })}
                    </Text>
                    {anchor.notAnalysed && (
                      <Text size="xs" c="yellow.9">{tx('notAnalysedRowPlain')}</Text>
                    )}
                  </Stack>
                  {anchor.degraded && <Badge size="xs" fz="xs" variant="light" color="yellow">{stateWords.degraded}</Badge>}
                  {lost && <Badge size="xs" fz="xs" variant="light" color="gray">{tx('lost')}</Badge>}
                </Button>
              );
            })}
          </Stack>
        </ScrollArea.Autosize>
      )}

      {(cursor ?? data?.nextCursor) && (
        <Button size="compact-xs" fz="xs" variant="subtle" loading={loadingMore} onClick={() => void loadMore()} data-testid="anchor-picker-more">
          {tx('loadMore')}
        </Button>
      )}

      {analysisTargets.length > 0 && (
        <Stack gap={4} data-testid="anchor-picker-not-analysed">
          <Text size="xs" c="dimmed">
            {anchors.length === 0 ? tx('notAnalysed') : tx('notAnalysedPartial')}
          </Text>
          {analysisStarted ? (
            <Text size="xs" c="dimmed" data-testid="anchor-picker-analysis-started">{tx('analysisStarted')}</Text>
          ) : estimates === null ? (
            <Button
              size="compact-xs"
              fz="xs"
              variant="light"
              loading={analysisBusy}
              disabled={readOnly}
              onClick={() => void priceAnalysis()}
              data-testid="anchor-picker-analyse-button"
            >
              {tx('analyseThisVideo')}
            </Button>
          ) : (
            <Alert color={canStart ? 'blue' : 'orange'} p="xs" data-testid="anchor-picker-analysis-price">
              <Stack gap={4}>
                <Text size="xs">{priceLine(estimates)}</Text>
                <Group gap={4}>
                  <Button
                    size="compact-xs"
                    fz="xs"
                    disabled={!canStart || readOnly}
                    loading={analysisBusy}
                    onClick={() => void runAnalysis()}
                    data-testid="anchor-picker-analyse-confirm"
                  >
                    {tx('startAnalysis')}
                  </Button>
                  <Button size="compact-xs" fz="xs" variant="subtle" color="gray" onClick={() => setEstimates(null)}>
                    {tx('notNow')}
                  </Button>
                </Group>
              </Stack>
            </Alert>
          )}
          {analysisBusy && estimates !== null && (
            <Text size="xs" c="dimmed" data-testid="anchor-picker-analysis-running">{tx('analysing')}</Text>
          )}
          {analysisProblem && (
            <Text size="xs" c="red" data-testid="anchor-picker-analysis-problem">{analysisProblem}</Text>
          )}
        </Stack>
      )}

      {notAnalysedKinds.length > 0 && (
        <Stack gap={2} data-testid="anchor-picker-kind-states">
          {notAnalysedKinds.map((state, index) => (
            <Text key={`${state.kind}-${index}`} size="xs" c="dimmed">
              {tx('kindState', { kind: word(state.kind), state: stateWords[state.state] ?? state.state })}
            </Text>
          ))}
        </Stack>
      )}
    </Stack>
  );
}

const ANALYSIS_KIND_OF: Record<string, AnalysisKind> = {
  event: 'events',
  shot: 'shots',
  silence: 'silence',
  beat: 'beats',
  downbeat: 'beats',
  word: 'transcript',
};

function hasWorkingKind(latest: TimelineAnchorsResponse | undefined): boolean {
  return (latest?.media ?? []).some((report) => Object.values(report.kinds).some((state) => state.state === 'working'));
}

const KIND_FAMILIES: Record<string, AnchorFamily> = {
  event: 'event',
  shot: 'shot',
  speech: 'speech',
  word: 'word',
  beat: 'beat',
  downbeat: 'downbeat',
  silence: 'silence',
  gap: 'gap',
  subject: 'subject',
  insert: 'insert',
  region: 'region',
  section: 'section',
  marker: 'marker',
};
