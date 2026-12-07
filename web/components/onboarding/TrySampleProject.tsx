'use client';

import { useRef, useState } from 'react';
import { Alert, Button, Stack, Text } from '@mantine/core';
import { useRouter } from 'next/navigation';
import { ApiError } from '@/lib/api/client';
import { SAMPLE_PROJECT_UNAVAILABLE_CODE, createSampleProject } from '@/lib/api/onboarding';
import { useT } from '@/i18n';

export function TrySampleProject({ showExplanation = true }: { showExplanation?: boolean }) {
  const t = useT('onboarding.sampleProject');
  const router = useRouter();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const working = useRef(false);

  const open = async () => {
    if (working.current) return;
    working.current = true;
    setBusy(true);
    setError(null);
    try {
      const { projectId } = await createSampleProject();
      router.push(`/projects/${encodeURIComponent(projectId)}`);
    } catch (err) {
      setError(err instanceof ApiError && err.code === SAMPLE_PROJECT_UNAVAILABLE_CODE ? t('unavailable') : t('failed'));
      setBusy(false);
    } finally {
      working.current = false;
    }
  };

  return (
    <Stack gap="xs" data-testid="try-sample-project">
      <Text size="sm" fw={600}>{t('title')}</Text>
      {showExplanation && <Text size="sm">{t('body')}</Text>}
      <Button variant="light" style={{ minHeight: 44 }} loading={busy} onClick={() => void open()} data-testid="try-sample-project-action">
        {t('action')}
      </Button>
      {error && <Alert color="red" role="alert" data-testid="try-sample-project-error">{error}</Alert>}
    </Stack>
  );
}
