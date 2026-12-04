// @vitest-environment jsdom
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, screen } from '@testing-library/react';
import { RunWarningsAlert } from './RunWarningsAlert';
import { renderWithI18n } from '@/test/i18n';
import type { RunWarning } from '@/lib/utils/run-summary';

afterEach(cleanup);

const longer: RunWarning = {
  code: 'film_longer_than_asked',
  message: 'English text.',
  values: { actualSec: 36.5, targetSec: 30 },
};
const other: RunWarning = { code: 'sfx_no_clips', message: 'No sound effects to choose from.' };

describe('RunWarningsAlert', () => {
  it('says the length in the user language for a single warning', () => {
    renderWithI18n(<RunWarningsAlert warnings={[longer]} />, { locale: 'it' });
    expect(screen.getByText(/il video dura 36,5 secondi/)).toBeTruthy();
  });

  it('does the same in the list of several warnings', () => {
    renderWithI18n(<RunWarningsAlert warnings={[longer, other]} />, { locale: 'it' });
    expect(screen.getByText(/il video dura 36,5 secondi/)).toBeTruthy();
    expect(screen.queryByText(/36\.5/)).toBeNull();
  });

  it('keeps the English point in English', () => {
    renderWithI18n(<RunWarningsAlert warnings={[longer, other]} />, { locale: 'en' });
    expect(screen.getByText(/the video is 36\.5 seconds long/)).toBeTruthy();
  });
});
