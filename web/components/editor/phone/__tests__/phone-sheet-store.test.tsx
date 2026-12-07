/** @vitest-environment jsdom */
import React, { useCallback, useState } from 'react';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { createEditorStore, undoStep, useEditorStore, type EditorStore } from '@/lib/editing/store';
import { standardDoc } from '@/lib/editing/__tests__/fixtures';
import { useTimelineEditing } from '../../timeline/useTimelineEditing';
import { PhoneActionBar } from '../PhoneActionBar';
import { BottomSheet, type SheetDetent } from '../BottomSheet';
import { openPhoneSheet, closePhoneSheet, resetPhoneSheet, useOpenPhoneSheet } from '../phone-sheet-store';
import { usePhoneActions } from '../usePhoneActions';

beforeEach(() => {
  resetPhoneSheet();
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
  resetPhoneSheet();
});

function Harness({ store }: { store: EditorStore }) {
  const doc = useEditorStore(store, (s) => s.doc);
  const ui = useEditorStore(store, (s) => s.ui);
  const [selectMode, setSelectMode] = useState(false);
  const split = useCallback(() => undefined, []);
  const editing = useTimelineEditing({ store, readOnly: false, doc, pool: undefined, split, openInspector: () => undefined, openReplace: () => undefined });
  const actions = usePhoneActions({
    store,
    doc,
    ui,
    readOnly: false,
    editing,
    split,
    nudge: () => undefined,
    extractAudio: () => undefined,
    undo: () => void undoStep(store),
    addMarker: () => undefined,
    setInOut: () => undefined,
    selectMode,
    setSelectMode,
  });
  return (
    <MantineProvider>
      <PhoneActionBar actions={actions} onAddMedia={() => undefined} />
    </MantineProvider>
  );
}

function EditorDrawer() {
  const id = useOpenPhoneSheet();
  const [detent, setDetent] = useState<SheetDetent>('half');
  return (
    <MantineProvider>
      <BottomSheet opened={id === 'edit'} onClose={() => closePhoneSheet('edit')} title="Edit" detent={detent} onDetentChange={setDetent} testId="phone-sheet">
        <span>inspector</span>
      </BottomSheet>
    </MantineProvider>
  );
}

const make = () => {
  const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: standardDoc(), revision: 1 });
  act(() => store.setUi({ selection: ['c1'] }));
  return store;
};

describe('T-053 #7 one phone drawer owner', () => {
  it('opening the editor drawer closes the action sheet, and the other way round', () => {
    render(<><Harness store={make()} /><EditorDrawer /></>);
    act(() => fireEvent.click(screen.getByTestId('phone-action-more')));
    expect(screen.getByTestId('phone-action-sheet-more')).toBeTruthy();
    expect(screen.queryByTestId('phone-sheet')).toBeNull();

    act(() => openPhoneSheet('edit'));
    expect(screen.getByTestId('phone-sheet')).toBeTruthy();
    expect(screen.queryByTestId('phone-action-sheet-more')).toBeNull();

    act(() => openPhoneSheet('bar:more'));
    expect(screen.getByTestId('phone-action-sheet-more')).toBeTruthy();
    expect(screen.queryByTestId('phone-sheet')).toBeNull();
  });

  it('only one action sheet is open at a time', () => {
    render(<Harness store={make()} />);
    act(() => fireEvent.click(screen.getByTestId('phone-action-more')));
    act(() => fireEvent.click(screen.getByTestId('phone-more-clip')));
    expect(screen.queryByTestId('phone-action-sheet-more')).toBeNull();
    expect(screen.getAllByTestId('phone-action-sheet-clip')).toHaveLength(1);
  });
});
