'use client';

import { useState } from 'react';
import { useRouter } from 'next/navigation';
import useSWR from 'swr';
import { Button } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { IconScissors } from '@tabler/icons-react';
import { ApiError } from '@/lib/api/client';
import { getRunEditorCopyAvailable, openRunInEditor, runEditorCopyKey } from '@/lib/editing/sync/api';
import { timelineEditorHref } from '@/lib/editing/open-timeline';
import { useT } from '@/i18n';

interface Props {
  projectId: string;
  executionId: string;
}

/**
 * "Open in editor" on a finished run: copies the run's final timeline into a timeline of the person's
 * own and opens it. Hidden unless the API says this run can be opened (the `openRunInEditor` flag is
 * off by default and answers 404), so with the flag off the run page is unchanged.
 */
export function OpenRunInEditorButton({ projectId, executionId }: Props) {
  const t = useT('projects.execution.openRunInEditor');
  const router = useRouter();
  const [opening, setOpening] = useState(false);
  const { data } = useSWR(runEditorCopyKey(projectId, executionId), () => getRunEditorCopyAvailable(projectId, executionId), {
    shouldRetryOnError: false,
    revalidateOnFocus: false,
  });
  if (!data?.available) return null;

  const open = async () => {
    setOpening(true);
    try {
      const created = await openRunInEditor(projectId, executionId);
      router.push(timelineEditorHref(projectId, created.id));
    } catch (error: unknown) {
      setOpening(false);
      const status = error instanceof ApiError ? error.status : 0;
      const message = status === 409 ? t('closed') : status === 403 ? t('noAccess') : t('failed');
      notifications.show({ color: 'red', message });
    }
  };

  return (
    <Button
      variant="light"
      leftSection={<IconScissors size={16} />}
      loading={opening}
      onClick={open}
      data-testid="open-run-in-editor"
    >
      {opening ? t('opening') : t('button')}
    </Button>
  );
}
