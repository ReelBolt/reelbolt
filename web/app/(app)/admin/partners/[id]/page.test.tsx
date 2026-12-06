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
vi.mock('next/navigation', () => ({ useParams: () => ({ id: 'p1' }) }));

import AdminPartnerPage from './page';

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const terms = {
  effectiveFrom: '2026-11-01',
  commissionBps: 2000,
  monthsPerPeriod: 3,
  anchorDate: '2026-11-01',
  payoutDelayDays: 30,
  earnMode: 'first_payment',
  recurringMonths: null,
  attributionWindowDays: 30,
};

const routes: Record<string, unknown> = {
  '/partners/p1/terms': [terms],
  '/partners/p1/links': [
    { id: 'l1', code: 'acme', placement: 'blog', destinationPath: '/', persona: null, createdAt: '2026-10-01T00:00:00Z', archivedAt: null, shortPath: '/r/acme', longPath: '/r/acme/blog', clicks: 10, signups: 3, payingCustomers: 1 },
  ],
  '/partners/p1/periods/2026-10-01/entries': {
    items: [
      { id: 'e1', customerLabel: 'Customer 1', kind: 'commission', state: 'held', holdReason: 'TAX_UNKNOWN', currencyCode: 'EUR', baseMinor: 5000, commissionBps: 2000, amountMinor: 1000, provider: 'stripe', sourceKind: 'invoice', occurredAt: '2026-10-05T00:00:00Z', countedAt: '2026-10-05T00:00:00Z' },
    ],
    nextCursor: null,
  },
  '/partners/p1/periods': [
    {
      start: '2026-10-01',
      end: '2027-01-01',
      state: 'closed',
      dueDate: '2027-01-31',
      currencies: [
        { currencyCode: 'EUR', totalMinor: 1000, carryInMinor: 0, payableMinor: 1000, carryOutMinor: 0, entryCount: 1, totalDigest: 'abc123', payout: null },
      ],
    },
  ],
  '/partners/p1': {
    id: 'p1', organizationId: 'o1', organizationName: 'Acme Team', workspaceRemoved: false, kind: 'affiliate', displayName: 'Acme Media', status: 'active', archivedAt: null,
    createdAt: '2026-11-01T00:00:00Z', currentTerms: terms, linkCount: 1, referredCustomerCount: 1, owedNow: [],
  },
};

const callsTo = (method: string) =>
  H.fetch.mock.calls.filter(([, init]) => (init as RequestInit | undefined)?.method === method);

beforeEach(() => {
  H.fetch.mockReset();
  H.isPlatformAdmin = true;
  H.fetch.mockImplementation((url: string, init?: RequestInit) => {
    const path = url.replace('/api/v1/affiliates/admin', '').split('?')[0];
    if (init?.method === 'POST') return Promise.resolve(json({}));
    return Promise.resolve(path in routes ? json(routes[path]) : json({}, 404));
  });
});

const renderPage = () =>
  renderWithI18n(
    <SWRConfig value={{ provider: () => new Map(), dedupingInterval: 0 }}>
      <AdminPartnerPage />
    </SWRConfig>,
    { locale: 'en' },
  );

describe('the admin partner page', () => {
  it('shows terms history, links and periods', async () => {
    renderPage();
    expect(await screen.findByTestId('partner-detail')).toBeTruthy();
    expect((await screen.findAllByTestId('terms-row')).length).toBe(1);
    expect((await screen.findByTestId('partner-link-row')).textContent).toContain('acme');
    expect((await screen.findByTestId('period-card')).textContent).toContain('Ready to pay');
  });

  it('records a payout in minor units with the typed reference', async () => {
    renderPage();
    fireEvent.click(await screen.findByTestId('record-payout'));
    const form = await screen.findByTestId('payout-form');
    fireEvent.change(form.querySelector('input[maxlength="200"]') as HTMLInputElement, { target: { value: 'INV-7' } });
    fireEvent.click(screen.getByTestId('payout-submit'));
    await waitFor(() => expect(callsTo('POST').length).toBe(1));
    const [url, init] = callsTo('POST')[0] as [string, RequestInit];
    expect(url).toBe('/api/v1/affiliates/admin/partners/p1/periods/2026-10-01/payouts');
    expect(JSON.parse(init.body as string)).toMatchObject({ currencyCode: 'EUR', amountMinor: 1000, reference: 'INV-7', totalDigest: 'abc123' });
  });

  it('resolves a held entry with the net amount in minor units', async () => {
    renderPage();
    fireEvent.click(await screen.findByText('Show entries'));
    const input = await screen.findByLabelText('Net amount in EUR');
    fireEvent.change(input, { target: { value: '42.50' } });
    fireEvent.click(screen.getByTestId('resolve-held'));
    await waitFor(() => expect(callsTo('POST').length).toBe(1));
    const [url, init] = callsTo('POST')[0] as [string, RequestInit];
    expect(url).toBe('/api/v1/affiliates/admin/partners/p1/entries/e1/resolve');
    expect(JSON.parse(init.body as string)).toEqual({ netMinor: 4250 });
  });

  it('refuses invalid terms without a request', async () => {
    renderPage();
    fireEvent.click(await screen.findByTestId('add-terms'));
    const fields = await screen.findByTestId('terms-fields');
    fireEvent.change(fields.querySelectorAll('input')[1] as HTMLInputElement, { target: { value: '150' } });
    fireEvent.click(screen.getByTestId('terms-submit'));
    expect((await screen.findByTestId('terms-error')).textContent).toBe('Check the highlighted values');
    expect(callsTo('POST').length).toBe(0);
  });
});
