import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { InspectorPanel } from '../InspectorPanel';
import { createEditorStore } from '@/lib/editing/store';
import { doc, media, track, TRACKS } from '@/lib/editing/__tests__/fixtures';
import type { EditTimeline } from '@/lib/editing/types';

Element.prototype.scrollIntoView = vi.fn();
global.matchMedia = (query: string): MediaQueryList =>
  ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
class ResizeObserverStub {
  observe() {}
  unobserve() {}
  disconnect() {}
}
(globalThis as unknown as { ResizeObserver: unknown }).ResizeObserver = ResizeObserverStub;
afterEach(cleanup);

function storeFor() {
  const timeline = doc([track(TRACKS.v1, 'video', [media('c1', 0, 100, 0, {})])]);
  return createEditorStore({ timelineId: 't', projectId: 'p', doc: timeline, revision: 1 });
}

function inspector(store: ReturnType<typeof storeFor>) {
  return render(
    <MantineProvider>
      <InspectorPanel
        doc={store.getState().doc}
        selection={['c1']}
        rate={{ num: 30, den: 1 }}
        readOnly={false}
        onSetProperty={(itemId, key, value, label) => store.dispatch({ type: 'setProperty', itemId, key, value }, label)}
        onOp={(op, label) => store.dispatch(op, label)}
      />
    </MantineProvider>,
  );
}

const aspectInput = (value: string) => screen.getByTestId('inspector-output-fit').querySelector(`input[value="${value}"]`) as HTMLInputElement;

describe('the output-fit control', () => {
  it('writes the document aspect policy through ONE setTimelineSettings op', () => {
    const store = storeFor();
    inspector(store);
    expect(screen.getByTestId('inspector-output-fit')).toBeTruthy();
    fireEvent.click(screen.getByText('Fill (crop)'));
    expect(store.getState().doc.settings.aspectPolicy).toBe('fill');
    expect(store.getState().history).toHaveLength(1);
    expect(store.getState().history[0].label).toBe('Output fit');
  });

  it('undo restores the prior aspect policy and redo applies it again', () => {
    const store = storeFor();
    inspector(store);
    fireEvent.click(screen.getByText('Stretch'));
    expect(store.getState().doc.settings.aspectPolicy).toBe('stretch');
    store.undo();
    expect(store.getState().doc.settings.aspectPolicy).toBe('fit');
    store.redo();
    expect(store.getState().doc.settings.aspectPolicy).toBe('stretch');
  });

  it('a saved document keeps the chosen fit when it is re-opened', () => {
    const store = storeFor();
    inspector(store);
    fireEvent.click(screen.getByText('Fill (crop)'));
    const saved = JSON.parse(JSON.stringify(store.getState().doc)) as EditTimeline;
    cleanup();
    const reopened = createEditorStore({ timelineId: 't', projectId: 'p', doc: saved, revision: 2 });
    inspector(reopened);
    expect(aspectInput('fill').checked).toBe(true);
    expect(reopened.getState().doc.settings.aspectPolicy).toBe('fill');
  });
});
