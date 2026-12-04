/**
 * N29b4: the silence-trim dialog posts the STORE's revision, installs the returned document as one
 * undo step, renders the planner's report as one sentence, and shows the route's refusals verbatim.
 */

import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { SilenceTrimDialog } from '../panels/SilenceTrimDialog';
import { createEditorStore } from '@/lib/editing/store';
import { doc, media, track, TRACKS } from '@/lib/editing/__tests__/fixtures';
import type { SilenceTrimReport } from '@/lib/editing/api/silence-trim';

const P = '11111111-1111-4111-8111-111111111111';
const T = '22222222-2222-4222-8222-222222222222';
const POST = `/api/v1/projects/${P}/edit-timelines/${T}/silence-trim`;
const GET = `/api/v1/projects/${P}/edit-timelines/${T}`;

class ResizeObserverStub {
  observe() {}
  unobserve() {}
  disconnect() {}
}
(globalThis as unknown as { ResizeObserver: unknown }).ResizeObserver = ResizeObserverStub;
Element.prototype.scrollIntoView = vi.fn();

const report: SilenceTrimReport = {
  source: 'ScribeSpacing',
  gapsConsidered: 5,
  gapsTouched: 3,
  secondsRemoved: 2.5,
  secondsMuted: 0,
  leftAlone: [{ startSec: 1, endSec: 1.2, reason: 'BelowMinSilence' }],
};

interface Route {
  status: number;
  body: unknown;
}

let routes: Record<string, Route>;
let posted: { url: string; body: unknown }[];

const response = (status: number, body: unknown) => ({
  ok: status >= 200 && status < 300,
  status,
  statusText: status === 200 ? 'OK' : 'Error',
  json: async () => body,
});

beforeEach(() => {
  window.localStorage.clear();
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
  routes = {};
  posted = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if (init?.method === 'POST') posted.push({ url, body: JSON.parse(String(init.body)) });
    const route = routes[`${init?.method ?? 'GET'} ${url}`];
    if (!route) return response(404, {});
    return response(route.status, route.body);
  }));
});
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function mount() {
  const base = doc([track(TRACKS.v1, 'video', [media('c1', 0, 120, 0), media('c2', 120, 60, 0)])]);
  const store = createEditorStore({ timelineId: T, projectId: P, doc: base, revision: 7 });
  store.setUi({ selection: ['c1'] });
  render(
    <MantineProvider>
      <SilenceTrimDialog opened onClose={() => {}} projectId={P} timelineId={T} doc={base} store={store} selection={['c1']} readOnly={false} dirty={false} />
    </MantineProvider>,
  );
  return { store, base };
}

const mediaRefs = () => ['file:00000000-0000-4000-8000-000000000001'];

describe('the silence-trim dialog', () => {
  it("posts the store's revision and installs the result as one undo step", async () => {
    const trimmed = JSON.parse(JSON.stringify(doc([track(TRACKS.v1, 'video', [media('c1', 0, 120, 0)])])));
    routes[`POST ${POST}`] = { status: 200, body: { revision: 8, applied: true, report } };
    routes[`GET ${GET}`] = { status: 200, body: { revision: 8, document: trimmed, seedStepResultId: null, canEdit: true } };
    const { store, base } = mount();

    fireEvent.click(screen.getByTestId('silence-trim-apply'));

    await waitFor(() => expect(store.getState().revision).toBe(8));
    expect(posted).toHaveLength(1);
    expect(posted[0].url).toBe(POST);
    expect((posted[0].body as { baseRevision: number }).baseRevision).toBe(7);
    expect((posted[0].body as { policy: { mode: string } }).policy.mode).toBe('Remove');
    expect(store.getState().history).toHaveLength(1);
    expect(store.getState().dirty).toBe(false);
    expect(store.getState().doc).toEqual(trimmed);
    expect(store.getState().doc.tracks[0].items).toHaveLength(1);

    const sentence = await screen.findByTestId('silence-trim-report');
    expect(sentence.textContent).toContain('3 of 5 gaps trimmed');
    expect(sentence.textContent).toContain('2.5 s removed');

    expect(store.undo()).toBe(true);
    expect(store.getState().doc).toEqual(base);
    expect(store.getState().doc.tracks[0].items).toHaveLength(2);
    expect(store.getState().dirty).toBe(true);
  });

  it('narrows the scope to the selected clips’ sources when asked', async () => {
    routes[`POST ${POST}`] = { status: 200, body: { revision: 8, applied: false, report: { ...report, gapsTouched: 0 } } };
    mount();

    fireEvent.click(screen.getByTestId('silence-trim-scope'));
    fireEvent.click(screen.getByTestId('silence-trim-apply'));

    await waitFor(() => expect(posted).toHaveLength(1));
    expect((posted[0].body as { scope?: { mediaRefs: string[] } }).scope?.mediaRefs).toEqual(mediaRefs());
  });

  it('refreshes on a 409 and says the timeline changed', async () => {
    const latest = JSON.parse(JSON.stringify(doc([track(TRACKS.v1, 'video', [media('c1', 0, 120, 0)])])));
    routes[`POST ${POST}`] = { status: 409, body: { currentRevision: 9 } };
    routes[`GET ${GET}`] = { status: 200, body: { revision: 9, document: latest, seedStepResultId: null, canEdit: true } };
    const { store } = mount();

    fireEvent.click(screen.getByTestId('silence-trim-apply'));

    const stale = await screen.findByTestId('silence-trim-stale');
    expect(stale.textContent).toContain('changed');
    expect(store.getState().revision).toBe(9);
  });

  it("shows the route's refusal verbatim", async () => {
    const message = 'The silence catalogue is too large to trim: 60000 gaps, the limit is 50000.';
    routes[`POST ${POST}`] = { status: 422, body: { code: 'SILENCE_TRIM_TOO_MANY_GAPS', message, limit: 50000, count: 60000 } };
    mount();

    fireEvent.click(screen.getByTestId('silence-trim-apply'));

    const error = await screen.findByTestId('silence-trim-error');
    expect(error.textContent).toBe(message);
  });

  it("names the field of a 400 validator refusal", async () => {
    routes[`POST ${POST}`] = {
      status: 400,
      body: [{ path: 'policy.mode', message: 'policy.mode must be one of Remove, Cap, Pad, Mute' }],
    };
    mount();

    fireEvent.click(screen.getByTestId('silence-trim-apply'));

    const error = await screen.findByTestId('silence-trim-error');
    expect(error.textContent).toBe('policy.mode: policy.mode must be one of Remove, Cap, Pad, Mute');
  });

  it('starts fresh on each open, with no earlier report', async () => {
    const trimmed = JSON.parse(JSON.stringify(doc([track(TRACKS.v1, 'video', [media('c1', 0, 120, 0)])])));
    routes[`POST ${POST}`] = { status: 200, body: { revision: 8, applied: true, report } };
    routes[`GET ${GET}`] = { status: 200, body: { revision: 8, document: trimmed, seedStepResultId: null, canEdit: true } };
    const base = doc([track(TRACKS.v1, 'video', [media('c1', 0, 120, 0)])]);
    const store = createEditorStore({ timelineId: T, projectId: P, doc: base, revision: 7 });
    const view = (opened: boolean) => (
      <MantineProvider>
        {opened && <SilenceTrimDialog opened onClose={() => {}} projectId={P} timelineId={T} doc={base} store={store} selection={[]} readOnly={false} dirty={false} />}
      </MantineProvider>
    );
    const { rerender } = render(view(true));
    fireEvent.click(screen.getByTestId('silence-trim-apply'));
    await screen.findByTestId('silence-trim-report');

    rerender(view(false));
    rerender(view(true));

    await waitFor(() => expect(screen.queryByTestId('silence-trim-report')).toBeNull());
  });
});
