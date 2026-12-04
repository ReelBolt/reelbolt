/**
 * A screen insert as the person creates it: the clip under the screen, one tracked region `r{n}` read by the
 * insert-regions route, and the content to place. It writes the SAME document PinScreen writes — `addTrack`
 * when there is no Inserts track and one `placeOnTop` of an insert clip carrying only an `insertIntent`
 * (`mediaRef`, `regionId`, `content`, `surface`, `matte`, `reflections`, optional `fit`/`overscan`). No quad,
 * surface, plates or asset ref: the engine resolves them at render through its one insert resolver.
 */

import type { EditOp } from '../engine';
import type { EditTimeline, InsertClip, InsertContentRef, InsertIntent, MediaClip, Track } from '../types';
import { mediaRefOf } from '../preview/scheduler';
import type { InsertRegion } from '../api/insert-regions';

export const INSERTS_TRACK_NAME = 'Inserts';
export const PIN_SCREEN_OVERSCAN = 0.02;
export const PIN_SCREEN_SURFACE = 'auto';
export const PIN_SCREEN_MATTE = 'inherit';
export const PIN_SCREEN_REFLECTIONS = 'inherit';
export const REGION_ID = /^r\d+$/;

export type PinScreenSurface = 'auto' | 'flat' | 'mesh';
export type PinScreenMatte = 'inherit' | 'none';
export type PinScreenReflections = 'inherit' | 'none';
export type PinScreenFit = 'auto' | 'contain' | 'cover' | 'stretch';

export type PinScreenWords = {
  surface: PinScreenSurface;
  matte: PinScreenMatte;
  reflections: PinScreenReflections;
  fit?: PinScreenFit | null;
  overscan?: number | null;
};

export const PIN_SCREEN_WORD_DEFAULTS: PinScreenWords = {
  surface: PIN_SCREEN_SURFACE,
  matte: PIN_SCREEN_MATTE,
  reflections: PIN_SCREEN_REFLECTIONS,
  fit: null,
  overscan: null,
};

export type PinScreenRefusal =
  | 'not-media'
  | 'no-region'
  | 'region-outside-clip'
  | 'no-window'
  | 'no-content';

export type PinWindow = { recordIn: number; recordOut: number };

export type PinWindowResult = { window: PinWindow; refusal: null } | { window: null; refusal: PinScreenRefusal };

export function documentFps(doc: Pick<EditTimeline, 'settings'>): number {
  const { num, den } = doc.settings.rate;
  return den === 0 || num === 0 ? 30 : num / den;
}

/**
 * The record window a region occupies on the program, from the clip's source window exactly as the reads
 * resolve it: playback rate, reverse and hold. A reversed clip plays its window from the high edge down, so
 * the region's source range maps mirrored. A hold clip repeats one source frame and the pin covers the
 * clip's own window when the region tracked that frame.
 */
export function pinWindowFor(clip: MediaClip, region: InsertRegion, fps: number): PinWindowResult {
  if (!(fps > 0) || !Number.isFinite(fps)) return { window: null, refusal: 'no-window' };
  const rate = clip.playbackRate && clip.playbackRate > 0 && Number.isFinite(clip.playbackRate) ? clip.playbackRate : 1;
  const sourceIn = clip.sourceIn ?? 0;
  const recordLength = clip.recordOut - clip.recordIn;
  const sourceLength = clip.hold ? 1 : Math.max(1, Math.round(recordLength * rate));
  const lowSec = sourceIn / fps;
  const highSec = (sourceIn + sourceLength) / fps;
  const epsilon = 1e-6;

  if (clip.hold) {
    if (lowSec < region.sourceInSec - epsilon || lowSec > region.sourceOutSec + epsilon) {
      return { window: null, refusal: 'region-outside-clip' };
    }
    return recordLength > 0 ? { window: { recordIn: clip.recordIn, recordOut: clip.recordOut }, refusal: null } : { window: null, refusal: 'no-window' };
  }

  if (region.sourceInSec < lowSec - epsilon || region.sourceOutSec > highSec + epsilon) {
    return { window: null, refusal: 'region-outside-clip' };
  }

  const clipInSec = clip.recordIn / fps;
  const mappedIn = clip.reverse ? clipInSec + (highSec - region.sourceOutSec) / rate : clipInSec + (region.sourceInSec - lowSec) / rate;
  const mappedOut = clip.reverse ? clipInSec + (highSec - region.sourceInSec) / rate : clipInSec + (region.sourceOutSec - lowSec) / rate;
  const recordIn = Math.round(mappedIn * fps);
  const recordOut = Math.round(mappedOut * fps);
  return recordOut > recordIn ? { window: { recordIn, recordOut }, refusal: null } : { window: null, refusal: 'no-window' };
}

export function pinIntent(mediaRef: string, regionId: string, content: InsertContentRef, words: PinScreenWords): InsertIntent {
  const intent: InsertIntent = {
    mediaRef,
    regionId,
    content,
    surface: words.surface,
    matte: words.matte,
    reflections: words.reflections,
  };
  if (words.fit && words.fit !== 'auto') intent.fit = words.fit;
  if (words.overscan !== undefined && words.overscan !== null && words.overscan !== PIN_SCREEN_OVERSCAN) intent.overscan = words.overscan;
  return intent;
}

export interface BuildPinScreenOptions {
  doc: EditTimeline;
  clip: MediaClip;
  region: InsertRegion;
  content: InsertContentRef | null;
  words?: PinScreenWords;
  newId: () => string;
  newTrackId: () => string;
}

export interface PinScreenPlan {
  ops: EditOp[];
  insertId: string | null;
  refusal: PinScreenRefusal | null;
}

export function buildPinScreenOps(options: BuildPinScreenOptions): PinScreenPlan {
  const { doc, clip, region, content, newId, newTrackId } = options;
  const words = options.words ?? PIN_SCREEN_WORD_DEFAULTS;
  if (clip.type !== 'mediaClip') return { ops: [], insertId: null, refusal: 'not-media' };
  if (!REGION_ID.test(region.id)) return { ops: [], insertId: null, refusal: 'no-region' };
  if (!content) return { ops: [], insertId: null, refusal: 'no-content' };

  const mediaRef = mediaRefOf(clip.assetRef);
  if (!mediaRef) return { ops: [], insertId: null, refusal: 'not-media' };

  const window = pinWindowFor(clip, region, documentFps(doc));
  if (!window.window) return { ops: [], insertId: null, refusal: window.refusal };

  const insert: InsertClip = {
    id: newId(),
    type: 'insertClip',
    name: 'Insert',
    recordIn: window.window.recordIn,
    recordOut: window.window.recordOut,
    enabled: true,
    insertIntent: pinIntent(mediaRef, region.id, content, words),
  };

  const existing = insertsTrack(doc);
  const ops: EditOp[] = [];
  let trackId = existing?.id ?? null;
  if (!trackId) {
    trackId = newTrackId();
    const track: Track = { id: trackId, kind: 'video', name: INSERTS_TRACK_NAME, height: 64, locked: false, enabled: true, mute: false, solo: false, items: [] };
    ops.push({ type: 'addTrack', index: doc.tracks.length, track });
  }
  ops.push({ type: 'placeOnTop', trackId, item: insert });
  return { ops, insertId: insert.id, refusal: null };
}

function insertsTrack(doc: EditTimeline): Track | null {
  return doc.tracks.find((t) => t.kind === 'video' && t.name === INSERTS_TRACK_NAME) ?? null;
}

export type ContentRefParse = { content: InsertContentRef; refusal: null } | { content: null; refusal: 'no-content' | 'step-content' };

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const EMPTY_GUID = '00000000-0000-0000-0000-000000000000';

export function parseContentRef(text: string): ContentRefParse {
  const token = text.trim();
  if (token.length === 0) return { content: null, refusal: 'no-content' };
  const [kind, value] = token.includes(':') ? [token.slice(0, token.indexOf(':')).trim(), token.slice(token.indexOf(':') + 1).trim()] : ['', token];
  if (kind === 'Step') return { content: null, refusal: 'step-content' };
  if (kind === 'StepResult') return GUID.test(value) && value !== EMPTY_GUID ? { content: { from: 'StepResult', stepResultId: value }, refusal: null } : { content: null, refusal: 'no-content' };
  if (kind === 'ProjectFile' || kind === '') return GUID.test(value) && value !== EMPTY_GUID ? { content: { from: 'ProjectFile', projectFileId: value }, refusal: null } : { content: null, refusal: 'no-content' };
  return { content: null, refusal: 'no-content' };
}

export function contentForFile(fileId: string): InsertContentRef | null {
  return GUID.test(fileId) && fileId !== EMPTY_GUID ? { from: 'ProjectFile', projectFileId: fileId } : null;
}
