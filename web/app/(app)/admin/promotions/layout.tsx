import type { Metadata } from 'next';
import { routeTitle } from '@/lib/metadata';
import { OpenBetaGate } from '@/components/billing/OpenBetaGate';

export const metadata: Metadata = { title: routeTitle('Promotions') };

export default function PromotionsLayout({ children }: { children: React.ReactNode }) {
  return <OpenBetaGate>{children}</OpenBetaGate>;
}
