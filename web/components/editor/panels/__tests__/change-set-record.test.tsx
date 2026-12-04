// @vitest-environment jsdom
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { doc, media, track, TRACKS } from '@/lib/editing/__tests__/fixtures';
import type { EditProposalResponse } from '@/lib/editing/sync/api';

const mocks = vi.hoisted(() => ({ reject: vi.fn(), accept: vi.fn(), list: vi.fn() }));
vi.mock('@/lib/editing/sync/api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/lib/editing/sync/api')>()),
  rejectChangeSet: mocks.reject,
  acceptChangeSet: mocks.accept,
  fetchPendingChangeSets: mocks.list,
}));

import { ProposalPanel } from '../ProposalPanel';

beforeEach(() => {
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
  (globalThis as { ResizeObserver?: unknown }).ResizeObserver ??= class {
    observe() {}
    unobserve() {}
    disconnect() {}
  };
  mocks.reject.mockReset();
  mocks.accept.mockReset();
  mocks.list.mockReset();
  mocks.list.mockResolvedValue([]);
});
afterEach(cleanup);

const answered: EditProposalResponse = { proposalId: 'p1', agent: 'recut', summary: 'Cut the talking.', groups: [], rejected: [], changeSetId: 'cs1' };
const common = { projectId: 'p', timelineId: 't', readOnly: false, inOut: { inFrame: null, outFrame: null }, onGhosts: () => {}, onApply: () => {}, estimate: async () => { throw new Error('no quote'); } };

const open = async () => {
  render(
    <MantineProvider>
      <ProposalPanel {...common} doc={doc([track(TRACKS.v1, 'video', [media('a', 0, 60)])])} onSeek={() => {}} request={async () => answered} />
    </MantineProvider>,
  );
  fireEvent.click(screen.getByTestId('proposal-ask'));
  await waitFor(() => expect(screen.getByText('Cut the talking.')).toBeTruthy());
};

describe('recording the decision on a saved change set', () => {
  it('rejects the change set when the person skips all, retrying once after a failure', async () => {
    mocks.reject.mockRejectedValueOnce(new Error('offline')).mockResolvedValueOnce({});
    await open();
    fireEvent.click(screen.getByTestId('proposal-reject'));
    await waitFor(() => expect(mocks.reject).toHaveBeenCalledTimes(2));
    expect(mocks.reject).toHaveBeenLastCalledWith('p', 't', 'cs1');
    expect(screen.queryByTestId('proposal-pending-record-failed')).toBeNull();
  });

  it('says so when the decision cannot be recorded, so a pending set is not silently left behind', async () => {
    mocks.reject.mockRejectedValue(new Error('offline'));
    await open();
    fireEvent.click(screen.getByTestId('proposal-reject'));
    expect(await screen.findByTestId('proposal-pending-record-failed')).toBeTruthy();
  });
});
