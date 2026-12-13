import createNextIntlPlugin from 'next-intl/plugin';

const withNextIntl = createNextIntlPlugin('./i18n/request.ts');

export default withNextIntl({
  output: 'export',
  basePath: '/app',
  trailingSlash: true,
  images: { unoptimized: true },
  env: { NEXT_PUBLIC_EDITOR_TARGET: 'local', NEXT_PUBLIC_BUILD_ID: process.env.GIT_SHA || 'local-editor' },
  typescript: { ignoreBuildErrors: true },
  turbopack: { root: process.env.LOCAL_EDITOR_TURBOPACK_ROOT || undefined },
  devIndicators: false,
});
