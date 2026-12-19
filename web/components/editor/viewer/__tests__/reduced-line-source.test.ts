import { describe, expect, it } from 'vitest';
import { reducedLineSources } from '../preview-text';

const software = 'The preview is drawn at a smaller size because the browser draws with software graphics.';
const mixed = 'The preview is drawn at a smaller size because the browser draws with software graphics and it has 2 processor cores.';

describe('reducedLineSources', () => {
  it('Given a session reason and a software-only plan reason, When chosen, Then only the session reason is returned', () => {
    expect(reducedLineSources('Reduced quality: software', false, software, false)).toEqual(['Reduced quality: software']);
  });

  it('Given a session reason and a plan reason with other causes, When chosen, Then both are returned', () => {
    expect(reducedLineSources('Reduced quality: software', false, mixed, false)).toEqual(['Reduced quality: software', mixed]);
  });

  it('Given only a plan reason, When chosen, Then the plan reason is returned', () => {
    expect(reducedLineSources(null, false, software, false)).toEqual([software]);
  });

  it('Given the adaptive note, When chosen, Then the plan reason is returned', () => {
    expect(reducedLineSources('adaptive', true, software, false)).toEqual([software]);
  });

  it('Given a forced fallback, When chosen, Then the plan reason is ignored', () => {
    expect(reducedLineSources(null, false, software, true)).toEqual([]);
  });
});
