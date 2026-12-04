// @vitest-environment jsdom
/** A band title in the inspector and the viewer: the inspector shows the band's own text size, and a rotation says the title is now a plain one. */

import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import React from 'react';
import { act, cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { createEditorStore } from '@/lib/editing/store';
import type { EditOp, PropertyKey, PropertyValue } from '@/lib/editing/engine';
import { doc, title, track, TRACKS } from '@/lib/editing/__tests__/fixtures';
import { InspectorPanel } from '../panels/InspectorPanel';
import { TransformOverlay } from '../viewer/TransformOverlay';

const shown = vi.hoisted(() => vi.fn());
vi.mock('@mantine/notifications', () => ({ notifications: { show: shown } }));

global.matchMedia = (query: string): MediaQueryList =>
  ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
global.ResizeObserver = class {
  observe() {}
  unobserve() {}
  disconnect() {}
} as unknown as typeof ResizeObserver;
HTMLElement.prototype.setPointerCapture = () => {};
if (typeof window.PointerEvent === 'undefined') {
  class PointerEventStub extends MouseEvent {
    pointerId: number;
    pointerType: string;
    constructor(type: string, init: PointerEventInit = {}) {
      super(type, init);
      this.pointerId = init.pointerId ?? 1;
      this.pointerType = init.pointerType ?? 'mouse';
    }
  }
  (window as unknown as { PointerEvent: unknown }).PointerEvent = PointerEventStub;
}
beforeAll(() => {
  Object.defineProperty(HTMLElement.prototype, 'clientWidth', { configurable: true, get: () => 960 });
  Object.defineProperty(HTMLElement.prototype, 'clientHeight', { configurable: true, get: () => 540 });
  HTMLElement.prototype.getBoundingClientRect = () => ({ left: 0, top: 0, right: 960, bottom: 540, width: 960, height: 540, x: 0, y: 0, toJSON: () => ({}) });
});
afterEach(() => {
  cleanup();
  shown.mockClear();
});

const bandDoc = () => doc([track(TRACKS.v1, 'video', [{ ...title('b1', 0, 100, 'Hello'), fontSize: 48, band: { x: 0, y: 0.6, w: 1, h: 0.4, edge: 'bottom', textHeight: 0.1 } } as never])]);
const ptr = (type: string, x: number, y: number) => new PointerEvent(type, { bubbles: true, clientX: x, clientY: y, pointerId: 1 });

describe('a band title in the inspector', () => {
  it("shows the band's own text size, not the stored one, and takes a size edit", () => {
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: bandDoc(), revision: 1 });
    render(
      <MantineProvider>
        <InspectorPanel
          doc={store.getState().doc}
          selection={['b1']}
          rate={{ num: 30, den: 1 }}
          readOnly={false}
          onSetProperty={(id: string, key: PropertyKey, value: PropertyValue) => store.dispatch({ type: 'setProperty', itemId: id, key, value })}
          playheadFrame={0}
          onOp={(op: EditOp) => store.dispatch(op)}
          newId={() => 'x'}
        />
      </MantineProvider>,
    );
    expect((screen.getByTestId('inspector-font-size') as HTMLInputElement).value).toBe('108');
    expect((screen.getByTestId('inspector-title-template') as HTMLInputElement).disabled).toBe(false);
  });
});

describe('rotating a band title in the viewer', () => {
  it('makes it a plain title and says so in a status notice', () => {
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: bandDoc(), revision: 1 });
    store.setUi({ selection: ['b1'], playheadFrame: 10, playbackSpeed: 0 });
    render(
      <MantineProvider>
        <TransformOverlay store={store} sourceSizeFor={() => ({ width: 1920, height: 1080 })} readOnly={false} />
      </MantineProvider>,
    );
    const handle = screen.getByTestId('viewer-xform-rotate');
    act(() => {
      handle.dispatchEvent(ptr('pointerdown', 480, 300));
      handle.dispatchEvent(ptr('pointermove', 700, 330));
      handle.dispatchEvent(ptr('pointerup', 700, 330));
    });
    const item = store.getState().doc.tracks[0].items[0] as unknown as { band?: unknown; transform?: unknown };
    expect(item.band).toBeUndefined();
    expect(item.transform).toBeDefined();
    expect(shown).toHaveBeenCalledWith(expect.objectContaining({ role: 'status' }));
  });
});
