/**
 * Does a probed source carry transparency? Mirrors the backend's `AlphaPixelFormats.HasAlpha`.
 *
 * A VP9/WebM render keeps its alpha in a side stream, so its visible plane reports the plain
 * `yuv420p` base format; the only signal is ffprobe's `tags.alpha_mode = "1"`. Checking `pixFmt`
 * alone therefore rejects every genuinely transparent VP9 overlay.
 */

const ALPHA_FORMATS = new Set([
  'yuva420p', 'yuva422p', 'yuva444p',
  'yuva420p9le', 'yuva420p9be', 'yuva420p10le', 'yuva420p10be',
  'yuva422p9le', 'yuva422p9be', 'yuva422p10le', 'yuva422p10be', 'yuva422p16le', 'yuva422p16be',
  'yuva444p9le', 'yuva444p9be', 'yuva444p10le', 'yuva444p10be',
  'yuva444p12le', 'yuva444p12be', 'yuva444p16le', 'yuva444p16be',
  'rgba', 'bgra', 'argb', 'abgr',
  'rgba64le', 'rgba64be', 'bgra64le', 'bgra64be',
  'gbrap', 'gbrap10le', 'gbrap10be', 'gbrap12le', 'gbrap12be', 'gbrap16le', 'gbrap16be',
  'ya8', 'ya16le', 'ya16be',
]);

export function hasAlpha(pixFmt: string | null | undefined, alphaModeTag?: string | null): boolean {
  const format = typeof pixFmt === 'string' ? pixFmt.trim().toLowerCase() : '';
  if (format.length > 0 && ALPHA_FORMATS.has(format)) return true;
  return typeof alphaModeTag === 'string' && alphaModeTag.trim() === '1';
}

const PLAYABLE_ALPHA_CODECS = new Set(['vp9']);

/**
 * Whether this browser's WebCodecs path can decode an alpha-carrying picture with this ffprobe
 * codec name. VP9 is the proven case (a real-browser fixture and a real VP9-with-alpha captions file); ProRes
 * 4444 (`prores`) and QuickTime Animation carry alpha but are not decodable as WebCodecs video,
 * so their opaque proxy is still the best picture the preview has.
 */
export function isAlphaDecodable(videoCodec: string | null | undefined): boolean {
  return typeof videoCodec === 'string' && PLAYABLE_ALPHA_CODECS.has(videoCodec.trim().toLowerCase());
}
