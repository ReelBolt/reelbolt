/** @vitest-environment node */
/** A title drawn as the compile draws it is edited through its band; the text rules match the server's cleaner. */
import { describe, expect, it } from 'vitest';
import { apply, applyAll, assertInvariants, EditEngineError } from '../index';
import type { EditTimeline, TitleClip } from '../../types';
import { bandAccentBox } from '../band-title';

const TITLE = 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee02';
const PLAIN = 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee03';
const title = (id: string, extra: Record<string, unknown> = {}): TitleClip =>
  ({ id, type: 'titleClip', name: 'T', recordIn: id === TITLE ? 0 : 200, recordOut: id === TITLE ? 100 : 300, text: 'Hello', fontSize: 48, fontFamily: 'Arial', color: '#FFFFFF', enabled: true, ...extra }) as unknown as TitleClip;
const doc = (band: Record<string, unknown> = {}): EditTimeline =>
  ({
    schemaVersion: 2, id: '0e4d2c1b-7a6f-4e3d-8c2b-1a0f9e8d7c62', projectId: '5b0f6c1e-2a3d-4c8e-9f10-1a2b3c4d5e61', name: 'T', markers: [],
    settings: { width: 1920, height: 1080, rate: { num: 30, den: 1 }, sampleRate: 48000, pixelAspect: { num: 1, den: 1 }, aspectPolicy: 'fit', startTimecodeFrames: 0 },
    tracks: [{ id: '11111111-2222-4333-8444-555555555502', kind: 'video', name: 'T', color: null, height: 64, locked: false, enabled: true, mute: false, solo: false, busId: null,
      items: [title(TITLE, { band: { x: 0, y: 0.6, w: 1, h: 0.4, edge: 'bottom', textHeight: 0.05 }, ...band }), title(PLAIN)] }],
  }) as unknown as EditTimeline;
const ch = (value: number) => ({ value, keys: null });
const set = (itemId: string, key: string, value: unknown) => ({ type: 'setProperty', itemId, key, value }) as never;

describe('band title', () => {
  const bandOf = (d: EditTimeline) => (d.tracks[0].items[0] as unknown as { band: Record<string, unknown> }).band;
  const itemOf = (d: EditTimeline) => d.tracks[0].items[0] as unknown as Record<string, unknown>;
  const undo = (before: EditTimeline, op: never) => {
    const done = apply(before, op);
    return applyAll(done.doc, done.inverse);
  };

  it('moves the band for a position, clamped to the canvas, with no position stored', () => {
    const d = doc({ band: { x: 0.1, y: 0.1, w: 0.5, h: 0.3, edge: 'center', textHeight: 0.05 } });
    const done = apply(d, set(TITLE, 'position', 'bottomRight')).doc;
    expect(bandOf(done)).toMatchObject({ x: 0.5, y: 0.7 });
    expect(itemOf(done).position).toBeUndefined();
    expect(() => apply(d, set(TITLE, 'position', 'nowhere'))).toThrow(/3x3 text pad/);
  });

  it('scales the text height and the box for a font size and for a resize', () => {
    const d = doc({ box: { color: '#000000', opacity: 0.45, padding: 0.02, widthPct: 70, heightPct: 20 } });
    const sized = apply(d, set(TITLE, 'fontSize', 72)).doc;
    expect(bandOf(sized).textHeight).toBe(0.0667);
    expect(itemOf(sized).box).toMatchObject({ widthPct: 93, heightPct: 27 });
    const resized = apply(d, set(TITLE, 'transform', { scale: ch(1.5) })).doc;
    expect(bandOf(resized).textHeight).toBe(0.075);
    expect(itemOf(resized).box).toMatchObject({ widthPct: 100, heightPct: 30 });
  });

  it('moves the band by a drag offset and stores no transform', () => {
    const done = apply(doc({ band: { x: 0.1, y: 0.1, w: 0.5, h: 0.3, edge: 'center', textHeight: 0.05 } }), set(TITLE, 'transform', { positionX: ch(0.1), positionY: ch(0.3) })).doc;
    expect(bandOf(done)).toMatchObject({ x: 0.2, y: 0.4 });
    expect(itemOf(done).transform).toBeUndefined();
  });

  it.each([
    ['a template', 'template', 'card'],
    ['a rotation', 'transform', { rotation: ch(15) }],
    ['an opacity below full', 'transform', { opacity: ch(0.5) }],
    ['a keyframe', 'transform', { positionX: { value: 0, keys: [{ frame: 0, value: 0, interp: 'linear' }, { frame: 5, value: 0.2, interp: 'linear' }] } }],
  ])('makes the title a plain title for %s and one undo restores the band, subtext and fade', (_name, key, value) => {
    const d = doc({ subtext: 'Second line', fadeMs: 300 });
    const done = apply(d, set(TITLE, key, value)).doc;
    expect(itemOf(done).band).toBeUndefined();
    expect(itemOf(done).subtext).toBeUndefined();
    expect(itemOf(done).fadeMs).toBeUndefined();
    expect(() => assertInvariants(done, { ids: 'guid' })).not.toThrow();
    expect(undo(d, set(TITLE, key, value))).toEqual(d);
  });

  it('undoes a move and a font size in one step each', () => {
    const d = doc({ box: { color: '#000000', opacity: 0.45, padding: 0.02, widthPct: 70, heightPct: 20 } });
    expect(undo(d, set(TITLE, 'position', 'topLeft'))).toEqual(d);
    expect(undo(d, set(TITLE, 'fontSize', 72))).toEqual(d);
    expect(apply(d, set(TITLE, 'fontSize', 72)).inverse.length).toBeGreaterThan(0);
  });

  it('refuses a band that leaves the canvas', () => {
    expect(() => apply(doc(), set(TITLE, 'band', { x: 0.5, y: 0, w: 0.6, h: 0.3 }))).toThrow(/inside the canvas/);
  });

  it('still takes a text and a colour change', () => {
    expect(() => apply(doc(), set(TITLE, 'text', 'Other'))).not.toThrow();
    expect(() => apply(doc(), set(TITLE, 'color', '#FF0000'))).not.toThrow();
  });

  it('refuses a document with a template, position or transform on a band title', () => {
    expect(() => assertInvariants(doc({ template: 'card' }), { ids: 'guid' })).toThrow(EditEngineError);
    expect(() => assertInvariants(doc({ position: 'topLeft' }), { ids: 'guid' })).toThrow(/placed by its band/);
    expect(() => assertInvariants(doc({ transform: { positionX: { value: 0.1 } } }), { ids: 'guid' })).toThrow(/placed by its band/);
  });

  it('refuses a text or subtext the cleaner empties, and accepts what it keeps', () => {
    expect(() => assertInvariants(doc({ text: '\u{1F600}' }), { ids: 'guid' })).toThrow(/something that renders/);
    expect(() => assertInvariants(doc({ subtext: '\u{1F600}' }), { ids: 'guid' })).toThrow(/something that renders/);
    expect(() => assertInvariants(doc({ text: 'Café 5!', subtext: '...' }), { ids: 'guid' })).not.toThrow();
  });
});

describe('band title accent box', () => {
  it('lands on the rectangles the real-ffmpeg render test pins for the same edited bands (320x180)', () => {
    const box = { widthPct: 70, heightPct: 20 };
    const edited = (key: string, value: unknown) => {
      const d = doc({ band: { x: 0.25, y: 0.5, w: 0.5, h: 0.4, edge: 'center', textHeight: 0.05 }, box: { color: '#FF0000', opacity: 1, padding: 0.02, ...box } });
      const done = apply(d, set(TITLE, key, value)).doc.tracks[0].items[0] as unknown as { band: never; box: never };
      return bandAccentBox(done.band, done.box, 320, 180);
    };
    expect(edited('position', 'topLeft')).toEqual({ x: 24, y: 18, w: 112, h: 36 });
    expect(edited('transform', { positionX: { value: 0.25, keys: null }, positionY: { value: 0.1, keys: null } })).toEqual({ x: 184, y: 126, w: 112, h: 36 });
    expect(edited('fontSize', 72)).toEqual({ x: 85, y: 101, w: 149, h: 49 });
  });
});

describe('band title font size and stored size', () => {
  const textHeightAfter = (value: number) => ((apply(doc(), set(TITLE, 'fontSize', value)).doc.tracks[0].items[0] as unknown as { band: { textHeight: number }; fontSize: number }));

  it('clamps the text height to its range and keeps the stored font size in step', () => {
    expect(textHeightAfter(99999).band.textHeight).toBe(0.5);
    expect(textHeightAfter(0).band.textHeight).toBe(0.005);
    expect(textHeightAfter(72).fontSize).toBe(72);
    expect(textHeightAfter(99999).fontSize).toBe(540);
  });

  it('keeps the stored font size in step with a resize', () => {
    const done = apply(doc(), set(TITLE, 'transform', { scale: ch(2) })).doc.tracks[0].items[0] as unknown as { fontSize: number; band: { textHeight: number } };
    expect(done.band.textHeight).toBe(0.1);
    expect(done.fontSize).toBe(108);
  });

  it('refuses a transform channel outside its range, as for any title', () => {
    for (const value of [{ scale: ch(1000) }, { positionX: ch(1000) }, { opacity: ch(5) }, { rotation: ch(1000000) }]) {
      expect(() => apply(doc(), set(TITLE, 'transform', value))).toThrow(/inside its range/);
    }
  });
});
