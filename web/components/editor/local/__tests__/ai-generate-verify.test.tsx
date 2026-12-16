/** @vitest-environment jsdom */
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ApiError } from '@/lib/api/client';
import aiStatus from '@/lib/editing/local/__fixtures__/contract/ai-status.json';
import aiEstimate from '@/lib/editing/local/__fixtures__/contract/ai-estimate.json';
import aiJob from '@/lib/editing/local/__fixtures__/contract/ai-job.json';
import started from '@/lib/editing/local/__fixtures__/contract/ai-start.json';
import en from '@/messages/en/editorLocal.json';

const voiceStatus = { ...aiStatus };
const videoStatus = { ...aiStatus, mode: 'cloud', cloud: true, providerHost: null, capUsd: null };
const voiceEstimate = aiEstimate;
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
const typeText = (value: string) => fireEvent.change(screen.getByTestId('ai-input'), { target: { value } });
const inputReady = () => waitFor(() => expect((screen.getByTestId('ai-input') as HTMLTextAreaElement).disabled).toBe(false));
const estimateAndAccept = async (value: string) => {
  await inputReady();
  typeText(value);
  fireEvent.click(screen.getByTestId('ai-estimate-button'));
  fireEvent.click(await screen.findByTestId('ai-accept'));
};
const startRunning = async () => {
  await open('voice');
  await estimateAndAccept('Hello');
  fireEvent.click(screen.getByTestId('ai-start'));
  await screen.findByTestId('ai-progress');
};
const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

beforeEach(() => {
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
  (globalThis as { ResizeObserver?: unknown }).ResizeObserver ??= class {
    observe() {}
    unobserve() {}
    disconnect() {}
  };
  mocks.status.mockReset().mockImplementation(async (_p: string, cap: string) => ({ ...(cap === 'voice' ? voiceStatus : videoStatus), consent: true }));
  mocks.grant.mockReset().mockImplementation(async () => ({ ...voiceStatus, consent: true }));
  mocks.estimate.mockReset().mockResolvedValue(voiceEstimate);
  mocks.start.mockReset().mockResolvedValue(started);
  mocks.job.mockReset().mockResolvedValue(running);
  mocks.cancel.mockReset().mockResolvedValue({ state: 'cancelled' });
  onCreated.mockClear();
});
afterEach(cleanup);

describe('the estimate gate', () => {
  it('locks the inputs once estimated and makes Change drop the estimate before a fresh one is accepted', async () => {
    ui();
    await open('voice');
    await estimateAndAccept('First text');
    expect((screen.getByTestId('ai-input') as HTMLTextAreaElement).disabled).toBe(true);
    fireEvent.click(screen.getByTestId('ai-edit'));
    expect(screen.queryByTestId('ai-estimate')).toBeNull();
    expect(screen.queryByTestId('ai-start')).toBeNull();
    typeText('Second text');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate');
    expect((screen.getByTestId('ai-start') as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    await waitFor(() => expect(mocks.start).toHaveBeenCalledWith('p1', 'voice', { text: 'Second text' }, { kind: 'provider-usd', high: 0.08 }));
    expect(mocks.estimate).toHaveBeenLastCalledWith('p1', 'voice', { text: 'Second text' });
    expect(mocks.start).toHaveBeenCalledTimes(1);
  });

  it('shows a named refusal when the estimate itself is refused and offers no start', async () => {
    mocks.estimate.mockRejectedValue(new ApiError('raw', 409, [], { code: 'ai_spend_cap_exceeded', message: 'raw' }));
    ui();
    await open('voice');
    await inputReady();
    typeText('Hi');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    expect((await screen.findByTestId('ai-message')).textContent).toBe(en.ai.refusal.ai_spend_cap_exceeded);
    expect(screen.queryByTestId('ai-start')).toBeNull();
    expect(mocks.start).not.toHaveBeenCalled();
  });
});

describe('consent', () => {
  it('does not PUT consent or start when the consent dialog is dismissed', async () => {
    mocks.status.mockImplementation(async () => ({ ...voiceStatus }));
    ui();
    await open('voice');
    fireEvent.change(screen.getByTestId('ai-input'), { target: { value: 'Hello' } });
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-consent-dialog');
    expect((screen.getByTestId('ai-consent-confirm') as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByTestId('ai-consent-cancel'));
    await waitFor(() => expect(screen.queryByTestId('ai-consent-dialog')).toBeNull());
    expect(mocks.grant).not.toHaveBeenCalled();
    expect(mocks.estimate).not.toHaveBeenCalled();
    expect(mocks.start).not.toHaveBeenCalled();
  });

  it('reopens the consent step when start is refused with ai_consent_required, and starts after a new grant', async () => {
    mocks.start
      .mockRejectedValueOnce(new ApiError('raw', 409, [], { code: 'ai_consent_required', message: 'raw' }))
      .mockResolvedValueOnce(started);
    ui();
    await open('voice');
    await estimateAndAccept('Hello');
    fireEvent.click(screen.getByTestId('ai-start'));
    await screen.findByTestId('ai-consent-dialog');
    expect(screen.getByTestId('ai-message').textContent).toBe(en.ai.refusal.ai_consent_required);
    fireEvent.click(screen.getByTestId('ai-consent-check'));
    fireEvent.click(screen.getByTestId('ai-consent-confirm'));
    await screen.findByTestId('ai-progress');
    expect(mocks.grant).toHaveBeenCalledTimes(1);
    expect(mocks.start).toHaveBeenCalledTimes(2);
  });
});

describe('an engine that reports the feature unavailable', () => {
  it('explains the reason and never calls estimate or start when the mode is off', async () => {
    mocks.status.mockImplementation(async () => ({ mode: 'off', available: false, reason: 'Voice is turned off in Settings > Voice and video.', consent: false, capUsd: null }));
    ui();
    await open('voice');
    expect((await screen.findByTestId('ai-unavailable')).textContent).toBe('Voice is turned off in Settings > Voice and video.');
    expect((screen.getByTestId('ai-estimate-button') as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByTestId('ai-input') as HTMLTextAreaElement).disabled).toBe(true);
    expect(mocks.estimate).not.toHaveBeenCalled();
    expect(mocks.start).not.toHaveBeenCalled();
  });
});

describe('the job', () => {
  it('shows the failure text, not the stopped text, for a failed job that carries an engine message', async () => {
    mocks.job.mockResolvedValue({ state: 'failed', errorCode: 'provider_error', message: 'The provider timed out.' });
    ui();
    await open('voice');
    await estimateAndAccept('Hello');
    fireEvent.click(screen.getByTestId('ai-start'));
    const shown = (await screen.findByTestId('ai-message')).textContent;
    expect(shown).not.toBe(en.ai.cancelled);
    expect(shown).not.toContain('provider_error');
  });

  it('shows the named text when a failed job carries a refusal errorCode', async () => {
    mocks.job.mockResolvedValue({ state: 'failed', errorCode: 'INSUFFICIENT_CREDITS', message: 'raw' });
    ui();
    await open('voice');
    await estimateAndAccept('Hello');
    fireEvent.click(screen.getByTestId('ai-start'));
    expect((await screen.findByTestId('ai-message')).textContent).toBe(en.ai.refusal.INSUFFICIENT_CREDITS);
    expect(onCreated).not.toHaveBeenCalled();
  });

  it('stops on Stop: calls cancel, polls to the cancelled state and stops polling', async () => {
    ui();
    await startRunning();
    mocks.job.mockResolvedValue({ state: 'cancelled' });
    fireEvent.click(screen.getByTestId('ai-cancel-job'));
    await waitFor(() => expect(mocks.cancel).toHaveBeenCalledWith('p1', started.jobId));
    expect((await screen.findByTestId('ai-message', undefined, { timeout: 4000 })).textContent).toBe(en.ai.cancelled);
    const calls = mocks.job.mock.calls.length;
    await sleep(1800);
    expect(mocks.job.mock.calls.length).toBe(calls);
    expect(onCreated).not.toHaveBeenCalled();
  });

  it('stops polling when the dialog unmounts', async () => {
    const view = ui();
    await startRunning();
    await waitFor(() => expect(mocks.job).toHaveBeenCalled());
    view.unmount();
    const calls = mocks.job.mock.calls.length;
    await sleep(1800);
    expect(mocks.job.mock.calls.length).toBe(calls);
  });
});

describe('accessibility', () => {
  it('labels the dialog with its title', async () => {
    ui();
    await open('video');
    expect(await screen.findByRole('dialog', { name: en.ai.videoTitle })).toBeTruthy();
  });
});

describe('the done message', () => {
  const ownKeyVideo = { ...voiceStatus, consent: true, resolutions: ['480p', '720p'], aspectRatios: ['16:9'] };
  const cloudVoice = { ...videoStatus, consent: true };
  const creditsEstimate = { estimate: { kind: 'credits', low: 2, high: 3, balanceCredits: 100 }, affordable: true };

  it.each([
    ['video', 'own key', ownKeyVideo, voiceEstimate],
    ['voice', 'cloud', cloudVoice, creditsEstimate],
  ] as const)('stays for %s on %s until the user closes', async (kind, _mode, status, estimate) => {
    mocks.status.mockImplementation(async () => ({ ...status }));
    mocks.estimate.mockResolvedValue(estimate);
    mocks.job.mockResolvedValue(aiJob);
    ui();
    await open(kind);
    await estimateAndAccept('Hello');
    fireEvent.click(screen.getByTestId('ai-start'));
    expect((await screen.findByTestId('ai-done')).textContent).toBe(en.ai.done);
    await sleep(1700);
    expect(screen.getByTestId('ai-done')).toBeTruthy();
    expect(onCreated).not.toHaveBeenCalled();
    fireEvent.click(screen.getByTestId('ai-close'));
    await waitFor(() => expect(screen.queryByTestId(`ai-dialog-${kind}`)).toBeNull());
    expect(onCreated).toHaveBeenCalledTimes(1);
  });
});

describe('an estimate with no figures and no code', () => {
  it('does not crash, names why and offers no start when it is not affordable', async () => {
    mocks.estimate.mockResolvedValue({ estimate: null, affordable: false });
    ui();
    await open('voice');
    await inputReady();
    typeText('Hello');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await waitFor(() => expect(screen.getByTestId('ai-start')).toBeTruthy());
    expect(screen.queryByTestId('ai-estimate')).toBeNull();
    expect(screen.queryByTestId('ai-accept')).toBeNull();
    expect((screen.getByTestId('ai-start') as HTMLButtonElement).disabled).toBe(true);
    expect(screen.getByTestId('ai-message').textContent).toBe(en.ai.notAffordable);
    expect(mocks.start).not.toHaveBeenCalled();
  });
});
