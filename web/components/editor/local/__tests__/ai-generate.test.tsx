/** @vitest-environment jsdom */
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ApiError } from '@/lib/api/client';
import estimateChanged from '@/lib/editing/local/__fixtures__/contract/ai-estimate-changed.json';
import aiStatusVideo from '@/lib/editing/local/__fixtures__/contract/ai-status-video.json';
import aiEstimateCloudRefused from '@/lib/editing/local/__fixtures__/contract/ai-estimate-cloud-refused.json';
import aiStatus from '@/lib/editing/local/__fixtures__/contract/ai-status.json';
import aiEstimate from '@/lib/editing/local/__fixtures__/contract/ai-estimate.json';
import aiEstimateRefused from '@/lib/editing/local/__fixtures__/contract/ai-estimate-refused.json';
import aiJob from '@/lib/editing/local/__fixtures__/contract/ai-job.json';
import started from '@/lib/editing/local/__fixtures__/contract/ai-start.json';
import en from '@/messages/en/editorLocal.json';

const voiceStatus = { ...aiStatus };
const videoStatus = { ...aiStatus, mode: 'cloud', cloud: true, providerHost: null, capUsd: null };
const voiceEstimate = aiEstimate;
const videoEstimate = { estimate: { kind: 'credits', low: 40, high: 60, balanceCredits: 500 }, affordable: true };
const running = { ...aiJob, state: 'running', fileId: null };
const succeeded = aiJob;

const mocks = vi.hoisted(() => ({
  local: true,
  voice: { status: 'available' } as { status: string; reason?: string },
  video: { status: 'available' } as { status: string; reason?: string },
  status: vi.fn(),
  grant: vi.fn(),
  estimate: vi.fn(),
  start: vi.fn(),
  job: vi.fn(),
  cancel: vi.fn(),
}));

vi.mock('@/lib/editing/local/context', () => ({
  useCapabilityState: () => ({ state: mocks.local ? { status: 'ready' } : null, retry: vi.fn() }),
  useCapability: (id: string) => (id === 'voice' ? mocks.voice : mocks.video),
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

beforeEach(() => {
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
  (globalThis as { ResizeObserver?: unknown }).ResizeObserver ??= class {
    observe() {}
    unobserve() {}
    disconnect() {}
  };
  mocks.local = true;
  mocks.voice = { status: 'available' };
  mocks.video = { status: 'available' };
  mocks.status.mockImplementation(async (_p: string, cap: string) => ({ ...(cap === 'voice' ? voiceStatus : videoStatus) }));
  mocks.grant.mockImplementation(async (_p: string, cap: string) => ({ ...(cap === 'voice' ? voiceStatus : videoStatus), consent: true }));
  mocks.estimate.mockImplementation(async (_p: string, cap: string) => (cap === 'voice' ? voiceEstimate : videoEstimate));
  mocks.start.mockResolvedValue(started);
  mocks.job.mockResolvedValue(succeeded);
  mocks.cancel.mockResolvedValue({ state: 'cancelled' });
  onCreated.mockClear();
});
afterEach(cleanup);

describe('the media pool create menu', () => {
  it('is absent in the hosted editor', () => {
    mocks.local = false;
    ui();
    expect(screen.queryByTestId('media-create')).toBeNull();
  });

  it('disables an entry the engine reports unavailable and shows its reason', async () => {
    mocks.voice = { status: 'unavailable', reason: 'Add a voice key' };
    ui();
    fireEvent.click(screen.getByTestId('media-create'));
    expect((await screen.findByTestId('media-create-voice')).hasAttribute('data-disabled')).toBe(true);
    expect(screen.getByTestId('media-create-voice-reason').textContent).toBe('Add a voice key');
  });

  it('keeps the reason outside the disabled entry and ties it to the entry', async () => {
    mocks.voice = { status: 'unavailable', reason: 'Add a voice key' };
    ui();
    fireEvent.click(screen.getByTestId('media-create'));
    const entry = await screen.findByTestId('media-create-voice');
    const reason = screen.getByTestId('media-create-voice-reason');
    expect(entry.contains(reason)).toBe(false);
    expect(entry.getAttribute('aria-describedby')).toBe(reason.id);
    expect(reason.id).not.toBe('');
  });

  it('says it is still checking while an entry loads', async () => {
    mocks.video = { status: 'loading' };
    ui();
    fireEvent.click(screen.getByTestId('media-create'));
    await screen.findByTestId('media-create-video');
    expect(screen.getByTestId('media-create-video-reason').textContent).toBe(en.ai.checking);
  });
});

describe('a voice-over with your own key', () => {
  it('asks for consent naming the host before any estimate, then estimates, starts and lands the result in the pool', async () => {
    ui();
    await open('voice');
    await waitFor(() => expect(screen.getByTestId('ai-destination').textContent).toContain('api.openai.com'));
    typeText('Hello there');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    expect((await screen.findByTestId('ai-consent-body')).textContent).toContain('api.openai.com');
    expect(mocks.estimate).not.toHaveBeenCalled();
    fireEvent.click(screen.getByTestId('ai-consent-check'));
    fireEvent.click(screen.getByTestId('ai-consent-confirm'));
    await waitFor(() => expect(mocks.grant).toHaveBeenCalledWith('p1', 'voice'));
    expect((await screen.findByTestId('ai-estimate-amount')).textContent).toContain('api.openai.com');
    expect(mocks.start).not.toHaveBeenCalled();
    expect((screen.getByTestId('ai-start') as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    await waitFor(() => expect(mocks.start).toHaveBeenCalledWith('p1', 'voice', { text: 'Hello there' }, { kind: 'provider-usd', high: 0.08 }));
    await screen.findByTestId('ai-done');
    expect(onCreated).not.toHaveBeenCalled();
    fireEvent.click(screen.getByTestId('ai-close'));
    expect(onCreated).toHaveBeenCalledTimes(1);
  });

  it('asks for consent again when the engine still says it is missing after a grant', async () => {
    mocks.estimate
      .mockResolvedValueOnce({ estimate: null, affordable: false, code: 'ai_consent_required', message: 'raw' })
      .mockResolvedValue(voiceEstimate);
    mocks.status.mockImplementation(async () => ({ ...voiceStatus, consent: true }));
    ui();
    await open('voice');
    typeText('Hi');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    expect(await screen.findByTestId('ai-consent-body')).toBeTruthy();
    fireEvent.click(screen.getByTestId('ai-consent-check'));
    fireEvent.click(screen.getByTestId('ai-consent-confirm'));
    await screen.findByTestId('ai-estimate');
    expect(mocks.estimate).toHaveBeenCalledTimes(2);
  });
});

describe('a generated clip on ReelBolt cloud', () => {
  it('names ReelBolt cloud in the consent and shows credits', async () => {
    mocks.job.mockResolvedValueOnce(running).mockResolvedValue(succeeded);
    ui();
    await open('video');
    typeText('A calm sea');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    expect((await screen.findByTestId('ai-consent-body')).textContent).toContain('ReelBolt cloud');
    fireEvent.click(screen.getByTestId('ai-consent-check'));
    fireEvent.click(screen.getByTestId('ai-consent-confirm'));
    expect((await screen.findByTestId('ai-estimate-amount')).textContent).toContain('credits');
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    await waitFor(() => expect(mocks.start).toHaveBeenCalledWith('p1', 'video', { prompt: 'A calm sea', durationSec: 5, resolution: '720p', aspectRatio: '16:9' }, { kind: 'credits', high: 60 }));
    expect(await screen.findByTestId('ai-progress')).toBeTruthy();
    await screen.findByTestId('ai-done', undefined, { timeout: 4000 });
  });
});

describe('the video resolutions the engine accepts', () => {
  it('offers only the listed labels and sends the first when the default is not listed', async () => {
    mocks.status.mockImplementation(async () => ({ ...videoStatus, consent: true, resolutions: ['480p'] }));
    ui();
    await open('video');
    await waitFor(() => expect((screen.getByTestId('ai-resolution') as HTMLInputElement).value).toBe('480p'));
    typeText('A calm sea');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate');
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    await waitFor(() => expect(mocks.start).toHaveBeenCalledWith('p1', 'video', expect.objectContaining({ resolution: '480p' }), expect.anything()));
  });

  it('offers the fixture labels as listed and keeps the free choice when the engine cannot know', async () => {
    mocks.status.mockImplementation(async () => ({ ...aiStatusVideo, consent: true, aspectRatios: ['9:16'] }));
    ui();
    await open('video');
    await waitFor(() => expect((screen.getByTestId('ai-aspect') as HTMLInputElement).value).toBe('9:16'));
    typeText('A calm sea');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate');
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    await waitFor(() => expect(mocks.start).toHaveBeenCalledWith('p1', 'video', expect.objectContaining({ resolution: '480p', aspectRatio: '9:16' }), expect.anything()));
  });

  it('asks for typed sizes with no preset when the lists are null', async () => {
    mocks.status.mockImplementation(async () => ({ ...aiStatusVideo, consent: true, resolutions: null, aspectRatios: null }));
    ui();
    await open('video');
    typeText('A calm sea');
    expect(screen.queryByTestId('ai-no-resolutions')).toBeNull();
    expect(screen.getByTestId('ai-resolutions-unknown').textContent).toBe(en.ai.resolutionsUnknown);
    const resolution = screen.getByTestId('ai-resolution') as HTMLInputElement;
    const aspect = screen.getByTestId('ai-aspect') as HTMLInputElement;
    expect(resolution.value).toBe('');
    expect(aspect.value).toBe('');
    expect((screen.getByTestId('ai-estimate-button') as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(resolution, { target: { value: '512p' } });
    fireEvent.change(aspect, { target: { value: '4:3' } });
    expect((screen.getByTestId('ai-estimate-button') as HTMLButtonElement).disabled).toBe(false);
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await waitFor(() => expect(mocks.estimate).toHaveBeenCalledWith('p1', 'video', expect.objectContaining({ resolution: '512p', aspectRatio: '4:3' })));
  });

  it('offers the standard list in cloud mode when the engine cannot know the lists', async () => {
    mocks.status.mockImplementation(async () => ({ ...videoStatus, consent: true, resolutions: null, aspectRatios: null }));
    ui();
    await open('video');
    typeText('A calm sea');
    expect((screen.getByTestId('ai-aspect') as HTMLInputElement).value).toBe('16:9');
    expect((screen.getByTestId('ai-resolution') as HTMLInputElement).value).toBe('720p');
    expect(screen.queryByTestId('ai-resolutions-unknown')).toBeNull();
    await waitFor(() => expect((screen.getByTestId('ai-estimate-button') as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await waitFor(() => expect(mocks.estimate).toHaveBeenCalledWith('p1', 'video', expect.objectContaining({ resolution: '720p', aspectRatio: '16:9' })));
  });

  it('refuses with a named message when the aspect list is empty', async () => {
    mocks.status.mockImplementation(async () => ({ ...aiStatusVideo, consent: true, aspectRatios: [] }));
    ui();
    await open('video');
    expect((await screen.findByTestId('ai-no-aspect-ratios')).textContent).toBe(en.ai.noAspectRatios);
    typeText('A calm sea');
    expect((screen.getByTestId('ai-estimate-button') as HTMLButtonElement).disabled).toBe(true);
  });

  it('refuses with a named message when the list is empty', async () => {
    mocks.status.mockImplementation(async () => ({ ...videoStatus, consent: true, resolutions: [] }));
    ui();
    await open('video');
    expect((await screen.findByTestId('ai-no-resolutions')).textContent).toBe(en.ai.noResolutions);
    typeText('A calm sea');
    expect((screen.getByTestId('ai-estimate-button') as HTMLButtonElement).disabled).toBe(true);
  });
});

describe('named refusals', () => {
  const cases: [string, string][] = [
    ['ai_not_configured', en.ai.refusal.ai_not_configured],
    ['ai_consent_required', en.ai.refusal.ai_consent_required],
    ['ai_not_signed_in', en.ai.refusal.ai_not_signed_in],
    ['ai_spend_cap_exceeded', en.ai.refusal.ai_spend_cap_exceeded],
    ['ai_busy', en.ai.refusal.ai_busy],
    ['ai_resolution_unsupported', en.ai.refusal.ai_resolution_unsupported],
    ['INSUFFICIENT_CREDITS', en.ai.refusal.INSUFFICIENT_CREDITS],
    ['PLAN_NOT_ENTITLED', en.ai.refusal.PLAN_NOT_ENTITLED],
  ];
  it.each(cases)('shows the localized text for %s on start', async (code, expected) => {
    mocks.status.mockImplementation(async () => ({ ...voiceStatus, consent: true }));
    mocks.start.mockRejectedValue(new ApiError('raw', 409, [], { code, message: 'raw' }));
    ui();
    await open('voice');
    typeText('Hi');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate');
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    expect((await screen.findByTestId('ai-message')).textContent).toBe(expected);
  });

  it('refuses an estimate the engine says is not affordable with the code text', async () => {
    mocks.status.mockImplementation(async () => ({ ...videoStatus, consent: true }));
    mocks.estimate.mockResolvedValue({ ...videoEstimate, affordable: false, code: 'INSUFFICIENT_CREDITS', message: 'raw' });
    ui();
    await open('video');
    typeText('A calm sea');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    expect((await screen.findByTestId('ai-message')).textContent).toBe(en.ai.refusal.INSUFFICIENT_CREDITS);
    expect(screen.queryByTestId('ai-accept')).toBeNull();
  });
});

describe('the accepted estimate', () => {
  it('sends the accepted figure with the start request', async () => {
    mocks.status.mockImplementation(async () => ({ ...voiceStatus, consent: true }));
    ui();
    await open('voice');
    typeText('Hello there');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate');
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    await waitFor(() => expect(mocks.start).toHaveBeenCalledWith('p1', 'voice', { text: 'Hello there' }, { kind: 'provider-usd', high: 0.08 }));
  });

  it('shows the new figures and asks again when the estimate changed, without starting', async () => {
    mocks.status.mockImplementation(async () => ({ ...voiceStatus, consent: true }));
    mocks.start.mockRejectedValue(new ApiError('raw', 409, [], estimateChanged));
    const dearer = { ...voiceEstimate, estimate: { ...voiceEstimate.estimate, high: 0.55 } };
    ui();
    await open('voice');
    typeText('Hello there');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate');
    mocks.estimate.mockResolvedValue(dearer);
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    expect((await screen.findByTestId('ai-message')).textContent).toBe(en.ai.refusal.ai_estimate_changed);
    await waitFor(() => expect(screen.getByTestId('ai-estimate-amount').textContent).toContain('0.55'));
    expect((screen.getByTestId('ai-accept') as HTMLInputElement).checked).toBe(false);
    expect((screen.getByTestId('ai-start') as HTMLButtonElement).disabled).toBe(true);
    expect(mocks.start).toHaveBeenCalledTimes(1);
  });

  it('shows the localized text for ai_estimate_not_accepted', async () => {
    mocks.status.mockImplementation(async () => ({ ...voiceStatus, consent: true }));
    mocks.start.mockRejectedValue(new ApiError('raw', 409, [], { code: 'ai_estimate_not_accepted', message: 'raw' }));
    ui();
    await open('voice');
    typeText('Hi');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate');
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    expect((await screen.findByTestId('ai-message')).textContent).toBe(en.ai.refusal.ai_estimate_not_accepted);
  });
});

describe('own-key mode with no provider host', () => {
  it('refuses in the consent dialog with no grant button', async () => {
    mocks.status.mockImplementation(async () => ({ ...voiceStatus, providerHost: null }));
    ui();
    await open('voice');
    typeText('Hi');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    expect((await screen.findByTestId('ai-consent-refusal')).textContent).toBe(en.ai.consent.noDestination);
    expect(screen.queryByTestId('ai-consent-confirm')).toBeNull();
    expect(screen.queryByTestId('ai-consent-check')).toBeNull();
    expect(mocks.grant).not.toHaveBeenCalled();
    expect(mocks.start).not.toHaveBeenCalled();
  });
});

describe('an estimate the engine refuses without figures', () => {
  it('shows the named text and no estimate or start', async () => {
    mocks.estimate.mockResolvedValue(aiEstimateRefused);
    mocks.status.mockImplementation(async () => ({ ...voiceStatus, consent: true }));
    ui();
    await open('voice');
    typeText('Hi');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    expect((await screen.findByTestId('ai-message')).textContent).toBe(en.ai.refusal.ai_not_signed_in);
    expect(screen.queryByTestId('ai-estimate')).toBeNull();
    expect(screen.queryByTestId('ai-accept')).toBeNull();
    expect((screen.getByTestId('ai-start') as HTMLButtonElement).disabled).toBe(true);
  });

  it('shows the cloud balance from the estimate', async () => {
    mocks.status.mockImplementation(async () => ({ ...videoStatus, consent: true }));
    ui();
    await open('video');
    typeText('A calm sea');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate');
    expect(screen.getByTestId('ai-estimate').textContent).toContain('500');
  });
});

describe('a price the engine could not quote', () => {
  const priced = async (answer: unknown) => {
    mocks.estimate.mockResolvedValue(answer);
    mocks.status.mockImplementation(async () => ({ ...voiceStatus, consent: true }));
    ui();
    await open('voice');
    typeText('Hi');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
  };

  it('says the price is not available, offers no accept box and keeps Start disabled', async () => {
    await priced({ estimate: { kind: 'provider-usd', low: null, high: null }, affordable: true });
    expect((await screen.findByTestId('ai-price-unavailable')).textContent).toBe(en.ai.priceUnavailable);
    expect(screen.queryByTestId('ai-accept')).toBeNull();
    expect(screen.queryByTestId('ai-estimate-amount')).toBeNull();
    expect((screen.getByTestId('ai-start') as HTMLButtonElement).disabled).toBe(true);
    expect(mocks.start).not.toHaveBeenCalled();
  });

  it('still starts for a free provider quoted at zero', async () => {
    await priced({ estimate: { kind: 'provider-usd', low: 0, high: 0 }, affordable: true });
    await screen.findByTestId('ai-estimate');
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    await waitFor(() => expect(mocks.start).toHaveBeenCalledWith('p1', 'voice', { text: 'Hi' }, { kind: 'provider-usd', high: 0 }));
  });
});

describe('closing the dialog while a job runs', () => {
  it('cancels the job when the editor unmounts', async () => {
    mocks.status.mockImplementation(async () => ({ ...voiceStatus, consent: true }));
    mocks.job.mockResolvedValue(running);
    const view = ui();
    await open('voice');
    typeText('Hi');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate');
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    await screen.findByTestId('ai-progress');
    view.unmount();
    await waitFor(() => expect(mocks.cancel).toHaveBeenCalledWith('p1', started.jobId));
  });
});

describe('a start that outlives the dialog', () => {
  const toStart = async () => {
    mocks.status.mockImplementation(async () => ({ ...voiceStatus, consent: true }));
    const view = ui();
    await open('voice');
    typeText('Hi');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate');
    fireEvent.click(screen.getByTestId('ai-accept'));
    return view;
  };

  it('cancels the job a start returns after the dialog was closed', async () => {
    let resolveStart: (value: { jobId: string }) => void = () => undefined;
    mocks.start.mockReturnValue(new Promise((resolve) => { resolveStart = resolve; }));
    await toStart();
    fireEvent.click(screen.getByTestId('ai-start'));
    await waitFor(() => expect(mocks.start).toHaveBeenCalled());
    fireEvent.click(screen.getByTestId('ai-close'));
    resolveStart(started);
    await waitFor(() => expect(mocks.cancel).toHaveBeenCalledWith('p1', started.jobId));
    expect(onCreated).not.toHaveBeenCalled();
  });

  it('cancels a running job when the editor unmounts', async () => {
    mocks.job.mockResolvedValue(running);
    const view = await toStart();
    fireEvent.click(screen.getByTestId('ai-start'));
    await screen.findByTestId('ai-progress');
    view.unmount();
    await waitFor(() => expect(mocks.cancel).toHaveBeenCalledWith('p1', started.jobId));
  });
});

describe('a job that failed without a message', () => {
  const cases: [string, string][] = [
    ['PROVIDER_INSUFFICIENT_BALANCE', en.ai.jobError.PROVIDER_INSUFFICIENT_BALANCE],
    ['PROVIDER_AUTH_FAILED', en.ai.jobError.PROVIDER_AUTH_FAILED],
    ['PROVIDER_REJECTED', en.ai.jobError.PROVIDER_REJECTED],
    ['ai_timed_out', en.ai.jobError.ai_timed_out],
    ['ai_rate_limited', en.ai.jobError.ai_rate_limited],
    ['something_unknown', en.ai.jobFailed],
  ];
  it.each(cases)('shows a plain sentence for %s', async (code, expected) => {
    mocks.status.mockImplementation(async () => ({ ...voiceStatus, consent: true }));
    mocks.job.mockResolvedValue({ ...aiJob, state: 'failed', errorCode: code, message: null, fileId: null });
    ui();
    await open('voice');
    typeText('Hi');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate');
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    expect((await screen.findByTestId('ai-message')).textContent).toBe(expected);
  });
});

describe('every estimate refusal without figures', () => {
  const localized: Record<string, string> = {
    ai_not_configured: en.ai.refusal.ai_not_configured,
    ai_not_signed_in: en.ai.refusal.ai_not_signed_in,
    ai_spend_cap_exceeded: en.ai.refusal.ai_spend_cap_exceeded,
    INSUFFICIENT_CREDITS: en.ai.refusal.INSUFFICIENT_CREDITS,
    PLAN_NOT_ENTITLED: en.ai.refusal.PLAN_NOT_ENTITLED,
    ai_resolution_unsupported: en.ai.refusal.ai_resolution_unsupported,
  };
  const engineText = ['CLOUD_PROVIDER_NOT_CONFIGURED', 'ai_rate_limited', 'CLOUD_RESOLUTION_UNKNOWN', 'CLOUD_VOICE_NOT_ALLOWED', 'CLOUD_CREDITS_UNAVAILABLE'];
  const codes: [string, string][] = [...Object.keys(localized), ...engineText].map((code) => [code, localized[code] ?? 'Engine says no.']);

  it.each(codes)('shows the named message for %s and no estimate', async (code, expected) => {
    mocks.status.mockImplementation(async () => ({ ...voiceStatus, consent: true }));
    mocks.estimate.mockResolvedValue({ estimate: null, affordable: false, code, message: 'Engine says no.' });
    ui();
    await open('voice');
    typeText('Hi');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    expect((await screen.findByTestId('ai-message')).textContent).toBe(expected);
    expect(screen.queryByTestId('ai-estimate')).toBeNull();
    expect((screen.getByTestId('ai-start') as HTMLButtonElement).disabled).toBe(true);
  });

  it('opens the consent step for ai_consent_required without crashing', async () => {
    mocks.status.mockImplementation(async () => ({ ...voiceStatus, consent: true }));
    mocks.estimate.mockResolvedValue({ estimate: null, affordable: false, code: 'ai_consent_required', message: 'raw' });
    ui();
    await open('voice');
    typeText('Hi');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    expect(await screen.findByTestId('ai-consent-dialog')).toBeTruthy();
  });

  it('shows the balance when it is nested in a refused cloud estimate', async () => {
    mocks.status.mockImplementation(async () => ({ ...videoStatus, consent: true }));
    mocks.estimate.mockResolvedValue(aiEstimateCloudRefused);
    ui();
    await open('video');
    typeText('A calm sea');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    expect((await screen.findByTestId('ai-message')).textContent).toBe(en.ai.refusal.INSUFFICIENT_CREDITS);
    expect(screen.getByTestId('ai-estimate').textContent).toContain('10');
  });
});

describe('names of runner pages in the texts', () => {
  it('never sends users to a Settings > AI page the runner does not have', () => {
    const text = JSON.stringify(en.ai);
    expect(text).not.toMatch(/Settings > AI(?! keys)/);
    expect(en.ai.refusal.ai_not_signed_in).toContain('This computer');
    expect(en.ai.refusal.ai_not_configured).toContain('Voice and video');
  });
});
