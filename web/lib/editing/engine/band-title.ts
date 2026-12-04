/**
 * A band title's edits. A band title is drawn from its band (the compile's drawn-graphic layout), so a move, a resize, a font
 * size or a template choice rewrites the band instead of storing a template, position or transform on the title. Mirrors the
 * C# `BandTitleEdit` rule for rule; the contract fixtures pin both.
 */

type Obj = Record<string, unknown>;

export type BandWrite = readonly [key: string, value: unknown];
export type BandEditResult = { writes: BandWrite[] } | { problem: string };

export const BAND_EDIT_KEYS: readonly string[] = ['template', 'position', 'fontSize', 'transform'];

/** The order a band edit's inverse restores keys in, so every step of an undo is a valid title. */
export const BAND_RESTORE_ORDER: readonly string[] = ['fontSize', 'transform', 'template', 'position', 'box', 'band', 'subtext', 'fadeMs'];

const REFERENCE_HEIGHT = 1080;
const DEFAULT_TEXT_HEIGHT = 0.05;
const DEFAULT_BOX_WIDTH_PCT = 82;
const DEFAULT_BOX_HEIGHT_PCT = 16;
const EPS = 1e-9;

const PAD = ['topLeft', 'topCenter', 'topRight', 'middleLeft', 'center', 'middleRight', 'bottomLeft', 'bottomCenter', 'bottomRight'];

const isObj = (v: unknown): v is Obj => typeof v === 'object' && v !== null && !Array.isArray(v);
const round4 = (v: number): number => Math.round(v * 1e4) / 1e4;
const clamp = (v: number, lo: number, hi: number): number => Math.min(hi, Math.max(lo, v));

/** Round half to even, as the compile's pixel maths does. */
export function roundHalfEven(v: number): number {
  const floor = Math.floor(v);
  const diff = v - floor;
  if (diff < 0.5) return floor;
  if (diff > 0.5) return floor + 1;
  return floor % 2 === 0 ? floor : floor + 1;
}

/** The font size (on the 1080 reference) a band's text height stands for. */
export const bandFontSize = (band: { textHeight?: number }): number => Math.round((band.textHeight ?? DEFAULT_TEXT_HEIGHT) * REFERENCE_HEIGHT);

type Channel = { value: number; keyed: boolean };

function channelOf(transform: Obj, name: string, fallback: number): Channel | string {
  const c = transform[name];
  if (c === undefined || c === null) return { value: fallback, keyed: false };
  if (!isObj(c)) return `transform.${name} must be a keyframed number`;
  const keyed = Array.isArray(c.keys) && c.keys.length > 0;
  const value = typeof c.value === 'number' && Number.isFinite(c.value) ? c.value : fallback;
  return { value, keyed };
}

/** True when a transform carries something a band cannot show: a rotation, an opacity below full, or any keyframe. */
export function transformConvertsBand(transform: unknown): boolean {
  if (!isObj(transform)) return false;
  for (const name of ['positionX', 'positionY', 'scale', 'scaleY', 'rotation', 'opacity']) {
    const c = channelOf(transform, name, name === 'scale' || name === 'opacity' ? 1 : 0);
    if (typeof c === 'string') return false;
    if (c.keyed) return true;
    if (name === 'rotation' && Math.abs(c.value) > EPS) return true;
    if (name === 'opacity' && Math.abs(c.value - 1) > EPS) return true;
  }
  return false;
}

function scaledBox(box: unknown, fw: number, fh: number): Obj | undefined {
  if (!isObj(box)) return undefined;
  const w = typeof box.widthPct === 'number' ? box.widthPct : DEFAULT_BOX_WIDTH_PCT;
  const h = typeof box.heightPct === 'number' ? box.heightPct : DEFAULT_BOX_HEIGHT_PCT;
  return { ...box, widthPct: clamp(Math.round(w * fw), 30, 100), heightPct: clamp(Math.round(h * fh), 6, 40) };
}

type Accent = { x: number; y: number; w: number; h: number };

function accentFraction(band: Obj, box: unknown): Accent {
  const x = band.x as number;
  const y = band.y as number;
  const w = band.w as number;
  const h = band.h as number;
  const wp = isObj(box) && typeof box.widthPct === 'number' ? box.widthPct : DEFAULT_BOX_WIDTH_PCT;
  const hp = isObj(box) && typeof box.heightPct === 'number' ? box.heightPct : DEFAULT_BOX_HEIGHT_PCT;
  const aw = (w * clamp(wp, 30, 100)) / 100;
  const ah = Math.min(h, clamp(hp, 6, 40) / 100);
  const ay = band.edge === 'top' ? y : band.edge === 'bottom' ? y + h - ah : y + (h - ah) / 2;
  return { x: x + (w - aw) / 2, y: ay, w: aw, h: ah };
}

function nearestCell(cx: number, cy: number): string {
  const col = cx < 1 / 3 ? 0 : cx > 2 / 3 ? 2 : 1;
  const row = cy < 1 / 3 ? 0 : cy > 2 / 3 ? 2 : 1;
  return PAD[row * 3 + col];
}

const fontSizeOf = (textHeight: number): number => Math.round(textHeight * REFERENCE_HEIGHT);

function offsetChannel(channel: unknown, base: number): Obj {
  const source = isObj(channel) ? channel : {};
  const value = typeof source.value === 'number' && Number.isFinite(source.value) ? source.value : 0;
  const next: Obj = { ...source, value: round4(value + base) };
  if (Array.isArray(source.keys)) next.keys = source.keys.map((key) => (isObj(key) && typeof key.value === 'number' ? { ...key, value: round4(key.value + base) } : key));
  else next.keys = null;
  return next;
}

function padCell(position: unknown): { col: number; row: number } | undefined {
  if (position === null || position === undefined) return { col: 0.5, row: 0.5 };
  if (typeof position !== 'string' || !PAD.includes(position)) return undefined;
  const row = position.startsWith('top') ? 0 : position.startsWith('bottom') ? 1 : 0.5;
  const col = position.endsWith('Left') ? 0 : position.endsWith('Right') ? 1 : 0.5;
  return { col, row };
}

/** The key writes that make `fields` (a title with a band) take `value` for `key`. */
export function bandTitleWrites(fields: Obj, key: string, value: unknown): BandEditResult {
  const band = fields.band;
  if (!isObj(band)) return { problem: 'the title has no band' };
  const x = band.x as number;
  const w = band.w as number;
  const h = band.h as number;
  const textHeight = typeof band.textHeight === 'number' ? band.textHeight : DEFAULT_TEXT_HEIGHT;

  if (key === 'template') {
    const writes: BandWrite[] = [['band', undefined], ['subtext', undefined], ['fadeMs', undefined], ['fontSize', fontSizeOf(textHeight)], ['template', value === null ? undefined : value]];
    if (value !== 'lowerThird' && value !== 'card') {
      const a = accentFraction(band, fields.box);
      const cell = nearestCell(a.x + a.w / 2, a.y + a.h / 2);
      if (cell !== 'center') writes.push(['position', cell]);
    }
    return { writes };
  }

  if (key === 'position') {
    const cell = padCell(value);
    if (!cell) return { problem: `position '${String(value)}' is not a spot on the 3x3 text pad` };
    return { writes: [['band', { ...band, x: round4(clamp(cell.col * (1 - w), 0, 1 - w)), y: round4(clamp(cell.row * (1 - h), 0, 1 - h)) }]] };
  }

  if (key === 'fontSize') {
    if (typeof value !== 'number' || !Number.isFinite(value)) return { problem: 'fontSize must be a finite number' };
    const next = round4(clamp(value / REFERENCE_HEIGHT, 0.005, 0.5));
    const factor = next / textHeight;
    const writes: BandWrite[] = [['band', { ...band, textHeight: next }], ['fontSize', fontSizeOf(next)]];
    const box = scaledBox(fields.box, factor, factor);
    if (box) writes.push(['box', box]);
    return { writes };
  }

  if (key === 'transform') {
    if (value === null || value === undefined) return { writes: [] };
    if (!isObj(value)) return { problem: 'transform must be an object' };
    if (transformConvertsBand(value)) {
      const a = accentFraction(band, fields.box);
      const next: Obj = { ...value, positionX: offsetChannel(value.positionX, a.x + a.w / 2 - 0.5), positionY: offsetChannel(value.positionY, a.y + a.h / 2 - 0.5) };
      return { writes: [['band', undefined], ['subtext', undefined], ['fadeMs', undefined], ['fontSize', fontSizeOf(textHeight)], ['transform', next]] };
    }
    const px = channelOf(value, 'positionX', 0);
    const py = channelOf(value, 'positionY', 0);
    const sc = channelOf(value, 'scale', 1);
    const sy = channelOf(value, 'scaleY', Number.NaN);
    for (const c of [px, py, sc, sy]) if (typeof c === 'string') return { problem: c };
    const scale = (sc as Channel).value;
    const scaleY = Number.isNaN((sy as Channel).value) ? scale : (sy as Channel).value;
    if (!(scale > 0) || !(scaleY > 0)) return { problem: 'transform scale must be greater than zero' };
    const dx = (px as Channel).value;
    const dy = (py as Channel).value;
    const writes: BandWrite[] = [];
    const nextBand: Obj = { ...band, x: round4(clamp(x + dx, 0, 1 - w)) };
    const scaled = Math.abs(scale - 1) > EPS || Math.abs(scaleY - 1) > EPS;
    const hp = isObj(fields.box) && typeof fields.box.heightPct === 'number' ? fields.box.heightPct : DEFAULT_BOX_HEIGHT_PCT;
    const nextHp = scaled && isObj(fields.box) ? clamp(Math.round(hp * scaleY), 6, 40) : hp;
    const a = accentFraction(band, fields.box);
    const cy = a.y + a.h / 2 + dy;
    const h2 = Math.min(1, Math.max(h, nextHp / 100));
    const ah2 = Math.min(h2, nextHp / 100);
    const y2 = band.edge === 'top' ? cy - ah2 / 2 : band.edge === 'bottom' ? cy + ah2 / 2 - h2 : cy - h2 / 2;
    nextBand.y = round4(clamp(y2, 0, 1 - h2));
    if (h2 !== h) nextBand.h = round4(h2);
    if (scaled) {
      nextBand.textHeight = round4(clamp(textHeight * scaleY, 0.005, 0.5));
      const box = scaledBox(fields.box, scale, scaleY);
      if (box) writes.push(['box', box]);
      writes.push(['fontSize', fontSizeOf(nextBand.textHeight as number)]);
    }
    writes.unshift(['band', nextBand]);
    return { writes };
  }

  return { problem: `key '${key}' is not a band edit` };
}

/** The accent box a band title draws, in canvas pixels (the compile's `ComputeAccentBoxPixels`). */
export function bandAccentBox(
  band: { x: number; y: number; w: number; h: number; edge?: string },
  box: { widthPct?: number | null; heightPct?: number | null } | null | undefined,
  width: number,
  height: number,
): { x: number; y: number; w: number; h: number } {
  const bandX = roundHalfEven(band.x * width);
  const bandY = roundHalfEven(band.y * height);
  const bandW = roundHalfEven(band.w * width);
  const bandH = roundHalfEven(band.h * height);
  const heightFraction = clamp(box?.heightPct ?? DEFAULT_BOX_HEIGHT_PCT, 6, 40) / 100;
  const widthFraction = clamp(box?.widthPct ?? DEFAULT_BOX_WIDTH_PCT, 30, 100) / 100;
  const accentH = Math.max(1, Math.min(Math.max(1, bandH), roundHalfEven(height * heightFraction)));
  const accentW = Math.max(1, roundHalfEven(bandW * widthFraction));
  const x = bandX + Math.trunc((bandW - accentW) / 2);
  const y = band.edge === 'bottom' ? bandY + bandH - accentH : band.edge === 'top' ? bandY : bandY + Math.trunc((bandH - accentH) / 2);
  return { x, y, w: accentW, h: accentH };
}

/** A copy of a band title with a transform applied as the band edit applies it (the live preview of a drag). */
export function bandTitleWithTransform<T extends Obj>(title: T, transform: unknown): T {
  const result = bandTitleWrites(title, 'transform', transform);
  if ('problem' in result) return title;
  const next: Obj = { ...title };
  for (const [key, value] of result.writes) {
    if (value === undefined) delete next[key];
    else next[key] = value;
  }
  return next as T;
}
