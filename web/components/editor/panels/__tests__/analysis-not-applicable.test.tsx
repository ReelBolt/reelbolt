/** @vitest-environment jsdom */
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { assetRef, doc, media, track, TRACKS } from '@/lib/editing/__tests__/fixtures';
import { NO_KIND, type AnalysisKind, type KindStatus, type MediaAnalysisStatus } from '@/lib/editing/api/media-analysis';

const G = assetRef(1).projectFileId;
const REF = `file:${G}`;

const mocks = vi.hoisted(() => ({
  statuses: { data: undefined as unknown },
  mediaStatus: { data: undefined as unknown, mutate: vi.fn(), error: undefined as unknown },
  notApplicable: {} as Partial<Record<AnalysisKind, string | null>>,
  beat: { state: 'none', reason: null as string | null, analysis: null, start: vi.fn(), starting: false, error: null as string | null },
}));

vi.mock('@/lib/editing/api/media-analysis', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/lib/editing/api/media-analysis')>()),
  useDocumentSourceStatuses: () => mocks.statuses,
  useMediaAnalysisStatus: () => mocks.mediaStatus,
  useKindNotApplicable: (_projectId: string, _refs: readonly string[], kind: AnalysisKind) => mocks.notApplicable[kind] ?? null,
}));

vi.mock('@/lib/editing/api/analysis', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/lib/editing/api/analysis')>()),
  useTimelineAnalysis: () => ({ data: null, isLoading: false, error: undefined }),
}));

vi.mock('@/lib/hooks/use-media', () => ({ useMediaPool: () => ({ data: [] }) }));
vi.mock('@/lib/activity/ActivityProvider', () => ({ useJobFor: () => undefined }));
vi.mock('@/lib/editing/beats/use-beat-analysis', () => ({ useBeatAnalysis: () => mocks.beat }));
vi.mock('@/lib/editing/beats/beat-choice-store', () => ({ useBeatChoice: () => null, setBeatMusicClip: vi.fn(), setBeatCorrection: vi.fn() }));

import { TranscriptStart } from '../TranscriptStart';
import { TranscriptPanel } from '../TranscriptPanel';
import { RemoveSilenceDialog } from '../RemoveSilenceDialog';
import { SubtitlesPanel } from '../SubtitlesPanel';
import { AnalysePanel } from '../AnalysePanel';
import { CutToBeatDialog } from '../CutToBeatDialog';

const silentSentence = 'This file has no audio track.';
const picturelessSentence = 'This file has no picture, so there are no shots or motion to find.';

const status = (overrides: Partial<Record<AnalysisKind, Partial<KindStatus>>>): MediaAnalysisStatus => ({
  mediaRef: REF,
  kinds: {
    silence: { ...NO_KIND, ...overrides.silence },
    shots: { ...NO_KIND, ...overrides.shots },
    motion: { ...NO_KIND, ...overrides.motion },
    transcript: { ...NO_KIND, ...overrides.transcript },
    beats: { ...NO_KIND, ...overrides.beats },
    events: { ...NO_KIND, ...overrides.events },
  },
});

const fileDoc = () => doc([track(TRACKS.v1, 'video', [media('a', 0, 60, 0, { assetRef: assetRef(1) })])]);
const ui = (node: React.ReactNode) => render(<MantineProvider>{node}</MantineProvider>);

beforeEach(() => {
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
  (globalThis as { ResizeObserver?: unknown }).ResizeObserver ??= class {
    observe() {}
    unobserve() {}
    disconnect() {}
  };
  Element.prototype.scrollIntoView = vi.fn();
  mocks.statuses.data = undefined;
  mocks.mediaStatus.data = undefined;
  mocks.notApplicable = {};
  mocks.beat.state = 'none';
  mocks.beat.reason = null;
});
afterEach(cleanup);

describe('a kind that cannot apply is information, never an error', () => {
  it('a silent file says so in the transcript start, with no alert or retry', () => {
    mocks.statuses.data = [status({ transcript: { state: 'not_applicable', reason: silentSentence } })];
    ui(<TranscriptStart doc={fileDoc()} projectId="p" readOnly={false} emptyText="Nothing here" />);
    expect(screen.getByTestId('transcript-not-applicable').textContent).toBe(silentSentence);
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.queryByTestId('transcript-failed')).toBeNull();
    expect(screen.queryByTestId('analyse-first')).toBeNull();
  });

  it('a genuine transcript failure still shows the error and a retry', () => {
    mocks.statuses.data = [status({ transcript: { state: 'failed', reason: 'The file is damaged.' } })];
    ui(<TranscriptStart doc={fileDoc()} projectId="p" readOnly={false} emptyText="Nothing here" />);
    expect(screen.getByRole('alert').textContent).toBe('The file is damaged.');
    expect(screen.getByText('Try again')).toBeTruthy();
    expect(screen.queryByTestId('transcript-not-applicable')).toBeNull();
  });

  it('a silent file says so in remove silence, with no warning or error', () => {
    mocks.notApplicable = { silence: silentSentence };
    ui(
      <RemoveSilenceDialog
        opened
        onClose={() => {}}
        doc={fileDoc()}
        projectId="p"
        seedStepResultId={null}
        newItemId={() => 'n'}
        onApply={() => {}}
      />,
    );
    expect(screen.getByTestId('remove-silence-not-applicable').textContent).toBe(silentSentence);
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.queryByTestId('remove-silence-no-analysis')).toBeNull();
  });

  it('a silent file says so in subtitles instead of asking to transcribe', () => {
    mocks.notApplicable = { transcript: silentSentence };
    ui(
      <SubtitlesPanel
        doc={fileDoc()}
        projectId="p"
        timelineId="t"
        seedStepResultId={null}
        readOnly={false}
        playheadFrame={0}
        newItemId={() => 'n'}
        newTrackId={() => 't2'}
        onApply={() => {}}
        onSetProperty={() => {}}
        onSeek={() => {}}
      />,
    );
    expect(screen.getByTestId('subtitles-not-applicable').textContent).toBe(silentSentence);
    expect(screen.queryByTestId('subtitles-no-transcript')).toBeNull();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('the transcript panel shows the sentence and no empty or analyse prompt', () => {
    mocks.statuses.data = [status({ transcript: { state: 'not_applicable', reason: silentSentence } })];
    mocks.notApplicable = { transcript: silentSentence };
    ui(<TranscriptPanel doc={fileDoc()} projectId="p" seedStepResultId={null} readOnly={false} newItemId={() => 'n'} onApply={() => {}} onSeek={() => {}} />);
    expect(screen.getByTestId('transcript-not-applicable').textContent).toBe(silentSentence);
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.queryByTestId('transcript-empty')).toBeNull();
    expect(screen.queryByTestId('analyse-first')).toBeNull();
  });

  it('cut to beat shows the sentence for a music clip with no audio', () => {
    mocks.beat.state = 'not_applicable';
    mocks.beat.reason = silentSentence;
    ui(
      <CutToBeatDialog
        opened
        onClose={() => {}}
        doc={doc([track(TRACKS.a1, 'audio', [media('m', 0, 60)])])}
        projectId="p"
        newItemId={() => 'n'}
        selectedItemIds={['m']}
        onApply={() => {}}
      />,
    );
    expect(screen.getByTestId('cut-to-beat-not-applicable').textContent).toBe(silentSentence);
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.queryByTestId('cut-to-beat-find-panel')).toBeNull();
  });

  it('a pictureless file shows the sentence for its picture kinds, and a failure stays red', () => {
    mocks.mediaStatus.data = status({ shots: { state: 'not_applicable', reason: picturelessSentence }, transcript: { state: 'failed', reason: 'The file is damaged.' } });
    ui(<AnalysePanel doc={fileDoc()} projectId="p" readOnly={false} />);
    const shots = screen.getByTestId(`analyse-kind-${G}-shots`);
    expect(shots.getAttribute('data-state')).toBe('not_applicable');
    expect(shots.textContent).toContain(picturelessSentence);
    const transcript = screen.getByTestId(`analyse-kind-${G}-transcript`);
    expect(transcript.getAttribute('data-state')).toBe('failed');
    expect(transcript.textContent).toContain('The file is damaged.');
  });
});
