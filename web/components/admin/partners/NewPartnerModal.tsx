'use client';

import { useState } from 'react';
import { Alert, Button, Group, Modal, NativeSelect, Select, Stack, TextInput } from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import useSWR from 'swr';
import { useT } from '@/i18n';
import { affiliateErrorCode, createPartner, organizationSearchUrl, searchOrganizations } from '@/lib/api/affiliate-partners';
import { DISPLAY_NAME_MAX_LENGTH, PARTNER_KINDS, type PartnerKind, type PartnerSummary } from '@/lib/types/affiliate-partners';
import { TermsFields } from './TermsFields';
import { emptyTerms, termsOf, validateTerms, type TermsField, type TermsValues } from './partner-model';

interface NewPartnerModalProps {
  onClose: () => void;
  onCreated: (partner: PartnerSummary) => void;
}

export function NewPartnerModal({ onClose, onCreated }: NewPartnerModalProps) {
  const t = useT('adminPartners');
  const [query, setQuery] = useState('');
  const [debounced] = useDebouncedValue(query.trim(), 250);
  const { data: orgs } = useSWR(debounced.length >= 2 ? organizationSearchUrl(debounced) : null, searchOrganizations, {
    revalidateOnFocus: false,
    shouldRetryOnError: false,
  });
  const [organizationId, setOrganizationId] = useState<string | null>(null);
  const [kind, setKind] = useState<PartnerKind>('affiliate');
  const [displayName, setDisplayName] = useState('');
  const [terms, setTerms] = useState<TermsValues>(() => emptyTerms());
  const [invalid, setInvalid] = useState<TermsField[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const nameOk = displayName.trim().length >= 1 && displayName.trim().length <= DISPLAY_NAME_MAX_LENGTH;

  const submit = async () => {
    const bad = validateTerms(terms);
    setInvalid(bad);
    if (bad.length > 0 || !organizationId || !nameOk) {
      setError(t('errors.invalid'));
      return;
    }
    setBusy(true);
    setError(null);
    try {
      const partner = await createPartner({ organizationId, kind, displayName: displayName.trim(), terms: termsOf(terms) });
      onCreated(partner);
    } catch (e) {
      const code = affiliateErrorCode(e);
      setError(code === 'PARTNER_ORG_KIND' || code === 'ALREADY_PARTNER' ? t(`errors.${code}`) : t('errors.generic'));
      setBusy(false);
    }
  };

  return (
    <Modal opened onClose={onClose} title={t('new.title')} size="lg" data-testid="new-partner-modal">
      <Stack>
        <Select
          label={t('new.organization')}
          placeholder={t('new.organizationHint')}
          searchable
          searchValue={query}
          onSearchChange={setQuery}
          value={organizationId}
          onChange={setOrganizationId}
          nothingFoundMessage={debounced.length >= 2 ? t('new.organizationNone') : undefined}
          filter={({ options }) => options}
          data={(orgs ?? []).map((o) => ({ value: o.id, label: `${o.name} (${o.slug})` }))}
        />
        <NativeSelect
          label={t('new.kind')}
          value={kind}
          onChange={(e) => setKind(e.currentTarget.value === 'reseller' ? 'reseller' : 'affiliate')}
          data={PARTNER_KINDS.map((k) => ({ value: k, label: t(`kind.${k}`) }))}
        />
        <TextInput
          label={t('new.displayName')}
          maxLength={DISPLAY_NAME_MAX_LENGTH}
          value={displayName}
          onChange={(e) => setDisplayName(e.currentTarget.value)}
        />
        <TermsFields values={terms} invalid={invalid} onChange={(patch) => setTerms((cur) => ({ ...cur, ...patch }))} />
        {error ? (
          <Alert color="red" variant="light" data-testid="new-partner-error">
            {error}
          </Alert>
        ) : null}
        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>
            {t('cancel')}
          </Button>
          <Button onClick={submit} loading={busy} data-testid="new-partner-submit">
            {t('new.submit')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
