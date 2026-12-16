/** @vitest-environment jsdom */
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import aiStatusVideo from '@/lib/editing/local/__fixtures__/contract/ai-status-video.json';
import aiStatus from '@/lib/editing/local/__fixtures__/contract/ai-status.json';
import aiEstimate from '@/lib/editing/local/__fixtures__/contract/ai-estimate.json';
import aiJob from '@/lib/editing/local/__fixtures__/contract/ai-job.json';
import started from '@/lib/editing/local/__fixtures__/contract/ai-start.json';
import en from '@/messages/en/editorLocal.json';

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

describe('T-314 cancel happens exactly once', () => {
  it('cancels once when the dialog closes while start is in flight', async () => {
    let resolveStart: (value: { jobId: string }) => void = () => undefined;
    mocks.start.mockReturnValue(new Promise((resolve) => { resolveStart = resolve; }));
    ui();
    await toAccepted();
    fireEvent.click(screen.getByTestId('ai-start'));
    await waitFor(() => expect(mocks.start).toHaveBeenCalled());
    fireEvent.click(screen.getByTestId('ai-close'));
    expect(mocks.cancel).not.toHaveBeenCalled();
    resolveStart(started);
    await tick();
    expect(mocks.cancel).toHaveBeenCalledTimes(1);
    expect(mocks.cancel).toHaveBeenCalledWith('p1', started.jobId);
    expect(mocks.job).not.toHaveBeenCalled();
  });

  it('cancels once when the dialog closes while the job runs and then unmounts', async () => {
    const view = ui();
    await toAccepted();
    fireEvent.click(screen.getByTestId('ai-start'));
    await screen.findByTestId('ai-progress');
    fireEvent.click(screen.getByTestId('ai-close'));
    view.unmount();
    await tick();
    expect(mocks.cancel).toHaveBeenCalledTimes(1);
  });

  it('cancels once when the editor unmounts while start is in flight', async () => {
    let resolveStart: (value: { jobId: string }) => void = () => undefined;
    mocks.start.mockReturnValue(new Promise((resolve) => { resolveStart = resolve; }));
    const view = ui();
    await toAccepted();
    fireEvent.click(screen.getByTestId('ai-start'));
    await waitFor(() => expect(mocks.start).toHaveBeenCalled());
    view.unmount();
    resolveStart(started);
    await tick();
    expect(mocks.cancel).toHaveBeenCalledTimes(1);
  });

  it('does not cancel a job that already finished when the dialog closes', async () => {
    mocks.job.mockResolvedValue(aiJob);
    ui();
    await toAccepted();
    fireEvent.click(screen.getByTestId('ai-start'));
    await screen.findByTestId('ai-done');
    fireEvent.click(screen.getByTestId('ai-close'));
    await tick();
    expect(mocks.cancel).not.toHaveBeenCalled();
    expect(onCreated).toHaveBeenCalledTimes(1);
  });
});

describe('T-314 a failed job never reads as stopped', () => {
  it('shows the generic failure for a failed job with no code and no message', async () => {
    mocks.job.mockResolvedValue({ ...aiJob, state: 'failed', errorCode: null, message: null, fileId: null });
    ui();
    await toAccepted();
    fireEvent.click(screen.getByTestId('ai-start'));
    expect((await screen.findByTestId('ai-message')).textContent).toBe(en.ai.jobFailed);
  });

  it('shows the plain sentence for ai_output_too_large and not the raw code', async () => {
    mocks.job.mockResolvedValue({ ...aiJob, state: 'failed', errorCode: 'ai_output_too_large', message: null, fileId: null });
    ui();
    await toAccepted();
    fireEvent.click(screen.getByTestId('ai-start'));
    const text = (await screen.findByTestId('ai-message')).textContent ?? '';
    expect(text).toBe(en.ai.jobError.ai_output_too_large);
    expect(text).not.toContain('ai_output_too_large');
  });
});

describe('T-314 unknown size lists', () => {
  it('names the unknown sizes when only the aspect-ratio list is null', async () => {
    mocks.status.mockImplementation(async () => ({ ...aiStatusVideo, consent: true, resolutions: ['720p'], aspectRatios: null }));
    ui();
    await open('video');
    await waitFor(() => expect((screen.getByTestId('ai-aspect') as HTMLInputElement).value).toBe(''));
    expect(screen.queryByTestId('ai-resolutions-unknown')).not.toBeNull();
  });
});
