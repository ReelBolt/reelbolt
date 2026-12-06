// @vitest-environment jsdom
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';

type ViewerProps = { onFrame: unknown; onSession: unknown; onCanvas: unknown };
const seen: ViewerProps[] = [];

vi.mock('@/i18n', async (orig) => ({ ...(await orig<Record<string, unknown>>()), useT: () => Object.assign((key: string) => key, { msg: (m: unknown) => String(m) }) }));
vi.mock('../../../viewer', async (orig) => ({
  ...(await orig<Record<string, unknown>>()),
  ProgramViewer: (props: ViewerProps) => {
    seen.push(props);
    return null;
  },
  TransportBar: () => null,
  PreviewToggles: () => null,
}));
vi.mock('../../../shell/LivePlayhead', async (orig) => ({
  ...(await orig<Record<string, unknown>>()),
  LivePlayhead: ({ children }: { children: (frame: number) => React.ReactNode }) => <>{children(0)}</>,
  createPlayheadSource: () => ({}),
}));

import { useViewerZoneView } from '../useViewerZoneView';

global.matchMedia ??= ((query: string) =>
  ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => false }) as MediaQueryList) as typeof matchMedia;

const store = { getState: () => ({ ui: { playheadFrame: 0 } }), setUi: () => undefined };
const sessionRef = { current: null };
const canvasRef = { current: null };

function Driver({ tick }: { tick: number }) {
  const ctx = {
    store,
    sessionRef,
    canvasRef,
    ui: { workspace: 'cut', inOut: null, loop: false },
    doc: { name: 'T', tracks: [], settings: {} },
    previewDoc: { name: 'T', tracks: [], settings: {} },
    flags: () => ({ locked: false, enabled: true, mute: false, solo: false }),
    audition: null,
    playbackPlan: { resolution: 'half', fitMaxLongSide: null },
    viewingLut: { getViewingLut: () => null },
    isPhone: false,
    isTablet: false,
    simple: false,
    tick,
  } as unknown as Parameters<typeof useViewerZoneView>[0];
  return <>{useViewerZoneView(ctx).viewerPicture}</>;
}

describe('useViewerZoneView viewer callbacks', () => {
  afterEach(() => {
    cleanup();
    seen.length = 0;
  });

  it('hands the viewer the same onFrame, onSession and onCanvas on every render', () => {
    const view = render(
      <MantineProvider env="test">
        <Driver tick={0} />
      </MantineProvider>,
    );
    view.rerender(
      <MantineProvider env="test">
        <Driver tick={1} />
      </MantineProvider>,
    );
    expect(seen.length).toBeGreaterThanOrEqual(2);
    const [first, last] = [seen[0]!, seen.at(-1)!];
    expect(last.onFrame).toBe(first.onFrame);
    expect(last.onSession).toBe(first.onSession);
    expect(last.onCanvas).toBe(first.onCanvas);
  });
});
