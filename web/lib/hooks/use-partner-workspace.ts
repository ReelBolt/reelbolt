'use client';

import useSWR from 'swr';
import useSWRInfinite from 'swr/infinite';
import {
  getPartnerEarnings,
  getPartnerOverview,
  customersPageUrl,
  getWorkspaceCustomers,
  getWorkspaceLinks,
  getWorkspacePeriods,
  PARTNER_EARNINGS_URL,
  PARTNER_LINKS_URL,
  PARTNER_OVERVIEW_URL,
  PARTNER_PERIODS_URL,
} from '../api/partner-workspace';
import type {
  PartnerCustomersPage,
  PartnerEarnings,
  PartnerOverview,
  PartnerWorkspaceLink,
  PartnerWorkspacePeriod,
} from '../types/partner-workspace';

const options = { revalidateOnFocus: false, shouldRetryOnError: false } as const;

export function usePartnerOverview(enabled: boolean) {
  return useSWR<PartnerOverview>(enabled ? PARTNER_OVERVIEW_URL : null, getPartnerOverview, options);
}

export function useWorkspaceLinks(enabled = true) {
  return useSWR<PartnerWorkspaceLink[]>(enabled ? PARTNER_LINKS_URL : null, getWorkspaceLinks, options);
}

export function useWorkspaceEarnings(enabled = true) {
  return useSWR<PartnerEarnings>(enabled ? PARTNER_EARNINGS_URL : null, getPartnerEarnings, options);
}

export function useWorkspacePeriods(enabled = true) {
  return useSWR<PartnerWorkspacePeriod[]>(enabled ? PARTNER_PERIODS_URL : null, getWorkspacePeriods, options);
}

export function useWorkspaceCustomers(enabled = true) {
  return useSWRInfinite<PartnerCustomersPage>(
    (index, previous) => {
      if (!enabled) return null;
      if (previous && !previous.hasMore) return null;
      return customersPageUrl(index === 0 ? null : (previous?.nextCursor ?? null));
    },
    getWorkspaceCustomers,
    options,
  );
}
