'use client';

import { NativeSelect, SimpleGrid, TextInput } from '@mantine/core';
import { useT } from '@/i18n';
import { MONTHS_PER_PERIOD } from '@/lib/types/affiliate-partners';
import type { TermsField, TermsValues } from './partner-model';

interface TermsFieldsProps {
  values: TermsValues;
  invalid: readonly TermsField[];
  onChange: (patch: Partial<TermsValues>) => void;
}

export function TermsFields({ values, invalid, onChange }: TermsFieldsProps) {
  const t = useT('adminPartners.terms');
  const error = (field: TermsField) => (invalid.includes(field) ? t('invalid') : undefined);
  return (
    <SimpleGrid cols={{ base: 1, sm: 2 }} data-testid="terms-fields">
      <TextInput
        type="date"
        label={t('effectiveFrom')}
        value={values.effectiveFrom}
        onChange={(e) => onChange({ effectiveFrom: e.currentTarget.value })}
        error={error('effectiveFrom')}
      />
      <TextInput
        label={t('commission')}
        inputMode="decimal"
        value={values.commissionPercent}
        onChange={(e) => onChange({ commissionPercent: e.currentTarget.value })}
        error={error('commissionPercent')}
      />
      <NativeSelect
        label={t('monthsPerPeriod')}
        value={values.monthsPerPeriod}
        onChange={(e) => onChange({ monthsPerPeriod: e.currentTarget.value })}
        data={MONTHS_PER_PERIOD.map((m) => ({ value: String(m), label: t('months', { count: m }) }))}
      />
      <TextInput
        label={t('anchorDay')}
        inputMode="numeric"
        value={values.anchorDay}
        onChange={(e) => onChange({ anchorDay: e.currentTarget.value })}
        error={error('anchorDay')}
      />
      <TextInput
        label={t('payoutDelay')}
        inputMode="numeric"
        value={values.payoutDelayDays}
        onChange={(e) => onChange({ payoutDelayDays: e.currentTarget.value })}
        error={error('payoutDelayDays')}
      />
      <TextInput
        label={t('attributionWindow')}
        inputMode="numeric"
        value={values.attributionWindowDays}
        onChange={(e) => onChange({ attributionWindowDays: e.currentTarget.value })}
        error={error('attributionWindowDays')}
      />
      <NativeSelect
        label={t('earnMode')}
        value={values.earnMode}
        onChange={(e) => onChange({ earnMode: e.currentTarget.value === 'recurring' ? 'recurring' : 'first_payment' })}
        data={[
          { value: 'first_payment', label: t('earnModes.first_payment') },
          { value: 'recurring', label: t('earnModes.recurring') },
        ]}
      />
      {values.earnMode === 'recurring' ? (
        <TextInput
          label={t('recurringMonths')}
          description={t('recurringHint')}
          inputMode="numeric"
          value={values.recurringMonths}
          onChange={(e) => onChange({ recurringMonths: e.currentTarget.value })}
          error={error('recurringMonths')}
        />
      ) : null}
    </SimpleGrid>
  );
}
