import type { Metadata } from 'next';
import { getT, setRequestLocale } from '@/i18n/server';
import { docsHref, type Locale } from '@/i18n/config';
import { useT, useCurrentLocale } from '@/i18n';
import { Container } from '@/components/layout/Container';
import { Section } from '@/components/layout/Section';
import { Button } from '@/components/ui/Button';
import { Panel } from '@/components/ui/Panel';
import { Reveal } from '@/components/motion/Reveal';
import { PageMessages } from '@/components/layout/PageMessages';
import { buildMetadata } from '@/lib/seo';
import { siteConfig } from '@/lib/site-config';
import { cliRelease, downloadAvailable, filesFor, operatingSystems, runnerGithubRelease, type DownloadFile, type ProductRelease } from '@/lib/downloads';
import { CopyButton } from './RunnerClient';

// THE RULE THIS PAGE FOLLOWS
//
// Every file, version, size and checksum comes from the public GitHub Releases, fetched and
// validated at build time by `scripts/fetch-downloads.mjs` (see `lib/downloads`). Nothing is filled
// by hand. When the fetch fails or the data is invalid the page ships its honest "not available
// yet" state, noindex and out of the sitemap (decision D25; H5 "No invented facts"). A file with no
// digest on GitHub shows no checksum rather than an invented one.

const available = downloadAvailable();

export async function metadataFor(locale: string): Promise<Metadata> {
  const t = await getT('seo', locale as Locale);
  return buildMetadata({
    locale,
    title: t('pages.download.title'),
    description: available ? t('pages.download.descriptionAvailable') : t('pages.download.descriptionSoon'),
    path: siteConfig.downloadPath,
    noIndex: !available,
  });
}

const RELEASE_LIST_PREFIX = { cli: 'cli%2Fv', engine: 'engine%2Fv', runner: 'runner%2Fv' } as const;

function releaseListUrl(product: keyof typeof RELEASE_LIST_PREFIX): string {
  return `https://github.com/ReelBolt/reelbolt/releases?q=${RELEASE_LIST_PREFIX[product]}`;
}

function identityLine(variable: string, workflow: string, tagPrefix: string): string {
  return `${variable}='https://github.com/ReelBolt/reelbolt/.github/workflows/${workflow}@refs/tags/${tagPrefix}X.Y.Z'`;
}

const VERIFY_COMMANDS = [
  identityLine('IDENTITY_CLI', 'cli-release.yml', 'cli/v'),
  identityLine('IDENTITY_ENGINE', 'engine-release.yml', 'engine/v'),
  identityLine('IDENTITY_RUNNER', 'runner-github-release.yml', 'runner/v'),
  'cosign verify-blob \\',
  '  --bundle SHA256SUMS.sigstore.bundle \\',
  '  --certificate-identity "$IDENTITY_CLI" \\',
  '  --certificate-oidc-issuer https://token.actions.githubusercontent.com \\',
  '  --certificate-github-workflow-repository ReelBolt/reelbolt \\',
  '  --certificate-github-workflow-trigger push \\',
  '  SHA256SUMS',
  'sha256sum -c --ignore-missing SHA256SUMS',
].join('\n');

function formatSize(bytes: number): string {
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
}

function formatDate(iso: string, locale: string): string {
  return new Date(iso).toLocaleDateString(locale === 'en' ? 'en-GB' : locale, { day: 'numeric', month: 'long', year: 'numeric', timeZone: 'UTC' });
}

function FileRow({ file }: { file: DownloadFile }) {
  const t = useT('download');
  return (
    <li className="py-4">
      <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
        <div className="min-w-0">
          <p className="break-all font-mono text-sm text-ink">{file.name}</p>
          <p className="mt-1 font-mono text-xs text-ink-muted">
            {t('fileMeta', { arch: t(`arch.${file.arch}`), format: t(`format.${file.format}`), size: formatSize(file.size) })}
          </p>
        </div>
        <Button href={file.url} variant="accent" className="sm:shrink-0">
          {t('download')}
          <span className="sr-only"> {file.name}</span>
        </Button>
      </div>
      <div className="mt-2 flex flex-wrap items-center gap-2">
        {file.sha256 ? (
          <>
            <code className="break-all font-mono text-xs text-ink">{t('sha', { sha: file.sha256 })}</code>
            <CopyButton text={file.sha256} label={t('copySha', { name: file.name })} />
          </>
        ) : (
          <p className="font-mono text-xs text-ink-muted">{t('noSha')}</p>
        )}
      </div>
    </li>
  );
}

function ProductCard({ release, productKey, children }: { release: ProductRelease | null; productKey: 'cli' | 'runner'; children?: React.ReactNode }) {
  const t = useT('download');
  const locale = useCurrentLocale();
  return (
    <Panel tone="paper-2" className="flex flex-col p-6">
      <h2 className="font-display text-2xl font-bold text-ink">{t(`${productKey}.title`)}</h2>
      <p className="mt-2 text-sm text-ink-muted">{t(`${productKey}.blurb`)}</p>
      {release ? (
        <>
          <p className="mt-4 font-mono text-sm text-ink-muted">
            {t('version', { version: release.version })}
            {release.publishedAt ? t('released', { date: formatDate(release.publishedAt, locale) }) : ''}
            {release.prerelease ? t('prerelease') : ''}
          </p>
          {operatingSystems(release).map((os) => (
            <div key={os} className="mt-5">
              <h3 className="font-display text-lg font-bold text-ink">{t(`os.${os}`)}</h3>
              <ul className="mt-1 divide-y divide-line border-y border-line">
                {filesFor(release, os).map((file) => (
                  <FileRow key={file.url} file={file} />
                ))}
              </ul>
            </div>
          ))}
          <p className="mt-4 flex flex-wrap gap-x-4 gap-y-1 text-sm">
            <a href={release.releaseUrl} className="text-ink underline underline-offset-2">
              {t('releasePage')}
            </a>
            {release.checksumsUrl ? (
              <a href={release.checksumsUrl} className="text-ink underline underline-offset-2">
                {t('checksums')}
              </a>
            ) : null}
            {release.signatureUrl ? (
              <a href={release.signatureUrl} className="text-ink underline underline-offset-2">
                {t('signature')}
              </a>
            ) : null}
          </p>
          <p className="mt-2 flex flex-wrap gap-x-4 gap-y-1 text-sm">
            <a href={releaseListUrl(productKey)} className="text-ink underline underline-offset-2">
              {t(`${productKey}.releases`)}
            </a>
          </p>
          {children}
        </>
      ) : (
        <p className="mt-4 text-sm text-ink-muted">{t(`${productKey}.missing`)}</p>
      )}
    </Panel>
  );
}

function InstallCommands() {
  const t = useT('download');
  const locale = useCurrentLocale();
  const commands = [
    { label: t('cli.installLinux'), text: `curl -fsSL ${siteConfig.url}/install.sh | sh` },
    { label: t('cli.installWindows'), text: `irm ${siteConfig.url}/install.ps1 | iex` },
  ];
  return (
    <div className="mt-6">
      <h3 className="font-display text-lg font-bold text-ink">{t('cli.installTitle')}</h3>
      <ul className="mt-2 space-y-3">
        {commands.map((c) => (
          <li key={c.label}>
            <p className="font-mono text-xs uppercase tracking-eyebrow text-ink-muted">{c.label}</p>
            <div className="mt-1 flex flex-wrap items-center gap-2">
              <code className="break-all font-mono text-xs text-ink">{c.text}</code>
              <CopyButton text={c.text} label={t('copyCmd', { label: c.label })} />
            </div>
          </li>
        ))}
      </ul>
      <p className="mt-3 flex flex-wrap gap-x-4 gap-y-1 text-sm">
        <a href={releaseListUrl('engine')} className="text-ink underline underline-offset-2">
          {t('cli.engine')}
        </a>
        <a href={docsHref(locale, 'cli/install/')} className="text-ink underline underline-offset-2">
          {t('cli.docs')}
        </a>
      </p>
    </div>
  );
}

function RunnerDocs() {
  const t = useT('download');
  const locale = useCurrentLocale();
  return (
    <p className="mt-3 flex flex-wrap gap-x-4 gap-y-1 text-sm">
      <a href={docsHref(locale, 'runner/install-linux/')} className="text-ink underline underline-offset-2">
        {t('runner.docsLinux')}
      </a>
      <a href={docsHref(locale, 'runner/install-windows/')} className="text-ink underline underline-offset-2">
        {t('runner.docsWindows')}
      </a>
    </p>
  );
}

function NotReady() {
  const t = useT('download.notReady');
  return (
    <Section>
      <Panel tone="paper-2" className="p-6">
        <p className="font-mono text-xs uppercase tracking-eyebrow text-ink-muted">{t('label')}</p>
        <p className="mt-3 max-w-2xl text-ink-muted">{t('p1')}</p>
        <p className="mt-3 max-w-2xl text-ink-muted">{t('p2')}</p>
      </Panel>
    </Section>
  );
}

function Downloads() {
  const t = useT('download.notes');
  return (
    <Section>
      <div className="grid gap-6 lg:grid-cols-2">
        <ProductCard release={cliRelease} productKey="cli">
          {cliRelease ? <InstallCommands /> : null}
        </ProductCard>
        <ProductCard release={runnerGithubRelease} productKey="runner">
          {runnerGithubRelease ? <RunnerDocs /> : null}
        </ProductCard>
      </div>
      <div className="mt-8 max-w-2xl text-sm text-ink-muted">
        <h2 className="font-display text-base font-bold text-ink">{t('title')}</h2>
        <ul className="mt-2 list-disc space-y-2 pl-5">
          <li>{t('alpha')}</li>
          <li>{t('unsigned')}</li>
          <li>{t('tags')}</li>
          <li>{t('verify')}</li>
        </ul>
        <pre className="mt-3 overflow-x-auto border border-line bg-paper-2 p-3 font-mono text-xs text-ink">{VERIFY_COMMANDS}</pre>
        <p className="mt-2">{t('verifyShows')}</p>
      </div>
    </Section>
  );
}

function DownloadPageBody({ locale }: { locale: string }) {
  setRequestLocale(locale);
  const t = useT('download.page');
  return (
    <>
      <div className="pt-16 pb-10 sm:pt-20 lg:pt-24">
        <Container>
          <h1 className="mt-4 text-balance font-display text-[clamp(2rem,5vw,3.5rem)] font-bold leading-[0.95] text-ink">{t('title')}</h1>
          <p className="mt-4 max-w-2xl font-sans text-sm leading-relaxed text-ink-muted">
            {available ? t('introAvailable') : t('introSoon')}
          </p>
        </Container>
      </div>

      <Reveal as="div">{available ? <Downloads /> : <NotReady />}</Reveal>

      <Reveal as="div">
        <Section className="bg-paper-2">
          <div className="text-center">
            <h2 className="font-display text-2xl font-bold text-ink sm:text-3xl">{t('cta.title')}</h2>
            <p className="mx-auto mt-3 max-w-xl font-mono text-sm text-ink-muted">{t('cta.body')}</p>
            <div className="mt-8 flex flex-col items-center justify-center gap-4 sm:flex-row">
              <Button href="/contact" variant="accent" size="lg" skew>
                {t('cta.talk')}
              </Button>
              <Button href={siteConfig.runnerPath} variant="outline" size="lg">
                {t('cta.seeRunner')}
              </Button>
            </div>
          </div>
        </Section>
      </Reveal>
    </>
  );
}

export function DownloadPage({ locale }: { locale: string }) {
  return (
    <PageMessages locale={locale} extra={['runner', 'download']}>
      <DownloadPageBody locale={locale} />
    </PageMessages>
  );
}
