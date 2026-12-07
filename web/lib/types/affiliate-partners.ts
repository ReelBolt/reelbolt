export type PartnerKind = 'affiliate' | 'reseller';
export type EarnMode = 'first_payment' | 'recurring';
export type PeriodState = 'open' | 'closed' | 'paid';
export type EntryKind = 'commission' | 'clawback';
export type EntryState = 'counted' | 'held';

export const PARTNER_KINDS: readonly PartnerKind[] = ['affiliate', 'reseller'];
export const MONTHS_PER_PERIOD: readonly number[] = [1, 3, 6, 12];
export const DISPLAY_NAME_MAX_LENGTH = 80;
export const REFERENCE_MAX_LENGTH = 200;

export interface MoneyAmount {
  currencyCode: string;
  amountMinor: number;
}

export interface PartnerTerms {
  effectiveFrom: string;
  commissionBps: number;
  monthsPerPeriod: number;
  anchorDate: string;
  payoutDelayDays: number;
  earnMode: EarnMode;
  recurringMonths: number | null;
  attributionWindowDays: number;
}

export interface PartnerSummary {
  id: string;
  organizationId: string | null;
  organizationName: string | null;
  workspaceRemoved: boolean;
  kind: PartnerKind;
  displayName: string;
  status: string;
  createdAt: string;
  archivedAt: string | null;
  currentTerms: PartnerTerms | null;
  linkCount: number;
  referredCustomerCount: number;
  owedNow: MoneyAmount[];
}

export interface PartnerList {
  items: PartnerSummary[];
}

export interface OrganizationOption {
  id: string;
  name: string;
  slug: string;
  isPartner: boolean;
}

export interface CreatePartnerRequest {
  organizationId: string;
  kind: PartnerKind;
  displayName: string;
  terms: PartnerTerms;
}

export interface PatchPartnerRequest {
  displayName?: string;
  kind?: PartnerKind;
  archived?: boolean;
}

export interface PartnerLink {
  id: string;
  code: string;
  placement: string;
  destinationPath: string;
  persona: string | null;
  createdAt: string;
  archivedAt: string | null;
  shortPath: string;
  longPath: string;
  clicks: number;
  signups: number;
  payingCustomers: number;
}

export interface CreatePartnerLinkRequest {
  code?: string;
  placement: string;
  destinationPath: string;
}

export interface PartnerPayout {
  currencyCode: string;
  amountMinor: number;
  reference: string;
  paidAt: string;
}

export interface PartnerRecordedPayout extends PartnerPayout {
  createdAt: string;
}

export interface PartnerPeriodCurrency {
  currencyCode: string;
  totalMinor: number;
  carryInMinor: number;
  payableMinor: number;
  carryOutMinor: number;
  entryCount: number;
  totalDigest: string;
  payout: PartnerRecordedPayout | null;
}

export interface PartnerPeriod {
  start: string;
  end: string;
  state: PeriodState;
  dueDate: string;
  currencies: PartnerPeriodCurrency[];
}

export interface LedgerEntry {
  id: string;
  customerLabel: string;
  kind: EntryKind;
  state: EntryState;
  holdReason: string | null;
  currencyCode: string;
  baseMinor: number;
  commissionBps: number;
  amountMinor: number;
  provider: string;
  sourceKind: string;
  occurredAt: string;
  countedAt: string;
}

export interface LedgerPage {
  items: LedgerEntry[];
  nextCursor: string | null;
}

export interface RecordPayoutRequest {
  currencyCode: string;
  amountMinor: number;
  reference: string;
  paidAt: string;
  totalDigest: string;
}
