import { describe, expect, it } from 'vitest';
import { ALPHA_HIT_THRESHOLD, hitTestVisible, type PictureTarget } from '../hit-test';

const fullFrame = { cx: 50, cy: 50, w: 100, h: 100, rotation: 0 };
const targets: PictureTarget[] = [
  { id: 'overlay', kind: 'caption', frame: fullFrame },
  { id: 'picture', kind: 'mediaClip', frame: fullFrame },
];
const point = { x: 10, y: 10 };

describe('hitTestVisible: click through a transparent layer', () => {
  it('picks the layer whose own pixels are visible, falling through a transparent top area', () => {
    const alpha = (id: string) => (id === 'overlay' ? 0 : 1);
    expect(hitTestVisible(targets, point, alpha)).toEqual(targets[1]);
  });

  it('picks the top layer when its own pixel is visible', () => {
    expect(hitTestVisible(targets, point, () => 1)).toEqual(targets[0]);
  });

  it('sits on the noise floor: a pixel this faint is transparent', () => {
    expect(hitTestVisible(targets, point, (id) => (id === 'overlay' ? ALPHA_HIT_THRESHOLD / 2 : 1))).toEqual(targets[1]);
  });

  it('keeps today’s topmost-covering answer when alpha cannot be read yet', () => {
    expect(hitTestVisible(targets, point, (id) => (id === 'overlay' ? null : 1))).toEqual(targets[0]);
  });

  it('keeps today’s answer when every layer is transparent at the point', () => {
    expect(hitTestVisible(targets, point, () => 0)).toEqual(targets[0]);
  });

  it('returns null on empty canvas without reading any layer', () => {
    let reads = 0;
    expect(hitTestVisible(targets, { x: 500, y: 500 }, () => ((reads += 1), 1))).toBeNull();
    expect(reads).toBe(0);
  });

  it('reads at most the candidates that cover the point, top down', () => {
    const reads: string[] = [];
    hitTestVisible(targets, point, (id) => ((reads.push(id)), 0));
    expect(reads).toEqual(['overlay', 'picture']);
  });
});
