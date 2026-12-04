import { describe, expect, it } from 'vitest';
import { apply, type EditOp } from '../engine';
import type { EditTimeline, InsertClip } from '../types';
import { assetRef, doc, media, track, TRACKS } from './fixtures';
import {
  INSERTS_TRACK_NAME,
  PIN_SCREEN_WORD_DEFAULTS,
  buildPinScreenOps,
  contentForFile,
  parseContentRef,
  pinIntent,
  pinWindowFor,
} from '../media/pin-screen';
import type { InsertRegion } from '../api/insert-regions';

const REGION: InsertRegion = {
  id: 'r1',
  sourceInSec: 0.5,
  sourceOutSec: 1.5,
  fps: 30,
  quadKeyframes: [{ frame: 15, corners: [{ x: 0.1, y: 0.1 }, { x: 0.9, y: 0.1 }, { x: 0.1, y: 0.9 }, { x: 0.9, y: 0.9 }] }],
  plateColor: '#204060',
};

const CONTENT = contentForFile(assetRef(2).projectFileId as string)!;

function applyAll(base: EditTimeline, ops: ReturnType<typeof buildPinScreenOps>['ops']): EditTimeline {
  let next = base;
  for (const op of ops) next = apply(next, op).doc;
  return next;
}

function inserted(base: EditTimeline, ops: ReturnType<typeof buildPinScreenOps>['ops']): InsertClip {
  const next = applyAll(base, ops);
  return next.tracks.flatMap((t) => t.items).find((i) => i.type === 'insertClip') as InsertClip;
}

describe('pinWindowFor', () => {
  it('maps the region source range onto the clip record window', () => {
    const clip = media('c1', 0, 60, 0);
    expect(pinWindowFor(clip, REGION, 30)).toEqual({ window: { recordIn: 15, recordOut: 45 }, refusal: null });
  });

  it('mirrors the range on a reversed clip', () => {
    const clip = media('c1', 0, 60, 0, { reverse: true });
    const region = { ...REGION, sourceInSec: 0.2, sourceOutSec: 0.8 };
    expect(pinWindowFor(clip, region, 30)).toEqual({ window: { recordIn: 36, recordOut: 54 }, refusal: null });
  });

  it('covers the clip window for a hold whose frame the region tracked', () => {
    const clip = media('c1', 0, 60, 10, { hold: true });
    expect(pinWindowFor(clip, { ...REGION, sourceInSec: 0.2, sourceOutSec: 0.5 }, 30)).toEqual({ window: { recordIn: 0, recordOut: 60 }, refusal: null });
  });

  it('refuses a region outside the part of the source the clip shows', () => {
    const clip = media('c1', 0, 60, 0);
    expect(pinWindowFor(clip, { ...REGION, sourceOutSec: 3 }, 30)).toEqual({ window: null, refusal: 'region-outside-clip' });
  });
});

describe('buildPinScreenOps', () => {
  const base = doc([track(TRACKS.v1, 'video', [media('c1', 0, 60, 0)])]);
  const clip = base.tracks[0].items[0] as Extract<ReturnType<typeof media>, { type: 'mediaClip' }>;

  it('creates ONE undoable action: addTrack Inserts then placeOnTop of an intent-only insert', () => {
    const plan = buildPinScreenOps({ doc: base, clip, region: REGION, content: CONTENT, newId: () => 'i1', newTrackId: () => 'ins' });
    expect(plan.refusal).toBeNull();
    expect(plan.ops.map((o) => o.type)).toEqual(['addTrack', 'placeOnTop']);
    const add = plan.ops[0];
    expect(add.type === 'addTrack' && add.track.name).toBe(INSERTS_TRACK_NAME);
    expect(add.type === 'addTrack' && add.index).toBe(base.tracks.length);
    const place = plan.ops[1];
    expect(place.type === 'placeOnTop' && place.item.id).toBe('i1');
    const insert = insertFrom(plan.ops);
    expect(insert.recordIn).toBe(15);
    expect(insert.recordOut).toBe(45);
    expect(insert.assetRef).toBeUndefined();
    expect(insert.quad).toBeUndefined();
    expect(insert.surface).toBeUndefined();
    expect(insert.plates).toBeUndefined();
    expect(insert.insertIntent).toEqual({
      mediaRef: `file:${assetRef(1).projectFileId}`,
      regionId: 'r1',
      content: CONTENT,
      surface: 'auto',
      matte: 'inherit',
      reflections: 'inherit',
    });
  });

  it('reuses an existing Inserts track instead of adding another', () => {
    const withTrack = doc([track(TRACKS.v1, 'video', [media('c1', 0, 60, 0)]), track('ins', 'video', [], { name: INSERTS_TRACK_NAME })]);
    const plan = buildPinScreenOps({ doc: withTrack, clip: withTrack.tracks[0].items[0] as typeof clip, region: REGION, content: CONTENT, newId: () => 'i1', newTrackId: () => 'other' });
    expect(plan.ops.map((o) => o.type)).toEqual(['placeOnTop']);
    expect(plan.ops[0].type === 'placeOnTop' && plan.ops[0].trackId).toBe('ins');
  });

  it('writes the words the person chose, and only an explicit fit or overscan when they differ from the defaults', () => {
    const intent = pinIntent(`file:${assetRef(1).projectFileId}`, 'r2', CONTENT, { surface: 'mesh', matte: 'none', reflections: 'none', fit: 'cover', overscan: 0.05 });
    expect(intent).toEqual({ mediaRef: `file:${assetRef(1).projectFileId}`, regionId: 'r2', content: CONTENT, surface: 'mesh', matte: 'none', reflections: 'none', fit: 'cover', overscan: 0.05 });
    expect(pinIntent('m', 'r1', CONTENT, PIN_SCREEN_WORD_DEFAULTS)).not.toHaveProperty('fit');
    expect(pinIntent('m', 'r1', CONTENT, PIN_SCREEN_WORD_DEFAULTS)).not.toHaveProperty('overscan');
  });

  it('produces a document the engine accepts and can undo in one batch', () => {
    const plan = buildPinScreenOps({ doc: base, clip, region: REGION, content: CONTENT, newId: () => 'i1', newTrackId: () => 'ins' });
    let next = base;
    const inverses: EditOp[] = [];
    for (const op of plan.ops) {
      const result = apply(next, op);
      inverses.push(...result.inverse);
      next = result.doc;
    }
    expect(next.tracks.some((t) => t.name === INSERTS_TRACK_NAME)).toBe(true);
    expect(inserted(base, plan.ops).insertIntent?.regionId).toBe('r1');
    let back = next;
    for (const inverse of inverses.reverse()) back = apply(back, inverse).doc;
    expect(back).toEqual(base);
  });

  it('creates nothing without a region, content, or a window', () => {
    expect(buildPinScreenOps({ doc: base, clip, region: { ...REGION, id: 'screen' }, content: CONTENT, newId: () => 'i1', newTrackId: () => 'ins' }).refusal).toBe('no-region');
    expect(buildPinScreenOps({ doc: base, clip, region: REGION, content: null, newId: () => 'i1', newTrackId: () => 'ins' }).refusal).toBe('no-content');
    expect(buildPinScreenOps({ doc: base, clip, region: { ...REGION, sourceOutSec: 9 }, content: CONTENT, newId: () => 'i1', newTrackId: () => 'ins' }).refusal).toBe('region-outside-clip');
  });
});

describe('content references', () => {
  it('reads a project file or a step result and refuses a run step', () => {
    expect(parseContentRef(`ProjectFile:${assetRef(2).projectFileId}`)).toEqual({ content: CONTENT, refusal: null });
    expect(parseContentRef(`StepResult:${assetRef(3).projectFileId}`)).toEqual({ content: { from: 'StepResult', stepResultId: assetRef(3).projectFileId }, refusal: null });
    expect(parseContentRef('Step:1')).toEqual({ content: null, refusal: 'step-content' });
    expect(parseContentRef('not-a-guid')).toEqual({ content: null, refusal: 'no-content' });
  });
});

function insertFrom(ops: ReturnType<typeof buildPinScreenOps>['ops']): InsertClip {
  const place = ops.find((o) => o.type === 'placeOnTop');
  if (!place || place.type !== 'placeOnTop') throw new Error('no placeOnTop');
  return place.item as InsertClip;
}
