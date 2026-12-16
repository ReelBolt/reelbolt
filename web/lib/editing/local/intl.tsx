'use client';

import { useEffect, useSyncExternalStore, type ReactNode } from 'react';
import { DEFAULT_LOCALE, LOCALE_COOKIE, LOCALE_INFOS, negotiateLocale } from '@/i18n/config';
import { IntlProvider } from '@/i18n/provider';
import { readUserCookie } from '@/lib/auth/user-cookie';

function subscribe(): () => void {
  return () => {};
}

function savedCookie(): string | undefined {
  return document.cookie.split(/;\s*/).find((part) => part.startsWith(`${LOCALE_COOKIE}=`))?.slice(LOCALE_COOKIE.length + 1);
}

function clientLocale(): string {
  return negotiateLocale({
    user: readUserCookie()?.locale,
    cookie: savedCookie(),
    acceptLanguage: navigator.languages.join(','),
  });
}

function serverLocale(): string {
  return DEFAULT_LOCALE;
}

export function LocalIntlProvider({
  catalogs,
  children,
}: {
  catalogs: Record<string, Record<string, unknown>>;
  children: ReactNode;
}) {
  const locale = useSyncExternalStore(subscribe, clientLocale, serverLocale);
  useEffect(() => {
    const info = LOCALE_INFOS.find((candidate) => candidate.code === locale);
    if (!info) return;
    document.documentElement.lang = info.htmlLang;
    document.documentElement.dir = info.dir;
  }, [locale]);
  return (
    <IntlProvider locale={locale} messages={catalogs[locale]}>
      {children}
    </IntlProvider>
  );
}
