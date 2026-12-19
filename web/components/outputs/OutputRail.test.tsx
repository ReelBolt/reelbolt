// @vitest-environment jsdom
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, screen } from '@testing-library/react';
import { OutputRail } from './OutputRail';
import { renderWithI18n } from '@/test/i18n';
import type { PlayableOutput } from './OutputPlayer';

afterEach(cleanup);

const output: PlayableOutput = {
  stepResultId: 's1',
  projectId: 'p1',
  fileName: 'film.mp4',
  producedAt: new Date(Date.now() - 21 * 24 * 3600 * 1000).toISOString(),
};

describe('OutputRail', () => {
  it('Given the Italian locale, When rendered, Then the age is Italian', () => {
    renderWithI18n(<OutputRail outputs={[output]} onSelect={() => undefined} />, { locale: 'it' });
    expect(screen.getByText(/21 g fa/)).toBeTruthy();
    expect(screen.queryByText(/21 d ago/)).toBeNull();
  });
});
