'use client';

import { Alert } from '@mantine/core';
import { IconInfoCircle } from '@tabler/icons-react';
import { useT } from '@/i18n';

/** Stands in for the config form of a step converted from a saved compile step: it runs as usual and its settings are managed for it. */
export function ResolveRunTimelineNotice() {
  const t = useT('workflows.resolveRunTimelineStep');
  return (
    <Alert color="indigo" variant="light" icon={<IconInfoCircle size={16} />} title={t('title')} data-testid="resolve-run-timeline-notice">
      {t('notice')}
    </Alert>
  );
}
