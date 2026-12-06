/** @vitest-environment jsdom */
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { createEditorStore, useEditorStore, type EditorStore } from '@/lib/editing/store';
import { doc as makeDoc, media, track } from '@/lib/editing/__tests__/fixtures';
import type { EditTimeline, MediaClip } from '@/lib/editing/types';
import { usePhoneActions } from '../usePhoneActions';
import { ClipVolumeSection } from '../ClipSheet';

beforeEach(() => {
  window.localStorage.clear();
  (globalThis as { ResizeObserver?: unknown }).ResizeObserver ??= class {
    observe() {}
    unobserve() {}
    disconnect() {}
  };
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
});
afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

const linkedDoc = (audio?: 'mix' | 'muted'): EditTimeline =>
  makeDoc([
    track('v1', 'video', [media('p1', 0, 60, 0, { linkId: 'l1' })]),
    track('a1', 'audio', [media('s1', 0, 60, 0, { linkId: 'l1', ...(audio ? { audio } : {}) })]),
  ]);

function Harness({ store }: { store: EditorStore }) {
  const doc = useEditorStore(store, (s) => s.doc);
  const ui = useEditorStore(store, (s) => s.ui);
  const actions = usePhoneActions({
    store,
    doc,
    ui,
    readOnly: false,
    editing: {} as never,
    split: () => undefined,
    nudge: () => undefined,
    extractAudio: () => undefined,
    undo: () => undefined,
    addMarker: () => undefined,
    setInOut: () => undefined,
    selectMode: false,
    setSelectMode: () => undefined,
  });
  return (
    <MantineProvider>
      <ClipVolumeSection actions={actions} />
    </MantineProvider>
  );
}

const make = (d: EditTimeline) => {
  const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: d, revision: 1 });
  act(() => store.setUi({ selection: ['p1', 's1'] }));
  return store;
};
const at = (store: EditorStore, trackId: string) => store.getState().doc.tracks.find((t) => t.id === trackId)!.items[0] as MediaClip;

describe('T-053 #6 the phone mute writes the paired sound', () => {
  it('muting a picture clip mutes its linked sound, never the picture clip', () => {
    const store = make(linkedDoc());
    render(<Harness store={store} />);
    act(() => fireEvent.click(screen.getByTestId('phone-volume-audio-mute')));
    expect(at(store, 'a1').audio).toBe('muted');
    expect(at(store, 'v1').audio).toBeUndefined();
  });

  it('the button state is read from the resolved sound clip, and unmute writes it back to mix', () => {
    const store = make(linkedDoc('muted'));
    render(<Harness store={store} />);
    expect(screen.getByTestId('phone-volume-audio-mute').textContent).toBe('Unmute');
    act(() => fireEvent.click(screen.getByTestId('phone-volume-audio-mute')));
    expect(at(store, 'a1').audio).toBe('mix');
    expect(at(store, 'v1').audio).toBeUndefined();
  });
});
