// @vitest-environment jsdom
/* eslint @typescript-eslint/no-unused-vars: ["warn", { "argsIgnorePattern": "^_" }] */

import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { render, screen, cleanup, fireEvent, act } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';

const ai = vi.hoisted(() => ({ props: [] as Array<{ revealToken?: number; sourceFileId?: string; onBackground?: (background: boolean) => void }> }));

vi.mock('@/lib/editing/local/context', () => ({
  useCapabilityState: () => ({ state: { status: 'ready' }, retry: vi.fn() }),
  useCapability: () => ({ status: 'available' }),
}));
vi.mock('../../local/AiGenerateDialog', () => ({
  AiGenerateDialog: (props: { revealToken?: number; sourceFileId?: string; onBackground?: (background: boolean) => void }) => {
    ai.props.push(props);
    return null;
  },
}));

import { MediaPool } from '../MediaPool';
import { POOL, BINS, DERIVATIVES_ALL_KINDS, FILMSTRIP_RESPONSE } from '@/lib/editing/media/fixtures';
import type { MediaPoolItem } from '@/lib/editing/media/types';

// ─────────────────────────────────────────────────────────────────────────────
// Mocks. The hooks are mocked so a test can drive loading/error/empty directly;
// the derivatives client is a spy because its CALL COUNT is the assertion.
// ─────────────────────────────────────────────────────────────────────────────

const state = vi.hoisted(() => ({
  pool: {
    data: [] as unknown[] | undefined,
    error: undefined as unknown,
    isLoading: false,
    // `mutate` is genuinely called now: adding or removing a bin pin writes the membership straight
    // into the pool cache, which is what makes a bin's derived count move.
    mutate: undefined as unknown,
  },
  bins: {
    data: [] as unknown[] | undefined,
    error: undefined as unknown,
    isLoading: false,
    mutate: undefined as unknown,
  },
}));

vi.mock('@/lib/hooks/use-media', () => {
  const annotations = { data: [] as unknown[], mutate: async () => undefined };
  return { useMediaPool: () => state.pool, useMediaBins: () => state.bins, useMediaAnnotations: () => annotations };
});

vi.mock('@/lib/editing/api/media', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/lib/editing/api/media')>();
  return {
    ...actual,
    fetchMediaDerivatives: vi.fn(),
    fetchMediaFilmstrip: vi.fn(),
    addBinItem: vi.fn(),
    removeBinItem: vi.fn(),
  };
});

import { addBinItem, fetchMediaDerivatives, fetchMediaFilmstrip } from '@/lib/editing/api/media';

const derivativesSpy = vi.mocked(fetchMediaDerivatives);
const filmstripSpy = vi.mocked(fetchMediaFilmstrip);
const addBinItemSpy = vi.mocked(addBinItem);

const PROJECT_ID = '00000000-0000-4000-8000-000000000009';

// ─────────────────────────────────────────────────────────────────────────────
// jsdom polyfills Mantine needs (the same set the repo's other UI tests install).
// ─────────────────────────────────────────────────────────────────────────────

vi.stubGlobal(
  'ResizeObserver',
  class ResizeObserver {
    constructor(_callback: ResizeObserverCallback) {}
    observe() {}
    unobserve() {}
    disconnect() {}
  },
);

Element.prototype.scrollIntoView = vi.fn();

function installMatchMedia() {
  global.matchMedia = (query: string): MediaQueryList =>
    ({
      matches: false,
      media: query,
      onchange: null,
      addListener: () => {},
      removeListener: () => {},
      addEventListener: () => {},
      removeEventListener: () => {},
      dispatchEvent: () => true,
    }) as MediaQueryList;
}

function renderPool(props: Partial<Parameters<typeof MediaPool>[0]> = {}) {
  return render(
    <MantineProvider>
      <MediaPool projectId={PROJECT_ID} {...props} />
    </MantineProvider>,
  );
}



import { resetTestViewport } from '@/lib/editing/__tests__/viewport';

const IMAGE = POOL.find((item) => item.kind === 'image')!;
const PICTURES: MediaPoolItem[] = [
  { ...IMAGE, mediaRef: 'file:11111111-1111-4111-8111-111111111111' },
  { ...IMAGE, mediaRef: 'file:22222222-2222-4222-8222-222222222222' },
];

describe('MediaPool: Edit with AI after the dialog was hidden', () => {
  beforeEach(() => {
    installMatchMedia();
    ai.props = [];
    state.pool = { data: PICTURES, error: undefined, isLoading: false, mutate: vi.fn() };
    state.bins = { data: BINS, error: undefined, isLoading: false, mutate: vi.fn() };
    derivativesSpy.mockReset();
    derivativesSpy.mockResolvedValue(DERIVATIVES_ALL_KINDS);
    filmstripSpy.mockReset();
    filmstripSpy.mockResolvedValue(FILMSTRIP_RESPONSE);
  });

  afterEach(() => {
    resetTestViewport();
    cleanup();
  });

  const pickEditWithAi = async (mediaRef: string) => {
    const trigger = screen.getAllByTestId('media-tile-menu').find((el) => el.getAttribute('data-for-media-ref') === mediaRef)!;
    await act(async () => fireEvent.click(trigger));
    await act(async () => fireEvent.click(await screen.findByTestId('tile-edit-with-ai')));
  };
  const latest = () => ai.props[ai.props.length - 1];

  it('asks the running dialog to show itself when the same picture is chosen again', async () => {
    renderPool();
    await pickEditWithAi(PICTURES[0].mediaRef);
    const before = latest().revealToken ?? 0;
    await act(async () => latest().onBackground?.(true));
    await pickEditWithAi(PICTURES[0].mediaRef);
    expect(latest().revealToken ?? 0).toBeGreaterThan(before);
    expect(latest().sourceFileId).toBe(PICTURES[0].mediaRef);
  });

  it('shows the running dialog instead of switching picture while one is hidden', async () => {
    renderPool();
    await pickEditWithAi(PICTURES[0].mediaRef);
    const before = latest().revealToken ?? 0;
    await act(async () => latest().onBackground?.(true));
    await pickEditWithAi(PICTURES[1].mediaRef);
    expect(latest().revealToken ?? 0).toBeGreaterThan(before);
    expect(latest().sourceFileId).toBe(PICTURES[0].mediaRef);
  });
});
