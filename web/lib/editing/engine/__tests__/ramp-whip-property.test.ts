/** @vitest-environment node */
/** N35: the clip's speed ramp and whips are `setProperty` fields — closed shapes, the validator's bounds, one undo step. */
import { describe, expect, it } from 'vitest';
import { apply, assertInvariants, EditEngineError, SET_PROPERTY_ALLOWLIST } from '../index';
import { createEditorStore } from '../../store/editor-store';
import { doc, media, track, TRACKS } from '../../__tests__/fixtures';
import type { ClipWhip, EditTimeline, MediaClip, SpeedRamp } from '../../types';

const CLIP = 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee35';
const clip = (): MediaClip =>
  ({ id: CLIP, type: 'mediaClip', name: 'Clip', recordIn: 0, recordOut: 100, assetRef: { kind: 'projectFile', projectFileId: '7d3c2b1a-0f9e-4d8c-b7a6-5f4e3d2c1b01' }, sourceIn: 0, playbackRate: 1, enabled: true }) as MediaClip;
const timeline = (): EditTimeline =>
  ({
    schemaVersion: 2, id: '0e4d2c1b-7a6f-4e3d-8c2b-1a0f9e8d7c35', projectId: '5b0f6c1e-2a3d-4c8e-9f10-1a2b3c4d5e35', name: 'T', markers: [],
    settings: { width: 1920, height: 1080, rate: { num: 30, den: 1 }, sampleRate: 48000, pixelAspect: { num: 1, den: 1 }, aspectPolicy: 'fit', startTimecodeFrames: 0 },
    tracks: [{ id: '11111111-2222-4333-8444-555555555535', kind: 'video', name: 'T', color: null, height: 64, locked: false, enabled: true, mute: false, solo: false, busId: null, items: [clip()] }],
  }) as unknown as EditTimeline;
const setWhips = (value: unknown) => ({ type: 'setProperty', itemId: CLIP, key: 'whips', value }) as never;
const setRamp = (value: unknown) => ({ type: 'setProperty', itemId: CLIP, key: 'speedRamp', value }) as never;

const whipOut: ClipWhip = { side: 'out', frames: 8, fromOffset: 0.5, toOffset: 0, blurSigma: 14, easing: 'linear' };
const whipIn: ClipWhip = { side: 'in', frames: 6, fromOffset: -0.5, toOffset: 0, blurSigma: 14, easing: 'linear' };

describe('whips through setProperty', () => {
  it('is allowlisted on media clips and writes the closed shape', () => {
    expect(SET_PROPERTY_ALLOWLIST.mediaClip).toContain('whips');
    const { doc: next } = apply(timeline(), setWhips([whipIn, whipOut]));
    expect((next.tracks[0].items[0] as MediaClip).whips).toStrictEqual([whipIn, whipOut]);
    assertInvariants(next, { ids: 'guid' });
  });

  it('inverts to the previous value and clears with undefined', () => {
    const start = timeline();
    const { doc: written, inverse } = apply(start, setWhips([whipOut]));
    const back = inverse.reduce((d, op) => apply(d, op, { inverse: true }).doc, written);
    expect((back.tracks[0].items[0] as MediaClip).whips).toBeUndefined();
    expect((apply(written, setWhips(undefined)).doc.tracks[0].items[0] as MediaClip).whips).toBeUndefined();
  });

  it('refuses each out-of-bounds field with the validator sentence', () => {
    expect(() => apply(timeline(), setWhips([{ ...whipOut, frames: 0 }]))).toThrow(/whip frames must be in \[1, 120\]/);
    expect(() => apply(timeline(), setWhips([{ ...whipOut, frames: 121 }]))).toThrow(/whip frames must be in \[1, 120\]/);
    expect(() => apply(timeline(), setWhips([{ ...whipOut, fromOffset: 4.5 }]))).toThrow(/whip offsets must be finite and within ±4/);
    expect(() => apply(timeline(), setWhips([{ ...whipOut, blurSigma: 129 }]))).toThrow(/whip blurSigma must be in \[0, 128\]/);
    expect(() => apply(timeline(), setWhips([{ ...whipOut, easing: 'easeIn' }]))).toThrow(/whip easing 'easeIn' must be linear/);
    expect(() => apply(timeline(), setWhips([whipIn, whipOut, whipOut]))).toThrow(/at most 2 whips/);
    expect(() => apply(timeline(), setWhips([whipIn, { ...whipIn }]))).toThrow(/at most one whip per side/);
  });

  it('refuses whips in the document invariants too', () => {
    const bad = timeline();
    (bad.tracks[0].items[0] as MediaClip).whips = [{ ...whipOut, frames: 999 }];
    expect(() => assertInvariants(bad, { ids: 'guid' })).toThrow(/tracks\[0\]\.items\[0\]\.whips\[0\]\.frames/);
  });

  it('one dispatch of the whips is one undo step', () => {
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: doc([track(TRACKS.v1, 'video', [media('c1', 0, 60)])]), revision: 1 });
    const before = structuredClone(store.getState().doc);
    store.dispatch({ type: 'setProperty', itemId: 'c1', key: 'whips', value: [whipOut] });
    expect(((store.getState().doc.tracks[0].items[0] as MediaClip).whips ?? []).length).toBe(1);
    expect(store.undo()).toBe(true);
    expect(store.getState().doc).toStrictEqual(before);
  });
});

describe('speed ramp through setProperty', () => {
  const ramp: SpeedRamp = { fromRate: 0.5, toRate: 1.5, easing: 'linear' };

  it('writes the pair and easing, and inverts to absent', () => {
    const { doc: next, inverse } = apply(timeline(), setRamp(ramp));
    expect((next.tracks[0].items[0] as MediaClip).speedRamp).toStrictEqual(ramp);
    assertInvariants(next, { ids: 'guid' });
    const back = inverse.reduce((d, op) => apply(d, op, { inverse: true }).doc, next);
    expect((back.tracks[0].items[0] as MediaClip).speedRamp).toBeUndefined();
  });

  it('refuses a ramp whose rates do not average to the clip rate, and a held clip', () => {
    expect(() => apply(timeline(), setRamp({ fromRate: 1, toRate: 0.25, easing: 'easeInOut' }))).toThrow(/average rate/);
    const held = timeline();
    (held.tracks[0].items[0] as MediaClip).hold = true;
    expect(() => apply(held, setRamp(ramp))).toThrow(/held clip cannot carry a speed ramp/);
    expect(() => apply(timeline(), setRamp({ fromRate: 0.01, toRate: 1, easing: 'linear' }))).toThrow(EditEngineError);
  });

  it('one dispatch of the ramp is one undo step', () => {
    const store = createEditorStore({ timelineId: 't', projectId: 'p', doc: doc([track(TRACKS.v1, 'video', [media('c1', 0, 60)])]), revision: 1 });
    const before = structuredClone(store.getState().doc);
    store.dispatch({ type: 'setProperty', itemId: 'c1', key: 'speedRamp', value: ramp });
    expect((store.getState().doc.tracks[0].items[0] as MediaClip).speedRamp).toStrictEqual(ramp);
    expect(store.undo()).toBe(true);
    expect(store.getState().doc).toStrictEqual(before);
  });
});
