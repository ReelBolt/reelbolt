/**
 * N29b4: one silence-trim control, reachable from both shells — the Simple shell's audio panel and
 * the Full shell's clip/selection menu. Both entries open the same dialog; neither is a second tool.
 */

import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, renderHook, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { AudioSheet } from '../phone/AudioSheet';
import { useTimelineEditing } from '../timeline/useTimelineEditing';
import { createEditorStore } from '@/lib/editing/store';
import { doc, media, track } from '@/lib/editing/__tests__/fixtures';
import type { PhoneActions } from '../phone/phone-actions';

class ResizeObserverStub {
  observe() {}
  unobserve() {}
  disconnect() {}
}
(globalThis as unknown as { ResizeObserver: unknown }).ResizeObserver = ResizeObserverStub;

beforeEach(() => {
  window.localStorage.clear();
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
});
afterEach(cleanup);

const document = () => doc([track('v1', 'video', [media('c1', 0, 300, 0)]), track('a1', 'audio', [media('a', 0, 300, 0)], { name: 'Sound' })]);
const actions = (): PhoneActions => ({ readOnly: false, selection: [], clip: null }) as unknown as PhoneActions;

describe('the silence-trim control in the Simple shell', () => {
  it('sits in the audio panel and opens the dialog', () => {
    const onSilenceTrim = vi.fn();
    render(
      <MantineProvider>
        <AudioSheet
          doc={document()}
          readOnly={false}
          actions={actions()}
          flags={() => ({ enabled: true, mute: false, solo: false, locked: false })}
          onToggle={vi.fn()}
          onApply={vi.fn()}
          onGain={vi.fn()}
          voiceover={null}
          onSilenceTrim={onSilenceTrim}
        />
      </MantineProvider>,
    );
    fireEvent.click(screen.getByTestId('phone-audio-silence-trim'));
    expect(onSilenceTrim).toHaveBeenCalledTimes(1);
  });
});

describe('the silence-trim control in the Full shell', () => {
  it('is one item on the clip/selection menu and opens the dialog', () => {
    const d = document();
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: d, revision: 1 });
    store.setUi({ selection: ['c1'], workspace: 'edit' });
    const openSilenceTrim = vi.fn();
    const { result } = renderHook(() => useTimelineEditing({ store, readOnly: false, doc: d, pool: undefined, split: () => {}, openInspector: () => {}, openReplace: () => {}, openSilenceTrim }));
    const item = result.current.items().find((entry) => entry.id === 'silence-trim');
    expect(item?.label).toBe('Trim silence...');
    expect(item?.unavailable).toBeUndefined();
    item?.run();
    expect(openSilenceTrim).toHaveBeenCalledTimes(1);
  });

  it('is the only silence-trim entry in the menu', () => {
    const d = document();
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: d, revision: 1 });
    store.setUi({ selection: ['c1'], workspace: 'edit' });
    const { result } = renderHook(() => useTimelineEditing({ store, readOnly: false, doc: d, pool: undefined, split: () => {}, openInspector: () => {}, openReplace: () => {}, openSilenceTrim: () => {} }));
    expect(result.current.items().filter((entry) => entry.id === 'silence-trim')).toHaveLength(1);
  });
});
