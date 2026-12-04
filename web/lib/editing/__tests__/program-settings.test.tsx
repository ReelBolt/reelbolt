/** T-016: program fades and the loudness target are edited as `settings.program` document fields. */
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { TimelineSettingsPanel, PROGRAM_FADE_MAX_MS } from '@/components/editor/panels/TimelineSettingsPanel';
import { LoudnessTargetSection } from '@/components/editor/audio/LoudnessTargetSection';
import type { AudioJobApi } from '@/components/editor/audio/useAudioJob';
import { createEditorStore } from '@/lib/editing/store';
import type { EditOp } from '@/lib/editing/engine';
import type { EditTimeline, EditTimelineSettings, ProgramIntent } from '@/lib/editing/types';
import { doc, media, track, TRACKS } from './fixtures';

global.matchMedia = (query: string): MediaQueryList =>
  ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
class ResizeObserverStub {
  observe() {}
  unobserve() {}
  disconnect() {}
}
global.ResizeObserver = ResizeObserverStub as unknown as typeof ResizeObserver;
Element.prototype.scrollIntoView = vi.fn();

beforeEach(() => window.localStorage.clear());
afterEach(() => cleanup());
const wrap = (ui: React.ReactElement) => render(<MantineProvider>{ui}</MantineProvider>);

const settings = (program?: EditTimelineSettings['program']): EditTimelineSettings => ({
  width: 1920,
  height: 1080,
  rate: { num: 30, den: 1 },
  sampleRate: 48000,
  pixelAspect: { num: 1, den: 1 },
  aspectPolicy: 'fit',
  startTimecodeFrames: 0,
  ...(program === undefined ? {} : { program }),
});

const choose = (label: string, option: string) => {
  fireEvent.click(screen.getByRole('combobox', { name: label }));
  fireEvent.click(screen.getByRole('option', { name: option }));
};

const noisyDoc = (program?: EditTimelineSettings['program']): EditTimeline => {
  const d = doc([track(TRACKS.a1, 'audio', [media('a', 0, 100)], { gainDb: { value: 0, keys: null } })]);
  if (program !== undefined) d.settings.program = program;
  return d;
};

const jobApi = (lufs = -14): AudioJobApi => ({
  start: vi.fn(async (kind: 'loudness' | 'audition') => ({ executionId: 'e1', timelineId: 't', revision: 1, kind })),
  estimate: vi.fn(async () => ({ billingEnabled: false })),
  wait: vi.fn(async () => ({ executionId: 'e1', kind: 'loudness' as const, status: 'Completed', revision: 1, loudness: { integratedLufs: lufs, truePeakDbtp: -1, loudnessRange: 4, normalised: false } })),
});

const withWord = (word: NonNullable<ProgramIntent['loudness']>): EditTimeline => {
  const d = noisyDoc();
  d.settings.program = { loudness: word };
  return d;
};

describe('program colour grade words', () => {
  it('writes the whole-program look and tones as one program patch', () => {
    const onChange = vi.fn();
    wrap(<TimelineSettingsPanel settings={settings()} onChange={onChange} hasClips={false} />);
    choose('Program look', 'Warm');
    choose('Grade strength', 'Strong');
    choose('Shadow tone', 'Lifted');
    choose('Highlight tone', 'Softened');
    fireEvent.click(screen.getByTestId('settings-apply'));
    expect(onChange).toHaveBeenCalledExactlyOnceWith({ program: { grade: { look: 'warm', strength: 'strong', shadowTone: 'lifted', highlightTone: 'softened' } } });
  });

  it('keeps the grade after a reload and undo/redo invert', () => {
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: noisyDoc(), revision: 1 });
    const apply = (patch: Partial<EditTimelineSettings>) => store.dispatch({ type: 'setTimelineSettings', patch }, 'Program grade');
    wrap(<TimelineSettingsPanel settings={store.getState().doc.settings} onChange={apply} hasClips={false} />);
    choose('Program look', 'Filmic');
    choose('Grade strength', 'Subtle');
    fireEvent.click(screen.getByTestId('settings-apply'));
    const reloaded = JSON.parse(JSON.stringify(store.getState().doc)) as EditTimeline;
    expect(reloaded.settings.program).toEqual({ grade: { look: 'filmic', strength: 'subtle' } });
    cleanup();
    wrap(<TimelineSettingsPanel settings={reloaded.settings} onChange={vi.fn()} hasClips={false} />);
    expect((screen.getByRole('combobox', { name: 'Program look' }) as HTMLInputElement).value).toBe('Filmic');
    expect((screen.getByRole('combobox', { name: 'Grade strength' }) as HTMLInputElement).value).toBe('Subtle');
    cleanup();
    store.undo();
    expect((store.getState().doc.settings.program as { grade?: unknown } | undefined)?.grade).toBeUndefined();
    store.redo();
    expect(store.getState().doc.settings.program).toEqual({ grade: { look: 'filmic', strength: 'subtle' } });
  });

  it('choosing None removes the program grade', () => {
    const onChange = vi.fn();
    wrap(<TimelineSettingsPanel settings={settings({ grade: { look: 'warm' } })} onChange={onChange} hasClips={false} />);
    choose('Program look', 'None');
    fireEvent.click(screen.getByTestId('settings-apply'));
    expect(onChange).toHaveBeenCalledExactlyOnceWith({ program: null });
  });
});

describe('T-016 program fades', () => {  it('writes picture and sound in/out and the colour as one program patch', () => {
    const onChange = vi.fn();
    wrap(<TimelineSettingsPanel settings={settings()} onChange={onChange} hasClips={false} />);
    fireEvent.change(screen.getByTestId('settings-fade-video-in'), { target: { value: '1000' } });
    fireEvent.change(screen.getByTestId('settings-fade-video-out'), { target: { value: '2000' } });
    fireEvent.change(screen.getByTestId('settings-fade-audio-in'), { target: { value: '3000' } });
    fireEvent.change(screen.getByTestId('settings-fade-audio-out'), { target: { value: '4000' } });
    choose('Picture fade colour', 'White');
    fireEvent.click(screen.getByTestId('settings-apply'));
    expect(onChange).toHaveBeenCalledExactlyOnceWith({
      program: { fades: { videoInMs: 1000, videoOutMs: 2000, audioInMs: 3000, audioOutMs: 4000, color: 'white' } },
    });
  });

  it('refuses a fade over the engine cap with a plain reason and accepts the cap itself', () => {
    const onChange = vi.fn();
    wrap(<TimelineSettingsPanel settings={settings()} onChange={onChange} hasClips={false} />);
    fireEvent.change(screen.getByTestId('settings-fade-video-out'), { target: { value: String(PROGRAM_FADE_MAX_MS + 1) } });
    expect(screen.getByTestId('settings-fade-error').textContent).toContain(String(PROGRAM_FADE_MAX_MS));
    expect((screen.getByTestId('settings-apply') as HTMLButtonElement).disabled).toBe(true);
    expect(onChange).not.toHaveBeenCalled();
    fireEvent.change(screen.getByTestId('settings-fade-video-out'), { target: { value: String(PROGRAM_FADE_MAX_MS) } });
    expect(screen.queryByTestId('settings-fade-error')).toBeNull();
    fireEvent.click(screen.getByTestId('settings-apply'));
    expect(onChange).toHaveBeenCalledExactlyOnceWith({ program: { fades: { videoOutMs: PROGRAM_FADE_MAX_MS } } });
  });

  it('leaves an old document without program byte-identical when another setting changes', () => {
    const onChange = vi.fn();
    wrap(<TimelineSettingsPanel settings={settings()} onChange={onChange} hasClips={false} />);
    expect((screen.getByTestId('settings-apply') as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(screen.getByTestId('settings-width'), { target: { value: '1280' } });
    fireEvent.click(screen.getByTestId('settings-apply'));
    expect(onChange).toHaveBeenCalledExactlyOnceWith({ width: 1280 });
    expect(Object.hasOwn(onChange.mock.calls[0][0], 'program')).toBe(false);
  });

  it('gives the real reason for a negative or fractional fade', () => {
    wrap(<TimelineSettingsPanel settings={settings()} onChange={vi.fn()} hasClips={false} />);
    fireEvent.change(screen.getByTestId('settings-fade-video-in'), { target: { value: '-5' } });
    expect(screen.getByTestId('settings-fade-error').textContent).toBe("A program fade can't be negative.");
    fireEvent.change(screen.getByTestId('settings-fade-video-in'), { target: { value: '2.5' } });
    expect(screen.getByTestId('settings-fade-error').textContent).toBe('Enter a whole number of milliseconds.');
  });

  it('clearing the last fade removes the program field', () => {
    const onChange = vi.fn();
    wrap(<TimelineSettingsPanel settings={settings({ fades: { videoInMs: 1000 } })} onChange={onChange} hasClips={false} />);
    fireEvent.change(screen.getByTestId('settings-fade-video-in'), { target: { value: '' } });
    fireEvent.click(screen.getByTestId('settings-apply'));
    expect(onChange).toHaveBeenCalledExactlyOnceWith({ program: null });
  });

  it('keeps the fades after a reload', () => {
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: noisyDoc(), revision: 1 });
    const apply = (patch: Partial<EditTimelineSettings>) => store.dispatch({ type: 'setTimelineSettings', patch }, 'Fades');
    wrap(<TimelineSettingsPanel settings={store.getState().doc.settings} onChange={apply} hasClips={false} />);
    fireEvent.change(screen.getByTestId('settings-fade-video-in'), { target: { value: '1500' } });
    fireEvent.click(screen.getByTestId('settings-apply'));
    const reloaded = JSON.parse(JSON.stringify(store.getState().doc)) as EditTimeline;
    expect(reloaded.settings.program).toEqual({ fades: { videoInMs: 1500 } });
    cleanup();
    wrap(<TimelineSettingsPanel settings={reloaded.settings} onChange={vi.fn()} hasClips={false} />);
    expect((screen.getByTestId('settings-fade-video-in') as HTMLInputElement).value).toBe('1500');
  });
});

describe('T-016 loudness target', () => {
  it('writes the engine word to settings.program.loudness', () => {
    const apply = vi.fn();
    wrap(<LoudnessTargetSection doc={noisyDoc()} readOnly={false} projectId="p" revision={1} onApply={apply} api={jobApi()} />);
    fireEvent.click(screen.getByRole('combobox', { name: 'Loudness target in the timeline' }));
    fireEvent.click(screen.getByRole('option', { name: 'Streaming' }));
    expect(apply).toHaveBeenCalledExactlyOnceWith([{ type: 'setTimelineSettings', patch: { program: { loudness: 'streaming' } } }], 'Loudness target Streaming');
  });

  it('keeps the word after a reload and makes it the source of truth', () => {
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: noisyDoc(), revision: 1 });
    const apply = (ops: readonly EditOp[], label: string) => ops.forEach((op) => store.dispatch(op, label));
    wrap(<LoudnessTargetSection doc={store.getState().doc} readOnly={false} projectId="p" revision={1} onApply={apply} api={jobApi()} />);
    fireEvent.click(screen.getByRole('combobox', { name: 'Loudness target in the timeline' }));
    fireEvent.click(screen.getByRole('option', { name: 'Broadcast' }));
    const reloaded = JSON.parse(JSON.stringify(store.getState().doc)) as EditTimeline;
    expect(reloaded.settings.program).toEqual({ loudness: 'broadcast' });
    cleanup();
    wrap(<LoudnessTargetSection doc={reloaded} readOnly={false} projectId="p" revision={1} onApply={vi.fn()} api={jobApi()} />);
    expect(screen.getByTestId('loudness-document-note').textContent).toContain('Broadcast');
    expect((screen.getByRole('combobox', { name: 'Loudness target in the timeline' }) as HTMLInputElement).value).toBe('Broadcast');
  });

  it('leaves an old document without program alone', () => {
    const apply = vi.fn();
    wrap(<LoudnessTargetSection doc={noisyDoc()} readOnly={false} projectId="p" revision={1} onApply={apply} api={jobApi()} />);
    expect((screen.getByRole('combobox', { name: 'Loudness target in the timeline' }) as HTMLInputElement).value).toBe('');
    expect(apply).not.toHaveBeenCalled();
  });

  it('maps streaming to the engine preset of -16 LUFS, not the social -14', async () => {
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: withWord('streaming'), revision: 1 });
    const apply = vi.fn((ops: readonly EditOp[], label: string) => ops.forEach((op) => store.dispatch(op, label)));
    wrap(<LoudnessTargetSection doc={store.getState().doc} readOnly={false} projectId="p" revision={1} onApply={apply} api={jobApi(-20)} />);
    const summary = screen.getByTestId('loudness-summary').textContent ?? '';
    expect(summary).toContain('-16 LUFS');
    expect(summary).toContain('Streaming');
    expect(summary).not.toContain('-14 LUFS');
    fireEvent.click(screen.getByTestId('loudness-measure'));
    await waitFor(() => expect(screen.getByTestId('loudness-measured').getAttribute('data-verdict')).toBe('quiet'));
    expect(screen.getByTestId('loudness-measured').textContent).toContain('4.0 dB too quiet for Streaming');
    fireEvent.click(screen.getByTestId('loudness-match'));
    await waitFor(() => expect(store.getState().doc.tracks[0].gainDb).toMatchObject({ value: 4 }));
    expect(apply.mock.calls[0][0]).toEqual([{ type: 'setTrackProperty', trackId: TRACKS.a1, key: 'gainDb', value: { value: 4, keys: null } }]);
  });

  it('keeps social at -14 and broadcast at -23', () => {
    wrap(<LoudnessTargetSection doc={withWord('social')} readOnly={false} projectId="p" revision={1} onApply={vi.fn()} api={jobApi()} />);
    expect(screen.getByTestId('loudness-summary').textContent).toContain('-14 LUFS');
    cleanup();
    wrap(<LoudnessTargetSection doc={withWord('broadcast')} readOnly={false} projectId="p" revision={1} onApply={vi.fn()} api={jobApi()} />);
    expect(screen.getByTestId('loudness-summary').textContent).toContain('-23 LUFS');
  });

  it('off means no target: no summary target and Match target never runs', async () => {
    const apply = vi.fn();
    wrap(<LoudnessTargetSection doc={withWord('off')} readOnly={false} projectId="p" revision={1} onApply={apply} api={jobApi(-14)} />);
    expect(screen.getByTestId('loudness-summary').textContent).toBe('No loudness target in the timeline. Pick a word above to set one.');
    expect((screen.getByTestId('loudness-match') as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByTestId('loudness-measure'));
    await waitFor(() => expect(screen.getByTestId('loudness-measured').textContent).toContain('No loudness target is set.'));
    expect((screen.getByTestId('loudness-match') as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByTestId('loudness-match'));
    expect(apply).not.toHaveBeenCalled();
  });
});
