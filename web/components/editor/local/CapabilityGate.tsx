'use client';

import type { ReactNode } from 'react';
import { Text } from '@mantine/core';
import { useCapability } from '@/lib/editing/local/context';
import type { CapabilityId } from '@/lib/editing/local/capabilities';
import { useT } from '@/i18n';

interface CapabilityGateProps {
  feature: CapabilityId;
  children: ReactNode;
  fallback?: ReactNode | 'reason';
}

export function CapabilityGate({ feature, children, fallback = 'reason' }: CapabilityGateProps) {
  const t = useT('editorLocal.gate');
  const answer = useCapability(feature);
  if (answer.status === 'available') return <>{children}</>;
  if (fallback !== 'reason') return <>{fallback}</>;
  if (answer.status === 'loading') return null;
  const text = answer.status === 'error' ? t('unavailable') : answer.reason ?? t('needsCloud');
  return (
    <Text size="xs" c="dimmed" data-testid={`capability-reason-${feature}`} role="note">
      {text}
    </Text>
  );
}
