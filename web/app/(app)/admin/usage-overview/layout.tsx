import type { Metadata } from 'next';
import { getT } from '@/i18n/server';
import { routeTitle } from '@/lib/metadata';

export async function generateMetadata(): Promise<Metadata> {
  const t = await getT('adminUsageOverview');
  return { title: routeTitle(t('pageTitle')) };
}

export default function UsageOverviewLayout({ children }: { children: React.ReactNode }) {
  return <>{children}</>;
}
