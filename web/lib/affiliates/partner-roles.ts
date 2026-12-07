import type { PartnerRole, PartnerTab } from '../types/partner-workspace';

const WORKSPACE_ROLES: readonly string[] = ['Owner', 'Billing', 'Admin'];
const MONEY_ROLES: readonly string[] = ['Owner', 'Billing'];

export function canOpenPartnerWorkspace(role: string | undefined): role is PartnerRole {
  return role !== undefined && WORKSPACE_ROLES.includes(role);
}

export function partnerTabsFor(role: string | undefined): PartnerTab[] {
  if (role === undefined || !WORKSPACE_ROLES.includes(role)) return [];
  return MONEY_ROLES.includes(role) ? ['links', 'customers', 'earnings', 'payouts'] : ['links'];
}
