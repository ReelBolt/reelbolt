/** A13/A14/A16 event actions: the lane controller runs the menu's action and the document gets the program. */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, renderHook } from '@testing-library/react';
import { useEventsLaneController } from '../useEventsLaneController';
import { createEditorStore } from '@/lib/editing/store';
import { doc, media, track } from '@/lib/editing/__tests__/fixtures';
import type { LaneEvent } from '@/lib/editing/events/events-data';
import type { EditTimeline } from '@/lib/editing/types';

class ResizeObserverStub {
  observe() {}
  unobserve() {}
  disconnect() {}
}
(globalThis as unknown as { ResizeObserver: unknown }).ResizeObserver = ResizeObserverStub;

beforeEach(() => window.localStorage.clear());
afterEach(() => cleanup());

const base = (): EditTimeline => doc([track('v1', 'video', [media('c1', 0, 300)]), track('a1', 'audio', [media('a1c', 0, 300)])]);
const event = (frame = 90): LaneEvent => ({ key: `file:e3:${frame}`, fileId: 'file', eventId: 'e3', clipId: 'c1', trackId: 'v1', type: 'hit', frame, sourceSec: frame / 30, strength: 0.8, region: { x: 0.6, y: 0.4, w: 0.2, h: 0.2 } });

const harness = (d: EditTimeline) => {
  const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: d, revision: 1 });
  const { result } = renderHook(() =>
    useEventsLaneController({
      store,
      doc: d,
      projectId: 'p',
      timelineId: 't',
      readOnly: false,
      apply: (ops, label) => {
        store.dispatchBatch(ops, label);
        return true;
      },
      isLocked: () => false,
    }),
  );
  return { store, result };
};

describe('A14 flash through the events lane controller', () => {
  it('offers Flash and writes the generator clip the engine reads', () => {
    const { store, result } = harness(base());
    expect(result.current.actionsFor(event()).map((a) => a.id)).toContain('flash');
    result.current.run('flash', event());
    const reloaded = JSON.parse(JSON.stringify(store.getState().doc)) as EditTimeline;
    const items = reloaded.tracks.flatMap((t) => t.items);
    expect(items).toContainEqual(expect.objectContaining({ type: 'generatorClip', generatorConfig: { color: '#ffffff' }, recordIn: 90, recordOut: 93 }));
  });
});

describe('A16 cut-on-event through the events lane controller', () => {
  it('offers Cut here and splits the event clip at its frame', () => {
    const { store, result } = harness(base());
    expect(result.current.actionsFor(event()).map((a) => a.id)).toContain('cut');
    result.current.run('cut', event());
    const reloaded = JSON.parse(JSON.stringify(store.getState().doc)) as EditTimeline;
    expect(reloaded.tracks[0].items.map((i) => [i.recordIn, i.recordOut])).toEqual([
      [0, 90],
      [90, 300],
    ]);
  });
});

describe('A13 event move through the events lane controller', () => {
  it('offers Zoom here and writes transform keyframes on the clip', () => {
    const { store, result } = harness(base());
    expect(result.current.actionsFor(event()).map((a) => a.id)).toContain('zoom');
    result.current.run('zoom', event());
    const clip = store.getState().doc.tracks[0].items[0] as { transform?: { scale?: { keys?: unknown[] } } };
    expect(clip.transform?.scale?.keys?.length).toBeGreaterThan(0);
  });
});
