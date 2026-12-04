'use client';

import React, { use, useEffect, useRef, useState } from 'react';
import Link from 'next/link';
import { useRouter } from 'next/navigation';
import { Button, Center, Group, Loader, Stack, Text, Title } from '@mantine/core';
import { IconAlertCircle } from '@tabler/icons-react';
import { ApiError } from '@/lib/api/client';
import { useOutputVideos } from '@/lib/hooks/use-outputs';
import {
  editorHubHref,
  getSourceTimeline,
  stepEditorEntryHref,
  timelineEditorHref,
} from '@/lib/editing/open-timeline';
import { openTimelineForRender } from '@/lib/editing/open-timeline.client';
import { seedRuleSentence } from '@/lib/editing/humanize-error';
import { renderTitle } from '@/lib/utils/run-summary';
import { useT } from '@/i18n';

interface Props {
  params: Promise<{ id: string; stepResultId: string }>;
}

type SourceState =
  | { kind: 'gone'; order: number; previousStepResultId: string | null }
  | { kind: 'unavailable' }
  | null;

/**
 * `/projects/{projectId}/editor/{stepResultId}`: "Open in editor" on a workflow render.
 *
 * There is one video editor, the editable timeline. A film made from an editor timeline opens that
 * timeline; a film with no source timeline is seeded into a new one. When the source timeline is gone
 * or the resolver cannot answer, this route names the censoring step and offers the step before it,
 * never a film seed that could not carry a mask.
 */
export default function OpenRenderInEditorPage({ params }: Props) {
  const { id: projectId, stepResultId } = use(params);
  const t = useT('projects.openInEditor');
  const router = useRouter();
  const { data: outputs, error: outputsError } = useOutputVideos(projectId);
  const [failure, setFailure] = useState<string | null>(null);
  const [source, setSource] = useState<SourceState>(null);
  const started = useRef(false);
  const output = outputs?.find((o) => o.stepResultId === stepResultId);

  const settled = outputs !== undefined || outputsError !== undefined;
  useEffect(() => {
    if (!settled || started.current) return;
    started.current = true;
    const seed = () =>
      openTimelineForRender(projectId, stepResultId, output ? renderTitle(output) : undefined)
        .then((opened) => router.replace(timelineEditorHref(projectId, opened.timelineId, opened.seedWarning)))
        .catch((error: unknown) => {
          if (error instanceof ApiError && (error.status === 400 || error.status === 404)) {
            setFailure(t('notEditable'));
          } else if (error instanceof ApiError && error.status === 409 && error.code === 'SEED_WOULD_REVEAL_CENSORED') {
            setFailure(t('censoredSeed'));
          } else if (error instanceof ApiError && error.status === 403) {
            setFailure(t('noAccess'));
          } else {
            setFailure(seedRuleSentence(error) ?? t('openFailed'));
          }
        });
    getSourceTimeline(projectId, stepResultId)
      .then((resolution) => {
        if (resolution.sourceTimelineId) {
          router.replace(timelineEditorHref(projectId, resolution.sourceTimelineId));
          return;
        }
        if (resolution.censoringStepOrder != null) {
          setSource({
            kind: 'gone',
            order: resolution.censoringStepOrder,
            previousStepResultId: resolution.previousStepResultId ?? null,
          });
          return;
        }
        return seed();
      })
      .catch(() => setSource({ kind: 'unavailable' }));
  }, [settled, outputs, output, projectId, stepResultId, router, t]);

  return (
    <Center mih="70dvh" px="md">
      {source?.kind === 'gone' ? (
        <Stack align="center" gap="sm" maw={440} ta="center" data-testid="open-render-source-gone">
          <IconAlertCircle size={28} stroke={1.4} color="var(--mantine-color-dimmed)" />
          <Title order={3}>{t('timelineGoneTitle')}</Title>
          <Text size="sm" c="dimmed">
            {t('timelineGoneBody', { order: source.order })}
          </Text>
          <Group gap="xs" mt="xs">
            {source.previousStepResultId && (
              <Button
                component={Link}
                href={stepEditorEntryHref(projectId, source.previousStepResultId)}
                data-testid="open-step-before"
              >
                {t('openStepBefore')}
              </Button>
            )}
            <Button component={Link} href={editorHubHref(projectId)} variant="default">
              {t('allTimelines')}
            </Button>
          </Group>
        </Stack>
      ) : source?.kind === 'unavailable' ? (
        <Stack align="center" gap="sm" maw={440} ta="center" data-testid="open-render-source-unavailable">
          <IconAlertCircle size={28} stroke={1.4} color="var(--mantine-color-dimmed)" />
          <Title order={3}>{t('failedTitle')}</Title>
          <Text size="sm" c="dimmed">
            {t('sourceUnavailableBody')}
          </Text>
          <Group gap="xs" mt="xs">
            <Button component={Link} href={editorHubHref(projectId)} variant="default">
              {t('allTimelines')}
            </Button>
            <Button component={Link} href={`/projects/${projectId}?tab=workflows`}>
              {t('runWorkflow')}
            </Button>
          </Group>
        </Stack>
      ) : failure ? (
        <Stack align="center" gap="sm" maw={440} ta="center" data-testid="open-render-failed">
          <IconAlertCircle size={28} stroke={1.4} color="var(--mantine-color-dimmed)" />
          <Title order={3}>{t('failedTitle')}</Title>
          <Text size="sm" c="dimmed">
            {failure}
          </Text>
          <Group gap="xs" mt="xs">
            <Button component={Link} href={editorHubHref(projectId)} variant="default">
              {t('allTimelines')}
            </Button>
            <Button component={Link} href={`/projects/${projectId}?tab=workflows`}>
              {t('runWorkflow')}
            </Button>
          </Group>
        </Stack>
      ) : (
        <Stack align="center" gap="sm" data-testid="open-render-pending">
          <Loader size="sm" type="dots" />
          <Text size="sm" c="dimmed">
            {t('opening')}
          </Text>
        </Stack>
      )}
    </Center>
  );
}
