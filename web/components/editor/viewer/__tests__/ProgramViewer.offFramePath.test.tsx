// @vitest-environment jsdom
/**
 * The program viewer leaves the per-frame path: while playing it re-renders at the badge rate (4 Hz), not per presented
 * frame, and a playhead the session did not report still reaches the session as a seek (PA-8) through a plain
 * store subscription.
 */

import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { MissingLayer, PreviewSession } from '@/lib/editing/preview';
import { ZERO_STATS } from '@/lib/editing/preview';
import { doc, media, track } from '@/lib/editing/__tests__/fixtures';
import type { EditTimeline } from '@/lib/editing/types';

interface ScriptedSession extends PreviewSession {
  seeks: number[];
  plays: number[];
  invalidations: number;
  /** The session presents `frame` while playing (the render tick). */
  tick(frame: number): void;
  /** The session pauses itself at the end of the timeline. */
  end(): void;
  setMissing(next: MissingLayer[]): void;
}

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

let current: ScriptedSession | null = null;

function scriptedSession(): ScriptedSession {
  let frame = 0;
  let speed = 0;
  let missing: MissingLayer[] = [];
  const listeners = new Set<() => void>();
  const notify = () => listeners.forEach((l) => l());
  const session: ScriptedSession = {
    kind: 'live',
    reason: null,
    seeks: [],
    plays: [],
    invalidations: 0,
    seek(next) {
      session.seeks.push(next);
      frame = next;
      notify();
    },
    play(next) {
      session.plays.push(next);
      speed = next;
      notify();
    },
    pause() {
      speed = 0;
      notify();
    },
    currentFrame: () => frame,
    isPlaying: () => speed !== 0,
    stats: () => ZERO_STATS,
    missingLayers: () => missing,
    subscribe(listener) {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    invalidate() {
      session.invalidations += 1;
    },
    dispose() {
      listeners.clear();
    },
    tick(next) {
      frame = next;
      notify();
    },
    end() {
      speed = 0;
      notify();
    },
    setMissing(next) {
      missing = next;
      notify();
    },
  };
  return session;
}

vi.mock('@/lib/editing/preview', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/lib/editing/preview')>();
  return {
    ...actual,
    hasWebCodecs: () => true,
    createPreviewSession: () => {
      current = scriptedSession();
      return current;
    },
  };
});

import { ProgramViewer } from '../ProgramViewer';
import { LivePlayhead, VIEWER_BADGE_MAX_HZ, createPlayheadSource } from '../../shell/LivePlayhead';
import { createEditorStore } from '@/lib/editing/store/editor-store';

const timeline: EditTimeline = doc([track('v1', 'video', [media('c1', 0, 300)])]);
const flags = () => ({ locked: false, enabled: true, mute: false, solo: false });

function setup(resolution: { value: 'half' | 'full' } = { value: 'half' }) {
  const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: timeline, revision: 1 });
  const commits = { count: 0 };
  const onFrame = (frame: number) => store.setUi({ playheadFrame: frame });
  const playhead = createPlayheadSource(store);
  const tree = () => (
    <MantineProvider>
      <LivePlayhead store={store} maxHz={VIEWER_BADGE_MAX_HZ}>
        {(livePlayhead) => (
          <React.Profiler id="viewer" onRender={() => { commits.count += 1; }}>
            <ProgramViewer
              doc={timeline}
              getDoc={() => timeline}
              flags={flags}
              proxyUrlFor={() => '/p'}
              playheadFrame={livePlayhead}
              playhead={playhead}
              speed={store.getState().ui.playbackSpeed}
              playbackResolution={resolution.value}
              forceFallback={false}
              onStats={() => undefined}
              onFrame={onFrame}
              onEnded={() => undefined}
            />
          </React.Profiler>
        )}
      </LivePlayhead>
    </MantineProvider>
  );
  return { store, commits, tree };
}

describe('ProgramViewer off the per-frame path', () => {
  beforeEach(() => {
    current = null;
  });
  afterEach(() => cleanup());

  it('does not commit once per presented frame while playing', () => {
    const { store, commits, tree } = setup();
    const view = render(tree());
    act(() => store.setUi({ playbackSpeed: 1 }));
    view.rerender(tree());
    const before = commits.count;
    for (let frame = 1; frame <= 60; frame++) act(() => current!.tick(frame));
    expect(store.getState().ui.playheadFrame).toBe(60);
    expect(commits.count - before).toBeLessThanOrEqual(8);
  });

  it('a playhead the session did not report reaches the session; its own frames do not', () => {
    const { store, tree } = setup();
    const view = render(tree());
    act(() => store.setUi({ playbackSpeed: 1 }));
    view.rerender(tree());
    act(() => current!.tick(10));
    const seeksBefore = current!.seeks.length;
    expect(store.getState().ui.playheadFrame).toBe(10);
    expect(current!.seeks.length).toBe(seeksBefore);
    act(() => store.setUi({ playheadFrame: 200 }));
    expect(current!.seeks.at(-1)).toBe(200);
    expect(current!.isPlaying()).toBe(true);
  });

  it('paused, a store playhead change scrubs the session exactly', () => {
    const { store, tree } = setup();
    render(tree());
    act(() => store.setUi({ playheadFrame: 77 }));
    expect(current!.currentFrame()).toBe(77);
  });

  it('Play from pause starts at the exact playhead, not the 4 Hz rounded one', () => {
    const { store, tree } = setup();
    const view = render(tree());
    act(() => store.setUi({ playheadFrame: 30 }));
    act(() => store.setUi({ playbackSpeed: 1 }));
    view.rerender(tree());
    expect(current!.seeks.at(-1)).toBe(30);
    expect(current!.plays).toEqual([1]);
  });

  it('a playhead and Play set together seek to the exact frame', () => {
    const { store, tree } = setup();
    const view = render(tree());
    act(() => store.setUi({ playheadFrame: 30, playbackSpeed: 1 }));
    view.rerender(tree());
    expect(current!.seeks.at(-1)).toBe(30);
    expect(current!.seeks).not.toContain(24);
  });

  it('a session re-created mid-play seeks to the exact playhead, not the 4 Hz rounded one', () => {
    const resolution: { value: 'half' | 'full' } = { value: 'half' };
    const { store, tree } = setup(resolution);
    const view = render(tree());
    act(() => store.setUi({ playheadFrame: 30, playbackSpeed: 1 }));
    view.rerender(tree());
    const first = current!;
    resolution.value = 'full';
    view.rerender(tree());
    expect(current).not.toBe(first);
    expect(current!.seeks[0]).toBe(30);
  });
});
