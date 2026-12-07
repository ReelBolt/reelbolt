import { apiFetch, ApiError } from './client';
import type {
  CreatePartnerLinkRequest,
  CreatePartnerRequest,
  LedgerPage,
  OrganizationOption,
  PartnerLink,
  PartnerList,
  PartnerPeriod,
  PartnerSummary,
  PartnerTerms,
  PatchPartnerRequest,
  RecordPayoutRequest,
} from '../types/affiliate-partners';

export const AFFILIATE_ADMIN_URL = '/api/v1/affiliates/admin';
export const AFFILIATE_PARTNERS_URL = `${AFFILIATE_ADMIN_URL}/partners`;

const enc = encodeURIComponent;

export const partnerUrl = (id: string) => `${AFFILIATE_PARTNERS_URL}/${enc(id)}`;
export const partnerTermsUrl = (id: string) => `${partnerUrl(id)}/terms`;
export const partnerLinksUrl = (id: string) => `${partnerUrl(id)}/links`;
export const partnerPeriodsUrl = (id: string) => `${partnerUrl(id)}/periods`;
export const partnerEntriesUrl = (id: string, start: string, cursor?: string | null) =>
  `${partnerPeriodsUrl(id)}/${enc(start)}/entries${cursor ? `?cursor=${enc(cursor)}` : ''}`;
export const organizationSearchUrl = (q: string) => `${AFFILIATE_ADMIN_URL}/organizations?q=${enc(q)}`;

export type AffiliateErrorCode =
  | 'PARTNER_ORG_KIND'
  | 'ALREADY_PARTNER'
  | 'TERMS_DATE_TAKEN'
  | 'link_code_taken';

const ERROR_CODES: readonly AffiliateErrorCode[] = [
  'PARTNER_ORG_KIND',
  'ALREADY_PARTNER',
  'TERMS_DATE_TAKEN',
  'link_code_taken',
];

export function affiliateErrorCode(error: unknown): AffiliateErrorCode | null {
  if (!(error instanceof ApiError) || !error.code) return null;
  return (ERROR_CODES as readonly string[]).includes(error.code) ? (error.code as AffiliateErrorCode) : null;
}

export async function getPartners(): Promise<PartnerList> {
  const body = await apiFetch<Partial<PartnerList> | null>(AFFILIATE_PARTNERS_URL);
  return { items: Array.isArray(body?.items) ? body.items : [] };
}

export const getPartner = (url: string) => apiFetch<PartnerSummary>(url);

export async function getPartnerTerms(url: string): Promise<PartnerTerms[]> {
  const body = await apiFetch<PartnerTerms[] | { items?: PartnerTerms[] } | null>(url);
  if (Array.isArray(body)) return body;
  return Array.isArray(body?.items) ? body.items : [];
}

export async function getPartnerLinks(url: string): Promise<PartnerLink[]> {
  const body = await apiFetch<PartnerLink[] | { items?: PartnerLink[] } | null>(url);
  if (Array.isArray(body)) return body;
  return Array.isArray(body?.items) ? body.items : [];
}

export async function getPartnerPeriods(url: string): Promise<PartnerPeriod[]> {
  const body = await apiFetch<PartnerPeriod[] | { items?: PartnerPeriod[] } | null>(url);
  if (Array.isArray(body)) return body;
  return Array.isArray(body?.items) ? body.items : [];
}

export async function getLedgerPage(url: string): Promise<LedgerPage> {
  const body = await apiFetch<Partial<LedgerPage> | null>(url);
  return {
    items: Array.isArray(body?.items) ? body.items : [],
    nextCursor: typeof body?.nextCursor === 'string' ? body.nextCursor : null,
  };
}

export async function searchOrganizations(url: string): Promise<OrganizationOption[]> {
  const body = await apiFetch<OrganizationOption[] | { items?: OrganizationOption[] } | null>(url);
  if (Array.isArray(body)) return body;
  return Array.isArray(body?.items) ? body.items : [];
}

export const createPartner = (request: CreatePartnerRequest) =>
  apiFetch<PartnerSummary>(AFFILIATE_PARTNERS_URL, { method: 'POST', body: JSON.stringify(request) });

export const patchPartner = (id: string, patch: PatchPartnerRequest) =>
  apiFetch<PartnerSummary>(partnerUrl(id), { method: 'PATCH', body: JSON.stringify(patch) });

export const addPartnerTerms = (id: string, terms: PartnerTerms) =>
  apiFetch<PartnerTerms>(partnerTermsUrl(id), { method: 'POST', body: JSON.stringify(terms) });

export const createPartnerLink = (id: string, request: CreatePartnerLinkRequest) =>
  apiFetch<PartnerLink>(partnerLinksUrl(id), { method: 'POST', body: JSON.stringify(request) });

export const patchPartnerLink = (id: string, linkId: string, patch: { archived?: boolean }) =>
  apiFetch<PartnerLink>(`${partnerLinksUrl(id)}/${enc(linkId)}`, { method: 'PATCH', body: JSON.stringify(patch) });

export const recordPayout = (id: string, start: string, request: RecordPayoutRequest) =>
  apiFetch<unknown>(`${partnerPeriodsUrl(id)}/${enc(start)}/payouts`, { method: 'POST', body: JSON.stringify(request) });

export const resolveHeldEntry = (id: string, entryId: string, netMinor: number) =>
  apiFetch<unknown>(`${partnerUrl(id)}/entries/${enc(entryId)}/resolve`, {
    method: 'POST',
    body: JSON.stringify({ netMinor }),
  });
