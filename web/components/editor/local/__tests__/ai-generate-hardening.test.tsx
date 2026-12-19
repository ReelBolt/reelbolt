/** @vitest-environment jsdom */
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import aiStatus from '@/lib/editing/local/__fixtures__/contract/ai-status.json';
import aiEstimate from '@/lib/editing/local/__fixtures__/contract/ai-estimate.json';
import aiJob from '@/lib/editing/local/__fixtures__/contract/ai-job.json';
import started from '@/lib/editing/local/__fixtures__/contract/ai-start.json';
import en from '@/messages/en/editorLocal.json';
import itCatalogue from '@/messages/it/editorLocal.json';

const running = { ...aiJob, state: 'running', fileId: null };

const mocks = vi.hoisted(() => ({
  status: vi.fn(),
  grant: vi.fn(),
  estimate: vi.fn(),
  start: vi.fn(),
  job: vi.fn(),
  cancel: vi.fn(),
}));

vi.mock('@/lib/editing/local/context', () => ({
  useCapabilityState: () => ({ state: { status: 'ready' }, retry: vi.fn() }),
  useCapability: () => ({ status: 'available' }),
}));
vi.mock('@/lib/editing/local/ai', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/lib/editing/local/ai')>()),
  fetchAiStatus: mocks.status,
  grantAiConsent: mocks.grant,
  estimateAi: mocks.estimate,
  startAi: mocks.start,
  fetchAiJob: mocks.job,
  cancelAiJob: mocks.cancel,
}));

import { AiCreateMenu } from '../AiCreateMenu';

const onCreated = vi.fn();
const ui = () => render(<MantineProvider><AiCreateMenu projectId="p1" readOnly={false} onCreated={onCreated} /></MantineProvider>);
const open = async (kind: 'voice' | 'video') => {
  fireEvent.click(screen.getByTestId('media-create'));
  fireEvent.click(await screen.findByTestId(`media-create-${kind}`));
  await screen.findByTestId(`ai-dialog-${kind}`);
};
const tick = (ms = 50) => new Promise((resolve) => setTimeout(resolve, ms));
const toAccepted = async () => {
  await open('voice');
  fireEvent.change(screen.getByTestId('ai-input'), { target: { value: 'Hi' } });
  fireEvent.click(screen.getByTestId('ai-estimate-button'));
  await screen.findByTestId('ai-estimate');
  fireEvent.click(screen.getByTestId('ai-accept'));
};

beforeEach(() => {
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
  (globalThis as { ResizeObserver?: unknown }).ResizeObserver ??= class {
    observe() {}
    unobserve() {}
    disconnect() {}
  };
  mocks.status.mockImplementation(async () => ({ ...aiStatus, consent: true }));
  mocks.estimate.mockResolvedValue(aiEstimate);
  mocks.start.mockResolvedValue(started);
  mocks.job.mockResolvedValue(running);
  mocks.cancel.mockReset();
  mocks.cancel.mockResolvedValue({ state: 'cancelled' });
  onCreated.mockClear();
});
afterEach(cleanup);


describe('a running job survives hiding the dialog', () => {
  it('labels the button Hide and keeps the job running when it is pressed', async () => {
    ui();
    await toAccepted();
    fireEvent.click(screen.getByTestId('ai-start'));
    await screen.findByTestId('ai-progress');
    expect(screen.getByTestId('ai-close').textContent).toBe(en.ai.hide);
    expect(itCatalogue.ai.hide).toBeTruthy();
    fireEvent.click(screen.getByTestId('ai-close'));
    await tick();
    expect(mocks.cancel).not.toHaveBeenCalled();
    await waitFor(() => expect(screen.queryByTestId('ai-progress')).toBeNull());
  });

  it('adds the result to the pool when the hidden job finishes', async () => {
    mocks.job.mockResolvedValueOnce(running).mockResolvedValue(aiJob);
    ui();
    await toAccepted();
    fireEvent.click(screen.getByTestId('ai-start'));
    await screen.findByTestId('ai-progress');
    fireEvent.click(screen.getByTestId('ai-close'));
    await waitFor(() => expect(onCreated).toHaveBeenCalledTimes(1), { timeout: 4000 });
    expect(mocks.cancel).not.toHaveBeenCalled();
  });

  it('still cancels the job when the editor unmounts', async () => {
    const view = ui();
    await toAccepted();
    fireEvent.click(screen.getByTestId('ai-start'));
    await screen.findByTestId('ai-progress');
    fireEvent.click(screen.getByTestId('ai-close'));
    view.unmount();
    await tick();
    expect(mocks.cancel).toHaveBeenCalledTimes(1);
  });
});

describe('a poll that fails is retried before giving up', () => {
  it('recovers when a later poll succeeds', async () => {
    mocks.job.mockRejectedValueOnce(new Error('net')).mockResolvedValue(aiJob);
    ui();
    await toAccepted();
    fireEvent.click(screen.getByTestId('ai-start'));
    await screen.findByTestId('ai-done', undefined, { timeout: 4000 });
    expect(mocks.cancel).not.toHaveBeenCalled();
  });

  it('cancels the job and fails after repeated poll failures', async () => {
    mocks.job.mockRejectedValue(new Error('net'));
    ui();
    await toAccepted();
    fireEvent.click(screen.getByTestId('ai-start'));
    const message = await screen.findByTestId('ai-message', undefined, { timeout: 5000 });
    expect(message.textContent).toBe(en.ai.requestFailed);
    expect(mocks.cancel).toHaveBeenCalledWith('p1', started.jobId);
    expect(mocks.job.mock.calls.length).toBeGreaterThan(1);
  });
});

describe('engine English never reaches the user', () => {
  it('shows the catalogue text for a failed job that also carries an English message', async () => {
    mocks.job.mockResolvedValue({ ...aiJob, state: 'failed', errorCode: 'ai_timed_out', message: 'Engine says: timed out', fileId: null });
    ui();
    await toAccepted();
    fireEvent.click(screen.getByTestId('ai-start'));
    expect((await screen.findByTestId('ai-message')).textContent).toBe(en.ai.jobError.ai_timed_out);
  });

  it('shows the catalogue text for an unavailable feature', async () => {
    mocks.status.mockImplementation(async () => ({ ...aiStatus, available: false, reason: 'Engine says: nothing set up' }));
    ui();
    await open('voice');
    expect((await screen.findByTestId('ai-unavailable')).textContent).toBe(en.ai.refusal.ai_not_configured);
  });
});

describe('leaving while a job runs checks its outcome once', () => {
  it('adds the result instead of cancelling when the job already finished', async () => {
    mocks.job.mockResolvedValueOnce(running).mockResolvedValue(aiJob);
    const view = ui();
    await toAccepted();
    fireEvent.click(screen.getByTestId('ai-start'));
    await screen.findByTestId('ai-progress');
    view.unmount();
    await waitFor(() => expect(onCreated).toHaveBeenCalledTimes(1));
    expect(mocks.cancel).not.toHaveBeenCalled();
  });
});

describe('a hidden running job can be brought back', () => {
  const hideRunning = async () => {
    ui();
    await toAccepted();
    fireEvent.click(screen.getByTestId('ai-start'));
    await screen.findByTestId('ai-progress');
    fireEvent.click(screen.getByTestId('ai-close'));
    await waitFor(() => expect(screen.queryByTestId('ai-progress')).toBeNull());
  };

  it('shows a background hint and the running dialog when the same kind is picked again', async () => {
    await hideRunning();
    expect(screen.getByTestId('media-create-background').textContent).toBe(en.ai.runningInBackground);
    fireEvent.click(screen.getByTestId('media-create'));
    fireEvent.click(await screen.findByTestId('media-create-voice'));
    await screen.findByTestId('ai-progress');
    expect(mocks.cancel).not.toHaveBeenCalled();
  });

  it('shows the running dialog when another kind is picked', async () => {
    await hideRunning();
    fireEvent.click(screen.getByTestId('media-create'));
    fireEvent.click(await screen.findByTestId('media-create-video'));
    await screen.findByTestId('ai-progress');
  });
});
