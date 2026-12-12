'use client';

import { Alert } from '@mantine/core';
import { IconInfoCircle } from '@tabler/icons-react';
import { useT } from '@/i18n';

/** Stands in for the config form of a stored compile step: it still runs on the render engine, its saved settings are kept, and they are not editable here. */
export function RetiredStepNotice() {
  const t = useT('workflows.retiredStep');
  return (
    <Alert color="gray" variant="light" icon={<IconInfoCircle size={16} />} title={t('title')} data-testid="retired-step-notice">
      {t('notice')}
    </Alert>
  );
}
