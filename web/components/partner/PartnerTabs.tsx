'use client';

import { Alert, Button, Card, Group, Stack, Table, Tabs, Text } from '@mantine/core';
import { useFormat, useT } from '@/i18n';
import { Money, MoneyList } from '@/components/admin/partners/Money';
import {
  useWorkspaceCustomers,
  useWorkspaceEarnings,
  useWorkspaceLinks,
  useWorkspacePeriods,
} from '@/lib/hooks/use-partner-workspace';
import type { PartnerOverview, PartnerTab } from '@/lib/types/partner-workspace';

function Counts({ overview }: { overview: PartnerOverview }) {
  const t = useT('partner');
  const f = useFormat();
  const items: [string, number][] = [
    ['links', overview.links],
    ['clicks', overview.clicks],
    ['signups', overview.signups],
    ['payingCustomers', overview.payingCustomers],
    ['referredCustomers', overview.referredCustomers],
  ];
  return (
    <Group data-testid="partner-counts">
      {items.map(([key, value]) => (
        <Card key={key} withBorder padding="sm">
          <Text size="sm" c="dimmed">
            {t(`counts.${key}`)}
          </Text>
          <Text fw={700}>{f.number(value)}</Text>
        </Card>
      ))}
    </Group>
  );
}

function LinksPanel() {
  const t = useT('partner');
  const { data, error } = useWorkspaceLinks();
  return (
    <Stack data-testid="partner-links">
      {error ? <Alert color="red" variant="light">{t('loadError')}</Alert> : null}
      {data && data.length === 0 ? <Text c="dimmed">{t('links.empty')}</Text> : null}
      {data && data.length > 0 ? (
        <Table>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('links.code')}</Table.Th>
              <Table.Th>{t('links.placement')}</Table.Th>
              <Table.Th>{t('counts.clicks')}</Table.Th>
              <Table.Th>{t('counts.signups')}</Table.Th>
              <Table.Th>{t('counts.payingCustomers')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {data.map((link) => (
              <Table.Tr key={link.id}>
                <Table.Td>{link.code}</Table.Td>
                <Table.Td>{link.placement}</Table.Td>
                <Table.Td>{link.clicks}</Table.Td>
                <Table.Td>{link.signups}</Table.Td>
                <Table.Td>{link.payingCustomers}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      ) : null}
    </Stack>
  );
}

function CustomersPanel() {
  const t = useT('partner');
  const { data: pages, error, size, setSize, isValidating } = useWorkspaceCustomers();
  const f = useFormat();
  const data = pages?.flatMap((page) => page.items ?? []);
  const hasMore = pages?.[pages.length - 1]?.hasMore ?? false;
  return (
    <Stack data-testid="partner-customers">
      {error ? <Alert color="red" variant="light">{t('loadError')}</Alert> : null}
      {data && data.length === 0 ? <Text c="dimmed">{t('customers.empty')}</Text> : null}
      {data && data.length > 0 ? (
        <Table>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('customers.customer')}</Table.Th>
              <Table.Th>{t('customers.signedUp')}</Table.Th>
              <Table.Th>{t('customers.revenue')}</Table.Th>
              <Table.Th>{t('customers.commission')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {data.map((c) => (
              <Table.Tr key={c.label}>
                <Table.Td>{c.label}</Table.Td>
                <Table.Td>{f.date(`${c.signedUpMonth}-01`, 'month')}</Table.Td>
                <Table.Td><MoneyList amounts={c.revenue} /></Table.Td>
                <Table.Td><MoneyList amounts={c.commission} /></Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      ) : null}
      {hasMore ? (
        <Button variant="default" loading={isValidating} onClick={() => void setSize(size + 1)}>
          {t('customers.loadMore')}
        </Button>
      ) : null}
    </Stack>
  );
}

function EarningsPanel() {
  const t = useT('partner');
  const { data, error } = useWorkspaceEarnings();
  return (
    <Stack data-testid="partner-earnings">
      {error ? <Alert color="red" variant="light">{t('loadError')}</Alert> : null}
      {data ? (
        <>
          <Card withBorder>
            <Text size="sm" c="dimmed">{t('earnings.accrued')}</Text>
            {data.currentPeriodAccrued.length === 0 ? <Text>{t('earnings.none')}</Text> : <MoneyList amounts={data.currentPeriodAccrued} />}
          </Card>
          <Card withBorder>
            <Text size="sm" c="dimmed">
              {data.nextPayoutDate ? t('earnings.nextPayoutOn', { date: data.nextPayoutDate }) : t('earnings.nextPayout')}
            </Text>
            {data.nextPayout.length === 0 ? <Text>{t('earnings.none')}</Text> : <MoneyList amounts={data.nextPayout} />}
          </Card>
          <Card withBorder>
            <Text size="sm" c="dimmed">{t('earnings.closedUnpaid')}</Text>
            {data.closedUnpaid.length === 0 ? <Text>{t('earnings.none')}</Text> : null}
            {data.closedUnpaid.map((period) => (
              <div key={period.start}>
                <Text size="sm">{t('payouts.range', { start: period.start, end: period.end })}</Text>
                <MoneyList amounts={period.amounts} />
              </div>
            ))}
          </Card>
        </>
      ) : null}
    </Stack>
  );
}

function PayoutsPanel() {
  const t = useT('partner');
  const { data, error } = useWorkspacePeriods();
  return (
    <Stack data-testid="partner-payouts">
      {error ? <Alert color="red" variant="light">{t('loadError')}</Alert> : null}
      {data && data.length === 0 ? <Text c="dimmed">{t('payouts.empty')}</Text> : null}
      {(data ?? []).map((period) => (
        <Card key={period.start} withBorder padding="sm">
          <Text fw={600}>{t('payouts.range', { start: period.start, end: period.end })}</Text>
          {period.totals.length === 0 ? <Text c="dimmed">{t('earnings.none')}</Text> : <MoneyList amounts={period.totals.map((total) => ({ currencyCode: total.currencyCode, amountMinor: total.payableMinor }))} />}
          {period.payouts.map((p) => (
            <Text key={`${p.reference}-${p.currencyCode}`} size="sm">
              {t('payouts.paidLine', { date: p.paidAt.slice(0, 10), reference: p.reference })} <Money amount={p} />
            </Text>
          ))}
        </Card>
      ))}
    </Stack>
  );
}

const PANELS: Record<PartnerTab, () => React.JSX.Element> = {
  links: LinksPanel,
  customers: CustomersPanel,
  earnings: EarningsPanel,
  payouts: PayoutsPanel,
};

export function PartnerTabs({ overview, tabs }: { overview: PartnerOverview; tabs: readonly PartnerTab[] }) {
  const t = useT('partner');
  return (
    <Stack>
      <Counts overview={overview} />
      <Tabs defaultValue="links" keepMounted={false}>
        <Tabs.List mb="md">
          {tabs.map((tab) => (
            <Tabs.Tab key={tab} value={tab} style={{ minHeight: 44 }}>
              {t(`tabs.${tab}`)}
            </Tabs.Tab>
          ))}
        </Tabs.List>
        {tabs.map((tab) => {
          const Panel = PANELS[tab];
          return (
            <Tabs.Panel key={tab} value={tab}>
              <Panel />
            </Tabs.Panel>
          );
        })}
      </Tabs>
    </Stack>
  );
}
