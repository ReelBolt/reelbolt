/** A4 seam transition: the picker puts a transition on the cut and the editor retypes it, both as document ops. */
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { TransitionEditor, TransitionPicker } from '../clip-depth/TransitionPicker';
import { addTransitionOp, findSeams } from '@/lib/editing/clip-depth';
import { applyAll, type EditOp } from '@/lib/editing/engine';
import { createEditorStore } from '@/lib/editing/store';
import { doc, media, track } from '@/lib/editing/__tests__/fixtures';
import type { EditTimeline } from '@/lib/editing/types';

global.matchMedia = (query: string): MediaQueryList =>
  ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
class ResizeObserverStub {
  observe() {}
  unobserve() {}
  disconnect() {}
}
global.ResizeObserver = ResizeObserverStub as unknown as typeof ResizeObserver;
Element.prototype.scrollIntoView = vi.fn();

afterEach(() => cleanup());
const wrap = (ui: React.ReactElement) => render(<MantineProvider>{ui}</MantineProvider>);

const seamDoc = (): EditTimeline => doc([track('v1', 'video', [media('c1', 0, 60), media('c2', 60, 120, 30)])]);

describe('A4 the seam transition picker', () => {
  it('adds the picked word and length to the cut as one addTransition op', () => {
    const d = seamDoc();
    const seam = findSeams(d)[0];
    const onApply = vi.fn();
    wrap(<TransitionPicker doc={d} seam={seam} rate={{ num: 30, den: 1 }} readOnly={false} newId={() => 'tr1'} onApply={onApply} />);
    fireEvent.click(screen.getByTestId('transition-word-fadeblack'));
    fireEvent.click(screen.getByTestId('transition-seconds-1'));
    fireEvent.click(screen.getByTestId('transition-add'));
    expect(onApply).toHaveBeenCalledTimes(1);
    const ops = onApply.mock.calls[0][0] as EditOp[];
    expect(ops).toHaveLength(1);
    expect(ops[0]).toMatchObject({
      type: 'addTransition',
      afterItemId: 'c1',
      transition: { id: 'tr1', transitionType: 'fadeblack', name: 'Dip to black' },
      framesBefore: 15,
      framesAfter: 15,
    });
  });

  it('the added transition survives a reload as the document field the engine reads', () => {
    const d = seamDoc();
    const seam = findSeams(d)[0];
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: d, revision: 1 });
    wrap(
      <TransitionPicker
        doc={d}
        seam={seam}
        rate={{ num: 30, den: 1 }}
        readOnly={false}
        newId={() => 'tr1'}
        onApply={(ops, label) => store.dispatchBatch(ops, label)}
      />,
    );
    fireEvent.click(screen.getByTestId('transition-word-wipeleft'));
    fireEvent.click(screen.getByTestId('transition-add'));
    const reloaded = JSON.parse(JSON.stringify(store.getState().doc)) as EditTimeline;
    const saved = reloaded.tracks[0].items.find((i) => i.type === 'transition');
    expect(saved).toMatchObject({ transitionType: 'wipeleft', name: 'Wipe left' });
  });
});

describe('C2 the seam audio ramp', () => {
  const withTransition = () => {
    const d = seamDoc();
    const seam = findSeams(d)[0];
    const add = addTransitionOp(seam, { transitionType: 'dissolve', frames: 30 }, () => 'tr1');
    if ('reason' in add) throw new Error(add.reason);
    const applied = applyAll(d, [add.op]);
    const transition = applied.tracks[0].items.find((i) => i.type === 'transition');
    if (!transition || transition.type !== 'transition') throw new Error('fixture has no transition');
    return { doc: applied, transition };
  };

  it('offers the ramp on an existing transition only, never on the add picker', () => {
    const { transition } = withTransition();
    wrap(<TransitionEditor transition={transition} cutFrame={60} readOnly={false} onApply={vi.fn()} />);
    expect(screen.getByRole('combobox', { name: 'Audio ramp' })).toBeTruthy();
    cleanup();
    const fresh = seamDoc();
    wrap(<TransitionPicker doc={fresh} seam={findSeams(fresh)[0]} rate={{ num: 30, den: 1 }} readOnly={false} newId={() => 'tr2'} onApply={vi.fn()} />);
    expect(screen.queryByTestId('transition-audio-ramp')).toBeNull();
  });

  it('picking Crossfade writes exactly one setProperty with the catalogue word, and a reload keeps it', () => {
    const { doc: d, transition } = withTransition();
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: d, revision: 1 });
    const apply = vi.fn((ops: EditOp[], label: string) => store.dispatchBatch(ops, label));
    wrap(<TransitionEditor transition={transition} cutFrame={60} readOnly={false} onApply={apply} />);
    fireEvent.click(screen.getByRole('combobox', { name: 'Audio ramp' }));
    fireEvent.click(screen.getByRole('option', { name: 'Crossfade' }));
    expect(apply).toHaveBeenCalledTimes(1);
    expect(apply.mock.calls[0][0]).toEqual([{ type: 'setProperty', itemId: 'tr1', key: 'audioRamp', value: 'crossfade' }]);
    const reloaded = JSON.parse(JSON.stringify(store.getState().doc)) as EditTimeline;
    expect(reloaded.tracks[0].items.find((i) => i.id === 'tr1')).toMatchObject({ audioRamp: 'crossfade' });
  });

  it('picking None writes the catalogue\'s explicit none word, not null (which would inherit)', () => {
    const { doc: d } = withTransition();
    const withRamp = applyAll(d, [{ type: 'setProperty', itemId: 'tr1', key: 'audioRamp', value: 'dipToSilence' } as EditOp]);
    const ramped = withRamp.tracks[0].items.find((i) => i.id === 'tr1');
    if (!ramped || ramped.type !== 'transition') throw new Error('fixture has no transition');
    const apply = vi.fn();
    wrap(<TransitionEditor transition={ramped} cutFrame={60} readOnly={false} onApply={apply} />);
    fireEvent.click(screen.getByRole('combobox', { name: 'Audio ramp' }));
    fireEvent.click(screen.getByRole('option', { name: 'None' }));
    expect(apply.mock.calls[0][0]).toEqual([{ type: 'setProperty', itemId: 'tr1', key: 'audioRamp', value: 'none' }]);
  });

  it('shows Inherit for an absent ramp, and picking None then writes the explicit word in one action', () => {
    const { transition } = withTransition();
    const apply = vi.fn();
    wrap(<TransitionEditor transition={transition} cutFrame={60} readOnly={false} onApply={apply} />);
    const select = screen.getByRole('combobox', { name: 'Audio ramp' }) as HTMLInputElement;
    expect(select.value).toBe('Inherit (program)');
    fireEvent.click(select);
    fireEvent.click(screen.getByRole('option', { name: 'None' }));
    expect(apply).toHaveBeenCalledTimes(1);
    expect(apply.mock.calls[0][0]).toEqual([{ type: 'setProperty', itemId: 'tr1', key: 'audioRamp', value: 'none' }]);
  });

  it('picking Inherit from an explicit word writes null', () => {
    const { transition } = withTransition();
    const apply = vi.fn();
    wrap(<TransitionEditor transition={{ ...transition, audioRamp: 'crossfade' }} cutFrame={60} readOnly={false} onApply={apply} />);
    fireEvent.click(screen.getByRole('combobox', { name: 'Audio ramp' }));
    fireEvent.click(screen.getByRole('option', { name: 'Inherit (program)' }));
    expect(apply.mock.calls[0][0]).toEqual([{ type: 'setProperty', itemId: 'tr1', key: 'audioRamp', value: null }]);
  });

  it('undo removes the ramp and redo puts it back', () => {
    const { doc: d, transition } = withTransition();
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: d, revision: 1 });
    wrap(<TransitionEditor transition={transition} cutFrame={60} readOnly={false} onApply={(ops, label) => store.dispatchBatch(ops, label)} />);
    fireEvent.click(screen.getByRole('combobox', { name: 'Audio ramp' }));
    fireEvent.click(screen.getByRole('option', { name: 'Dip to silence' }));
    const rampOf = () => store.getState().doc.tracks[0].items.find((i) => i.id === 'tr1');
    expect(rampOf()).toMatchObject({ audioRamp: 'dipToSilence' });
    expect(store.undo()).toBe(true);
    expect((rampOf() as { audioRamp?: string }).audioRamp).toBeUndefined();
    expect(store.redo()).toBe(true);
    expect(rampOf()).toMatchObject({ audioRamp: 'dipToSilence' });
  });
});

describe('A4 editing an existing transition', () => {
  it('retypes the word through setProperty and the new word is in the reloaded document', () => {
    const d = seamDoc();
    const seam = findSeams(d)[0];
    const add = addTransitionOp(seam, { transitionType: 'dissolve', frames: 30 }, () => 'tr1');
    if ('reason' in add) throw new Error(add.reason);
    const withTransition = applyAll(d, [add.op]);
    const transition = withTransition.tracks[0].items.find((i) => i.type === 'transition');
    if (!transition || transition.type !== 'transition') throw new Error('fixture has no transition');
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: withTransition, revision: 1 });
    const apply = vi.fn((ops: EditOp[], label: string) => store.dispatchBatch(ops, label));
    wrap(<TransitionEditor transition={transition} cutFrame={60} readOnly={false} onApply={apply} />);
    fireEvent.click(screen.getByTestId('transition-word-fadeblack'));
    expect(apply.mock.calls[0][0]).toEqual([
      { type: 'setProperty', itemId: 'tr1', key: 'transitionType', value: 'fadeblack' },
      { type: 'setProperty', itemId: 'tr1', key: 'name', value: 'Dip to black' },
    ]);
    const reloaded = JSON.parse(JSON.stringify(store.getState().doc)) as EditTimeline;
    expect(reloaded.tracks[0].items.find((i) => i.id === 'tr1')).toMatchObject({ transitionType: 'fadeblack', name: 'Dip to black' });
  });
});
