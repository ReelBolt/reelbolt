import { act } from 'react';
import { hydrateRoot, type Root } from 'react-dom/client';
import { renderToString } from 'react-dom/server';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { useLocale, useTranslations } from 'next-intl';
import { LocalIntlProvider } from './intl';

const catalogs = {
  en: { probe: { word: 'english-word' } },
  it: { probe: { word: 'parola-italiana' } },
};

function Probe() {
  const t = useTranslations('probe');
  return <span>{`${useLocale()}:${t('word')}`}</span>;
}

const ui = (
  <LocalIntlProvider catalogs={catalogs}>
    <Probe />
  </LocalIntlProvider>
);

vi.stubGlobal('IS_REACT_ACT_ENVIRONMENT', true);

let root: Root | undefined;

async function hydrate(cookie: string, languages: string[]) {
  const html = renderToString(ui);
  expect(html).toContain('en:english-word');
  if (cookie) document.cookie = `rb_locale=${cookie}; Path=/`;
  vi.spyOn(navigator, 'languages', 'get').mockReturnValue(languages);
  const container = document.createElement('div');
  container.innerHTML = html;
  const onRecoverableError = vi.fn();
  await act(async () => {
    root = hydrateRoot(container, ui, { onRecoverableError });
  });
  expect(onRecoverableError).not.toHaveBeenCalled();
  return container.textContent;
}

afterEach(() => {
  act(() => root?.unmount());
  root = undefined;
  document.cookie = 'rb_locale=; Path=/; Max-Age=0';
  document.documentElement.lang = '';
  vi.restoreAllMocks();
});

describe('LocalIntlProvider', () => {
  it.each([
    ['saved it', 'it', ['en-US'], 'it'],
    ['saved unsupported, browser it-IT', 'fr', ['it-IT'], 'it'],
    ['no saved, browser de', '', ['de'], 'en'],
    ['no saved, browser it', '', ['it'], 'it'],
  ])('%s', async (_name, cookie, languages, expected) => {
    const word = expected === 'it' ? 'parola-italiana' : 'english-word';
    expect(await hydrate(cookie, languages)).toBe(`${expected}:${word}`);
    expect(document.documentElement.lang).toBe(expected);
  });
});
