/**
 * @vitest-environment jsdom
 * N2 band title sub-fields in the inspector: each control writes one `setProperty`, survives a reload, and undo/redo invert.
 */

import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import React from 'react';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { createEditorStore } from '@/lib/editing/store';
import type { EditOp, PropertyKey, PropertyValue } from '@/lib/editing/engine';
import type { EditTimeline, TitleClip } from '@/lib/editing/types';
import { doc, title, track, TRACKS } from '@/lib/editing/__tests__/fixtures';
import { InspectorPanel } from '../panels/InspectorPanel';

vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }));

global.matchMedia = (query: string): MediaQueryList =>
  ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
global.ResizeObserver = class {
  observe() {}
  unobserve() {}
  disconnect() {}
} as unknown as typeof ResizeObserver;
HTMLElement.prototype.setPointerCapture = () => {};
Element.prototype.scrollIntoView = vi.fn();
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
afterEach(cleanup);

const bandDoc = (): EditTimeline => doc([track(TRACKS.v1, 'video', [{ ...title('b1', 0, 100, 'Hello'), band: { x: 0, y: 0.6, w: 1, h: 0.4, edge: 'bottom', textHeight: 0.1 } } as never])]);
const bandItem = (store: ReturnType<typeof createEditorStore>) => store.getState().doc.tracks.flatMap((t) => t.items).find((i) => i.id === 'b1') as TitleClip;

const renderInspector = (store: ReturnType<typeof createEditorStore>, d: EditTimeline = store.getState().doc) =>
  render(
    <MantineProvider>
      <InspectorPanel
        doc={d}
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

const makeStore = () => createEditorStore({ timelineId: 't', projectId: 'p', doc: bandDoc(), revision: 1 });
const choose = (label: string, option: string) => {
  fireEvent.click(screen.getByRole('combobox', { name: label }));
  fireEvent.click(screen.getByRole('option', { name: option }));
};
const typeAndBlur = (testId: string, value: string) => {
  const field = screen.getByTestId(testId);
  fireEvent.change(field, { target: { value } });
  fireEvent.blur(field);
};

describe('band title sub-fields in the inspector', () => {
  it('shows a control for every document field', () => {
    renderInspector(makeStore());
    for (const testId of ['inspector-title-subtext', 'inspector-title-band-edge', 'inspector-title-fade', 'inspector-title-size-policy', 'inspector-title-legibility', 'inspector-title-box-color', 'inspector-title-box-opacity', 'inspector-title-box-width', 'inspector-title-box-height']) {
      expect(screen.getByTestId(testId)).toBeTruthy();
    }
  });

  it('writes each field as one setProperty op', () => {
    const store = makeStore();
    renderInspector(store);
    const before = store.getState().cursor;

    typeAndBlur('inspector-title-subtext', 'A second line');
    expect(bandItem(store).subtext).toBe('A second line');
    expect(store.getState().cursor).toBe(before + 1);

    choose('Band edge', 'Top');
    expect(bandItem(store).band?.edge).toBe('top');
    expect(store.getState().cursor).toBe(before + 2);

    typeAndBlur('inspector-title-fade', '800');
    expect(bandItem(store).fadeMs).toBe(800);
    expect(store.getState().cursor).toBe(before + 3);

    choose('Text size', 'Fit the width');
    expect(bandItem(store).sizePolicy).toBe('fitWidth');
    expect(store.getState().cursor).toBe(before + 4);

    typeAndBlur('inspector-title-legibility', '12');
    expect(bandItem(store).legibilityFloor).toBe(0.12);
    expect(store.getState().cursor).toBe(before + 5);

    typeAndBlur('inspector-title-box-color', '#112233');
    expect(bandItem(store).box?.color).toBe('#112233');
    expect(store.getState().cursor).toBe(before + 6);

    typeAndBlur('inspector-title-box-opacity', '40');
    expect(bandItem(store).box?.opacity).toBe(0.4);
    expect(store.getState().cursor).toBe(before + 7);
  });

  it('keeps the values after a reload and undo/redo invert', () => {
    const store = makeStore();
    renderInspector(store);
    choose('Band edge', 'Top');
    typeAndBlur('inspector-title-fade', '1200');
    const reloaded = JSON.parse(JSON.stringify(store.getState().doc)) as EditTimeline;
    const reloadedTitle = reloaded.tracks.flatMap((t) => t.items).find((i) => i.id === 'b1') as TitleClip;
    expect(reloadedTitle.band?.edge).toBe('top');
    expect(reloadedTitle.fadeMs).toBe(1200);
    cleanup();
    renderInspector(store, reloaded);
    expect((screen.getByRole('combobox', { name: 'Band edge' }) as HTMLInputElement).value).toBe('Top');
    expect((screen.getByTestId('inspector-title-fade') as HTMLInputElement).value).toBe('1200');
    cleanup();
    store.undo();
    expect(bandItem(store).fadeMs).toBeUndefined();
    store.undo();
    expect(bandItem(store).band?.edge).toBe('bottom');
    store.redo();
    expect(bandItem(store).band?.edge).toBe('top');
    store.redo();
    expect(bandItem(store).fadeMs).toBe(1200);
  });
});
