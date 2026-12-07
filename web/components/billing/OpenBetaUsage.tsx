'use client';

import { Alert, Card, SimpleGrid, Stack, Table, Text } from '@mantine/core';
import { IconInfoCircle } from '@tabler/icons-react';
import { useFormat, useT } from '@/i18n';
import { msg, type Msg } from '@/i18n/msg';
import type { BillingSummary, OpenBetaEstimateGroup } from '@/lib/types/billing';
import { usageSourceLabel } from './usageSourceLabels';

type GroupAxis = 'provider' | 'feature' | 'day';

function asMsg(label: Msg | string): Msg {
  return typeof label === 'string' ? msg('billing.usage.raw', { value: label }) : label;
}

function GroupTable({ axis, groups }: { axis: GroupAxis; groups: OpenBetaEstimateGroup[] }) {
  const t = useT('settings.usage.openBeta');
  const tr = useT();
  const f = useFormat();
  const usd = (value: number) => f.currency(value, 'USD', { minimumFractionDigits: 2, maximumFractionDigits: 4 });
  const heading = axis === 'provider' ? t('groups.provider') : axis === 'feature' ? t('groups.feature') : t('groups.day');
  const label = (key: string) => (axis === 'feature' ? tr.msg(asMsg(usageSourceLabel(key))) : key);
  return (
    <Card withBorder radius="lg" padding="lg" data-testid={`open-beta-${axis}`}>
      <Stack gap="sm">
        <Text fw={600}>{heading}</Text>
        {groups.length === 0 ? (
          <Text size="sm" c="dimmed">{t('empty')}</Text>
        ) : (
          <Table.ScrollContainer minWidth={360}>
            <Table verticalSpacing="xs">
              <Table.Thead>
                <Table.Tr>
                  <Table.Th>{heading}</Table.Th>
                  <Table.Th style={{ textAlign: 'right' }}>{t('columns.calls')}</Table.Th>
                  <Table.Th style={{ textAlign: 'right' }}>{t('columns.estimated')}</Table.Th>
                  <Table.Th style={{ textAlign: 'right' }}>{t('columns.credits')}</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {groups.map((group) => {
                  const unknown = group.events > 0 && group.unpriced >= group.events;
                  return (
                    <Table.Tr key={group.key}>
                      <Table.Td>{label(group.key)}</Table.Td>
                      <Table.Td style={{ textAlign: 'right', fontVariantNumeric: 'tabular-nums' }}>{f.number(group.events)}</Table.Td>
                      <Table.Td style={{ textAlign: 'right', fontVariantNumeric: 'tabular-nums' }}>
                        {unknown ? <Text size="sm" c="dimmed">{t('noListPrice')}</Text> : usd(group.usd)}
                        {!unknown && group.unpriced > 0 ? (
                          <Text size="xs" c="dimmed">{t('partlyUnpriced', { count: group.unpriced })}</Text>
                        ) : null}
                      </Table.Td>
                      <Table.Td style={{ textAlign: 'right', fontVariantNumeric: 'tabular-nums' }}>
                        {unknown ? '' : f.number(group.credits, { maximumFractionDigits: 2 })}
                      </Table.Td>
                    </Table.Tr>
                  );
                })}
              </Table.Tbody>
            </Table>
          </Table.ScrollContainer>
        )}
      </Stack>
    </Card>
  );
}

/**
 * Settings > Usage while the free open beta runs: what the workspace ran, priced at provider list prices, with the
 * plain statement that ReelBolt charges nothing. Everything comes from the summary's meter-only fields.
 */
export function OpenBetaUsage({ summary }: { summary: BillingSummary }) {
  const t = useT('settings.usage.openBeta');
  const f = useFormat();
  const estimated = summary.estimated ?? { usd: 0, credits: 0 };
  const unpriced = summary.unpriced;
  return (
    <Stack gap="lg" data-testid="open-beta-usage">
      <Text size="sm" c="dimmed">{t('intro')}</Text>
      <SimpleGrid cols={{ base: 1, md: 2 }} spacing="lg">
        <Card withBorder radius="lg" padding="lg" data-testid="open-beta-estimated">
          <Stack gap="xs">
            <Text size="sm" c="dimmed">{t('estimated.title')}</Text>
            <Text size="32px" fw={700} style={{ fontVariantNumeric: 'tabular-nums' }}>
              {f.currency(estimated.usd, 'USD', { minimumFractionDigits: 2, maximumFractionDigits: 4 })}
            </Text>
            <Text size="xs" c="dimmed">{t('estimated.credits', { credits: f.number(estimated.credits, { maximumFractionDigits: 2 }) })}</Text>
          </Stack>
        </Card>
        <Card withBorder radius="lg" padding="lg" data-testid="open-beta-charged">
          <Stack gap="xs">
            <Text size="sm" c="dimmed">{t('charged.title')}</Text>
            <Text size="32px" fw={700} style={{ fontVariantNumeric: 'tabular-nums' }}>
              {f.currency(summary.charged ?? 0, 'USD', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}
            </Text>
            <Text size="xs" c="dimmed">{t('charged.note')}</Text>
          </Stack>
        </Card>
      </SimpleGrid>
      {unpriced && unpriced.events > 0 ? (
        <Alert icon={<IconInfoCircle size={16} />} color="gray" title={t('unpriced.title')} data-testid="open-beta-unpriced">
          <Text size="sm">{t('unpriced.body', { events: unpriced.events, total: unpriced.total })}</Text>
        </Alert>
      ) : null}
      <GroupTable axis="provider" groups={summary.byProvider ?? []} />
      <GroupTable axis="feature" groups={summary.byFeature ?? []} />
      <GroupTable axis="day" groups={summary.byDay ?? []} />
    </Stack>
  );
}
