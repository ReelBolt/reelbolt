'use client';

import { useEffect, type ReactNode } from 'react';
import { useRouter } from 'next/navigation';
import { useBillingSummary } from '@/lib/hooks/use-billing';
import { isOpenBetaSummary } from '@/lib/utils/billing';

export const OPEN_BETA_HOME = '/settings/usage';

/**
 * Wraps a plan, checkout or billing-admin route. While the free open beta runs (`summary.mode === 'openBeta'`) it renders
 * nothing and sends the visitor to Settings > Usage; in every other mode the route renders as it always did.
 */
export function OpenBetaGate({ children }: { children: ReactNode }) {
  const router = useRouter();
  const openBeta = isOpenBetaSummary(useBillingSummary().data);
  useEffect(() => {
    if (openBeta) router.replace(OPEN_BETA_HOME);
  }, [openBeta, router]);
  return openBeta ? null : <>{children}</>;
}
