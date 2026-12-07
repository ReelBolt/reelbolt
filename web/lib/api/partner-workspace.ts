import { apiFetch } from './client';
import type {
  PartnerCustomersPage,
  PartnerEarnings,
  PartnerOverview,
  PartnerWorkspaceLink,
  PartnerWorkspacePeriod,
} from '../types/partner-workspace';

export const PARTNER_URL = '/api/v1/partner';
export const PARTNER_OVERVIEW_URL = `${PARTNER_URL}/overview`;
export const PARTNER_LINKS_URL = `${PARTNER_URL}/links`;
export const PARTNER_EARNINGS_URL = `${PARTNER_URL}/earnings`;
export const PARTNER_PERIODS_URL = `${PARTNER_URL}/periods`;
export const PARTNER_CUSTOMERS_URL = `${PARTNER_URL}/customers`;

async function list<T>(url: string): Promise<T[]> {
  const body = await apiFetch<T[] | { items?: T[] } | null>(url);
  if (Array.isArray(body)) return body;
  return Array.isArray(body?.items) ? body.items : [];
}

export const getPartnerOverview = (url: string) => apiFetch<PartnerOverview>(url);
export const getPartnerEarnings = (url: string) => apiFetch<PartnerEarnings>(url);
export const getWorkspaceLinks = (url: string) => list<PartnerWorkspaceLink>(url);
export const getWorkspacePeriods = (url: string) => list<PartnerWorkspacePeriod>(url);
export const PARTNER_CUSTOMERS_PAGE_SIZE = 100;
export const getWorkspaceCustomers = (url: string) => apiFetch<PartnerCustomersPage>(url);
export const customersPageUrl = (cursor: string | null) => {
  const params = new URLSearchParams({ limit: String(PARTNER_CUSTOMERS_PAGE_SIZE) });
  if (cursor) params.set('cursor', cursor);
  return `${PARTNER_CUSTOMERS_URL}?${params.toString()}`;
};
