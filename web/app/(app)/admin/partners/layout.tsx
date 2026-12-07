import type { Metadata } from 'next';
import { notFound } from 'next/navigation';
import { routeTitle } from '@/lib/metadata';
import { getT } from '@/i18n/server';
import { affiliatesEnabled } from '@/lib/affiliates/config';

export async function generateMetadata(): Promise<Metadata> {
  const t = await getT('adminPartners');
  return { title: routeTitle(t('pageTitle')) };
}

export default function AdminPartnersLayout({ children }: { children: React.ReactNode }) {
  if (!affiliatesEnabled()) notFound();
  return <>{children}</>;
}
