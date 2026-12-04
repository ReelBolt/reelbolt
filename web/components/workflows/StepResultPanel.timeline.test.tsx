/**
 * @vitest-environment jsdom
 */
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { WorkflowStepResult } from '@/lib/types/workflow';

vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });

const source = vi.hoisted(() => ({
  result: { data: undefined as unknown, error: undefined as unknown },
}));
vi.mock('@/lib/editing/open-timeline.client', async (importOriginal) => ({
  ...(await importOriginal<object>()),
  useSourceTimeline: () => source.result,
}));

import { StepResultPanel } from './StepResultPanel';
import { VideoEditorFlagProvider } from '@/components/shell/VideoEditorFlag';

beforeEach(() => {
  source.result = { data: undefined, error: undefined };
  global.matchMedia = ((q: string) => ({
    matches: false, media: q, onchange: null,
    addListener() {}, removeListener() {},
    addEventListener() {}, removeEventListener() {},
    dispatchEvent: () => true,
  })) as unknown as typeof matchMedia;
});
afterEach(cleanup);

function result(overrides: Partial<WorkflowStepResult> = {}): WorkflowStepResult {
  return {
    id: 'sr1',
    workflowStepId: 'ws1',
    output: 'Done.',
    tokensUsed: 0,
    durationMs: 1500,
    executedAt: '2026-10-08T10:00:00Z',
    status: 'Completed',
    outputStorageKey: 'renders/film.mp4',
    stepOrder: 3,
    stepLabel: 'Render the film',
    ...overrides,
  };
}

function renderPanel(stepResult: WorkflowStepResult) {
  render(
    <MantineProvider>
      <VideoEditorFlagProvider enabled>
        <StepResultPanel
          projectId="p1"
          stepResult={stepResult}
          stepEvents={[]}
          liveTokenMetrics={{ inputTokens: 0, outputTokens: 0 }}
          artifactJson={null}
          artifactError={null}
          artifactLoading={false}
        />
      </VideoEditorFlagProvider>
    </MantineProvider>,
  );
}

describe('StepResultPanel editor entry for a film from a timeline', () => {
  it('opens the source timeline of a TimelineRender film, never a film seed', async () => {
    source.result = { data: { sourceTimelineId: 'tl9', censoringStepOrder: null, previousStepResultId: null }, error: undefined };
    renderPanel(result());
    const link = await screen.findByTestId('open-in-editor');
    expect(link.getAttribute('href')).toBe('/editor/p1/timeline/tl9');
    expect(document.querySelector('a[href="/projects/p1/editor/sr1"]')).toBeNull();
  });

  it('names the censoring step and opens the step before when its timeline is gone', async () => {
    source.result = { data: { sourceTimelineId: null, censoringStepOrder: 3, previousStepResultId: 'sr0' }, error: undefined };
    renderPanel(result());
    const before = await screen.findByTestId('open-step-before');
    expect(before.getAttribute('href')).toBe('/editor/p1/sr0');
    expect(screen.getAllByText(/step 3/).length).toBeGreaterThan(0);
    expect(screen.queryByTestId('open-in-editor')).toBeNull();
    expect(document.querySelector('a[href="/projects/p1/editor/sr1"]')).toBeNull();
  });

  it('renders no step-before button when the gone timeline has no previous step result', async () => {
    source.result = { data: { sourceTimelineId: null, censoringStepOrder: 3, previousStepResultId: null }, error: undefined };
    renderPanel(result());
    await screen.findByText('The timeline behind this film is gone');
    expect(screen.queryByTestId('open-step-before')).toBeNull();
    expect(screen.queryByTestId('open-in-editor')).toBeNull();
  });

  it('renders nothing actionable while the source-timeline read is loading', () => {
    source.result = { data: undefined, error: undefined };
    renderPanel(result());
    expect(screen.queryByTestId('open-in-editor')).toBeNull();
    expect(screen.queryByTestId('open-step-before')).toBeNull();
    expect(document.querySelector('a[href="/projects/p1/editor/sr1"]')).toBeNull();
  });

  it('shows the unavailable state and no seed link when the source-timeline read errors', async () => {
    source.result = { data: undefined, error: new Error('boom') };
    renderPanel(result());
    await screen.findByText("The timeline behind this film can't be read");
    expect(screen.queryByTestId('open-in-editor')).toBeNull();
    expect(screen.queryByTestId('open-step-before')).toBeNull();
    expect(document.querySelector('a[href="/projects/p1/editor/sr1"]')).toBeNull();
  });

  it('keeps the film seed entry for a film that is not an editor render', async () => {
    source.result = { data: { sourceTimelineId: null, censoringStepOrder: null, previousStepResultId: null }, error: undefined };
    renderPanel(result());
    const link = await screen.findByTestId('open-in-editor');
    expect(link.getAttribute('href')).toBe('/projects/p1/editor/sr1');
  });
});
