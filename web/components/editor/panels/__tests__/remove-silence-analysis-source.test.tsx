/** @vitest-environment jsdom */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { SWRConfig } from 'swr';
import { assetRef, doc, media, track, TRACKS } from '@/lib/editing/__tests__/fixtures';
import { RemoveSilenceDialog } from '../RemoveSilenceDialog';

global.matchMedia = (query: string): MediaQueryList =>
  ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
Element.prototype.scrollIntoView = vi.fn();
(globalThis as unknown as { ResizeObserver: unknown }).ResizeObserver = class {
  observe() {}
  unobserve() {}
  disconnect() {}
};

const P = '11111111-1111-4111-8111-111111111111';
const FILE_A = assetRef(1).projectFileId;
const FILE_B = assetRef(2).projectFileId;
const NONE = { state: 'none', reason: null, requestId: null, updatedAt: null, summary: null };
const READY = { state: 'ready', reason: null, requestId: '00000000-0000-4000-8000-000000000abc', updatedAt: '2026-12-01T00:00:00Z', summary: { rangeCount: 2, totalSeconds: 3 } };

let silence: { ranges: Array<{ startSec: number; endSec: number }>; autoUploaded?: boolean } | null = null;

const fetchStub = vi.fn(async (url: string) => {
  if (/\/analysis\/silence$/.test(url)) {
    return { ok: true, status: 200, statusText: 'OK', json: async () => ({ ranges: silence?.ranges ?? [], truncated: false }) };
  }
  const status = /\/media\/file(?::|%3A)([^/]+)\/analysis$/.exec(url);
  if (status) {
    const kinds: Record<string, unknown> = Object.fromEntries(['silence', 'shots', 'motion', 'transcript', 'beats', 'events'].map((k) => [k, NONE]));
    if (silence && status[1] === FILE_A) kinds.silence = { ...READY, ...(silence.autoUploaded ? { autoUploaded: true } : {}) };
    return { ok: true, status: 200, statusText: 'OK', json: async () => ({ mediaRef: `file:${status[1]}`, kinds }) };
  }
  return { ok: false, status: 404, statusText: 'Not Found', json: async () => ({}) };
});

beforeEach(() => {
  fetchStub.mockClear();
  silence = null;
  vi.stubGlobal('fetch', fetchStub);
});
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const twoFileDoc = () => doc([track(TRACKS.v1, 'video', [media('a', 0, 150, 0, { assetRef: assetRef(1) }), media('b', 150, 300, 0, { assetRef: assetRef(2) })])]);

const openDialog = () => render(
  <SWRConfig value={{ provider: () => new Map(), dedupingInterval: 0 }}>
    <MantineProvider>
      <RemoveSilenceDialog opened onClose={() => {}} doc={twoFileDoc()} projectId={P} seedStepResultId={null} newItemId={() => 'n'} onApply={() => {}} />
    </MantineProvider>
  </SWRConfig>,
);

describe('Remove silence on a timeline not seeded from an analysis', () => {
  it('says there is no measured silence when nothing was analysed', async () => {
    openDialog();
    await waitFor(() => expect(screen.getByTestId('remove-silence-no-analysis')).toBeTruthy(), { timeout: 3000 });
    expect(screen.getByTestId('remove-silence-apply').getAttribute('disabled')).not.toBeNull();
  });

  it('does not present an upload-time auto-analysis as measured editing silence', async () => {
    silence = { autoUploaded: true, ranges: [{ startSec: 3, endSec: 4.5 }, { startSec: 8, endSec: 9.5 }] };
    openDialog();
    await waitFor(() => expect(screen.getByTestId('remove-silence-no-analysis')).toBeTruthy(), { timeout: 3000 });
    expect(screen.queryByTestId('remove-silence-span-g0')).toBeNull();
    expect(screen.getByTestId('remove-silence-apply').getAttribute('disabled')).not.toBeNull();
  });

  it('lists the silences an analysis asked for from the editor measured', async () => {
    silence = { ranges: [{ startSec: 3, endSec: 4.5 }, { startSec: 8, endSec: 9.5 }] };
    openDialog();
    await waitFor(() => expect(screen.getByTestId('remove-silence-span-g0')).toBeTruthy(), { timeout: 3000 });
    expect(screen.queryByTestId('remove-silence-no-analysis')).toBeNull();
    expect(screen.getByTestId('remove-silence-apply').getAttribute('disabled')).toBeNull();
  });
});
