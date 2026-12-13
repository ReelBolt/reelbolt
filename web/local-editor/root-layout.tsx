import '@mantine/core/styles.css';
import '@mantine/notifications/styles.css';
import '@mantine/dropzone/styles.css';
import '@/app/global.css';
import { ColorSchemeScript, MantineProvider } from '@mantine/core';
import { Notifications } from '@mantine/notifications';
import { IntlProvider } from '@/i18n/provider';
import { messagesFor } from '@/i18n/messages';
import { SwrDefaults } from '@/components/shell/SwrDefaults';
import { EditorSurface } from '@/components/editor/ui/EditorDisplay';
import { EditorPopoverTheme } from '@/components/editor/EditorPopoverTheme';
import { LocalCapabilitiesProvider } from '@/lib/editing/local/context';
import { theme } from '@/app/theme';

export default function LocalRootLayout({ children }: { children: React.ReactNode }) {
  return (
    <html lang="en" dir="ltr" suppressHydrationWarning>
      <head>
        <ColorSchemeScript defaultColorScheme="auto" />
        <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover" />
      </head>
      <body>
        <IntlProvider locale="en" messages={messagesFor('en')}>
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
        </IntlProvider>
      </body>
    </html>
  );
}
