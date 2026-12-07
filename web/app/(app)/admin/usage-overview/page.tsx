'use client';

import { useState } from 'react';
import { Alert, Card, Center, Loader, SegmentedControl, SimpleGrid, Stack, Table, Text } from '@mantine/core';
import { IconAlertCircle, IconInfoCircle } from '@tabler/icons-react';
import { PageHeader } from '@/components/shared/PageHeader';
import { useFormat, useT } from '@/i18n';
import { describeError } from '@/lib/api/describe-error';
import { isBillingUnavailable } from '@/lib/api/billing';
import { useUsageOverview } from '@/lib/hooks/use-admin-billing';
import { useAuth } from '@/lib/hooks/use-auth';

const RANGES = [7, 30, 90] as const;

export default function AdminUsageOverviewPage() {
  const t = useT('adminUsageOverview');
  const tAll = useT();
  const f = useFormat();
  const { isPlatformAdmin } = useAuth();
  const [days, setDays] = useState<number>(30);
  const overview = useUsageOverview(days, isPlatformAdmin);
  const usd = (value: number) => f.currency(value, 'USD', { minimumFractionDigits: 2, maximumFractionDigits: 4 });
  const header = (
    <PageHeader
      title={t('pageTitle')}
      breadcrumbs={[{ label: t('breadcrumbAdmin'), href: '/admin' }, { label: t('pageTitle') }]}
    />
  );

  if (!isPlatformAdmin) {
    return (
      <>
        {header}
        <Alert color="red" variant="light" title={t('adminOnly.title')}>{t('adminOnly.body')}</Alert>
      </>
    );
  }

  if (isBillingUnavailable(overview.error)) {
    return (
      <>
        {header}
        <Alert icon={<IconInfoCircle size={16} />} color="blue">{t('notAvailable')}</Alert>
      </>
    );
  }

  if (overview.error) {
    return (
      <>
        {header}
        <Alert icon={<IconAlertCircle size={16} />} color="red" title={t('loadError')}>
          {describeError(tAll, overview.error, t('loadError'))}
        </Alert>
      </>
    );
  }

  if (!overview.data) {
    return (
      <>
        {header}
        <Center h={300}><Loader size="lg" aria-label={t('loading')} /></Center>
      </>
    );
  }

  const data = overview.data;
  const numeric = { textAlign: 'right', fontVariantNumeric: 'tabular-nums' } as const;
  return (
    <>
      {header}
      <Stack gap="lg">
        <Text size="sm" c="dimmed">{t('intro')}</Text>
        <SegmentedControl
          size="xs"
          value={String(days)}
          onChange={(value) => setDays(Number(value))}
          data={RANGES.map((d) => ({ label: t('days', { days: d }), value: String(d) }))}
          aria-label={t('period')}
        />
        <SimpleGrid cols={{ base: 1, md: 2 }} spacing="lg">
          <Card withBorder radius="lg" padding="lg" data-testid="usage-overview-platform">
            <Text size="sm" c="dimmed">{t('totals.platform')}</Text>
            <Text size="32px" fw={700} style={{ fontVariantNumeric: 'tabular-nums' }}>{usd(data.platformCostUsd)}</Text>
          </Card>
          <Card withBorder radius="lg" padding="lg" data-testid="usage-overview-byo">
            <Text size="sm" c="dimmed">{t('totals.byo')}</Text>
            <Text size="32px" fw={700} style={{ fontVariantNumeric: 'tabular-nums' }}>{usd(data.estimatedByoUsd)}</Text>
          </Card>
        </SimpleGrid>
        {data.organizations.length === 0 ? (
          <Text size="sm" c="dimmed">{t('empty')}</Text>
        ) : (
          <Card withBorder radius="lg" padding="lg">
            <Table.ScrollContainer minWidth={720}>
              <Table verticalSpacing="xs" data-testid="usage-overview-table">
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>{t('columns.organization')}</Table.Th>
                    <Table.Th style={numeric}>{t('columns.platform')}</Table.Th>
                    <Table.Th style={numeric}>{t('columns.storage')}</Table.Th>
                    <Table.Th style={numeric}>{t('columns.compute')}</Table.Th>
                    <Table.Th style={numeric}>{t('columns.moderation')}</Table.Th>
                    <Table.Th style={numeric}>{t('columns.asr')}</Table.Th>
                    <Table.Th style={numeric}>{t('columns.asrCost')}</Table.Th>
                    <Table.Th style={numeric}>{t('columns.byo')}</Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {data.organizations.map((org) => (
                    <Table.Tr key={org.organizationId}>
                      <Table.Td>{org.organizationName ?? t('unnamed')}</Table.Td>
                      <Table.Td style={numeric}>{usd(org.platformCostUsd)}</Table.Td>
                      <Table.Td style={numeric}>{f.number(org.storageGbDays, { maximumFractionDigits: 3 })}</Table.Td>
                      <Table.Td style={numeric}>{f.number(org.computeSeconds, { maximumFractionDigits: 1 })}</Table.Td>
                      <Table.Td style={numeric}>{usd(org.moderationCostUsd)}</Table.Td>
                      <Table.Td style={numeric}>{f.number(org.asrSeconds, { maximumFractionDigits: 1 })}</Table.Td>
                      <Table.Td style={numeric}>{usd(org.asrCostUsd)}</Table.Td>
                      <Table.Td style={numeric}>{usd(org.estimatedByoUsd)}</Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            </Table.ScrollContainer>
          </Card>
        )}
      </Stack>
    </>
  );
}
