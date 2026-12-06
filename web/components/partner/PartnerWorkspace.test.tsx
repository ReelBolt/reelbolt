// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { SWRConfig } from 'swr';
import { renderWithI18n } from '@/test/i18n';

const H = vi.hoisted(() => ({ fetch: vi.fn(), orgRole: 'Owner' as string | undefined }));
vi.stubGlobal('fetch', H.fetch);
vi.stubGlobal(
  'ResizeObserver',
  class {
    observe() {}
    unobserve() {}
    disconnect() {}
  },
);
vi.mock('@/lib/hooks/use-auth', () => ({ useAuth: () => ({ user: { orgRole: H.orgRole } }) }));
vi.mock('next/link', () => ({
  default: ({ href, children }: { href: string; children: React.ReactNode }) => <a href={href}>{children}</a>,
}));

import { PartnerWorkspace } from './PartnerWorkspace';

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const overview = {
  links: 2,
  clicks: 40,
  signups: 6,
  payingCustomers: 3,
  referredCustomers: 6,
};

const renderPage = () =>
  renderWithI18n(
    <SWRConfig value={{ provider: () => new Map(), dedupingInterval: 0 }}>
      <PartnerWorkspace />
    </SWRConfig>,
    { locale: 'en' },
  );

const urls = () => H.fetch.mock.calls.map((c) => String(c[0]));

beforeEach(() => {
  H.fetch.mockReset();
  H.orgRole = 'Owner';
  H.fetch.mockImplementation(async (input: RequestInfo | URL) => {
    const url = String(input);
    if (url.endsWith('/overview')) return json(overview);
    if (url.endsWith('/links')) return json([]);
    return json([]);
  });
});

describe('partner workspace by role', () => {
  it.each(['Owner', 'Billing'])('%s sees all four tabs', async (role) => {
    H.orgRole = role;
    renderPage();
    await waitFor(() => expect(screen.getByRole('tab', { name: 'Links' })).toBeTruthy());
    for (const name of ['Customers', 'Earnings', 'Payouts']) {
      expect(screen.getByRole('tab', { name })).toBeTruthy();
    }
  });

  it('Admin sees the links tab and the counts, and no money tab exists', async () => {
    H.orgRole = 'Admin';
    renderPage();
    await waitFor(() => expect(screen.getByRole('tab', { name: 'Links' })).toBeTruthy());
    expect(screen.getByTestId('partner-counts')).toBeTruthy();
    for (const name of ['Customers', 'Earnings', 'Payouts']) {
      expect(screen.queryByRole('tab', { name })).toBeNull();
    }
    expect(urls().some((u) => /earnings|periods|customers/.test(u))).toBe(false);
  });

  it('Member sees nothing and asks nothing', async () => {
    H.orgRole = 'Member';
    renderPage();
    await Promise.resolve();
    expect(screen.queryByTestId('partner-counts')).toBeNull();
    expect(screen.queryByRole('tab')).toBeNull();
    expect(H.fetch).not.toHaveBeenCalled();
  });

  it('shows nothing when the workspace is not a partner', async () => {
    H.fetch.mockImplementation(async () => json({ message: 'Not found' }, 404));
    renderPage();
    await waitFor(() => expect(H.fetch).toHaveBeenCalled());
    expect(screen.queryByTestId('partner-counts')).toBeNull();
    expect(screen.queryByRole('tab')).toBeNull();
  });

  it('shows the customers signup month and money lists from the real shape', async () => {
    H.fetch.mockImplementation(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith('/overview')) return json(overview);
      if (url.includes('/customers')) {
        return json({
          items: [
            {
              label: 'Customer 1',
              signedUpMonth: '2026-03',
              revenue: [{ currencyCode: 'EUR', amountMinor: 5000 }],
              commission: [{ currencyCode: 'EUR', amountMinor: 1000 }],
            },
          ],
          hasMore: false,
          nextCursor: null,
        });
      }
      return json([]);
    });
    renderPage();
    fireEvent.click(await screen.findByRole('tab', { name: 'Customers' }));
    await waitFor(() => expect(screen.getByText('Customer 1')).toBeTruthy());
    expect(screen.getByText('March 2026')).toBeTruthy();
    expect(screen.getByText(/10[.,]00/)).toBeTruthy();
  });

  it('loads the next customers page with the cursor and hides the button at the end', async () => {
    const customer = (label: string) => ({ label, signedUpMonth: '2026-03', revenue: [], commission: [] });
    H.fetch.mockImplementation(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith('/overview')) return json(overview);
      if (url.includes('/customers') && url.includes('cursor=abc')) {
        return json({ items: [customer('Customer 101')], hasMore: false, nextCursor: null });
      }
      if (url.includes('/customers')) {
        return json({ items: [customer('Customer 1')], hasMore: true, nextCursor: 'abc' });
      }
      return json([]);
    });
    renderPage();
    fireEvent.click(await screen.findByRole('tab', { name: 'Customers' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Load more' }));
    await waitFor(() => expect(screen.getByText('Customer 101')).toBeTruthy());
    expect(screen.getByText('Customer 1')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull();
  });
});
