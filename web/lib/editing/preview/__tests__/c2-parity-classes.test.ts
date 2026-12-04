/** @vitest-environment node */
/** C2: the viewer cannot show these, so each is renderRequired. */
import { describe, expect, it } from 'vitest';
import { doc, media, track, TRACKS } from '../../__tests__/fixtures';
import { classifyItem, classifyParity } from '../parity';
import type { MediaClip, RegionClipEffect } from '../../types';

const mask = { kind: 'segmentation', analysisStepResultId: 'a', trackIds: ['g1'], invert: false, featherPx: 0 } as unknown as RegionClipEffect['mask'];
const withRegion = (extra: Partial<RegionClipEffect>): MediaClip => ({ ...media('m', 0, 100), regionEffects: [{ effect: 'blur', strength: 0.5, mask, enabled: true, ...extra }] });

describe('C2 parity classes', () => {
  it('flash and glow region effects are renderRequired', () => {
    expect(classifyItem(withRegion({ effect: 'flash' })).parity).toBe('renderRequired');
    expect(classifyItem(withRegion({ effect: 'glow' })).parity).toBe('renderRequired');
  });
  it('a region effect with a from/to window is renderRequired', () => {
    expect(classifyItem(withRegion({ fromId: 'e1' })).parity).toBe('renderRequired');
    expect(classifyItem(withRegion({ toId: 'e2' })).parity).toBe('renderRequired');
  });
  it('track duck keys are renderRequired at the document level', () => {
    const d = doc([track(TRACKS.a1, 'audio', [media('s', 0, 100)])]);
    d.tracks[0].duck = { value: 0, keys: [{ frame: 0, value: -12, interp: 'linear' }] };
    const p = classifyParity(d);
    expect(p.worst).toBe('renderRequired');
    expect(p.documentFindings?.map((f) => f.feature)).toEqual(['duck']);
  });
  it.each([
    ['grade', { grade: { look: 'warm' } }],
    ['loudness', { loudness: 'streaming' }],
    ['voice-over', { voiceOverMode: 'duckDialogue' }],
  ] as const)('program %s is renderRequired at the document level', (_name, program) => {
    const d = doc([track(TRACKS.v1, 'video', [media('m', 0, 100)])]);
    d.settings.program = program as never;
    const p = classifyParity(d);
    expect(p.worst).toBe('renderRequired');
    expect(p.documentFindings?.map((f) => f.feature)).toEqual(['program']);
  });
  it('an overlay is filed under its own feature', () => {
    const c = { ...media('m', 0, 100), overlay: { form: 'card' } } as MediaClip;
    expect(classifyItem(c).findings.map((f) => f.feature)).toContain('overlay');
  });
  it('a whip is renderRequired and the viewer says so', () => {
    const c = { ...media('m', 0, 100), whips: [{ side: 'out', frames: 8, fromOffset: 0.5, toOffset: 0, blurSigma: 14, easing: 'linear' }] } as MediaClip;
    const finding = classifyItem(c).findings.find((f) => f.feature === 'whips');
    expect(finding?.parity).toBe('renderRequired');
    expect(finding?.reason).toBe('A whip is applied only in the render; the preview shows the cut.');
  });
  it('a plain document has no document findings', () => {
    expect(classifyParity(doc([track(TRACKS.v1, 'video', [media('m', 0, 100)])])).documentFindings).toBeUndefined();
  });
});
