import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { renderHook, waitFor } from '@testing-library/react';
import { SWRConfig } from 'swr';
import { NO_KIND, useKindNotApplicable, type KindStatus, type MediaAnalysisStatus } from '../media-analysis';

const A = '00000000-0000-4000-8000-0000000000a1';
const B = '00000000-0000-4000-8000-0000000000b2';
const audio = 'This file has no audio track.';

const status = (transcript: Partial<KindStatus>): MediaAnalysisStatus => ({
  mediaRef: 'file:x',
  kinds: { silence: NO_KIND, shots: NO_KIND, motion: NO_KIND, transcript: { ...NO_KIND, ...transcript }, beats: NO_KIND, events: NO_KIND },
});

const wrapper = ({ children }: { children: React.ReactNode }) => <SWRConfig value={{ provider: () => new Map(), dedupingInterval: 0 }}>{children}</SWRConfig>;

const stubStatuses = (byId: Readonly<Record<string, MediaAnalysisStatus>>) => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    const id = Object.keys(byId).find((key) => url.includes(encodeURIComponent(`file:${key}`)));
    return { ok: id !== undefined, status: id !== undefined ? 200 : 404, statusText: id !== undefined ? 'OK' : 'Not Found', headers: { get: () => null }, json: async () => (id ? byId[id] : {}) };
  }));
};

beforeEach(() => stubStatuses({}));
afterEach(() => vi.unstubAllGlobals());

describe('useKindNotApplicable', () => {
  it('resolves the sentence when the file says the kind cannot apply', async () => {
    stubStatuses({ [A]: status({ state: 'not_applicable', reason: audio }) });
    const { result } = renderHook(() => useKindNotApplicable('p', [`file:${A}`], 'transcript'), { wrapper });
    await waitFor(() => expect(result.current).toBe(audio));
  });

  it('stays null when the kind is ready, and when no source is asked', async () => {
    stubStatuses({ [A]: status({ state: 'ready', reason: null }) });
    const ready = renderHook(() => useKindNotApplicable('p', [`file:${A}`], 'transcript'), { wrapper });
    await waitFor(() => expect(ready.result.current).toBeNull());
    const none = renderHook(() => useKindNotApplicable('p', [], 'transcript'), { wrapper });
    expect(none.result.current).toBeNull();
  });

  it('is null when only some sources cannot apply', async () => {
    stubStatuses({ [A]: status({ state: 'not_applicable', reason: audio }), [B]: status({ state: 'ready', reason: null }) });
    const { result } = renderHook(() => useKindNotApplicable('p', [`file:${A}`, `file:${B}`], 'transcript'), { wrapper });
    await waitFor(() => expect(result.current).toBeNull());
  });
});
