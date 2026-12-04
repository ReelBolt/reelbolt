import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { EditOp } from '@/lib/editing/engine';
import type { InsertRegionsResponse } from '@/lib/editing/api/insert-regions';
import type { MediaClip } from '@/lib/editing/types';
import { assetRef, doc, media, track, TRACKS } from '@/lib/editing/__tests__/fixtures';
import { useInsertRegions } from '@/lib/editing/api/insert-regions';
import { useProjectFiles } from '@/lib/hooks/use-files';
import { PinScreenControl } from '../PinScreenControl';

vi.mock('@/lib/editing/api/insert-regions', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/lib/editing/api/insert-regions')>();
  return { ...actual, useInsertRegions: vi.fn() };
});
vi.mock('@/lib/hooks/use-files', () => ({ useProjectFiles: vi.fn() }));
vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }));

global.matchMedia = (query: string): MediaQueryList =>
  ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
(globalThis as unknown as { ResizeObserver: unknown }).ResizeObserver = class {
  observe() {}
  unobserve() {}
  disconnect() {}
};
afterEach(cleanup);

const FILE_ID = assetRef(2).projectFileId as string;

const REGIONS: InsertRegionsResponse = {
  analysed: true,
  reason: null,
  regions: [
    {
      id: 'r1',
      sourceInSec: 0.5,
      sourceOutSec: 1.5,
      fps: 30,
      quadKeyframes: [{ frame: 15, corners: [{ x: 0.1, y: 0.1 }, { x: 0.9, y: 0.1 }, { x: 0.1, y: 0.9 }, { x: 0.9, y: 0.9 }] }],
      plateColor: '#204060',
    },
  ],
};

function setRegions(data: InsertRegionsResponse | undefined, isLoading = false) {
  vi.mocked(useInsertRegions).mockReturnValue({ data, error: undefined, isLoading } as never);
}

function setup(onApply = vi.fn((_ops: readonly EditOp[], _label: string) => true)) {
  const base = doc([track(TRACKS.v1, 'video', [media('c1', 0, 60, 0)])]);
  vi.mocked(useProjectFiles).mockReturnValue({ data: [{ id: FILE_ID, originalFileName: 'logo.png', mimeType: 'image/png' }] } as never);
  render(
    <MantineProvider>
      <PinScreenControl doc={base} clip={base.tracks[0].items[0] as MediaClip} projectId="p" readOnly={false} onApply={onApply} playheadFrame={10} />
    </MantineProvider>,
  );
  fireEvent.click(screen.getByTestId('pin-screen-open'));
  return onApply;
}

describe('PinScreenControl', () => {
  it('says how to run the screen analysis and creates nothing when there is none', async () => {
    setRegions({ analysed: false, regions: [], reason: 'This file has not been analysed for tracked screens yet.' });
    const onApply = setup();
    expect((await screen.findByTestId('pin-screen-analysis-needed')).textContent).toContain('detectInsertRegions');
    expect(screen.queryByTestId('pin-screen-region')).toBeNull();
    expect(screen.getByTestId('pin-screen-create').hasAttribute('disabled')).toBe(true);
    expect(onApply).not.toHaveBeenCalled();
  });

  it('draws the tracked quad as approximate and creates the intent-only insert as one action', async () => {
    setRegions(REGIONS);
    const onApply = setup();

    fireEvent.mouseDown(await screen.findByTestId('pin-screen-region'));
    fireEvent.click(await screen.findByText('r1 · 0.5s to 1.5s'));
    expect((await screen.findByTestId('pin-screen-approximate')).textContent).toContain('Approximate');
    expect(screen.getByTestId('pin-screen-preview')).toBeTruthy();

    fireEvent.mouseDown(screen.getByTestId('pin-screen-content'));
    fireEvent.click(await screen.findByText('logo.png'));
    fireEvent.click(screen.getByTestId('pin-screen-create'));

    expect(onApply).toHaveBeenCalledTimes(1);
    const [ops, label] = onApply.mock.calls[0] as [EditOp[], string];
    expect(label).toContain('r1');
    expect(ops.map((o) => o.type)).toEqual(['addTrack', 'placeOnTop']);
    const place = ops[1];
    expect(place.type === 'placeOnTop' && place.item.type).toBe('insertClip');
    const insert = place.type === 'placeOnTop' && place.item.type === 'insertClip' ? place.item : null;
    expect(insert?.insertIntent?.regionId).toBe('r1');
    expect(insert?.insertIntent?.surface).toBe('auto');
    expect(insert?.insertIntent?.matte).toBe('inherit');
    expect(insert?.insertIntent?.reflections).toBe('inherit');
    expect(insert?.quad).toBeUndefined();
    expect(insert?.surface).toBeUndefined();
    expect(insert?.assetRef).toBeUndefined();
  });

  it('refuses a run step as insert content in plain words', async () => {
    setRegions(REGIONS);
    const onApply = setup();
    fireEvent.mouseDown(await screen.findByTestId('pin-screen-region'));
    fireEvent.click(await screen.findByText('r1 · 0.5s to 1.5s'));
    fireEvent.change(await screen.findByTestId('pin-screen-content-ref'), { target: { value: 'Step:1' } });
    expect((await screen.findByTestId('pin-screen-problem')).textContent).toContain('step result');
    expect(screen.getByTestId('pin-screen-create').hasAttribute('disabled')).toBe(true);
    expect(onApply).not.toHaveBeenCalled();
  });
});
