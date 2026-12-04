// @vitest-environment jsdom
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';

vi.mock('@/lib/api/team-steering', () => ({
  listTeamMessages: vi.fn(),
  postTeamMessage: vi.fn(), pauseTeam: vi.fn(), finishTeam: vi.fn(), extendTeam: vi.fn(), getTeamExtensionQuote: vi.fn(),
}));

import { listTeamMessages } from '@/lib/api/team-steering';
import { TeamSteeringPanel } from './TeamSteeringPanel';

beforeAll(() => {
  Object.defineProperty(window, 'matchMedia', {
    writable: true,
    value: (query: string) => ({ matches: false, media: query, addEventListener: vi.fn(), removeEventListener: vi.fn(), addListener: vi.fn(), removeListener: vi.fn(), dispatchEvent: vi.fn(), onchange: null }),
  });
  Object.defineProperty(document, 'fonts', { configurable: true, value: { addEventListener: vi.fn(), removeEventListener: vi.fn() } });
  window.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
});
afterEach(() => { cleanup(); vi.clearAllMocks(); });

const renderPanel = () => render(
  <MantineProvider>
    <TeamSteeringPanel projectId="p1" executionId="e1" running events={[]} />
  </MantineProvider>,
);

describe('TeamSteeringPanel with partial data', () => {
  it('renders when the response has no messages array', async () => {
    vi.mocked(listTeamMessages).mockResolvedValueOnce({ lastSequence: 0 } as unknown as Awaited<ReturnType<typeof listTeamMessages>>);
    renderPanel();
    await waitFor(() => expect(listTeamMessages).toHaveBeenCalled());
    expect(await screen.findByTestId('team-stop-note')).toBeTruthy();
  });

  it('renders nothing harmful when the endpoint fails', async () => {
    vi.mocked(listTeamMessages).mockRejectedValueOnce(new Error('boom'));
    const { container } = renderPanel();
    await waitFor(() => expect(listTeamMessages).toHaveBeenCalled());
    expect(container.querySelector('[data-testid="team-conversation"]')).toBeNull();
  });
});
