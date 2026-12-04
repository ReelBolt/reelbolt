/** @vitest-environment jsdom */
/** T-010a: the inspector explains an unplaced anchor in words and never writes an op. */

import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { InspectorPanel } from '../InspectorPanel';
import { standardDoc } from '@/lib/editing/__tests__/fixtures';
import type { UnplacedAnchor } from '@/lib/editing/sync/api';

global.matchMedia = (query: string): MediaQueryList =>
  ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
Element.prototype.scrollIntoView = vi.fn();
class ResizeObserverStub {
  observe() {}
  unobserve() {}
  disconnect() {}
}
global.ResizeObserver = ResizeObserverStub as unknown as typeof ResizeObserver;

afterEach(() => vi.restoreAllMocks());

const show = (unplacedAnchors?: UnplacedAnchor[]) => {
  const doc = standardDoc();
  const onSetProperty = vi.fn();
  render(
    <MantineProvider>
      <InspectorPanel doc={doc} selection={['c1']} rate={{ num: 30, den: 1 }} readOnly={false} onSetProperty={onSetProperty} unplacedAnchors={unplacedAnchors} />
    </MantineProvider>,
  );
  return { doc, onSetProperty };
};

describe('inspector unplaced-anchor notice', () => {
  it('says the anchor was cut away, names the family and keeps the anchor id', () => {
    const { doc, onSetProperty } = show([{ itemId: 'c1', anchorId: 'word:0123456789abcdef:w7', reason: 'anchor_cut_away' }]);
    const notice = screen.getByTestId('inspector-unplaced-anchor');
    expect(notice.textContent).toContain("Unplaced: this item's anchor was cut away");
    expect(notice.textContent).toContain('speech word');
    expect(notice.textContent).toContain('was not moved');
    expect(notice.textContent).toContain('word:0123456789abcdef:w7');
    expect(onSetProperty).not.toHaveBeenCalled();
    const c1 = doc.tracks.flatMap((t) => t.items).find((i) => i.id === 'c1');
    expect([c1?.recordIn, c1?.recordOut]).toEqual([0, 60]);
  });

  it('names another family in words', () => {
    show([{ itemId: 'c1', anchorId: 'marker:2f9a1b6c-4d3e-4a2b-8c1d-0e5f6a7b8c9d', reason: 'anchor_cut_away' }]);
    expect(screen.getByTestId('inspector-unplaced-anchor').textContent).toContain('marker anchor');
  });

  it('shows nothing when the read flags no item, and nothing for another item', () => {
    show([]);
    expect(screen.queryByTestId('inspector-unplaced-anchor')).toBeNull();
    show([{ itemId: 'c2', anchorId: 'shot:0123456789abcdef:s1', reason: 'anchor_cut_away' }]);
    expect(screen.queryByTestId('inspector-unplaced-anchor')).toBeNull();
  });
});
