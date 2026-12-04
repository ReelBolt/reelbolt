/** @vitest-environment jsdom */
import React, { useCallback } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, renderHook, screen } from '@testing-library/react';
import { createEditorStore, undoStep, useEditorStore, type EditorStore } from '@/lib/editing/store';
import { standardDoc } from '@/lib/editing/__tests__/fixtures';
import { linkedOpsForNudge } from '@/lib/editing/link';
import type { MediaClip } from '@/lib/editing/types';
import { defaultSpeedRamp, defaultWhip, rampWithAverage } from '@/lib/editing/clip-depth';
import { renderWithI18n, ensureMatchMedia } from '@/test/i18n';
import { InspectorPanel } from '../panels/InspectorPanel';
import { ClipSheetBody } from '../phone/ClipSheet';
import { usePhoneActions } from '../phone/usePhoneActions';
import { UndoSnackbar, resetUndoSnackbar } from '../phone/UndoSnackbar';
import { resetSheetHistory } from '../phone/sheet-history';
import { useTimelineEditing } from '../timeline/useTimelineEditing';

beforeEach(() => {
  resetSheetHistory();
  ensureMatchMedia();
  (globalThis as { ResizeObserver?: unknown }).ResizeObserver ??= class {
    observe() {}
    unobserve() {}
    disconnect() {}
  };
});
afterEach(async () => {
  cleanup();
  await new Promise((r) => setTimeout(r, 60));
  resetUndoSnackbar();
});

function Chart({ store }: { store: EditorStore }) {
  const doc = useEditorStore(store, (s) => s.doc);
  const ui = useEditorStore(store, (s) => s.ui);
  const split = useCallback(() => {}, []);
  const nudge = useCallback((d: number) => store.dispatchBatch(linkedOpsForNudge(store.getState().doc, store.getState().ui.selection, d), 'Nudge'), [store]);
  const editing = useTimelineEditing({ store, readOnly: false, doc, pool: undefined, split, openInspector: () => {}, openReplace: () => {} });
  const actions = usePhoneActions({
    store, doc, ui, readOnly: false, editing, split, nudge,
    extractAudio: () => {}, undo: () => void undoStep(store), addMarker: () => {},
    setInOut: (m) => store.setInOutMarks(m, { persist: false }),
    selectMode: false, setSelectMode: () => {}, sourceSizeFor: () => ({ width: 1920, height: 1080 }),
  });
  return (
    <>
      <ClipSheetBody actions={actions} />
      <UndoSnackbar />
    </>
  );
}

const make = () => createEditorStore({ timelineId: 't', projectId: 'p', doc: standardDoc(), revision: 1 });
const clipOf = (store: EditorStore, id: string) => store.getState().doc.tracks.flatMap((t) => t.items).find((i) => i.id === id) as MediaClip;
const select = (store: EditorStore) => act(() => store.setUi({ selection: ['c1'] }));
const type = (testId: string, value: string) => {
  const box = screen.getByTestId(testId);
  fireEvent.change(box, { target: { value } });
  fireEvent.blur(box);
};

describe('the Simple shell clip sheet', () => {
  it('reaches both controls once', () => {
    const store = make();
    renderWithI18n(<Chart store={store} />);
    select(store);
    expect(screen.getByTestId('speed-ramp-control')).toBeTruthy();
    expect(screen.getByTestId('whips-control')).toBeTruthy();
  });

  it('writes a speed ramp and a whip as one undo step each', () => {
    const store = make();
    renderWithI18n(<Chart store={store} />);
    select(store);
    const before = store.getState().cursor;
    fireEvent.click(screen.getByTestId('speed-ramp-toggle'));
    expect(store.getState().cursor).toBe(before + 1);
    expect(clipOf(store, 'c1').speedRamp).toStrictEqual(defaultSpeedRamp(1));
    fireEvent.click(screen.getByTestId('whip-out-toggle'));
    expect(store.getState().cursor).toBe(before + 2);
    expect(clipOf(store, 'c1').whips).toStrictEqual([defaultWhip('out')]);
    fireEvent.click(screen.getByTestId('whip-in-toggle'));
    expect(clipOf(store, 'c1').whips).toStrictEqual([defaultWhip('in'), defaultWhip('out')]);
    act(() => { store.undo(); });
    expect(clipOf(store, 'c1').whips).toStrictEqual([defaultWhip('out')]);
  });

  it('keeps the pair averaging to the clip rate and refuses a pair that would leave the bounds', () => {
    const store = make();
    renderWithI18n(<Chart store={store} />, { locale: 'en' });
    select(store);
    fireEvent.click(screen.getByTestId('speed-ramp-toggle'));
    type('speed-ramp-from', '0.2');
    expect(clipOf(store, 'c1').speedRamp).toStrictEqual({ fromRate: 0.2, toRate: 1.8, easing: 'linear' });
    const before = store.getState().cursor;
    type('speed-ramp-from', '16');
    expect(store.getState().cursor).toBe(before);
    expect(screen.getByTestId('phone-sheet-problem').textContent).toContain('between 0.1× and 16×');
  });

  it('clamps the whip fields to the validator bounds', () => {
    const store = make();
    renderWithI18n(<Chart store={store} />);
    select(store);
    fireEvent.click(screen.getByTestId('whip-out-toggle'));
    type('whip-out-frames', '999');
    expect(clipOf(store, 'c1').whips?.[0].frames).toBe(120);
    type('whip-out-sigma', '500');
    expect(clipOf(store, 'c1').whips?.[0].blurSigma).toBe(128);
    type('whip-out-from', '9');
    expect(clipOf(store, 'c1').whips?.[0].fromOffset).toBe(4);
  });
});

describe('the Full shell inspector', () => {
  const inspect = (onSetProperty: (id: string, key: string, value: unknown) => void) =>
    renderWithI18n(
      <InspectorPanel
        doc={standardDoc()}
        selection={['c1']}
        rate={{ num: 30, den: 1 }}
        readOnly={false}
        onSetProperty={onSetProperty as never}
        playheadFrame={0}
      />,
      { locale: 'en' },
    );

  it('reaches both controls once and writes them through setProperty', () => {
    const onSet = vi.fn();
    inspect(onSet);
    expect(screen.getByTestId('speed-ramp-control')).toBeTruthy();
    expect(screen.getByTestId('whips-control')).toBeTruthy();
    fireEvent.click(screen.getByTestId('speed-ramp-toggle'));
    expect(onSet).toHaveBeenCalledWith('c1', 'speedRamp', defaultSpeedRamp(1), 'Speed ramp');
    fireEvent.click(screen.getByTestId('whip-out-toggle'));
    expect(onSet).toHaveBeenCalledWith('c1', 'whips', [defaultWhip('out')], 'Whips');
  });

  it('writes the picked rate pair', () => {
    expect(rampWithAverage({ fromRate: 0.5, toRate: 1.5, easing: 'linear' }, 'from', 0.2, 1)).toStrictEqual({ fromRate: 0.2, toRate: 1.8, easing: 'linear' });
    expect(rampWithAverage({ fromRate: 0.5, toRate: 1.5, easing: 'easeIn' }, 'to', 1.5, 1)).toStrictEqual({ fromRate: 0.75, toRate: 1.5, easing: 'easeIn' });
    expect(rampWithAverage({ fromRate: 0.5, toRate: 1.5, easing: 'linear' }, 'from', 16, 1)).toBeNull();
  });

  it('the clip menu opens the inspector at each control', () => {
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: standardDoc(), revision: 1 });
    act(() => store.setUi({ selection: ['c1'], workspace: 'edit' }));
    const openInspector = vi.fn();
    const { result } = renderHook(() =>
      useTimelineEditing({ store, readOnly: false, doc: store.getState().doc, pool: undefined, split: () => {}, openInspector, openReplace: () => {} }),
    );
    const items = result.current.items();
    expect(items.find((entry) => entry.id === 'speed-ramp')?.label).toBe('Speed ramp');
    expect(items.find((entry) => entry.id === 'whip')?.label).toBe('Whip');
    items.find((entry) => entry.id === 'speed-ramp')?.run();
    items.find((entry) => entry.id === 'whip')?.run();
    expect(openInspector).toHaveBeenCalledTimes(2);

    act(() => store.setUi({ selection: ['a1'] }));
    expect(result.current.items().find((entry) => entry.id === 'whip')?.unavailable).toBe('Whips need a clip on a video track.');
  });
});
