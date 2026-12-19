'use client';

import React, { useState } from 'react';
import { Button, Menu, Text } from '@mantine/core';
import { IconSparkles } from '@tabler/icons-react';
import { useT } from '@/i18n';
import { useCapability, useCapabilityState } from '@/lib/editing/local/context';
import { AI_CAPABILITY_FEATURE, type AiCapabilityKind } from '@/lib/editing/local/ai';
import { AiGenerateDialog } from './AiGenerateDialog';

export interface AiCreateMenuProps {
  projectId: string;
  readOnly: boolean;
  onCreated: () => void;
}

export function AiCreateMenu(props: AiCreateMenuProps) {
  const { state } = useCapabilityState();
  return state === null ? null : <LocalMenu {...props} />;
}

function LocalMenu({ projectId, readOnly, onCreated }: AiCreateMenuProps) {
  const t = useT('editorLocal.ai');
  const [open, setOpen] = useState<AiCapabilityKind | null>(null);
  const [background, setBackground] = useState(false);
  const [reveal, setReveal] = useState(0);
  const choose = (kind: AiCapabilityKind) => (background ? setReveal((n) => n + 1) : setOpen(kind));
  const voice = useCapability(AI_CAPABILITY_FEATURE.voice);
  const video = useCapability(AI_CAPABILITY_FEATURE.video);
  const image = useCapability(AI_CAPABILITY_FEATURE.image);
  const entries: { kind: AiCapabilityKind; label: string; answer: ReturnType<typeof useCapability> }[] = [
    { kind: 'voice', label: t('voiceMenu'), answer: voice },
    { kind: 'video', label: t('videoMenu'), answer: video },
    { kind: 'image', label: t('imageMenu'), answer: image },
  ];
  return (
    <>
      <Menu position="bottom-end" withinPortal>
        <Menu.Target>
          <Button size="sm" fz="xs" variant="default" leftSection={<IconSparkles size={16} stroke={1.8} />} disabled={readOnly} data-testid="media-create">
            {t('create')}
          </Button>
        </Menu.Target>
        <Menu.Dropdown data-testid="media-create-menu">
          {entries.map(({ kind, label, answer }) => {
            const note = answer.status === 'unavailable' ? answer.reason : answer.status === 'loading' ? t('checking') : undefined;
            const noteId = `media-create-${kind}-note`;
            return (
              <React.Fragment key={kind}>
                <Menu.Item disabled={answer.status !== 'available'} onClick={() => choose(kind)} aria-describedby={note ? noteId : undefined} data-testid={`media-create-${kind}`}>
                  {label}
                </Menu.Item>
                {note && (
                  <Text id={noteId} size="xs" c="dimmed" px="sm" pb={4} data-testid={`media-create-${kind}-reason`}>
                    {note}
                  </Text>
                )}
              </React.Fragment>
            );
          })}
        </Menu.Dropdown>
      </Menu>
      {background && (
        <Text size="xs" c="dimmed" role="status" data-testid="media-create-background">
          {t('runningInBackground')}
        </Text>
      )}
      {open && <AiGenerateDialog projectId={projectId} capability={open} opened onClose={() => setOpen(null)} onCreated={onCreated} revealToken={reveal} onBackground={setBackground} />}
    </>
  );
}
