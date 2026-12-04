/** A9 caption look: the picker writes `look` and `position` on every caption and the values survive a reload. */
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { SubtitlesPanel } from '../SubtitlesPanel';
import { createEditorStore } from '@/lib/editing/store';
import { caption, doc, track } from '@/lib/editing/__tests__/fixtures';
import type { EditTimeline } from '@/lib/editing/types';

vi.mock('@/lib/editing/api/analysis', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/lib/editing/api/analysis')>()),
  useTimelineAnalysis: () => ({ data: undefined, isLoading: false, error: undefined }),
}));

global.matchMedia = (query: string): MediaQueryList =>
  ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
class ResizeObserverStub {
  observe() {}
  unobserve() {}
  disconnect() {}
}
global.ResizeObserver = ResizeObserverStub as unknown as typeof ResizeObserver;
Element.prototype.scrollIntoView = vi.fn();

afterEach(() => cleanup());
const wrap = (ui: React.ReactElement) => render(<MantineProvider>{ui}</MantineProvider>);

const captionsDoc = (): EditTimeline =>
  doc([track('v1', 'video', [caption('k1', 0, 30, 'first'), caption('k2', 30, 60, 'second')], { name: 'Subtitles' })]);

const panel = (store: ReturnType<typeof createEditorStore>) =>
  wrap(
    <SubtitlesPanel
      doc={store.getState().doc}
      projectId="p"
      timelineId="t"
      seedStepResultId={null}
      readOnly={false}
      playheadFrame={0}
      newItemId={() => 'new'}
      newTrackId={() => 'new-track'}
      onApply={(ops, label) => store.dispatchBatch(ops, label)}
      onSetProperty={(itemId, key, value) => store.dispatch({ type: 'setProperty', itemId, key, value })}
      onSeek={vi.fn()}
    />,
  );

describe('A9 caption look and position', () => {
  it('offers the look chips and the 3x3 position pad', () => {
    panel(createEditorStore({ timelineId: 't', projectId: 'p', doc: captionsDoc(), revision: 1 }));
    expect(screen.getByTestId('caption-look-picker')).toBeTruthy();
    expect(screen.getByTestId('caption-look-bold')).toBeTruthy();
    expect(screen.getByTestId('caption-position-topLeft')).toBeTruthy();
  });

  it('apply-the-look writes look and position on every caption and the values survive a reload', () => {
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: captionsDoc(), revision: 1 });
    panel(store);
    fireEvent.click(screen.getByTestId('caption-look-bold'));
    fireEvent.click(screen.getByTestId('caption-position-topLeft'));
    fireEvent.click(screen.getByTestId('subtitles-apply-look'));
    const reloaded = JSON.parse(JSON.stringify(store.getState().doc)) as EditTimeline;
    for (const item of reloaded.tracks.flatMap((t) => t.items)) {
      expect(item).toMatchObject({ look: 'bold', position: 'topLeft' });
    }
  });

  it('a per-caption look select writes that caption only', () => {
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: captionsDoc(), revision: 1 });
    panel(store);
    fireEvent.click(screen.getAllByRole('combobox', { name: 'Caption look' })[0]);
    fireEvent.click(screen.getByRole('option', { name: /bold/i }));
    const reloaded = JSON.parse(JSON.stringify(store.getState().doc)) as EditTimeline;
    const items = reloaded.tracks.flatMap((t) => t.items);
    expect(items.find((i) => i.id === 'k1')).toMatchObject({ look: 'bold' });
    expect((items.find((i) => i.id === 'k2') as { look?: string }).look).toBeUndefined();
  });
});
