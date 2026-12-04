'use client';

import { notifications } from '@mantine/notifications';
import useSWR from 'swr';
import { fetcher } from '@/lib/api/client';
import { createEditTimeline, listEditTimelines, type EditTimelineSeedWarning, type UnplacedItem } from './sync/api';
import { sourceTimelineKey, unplacedMessage, type SourceTimelineResolution } from './open-timeline';

/** Shows the yellow, stay-until-closed note; no-op for an empty or absent list. */
export function notifyUnplaced(items: readonly UnplacedItem[] | undefined | null): void {
  const message = unplacedMessage(items);
  if (!message) return;
  notifications.show({ color: 'yellow', title: 'Some items were left out', message, autoClose: false });
}

/**
 * The timeline a workflow render opens into: the most recently edited timeline already seeded from
 * that render, or a new one seeded from it. Re-opening a render therefore returns to the user's own
 * edit instead of starting over, and never creates a second copy behind their back.
 *
 * Throws what the API threw — a render with no timeline manifest is refused by the server (400/404),
 * and the caller says so in words.
 */
export interface OpenedTimeline {
  timelineId: string;
  /** Why the seed opened without the film's effects, or null when it carried them over. */
  seedWarning: EditTimelineSeedWarning | null;
}

export async function openTimelineForRender(
  projectId: string,
  stepResultId: string,
  name = 'Edited video',
): Promise<OpenedTimeline> {
  const existing = (await listEditTimelines(projectId))
    .filter((t) => t.seedStepResultId === stepResultId)
    .sort((a, b) => b.updatedAt.localeCompare(a.updatedAt))[0];
  if (existing) return { timelineId: existing.id, seedWarning: null };
  const created = await createEditTimeline(projectId, { name, seedStepResultId: stepResultId });
  notifyUnplaced(created.unplacedItems);
  return { timelineId: created.id, seedWarning: created.seedWarning ?? null };
}

export function useSourceTimeline(projectId: string | null | undefined, stepResultId: string | null | undefined) {
  return useSWR<SourceTimelineResolution>(
    projectId && stepResultId ? sourceTimelineKey(projectId, stepResultId) : null,
    fetcher,
    { shouldRetryOnError: false, revalidateOnFocus: false },
  );
}
