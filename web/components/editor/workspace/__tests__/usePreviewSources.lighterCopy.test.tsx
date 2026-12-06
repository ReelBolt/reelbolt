// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, renderHook } from '@testing-library/react';
import { assetRef, doc, media, track } from '@/lib/editing/__tests__/fixtures';
import { mediaRefOf } from '@/lib/editing/preview';
import type { MediaClip } from '@/lib/editing/types';

const requestMediaDerivatives = vi.fn(async () => undefined);
let pool: unknown[] = [];

vi.mock('@/lib/hooks/use-media', () => ({ useMediaPool: () => ({ data: pool, mutate: undefined }) }));
vi.mock('@/lib/editing/api/media', () => ({ requestMediaDerivatives: (...args: unknown[]) => requestMediaDerivatives(...(args as [])) }));
vi.mock('@/lib/hooks/use-media-derivatives', () => ({
  useRequestTimelineDerivatives: () => undefined,
  useMediaDerivativeProgress: () => undefined,
  poolStageStoresProbe: () => false,
}));
vi.mock('../../timeline/useTimelineArt', () => ({
  useClipArt: () => ({ art: {}, version: 0 }),
  useTimelineView: () => [null, () => undefined],
}));
vi.mock('../../viewer/session-wiring', () => ({
  createWorkspaceProxyResolver: () => ({
    subscribe: () => () => undefined,
    request: () => undefined,
    status: () => ({ state: 'original', url: '/o' }),
    originalUrlFor: () => '/o',
    stabilizedUrlFor: () => null,
    retryStabilized: () => undefined,
  }),
  wantDocumentProfiles: () => undefined,
  wantDocumentStabilized: () => undefined,
  buildSessionHooks: () => ({ proxyUrlFor: () => null, inputStageFor: () => null, pictureUrlFor: () => null }),
}));
vi.mock('../../viewer/useViewingLutSpec', () => ({ useViewingLutSpec: () => ({ spec: null }) }));
vi.mock('../../viewer/useGradeLuts', () => ({ useGradeLuts: () => ({ gradeLutFor: () => null, gradeLutStatus: () => 'none' }) }));
vi.mock('@/i18n', () => ({
  useT: () => Object.assign((key: string) => key, { msg: (m: unknown) => String(m) }),
  useLocale: () => 'en',
}));

import { usePreviewSources } from '../usePreviewSources';
import { createEditorStore } from '@/lib/editing/store/editor-store';

const timeline = doc([track('v1', 'video', [media('c1', 0, 60, 0, { assetRef: assetRef(1) })])]);
const ref = mediaRefOf(assetRef(1)) as string;
const probe = (pixFmt: string, videoCodec: string) => ({ pixFmt, videoCodec, width: 1920, height: 1080, alphaModeTag: null });

function run(readOnly: boolean) {
  const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: timeline, revision: 1 });
  const ctx = {
    store,
    previewDoc: timeline,
    getPreviewDoc: () => timeline,
    ui: store.getState().ui,
    deviceFacts: {},
    simpleChoice: null,
    sessionRef: { current: null },
    readOnly,
  };
  return renderHook(() => usePreviewSources(ctx as unknown as Parameters<typeof usePreviewSources>[0]));
}

describe('usePreviewSources lighter copies', () => {
  beforeEach(() => {
    requestMediaDerivatives.mockClear();
  });
  afterEach(cleanup);

  it('asks for the lighter copy of a plain original', async () => {
    pool = [{ mediaRef: ref, kind: 'video', probe: probe('yuv420p', 'h264') }];
    const view = run(false);
    expect(view.result.current.lighterCopyFor(timeline.tracks[0].items[0] as MediaClip)).toBe(true);
    await vi.waitFor(() => expect(requestMediaDerivatives).toHaveBeenCalledWith('p', { mediaRef: ref, requestedBy: 'preview-retry' }));
  });

  it('never flags or requests an alpha original', async () => {
    pool = [{ mediaRef: ref, kind: 'video', probe: probe('yuva420p', 'vp9') }];
    const view = run(false);
    expect(view.result.current.lighterCopyFor(timeline.tracks[0].items[0] as MediaClip)).toBe(false);
    await Promise.resolve();
    expect(requestMediaDerivatives).not.toHaveBeenCalled();
  });

  it('a read-only viewer skips the lighter-copy requests', async () => {
    pool = [{ mediaRef: ref, kind: 'video', probe: probe('yuv420p', 'h264') }];
    run(true);
    await Promise.resolve();
    expect(requestMediaDerivatives).not.toHaveBeenCalled();
  });
});
