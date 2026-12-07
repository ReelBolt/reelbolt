'use client';

import { useState } from 'react';
import { Alert, Badge, Button, Group, Stack, Table, Text, TextInput } from '@mantine/core';
import { useFormat, useT } from '@/i18n';
import { resolveHeldEntry } from '@/lib/api/affiliate-partners';
import { usePeriodEntries, useRevalidatePartners } from '@/lib/hooks/use-affiliate-partners';
import type { LedgerEntry } from '@/lib/types/affiliate-partners';
import { Money } from './Money';
import { majorToMinor } from './partner-model';

function HeldResolver({ partnerId, entry }: { partnerId: string; entry: LedgerEntry }) {
  const t = useT('adminPartners.entries');
  const revalidate = useRevalidatePartners();
  const [net, setNet] = useState('');
  const [error, setError] = useState(false);
  const [busy, setBusy] = useState(false);

  const submit = async () => {
    const value = Number(net.replace(',', '.'));
    if (net.trim() === '' || !Number.isFinite(value) || value < 0) {
      setError(true);
      return;
    }
    setBusy(true);
    setError(false);
    try {
      await resolveHeldEntry(partnerId, entry.id, majorToMinor(value, entry.currencyCode));
      await revalidate();
    } catch {
      setError(true);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Group gap="xs" wrap="nowrap">
      <TextInput
        size="xs"
        aria-label={t('netAmount', { currency: entry.currencyCode })}
        placeholder={entry.currencyCode}
        value={net}
        onChange={(e) => setNet(e.currentTarget.value)}
        error={error ? t('resolveError') : undefined}
        w={110}
      />
      <Button size="xs" fz="xs" onClick={submit} loading={busy} data-testid="resolve-held">
        {t('resolve')}
      </Button>
    </Group>
  );
}

export function EntriesPanel({ partnerId, start }: { partnerId: string; start: string }) {
  const t = useT('adminPartners.entries');
  const f = useFormat();
  const [cursors, setCursors] = useState<string[]>([]);
  const cursor = cursors.length > 0 ? cursors[cursors.length - 1] : null;
  const { data, error } = usePeriodEntries(partnerId, start, cursor);

  if (error) return <Alert color="red" variant="light">{t('loadError')}</Alert>;
  if (!data) return null;
  if (data.items.length === 0) return <Text c="dimmed">{t('empty')}</Text>;

  return (
    <Stack data-testid="entries-panel">
      <Table.ScrollContainer minWidth={640}>
        <Table>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('customer')}</Table.Th>
              <Table.Th>{t('kind')}</Table.Th>
              <Table.Th>{t('date')}</Table.Th>
              <Table.Th>{t('base')}</Table.Th>
              <Table.Th>{t('rate')}</Table.Th>
              <Table.Th>{t('amount')}</Table.Th>
              <Table.Th />
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {data.items.map((entry) => (
              <Table.Tr key={entry.id} data-testid="entry-row">
                <Table.Td>{entry.customerLabel}</Table.Td>
                <Table.Td>{t(`kinds.${entry.kind}`)}</Table.Td>
                <Table.Td>{f.date(entry.occurredAt)}</Table.Td>
                <Table.Td>
                  <Money amount={{ currencyCode: entry.currencyCode, amountMinor: entry.baseMinor }} />
                </Table.Td>
                <Table.Td>{f.percent(entry.commissionBps / 10000)}</Table.Td>
                <Table.Td>
                  <Money amount={{ currencyCode: entry.currencyCode, amountMinor: entry.amountMinor }} />
                </Table.Td>
                <Table.Td>
                  {entry.state === 'held' ? (
                    <Stack gap={4}>
                      <Badge color="yellow">{t('held')}</Badge>
                      <HeldResolver partnerId={partnerId} entry={entry} />
                    </Stack>
                  ) : null}
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>
      <Group>
        <Button variant="default" size="xs" fz="xs" disabled={cursors.length === 0} onClick={() => setCursors((c) => c.slice(0, -1))}>
          {t('previous')}
        </Button>
        <Button
          variant="default"
          size="xs"
          disabled={!data.nextCursor}
          onClick={() => data.nextCursor && setCursors((c) => [...c, data.nextCursor as string])}
        >
          {t('next')}
        </Button>
      </Group>
    </Stack>
  );
}
