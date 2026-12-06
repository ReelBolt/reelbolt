/** @vitest-environment jsdom */
import React, { useCallback } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { createEditorStore, useEditorStore, type EditorStore } from '@/lib/editing/store';
import { doc as makeDoc, media, track } from '@/lib/editing/__tests__/fixtures';
import type { EditTimeline, Track } from '@/lib/editing/types';
import { useTimelineCallbacks } from '../../workspace/useTimelineCallbacks';
import type { CommandsCtx } from '../../workspace/useCommands';
import { TrackHeaders } from '../../timeline/TrackHeaders';
import { AudioSheet } from '../AudioSheet';
import type { PhoneActions } from '../phone-actions';

beforeEach(() => {
  (globalThis as { ResizeObserver?: unknown }).ResizeObserver ??= class {
    observe() {}
    unobserve() {}
    disconnect() {}
  };
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
});
afterEach(() => cleanup());

const timeline = (): EditTimeline =>
  makeDoc([
    track('v1', 'video', [media('c1', 0, 60)]),
    track('v2', 'video', [media('c2', 0, 60)], { enabled: false, locked: true }),
    track('v3', 'video', []),
    track('v4', 'video', [], { enabled: false }),
    track('v5', 'video', []),
    track('a1', 'audio', [media('a1', 0, 60)]),
    track('a2', 'audio', [media('a2', 0, 60)], { enabled: false }),
    track('a3', 'audio', []),
    track('a4', 'audio', []),
  ]);

const emptyActions = (): PhoneActions => ({ readOnly: false, selection: [], clip: null }) as unknown as PhoneActions;

function Harness({ store }: { store: EditorStore }) {
  const doc = useEditorStore(store, (s) => s.doc);
  const ui = useEditorStore(store, (s) => s.ui);
  const dispatch = useCallback((op: never, label?: string) => store.dispatch(op, label), [store]);
  const callbacks = useTimelineCallbacks({
    store,
    selectMode: false,
    editing: { setSelectedGap: () => undefined },
    doc,
    ui,
    readOnly: false,
    dispatch,
    undo: () => undefined,
  } as unknown as CommandsCtx);
  const flags = useCallback((t: Track) => ({ ...store.effectiveTrackFlags(t), collapsed: false }), [store]);
  return (
    <MantineProvider>
      <AudioSheet
        doc={doc}
        readOnly={false}
        actions={emptyActions()}
        flags={flags}
        onToggle={callbacks.onToggleTrack}
        onApply={() => undefined}
        onGain={vi.fn()}
        voiceover={null}
      />
      <TrackHeaders
        doc={doc}
        ui={{ playheadFrame: 0, selection: new Set<string>(), inFrame: null, outFrame: null, trackFlags: flags, parityOf: () => 'faithful' as const, rationaleFrames: [] }}
        targetedTrackIds={[]}
        onToggle={callbacks.onToggleTrack}
        onTarget={() => undefined}
      />
    </MantineProvider>
  );
}

const make = (d: EditTimeline = timeline()) => createEditorStore({ timelineId: 't', projectId: 'p', doc: d, revision: 1 });
const trackById = (store: EditorStore, id: string) => store.getState().doc.tracks.find((t) => t.id === id)!;

describe('T-053 #1/#5 track enable on phone and desktop', () => {
  it('the phone Audio sheet writes track.enabled in both directions', () => {
    const store = make();
    expect(store.getState().doc.tracks).toHaveLength(9);
    render(<Harness store={store} />);
    const button = () => screen.getByTestId('phone-audio-enable-a1');
    expect(button().getAttribute('aria-label')).toBe('Disable a1');
    act(() => fireEvent.click(button()));
    expect(trackById(store, 'a1').enabled).toBe(false);
    expect(button().getAttribute('aria-label')).toBe('Enable a1');
    act(() => fireEvent.click(button()));
    expect(trackById(store, 'a1').enabled).toBe(true);
  });

  it('a disabled phone track is enabled directly, not via a long press', () => {
    const store = make();
    render(<Harness store={store} />);
    act(() => fireEvent.click(screen.getByTestId('phone-audio-enable-a2')));
    expect(trackById(store, 'a2').enabled).toBe(true);
  });

  it('the phone lists video tracks too and enables a disabled one in both directions', () => {
    const store = make();
    render(<Harness store={store} />);
    const button = () => screen.getByTestId('phone-track-enable-v4');
    expect(button().getAttribute('aria-label')).toBe('Enable v4');
    act(() => fireEvent.click(button()));
    expect(trackById(store, 'v4').enabled).toBe(true);
    expect(button().getAttribute('aria-label')).toBe('Disable v4');
    act(() => fireEvent.click(button()));
    expect(trackById(store, 'v4').enabled).toBe(false);
  });

  it('the desktop eye writes document enabled both ways, including a locked track', () => {
    const store = make();
    render(<Harness store={store} />);
    act(() => fireEvent.click(screen.getByTestId('track-enable-v1')));
    expect(trackById(store, 'v1').enabled).toBe(false);
    act(() => fireEvent.click(screen.getByTestId('track-enable-v1')));
    expect(trackById(store, 'v1').enabled).toBe(true);
    act(() => fireEvent.click(screen.getByTestId('track-enable-v2')));
    expect(trackById(store, 'v2').enabled).toBe(true);
  });
});
