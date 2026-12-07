'use client';

import { useState } from 'react';
import { Alert, Badge, Button, Card, Group, Stack, Text, Title } from '@mantine/core';
import { useT } from '@/i18n';
import { usePartnerPeriods } from '@/lib/hooks/use-affiliate-partners';
import { EntriesPanel } from './EntriesPanel';
import { MoneyList, Money } from './Money';
import { PayoutForm } from './PayoutForm';

export function PeriodsSection({ partnerId }: { partnerId: string }) {
  const t = useT('adminPartners');
  const { data, error } = usePartnerPeriods(partnerId);
  const [openEntries, setOpenEntries] = useState<string | null>(null);
  const [paying, setPaying] = useState<string | null>(null);

  return (
    <Card withBorder data-testid="periods-section">
      <Stack>
        <Title order={3} size="h4">
          {t('periods.heading')}
        </Title>
        {error ? (
          <Alert color="red" variant="light">
            {t('periods.loadError')}
          </Alert>
        ) : null}
        {data && data.length === 0 ? <Text c="dimmed">{t('periods.empty')}</Text> : null}
        {(data ?? []).map((period) => (
          <Card key={period.start} withBorder padding="sm" data-testid="period-card">
            <Stack gap="xs">
              <Group justify="space-between" wrap="wrap">
                <Text fw={600}>{t('periods.range', { start: period.start, end: period.end })}</Text>
                <Badge color={period.state === 'paid' ? 'green' : period.state === 'closed' ? 'blue' : 'gray'}>
                  {t(`periods.state.${period.state}`)}
                </Badge>
              </Group>
              <Text size="sm" c="dimmed">
                {t('periods.due', { date: period.dueDate })}
              </Text>
              {period.currencies.length > 0 ? (
                <MoneyList amounts={period.currencies.map((c) => ({ currencyCode: c.currencyCode, amountMinor: c.totalMinor }))} />
              ) : (
                <Text size="sm">{t('periods.noTotals')}</Text>
              )}
              {period.currencies.flatMap((c) => (c.payout ? [c.payout] : [])).map((p) => (
                <Text size="sm" key={`${p.currencyCode}-${p.reference}`} data-testid="payout-row">
                  {t('periods.paidLine', { date: p.paidAt, reference: p.reference })} <Money amount={p} />
                </Text>
              ))}
              <Group>
                <Button
                  size="xs"
                  variant="default"
                  onClick={() => setOpenEntries(openEntries === period.start ? null : period.start)}
                >
                  {openEntries === period.start ? t('periods.hideEntries') : t('periods.showEntries')}
                </Button>
                {period.state === 'closed' && period.currencies.some((c) => c.payout === null && c.payableMinor > 0) ? (
                  <Button size="xs" fz="xs" onClick={() => setPaying(paying === period.start ? null : period.start)} data-testid="record-payout">
                    {t('periods.recordPayout')}
                  </Button>
                ) : null}
              </Group>
              {paying === period.start ? <PayoutForm partnerId={partnerId} period={period} onDone={() => setPaying(null)} /> : null}
              {openEntries === period.start ? <EntriesPanel partnerId={partnerId} start={period.start} /> : null}
            </Stack>
          </Card>
        ))}
      </Stack>
    </Card>
  );
}
