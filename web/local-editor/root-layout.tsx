import '@mantine/core/styles.css';
import '@mantine/notifications/styles.css';
import '@mantine/dropzone/styles.css';
import '@/app/global.css';
import { Chakra_Petch, JetBrains_Mono } from 'next/font/google';
import { ColorSchemeScript, MantineProvider } from '@mantine/core';
import { Notifications } from '@mantine/notifications';
import { LOCALES } from '@/i18n/config';
import { messagesFor } from '@/i18n/messages';
import { SwrDefaults } from '@/components/shell/SwrDefaults';
import { EditorSurface } from '@/components/editor/ui/EditorDisplay';
import { EditorPopoverTheme } from '@/components/editor/EditorPopoverTheme';
import { LocalCapabilitiesProvider } from '@/lib/editing/local/context';
import { LocalIntlProvider } from '@/lib/editing/local/intl';
import { theme } from '@/app/theme';

const display = Chakra_Petch({ subsets: ['latin'], weight: ['500', '600', '700'], variable: '--font-display-face', display: 'swap' });
const mono = JetBrains_Mono({ subsets: ['latin'], weight: ['400', '500', '700'], variable: '--font-mono-face', display: 'swap' });

const catalogs = Object.fromEntries(LOCALES.map((locale) => [locale, messagesFor(locale)]));

export default function LocalRootLayout({ children }: { children: React.ReactNode }) {
  return (
    <html lang="en" dir="ltr" className={`${display.variable} ${mono.variable}`} suppressHydrationWarning>
      <head>
        <ColorSchemeScript defaultColorScheme="auto" />
        <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover" />
      </head>
      <body>
        <LocalIntlProvider catalogs={catalogs}>
          <MantineProvider theme={theme} defaultColorScheme="auto">
            <Notifications position="top-right" />
            <SwrDefaults>
              <LocalCapabilitiesProvider>
                <EditorSurface>
                  <EditorPopoverTheme>{children}</EditorPopoverTheme>
                </EditorSurface>
              </LocalCapabilitiesProvider>
            </SwrDefaults>
          </MantineProvider>
        </LocalIntlProvider>
      </body>
    </html>
  );
}
