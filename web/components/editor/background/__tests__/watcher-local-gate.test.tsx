// @vitest-environment jsdom
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, waitFor } from '@testing-library/react';
import { resetResultsStores } from '@/lib/editing/background/results-store';
import { useBackgroundResultWatcher } from '../useBackgroundResultWatcher';
import { makeStore } from './helpers';

const mocks = vi.hoisted(() => ({ pending: vi.fn(), objects: { status: 'available' } as { status: string; reason?: string } }));

vi.mock('@/lib/editing/background/object-effect', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/lib/editing/background/object-effect')>()),
  fetchPendingServerResults: mocks.pending,
}));
vi.mock('@/lib/editing/local/context', () => ({
  useCapability: () => mocks.objects,
}));

function Mount() {
  useBackgroundResultWatcher({ store: makeStore(), projectId: 'p', timelineId: 't' });
  return null;
}

beforeEach(() => {
  window.localStorage.clear();
  resetResultsStores();
  mocks.pending.mockReset().mockResolvedValue(null);
  mocks.objects = { status: 'available' };
});
afterEach(cleanup);

describe('adopting assistant results in the local editor', () => {
  it('asks the server when the objects capability is available', async () => {
    render(<Mount />);
    await waitFor(() => expect(mocks.pending).toHaveBeenCalledTimes(1));
  });

  it('never asks the server when the objects capability is unavailable', async () => {
    mocks.objects = { status: 'unavailable', reason: 'Needs ReelBolt cloud' };
    render(<Mount />);
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(mocks.pending).not.toHaveBeenCalled();
  });

  it('waits while the capabilities are still loading', async () => {
    mocks.objects = { status: 'loading' };
    render(<Mount />);
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(mocks.pending).not.toHaveBeenCalled();
  });
});
