'use client';

import React, { useCallback, useEffect, useState } from 'react';
import { Button, Group, Stack, Text } from '@mantine/core';
import { fetchChangeSet, fetchPendingChangeSets, rejectChangeSet, type ProposalChangeSet } from '@/lib/editing/sync/api';
import { AGENT_LABELS } from './useProposalFlow';
import { useT } from '@/i18n';

export interface PendingChangeSetsProps {
  projectId: string;
  timelineId: string;
  readOnly: boolean;
  /** Bumped by the panel when the list may have changed (a proposal was delivered, applied or skipped). */
  refreshKey: number;
  /** Changes with every edit of the timeline: the list (and so each set's stale flag) is read again shortly after. */
  docKey?: unknown;
  /** Sets applied from this panel and riding the next save: hidden until the server records them. */
  hideIds?: ReadonlySet<string>;
  /** Loads the stored proposal into the review area. */
  onReview: (changeSet: ProposalChangeSet) => void;
  /** Injectable for tests. */
  list?: (projectId: string, timelineId: string) => Promise<ProposalChangeSet[]>;
  /** Reads the one set being opened (with its launch placements and a fresh stale flag). */
  get?: (projectId: string, timelineId: string, changeSetId: string) => Promise<ProposalChangeSet>;
  reject?: (projectId: string, timelineId: string, changeSetId: string) => Promise<ProposalChangeSet>;
}

/** The caller's proposals that were delivered (and charged) but not yet decided; they survive a reload or a restart. */
export function PendingChangeSets({ projectId, timelineId, readOnly, refreshKey, docKey, hideIds, onReview, list = fetchPendingChangeSets, get = fetchChangeSet, reject = rejectChangeSet }: PendingChangeSetsProps) {
  const t = useT('editor.panels.proposalPanel');
  const [items, setItems] = useState<ProposalChangeSet[]>([]);
  const [failed, setFailed] = useState(false);

  const load = useCallback(
    (live: () => boolean) =>
      list(projectId, timelineId).then(
        (rows) => { if (live()) setItems(Array.isArray(rows) ? rows.filter((r) => r.state === 'pending' && r.proposal) : []); return Array.isArray(rows) ? rows : []; },
        () => { if (live()) setItems([]); return [] as ProposalChangeSet[]; },
      ),
    [projectId, timelineId, list],
  );

  // On mount and when asked to; and again shortly after every edit, so a set made stale by a later edit cannot stay reviewable.
  useEffect(() => {
    let live = true;
    const timer = setTimeout(() => void load(() => live), docKey === undefined ? 0 : 600);
    return () => { live = false; clearTimeout(timer); };
  }, [load, refreshKey, docKey]);

  // The click reads that one set afresh: a set that went stale since the list was read is never loaded for review (and the list is re-read).
  const review = useCallback(async (id: string) => {
    let fresh: ProposalChangeSet | null = null;
    try {
      fresh = await get(projectId, timelineId, id);
    } catch {
      fresh = null;
    }

    if (fresh && fresh.state === 'pending' && fresh.proposal && fresh.stale !== true) onReview(fresh);
    else void load(() => true);
  }, [get, projectId, timelineId, load, onReview]);

  const dismiss = useCallback(async (id: string) => {
    setFailed(false);
    try {
      await reject(projectId, timelineId, id);
    } catch {
      setFailed(true);
    }
    setItems((current) => current.filter((c) => c.id !== id));
  }, [projectId, timelineId, reject]);

  const shown = hideIds ? items.filter((c) => !hideIds.has(c.id)) : items;
  if (shown.length === 0) return null;
  return (
    <Stack gap={4} data-testid="proposal-pending">
      <Text size="12px" fw={600}>{t('pendingTitle')}</Text>
      {shown.map((c) => (
        <Group key={c.id} gap={4} justify="space-between" wrap="nowrap" data-testid="proposal-pending-item">
          <Text size="12px" lineClamp={1}>
            {t('pendingItem', { helper: (c.agent as string) === 'Claude' ? t('mcpLabel', { name: c.clientLabel?.trim() || t('mcpFallbackName') }) : t.msg(AGENT_LABELS[c.agent]?.label ?? AGENT_LABELS.recut.label), summary: c.proposal?.summary ?? '' })}
          </Text>
          <Group gap={4} wrap="nowrap">
            <Button size="compact-xs" fz="xs" variant="light" disabled={readOnly || c.stale === true} onClick={() => void review(c.id)} data-testid="proposal-pending-review">{t('pendingReview')}</Button>
            <Button size="compact-xs" fz="xs" variant="subtle" color="red" disabled={readOnly} onClick={() => void dismiss(c.id)} data-testid="proposal-pending-dismiss">{t('pendingDismiss')}</Button>
          </Group>
        </Group>
      ))}
      {shown.some((c) => c.stale) && <Text size="12px" c="dimmed" data-testid="proposal-pending-stale">{t('pendingStale')}</Text>}
      {failed && <Text size="12px" c="red" role="alert">{t('pendingCouldNotRecord')}</Text>}
    </Stack>
  );
}
