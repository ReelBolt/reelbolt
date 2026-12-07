'use client';

import { useState } from 'react';
import { Alert, Button, Card, Group, Stack, Table, Text, Title } from '@mantine/core';
import { useFormat, useT } from '@/i18n';
import { addPartnerTerms, affiliateErrorCode } from '@/lib/api/affiliate-partners';
import { usePartnerTerms, useRevalidatePartners } from '@/lib/hooks/use-affiliate-partners';
import { TermsFields } from './TermsFields';
import { emptyTerms, termsOf, validateTerms, type TermsField, type TermsValues } from './partner-model';

export function TermsSection({ partnerId, archived }: { partnerId: string; archived: boolean }) {
  const t = useT('adminPartners');
  const f = useFormat();
  const { data } = usePartnerTerms(partnerId);
  const revalidate = useRevalidatePartners();
  const [adding, setAdding] = useState(false);
  const [values, setValues] = useState<TermsValues>(() => emptyTerms());
  const [invalid, setInvalid] = useState<TermsField[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const history = [...(data ?? [])].sort((a, b) => b.effectiveFrom.localeCompare(a.effectiveFrom));

  const submit = async () => {
    const bad = validateTerms(values);
    setInvalid(bad);
    if (bad.length > 0) {
      setError(t('errors.invalid'));
      return;
    }
    setBusy(true);
    setError(null);
    try {
      await addPartnerTerms(partnerId, termsOf(values));
      setAdding(false);
      await revalidate();
    } catch (e) {
      setError(affiliateErrorCode(e) === 'TERMS_DATE_TAKEN' ? t('errors.TERMS_DATE_TAKEN') : t('errors.generic'));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Card withBorder data-testid="terms-section">
      <Stack>
        <Group justify="space-between">
          <Title order={3} size="h4">
            {t('terms.heading')}
          </Title>
          {!archived && !adding ? (
            <Button variant="default" onClick={() => setAdding(true)} data-testid="add-terms">
              {t('terms.add')}
            </Button>
          ) : null}
        </Group>
        {adding ? (
          <Stack>
            <Text size="sm" c="dimmed">
              {t('terms.addHint')}
            </Text>
            <TermsFields values={values} invalid={invalid} onChange={(patch) => setValues((cur) => ({ ...cur, ...patch }))} />
            {error ? (
              <Alert color="red" variant="light" data-testid="terms-error">
                {error}
              </Alert>
            ) : null}
            <Group justify="flex-end">
              <Button variant="default" onClick={() => setAdding(false)}>
                {t('cancel')}
              </Button>
              <Button onClick={submit} loading={busy} data-testid="terms-submit">
                {t('terms.submit')}
              </Button>
            </Group>
          </Stack>
        ) : null}
        <Table.ScrollContainer minWidth={640}>
          <Table>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('terms.effectiveFrom')}</Table.Th>
                <Table.Th>{t('terms.commission')}</Table.Th>
                <Table.Th>{t('terms.monthsPerPeriod')}</Table.Th>
                <Table.Th>{t('terms.payoutDelay')}</Table.Th>
                <Table.Th>{t('terms.earnMode')}</Table.Th>
                <Table.Th>{t('terms.attributionWindow')}</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {history.map((row) => (
                <Table.Tr key={row.effectiveFrom} data-testid="terms-row">
                  <Table.Td>{row.effectiveFrom}</Table.Td>
                  <Table.Td>{f.percent(row.commissionBps / 10000)}</Table.Td>
                  <Table.Td>{t('terms.months', { count: row.monthsPerPeriod })}</Table.Td>
                  <Table.Td>{t('terms.days', { count: row.payoutDelayDays })}</Table.Td>
                  <Table.Td>
                    {t(`terms.earnModes.${row.earnMode}`)}
                    {row.earnMode === 'recurring'
                      ? ` (${row.recurringMonths === null ? t('terms.lifetime') : t('terms.months', { count: row.recurringMonths })})`
                      : ''}
                  </Table.Td>
                  <Table.Td>{t('terms.days', { count: row.attributionWindowDays })}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      </Stack>
    </Card>
  );
}
