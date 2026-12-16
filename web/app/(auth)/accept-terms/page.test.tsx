import { describe, expect, it, vi } from 'vitest';
import type { ReactElement, ReactNode } from 'react';

vi.mock('next/headers', () => ({ cookies: async () => ({ get: () => undefined }) }));
vi.mock('@/lib/auth/legal-server', () => ({ servedLegalVersions: async () => null }));
vi.mock('@/components/auth/AcceptTermsForm', () => ({ AcceptTermsForm: () => null }));
vi.mock('@/components/auth/LegalGateExits', () => ({ LegalGateExits: () => null }));

import AcceptTermsPage from './page';

async function nextFor(value: string | string[] | undefined) {
  const card = (await AcceptTermsPage({ searchParams: Promise.resolve({ next: value }) })) as ReactElement<{
    children: ReactNode[];
  }>;
  return (card.props.children[0] as ReactElement<{ next?: string }>).props.next;
}

describe('AcceptTermsPage', () => {
  it('hands a validated next to the form', async () => {
    expect(await nextFor('/oauth/authorize?client_id=cli')).toBe('/oauth/authorize?client_id=cli');
  });

  it.each(['//evil.com', 'https://evil.com', '/\\evil.com', ['/a', '/b'], undefined])('drops %j', async (value) => {
    expect(await nextFor(value)).toBeUndefined();
  });
});
