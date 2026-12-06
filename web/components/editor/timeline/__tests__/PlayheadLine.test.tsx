// @vitest-environment jsdom
/**
 * The timeline's playhead is its own element, moved at 30 Hz at most; the main canvas does not repaint for it.
 */

import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { TimelineCanvas } from '../TimelineCanvas';
import { PlayheadLine, playheadLineX } from '../PlayheadLine';
import { DARK_THEME } from '../paint';
import { standardDoc } from '@/lib/editing/__tests__/fixtures';
import { resetTestViewport } from '@/lib/editing/__tests__/viewport';
import { createEditorStore } from '@/lib/editing/store/editor-store';
import { createPlayheadSource } from '../../shell/LivePlayhead';

global.matchMedia = (query: string): MediaQueryList =>
  ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
(globalThis as unknown as { ResizeObserver: unknown }).ResizeObserver = class {
  observe() {}
  unobserve() {}
  disconnect() {}
};

const paints = { count: 0 };
const stubContext = new Proxy({ measureText: () => ({ width: 10 }) } as Record<string, unknown>, {
  get: (target, key) => (key in target ? target[key as string] : () => { if (key === 'clearRect') paints.count += 1; }),
  set: () => true,
});

const viewport = { width: 800, height: 200, scrollFrame: 0, pixelsPerFrame: 2, devicePixelRatio: 1 };

describe('timeline playhead off the canvas', () => {
  beforeEach(() => {
    resetTestViewport();
    paints.count = 0;
    HTMLCanvasElement.prototype.getContext = (() => stubContext) as unknown as HTMLCanvasElement['getContext'];
    vi.useFakeTimers();
  });
  afterEach(() => {
    vi.useRealTimers();
    cleanup();
  });

  it('moves the line without repainting or re-rendering the canvas', () => {
    const doc = standardDoc();
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc, revision: 1 });
    const playhead = createPlayheadSource(store);
    const renders = { count: 0 };
    const props = {
      doc,
      playheadFrame: 0,
      playhead,
      selection: [] as string[],
      inFrame: null,
      outFrame: null,
      pixelsPerFrame: 2,
      scrollFrame: 0,
      tool: 'select' as const,
      rationaleFrames: [] as number[],
      parityOf: () => 'exact' as const,
      trackFlags: () => ({ locked: false, enabled: true, mute: false, solo: false }),
      onSeek: () => undefined,
      onSelect: () => undefined,
    };
    render(
      <MantineProvider>
        <React.Profiler id="tl" onRender={() => { renders.count += 1; }}>
          <TimelineCanvas {...(props as unknown as React.ComponentProps<typeof TimelineCanvas>)} />
        </React.Profiler>
      </MantineProvider>,
    );
    const line = screen.getByTestId('timeline-playhead');
    const rendersBefore = renders.count;
    const paintsBefore = paints.count;
    act(() => {
      for (let frame = 1; frame <= 90; frame++) {
        store.setUi({ playheadFrame: frame });
        vi.advanceTimersByTime(34);
      }
    });
    expect(renders.count).toBe(rendersBefore);
    expect(paints.count).toBe(paintsBefore);
    expect(Number(line.dataset.x)).toBe(playheadLineX(90, { width: 800, height: 200, scrollFrame: 0, pixelsPerFrame: 2, devicePixelRatio: 1 }));
  });

  it('updates at most 30 times a second', () => {
    const listeners = new Set<(frame: number) => void>();
    let frame = 0;
    const playhead = { get: () => frame, subscribe: (l: (f: number) => void) => (listeners.add(l), () => listeners.delete(l)) };
    render(<PlayheadLine playhead={playhead} viewport={viewport} theme={DARK_THEME} />);
    const line = screen.getByTestId('timeline-playhead');
    const seen = new Set<string>();
    act(() => {
      for (let step = 0; step < 120; step++) {
        frame = step + 1;
        listeners.forEach((l) => l(frame));
        seen.add(line.dataset.x ?? '');
        vi.advanceTimersByTime(5);
      }
      vi.advanceTimersByTime(100);
    });
    expect(seen.size).toBeLessThanOrEqual(25);
    expect(Number(line.dataset.x)).toBe(playheadLineX(120, viewport));
  });

  it('is exact when the frame is set directly and hides when scrolled out of view', () => {
    let frame = 40;
    const playhead = { get: () => frame, subscribe: () => () => undefined };
    const view = render(<PlayheadLine playhead={playhead} viewport={viewport} theme={DARK_THEME} />);
    const line = screen.getByTestId('timeline-playhead');
    expect(Number(line.dataset.x)).toBe(80.5);
    expect(line.style.transform).toBe('translateX(80.5px)');
    frame = 900;
    view.rerender(<PlayheadLine playhead={playhead} viewport={{ ...viewport, scrollFrame: 1 }} theme={DARK_THEME} />);
    expect(line.style.display).toBe('none');
  });
});
