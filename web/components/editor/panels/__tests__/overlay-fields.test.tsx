import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { InspectorPanel } from '../InspectorPanel';
import { createEditorStore } from '@/lib/editing/store';
import { doc, media, track, TRACKS } from '@/lib/editing/__tests__/fixtures';
import type { EditTimeline, MediaClip, MediaOverlay } from '@/lib/editing/types';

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

function storeFor(overlay?: MediaOverlay) {
  const timeline = doc([track(TRACKS.v1, 'video', [media('c1', 0, 100, 0, overlay ? { overlay } : {})])]);
  return createEditorStore({ timelineId: 't', projectId: 'p', doc: timeline, revision: 1 });
}

function storeFrom(reloaded: EditTimeline) {
  return createEditorStore({ timelineId: 't', projectId: 'p', doc: reloaded, revision: 2 });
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

const clipOf = (store: ReturnType<typeof storeFor>) => store.getState().doc.tracks[0].items[0] as MediaClip;
const formInput = (value: string) => screen.getByTestId('inspector-overlay-form').querySelector(`input[value="${value}"]`) as HTMLInputElement;

describe('the per-clip overlay control', () => {
  it('marks a media clip as a card with ONE setProperty carrying the MediaOverlay field', () => {
    const store = storeFor();
    inspector(store);
    expect(screen.getByTestId('inspector-overlay-form')).toBeTruthy();
    fireEvent.click(formInput('card'));
    expect(clipOf(store).overlay).toEqual({ form: 'card', anchor: 'bottomRight', size: 0.3, opacity: 1, audio: 'mute' });
    expect(store.getState().history).toHaveLength(1);
    expect(store.getState().history[0].label).toBe('Overlay');
  });

  it('edits size, opacity and the pad anchor on the same document field', async () => {
    const store = storeFor({ form: 'pictureInPicture', anchor: 'topLeft', size: 0.3, opacity: 1, audio: 'mute' });
    inspector(store);
    fireEvent.change(screen.getByTestId('inspector-overlay-size'), { target: { value: '0.5' } });
    expect(clipOf(store).overlay?.size).toBe(0.5);
    fireEvent.change(screen.getByTestId('inspector-overlay-opacity'), { target: { value: '0.6' } });
    expect(clipOf(store).overlay?.opacity).toBe(0.6);
    fireEvent.click(screen.getByRole('combobox', { name: 'Position' }));
    fireEvent.click(await screen.findByRole('option', { name: 'Bottom right', hidden: true }));
    expect(clipOf(store).overlay?.anchor).toBe('bottomRight');
  });

  it('undo restores the overlay that was there before the change', () => {
    const prior: MediaOverlay = { form: 'card', anchor: 'topLeft', size: 0.4, opacity: 1, audio: 'mute' };
    const store = storeFor(prior);
    inspector(store);
    fireEvent.click(formInput('pictureInPicture'));
    expect(clipOf(store).overlay?.form).toBe('pictureInPicture');
    store.undo();
    expect(clipOf(store).overlay).toEqual(prior);
    store.redo();
    expect(clipOf(store).overlay?.form).toBe('pictureInPicture');
  });

  it('removing the overlay clears the field, and undo brings it back', () => {
    const prior: MediaOverlay = { form: 'card' };
    const store = storeFor(prior);
    inspector(store);
    fireEvent.click(formInput('none'));
    expect(clipOf(store).overlay ?? null).toBeNull();
    store.undo();
    expect(clipOf(store).overlay).toEqual(prior);
  });

  it('a saved document keeps the overlay when it is re-opened', () => {
    const store = storeFor({ form: 'card', anchor: 'bottomRight', size: 0.7, opacity: 0.5, audio: 'duck' });
    inspector(store);
    expect((screen.getByTestId('inspector-overlay-size') as HTMLInputElement).value).toBe('0.7');
    const saved = JSON.parse(JSON.stringify(store.getState().doc)) as EditTimeline;
    cleanup();
    const reopened = storeFrom(saved);
    inspector(reopened);
    expect(formInput('card').checked).toBe(true);
    expect((screen.getByTestId('inspector-overlay-size') as HTMLInputElement).value).toBe('0.7');
    expect(clipOf(reopened).overlay).toEqual({ form: 'card', anchor: 'bottomRight', size: 0.7, opacity: 0.5, audio: 'duck' });
  });
});
