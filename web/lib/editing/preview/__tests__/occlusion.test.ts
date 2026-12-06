/** @vitest-environment node */
import { describe, expect, it } from 'vitest';
import { occlusionCutAt } from '../honesty';
import type { MediaClip } from '../../types';
import type { MediaProbe } from '../../media/types';
import { caption, doc, media, title, track } from '../../__tests__/fixtures';

const flags = () => ({ locked: false, enabled: true, mute: false, solo: false });

const probe = (over: Partial<MediaProbe> = {}): MediaProbe => ({
  durationSec: 2,
  fpsNum: 30,
  fpsDen: 1,
  width: 1920,
  height: 1080,
  videoCodec: 'vp9',
  audioCodec: null,
  container: 'webm',
  audioChannels: null,
  audioSampleRateHz: null,
  bitrateBps: 1,
  pixFmt: 'yuv420p',
  ...over,
});

const probeFor = (over: Partial<MediaProbe> = {}) => () => probe(over);

const stacked = (cover: Partial<MediaClip> = {}, above: 'none' | 'title' = 'none') => {
  const tracks = [track('v1', 'video', [media('low', 0, 60)]), track('v2', 'video', [media('cover', 0, 60, 0, cover)])];
  if (above === 'title') tracks.push(track('v3', 'video', [title('title', 0, 60)]));
  return doc(tracks);
};

describe('occlusionCutAt: layers under an opaque full-frame picture are not drawn', () => {
  it('cuts below the opaque cover and keeps the title above it', () => {
    expect(occlusionCutAt(stacked(), 10, flags, probeFor())).toBe(1);
    expect(occlusionCutAt(stacked({}, 'title'), 10, flags, probeFor())).toBe(1);
  });

  it('drops an adjustment clip under the cover with the layers it would grade, keeps the one above', () => {
    const adjustment = { id: 'adj', type: 'adjustmentClip' as const, name: 'adj', recordIn: 0, recordOut: 60, enabled: true, provenance: null, grade: null };
    const below = doc([track('v1', 'video', [adjustment]), track('v2', 'video', [media('low', 0, 60)]), track('v3', 'video', [media('cover', 0, 60)])]);
    expect(occlusionCutAt(below, 10, flags, probeFor())).toBe(2);
    const above = doc([track('v1', 'video', [media('low', 0, 60)]), track('v2', 'video', [media('cover', 0, 60)]), track('v3', 'video', [adjustment])]);
    expect(occlusionCutAt(above, 10, flags, probeFor())).toBe(1);
  });

  it('does not cut when the cover is not provably opaque full-frame', () => {
    expect(occlusionCutAt(stacked(), 10, flags, () => null)).toBeNull();
    expect(occlusionCutAt(stacked({ transform: { scale: { value: 0.5 } } }), 10, flags, probeFor())).toBeNull();
    expect(occlusionCutAt(stacked({ transform: { opacity: { value: 0.5 } } }), 10, flags, probeFor())).toBeNull();
    expect(occlusionCutAt(stacked({ crop: { left: 0.1 } }), 10, flags, probeFor())).toBeNull();
    expect(occlusionCutAt(stacked({ reframe: { x: 0.5, y: 0.5 } }), 10, flags, probeFor())).toBeNull();
    expect(occlusionCutAt(stacked({ blendMode: 'multiply' }), 10, flags, probeFor())).toBeNull();
    expect(occlusionCutAt(stacked({ mask: { kind: 'rect', x: 0.1, y: 0.1, w: 0.8, h: 0.8 } }), 10, flags, probeFor())).toBeNull();
    expect(occlusionCutAt(stacked({ keyer: { color: '#00ff00', similarity: 0.4, blend: 0.1 } }), 10, flags, probeFor())).toBeNull();
  });

  it('does not cut for an alpha source the preview keeps (VP9 alpha) or one it lost (ProRes 4444)', () => {
    expect(occlusionCutAt(stacked(), 10, flags, probeFor({ pixFmt: 'yuv420p', alphaModeTag: '1', videoCodec: 'vp9' }))).toBeNull();
    expect(occlusionCutAt(stacked(), 10, flags, probeFor({ pixFmt: 'yuva420p', videoCodec: 'vp9' }))).toBeNull();
    expect(occlusionCutAt(stacked(), 10, flags, probeFor({ pixFmt: 'yuva444p10le', videoCodec: 'prores' }))).toBe(1);
  });

  it('does not cut when the opaque picture is the bottom layer', () => {
    expect(occlusionCutAt(doc([track('v1', 'video', [media('only', 0, 60)])]), 10, flags, probeFor())).toBeNull();
  });

  it('leaves a caption below the cover out and keeps one above it', () => {
    const below = doc([track('v1', 'video', [media('cover', 0, 60)]), track('v2', 'video', [caption('cap', 0, 60)])]);
    expect(occlusionCutAt(below, 10, flags, probeFor())).toBeNull();
    const above = doc([track('v1', 'video', [media('low', 0, 60)]), track('v2', 'video', [media('cover', 0, 60)]), track('v3', 'video', [caption('cap', 0, 60)])]);
    expect(occlusionCutAt(above, 10, flags, probeFor())).toBe(1);
  });
});

describe('occlusionCutAt: geometry and effect guards each prevent a cull', () => {
  it.each([
    ['x offset', { transform: { positionX: { value: 0.1 } } }],
    ['y offset', { transform: { positionY: { value: -0.1 } } }],
    ['rotation', { transform: { rotation: { value: 10 } } }],
    ['corner pin', { cornerPin: { topLeft: { x: 0, y: 0 }, topRight: { x: 1, y: 0 }, bottomRight: { x: 1, y: 1 }, bottomLeft: { x: 0, y: 1 } } }],
    ['overlay', { overlay: { form: 'card' } }],
  ])('does not cut under a cover with %s', (_name, cover) => {
    expect(occlusionCutAt(stacked(cover as unknown as Partial<MediaClip>), 10, flags, probeFor())).toBeNull();
  });
});
