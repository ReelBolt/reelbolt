import type { MoneyAmount, PartnerPayout, PeriodState } from './affiliate-partners';

export type PartnerRole = 'Owner' | 'Billing' | 'Admin' | 'Member';

export type PartnerTab = 'links' | 'customers' | 'earnings' | 'payouts';

export interface PartnerOverview {
  links: number;
  clicks: number;
  signups: number;
  payingCustomers: number;
  referredCustomers: number;
}

export interface PartnerWorkspaceLink {
  id: string;
  code: string;
  campaign: string;
  placement: string;
  destinationPath: string;
  createdAt: string;
  archivedAt: string | null;
  clicks: number;
  signups: number;
  payingCustomers: number;
}

export interface PartnerClosedPeriod {
  start: string;
  end: string;
  dueDate: string;
  amounts: MoneyAmount[];
}

export interface PartnerEarnings {
  currentPeriodStart: string;
  currentPeriodEnd: string;
  currentPeriodAccrued: MoneyAmount[];
  nextPayoutDate: string | null;
  nextPayout: MoneyAmount[];
  closedUnpaid: PartnerClosedPeriod[];
}

export interface PartnerCustomersPage {
  items: PartnerCustomer[];
  hasMore: boolean;
  nextCursor: string | null;
}

export interface PartnerCustomer {
  label: string;
  signedUpMonth: string;
  revenue: MoneyAmount[];
  commission: MoneyAmount[];
}

export interface PartnerPeriodTotal {
  currencyCode: string;
  totalMinor: number;
  carryInMinor: number;
  payableMinor: number;
}

export interface PartnerWorkspacePeriod {
  start: string;
  end: string;
  state: PeriodState;
  dueDate: string;
  totals: PartnerPeriodTotal[];
  payouts: PartnerPayout[];
}
