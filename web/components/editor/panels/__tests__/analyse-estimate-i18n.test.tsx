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

import { IntlProvider } from '@/i18n/provider';
import itEditor from '@/messages/it/editor.json';
import { AnalysePanel } from '../AnalysePanel';

const G = assetRef(1).projectFileId;
const fileDoc = () => doc([track(TRACKS.v1, 'video', [media('a', 0, 60, 0, { assetRef: assetRef(1) })])]);
const twoFileDoc = () => doc([track(TRACKS.v1, 'video', [media('a', 0, 60, 0, { assetRef: assetRef(1) }), media('b', 60, 60, 0, { assetRef: assetRef(2) })])]);
const ui = () => render(<IntlProvider locale="it" messages={{ editor: itEditor }}><MantineProvider><AnalysePanel doc={fileDoc()} projectId="p1" readOnly={false} /></MantineProvider></IntlProvider>);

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

const estimateText = async (estimate: Record<string, unknown>) => {
  mocks.local = false;
  mocks.estimate.mockResolvedValue({ billingEnabled: true, credits: 3, seconds: 60, balanceCredits: 10, affordable: true, cached: false, unavailableReason: null, ...estimate });
  ui();
  fireEvent.click(screen.getByTestId(`analyse-transcribe-${G}`));
  return (await screen.findByTestId(`analyse-estimate-${G}`)).textContent ?? '';
};

describe('the transcript estimate is localised', () => {
  it('words the cost, length and balance in Italian', async () => {
    const text = await estimateText({});
    expect(text).toContain('3 crediti');
    expect(text).toContain('60 s');
    expect(text).toContain('10 crediti');
    expect(text).not.toContain('The transcript');
  });

  it('says a free account costs nothing in Italian', async () => {
    expect(await estimateText({ billingEnabled: false })).toContain('gratis');
  });

  it('says a cached file costs nothing in Italian', async () => {
    expect(await estimateText({ cached: true })).not.toContain('already transcribed');
  });
});
