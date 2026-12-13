/**
 * C2: the parity fields' rules, one definition for the engine's document check and `setProperty`.
 * Mirrors the C# `EditTimelineValidator` (ValidateIntent, ValidateMediaClipParity, ValidateTitleParity,
 * ValidateInsertSurface, ValidateParity). Each function returns the first problem as a message that
 * leads with the offending path, or `undefined`.
 */

import { ANNOTATION_KINDS, AUDIO_LAYOUTS, DUCK_DEPTHS, GRADE_HIGHLIGHT_TONES, GRADE_LOOKS, GRADE_SHADOW_TONES, GRADE_STRENGTHS, DUCK_RAMPS, INTENT_KINDS, INSERT_CONTENT_REF_FROM, INSERT_INTENT_FITS, INSERT_INTENT_MATTES, INSERT_INTENT_REFLECTIONS, INSERT_INTENT_SURFACES, LOUDNESS_WORDS, MAX_DENSE_KEYFRAMES, MAX_INSERT_PLATES, OVERLAY_AUDIO_WORDS, OVERLAY_FORMS, PURPOSE_WORDS, RAMP_EASINGS, SEAM_AUDIO_WORDS, SURFACE_KINDS, TITLE_BAND_EDGES, MAX_BAND_TEXT_CHARS, TITLE_SIZE_POLICIES, VOICE_OVER_MODES } from '../types';
import { INTERP_KINDS, TEXT_POSITIONS, TRANSITION_TYPES } from './ops';
import { isGuid } from '../ids';

type Obj = Record<string, unknown>;
const isObj = (v: unknown): v is Obj => typeof v === 'object' && v !== null && !Array.isArray(v);
const isNum = (v: unknown): v is number => typeof v === 'number' && Number.isFinite(v);
const inR = (v: unknown, lo: number, hi: number): boolean => isNum(v) && v >= lo && v <= hi;
const isHex = (v: unknown): boolean => typeof v === 'string' && /^#[0-9A-Fa-f]{6}$/.test(v);
/** Present and not null: for fields the C# record declares nullable. */
const has = (o: Obj, k: string): boolean => o[k] !== undefined && o[k] !== null;
/** Present even as null: for fields C# declares non-nullable, where an explicit null is refused. */
const set = (o: Obj, k: string): boolean => o[k] !== undefined;
const ID_PATTERN = /^[A-Za-z0-9_-]{1,64}$/;
const ANCHOR_KINDS: ReadonlySet<string> = new Set([
  'event', 'shot', 'speech', 'word', 'beat', 'downbeat', 'silence', 'gap', 'subject', 'insert', 'region', 'section', 'marker',
]);
const MARKER_ID_PATTERN = /^marker:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const NAMESPACED_ID_PATTERN = /^([a-z]+):[0-9a-f]{16}:[A-Za-z0-9_-]{1,64}$/;
// eslint-disable-next-line no-control-regex
const UNSAFE_TEXT = /[\u0000-\u0008\u000b-\u001f\u007f-\u009f\u202a-\u202e\u2066-\u2069\u200e\u200f\u061c\u200b-\u200d\u2060-\u2064\ufeff\u180e\u00ad]|[\u{E0000}-\u{E007F}]/u;
const safeText = (v: unknown, max: number): boolean => typeof v === 'string' && v.length <= max && !UNSAFE_TEXT.test(v);
const safeId = (v: unknown): boolean => typeof v === 'string' && ID_PATTERN.test(v);

/**
 * An anchor id the intent catalogue accepts: an id word, or a namespaced catalogue id
 * (`marker:{guid}` or `kind:{mediaKey}:{localId}`). Mirrors `EditTimelineValidator.IsAnchorId`.
 */
export function isAnchorId(v: unknown): boolean {
  if (typeof v !== 'string' || v.length === 0 || v.length > 96) return false;
  if (safeId(v)) return true;
  if (MARKER_ID_PATTERN.test(v)) return true;
  const parts = NAMESPACED_ID_PATTERN.exec(v);
  return parts !== null && ANCHOR_KINDS.has(parts[1]) && parts[1] !== 'marker';
}

export const MAX_ANNOTATIONS = 2000;
export const MAX_NOTE_LENGTH = 500;
export const MAX_MESH_SIDE = 16;

export function intentProblem(intent: unknown, path: string): string | undefined {
  if (intent === undefined || intent === null) return undefined;
  if (!isObj(intent)) return `${path} must be an object`;
  if (typeof intent.kind !== 'string' || !(INTENT_KINDS as readonly string[]).includes(intent.kind)) return `${path}.kind '${String(intent.kind)}' is not in the intent catalogue`;
  if (has(intent, 'anchorId') && !isAnchorId(intent.anchorId)) return `${path}.anchorId must be an engine id (1-64 letters, digits, '-' or '_') or a namespaced catalogue id`;
  if (has(intent, 'text') && !safeText(intent.text, MAX_NOTE_LENGTH)) return `${path}.text must be at most ${MAX_NOTE_LENGTH} characters with no control or bidi characters`;
  return undefined;
}

/** The rate a ramp averages to (quadratic easing weights; mirrors `EditTimelineValidator.RampAverageRate`). */
export function rampAverageRate(fromRate: number, toRate: number, easing: unknown): number {
  const weight = easing === 'easeIn' ? 1 / 3 : easing === 'easeOut' ? 2 / 3 : 0.5;
  return fromRate + (toRate - fromRate) * weight;
}
export const RAMP_RATE_TOLERANCE = 0.01;

/** `playbackRate` is the clip's own (default 1); a ramp must average to it. */
export function speedRampProblem(ramp: unknown, path: string, hold: boolean, playbackRate: unknown = 1, rateOwnerPath = path.replace(/\.speedRamp$/, '')): string | undefined {
  if (ramp === undefined || ramp === null) return undefined;
  if (!isObj(ramp)) return `${path} must be an object`;
  if (!inR(ramp.fromRate, 0.1, 16)) return `${path}.fromRate must be in [0.1, 16]`;
  if (!inR(ramp.toRate, 0.1, 16)) return `${path}.toRate must be in [0.1, 16]`;
  if (set(ramp, 'easing') && !(RAMP_EASINGS as readonly unknown[]).includes(ramp.easing)) return `${path}.easing '${String(ramp.easing)}' is not in the ramp-easing catalogue`;
  if (hold) return `${path} a held clip cannot carry a speed ramp`;
  if (playbackRate === null) return undefined;
  const rate = playbackRate === undefined ? 1 : playbackRate;
  const mean = rampAverageRate(ramp.fromRate as number, ramp.toRate as number, ramp.easing ?? 'linear');
  if (!isNum(rate) || Math.abs(rate - mean) > RAMP_RATE_TOLERANCE) return `${rateOwnerPath}.playbackRate must equal the speed ramp's average rate ${Number(mean.toFixed(3))} (within ${RAMP_RATE_TOLERANCE})`;
  return undefined;
}

export const MAX_WHIP_FRAMES = 120;
export const MAX_WHIP_OFFSET = 4;
export const MAX_WHIP_BLUR_SIGMA = 128;

/** The whips of a media clip: at most two (one per side), whole frames, signed slide offsets, a blur sigma and the compile's linear easing (mirrors `EditTimelineValidator.ValidateWhips`). */
export function whipsProblem(whips: unknown, path: string): string | undefined {
  if (whips === undefined || whips === null) return undefined;
  if (!Array.isArray(whips)) return `${path} must be an array of whips`;
  if (whips.length > 2) return `${path} at most 2 whips may be applied (one per side), found ${whips.length}`;
  const seenSides = new Set<string>();
  for (let i = 0; i < whips.length; i++) {
    const whip = whips[i];
    if (!isObj(whip)) return `${path}[${i}] whip must not be null`;
    if (typeof whip.side === 'string') {
      if (seenSides.has(whip.side)) return `${path} a clip may carry at most one whip per side`;
      seenSides.add(whip.side);
    }
    if (whip.side !== 'in' && whip.side !== 'out') return `${path}[${i}].side whip side '${String(whip.side)}' must be in or out`;
    if (!Number.isInteger(whip.frames) || (whip.frames as number) < 1 || (whip.frames as number) > MAX_WHIP_FRAMES) return `${path}[${i}].frames whip frames must be in [1, ${MAX_WHIP_FRAMES}], found ${String(whip.frames)}`;
    if (!inR(whip.fromOffset, -MAX_WHIP_OFFSET, MAX_WHIP_OFFSET) || !inR(whip.toOffset, -MAX_WHIP_OFFSET, MAX_WHIP_OFFSET)) return `${path}[${i}].fromOffset whip offsets must be finite and within ±${MAX_WHIP_OFFSET}, found ${String(whip.fromOffset)} and ${String(whip.toOffset)}`;
    if (!inR(whip.blurSigma, 0, MAX_WHIP_BLUR_SIGMA)) return `${path}[${i}].blurSigma whip blurSigma must be in [0, ${MAX_WHIP_BLUR_SIGMA}], found ${String(whip.blurSigma)}`;
    if (whip.easing !== 'linear') return `${path}[${i}].easing whip easing '${String(whip.easing)}' must be linear`;
  }
  return undefined;
}

export function borderProblem(border: unknown, path: string): string | undefined {
  if (border === undefined || border === null) return undefined;
  if (!isObj(border)) return `${path} must be an object`;
  if (!inR(border.width, 0, 0.1)) return `${path}.width must be in [0, 0.1]`;
  if (set(border, 'radius') && !inR(border.radius, 0, 0.5)) return `${path}.radius must be in [0, 0.5]`;
  if (set(border, 'color') && !isHex(border.color)) return `${path}.color must be a #RRGGBB string`;
  return undefined;
}

export function titleBoxProblem(box: unknown, path: string): string | undefined {
  if (box === undefined || box === null) return undefined;
  if (!isObj(box)) return `${path} must be an object`;
  if (set(box, 'opacity') && !inR(box.opacity, 0, 1)) return `${path}.opacity must be in [0, 1]`;
  if (set(box, 'padding') && !inR(box.padding, 0, 0.2)) return `${path}.padding must be in [0, 0.2]`;
  if (set(box, 'color') && !isHex(box.color)) return `${path}.color must be a #RRGGBB string`;
  if (has(box, 'widthPct') && !(Number.isInteger(box.widthPct) && inR(box.widthPct, 30, 100))) return `${path}.widthPct must be between 30 and 100`;
  if (has(box, 'heightPct') && !(Number.isInteger(box.heightPct) && inR(box.heightPct, 6, 40))) return `${path}.heightPct must be between 6 and 40`;
  return undefined;
}

/** True when the title text cleaner keeps something of `text` (mirrors the C# OverlayTextSanitizer: an allowed, non-space character). */
const rendersSomething = (text: string): boolean => /[\p{L}\p{N}\p{M}.!?"()\-—/&#@+]/u.test(text.normalize('NFC'));

/** N2: a band title is placed by its band, so it stores no template, position or transform (choosing one makes it a plain title). */
export const bandTitleStoredFieldMessage = (key: string): string =>
  `a band title is placed by its band: it stores no ${key} (choosing a template or a rotating transform makes it a plain title)`;

/** N2: a band title's band, subtext and fade (mirrors the C# ValidateTitleParity). */
export function titleBandProblem(fields: Obj, path: string): string | undefined {
  const band = fields.band;
  const hasBand = band !== undefined && band !== null;
  if (hasBand) {
    if (!isObj(band)) return `${path}.band must be an object`;
    if (!inR(band.x, 0, 1)) return `${path}.band.x must be in [0, 1]`;
    if (!inR(band.y, 0, 1)) return `${path}.band.y must be in [0, 1]`;
    if (!inR(band.w, 0.01, 1)) return `${path}.band.w must be in [0.01, 1]`;
    if (!inR(band.h, 0.01, 1)) return `${path}.band.h must be in [0.01, 1]`;
    if (set(band, 'textHeight') && !inR(band.textHeight, 0.005, 0.5)) return `${path}.band.textHeight must be in [0.005, 0.5]`;
    if ((band.x as number) + (band.w as number) > 1 + 1e-9) return `${path}.band.w must end inside the canvas (x + w <= 1)`;
    if ((band.y as number) + (band.h as number) > 1 + 1e-9) return `${path}.band.h must end inside the canvas (y + h <= 1)`;
    if (set(band, 'edge') && !(TITLE_BAND_EDGES as readonly unknown[]).includes(band.edge)) return `${path}.band.edge '${String(band.edge)}' is not top, center or bottom`;
    if (typeof fields.text === 'string' && fields.text.length > MAX_BAND_TEXT_CHARS) return `${path}.text is at most ${MAX_BAND_TEXT_CHARS} characters on a band title`;
    if (typeof fields.text === 'string' && fields.text.length <= MAX_BAND_TEXT_CHARS && !rendersSomething(fields.text)) return `${path}.text a band title's text must have something that renders`;
    for (const key of ['template', 'position', 'transform']) if (has(fields, key)) return `${path}.${key} ${bandTitleStoredFieldMessage(key)}`;
  }
  if (has(fields, 'subtext')) {
    if (!hasBand) return `${path}.subtext needs a band`;
    const sub = fields.subtext;
    if (typeof sub !== 'string' || sub.length > MAX_BAND_TEXT_CHARS || !rendersSomething(sub)) return `${path}.subtext must be 1 to ${MAX_BAND_TEXT_CHARS} characters with something that renders`;
  }
  if (has(fields, 'fadeMs') && (!hasBand || !(Number.isInteger(fields.fadeMs) && inR(fields.fadeMs, 0, 5000)))) return `${path}.fadeMs must be between 0 and 5000, on a band title`;
  return undefined;
}

export function sizePolicyProblem(v: unknown, path: string): string | undefined {
  if (v === undefined || v === null) return undefined;
  return (TITLE_SIZE_POLICIES as readonly unknown[]).includes(v) ? undefined : `${path} '${String(v)}' is not in the size-policy catalogue`;
}

export function legibilityFloorProblem(v: unknown, path: string): string | undefined {
  if (v === undefined || v === null) return undefined;
  return inR(v, 0, 0.2) ? undefined : `${path} must be in [0, 0.2]`;
}

export function reflectionsProblem(r: unknown, path: string): string | undefined {
  if (r === undefined || r === null) return undefined;
  if (!isObj(r)) return `${path} must be an object`;
  if (set(r, 'strength') && !inR(r.strength, 0, 1)) return `${path}.strength must be in [0, 1]`;
  if (set(r, 'blur') && !inR(r.blur, 0, 1)) return `${path}.blur must be in [0, 1]`;
  return undefined;
}

export function contentDipsProblem(d: unknown, path: string): string | undefined {
  if (d === undefined || d === null) return undefined;
  if (d === 'Freeze' || d === 'Cut') return undefined;
  return `${path} must be 'Freeze' or 'Cut'`;
}

export function contentFillProblem(fill: unknown, fields: Record<string, unknown>, path: string): string | undefined {
  if (fill === undefined || fill === null) return undefined;
  if (typeof fill !== 'string' || !/^#[0-9A-Fa-f]{6}$/.test(fill)) return `${path} must be a '#RRGGBB' colour`;
  if ((fields.assetRef !== undefined && fields.assetRef !== null) || (fields.insertIntent !== undefined && fields.insertIntent !== null)) {
    return `${path} is a solid fill or content, never both`;
  }
  return undefined;
}

export function surfaceProblem(s: unknown, path: string): string | undefined {
  if (s === undefined || s === null) return undefined;
  if (!isObj(s)) return `${path} must be an object`;
  const kind = s.kind === undefined ? 'flat' : s.kind;
  if (!(SURFACE_KINDS as readonly unknown[]).includes(kind)) return `${path}.kind '${String(kind)}' is not in the surface catalogue`;
  if (set(s, 'columns') && !Number.isInteger(s.columns)) return `${path}.columns must be an integer`;
  if (set(s, 'rows') && !Number.isInteger(s.rows)) return `${path}.rows must be an integer`;
  const cols = isNum(s.columns) ? s.columns : 0;
  const rows = isNum(s.rows) ? s.rows : 0;
  const points = Array.isArray(s.points) ? s.points : undefined;
  if (kind === 'flat') return (points && points.length > 0) || cols !== 0 || rows !== 0 ? `${path} a flat surface carries no mesh points` : undefined;
  if (!Number.isInteger(cols) || !Number.isInteger(rows) || cols < 2 || cols > MAX_MESH_SIDE || rows < 2 || rows > MAX_MESH_SIDE) return `${path}.columns a mesh needs columns and rows in [2, ${MAX_MESH_SIDE}]`;
  if (!points || points.length !== cols * rows) return `${path}.points a mesh needs exactly columns x rows (${cols * rows}) points`;
  for (let i = 0; i < points.length; i++) {
    const p = points[i];
    if (!isObj(p) || !inR(p.x, -1, 2) || !inR(p.y, -1, 2)) return `${path}.points[${i}] mesh points must be finite and in [-1, 2]`;
  }
  return undefined;
}

/** A keyframed number in [min, max], at most `maxKeys` keys in strictly increasing frame order. */
export function keyframedProblem(k: unknown, path: string, min: number, max: number, maxKeys: number): string | undefined {
  if (k === undefined || k === null) return undefined;
  if (!isObj(k)) return `${path} must be an object`;
  if (set(k, 'value') && !inR(k.value, min, max)) return `${path}.value must be in [${min}, ${max}]`;
  if (!has(k, 'keys')) return undefined;
  if (!Array.isArray(k.keys)) return `${path}.keys must be an array`;
  if (k.keys.length > maxKeys) return `${path}.keys a keyframed value must carry at most ${maxKeys} keyframes`;
  let prev = Number.NEGATIVE_INFINITY;
  for (let i = 0; i < k.keys.length; i++) {
    const key = k.keys[i];
    if (!isObj(key) || !inR(key.value, min, max)) return `${path}.keys[${i}].value must be in [${min}, ${max}]`;
    const frame = key.frame;
    if (typeof frame !== 'number' || !Number.isInteger(frame) || frame <= prev) return `${path}.keys[${i}].frame keyframes must be strictly increasing integers`;
    if (set(key, 'interp') && !(INTERP_KINDS as readonly unknown[]).includes(key.interp)) return `${path}.keys[${i}].interp is not an interpolation kind`;
    prev = frame;
  }
  return undefined;
}

export const duckProblem = (k: unknown, path: string): string | undefined => keyframedProblem(k, path, -60, 0, MAX_DENSE_KEYFRAMES);
export const generatorOpacityProblem = (k: unknown, path: string): string | undefined => keyframedProblem(k, path, 0, 1, 256);

export function purposeProblem(v: unknown, path: string): string | undefined {
  if (v === undefined || v === null) return undefined;
  return (PURPOSE_WORDS as readonly unknown[]).includes(v) ? undefined : `${path} '${String(v)}' is not in the purpose catalogue`;
}

export function overlayProblem(o: unknown, path: string): string | undefined {
  if (o === undefined || o === null) return undefined;
  if (!isObj(o)) return `${path} must be an object`;
  if (!(OVERLAY_FORMS as readonly unknown[]).includes(o.form)) return `${path}.form '${String(o.form)}' is not in the overlay catalogue`;
  if (set(o, 'anchor') && !(TEXT_POSITIONS as readonly unknown[]).includes(o.anchor)) return `${path}.anchor '${String(o.anchor)}' is not on the position pad`;
  if (set(o, 'audio') && !(OVERLAY_AUDIO_WORDS as readonly unknown[]).includes(o.audio)) return `${path}.audio '${String(o.audio)}' is not in the overlay-audio catalogue`;
  if (set(o, 'size') && !(isNum(o.size) && o.size > 0 && o.size <= 1)) return `${path}.size must be in (0, 1]`;
  if (set(o, 'opacity') && !inR(o.opacity, 0, 1)) return `${path}.opacity must be in [0, 1]`;
  if (set(o, 'safeMargin') && o.safeMargin !== null && !inR(o.safeMargin, 0, 0.15)) return `${path}.safeMargin must be in [0, 0.15]`;
  if (set(o, 'box') && o.box !== null) return overlayBoxProblem(o.box, `${path}.box`);
  return undefined;
}

function overlayBoxProblem(b: unknown, path: string): string | undefined {
  if (!isObj(b)) return `${path} must be an object`;
  if (!inR(b.x, 0, 1)) return `${path}.x must be in [0, 1]`;
  if (!inR(b.y, 0, 1)) return `${path}.y must be in [0, 1]`;
  if (!(isNum(b.width) && b.width > 0 && b.width <= 1)) return `${path}.width must be in (0, 1]`;
  if (!(isNum(b.height) && b.height > 0 && b.height <= 1)) return `${path}.height must be in (0, 1]`;
  if ((b.x as number) + (b.width as number) > 1 + 1e-9) return `${path}.width runs past the right edge of the canvas`;
  if ((b.y as number) + (b.height as number) > 1 + 1e-9) return `${path}.height runs past the bottom edge of the canvas`;
  return undefined;
}

/** A well-formed asset reference: one kind with exactly its own id (mirrors `isAssetRef` in apply.ts). */
function isAssetRefShape(value: unknown): boolean {
  if (!isObj(value)) return false;
  const id = (name: string): boolean => typeof value[name] === 'string' && (value[name] as string).trim().length > 0;
  if (value.kind === 'projectFile') return id('projectFileId') && (value.stepResultId === undefined || value.stepResultId === null);
  if (value.kind === 'stepResult') return id('stepResultId') && (value.projectFileId === undefined || value.projectFileId === null);
  return false;
}

/** A plate's tracked quad: keys required (1..4096), strictly increasing integer frames, corners finite and in [-1, 2]. */
function plateQuadProblem(quad: unknown, path: string): string | undefined {
  if (!isObj(quad) || !Array.isArray(quad.keys) || quad.keys.length === 0) return `${path}.keys a plate needs a tracked quad with at least one keyframe`;
  if (quad.keys.length > MAX_DENSE_KEYFRAMES) return `${path}.keys a plate quad must carry at most ${MAX_DENSE_KEYFRAMES} keyframes`;
  let prev = Number.NEGATIVE_INFINITY;
  for (let i = 0; i < quad.keys.length; i++) {
    const key = quad.keys[i];
    const v = isObj(key) ? key.value : undefined;
    const corners = ['topLeft', 'topRight', 'bottomRight', 'bottomLeft'];
    if (!isObj(v) || !corners.every((c) => isObj(v[c]) && inR((v[c] as Obj).x, -1, 2) && inR((v[c] as Obj).y, -1, 2))) return `${path}.keys[${i}].value quad corners must be finite and in [-1, 2]`;
    if (!isObj(key) || !Number.isInteger(key.frame) || (key.frame as number) <= prev) return `${path}.keys[${i}].frame keyframes must be strictly increasing`;
    if (set(key, 'interp') && !(INTERP_KINDS as readonly unknown[]).includes(key.interp)) return `${path}.keys[${i}].interp is not an interpolation kind`;
    prev = key.frame as number;
  }
  return undefined;
}

function insertContentRefKind(from: unknown): (typeof INSERT_CONTENT_REF_FROM)[number] | undefined {
  if (typeof from !== 'string') return undefined;
  const trimmed = from.trim().toLowerCase();
  return INSERT_CONTENT_REF_FROM.find((kind) => kind.toLowerCase() === trimmed);
}

const EMPTY_GUID = '00000000-0000-0000-0000-000000000000';

/** An insert content reference: exactly the field its `from` kind names, non-empty (mirrors `InsertContentRef.Validate`). */
export function insertContentRefProblem(content: unknown, path: string): string | undefined {
  if (!isObj(content)) return `${path} must be an object`;
  const kind = insertContentRefKind(content.from);
  if (kind === undefined) return `${path}.from insertContentRef from must be ProjectFile, Step or StepResult`;
  const count = (has(content, 'projectFileId') ? 1 : 0) + (has(content, 'stepOrder') ? 1 : 0) + (has(content, 'stepResultId') ? 1 : 0);
  if (kind === 'ProjectFile') {
    if (!isGuid(content.projectFileId)) return `${path}.projectFileId an insert content project file must be a Guid (8-4-4-4-12 hex digits)`;
    if (content.projectFileId.toLowerCase() === EMPTY_GUID) return `${path} insertContentRef from=ProjectFile requires projectFileId and nothing else`;
    return count === 1 ? undefined : `${path} insertContentRef from=ProjectFile requires projectFileId and nothing else`;
  }
  if (kind === 'Step') {
    if (!(Number.isInteger(content.stepOrder) && (content.stepOrder as number) > 0)) return `${path}.stepOrder an insert content step order must be a positive integer`;
    return count === 1 ? undefined : `${path} insertContentRef from=Step requires a positive stepOrder and nothing else`;
  }
  if (!isGuid(content.stepResultId)) return `${path}.stepResultId an insert content step result must be a Guid (8-4-4-4-12 hex digits)`;
  if (content.stepResultId.toLowerCase() === EMPTY_GUID) return `${path} insertContentRef from=StepResult requires stepResultId and nothing else`;
  return count === 1 ? undefined : `${path} insertContentRef from=StepResult requires stepResultId and nothing else`;
}

/** N41: an intent is an alternative to explicit geometry — never both, never a partial block (mirrors `ValidateInsertIntent`). */
export function insertIntentProblem(intent: unknown, insert: Obj, path: string): string | undefined {
  if (intent === undefined || intent === null) return undefined;
  if (!isObj(intent)) return `${path} must be an object`;
  if (has(insert, 'quad') || has(insert, 'surface') || (Array.isArray(insert.plates) && insert.plates.length > 0)) {
    return `${path} an insert carries either explicit geometry (quad, surface or plates) or an intent, never both`;
  }
  if (typeof intent.mediaRef !== 'string' || intent.mediaRef.trim().length === 0) return `${path}.mediaRef an insert intent needs the analysed media it names`;
  if (typeof intent.regionId !== 'string' || intent.regionId.trim().length === 0) return `${path}.regionId an insert intent needs the tracked region it names`;
  if (intent.content === undefined || intent.content === null) return `${path}.content an insert intent needs the content it places`;
  const contentProblem = insertContentRefProblem(intent.content, `${path}.content`);
  if (contentProblem !== undefined) return contentProblem;

  const surface = intent.surface === undefined ? 'auto' : intent.surface;
  if (!(INSERT_INTENT_SURFACES as readonly unknown[]).includes(surface)) return `${path}.surface an insert intent surface is 'auto', 'flat' or 'mesh'`;
  const matte = intent.matte === undefined ? 'inherit' : intent.matte;
  if (!(INSERT_INTENT_MATTES as readonly unknown[]).includes(matte)) return `${path}.matte an insert intent matte is 'inherit' or 'none'`;
  const reflections = intent.reflections === undefined ? 'inherit' : intent.reflections;
  if (!(INSERT_INTENT_REFLECTIONS as readonly unknown[]).includes(reflections)) return `${path}.reflections an insert intent reflections choice is 'inherit' or 'none'`;
  if (has(intent, 'fit') && !(INSERT_INTENT_FITS as readonly unknown[]).includes(intent.fit)) return `${path}.fit an insert intent fit is 'auto', 'contain', 'cover' or 'stretch'`;
  if (has(intent, 'sourceIndex') && !(Number.isInteger(intent.sourceIndex) && (intent.sourceIndex as number) >= 0)) return `${path}.sourceIndex an insert intent source index must be >= 0`;

  const overscan = intent.overscan === undefined ? 0.02 : intent.overscan;
  if (!inR(overscan, 0, 0.1)) return `${path}.overscan an insert intent overscan must be in [0, 0.1]`;
  const minConfidence = intent.minConfidence === undefined ? 0.5 : intent.minConfidence;
  if (!inR(minConfidence, 0, 1)) return `${path}.minConfidence an insert intent confidence must be in [0, 1]`;
  const maxMeshCells = intent.maxMeshCells === undefined ? 24 : intent.maxMeshCells;
  if (!(Number.isInteger(maxMeshCells) && (maxMeshCells as number) >= 1 && (maxMeshCells as number) <= 64)) return `${path}.maxMeshCells an insert intent carries 1..64 mesh cells`;
  const meshTolerancePx = intent.meshTolerancePx === undefined ? 0.6 : intent.meshTolerancePx;
  if (!inR(meshTolerancePx, 0.05, 8)) return `${path}.meshTolerancePx an insert intent mesh tolerance is 0.05..8 pixels`;
  const minCurvature = intent.minCurvature === undefined ? 0.01 : intent.minCurvature;
  if (!(isNum(minCurvature) && minCurvature >= 0)) return `${path}.minCurvature an insert intent curvature floor is >= 0`;
  return undefined;
}

export function platesProblem(plates: unknown, path: string): string | undefined {
  if (plates === undefined || plates === null) return undefined;
  if (!Array.isArray(plates)) return `${path} must be an array`;
  if (plates.length > MAX_INSERT_PLATES) return `${path} an insert carries at most ${MAX_INSERT_PLATES} extra plates`;
  for (let i = 0; i < plates.length; i++) {
    const p = plates[i];
    if (!isObj(p)) return `${path}[${i}] plate must not be null`;
    if (set(p, 'assetRef') && p.assetRef !== null && !isAssetRefShape(p.assetRef)) return `${path}[${i}].assetRef must be a project file or step result reference`;
    const problem = plateQuadProblem(p.quad, `${path}[${i}].quad`);
    if (problem !== undefined) return problem;
  }
  return undefined;
}

export function audioRampProblem(v: unknown, path: string): string | undefined {
  if (v === undefined || v === null) return undefined;
  return (SEAM_AUDIO_WORDS as readonly unknown[]).includes(v) ? undefined : `${path} '${String(v)}' is not in the seam-audio catalogue`;
}

export function programProblem(p: unknown, path: string): string | undefined {
  if (p === undefined || p === null) return undefined;
  if (!isObj(p)) return `${path} must be an object`;
  if (has(p, 'grade')) {
    const g = p.grade;
    if (!isObj(g)) return `${path}.grade must be an object`;
    if (set(g, 'look') && !(GRADE_LOOKS as readonly unknown[]).includes(g.look)) return `${path}.grade.look '${String(g.look)}' is not in the grade-look catalogue`;
    if (set(g, 'strength') && !(GRADE_STRENGTHS as readonly unknown[]).includes(g.strength)) return `${path}.grade.strength '${String(g.strength)}' is not in the grade-strength catalogue`;
    if (set(g, 'shadowTone') && !(GRADE_SHADOW_TONES as readonly unknown[]).includes(g.shadowTone)) return `${path}.grade.shadowTone '${String(g.shadowTone)}' is not in the shadow-tone catalogue`;
    if (set(g, 'highlightTone') && !(GRADE_HIGHLIGHT_TONES as readonly unknown[]).includes(g.highlightTone)) return `${path}.grade.highlightTone '${String(g.highlightTone)}' is not in the highlight-tone catalogue`;
  }
  if (has(p, 'fades')) {
    const fd = p.fades;
    if (!isObj(fd)) return `${path}.fades must be an object`;
    for (const name of ['videoInMs', 'videoOutMs', 'audioInMs', 'audioOutMs'] as const) {
      if (set(fd, name) && !(typeof fd[name] === 'number' && Number.isFinite(fd[name]) && inR(fd[name] as number, 0, 600000))) return `${path}.fades.${name} must be in [0, 600000] milliseconds`;
    }
    if (set(fd, 'color') && fd.color !== 'black' && fd.color !== 'white') return `${path}.fades.color must be black or white`;
  }
  if (has(p, 'voiceOverMode') && !(VOICE_OVER_MODES as readonly unknown[]).includes(p.voiceOverMode)) return `${path}.voiceOverMode '${String(p.voiceOverMode)}' is not in the voice-over catalogue`;
  if (has(p, 'duckDepth') && !(DUCK_DEPTHS as readonly unknown[]).includes(p.duckDepth)) return `${path}.duckDepth '${String(p.duckDepth)}' is not in the duck-depth catalogue`;
  if (has(p, 'duckRamp') && !(DUCK_RAMPS as readonly unknown[]).includes(p.duckRamp)) return `${path}.duckRamp '${String(p.duckRamp)}' is not in the duck-ramp catalogue`;
  if (has(p, 'seamAudio') && !(SEAM_AUDIO_WORDS as readonly unknown[]).includes(p.seamAudio)) return `${path}.seamAudio '${String(p.seamAudio)}' is not in the seam-audio catalogue`;
  if (has(p, 'transitionFrames') && !(Number.isInteger(p.transitionFrames) && inR(p.transitionFrames, 1, 120))) return `${path}.transitionFrames must be in [1, 120]`;
  if (has(p, 'loudness') && !(LOUDNESS_WORDS as readonly unknown[]).includes(p.loudness)) return `${path}.loudness '${String(p.loudness)}' is not in the loudness catalogue`;
  if (has(p, 'audioLayout') && !(AUDIO_LAYOUTS as readonly unknown[]).includes(p.audioLayout)) return `${path}.audioLayout '${String(p.audioLayout)}' is not mono, stereo or 5.1`;
  if (has(p, 'transition') && p.transition !== 'cut' && !(TRANSITION_TYPES as readonly unknown[]).includes(p.transition)) return `${path}.transition '${String(p.transition)}' is not in the transition catalogue`;
  return undefined;
}

export function annotationsProblem(list: unknown): string | undefined {
  if (list === undefined || list === null) return undefined;
  if (!Array.isArray(list)) return 'annotations must be an array';
  if (list.length > MAX_ANNOTATIONS) return `annotations a timeline must carry at most ${MAX_ANNOTATIONS} annotations`;
  const ids = new Set<unknown>();
  for (let i = 0; i < list.length; i++) {
    const a = list[i];
    const p = `annotations[${i}]`;
    if (!isObj(a)) return `${p} annotation must not be null`;
    if (ids.has(a.id)) return `${p}.id duplicates annotation id '${String(a.id)}'`;
    ids.add(a.id);
    if (typeof a.kind !== 'string' || !(ANNOTATION_KINDS as readonly string[]).includes(a.kind)) return `${p}.kind '${String(a.kind)}' is not in the annotation catalogue`;
    if (!safeText(a.text, MAX_NOTE_LENGTH)) return `${p}.text must be at most ${MAX_NOTE_LENGTH} characters with no control or bidi characters`;
    if (has(a, 'byRole') && !safeText(a.byRole, 64)) return `${p}.byRole must be at most 64 characters with no control or bidi characters`;
    const anchor = a.anchor;
    if (!isObj(anchor)) return `${p}.anchor annotation must be anchored`;
    if (!has(anchor, 'offeredId') && !has(anchor, 'sourceIndex')) return `${p}.anchor an anchor names an offeredId or a sourceIndex`;
    if (has(anchor, 'offeredId') && !safeId(anchor.offeredId)) return `${p}.anchor.offeredId must be 1-64 letters, digits, '-' or '_'`;
    if (has(anchor, 'sourceIndex') && (!Number.isInteger(anchor.sourceIndex) || (anchor.sourceIndex as number) < 0)) return `${p}.anchor.sourceIndex must be >= 0`;
    const inF = has(anchor, 'sourceInFrame');
    const outF = has(anchor, 'sourceOutFrame');
    if (inF !== outF || (inF && (!Number.isInteger(anchor.sourceInFrame) || !Number.isInteger(anchor.sourceOutFrame) || (anchor.sourceInFrame as number) < 0 || (anchor.sourceOutFrame as number) <= (anchor.sourceInFrame as number)))) {
      return `${p}.anchor.sourceOutFrame a source range needs 0 <= sourceInFrame < sourceOutFrame`;
    }
  }
  return undefined;
}
