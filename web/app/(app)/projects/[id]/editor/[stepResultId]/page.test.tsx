// @vitest-environment jsdom
import React, { Suspense } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ApiError } from '@/lib/api/client';
import type { OutputVideo } from '@/lib/api/outputs';

const router = vi.hoisted(() => ({ replace: vi.fn(), push: vi.fn() }));
vi.mock('next/navigation', () => ({ useRouter: () => router }));
vi.mock('next/link', () => ({ default: ({ children, href, ...rest }: { children: React.ReactNode; href: string }) => <a href={href} {...rest}>{children}</a> }));

const outputList = vi.hoisted(() => ({ current: { data: [] as OutputVideo[], error: undefined as unknown } }));
vi.mock('@/lib/hooks/use-outputs', () => ({ useOutputVideos: () => outputList.current }));

const open = vi.hoisted(() => ({ fn: vi.fn() }));
const source = vi.hoisted(() => ({ fn: vi.fn() }));
vi.mock('@/lib/editing/open-timeline', async (importOriginal) => ({
  ...(await importOriginal<object>()),
  getSourceTimeline: source.fn,
}));
vi.mock('@/lib/editing/open-timeline.client', async (importOriginal) => ({
  ...(await importOriginal<object>()),
  openTimelineForRender: open.fn,
}));

import OpenRenderInEditorPage from './page';

beforeEach(() => {
  open.fn.mockReset();
  source.fn.mockReset();
  router.replace.mockReset();
  outputList.current = { data: [], error: undefined };
});
afterEach(cleanup);
/** A promise React's `use` reads synchronously (already fulfilled), so the page does not suspend. */
const settled = <T,>(value: T): Promise<T> => Object.assign(Promise.resolve(value), { status: 'fulfilled', value });
vi.stubGlobal('matchMedia', (q: string) => ({ matches: false, media: q, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {}, dispatchEvent: () => true }));

function renderPage() {
  render(
    <MantineProvider>
      <Suspense fallback={null}>
        <OpenRenderInEditorPage params={settled({ id: 'p1', stepResultId: 'sr1' })} />
      </Suspense>
    </MantineProvider>,
  );
}

describe('open a render in the editor', () => {
  it('says in words that a video that hides part of the picture cannot be opened, not the generic failure', async () => {
    source.fn.mockResolvedValue({ sourceTimelineId: null, censoringStepOrder: null });
    open.fn.mockRejectedValue(new ApiError('server english', 409, [], { code: 'SEED_WOULD_REVEAL_CENSORED' }));
    renderPage();
    const failed = await screen.findByTestId('open-render-failed');
    expect(failed.textContent).toContain('hides part of the picture');
    expect(failed.textContent).not.toContain('could not be opened in the editor');
    expect(failed.textContent).not.toContain('server english');
  });

  it('opens the timeline a TimelineRender film was made from instead of seeding the film', async () => {
    source.fn.mockResolvedValue({ sourceTimelineId: 'tl1', censoringStepOrder: null });
    renderPage();
    await vi.waitFor(() => expect(router.replace).toHaveBeenCalledWith('/editor/p1/timeline/tl1'));
    expect(open.fn).not.toHaveBeenCalled();
  });

  it('names the censoring step and opens the step before when its timeline is gone', async () => {
    source.fn.mockResolvedValue({ sourceTimelineId: null, censoringStepOrder: 3, previousStepResultId: 'sr0' });
    renderPage();
    const gone = await screen.findByTestId('open-render-source-gone');
    expect(gone.textContent).toContain('step 3');
    const before = screen.getByTestId('open-step-before');
    expect(before.getAttribute('href')).toBe('/editor/p1/sr0');
    expect(open.fn).not.toHaveBeenCalled();
    expect(router.replace).not.toHaveBeenCalled();
  });

  it('offers no step-before button when the gone timeline has no previous step result', async () => {
    source.fn.mockResolvedValue({ sourceTimelineId: null, censoringStepOrder: 3, previousStepResultId: null });
    renderPage();
    await screen.findByTestId('open-render-source-gone');
    expect(screen.queryByTestId('open-step-before')).toBeNull();
    expect(open.fn).not.toHaveBeenCalled();
  });

  it('shows the unavailable state and never seeds when the source-timeline read fails', async () => {
    source.fn.mockRejectedValue(new ApiError('boom', 500));
    renderPage();
    const unavailable = await screen.findByTestId('open-render-source-unavailable');
    expect(unavailable.textContent).toContain('could not find the timeline');
    expect(open.fn).not.toHaveBeenCalled();
    expect(screen.queryByTestId('open-step-before')).toBeNull();
  });

  it('shows nothing actionable while the source-timeline read is still loading', () => {
    source.fn.mockImplementation(() => new Promise(() => {}));
    renderPage();
    expect(screen.getByTestId('open-render-pending')).toBeTruthy();
    expect(screen.queryByRole('button')).toBeNull();
    expect(open.fn).not.toHaveBeenCalled();
  });
});
