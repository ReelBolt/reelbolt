'use client';

import { Suspense, useEffect, useMemo, useState } from 'react';
import { Alert, Button, Center, Loader, Stack, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { IconAlertCircle } from '@tabler/icons-react';
import { useSearchParams } from 'next/navigation';
import TimelineEditorPage from '@/app/(app)/editor/[id]/timeline/[timelineId]/page';
import { adoptUnsignedWork } from '@/lib/editing/local/adopt-unsigned-work';
import { useCapabilityState } from '@/lib/editing/local/context';
import { useT } from '@/i18n';

interface TimelineParams {
  id: string;
  timelineId: string;
}

function settled(value: TimelineParams): Promise<TimelineParams> {
  return Object.assign(Promise.resolve(value), { status: 'fulfilled' as const, value });
}

function LocalEditorRoute() {
  const t = useT('editorLocal.page');
  const search = useSearchParams();
  const projectId = search.get('project') ?? '';
  const timelineId = search.get('timeline') ?? '';
  const { state, retry } = useCapabilityState();
  const params = useMemo(() => settled({ id: projectId, timelineId }), [projectId, timelineId]);

  const [adoptedTimeline, setAdoptedTimeline] = useState<string | null>(null);
  const adoptFailed = t('adoptFailed');

  useEffect(() => {
    if (!timelineId) return;
    let cancelled = false;
    void adoptUnsignedWork(timelineId)
      .catch((error: unknown) => {
        console.error(error);
        notifications.show({ color: 'red', message: adoptFailed, autoClose: false });
      })
      .then(() => {
        if (!cancelled) setAdoptedTimeline(timelineId);
      });
    return () => {
      cancelled = true;
    };
  }, [timelineId, adoptFailed]);

  if (!projectId || !timelineId) {
    return (
      <Center h="100dvh" p="md">
        <Text data-testid="local-missing-timeline">{t('missingTimeline')}</Text>
      </Center>
    );
  }
  if (state?.status === 'error') {
    return (
      <Center h="100dvh" p="md">
        <Alert color="red" icon={<IconAlertCircle />} title={t('capabilitiesTitle')} data-testid="local-capabilities-error" data-code={state.error.code}>
          <Stack gap="sm" align="flex-start">
            <Text size="sm">{t('capabilitiesBody', { code: state.error.code, detail: state.error.message })}</Text>
            <Button variant="default" onClick={retry}>
              {t('retry')}
            </Button>
          </Stack>
        </Alert>
      </Center>
    );
  }
  if (state?.status !== 'ready' || adoptedTimeline !== timelineId) {
    return (
      <Center h="100dvh" data-testid="local-capabilities-loading" aria-label={t('loading')}>
        <Loader />
      </Center>
    );
  }
  return <TimelineEditorPage params={params} />;
}

export default function Page() {
  return (
    <Suspense fallback={null}>
      <LocalEditorRoute />
    </Suspense>
  );
}
