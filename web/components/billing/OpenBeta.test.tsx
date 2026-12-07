// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';

const env = vi.hoisted(() => ({
  summary: { data: undefined as unknown, error: undefined as unknown },
  replace: vi.fn(),
}));
vi.mock('@/lib/hooks/use-billing', () => ({
  useBillingSummary: () => env.summary,
  useWorkflowCostEstimate: () => ({ data: undefined, error: undefined, isLoading: false }),
}));
vi.mock('next/navigation', () => ({ useRouter: () => ({ replace: env.replace }), usePathname: () => '/' }));
vi.mock('next/link', () => ({
  default: ({ children, href, ...rest }: { children: React.ReactNode; href: string }) => <a href={href} {...rest}>{children}</a>,
}));

import { LowBalanceBanner } from './LowBalanceBanner';
import { InsufficientCreditsAlert } from './InsufficientCreditsAlert';
import { FirstVideoGrantCard } from './FirstVideoGrantCard';
import { FirstVideoGrantCallout } from './FirstVideoGrantCallout';
import { PickedPlanNotice } from './PickedPlanNotice';
import { UpgradeCallout } from './UpgradeCallout';
import { CurrentPlanCard } from './CurrentPlanCard';
import { RunCostEstimate } from './RunCostEstimate';
import { OpenBetaGate } from './OpenBetaGate';
import { OpenBetaUsage } from './OpenBetaUsage';
import { pickedPlanCheckoutHref } from './subscription';
import { priceLines } from '@/components/workflow-apps/run-model';
import { estimateNotCharged, estimateVisible, isOpenBetaSummary } from '@/lib/utils/billing';
import type { BillingSummary, WorkflowCostEstimate } from '@/lib/types/billing';

const plan = { key: 'pro', name: 'Pro', kind: 'Subscription', priceMonthlyUsd: 79, minSeats: null, includedCredits: 3500, priceId: 'p', current: false };
const grant = { credits: 750, remaining: 600, expiresAt: '2027-03-04T12:00:00Z' };

const summary = (over: Partial<BillingSummary> = {}): BillingSummary => ({
  billingProvider: null,
  paddle: null,
  canManageBilling: true,
  subscription: null,
  credits: { balance: 10, reserved: 0, available: 10 },
  topUp: { available: true, packs: [500] },
  plans: [plan],
  firstVideoGrant: grant,
  entitlements: { maxOutputHeight: 720, unlocks: [{ feature: 'video_generation', planKey: 'pro', planName: 'Pro' }] },
  ...over,
} as BillingSummary);

const setSummary = (data: BillingSummary | undefined) => { env.summary = { data, error: undefined }; };
const mount = (ui: React.ReactElement) => render(<MantineProvider>{ui}</MantineProvider>);

const estimate = (over: Partial<WorkflowCostEstimate> = {}): WorkflowCostEstimate => ({
  billingEnabled: false,
  charged: false,
  note: 'Estimated at provider list prices.',
  hasHistory: true,
  lowCredits: 30,
  highCredits: 52,
  typicalCredits: 40,
  requiredCredits: 52,
  balanceCredits: null,
  affordable: true,
  steps: [],
  ...over,
});

beforeEach(() => {
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  window.matchMedia = ((q: string) => ({
    matches: false, media: q, onchange: null, addListener() {}, removeListener() {},
    addEventListener() {}, removeEventListener() {}, dispatchEvent: () => true,
  })) as unknown as typeof matchMedia;
});
afterEach(() => { cleanup(); env.replace.mockReset(); vi.unstubAllGlobals(); });

describe('open beta: plan and credit surfaces are hidden', () => {
  const beta = () => setSummary(summary({ mode: 'openBeta', charged: 0 }));

  it('LowBalanceBanner', () => {
    beta();
    mount(<LowBalanceBanner />);
    expect(screen.queryByTestId('low-balance-banner')).toBeNull();
  });

  it('InsufficientCreditsAlert', () => {
    beta();
    mount(<InsufficientCreditsAlert data={{ required: 12, balance: 5, shortfall: 7, low: null, high: null, hasHistory: true, message: null }} onDismiss={() => {}} />);
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.queryByText(/credits/i)).toBeNull();
  });

  it('FirstVideoGrantCard and FirstVideoGrantCallout', () => {
    beta();
    mount(<><FirstVideoGrantCard grant={grant} /><FirstVideoGrantCallout /></>);
    expect(screen.queryByTestId('first-video-grant-card')).toBeNull();
    expect(screen.queryByTestId('first-video-grant-callout')).toBeNull();
    expect(screen.queryByText(/first video/i)).toBeNull();
  });

  it('PickedPlanNotice hides itself and forgets the plan', async () => {
    beta();
    const onForget = vi.fn();
    mount(<PickedPlanNotice planKey="pro" onForget={onForget} />);
    expect(screen.queryByTestId('picked-plan-notice')).toBeNull();
    await waitFor(() => expect(onForget).toHaveBeenCalled());
  });

  it('UpgradeCallout', () => {
    beta();
    mount(<UpgradeCallout feature="video_generation" />);
    expect(screen.queryByTestId('upgrade-callout')).toBeNull();
  });

  it('CurrentPlanCard', () => {
    beta();
    const noop = vi.fn();
    mount(
      <CurrentPlanCard
        summary={summary({ mode: 'openBeta' })}
        currentPerSeat={null}
        livePaidPlan={false}
        canManage
        pending={null}
        onOpenPortal={noop}
        onCancel={noop}
        onResume={noop}
        onKeepCurrent={noop}
        onChangeSeats={noop}
      />,
    );
    expect(screen.queryByTestId('current-plan-card')).toBeNull();
  });

  it('the dashboard never sends a picked plan to a checkout', () => {
    expect(pickedPlanCheckoutHref('pro', summary({ mode: 'openBeta' }), true)).toBeNull();
    expect(pickedPlanCheckoutHref('pro', summary(), true)).toContain('/settings/billing?plan=pro');
  });
});

describe('mode absent or other: the surfaces are unchanged', () => {
  it('UpgradeCallout still shows without a mode', () => {
    setSummary(summary());
    mount(<UpgradeCallout feature="video_generation" />);
    expect(screen.getByTestId('upgrade-callout')).toBeTruthy();
  });

  it('FirstVideoGrantCallout still shows without a mode', () => {
    setSummary(summary());
    mount(<FirstVideoGrantCallout />);
    expect(screen.getByTestId('first-video-grant-callout')).toBeTruthy();
  });

  it('another mode is not the open beta', () => {
    expect(isOpenBetaSummary(summary({ mode: 'other' }))).toBe(false);
    expect(isOpenBetaSummary(summary())).toBe(false);
    expect(isOpenBetaSummary(undefined)).toBe(false);
  });
});

describe('OpenBetaGate', () => {
  it('sends the visitor to Settings > Usage and renders nothing in the open beta', async () => {
    setSummary(summary({ mode: 'openBeta' }));
    mount(<OpenBetaGate><div data-testid="plan-page" /></OpenBetaGate>);
    expect(screen.queryByTestId('plan-page')).toBeNull();
    await waitFor(() => expect(env.replace).toHaveBeenCalledWith('/settings/usage'));
  });

  it('renders the page and redirects nowhere otherwise', () => {
    setSummary(summary());
    mount(<OpenBetaGate><div data-testid="plan-page" /></OpenBetaGate>);
    expect(screen.getByTestId('plan-page')).toBeTruthy();
    expect(env.replace).not.toHaveBeenCalled();
  });
});

describe('the run estimate reads Charged, not BillingEnabled', () => {
  it('says "not charged" and omits the balance and top-up chrome', () => {
    mount(<RunCostEstimate estimate={estimate()} />);
    expect(screen.getByTestId('run-cost-estimate')).toBeTruthy();
    expect(screen.getByText(/not charged/i)).toBeTruthy();
    expect(screen.getByTestId('run-cost-not-charged').textContent).toMatch(/ReelBolt charges nothing/);
    expect(screen.queryByText(/top up/i)).toBeNull();
    expect(screen.queryByText(/enough credits/i)).toBeNull();
  });

  it('shows nothing for a self-host estimate that says neither', () => {
    mount(<RunCostEstimate estimate={estimate({ charged: undefined, note: null })} />);
    expect(screen.queryByTestId('run-cost-estimate')).toBeNull();
  });

  it('still shows a charged estimate as it always did', () => {
    mount(<RunCostEstimate estimate={estimate({ billingEnabled: true, charged: undefined, note: null, balanceCredits: 100 })} />);
    expect(screen.getByTestId('run-cost-estimate')).toBeTruthy();
    expect(screen.queryByTestId('run-cost-not-charged')).toBeNull();
  });

  it('helpers agree', () => {
    expect(estimateVisible(estimate())).toBe(true);
    expect(estimateNotCharged(estimate())).toBe(true);
    expect(estimateVisible({ billingEnabled: false })).toBe(false);
    expect(estimateNotCharged({ billingEnabled: true })).toBe(false);
  });

  it('the app run bar labels the price as not charged', () => {
    const lines = priceLines(estimate(), (n) => String(n), 'Some credits');
    expect(JSON.stringify(lines.label)).toContain('aboutNotCharged');
    expect(JSON.stringify(priceLines({ ...estimate(), charged: undefined }, (n) => String(n), null).label)).toContain('apps.run.price.run');
  });
});

describe('OpenBetaUsage', () => {
  const meter = summary({
    mode: 'openBeta',
    charged: 0,
    estimated: { usd: 1.25, credits: 62.5 },
    byProvider: [
      { key: 'Chat', usd: 1.25, credits: 62.5, events: 10, unpriced: 0 },
      { key: 'Transcription', usd: 0, credits: 0, events: 3, unpriced: 3 },
    ],
    byFeature: [{ key: 'Workflow', usd: 1.25, credits: 62.5, events: 13, unpriced: 3 }],
    byDay: [{ key: '2026-12-01', usd: 1.25, credits: 62.5, events: 13, unpriced: 3 }],
    unpriced: { events: 3, total: 13 },
  });

  it('shows the estimate, that nothing is charged, and "no list price known" for an unpriced provider', () => {
    mount(<OpenBetaUsage summary={meter} />);
    expect(screen.getByTestId('open-beta-estimated').textContent).toContain('$1.25');
    expect(screen.getByTestId('open-beta-charged').textContent).toContain('$0.00');
    expect(screen.getByTestId('open-beta-charged').textContent).toMatch(/Nothing/);
    expect(screen.getByTestId('open-beta-provider').textContent).toContain('no list price known');
    expect(screen.getByTestId('open-beta-unpriced').textContent).toMatch(/3 of 13 calls/);
    expect(screen.getByTestId('open-beta-day').textContent).toContain('2026-12-01');
  });

  it('copes with a summary that carries no meter yet', () => {
    mount(<OpenBetaUsage summary={summary({ mode: 'openBeta' })} />);
    expect(screen.getByTestId('open-beta-estimated').textContent).toContain('$0.00');
    expect(screen.queryByTestId('open-beta-unpriced')).toBeNull();
  });
});
