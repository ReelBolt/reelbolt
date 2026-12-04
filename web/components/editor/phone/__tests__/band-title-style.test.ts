/** @vitest-environment node */
import { describe, expect, it } from 'vitest';
import { buildTitleTemplateOps } from '../look-actions';
import type { TitleClip } from '@/lib/editing/types';

const band = { id: 't', type: 'titleClip', name: 'T', recordIn: 0, recordOut: 30, text: 'Hi', band: { x: 0, y: 0.6, w: 1, h: 0.4, edge: 'bottom', textHeight: 0.05 } } as unknown as TitleClip;

describe('the phone title style on a band title', () => {
  it('offers every style, plain included, with no refusal', () => {
    for (const template of ['plain', 'lowerThird', 'boxed', 'outline', 'card'] as const) {
      const r = buildTitleTemplateOps(band, template);
      expect(r.ok).toBe(true);
    }
  });

  it('still says a plain title already has its style', () => {
    expect(buildTitleTemplateOps({ ...band, band: null } as TitleClip, 'plain').ok).toBe(false);
  });
});
