/** @vitest-environment jsdom */
/** The anchor attach picker: lists the catalogue, attaches through the engine ops, and takes no action unasked. */

import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { standardDoc } from '@/lib/editing/__tests__/fixtures';
import type { TimelineAnchor, TimelineAnchorMediaReport } from '@/lib/editing/sync/api';
import type { EditOp } from '@/lib/editing/engine';
import { renderWithI18n } from '@/test/i18n';

vi.mock('@/lib/editing/sync/api', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/lib/editing/sync/api')>();
  return { ...actual, listTimelineAnchors: vi.fn() };
});

vi.mock('@/lib/editing/api/media-analysis', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/lib/editing/api/media-analysis')>();
  return { ...actual, estimateMediaAnalysis: vi.fn(), startMediaAnalysis: vi.fn() };
});

import { listTimelineAnchors } from '@/lib/editing/sync/api';
import { estimateMediaAnalysis, startMediaAnalysis, type AnalysisEstimate, type StartResponse } from '@/lib/editing/api/media-analysis';
import { AnchorAttachPicker } from '../AnchorAttachPicker';

const mockedList = vi.mocked(listTimelineAnchors);
const mockedEstimate = vi.mocked(estimateMediaAnalysis);
const mockedStart = vi.mocked(startMediaAnalysis);

const freeEstimate: AnalysisEstimate = {
  billingEnabled: false,
  credits: 0,
  seconds: null,
  balanceCredits: null,
  affordable: true,
  cached: false,
  unavailableReason: null,
};

function notAnalysedMedia(mediaRef: string, kind: string, hint: string): TimelineAnchorMediaReport {
  return { mediaRef, kinds: { [kind]: { kind, state: 'notAnalysed', hint } } };
}

function picker(): React.ReactElement {
  return (
    <AnchorAttachPicker
      projectId="project-1"
      timelineId={`timeline-${Math.random().toString(16).slice(2)}`}
      doc={standardDoc()}
      selection={['t1']}
      readOnly={false}
      onApply={vi.fn()}
    />
  );
}

global.matchMedia = (query: string): MediaQueryList =>
  ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
Element.prototype.scrollIntoView = vi.fn();
class ResizeObserverStub {
  observe() {}
  unobserve() {}
  disconnect() {}
}
global.ResizeObserver = ResizeObserverStub as unknown as typeof ResizeObserver;

const placed: TimelineAnchor = {
  id: 'event:0123456789abcdef:e1',
  kind: 'event',
  label: 'Opening hook',
  source: { mediaRef: 'file:one', startSec: 1, endSec: 2 },
  output: { startSec: 3, endSec: 4 },
};

const lost: TimelineAnchor = {
  id: 'marker:2f9a1b6c-4d3e-4a2b-8c1d-0e5f6a7b8c9d',
  kind: 'marker',
  label: 'Old marker',
  source: { mediaRef: 'timeline', startSec: 5, endSec: 6 },
  output: null,
};

beforeEach(() => {
  mockedList.mockReset();
  mockedEstimate.mockReset();
  mockedStart.mockReset();
  mockedEstimate.mockResolvedValue(freeEstimate);
});

afterEach(() => vi.restoreAllMocks());

function show(anchors: TimelineAnchor[], onApply = vi.fn<(ops: EditOp[], label: string) => boolean>(() => true), selection: readonly string[] = ['t1']) {
  mockedList.mockResolvedValue({
    anchors,
    media: [{ mediaRef: 'file:one', kinds: { speech: { kind: 'speech', state: 'notAnalysed', hint: 'Run the transcript.' } } }],
  });
  render(
    <MantineProvider>
      <AnchorAttachPicker
        projectId="project-1"
        timelineId={`timeline-${Math.random().toString(16).slice(2)}`}
        doc={standardDoc()}
        selection={selection}
        readOnly={false}
        onApply={onApply}
      />
    </MantineProvider>,
  );
  return onApply;
}

describe('anchor attach picker', () => {
  it('lists the catalogue with the kind in words and both times', async () => {
    show([placed, lost]);
    const row = await screen.findByTestId(`anchor-option-${placed.id}`);
    expect(row.textContent).toContain('Event');
    expect(row.textContent).toContain('Opening hook');
    expect(row.textContent).toContain('source 1.0s');
    expect(row.textContent).toContain('output 3.0s');
    expect((screen.getByTestId(`anchor-option-${lost.id}`) as HTMLButtonElement).disabled).toBe(true);
    expect(screen.getByTestId(`anchor-option-${lost.id}`).textContent).toContain('Not placed through the cut');
    expect(screen.getByTestId('anchor-picker-kind-states').textContent).toContain('Not analysed');
  });

  it('writes the namespaced id and resolved frame on attach', async () => {
    const onApply = show([placed]);
    await userEvent.click(await screen.findByTestId(`anchor-option-${placed.id}`));
    expect(onApply).toHaveBeenCalledTimes(1);
    const ops = onApply.mock.calls[0][0] as EditOp[];
    expect(ops).toContainEqual({
      type: 'setProperty',
      itemId: 't1',
      key: 'intent',
      value: { kind: 'title', anchorId: placed.id },
    });
    expect(ops).toContainEqual({ type: 'move', itemId: 't1', toTrackId: 'track-v2', toRecordIn: 90 });
  });

  it('takes no action until an anchor is chosen', async () => {
    const onApply = show([placed]);
    await screen.findByTestId(`anchor-option-${placed.id}`);
    expect(onApply).not.toHaveBeenCalled();
  });

  it('shows the anchor an item already carries and detaches it', async () => {
    const doc = standardDoc();
    doc.tracks[1].items[0].intent = { kind: 'note', anchorId: placed.id };
    const onApply = vi.fn<(ops: EditOp[], label: string) => boolean>(() => true);
    mockedList.mockResolvedValue({ anchors: [placed], media: [] });
    render(
      <MantineProvider>
        <AnchorAttachPicker projectId="project-1" timelineId="timeline-current" doc={doc} selection={['t1']} readOnly={false} onApply={onApply} />
      </MantineProvider>,
    );
    expect(await screen.findByTestId('anchor-current')).toBeTruthy();
    await userEvent.click(screen.getByTestId('anchor-detach'));
    const ops = onApply.mock.calls[0][0] as EditOp[];
    expect(ops).toEqual([{ type: 'setProperty', itemId: 't1', key: 'intent', value: undefined }]);
  });

  it('shows a plain empty state and never the agent instruction', async () => {
    mockedList.mockResolvedValue({
      anchors: [],
      media: [notAnalysedMedia('file:one', 'event', 'Run it: POST /api/v1/projects/p/media/file:one/analysis with {"kinds":["events"]}')],
    });
    renderWithI18n(picker(), { locale: 'en' });
    const pickerRoot = await screen.findByTestId('anchor-picker');
    expect(await screen.findByTestId('anchor-picker-analyse-button')).toBeTruthy();
    expect(pickerRoot.textContent).toContain('This video has not been analysed yet');
    expect(pickerRoot.textContent).not.toContain('POST');
    expect(pickerRoot.textContent).not.toContain('/api/v1/');
    expect(pickerRoot.textContent).not.toContain('{');
  });

  it('analyses the reported kinds on demand and refreshes the catalogue', async () => {
    mockedEstimate.mockResolvedValue({ ...freeEstimate, billingEnabled: true, credits: 3, balanceCredits: 20 });
    let resolveStart: (value: StartResponse) => void = () => {};
    mockedStart.mockReturnValue(new Promise<StartResponse>((resolve) => { resolveStart = resolve; }));
    mockedList.mockResolvedValue({ anchors: [], media: [notAnalysedMedia('file:one', 'event', 'agent hint')] });
    renderWithI18n(picker(), { locale: 'en' });

    await userEvent.click(await screen.findByTestId('anchor-picker-analyse-button'));
    expect(await screen.findByTestId('anchor-picker-analysis-price')).toBeTruthy();
    expect(mockedEstimate).toHaveBeenCalledWith('project-1', 'file:one', ['events']);

    await userEvent.click(screen.getByTestId('anchor-picker-analyse-confirm'));
    expect(await screen.findByTestId('anchor-picker-analysis-running')).toBeTruthy();
    expect(mockedStart).toHaveBeenCalledWith('project-1', 'file:one', ['events']);

    resolveStart({ requestId: 'request-1', mediaRef: 'file:one', states: {} });
    await waitFor(() => expect(mockedList).toHaveBeenCalledTimes(2));
    expect(await screen.findByTestId('anchor-picker-analysis-started')).toBeTruthy();
  });

  it('says the empty state in Italian', async () => {
    mockedList.mockResolvedValue({ anchors: [], media: [notAnalysedMedia('file:one', 'event', 'agent hint')] });
    renderWithI18n(picker(), { locale: 'it' });
    const action = await screen.findByTestId('anchor-picker-not-analysed');
    expect(action.textContent).toContain('Questo video non è ancora stato analizzato');
    expect(screen.getByTestId('anchor-picker-analyse-button').textContent).toContain('Analizza questo video');
  });

  it('keeps a plain sentence when the analysis fails', async () => {
    mockedStart.mockRejectedValue(new Error('boom POST /api/v1/projects/p/media/file:one/analysis'));
    mockedList.mockResolvedValue({ anchors: [], media: [notAnalysedMedia('file:one', 'event', 'agent hint')] });
    renderWithI18n(picker(), { locale: 'en' });

    await userEvent.click(await screen.findByTestId('anchor-picker-analyse-button'));
    await userEvent.click(await screen.findByTestId('anchor-picker-analyse-confirm'));
    const problem = await screen.findByTestId('anchor-picker-analysis-problem');
    expect(problem.textContent).toContain('The analysis could not be started');
    expect(problem.textContent).not.toContain('boom');
    expect(problem.textContent).not.toContain('/api/v1/');
  });
});
