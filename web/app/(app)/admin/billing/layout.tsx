import type { Metadata } from 'next';
import { routeTitle } from '@/lib/metadata';
import { OpenBetaGate } from '@/components/billing/OpenBetaGate';

// This route's tab title. It is here rather than in the page because the page is a client
// component and Next reads `metadata` from Server Components only; see lib/metadata.ts for why
// the title is an object rather than a bare string.
export const metadata: Metadata = { title: routeTitle('Billing') };

export default function BillingLayout({ children }: { children: React.ReactNode }) {
  return <OpenBetaGate>{children}</OpenBetaGate>;
}
