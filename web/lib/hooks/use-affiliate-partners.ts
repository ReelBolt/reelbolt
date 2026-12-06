'use client';

import { useCallback } from 'react';
import useSWR, { useSWRConfig } from 'swr';
import {
  AFFILIATE_PARTNERS_URL,
  getLedgerPage,
  getPartner,
  getPartnerLinks,
  getPartnerPeriods,
  getPartners,
  getPartnerTerms,
  partnerEntriesUrl,
  partnerLinksUrl,
  partnerPeriodsUrl,
  partnerTermsUrl,
  partnerUrl,
} from '../api/affiliate-partners';
import type { LedgerPage, PartnerLink, PartnerList, PartnerPeriod, PartnerSummary, PartnerTerms } from '../types/affiliate-partners';

const options = { revalidateOnFocus: false, shouldRetryOnError: false } as const;

export function usePartners(enabled = true) {
  return useSWR<PartnerList>(enabled ? AFFILIATE_PARTNERS_URL : null, getPartners, options);
}

export function usePartner(id: string, enabled = true) {
  return useSWR<PartnerSummary>(enabled ? partnerUrl(id) : null, getPartner, options);
}

export function usePartnerTerms(id: string, enabled = true) {
  return useSWR<PartnerTerms[]>(enabled ? partnerTermsUrl(id) : null, getPartnerTerms, options);
}

export function usePartnerLinks(id: string, enabled = true) {
  return useSWR<PartnerLink[]>(enabled ? partnerLinksUrl(id) : null, getPartnerLinks, options);
}

export function usePartnerPeriods(id: string, enabled = true) {
  return useSWR<PartnerPeriod[]>(enabled ? partnerPeriodsUrl(id) : null, getPartnerPeriods, options);
}

export function usePeriodEntries(id: string, start: string | null, cursor: string | null = null) {
  return useSWR<LedgerPage>(start ? partnerEntriesUrl(id, start, cursor) : null, getLedgerPage, options);
}

/** After any admin write: reload every partner list, detail, terms, links, periods and entries read so far. */
export function useRevalidatePartners(): () => Promise<void> {
  const { mutate } = useSWRConfig();
  return useCallback(async () => {
    await mutate((key) => typeof key === 'string' && key.startsWith(AFFILIATE_PARTNERS_URL));
  }, [mutate]);
}
