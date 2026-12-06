'use client';

import { PageHeader } from '@/components/shared/PageHeader';
import { useT } from '@/i18n';
import { canOpenPartnerWorkspace, partnerTabsFor } from '@/lib/affiliates/partner-roles';
import { useAuth } from '@/lib/hooks/use-auth';
import { usePartnerOverview } from '@/lib/hooks/use-partner-workspace';
import { PartnerTabs } from './PartnerTabs';

export function PartnerWorkspace() {
  const t = useT('partner');
  const { user } = useAuth();
  const role = user?.orgRole;
  const allowed = canOpenPartnerWorkspace(role);
  const { data } = usePartnerOverview(allowed);
  if (!allowed || !data) return null;
  return (
    <>
      <PageHeader title={t('pageTitle')} />
      <PartnerTabs overview={data} tabs={partnerTabsFor(role)} />
    </>
  );
}
