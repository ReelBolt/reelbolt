/** @vitest-environment jsdom */
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ApiError } from '@/lib/api/client';
import { TRANSCRIPTION_KEY_UNAVAILABLE_REASON } from '@/lib/editing/local/capabilities';
import { assetRef, doc, media, track, TRACKS } from '@/lib/editing/__tests__/fixtures';

const mocks = vi.hoisted(() => ({
  capability: { status: 'available' } as { status: string; reason?: string },
  local: true,
  transcription: { configured: true, providerHost: 'api.example.test', model: 'whisper-1', consent: false, consentedAt: null as string | null },
  fetchStatus: vi.fn(),
  grant: vi.fn(),
  revoke: vi.fn(),
  startAnalysis: vi.fn(),
  estimate: vi.fn(),
}));

vi.mock('@/lib/editing/api/media-analysis', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/lib/editing/api/media-analysis')>()),
  useMediaAnalysisStatus: () => ({ data: undefined, mutate: vi.fn(), error: undefined }),
  startMediaAnalysis: mocks.startAnalysis,
  estimateMediaAnalysis: mocks.estimate,
  refreshAnalysis: vi.fn(),
}));
vi.mock('@/lib/editing/local/context', () => ({
  useCapabilityState: () => ({ state: mocks.local ? { status: 'ready' } : null, retry: vi.fn() }),
  useCapability: () => mocks.capability,
}));
vi.mock('@/lib/editing/local/transcription', () => ({
  fetchTranscriptionStatus: mocks.fetchStatus,
  grantTranscriptionConsent: mocks.grant,
  revokeTranscriptionConsent: mocks.revoke,
}));
vi.mock('@/lib/hooks/use-media', () => ({ useMediaPool: () => ({ data: [] }) }));
vi.mock('@/lib/activity/ActivityProvider', () => ({ useJobFor: () => undefined }));

import { AnalysePanel } from '../AnalysePanel';

const G = assetRef(1).projectFileId;
const fileDoc = () => doc([track(TRACKS.v1, 'video', [media('a', 0, 60, 0, { assetRef: assetRef(1) })])]);
const twoFileDoc = () => doc([track(TRACKS.v1, 'video', [media('a', 0, 60, 0, { assetRef: assetRef(1) }), media('b', 60, 60, 0, { assetRef: assetRef(2) })])]);
const ui = () => render(<MantineProvider><AnalysePanel doc={fileDoc()} projectId="p1" readOnly={false} /></MantineProvider>);

beforeEach(() => {
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
  (globalThis as { ResizeObserver?: unknown }).ResizeObserver ??= class {
    observe() {}
    unobserve() {}
    disconnect() {}
  };
  mocks.capability = { status: 'available' };
  mocks.local = true;
  mocks.transcription = { configured: true, providerHost: 'api.example.test', model: 'whisper-1', consent: false, consentedAt: null };
  mocks.fetchStatus.mockImplementation(async () => ({ ...mocks.transcription }));
  mocks.grant.mockResolvedValue({ ...mocks.transcription, consent: true });
  mocks.startAnalysis.mockResolvedValue({ requestId: 'r', mediaRef: `file:${G}`, states: { transcript: { state: 'queued', reason: null } } });
  mocks.revoke.mockResolvedValue({ ...mocks.transcription, consent: false });
  mocks.startAnalysis.mockClear();
  mocks.estimate.mockClear();
});
afterEach(cleanup);

describe('the local transcript', () => {
  it('says the saved key could not be read, from the status flag and not the reason text', async () => {
    mocks.capability = { status: 'unavailable', reason: 'Add a transcription key in the ReelBolt app: Settings > AI keys.' };
    mocks.transcription = { ...mocks.transcription, configured: false, keyUnavailable: true } as typeof mocks.transcription;
    ui();
    await waitFor(() => expect(screen.getByTestId(`analyse-transcribe-unavailable-${G}`).textContent).toBe(TRANSCRIPTION_KEY_UNAVAILABLE_REASON));
  });

  it('maps the key-unavailable refusal code to the localized text', async () => {
    mocks.transcription.consent = true;
    mocks.startAnalysis.mockRejectedValue(new ApiError('raw', 409, [], { code: 'transcription_key_unavailable', message: 'raw' }));
    ui();
    fireEvent.click(screen.getByTestId(`analyse-transcribe-${G}`));
    expect((await screen.findByTestId(`analyse-message-${G}`)).textContent).toBe(TRANSCRIPTION_KEY_UNAVAILABLE_REASON);
  });

  it('does not show the add-a-key note while capabilities load', () => {
    mocks.capability = { status: 'loading' };
    ui();
    expect((screen.getByTestId(`analyse-transcribe-${G}`) as HTMLButtonElement).disabled).toBe(true);
    expect(screen.queryByTestId(`analyse-transcribe-unavailable-${G}`)).toBeNull();
  });

  it('withdraws consent with one click and no confirmation', async () => {
    mocks.transcription.consent = true;
    ui();
    const withdraw = await screen.findByTestId(`analyse-transcribe-withdraw`);
    fireEvent.click(withdraw);
    await waitFor(() => expect(mocks.revoke).toHaveBeenCalledWith('p1'));
    await waitFor(() => expect(screen.queryByTestId(`analyse-transcribe-withdraw`)).toBeNull());
  });

  it('offers one withdraw action for the project and hides it after a withdraw', async () => {
    mocks.transcription.consent = true;
    render(<MantineProvider><AnalysePanel doc={twoFileDoc()} projectId="p1" readOnly={false} /></MantineProvider>);
    const buttons = await screen.findAllByTestId('analyse-transcribe-withdraw');
    expect(buttons).toHaveLength(1);
    fireEvent.click(buttons[0]);
    await waitFor(() => expect(screen.queryAllByTestId('analyse-transcribe-withdraw')).toHaveLength(0));
  });

  it('shows no withdraw action before consent', () => {
    ui();
    expect(screen.queryByTestId(`analyse-transcribe-withdraw`)).toBeNull();
  });

  it('shows the localized text for a refusal code, not the raw message', async () => {
    mocks.transcription.consent = true;
    mocks.startAnalysis.mockRejectedValue(new ApiError('raw english', 409, [], { code: 'transcription_consent_required', message: 'raw english' }));
    ui();
    fireEvent.click(screen.getByTestId(`analyse-transcribe-${G}`));
    const message = await screen.findByTestId(`analyse-message-${G}`);
    expect(message.textContent).toBe("Transcribing sends this project's audio to your transcription provider. Allow it for this project first.");
  });

  it('names where to add the key and disables the button when transcription is not available', () => {
    mocks.capability = { status: 'unavailable', reason: 'x' };
    ui();
    expect((screen.getByTestId(`analyse-transcribe-${G}`) as HTMLButtonElement).disabled).toBe(true);
    expect(screen.getByTestId(`analyse-transcribe-unavailable-${G}`).textContent).toBe('Add a transcription key in the ReelBolt app: Settings > AI keys.');
  });

  it('asks for consent naming the provider host and the cost, then starts without a credit estimate', async () => {
    ui();
    fireEvent.click(screen.getByTestId(`analyse-transcribe-${G}`));
    const dialog = await screen.findByTestId('transcription-consent-dialog');
    expect(dialog.textContent).toContain('api.example.test');
    expect(dialog.textContent).toContain('No ReelBolt credits are used');
    expect((screen.getByTestId('transcription-consent-confirm') as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByTestId('transcription-consent-check'));
    fireEvent.click(screen.getByTestId('transcription-consent-confirm'));
    await waitFor(() => expect(mocks.startAnalysis).toHaveBeenCalledWith('p1', `file:${G}`, ['transcript']));
    expect(mocks.grant).toHaveBeenCalledWith('p1');
    expect(mocks.estimate).not.toHaveBeenCalled();
    expect(screen.queryByTestId(`analyse-estimate-${G}`)).toBeNull();
  });

  it('starts at once when the project already consented', async () => {
    mocks.transcription.consent = true;
    ui();
    fireEvent.click(screen.getByTestId(`analyse-transcribe-${G}`));
    await waitFor(() => expect(mocks.startAnalysis).toHaveBeenCalledWith('p1', `file:${G}`, ['transcript']));
    expect(screen.queryByTestId('transcription-consent-dialog')).toBeNull();
  });

  it('cancelling the consent starts nothing', async () => {
    ui();
    fireEvent.click(screen.getByTestId(`analyse-transcribe-${G}`));
    fireEvent.click(await screen.findByTestId('transcription-consent-cancel'));
    expect(mocks.grant).not.toHaveBeenCalled();
    expect(mocks.startAnalysis).not.toHaveBeenCalled();
  });

  it('keeps the credit estimate flow on the hosted editor', async () => {
    mocks.local = false;
    mocks.estimate.mockResolvedValue({ billingEnabled: true, credits: 3, seconds: 60, balanceCredits: 10, affordable: true, cached: false, unavailableReason: null });
    ui();
    fireEvent.click(screen.getByTestId(`analyse-transcribe-${G}`));
    await screen.findByTestId(`analyse-estimate-${G}`);
    expect(mocks.fetchStatus).not.toHaveBeenCalled();
  });
});
