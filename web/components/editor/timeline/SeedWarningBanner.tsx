'use client';

import React from 'react';
import { Alert, Text } from '@mantine/core';
import { IconAlertTriangle } from '@tabler/icons-react';
import type { EditTimelineSeedWarning } from '@/lib/editing/sync/api';
import { useT } from '@/i18n';

export interface SeedWarningBannerProps {
  reason: EditTimelineSeedWarning | null | undefined;
}

/**
 * Why a seeded timeline opened without the film's effects. It names the case, says the footage below is
 * the original, and has no close control: it stays while the effects are missing from the document.
 */
export function SeedWarningBanner({ reason }: SeedWarningBannerProps) {
  const t = useT('editor-timeline.seedWarning');
  if (!reason) return null;
  return (
    <Alert
      color="yellow"
      variant="light"
      icon={<IconAlertTriangle size={20} stroke={1.6} />}
      title={t(`reason.${reason}`)}
      data-testid="seed-warning-banner"
      data-reason={reason}
      role="alert"
    >
      <Text size="sm">{t('body')}</Text>
    </Alert>
  );
}
