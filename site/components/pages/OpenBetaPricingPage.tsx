import { setRequestLocale } from '@/i18n/server';
import { useT, useFormat } from '@/i18n';
import { Link } from '@/i18n/link';
import { docsHref } from '@/i18n/config';
import { Container } from '@/components/layout/Container';
import { Section } from '@/components/layout/Section';
import { PrimaryCta } from '@/components/ui/PrimaryCta';
import { Button } from '@/components/ui/Button';
import { Reveal } from '@/components/motion/Reveal';
import { JsonLd } from '@/components/seo/JsonLd';
import { PageMessages } from '@/components/layout/PageMessages';
import { breadcrumbSchema, faqSchema } from '@/lib/structured-data';
import { OPEN_BETA_PRICING_FAQS } from '@/lib/open-beta-faqs';
import { openBetaFaqs } from '@/lib/faq-localized';
import { openBetaPlan } from '@/lib/pricing';
import { siteConfig } from '@/lib/site-config';

function freeItems(plan: NonNullable<typeof openBetaPlan>): string[] {
  return [
    'noCharge',
    ...(plan.limits.watermark ? [] : ['noWatermark']),
    ...(plan.entitlements.assistantUnlimited ? ['assistant'] : []),
    ...(plan.entitlements.roomsAllowed ? ['rooms'] : []),
    ...(plan.entitlements.videoGenAllowed ? ['videoGen'] : []),
  ];
}

function OpenBetaBody({ locale }: { locale: string }) {
  setRequestLocale(locale);
  const t = useT('openBeta');
  const f = useFormat();
  const plan = openBetaPlan;
  if (!plan) throw new Error('The open beta page needs the open-beta row in plans.catalog.json');
  const faqs = openBetaFaqs(t, OPEN_BETA_PRICING_FAQS.length);
  const { storageGb, maxConcurrentExecutions } = plan.entitlements;
  return (
    <>
      <div className="pt-16 pb-10 sm:pt-20 lg:pt-24">
        <Container>
          <h1 className="mt-4 text-balance font-display text-[clamp(2rem,5vw,3.5rem)] font-bold leading-[1.0] text-ink">
            {t('hero.title')}
          </h1>
          <p className="mt-4 max-w-2xl font-sans text-sm leading-relaxed text-ink-muted">{t('hero.intro')}</p>
        </Container>
      </div>

      <Reveal as="div">
        <Section id="free">
          <h2 className="font-display text-2xl font-bold text-ink">{t('free.title')}</h2>
          <p className="mt-4 max-w-3xl text-ink-muted">{t('free.intro')}</p>
          <ul className="mt-6 max-w-3xl list-disc space-y-2 pl-5 text-sm text-ink-muted">
            {freeItems(plan).map((item) => (
              <li key={item}>{t(`free.items.${item}`)}</li>
            ))}
          </ul>
        </Section>
      </Reveal>

      <Reveal as="div">
        <Section id="bring" className="bg-paper-2">
          <h2 className="font-display text-2xl font-bold text-ink">{t('bring.title')}</h2>
          <p className="mt-4 max-w-3xl text-ink-muted">{t('bring.intro')}</p>
          <p className="mt-4 text-sm">
            <a href={docsHref(locale)} className="font-medium text-accent-ink underline underline-offset-4">
              {t('bring.docs')}
            </a>
          </p>
        </Section>
      </Reveal>

      <Reveal as="div">
        <Section id="estimate">
          <h2 className="font-display text-2xl font-bold text-ink">{t('estimate.title')}</h2>
          <p className="mt-4 max-w-3xl text-ink-muted">{t('estimate.intro')}</p>
        </Section>
      </Reveal>

      <Reveal as="div">
        <Section id="limits" className="bg-paper-2">
          <h2 className="font-display text-2xl font-bold text-ink">{t('limits.title')}</h2>
          <p className="mt-4 max-w-3xl text-ink-muted">{t('limits.intro')}</p>
          <ul className="mt-6 max-w-3xl list-disc space-y-2 pl-5 text-sm text-ink-muted">
            <li>{t('limits.items.resolution', { resolution: plan.limits.maxResolution })}</li>
            {storageGb !== null && <li>{t('limits.items.storage', { gb: f.number(storageGb) })}</li>}
            {maxConcurrentExecutions !== null && (
              <li>{t('limits.items.runs', { runs: maxConcurrentExecutions })}</li>
            )}
          </ul>
        </Section>
      </Reveal>

      <Reveal as="div">
        <Section id="source">
          <h2 className="font-display text-2xl font-bold text-ink">{t('source.title')}</h2>
          <p className="mt-4 max-w-3xl text-ink-muted">{t('source.intro')}</p>
          <p className="mt-4 flex flex-wrap gap-x-6 gap-y-2 text-sm">
            <a href={siteConfig.repoUrl} className="font-medium text-accent-ink underline underline-offset-4">
              {t('source.repo')}
            </a>
            <Link href="/open-source" className="font-medium text-accent-ink underline underline-offset-4">
              {t('source.more')}
            </Link>
          </p>
        </Section>
      </Reveal>

      <Reveal as="div">
        <Section id="faq" className="bg-paper-2">
          <div className="text-center">
            <h2 className="mt-3 font-display text-3xl font-bold text-ink sm:text-4xl">{t('faq.title')}</h2>
          </div>
          <dl className="mx-auto mt-10 max-w-3xl divide-y divide-line">
            {faqs.map((faq) => (
              <div key={faq.question} className="py-6">
                <dt className="font-display text-base font-bold text-ink">{faq.question}</dt>
                <dd className="mt-2 text-sm leading-relaxed text-ink-muted">{faq.answer}</dd>
              </div>
            ))}
          </dl>
        </Section>
      </Reveal>

      <Reveal as="div">
        <Section className="bg-ink text-paper">
          <div className="text-center">
            <h2 className="font-display text-2xl font-bold sm:text-3xl">{t('cta.title')}</h2>
            <p className="mx-auto mt-3 max-w-xl font-sans text-sm text-paper/70">{t('cta.body')}</p>
            <div className="mt-8 flex flex-col items-center justify-center gap-4 sm:flex-row">
              <PrimaryCta location="pricing" variant="accent" size="lg" skew />
              <Button href="/features" variant="onInk" size="lg">
                {t('cta.seeFeatures')}
              </Button>
            </div>
          </div>
        </Section>
      </Reveal>

      <JsonLd data={faqSchema(faqs, locale)} />
      <JsonLd
        data={breadcrumbSchema(
          [
            { name: t('breadcrumb.home'), path: '/' },
            { name: t('breadcrumb.pricing'), path: '/pricing' },
          ],
          locale,
        )}
      />
    </>
  );
}

export function OpenBetaPricingPage({ locale }: { locale: string }) {
  return (
    <PageMessages locale={locale}>
      <OpenBetaBody locale={locale} />
    </PageMessages>
  );
}
