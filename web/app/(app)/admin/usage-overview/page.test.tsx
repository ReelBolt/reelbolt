// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ApiError } from '@/lib/api/client';

const H = vi.hoisted(() => ({
  isPlatformAdmin: true,
  overview: { data: undefined as unknown, error: undefined as unknown },
  days: [] as number[],
}));

vi.mock('@/lib/hooks/use-auth', () => ({ useAuth: () => ({ isPlatformAdmin: H.isPlatformAdmin }) }));
vi.mock('@/lib/hooks/use-admin-billing', () => ({
  useUsageOverview: (days: number) => {
    H.days.push(days);
    return H.overview;
  },
}));

import AdminUsageOverviewPage from './page';

const overview = {
  from: '2026-11-07T00:00:00Z',
  to: '2026-12-07T00:00:00Z',
  days: 30,
  platformCostUsd: 3.5,
  estimatedByoUsd: 12.25,
  organizations: [
    { organizationId: 'a', organizationName: 'Acme', platformCostUsd: 3, storageGbDays: 40, computeSeconds: 900, moderationCostUsd: 0.5, asrSeconds: 120, asrCostUsd: 0.25, estimatedByoUsd: 10 },
    { organizationId: 'b', organizationName: null, platformCostUsd: 0.5, storageGbDays: 1, computeSeconds: 10, moderationCostUsd: 0, asrSeconds: 0, asrCostUsd: 0, estimatedByoUsd: 2.25 },
  ],
};

const renderPage = () => render(<MantineProvider><AdminUsageOverviewPage /></MantineProvider>);

beforeEach(() => {
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  window.matchMedia = ((q: string) => ({
    matches: false, media: q, onchange: null, addListener() {}, removeListener() {},
    addEventListener() {}, removeEventListener() {}, dispatchEvent: () => true,
  })) as unknown as typeof matchMedia;
  H.isPlatformAdmin = true;
  H.overview = { data: overview, error: undefined };
  H.days = [];
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('Admin usage overview', () => {
  it('shows the platform cost, the estimated own-provider spend and one row per workspace', () => {
    renderPage();
    expect(screen.getByTestId('usage-overview-platform').textContent).toContain('$3.50');
    expect(screen.getByTestId('usage-overview-byo').textContent).toContain('$12.25');
    expect(screen.getByText('Acme')).toBeTruthy();
    expect(screen.getByText('Unnamed workspace')).toBeTruthy();
  });

  it('asks for another window when the period changes', () => {
    renderPage();
    fireEvent.click(screen.getByText('Last 90 days'));
    expect(H.days).toContain(90);
  });

  it('refuses a user who is not a platform admin', () => {
    H.isPlatformAdmin = false;
    renderPage();
    expect(screen.getByText('Platform administrators only')).toBeTruthy();
    expect(screen.queryByTestId('usage-overview-table')).toBeNull();
  });

  it('says so when the API is not serving the overview (404)', () => {
    H.overview = { data: undefined, error: new ApiError('nf', 404, [], undefined) };
    renderPage();
    expect(screen.getByText(/only served while the open beta runs/)).toBeTruthy();
  });
});
