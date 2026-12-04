import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { PropertyKey, PropertyValue } from '@/lib/editing/engine';
import type { EditTimeline, InsertClip } from '@/lib/editing/types';
import { doc, track, TRACKS } from '@/lib/editing/__tests__/fixtures';
import { liveChords } from '@/lib/editing/keymap';
import { LiveChordsProvider } from '../../prefs/live-chords';
import { ComposeProperties } from '../ComposeProperties';
import type { ComposeEntryId } from '@/lib/editing/compose/entries';

vi.mock('@/lib/hooks/use-files', () => ({ useProjectFiles: () => ({ data: [{ id: 'f1', originalFileName: 'logo.png', mimeType: 'image/png' }] }) }));
vi.mock('@/lib/editing/api/analysis', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/lib/editing/api/analysis')>()), useTimelineAnalysis: () => ({ data: undefined, isLoading: false, error: undefined }) }));
vi.mock('@/lib/hooks/use-segmentation-tracks', () => ({ useSegmentationTracks: () => ({ lookup: () => undefined, version: 1 }) }));
vi.mock('../../viewer/Preview3s', () => ({ Preview3sButton: () => <button data-testid="preview-3s">Preview 3 s</button> }));

global.matchMedia = (query: string): MediaQueryList =>
  ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
(globalThis as unknown as { ResizeObserver: unknown }).ResizeObserver = class {
  observe() {}
  unobserve() {}
  disconnect() {}
};
afterEach(cleanup);

const IDENT = { topLeft: { x: 0, y: 0 }, topRight: { x: 1, y: 0 }, bottomRight: { x: 1, y: 1 }, bottomLeft: { x: 0, y: 1 } };

function insert(extra: Partial<InsertClip> = {}): InsertClip {
  return { id: 'i1', type: 'insertClip', name: 'Insert', recordIn: 0, recordOut: 30, enabled: true, ...extra };
}

function renderEntry(entry: ComposeEntryId, item: InsertClip, onSetProperty = vi.fn((_id: string, _key: PropertyKey, _value: PropertyValue, _label?: string) => {})) {
  const document: EditTimeline = doc([track(TRACKS.v1, 'video', [item])]);
  render(
    <MantineProvider>
      <LiveChordsProvider chords={liveChords({})}>
        <ComposeProperties
          doc={document}
          projectId="p"
          readOnly={false}
          selection={['i1']}
          playheadFrame={0}
          newId={() => 'n'}
          onSetProperty={onSetProperty}
          onSeek={() => {}}
          composeEntry={entry}
        />
      </LiveChordsProvider>
    </MantineProvider>,
  );
  return onSetProperty;
}

describe('Compose insert: surface, reflections and plates', () => {
  it('adds a flat surface as a validated setProperty', () => {
    const onSet = renderEntry('surface', insert());
    fireEvent.click(screen.getByTestId('compose-surface-add'));
    expect(onSet).toHaveBeenCalledWith('i1', 'surface', { kind: 'flat' }, 'Surface');
  });

  it('edits one mesh point on a mesh surface', () => {
    const surface = { kind: 'mesh' as const, columns: 2, rows: 2, points: [{ x: 0, y: 0 }, { x: 1, y: 0 }, { x: 0, y: 1 }, { x: 1, y: 1 }] };
    const onSet = renderEntry('surface', insert({ surface }));
    fireEvent.change(screen.getByLabelText('Point 1 X'), { target: { value: '0.25' } });
    const call = onSet.mock.calls.find((c) => c[1] === 'surface');
    expect(call?.[2]).toEqual({ ...surface, points: [{ x: 0.25, y: 0 }, { x: 1, y: 0 }, { x: 0, y: 1 }, { x: 1, y: 1 }] });
  });

  it('edits reflections strength and blur within [0, 1]', () => {
    const onSet = renderEntry('reflections', insert({ reflections: { strength: 0.3, blur: 0.2 } }));
    fireEvent.change(screen.getByTestId('compose-reflections-strength'), { target: { value: '0.6' } });
    expect(onSet).toHaveBeenCalledWith('i1', 'reflections', { strength: 0.6, blur: 0.2 }, 'Reflections');
  });

  it('adds a plate with a one-key quad and removes it', () => {
    const onAdd = renderEntry('plates', insert());
    fireEvent.click(screen.getByTestId('compose-plates-add'));
    const added = onAdd.mock.calls[0][2] as { assetRef: unknown; quad: { keys: { value: unknown }[] } }[];
    expect(added).toHaveLength(1);
    expect(added[0].quad.keys[0].value).toEqual(IDENT);

    cleanup();
    const onRemove = renderEntry('plates', insert({ plates: [{ assetRef: null, quad: { value: IDENT, keys: [{ frame: 0, value: IDENT, interp: 'linear' }] } }] }));
    fireEvent.click(screen.getByTestId('compose-plate-remove-0'));
    expect(onRemove).toHaveBeenCalledWith('i1', 'plates', null, 'Plates');
  });

  it('says the insert is resolved at render on the corners entry', () => {
    renderEntry('quad', insert({ insertIntent: { mediaRef: 'file:abc', regionId: 'r1', content: { from: 'ProjectFile', projectFileId: 'abc' } } }));
    expect(screen.getByTestId('compose-intent-render-required').textContent).toContain('resolved when the video is rendered');
  });
});
