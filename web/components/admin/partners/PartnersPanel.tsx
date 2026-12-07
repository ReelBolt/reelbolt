'use client';

import { useState } from 'react';
import { Alert, Badge, Button, Group, Loader, Stack, Table, Text } from '@mantine/core';
import Link from 'next/link';
import { useFormat, useT } from '@/i18n';
import { usePartners, useRevalidatePartners } from '@/lib/hooks/use-affiliate-partners';
import { NewPartnerModal } from './NewPartnerModal';
import { MoneyList } from './Money';

export function PartnersPanel() {
  const t = useT('adminPartners');
  const f = useFormat();
  const { data, error, isLoading } = usePartners();
  const revalidate = useRevalidatePartners();
  const [creating, setCreating] = useState(false);
  const items = data?.items ?? [];

  return (
    <Stack data-testid="partners-panel">
      <Group justify="space-between" align="flex-start">
        <Text size="sm" c="dimmed" maw={640}>
          {t('intro')}
        </Text>
        <Button onClick={() => setCreating(true)} data-testid="new-partner">
          {t('newPartner')}
        </Button>
      </Group>
      {isLoading ? <Loader size="sm" aria-label={t('loading')} /> : null}
      {error ? (
        <Alert color="red" variant="light">
          {t('loadError')}
        </Alert>
      ) : null}
      {data && items.length === 0 ? (
        <Alert variant="light" title={t('empty.title')}>
          {t('empty.body')}
        </Alert>
      ) : null}
      {items.length > 0 ? (
        <Table.ScrollContainer minWidth={720}>
          <Table>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('table.name')}</Table.Th>
                <Table.Th>{t('table.organization')}</Table.Th>
                <Table.Th>{t('table.kind')}</Table.Th>
                <Table.Th>{t('table.commission')}</Table.Th>
                <Table.Th>{t('table.links')}</Table.Th>
                <Table.Th>{t('table.customers')}</Table.Th>
                <Table.Th>{t('table.owed')}</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {items.map((p) => (
                <Table.Tr key={p.id} data-testid={`partner-row-${p.id}`}>
                  <Table.Td>
                    <Link href={`/admin/partners/${p.id}`}>{p.displayName}</Link>{' '}
                    {p.archivedAt ? <Badge color="gray">{t('status.archived')}</Badge> : null}
                  </Table.Td>
                  <Table.Td>{p.organizationId === null || p.workspaceRemoved ? t('workspaceRemoved') : p.organizationName}</Table.Td>
                  <Table.Td>{t(`kind.${p.kind}`)}</Table.Td>
                  <Table.Td>{p.currentTerms ? f.percent(p.currentTerms.commissionBps / 10000) : '-'}</Table.Td>
                  <Table.Td>{f.number(p.linkCount)}</Table.Td>
                  <Table.Td>{f.number(p.referredCustomerCount)}</Table.Td>
                  <Table.Td>{p.owedNow.length === 0 ? '-' : <MoneyList amounts={p.owedNow} />}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      ) : null}
      {creating ? (
        <NewPartnerModal
          onClose={() => setCreating(false)}
          onCreated={async () => {
            setCreating(false);
            await revalidate();
          }}
        />
      ) : null}
    </Stack>
  );
}
