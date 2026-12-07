/** @vitest-environment jsdom */
import React from 'react';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { act, cleanup, render, screen } from '@testing-library/react';
import { createEditorStore, useEditorStore, type EditorStore } from '@/lib/editing/store';
import { standardDoc } from '@/lib/editing/__tests__/fixtures';
import { useTimelineEditing } from '../../timeline/useTimelineEditing';

beforeEach(() => {
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
});
afterEach(() => cleanup());

const make = () => {
  const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: standardDoc(), revision: 1 });
  act(() => store.setUi({ selection: ['c1'] }));
  return store;
};

function ItemIds({ store, phone }: { store: EditorStore; phone: boolean }) {
  const doc = useEditorStore(store, (s) => s.doc);
  const editing = useTimelineEditing({
    store,
    readOnly: false,
    doc,
    pool: undefined,
    split: () => undefined,
    openInspector: () => undefined,
    openReplace: () => undefined,
    phone,
  });
  return <span data-testid="item-ids">{editing.items().map((i) => i.id).join(',')}</span>;
}

describe('T-053 #4 Properties in the clip menu', () => {
  it('the phone clip menu never offers a Properties entry that only sets a tab', () => {
    render(<ItemIds store={make()} phone />);
    const ids = screen.getByTestId('item-ids').textContent!.split(',');
    expect(ids).not.toContain('properties');
    expect(ids).toContain('split');
  });

  it('the desktop clip menu still offers Properties', () => {
    render(<ItemIds store={make()} phone={false} />);
    expect(screen.getByTestId('item-ids').textContent!.split(',')).toContain('properties');
  });
});
