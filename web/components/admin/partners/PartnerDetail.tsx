'use client';

import { Alert, Badge, Button, Group, Loader, Stack, Text } from '@mantine/core';
import { useT } from '@/i18n';
import { patchPartner } from '@/lib/api/affiliate-partners';
import { usePartner, useRevalidatePartners } from '@/lib/hooks/use-affiliate-partners';
import { LinksSection } from './LinksSection';
import { PeriodsSection } from './PeriodsSection';
import { TermsSection } from './TermsSection';

export function PartnerDetail({ id }: { id: string }) {
  const t = useT('adminPartners');
  const { data, error } = usePartner(id);
  const revalidate = useRevalidatePartners();

  if (error) {
    return (
      <Alert color="red" variant="light" data-testid="partner-load-error">
        {t('detail.loadError')}
      </Alert>
    );
  }
  if (!data) return <Loader size="sm" aria-label={t('loading')} />;
  const archived = data.archivedAt !== null;

  const toggleArchived = async () => {
    await patchPartner(id, { archived: !archived });
    await revalidate();
  };

  return (
    <Stack data-testid="partner-detail">
      <Group justify="space-between" wrap="wrap">
        <Group>
          <Text fw={600}>{data.displayName}</Text>
          <Badge variant="light">{t(`kind.${data.kind}`)}</Badge>
          {archived ? <Badge color="gray">{t('status.archived')}</Badge> : null}
        </Group>
        <Button variant="default" onClick={toggleArchived} data-testid="toggle-archive">
          {archived ? t('detail.unarchive') : t('detail.archive')}
        </Button>
      </Group>
      <Text size="sm" c="dimmed">
        {data.organizationId === null || data.workspaceRemoved ? t('detail.workspaceRemoved') : t('detail.organization', { name: data.organizationName ?? '' })}
      </Text>
      {archived ? (
        <Alert variant="light" color="gray">
          {t('detail.archivedNote')}
        </Alert>
      ) : null}
      <TermsSection partnerId={id} archived={archived} />
      <LinksSection partnerId={id} archived={archived} />
      <PeriodsSection partnerId={id} />
    </Stack>
  );
}
