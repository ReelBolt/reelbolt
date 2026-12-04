// @vitest-environment jsdom
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { ProposalChangeSet } from '@/lib/editing/sync/api';
import { PendingChangeSets } from '../PendingChangeSets';

const changeSet = (id: string, summary: string): ProposalChangeSet => ({
  id,
  agent: 'recut',
  baseRevision: 3,
  state: 'pending',
  createdAt: '2026-11-27T10:00:00Z',
  expiresAt: '2026-12-04T10:00:00Z',
  proposal: { proposalId: 'pr', agent: 'recut', summary, rejected: [], groups: [] },
});

const view = (props: Partial<React.ComponentProps<typeof PendingChangeSets>> & Pick<React.ComponentProps<typeof PendingChangeSets>, 'list'>) =>
  render(
    <MantineProvider>
      <PendingChangeSets projectId="p" timelineId="t" readOnly={false} refreshKey={0} onReview={() => {}} {...props} />
    </MantineProvider>,
  );

beforeEach(() => {
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
});

afterEach(cleanup);

describe('PendingChangeSets', () => {
  it('lists the saved suggestions and hands the proposal to the review area', async () => {
    const onReview = vi.fn();
    view({ list: async () => [changeSet('a', 'Tighten the intro'), { ...changeSet('b', 'ignored'), state: 'accepted' }], get: async (_p, _t, id) => changeSet(id, 'Tighten the intro'), onReview });
    expect(await screen.findAllByTestId('proposal-pending-item')).toHaveLength(1);
    fireEvent.click(screen.getByTestId('proposal-pending-review'));
    await waitFor(() => expect(onReview).toHaveBeenCalledWith(expect.objectContaining({ id: 'a' })));
  });

  it('does not let a stale saved suggestion be reviewed and says why', async () => {
    const onReview = vi.fn();
    view({ list: async () => [{ ...changeSet('a', 'old'), stale: true }], onReview });
    const review = (await screen.findByTestId('proposal-pending-review')) as HTMLButtonElement;
    expect(review.disabled).toBe(true);
    expect(screen.getByTestId('proposal-pending-stale')).toBeTruthy();
    fireEvent.click(review);
    expect(onReview).not.toHaveBeenCalled();
  });

  it('reads that one set at the Review click and does not load it when it went stale since', async () => {
    const onReview = vi.fn();
    const get = vi.fn(async (_p: string, _t: string, id: string) => ({ ...changeSet(id, 'old'), stale: true }));
    const list = vi.fn()
      .mockResolvedValueOnce([changeSet('a', 'old')])
      .mockResolvedValue([{ ...changeSet('a', 'old'), stale: true }]);
    view({ list, get, onReview });
    fireEvent.click(await screen.findByTestId('proposal-pending-review'));
    await waitFor(() => expect(get).toHaveBeenCalledWith('p', 't', 'a'));
    await waitFor(() => expect(screen.getByTestId('proposal-pending-stale')).toBeTruthy());
    expect(onReview).not.toHaveBeenCalled();
  });

  it('reads the list again after an edit, so a set made stale by it can no longer be reviewed', async () => {
    const list = vi.fn()
      .mockResolvedValueOnce([changeSet('a', 'old')])
      .mockResolvedValue([{ ...changeSet('a', 'old'), stale: true }]);
    const ui = (docKey: unknown) => (
      <MantineProvider>
        <PendingChangeSets projectId="p" timelineId="t" readOnly={false} refreshKey={0} docKey={docKey} onReview={() => {}} list={list} />
      </MantineProvider>
    );
    const { rerender } = render(ui({ edit: 1 }));
    await screen.findByTestId('proposal-pending-review');
    expect((screen.getByTestId('proposal-pending-review') as HTMLButtonElement).disabled).toBe(false);
    rerender(ui({ edit: 2 }));
    await waitFor(() => expect((screen.getByTestId('proposal-pending-review') as HTMLButtonElement).disabled).toBe(true), { timeout: 3000 });
  });

  it('renders nothing when there is nothing saved, or the list cannot be read', async () => {
    const empty = view({ list: async () => [] });
    await waitFor(() => expect(empty.container.querySelector('[data-testid="proposal-pending"]')).toBeNull());
    cleanup();
    const broken = view({ list: async () => { throw new Error('offline'); } });
    await waitFor(() => expect(broken.container.querySelector('[data-testid="proposal-pending"]')).toBeNull());
  });

  it('dismiss rejects the change set on the server and drops it from the list', async () => {
    const reject = vi.fn(async (_p: string, _t: string, id: string) => ({ ...changeSet(id, 's'), state: 'rejected' as const }));
    view({ list: async () => [changeSet('a', 'one')], reject });
    fireEvent.click(await screen.findByTestId('proposal-pending-dismiss'));
    await waitFor(() => expect(screen.queryByTestId('proposal-pending-item')).toBeNull());
    expect(reject).toHaveBeenCalledWith('p', 't', 'a');
  });

  it('shows the connected assistant by name for a set staged over MCP, and "Assistant" on an old row', async () => {
    const named = { ...changeSet('n', 's'), agent: 'Claude' as unknown as ProposalChangeSet['agent'], clientLabel: 'ChatGPT' };
    const old = { ...changeSet('o', 's'), agent: 'Claude' as unknown as ProposalChangeSet['agent'] };
    view({ list: async () => [named, old] });
    const items = await screen.findAllByTestId('proposal-pending-item');
    expect(items[0].textContent ?? '').toContain('ChatGPT via MCP');
    expect(items[1].textContent ?? '').toContain('Assistant via MCP');
    expect(items[1].textContent ?? '').not.toContain('Claude');
  });

  it('labels a set an assistant staged over MCP "MCP", not "Re-cut"', async () => {
    const mcp = { ...changeSet('m', 'Staged by Claude over MCP: 2 change(s) to review.'), agent: 'Claude' as unknown as ProposalChangeSet['agent'] };
    view({ list: async () => [mcp] });
    const item = await screen.findByTestId('proposal-pending-item');
    expect(item.textContent ?? '').toMatch(/mcp/i);
    expect(item.textContent ?? '').not.toMatch(/re-cut|recut/i);
  });
});
