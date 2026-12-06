/**
 * A `FrameSource` over a still image. A still has no video track, so mediabunny finds nothing to
 * demux; the picture is fetched once, decoded with `createImageBitmap` at the preview's target width
 * and cached per asset (bounded, least-recently-used), and every source frame returns that same
 * bitmap. The decoder pool still owns it like a video lane, so the compositor's fit, transform,
 * grade and effect path is exactly the one a clip takes.
 */

import type { DecodedFrame, FrameSource } from './decoder-pool';

const MAX_CACHED_STILLS = 12;

interface CachedStill {
  promise: Promise<ImageBitmap | null>;
  bitmap: ImageBitmap | null;
  refs: number;
  evicted: boolean;
}

const cache = new Map<string, CachedStill>();

async function decodeStill(url: string, rotation: number, targetWidth: number): Promise<ImageBitmap | null> {
  if (typeof createImageBitmap !== 'function' || typeof fetch !== 'function') return null;
  try {
    const response = await fetch(url);
    if (!response.ok) return null;
    const decoded = await createImageBitmap(await response.blob(), { premultiplyAlpha: 'none' });
    const oriented = rotation === 0 ? decoded : await rotate(decoded, rotation);
    return await fitToWidth(oriented, targetWidth);
  } catch {
    return null;
  }
}

async function fitToWidth(bitmap: ImageBitmap, targetWidth: number): Promise<ImageBitmap> {
  if (!(targetWidth > 0) || bitmap.width <= targetWidth * 1.1) return bitmap;
  try {
    const scaled = await createImageBitmap(bitmap, {
      resizeWidth: Math.round(targetWidth),
      resizeHeight: Math.max(1, Math.round((bitmap.height * targetWidth) / bitmap.width)),
      resizeQuality: 'high',
      premultiplyAlpha: 'none',
    });
    bitmap.close();
    return scaled;
  } catch {
    return bitmap;
  }
}

async function rotate(bitmap: ImageBitmap, rotation: number): Promise<ImageBitmap> {
  if (rotation !== 90 && rotation !== 180 && rotation !== 270) return bitmap;
  if (typeof OffscreenCanvas === 'undefined') return bitmap;
  const swap = rotation === 90 || rotation === 270;
  const width = swap ? bitmap.height : bitmap.width;
  const height = swap ? bitmap.width : bitmap.height;
  const canvas = new OffscreenCanvas(width, height);
  const ctx = canvas.getContext('2d');
  if (!ctx) return bitmap;
  if (rotation === 90) {
    ctx.translate(width, 0);
    ctx.rotate(Math.PI / 2);
  } else if (rotation === 180) {
    ctx.translate(width, height);
    ctx.rotate(Math.PI);
  } else {
    ctx.translate(0, height);
    ctx.rotate(-Math.PI / 2);
  }
  ctx.drawImage(bitmap, 0, 0, bitmap.width, bitmap.height);
  const rotated = canvas.transferToImageBitmap();
  bitmap.close();
  return rotated;
}

function closeBitmap(bitmap: ImageBitmap | null): void {
  if (bitmap && typeof bitmap.close === 'function') bitmap.close();
}

function closeWhenIdle(entry: CachedStill): void {
  entry.evicted = true;
  if (entry.refs > 0) return;
  void entry.promise.then(closeBitmap);
}

function evictOverflow(): void {
  while (cache.size > MAX_CACHED_STILLS) {
    const oldest = cache.keys().next().value as string | undefined;
    if (oldest === undefined) return;
    const entry = cache.get(oldest)!;
    cache.delete(oldest);
    closeWhenIdle(entry);
  }
}

/** The still at `url` as a `FrameSource`, decoded at `targetWidth` and cached per (url, rotation, width); null when it cannot be read. */
export function openImageSource(url: string, rotation = 0, targetWidth = 0): Promise<FrameSource | null> {
  const key = `${targetWidth}|${rotation}|${url}`;
  let entry = cache.get(key);
  if (entry) {
    entry.refs += 1;
    cache.delete(key);
    cache.set(key, entry);
  } else {
    const created: CachedStill = { promise: Promise.resolve(null), bitmap: null, refs: 1, evicted: false };
    created.promise = decodeStill(url, rotation, targetWidth).then((bitmap) => {
      created.bitmap = bitmap;
      if (!bitmap) cache.delete(key);
      return bitmap;
    });
    cache.set(key, created);
    evictOverflow();
    entry = created;
  }
  const held = entry;
  return held.promise.then((bitmap) => {
    if (!bitmap) {
      held.refs -= 1;
      return null;
    }
    let released = false;
    return {
      async getFrame(sourceFrame: number): Promise<DecodedFrame | null> {
        return { sourceFrame, image: bitmap, close: () => undefined };
      },
      dispose(): void {
        if (released) return;
        released = true;
        held.refs -= 1;
        if (held.refs <= 0 && held.evicted) closeBitmap(bitmap);
      },
    };
  });
}

export function __resetImageSourceCacheForTests(): void {
  for (const entry of cache.values()) {
    entry.evicted = true;
    if (entry.refs <= 0) void entry.promise.then(closeBitmap);
  }
  cache.clear();
}
