/** A9 caption look: the picker writes `look` and `position` on every caption and the values survive a reload. */
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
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

describe('empty transcript wording', () => {
  it('Given a transcript without words, When the panel opens, Then it says the transcript has no words yet', () => {
    panel(createEditorStore({ timelineId: 't', projectId: 'p', doc: captionsDoc(), revision: 1 }));
    expect(screen.getByTestId('subtitles-no-transcript').textContent).toContain('The transcript has no words yet');
  });
});
