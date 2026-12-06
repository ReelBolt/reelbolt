'use client';

import { useState } from 'react';
import { Alert, Button, Group, NativeSelect, Stack, TextInput } from '@mantine/core';
import { useT } from '@/i18n';
import { recordPayout } from '@/lib/api/affiliate-partners';
import { useRevalidatePartners } from '@/lib/hooks/use-affiliate-partners';
import { REFERENCE_MAX_LENGTH, type PartnerPeriod } from '@/lib/types/affiliate-partners';
import { majorToMinor, minorToMajor, todayIso } from './partner-model';

export function PayoutForm({ partnerId, period, onDone }: { partnerId: string; period: PartnerPeriod; onDone: () => void }) {
  const t = useT('adminPartners.payout');
  const revalidate = useRevalidatePartners();
  const open = period.currencies.filter((c) => c.payout === null);
  const currencies = open.map((m) => m.currencyCode);
  const [currency, setCurrency] = useState(currencies[0] ?? '');
  const total = open.find((m) => m.currencyCode === currency);
  const [amount, setAmount] = useState(() => (total ? String(minorToMajor(total.payableMinor, total.currencyCode)) : ''));
  const [reference, setReference] = useState('');
  const [paidAt, setPaidAt] = useState(todayIso());
  const [error, setError] = useState(false);
  const [busy, setBusy] = useState(false);

  const pickCurrency = (code: string) => {
    setCurrency(code);
    const next = open.find((m) => m.currencyCode === code);
    if (next) setAmount(String(minorToMajor(next.payableMinor, next.currencyCode)));
  };

  const submit = async () => {
    const value = Number(amount.replace(',', '.'));
    const ref = reference.trim();
    if (!currency || !Number.isFinite(value) || value < 0 || amount.trim() === '' || ref.length < 1 || ref.length > REFERENCE_MAX_LENGTH || !paidAt) {
      setError(true);
      return;
    }
    setBusy(true);
    setError(false);
    try {
      await recordPayout(partnerId, period.start, {
        currencyCode: currency,
        amountMinor: majorToMinor(value, currency),
        reference: ref,
        paidAt,
        totalDigest: total?.totalDigest ?? '',
      });
      await revalidate();
      onDone();
    } catch {
      setError(true);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Stack data-testid="payout-form">
      <Group align="flex-end" wrap="wrap">
        <NativeSelect label={t('currency')} value={currency} onChange={(e) => pickCurrency(e.currentTarget.value)} data={currencies} />
        <TextInput label={t('amount')} inputMode="decimal" value={amount} onChange={(e) => setAmount(e.currentTarget.value)} />
        <TextInput
          label={t('reference')}
          maxLength={REFERENCE_MAX_LENGTH}
          value={reference}
          onChange={(e) => setReference(e.currentTarget.value)}
        />
        <TextInput type="date" label={t('paidAt')} value={paidAt} onChange={(e) => setPaidAt(e.currentTarget.value)} />
        <Button onClick={submit} loading={busy} data-testid="payout-submit">
          {t('submit')}
        </Button>
      </Group>
      {error ? (
        <Alert color="red" variant="light" data-testid="payout-error">
          {t('error')}
        </Alert>
      ) : null}
    </Stack>
  );
}
