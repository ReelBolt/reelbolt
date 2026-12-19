'use client';

import React, { useState } from 'react';
import { Button, Checkbox, Group, Modal, Stack, Text } from '@mantine/core';
import { useT } from '@/i18n';

export interface TranscriptionConsentDialogProps {
  opened: boolean;
  busy: boolean;
  providerHost: string;
  error: string | null;
  onCancel: () => void;
  onConfirm: () => void;
}

export function TranscriptionConsentDialog(props: TranscriptionConsentDialogProps) {
  return props.opened ? <OpenDialog {...props} /> : null;
}

function OpenDialog({ opened, busy, providerHost, error, onCancel, onConfirm }: TranscriptionConsentDialogProps) {
  const t = useT('editor.panels.analysePanel');
  const [agreed, setAgreed] = useState(false);
  const hasHost = providerHost.trim() !== '';
  return (
    <Modal opened={opened} onClose={onCancel} title={t('transcriptionConsentTitle')} centered trapFocus returnFocus data-testid="transcription-consent-dialog">
      <Stack gap="sm">
        <Text size="sm">{t('transcriptionConsentBody', { host: providerHost })}</Text>
        <Text size="sm">{t('transcriptionConsentCost')}</Text>
        <Checkbox size="sm" label={t('transcriptionConsentCheck', { host: providerHost })} checked={agreed} onChange={(e) => setAgreed(e.currentTarget.checked)} data-autofocus data-testid="transcription-consent-check" />
        {!hasHost && (
          <Text size="xs" c="red" role="alert" data-testid="transcription-consent-no-host">
            {t('transcriptionConsentNoHost')}
          </Text>
        )}
        {error && (
          <Text size="xs" c="red" role="alert" data-testid="transcription-consent-error">
            {error}
          </Text>
        )}
        <Group justify="flex-end" gap="xs">
          <Button variant="default" mih={44} onClick={onCancel} data-testid="transcription-consent-cancel">
            {t('notNow')}
          </Button>
          <Button mih={44} disabled={!agreed || !hasHost} loading={busy} onClick={onConfirm} data-testid="transcription-consent-confirm">
            {t('transcriptionConsentConfirm')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
