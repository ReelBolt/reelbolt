/** @vitest-environment node */
/** T-048: the per-clip `audio` field through the engine — allowlisted on media clips, closed words, undoable. */
import { describe, expect, it } from 'vitest';
import { apply, assertInvariants, CLIP_AUDIO_STATES, EditEngineError, SET_PROPERTY_ALLOWLIST } from '../index';
import type { EditTimeline, MediaClip } from '../../types';

const clip = (id: string): MediaClip =>
  ({ id, type: 'mediaClip', name: id, recordIn: 0, recordOut: 100, assetRef: { kind: 'projectFile', projectFileId: '7d3c2b1a-0f9e-4d8c-b7a6-5f4e3d2c1b01' }, sourceIn: 0, playbackRate: 1, enabled: true }) as MediaClip;
const CLIP = 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee01';
const doc = (kind: 'video' | 'audio' = 'video'): EditTimeline =>
  ({
    schemaVersion: 2, id: '0e4d2c1b-7a6f-4e3d-8c2b-1a0f9e8d7c61', projectId: '5b0f6c1e-2a3d-4c8e-9f10-1a2b3c4d5e60', name: 'T', markers: [],
    settings: { width: 1920, height: 1080, rate: { num: 30, den: 1 }, sampleRate: 48000, pixelAspect: { num: 1, den: 1 }, aspectPolicy: 'fit', startTimecodeFrames: 0 },
    tracks: [{ id: '11111111-2222-4333-8444-555555555501', kind, name: 'T', color: null, height: 64, locked: false, enabled: true, mute: false, solo: false, busId: null, items: [clip(CLIP)] }],
  }) as unknown as EditTimeline;
const set = (value: unknown) => ({ type: 'setProperty', itemId: CLIP, key: 'audio', value }) as never;

describe('clip audio engine contract', () => {
  it('is allowlisted on mediaClip only; the words are the contract catalogue', () => {
    expect(SET_PROPERTY_ALLOWLIST.mediaClip).toContain('audio');
    expect(SET_PROPERTY_ALLOWLIST.titleClip).not.toContain('audio');
    expect(CLIP_AUDIO_STATES).toEqual(['mix', 'muted']);
  });

  it('sets both words and undoes through the inverse', () => {
    for (const word of CLIP_AUDIO_STATES) {
      const { doc: next, inverse } = apply(doc(), set(word));
      expect((next.tracks[0].items[0] as MediaClip).audio).toBe(word);
      assertInvariants(next, { ids: 'guid' });
      const back = inverse.reduce((d, op) => apply(d, op, { inverse: true }).doc, next);
      expect((back.tracks[0].items[0] as MediaClip).audio).toBeUndefined();
    }
  });

  it('absent and null both read as mix; clearing removes the explicit state', () => {
    const plain = doc();
    expect(() => assertInvariants(plain, { ids: 'guid' })).not.toThrow();
    (plain.tracks[0].items[0] as unknown as { audio: null }).audio = null;
    expect(() => assertInvariants(plain, { ids: 'guid' })).not.toThrow();
    const set1 = apply(doc(), set('muted')).doc;
    expect((apply(set1, set(undefined)).doc.tracks[0].items[0] as MediaClip).audio).toBeUndefined();
  });

  it('refuses an unknown or wrong-case word in a setProperty and in a stored document', () => {
    expect(() => apply(doc(), set('Muted'))).toThrow(EditEngineError);
    expect(() => apply(doc(), set('silent'))).toThrow(EditEngineError);
    const bad = doc();
    (bad.tracks[0].items[0] as unknown as { audio: string }).audio = 'silent';
    expect(() => assertInvariants(bad, { ids: 'guid' })).toThrow(/tracks\[0\]\.items\[0\]\.audio/);
  });
});
