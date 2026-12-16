"use client";

import React, { useState } from "react";
import { Button, Checkbox, Group, Modal, Stack, Text } from "@mantine/core";
import { useT } from "@/i18n";
import type { AiCapabilityKind, ImageMode } from "@/lib/editing/local/ai";

export interface AiConsentDialogProps {
  opened: boolean;
  busy: boolean;
  capability: AiCapabilityKind;
  imageMode?: ImageMode;
  cloud: boolean;
  destination: string;
  error: string | null;
  onCancel: () => void;
  onConfirm: () => void;
}

export function AiConsentDialog(props: AiConsentDialogProps) {
  return props.opened ? <OpenDialog {...props} /> : null;
}

function OpenDialog({
  opened,
  busy,
  capability,
  imageMode = "generate",
  cloud,
  destination,
  error,
  onCancel,
  onConfirm,
}: AiConsentDialogProps) {
  const t = useT("editorLocal.ai.consent");
  const [agreed, setAgreed] = useState(false);
  const noDestination = !cloud && destination.trim() === '';
  const shown = cloud ? t('cloudName') : destination;
  const material =
    capability === "voice"
      ? t("voiceMaterial")
      : capability === "image"
        ? imageMode === "edit"
          ? t("imageEditMaterial")
          : t("imageMaterial")
        : t("videoMaterial");
  return (
    <Modal
      opened={opened}
      onClose={onCancel}
      title={noDestination ? t("refusedTitle") : t("title", { destination: shown })}
      centered
      trapFocus
      returnFocus
      data-testid="ai-consent-dialog"
    >
      {noDestination ? (
        <Stack gap="sm">
          <Text size="sm" data-testid="ai-consent-refusal">
            {t("noDestination")}
          </Text>
          <Group justify="flex-end" gap="xs">
            <Button
              variant="default"
              mih={44}
              onClick={onCancel}
              data-autofocus
              data-testid="ai-consent-cancel"
            >
              {t("cancel")}
            </Button>
          </Group>
        </Stack>
      ) : (
        <Stack gap="sm">
          <Text size="sm" data-testid="ai-consent-body">
            {cloud
              ? t("bodyCloud", { material })
              : t("bodyKey", { material, destination })}
          </Text>
          <Text size="sm">{cloud ? t("costCloud") : t("costKey")}</Text>
          <Checkbox
            size="sm"
            label={t("check", { destination: shown })}
            checked={agreed}
            onChange={(e) => setAgreed(e.currentTarget.checked)}
            data-autofocus
            data-testid="ai-consent-check"
          />
          {error && (
            <Text size="xs" c="red" role="alert" data-testid="ai-consent-error">
              {error}
            </Text>
          )}
          <Group justify="flex-end" gap="xs">
            <Button
              variant="default"
              mih={44}
              onClick={onCancel}
              data-testid="ai-consent-cancel"
            >
              {t("cancel")}
            </Button>
            <Button
              mih={44}
              disabled={!agreed}
              loading={busy}
              onClick={onConfirm}
              data-testid="ai-consent-confirm"
            >
              {t("confirm")}
            </Button>
          </Group>
        </Stack>
      )}
    </Modal>
  );
}
