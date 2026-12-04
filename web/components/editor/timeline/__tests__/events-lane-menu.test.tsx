import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { EventsLaneMenu } from '../EventsLaneMenu';
import type { EventsController } from '../useEventsLaneController';
import type { FileEventsState, UseEventsLane } from '@/lib/editing/events/use-events-lane';

beforeEach(() => {
  global.ResizeObserver = class {
    observe() {}
    unobserve() {}
    disconnect() {}
  } as unknown as typeof ResizeObserver;
  window.matchMedia = (query: string): MediaQueryList =>
    ({
      matches: false,
      media: query,
      onchange: null,
      addListener: () => {},
      removeListener: () => {},
      addEventListener: () => {},
      removeEventListener: () => {},
      dispatchEvent: () => true,
    }) as MediaQueryList;
});
afterEach(cleanup);

const controller = (data: Partial<UseEventsLane>, laneOn = true): EventsController =>
  ({
    laneOn,
    snapOn: true,
    setLane: vi.fn(),
    setSnap: vi.fn(),
    data: {
      events: [],
      files: [],
      missing: [],
      working: false,
      ready: false,
      estimate: null,
      start: vi.fn(),
      starting: false,
      error: null,
      ...data,
    },
    laneProps: undefined,
    header: undefined,
    snapFrames: undefined,
    menu: null,
    openMenu: vi.fn(),
    toggleLane: vi.fn(),
    toggleSnap: vi.fn(),
    actOnNearest: vi.fn(),
    actionsFor: () => [],
    run: vi.fn(),
    describe: () => '',
    nearest: () => null,
    step: vi.fn(),
    activeKey: null,
  }) as unknown as EventsController;

const readyFile = (fileId: string): FileEventsState => ({
  fileId,
  state: 'ready',
  reason: null,
  events: { fps: 30, frameCount: 120, events: [{ id: 'e0', type: 'hit', frame: 30, timeSec: 1, strength: 0.9, region: null, confidence: 0.9 }], truncated: false },
});

async function openMenu(data: Partial<UseEventsLane>, laneOn = true): Promise<void> {
  render(
    <MantineProvider>
      <EventsLaneMenu controller={controller(data, laneOn)} disabled={false} />
    </MantineProvider>,
  );
  await act(async () => {
    fireEvent.click(screen.getByTestId('events-lane-menu'));
    await new Promise((resolve) => setTimeout(resolve, 50));
  });
}

const missingFile = (fileId: string): FileEventsState => ({ fileId, state: 'none', reason: null, events: null });

describe('EventsLaneMenu', () => {
  it('offers Find events when a shown lane has a file with no events result', async () => {
    await openMenu({ files: [readyFile('file-a'), missingFile('file-b')], missing: ['file-b'], ready: true });
    expect(await screen.findByTestId('events-find')).toBeTruthy();
  });

  it('does not offer Find events when every file already carries an events result', async () => {
    await openMenu({ files: [readyFile('file-a')], missing: [], ready: true });
    expect(await screen.findByTestId('events-lane-toggle')).toBeTruthy();
    expect(screen.queryByTestId('events-find')).toBeNull();
  });

  it('does not offer Find events while the lane is hidden', async () => {
    render(
      <MantineProvider>
        <EventsLaneMenu controller={controller({ files: [missingFile('file-b')], missing: ['file-b'] }, false)} disabled={false} />
      </MantineProvider>,
    );
    expect(screen.queryByTestId('events-lane-menu')).toBeTruthy();
    expect(screen.queryByTestId('events-find')).toBeNull();
  });
});
