// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { SWRConfig } from 'swr';
import { renderWithI18n } from '@/test/i18n';

const H = vi.hoisted(() => ({ fetch: vi.fn(), isPlatformAdmin: true }));
vi.stubGlobal('fetch', H.fetch);
vi.stubGlobal(
  'ResizeObserver',
  class {
    observe() {}
    unobserve() {}
    disconnect() {}
  },
);
vi.mock('@/lib/hooks/use-auth', () => ({ useAuth: () => ({ isPlatformAdmin: H.isPlatformAdmin }) }));
vi.mock('next/link', () => ({
  default: ({ href, children }: { href: string; children: React.ReactNode }) => <a href={href}>{children}</a>,
}));

import AdminPartnersPage from './page';

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const partner = {
  id: 'p1',
  organizationId: 'o1',
  organizationName: 'Acme Team',
  workspaceRemoved: false,
  kind: 'affiliate',
  displayName: 'Acme Media',
  status: 'active',
  archivedAt: null,
  createdAt: '2026-11-01T00:00:00Z',
  currentTerms: {
    effectiveFrom: '2026-11-01',
    commissionBps: 2000,
    monthsPerPeriod: 3,
    anchorDate: '2026-11-01',
    payoutDelayDays: 30,
    earnMode: 'first_payment',
    recurringMonths: null,
    attributionWindowDays: 30,
  },
  linkCount: 2,
  referredCustomerCount: 5,
  owedNow: [{ currencyCode: 'EUR', amountMinor: 12345 }],
};

const renderPage = () =>
  renderWithI18n(
    <SWRConfig value={{ provider: () => new Map(), dedupingInterval: 0 }}>
      <AdminPartnersPage />
    </SWRConfig>,
    { locale: 'en' },
  );

beforeEach(() => {
  H.fetch.mockReset();
  H.isPlatformAdmin = true;
  H.fetch.mockImplementation(() => Promise.resolve(json({ items: [partner] })));
});

describe('the admin Partners page', () => {
  it('lists partners with commission, counts and the amount owed in minor units formatted', async () => {
    renderPage();
    expect(screen.getByRole('heading', { level: 1, name: 'Partners' })).toBeTruthy();
    const row = await screen.findByTestId('partner-row-p1');
    expect(row.textContent).toContain('Acme Media');
    expect(row.textContent).toContain('Acme Team');
    expect(row.textContent).toContain('20%');
    expect(row.textContent).toContain('123.45');
    expect(row.querySelector('a')?.getAttribute('href')).toBe('/admin/partners/p1');
  });

  it('labels a partner whose workspace was soft-deleted as workspace removed', async () => {
    H.fetch.mockImplementation(() =>
      Promise.resolve(json({ items: [{ ...partner, workspaceRemoved: true }] })),
    );
    renderPage();
    const row = await screen.findByTestId('partner-row-p1');
    expect(row.textContent).toContain('Workspace removed');
    expect(row.textContent).not.toContain('Acme Team');
  });

  it('shows the empty state when there are no partners', async () => {
    H.fetch.mockImplementation(() => Promise.resolve(json({ items: [] })));
    renderPage();
    expect(await screen.findByText('No partners yet')).toBeTruthy();
  });

  it('requests nothing for a user who is not a platform admin', () => {
    H.isPlatformAdmin = false;
    renderPage();
    expect(screen.getByTestId('partners-admin-only')).toBeTruthy();
    expect(H.fetch).not.toHaveBeenCalled();
  });

  it('refuses to create without a workspace and a name, with no request sent', async () => {
    renderPage();
    await screen.findByTestId('partner-row-p1');
    fireEvent.click(screen.getByTestId('new-partner'));
    fireEvent.click(await screen.findByTestId('new-partner-submit'));
    expect((await screen.findByTestId('new-partner-error')).textContent).toBe('Check the highlighted values');
    expect(H.fetch.mock.calls.some(([, init]) => (init as RequestInit | undefined)?.method === 'POST')).toBe(false);
  });
});

describe('the admin Partners page in Italian', () => {
  it('uses the Italian heading', async () => {
    renderWithI18n(
      <SWRConfig value={{ provider: () => new Map() }}>
        <AdminPartnersPage />
      </SWRConfig>,
      { locale: 'it' },
    );
    await waitFor(() => expect(screen.getByRole('heading', { level: 1, name: 'Partner' })).toBeTruthy());
    expect(await screen.findByText('Da pagare ora')).toBeTruthy();
  });
});
