import { test } from 'node:test';
import assert from 'node:assert/strict';
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

import { openBetaOn } from './open-beta.ts';
import { alphaNotice, ALPHA_NOTICE, productVersion } from './site-config.ts';
import { applyOverlay, OVERLAY_DIR, type Tree } from '../i18n/overlay.ts';
import { flatten, icuShape, localeCodes, messagesRoot, readNamespace, namespacesOf } from '../i18n/catalog-fixtures.ts';
import { buildLlmsFullTxt, buildLlmsTxt, type LlmsInput } from './llms.ts';
import { HOME_FAQS, PRICING_FAQS } from './faqs.ts';
import { OPEN_BETA_HOME_FAQ_ANSWERS, OPEN_BETA_PRICING_FAQS, homeFaqs, pricingFaqs } from './open-beta-faqs.ts';
import { normalizePlan } from './pricing/offers.ts';
import type { RawPlan } from './pricing/index.ts';
import { OPEN_BETA_POST_NOTE, openBetaNoteFor, POSTS_WITH_PLAN_CLAIMS } from './blog/open-beta-note.ts';

const siteRoot = fileURLToPath(new URL('../', import.meta.url));
const catalog = JSON.parse(readFileSync(new URL('./pricing/plans.catalog.json', import.meta.url), 'utf8')) as {
  currency: string;
  taxNote: string;
  plans: RawPlan[];
};
const openBetaRow = catalog.plans.find((plan) => plan.kind === 'free') as RawPlan;

function runBuild(script: string, flag: 'true' | undefined): string {
  const env: NodeJS.ProcessEnv = { ...process.env };
  if (flag === undefined) delete env.NEXT_PUBLIC_OPEN_BETA;
  else env.NEXT_PUBLIC_OPEN_BETA = flag;
  const run = spawnSync(process.execPath, ['--input-type=module', '-e', script], { cwd: siteRoot, env, encoding: 'utf8' });
  assert.equal(run.status, 0, run.stderr);
  return run.stdout.trim();
}

function onBuild(script: string): string {
  return runBuild(script, 'true');
}

function offBuild(script: string): string {
  return runBuild(script, undefined);
}

test('the switch is on only for the exact value "true"', () => {
  assert.equal(openBetaOn({ NEXT_PUBLIC_OPEN_BETA: 'true' }), true);
  for (const value of [undefined, '', 'false', '1', 'TRUE', 'yes']) {
    assert.equal(openBetaOn({ NEXT_PUBLIC_OPEN_BETA: value }), false, String(value));
  }
});

test('with the switch off the notice and the message trees are the ones that shipped before', () => {
  assert.equal(ALPHA_NOTICE, `ReelBolt ${productVersion} — public alpha. Expect rough edges; things may change.`);
  assert.equal(alphaNotice(false), ALPHA_NOTICE);
  const tree: Tree = { layout: { footer: { alpha: 'x' } } };
  assert.equal(applyOverlay(tree, 'en', false), tree);
});

test('the sitemap drops the refunds page on an open beta build only', () => {
  const source = readFileSync(join(siteRoot, 'app/sitemap.ts'), 'utf8');
  assert.match(source, /!\(OPEN_BETA && route\.path === '\/legal\/refunds'\)/);
});

test('with the switch on the notice says free open beta and keeps the version', () => {
  assert.equal(alphaNotice(true), `ReelBolt ${productVersion} — free open beta. Expect rough edges; things may change.`);
  assert.equal(
    onBuild("import { ALPHA_NOTICE } from './lib/site-config.ts'; console.log(ALPHA_NOTICE)"),
    alphaNotice(true),
  );
});

function overlayFiles(locale: string): string[] {
  const dir = join(messagesRoot, locale, OVERLAY_DIR);
  return existsSync(dir) ? readdirSync(dir).filter((f) => f.endsWith('.json')).sort() : [];
}

function overlayLeaves(locale: string, file: string): Map<string, unknown> {
  const tree = JSON.parse(readFileSync(join(messagesRoot, locale, OVERLAY_DIR, file), 'utf8'));
  const leaves = flatten(tree);
  for (const [key, value] of [...leaves]) if (value === null) leaves.delete(key);
  return leaves;
}

test('the open beta overlay carries the same keys in every language, with the same message shape', () => {
  const [first, ...rest] = localeCodes;
  const files = overlayFiles(first);
  assert.ok(files.length > 0);
  for (const locale of rest) assert.deepEqual(overlayFiles(locale), files, `${locale} overlay files`);
  for (const file of files) {
    const reference = overlayLeaves(first, file);
    for (const locale of rest) {
      const other = overlayLeaves(locale, file);
      assert.deepEqual([...other.keys()].sort(), [...reference.keys()].sort(), `${locale}/${file}`);
      for (const [key, value] of reference) {
        assert.deepEqual(icuShape(String(other.get(key))), icuShape(String(value)), `${locale}/${file} ${key}`);
      }
    }
  }
});

test('every overlay key replaces a key that exists in the catalogue, so a rename cannot orphan it', () => {
  for (const locale of localeCodes) {
    for (const file of overlayFiles(locale)) {
      const ns = file.slice(0, -'.json'.length);
      const base = flatten(readNamespace(locale, ns));
      for (const key of overlayLeaves(locale, file).keys()) {
        assert.ok(base.has(key), `${locale}/${ns}: overlay key ${key} has nothing to replace`);
      }
    }
  }
});

test('a missing overlay directory leaves the tree alone, and a present one replaces single keys', () => {
  const merged = applyOverlay(
    { features: { notes: ['a', 'b'], title: 't' } } as unknown as Tree,
    'en',
    true,
    join(siteRoot, 'test-fixture-that-does-not-exist'),
  );
  assert.deepEqual(merged, { features: { notes: ['a', 'b'], title: 't' } });
  const real = applyOverlay({ layout: { footer: { alpha: 'old', pricing: 'Pricing' } } }, 'en', true, siteRoot) as {
    layout: { footer: { alpha: string; pricing: string } };
  };
  assert.match(real.layout.footer.alpha, /free open beta/);
  assert.equal(real.layout.footer.pricing, 'Pricing');
});

test('the open beta footer disclosure and the billing wording carry no payment or billing claim', () => {
  for (const locale of localeCodes) {
    const layout = JSON.parse(readFileSync(join(messagesRoot, locale, OVERLAY_DIR, 'layout.json'), 'utf8')) as { footer: { disclosure: string } };
    assert.doesNotMatch(layout.footer.disclosure, /payment|billing|pagament|fatturazione/i, locale);
    for (const file of ['features.json', 'about.json']) {
      const text = readFileSync(join(messagesRoot, locale, OVERLAY_DIR, file), 'utf8');
      assert.doesNotMatch(text, /billing|fatturazione|its cost|il suo costo|spends credits|spende crediti/i, `${locale}/${file}`);
    }
  }
});

test('every locale has the open beta page namespace with the same keys', () => {
  const [first, ...rest] = localeCodes;
  assert.ok(namespacesOf(first).includes('openBeta'));
  const reference = flatten(readNamespace(first, 'openBeta'));
  for (const locale of rest) {
    assert.deepEqual([...flatten(readNamespace(locale, 'openBeta')).keys()].sort(), [...reference.keys()].sort());
  }
});

test('the English FAQ source matches the English catalogues word for word', () => {
  const home = (JSON.parse(readFileSync(join(messagesRoot, 'en', OVERLAY_DIR, 'faq.json'), 'utf8')) as { home: Record<string, { a: string }> }).home;
  for (const [index, answer] of Object.entries(OPEN_BETA_HOME_FAQ_ANSWERS)) {
    assert.equal(home[index].a, answer, `home FAQ ${index}`);
  }
  const page = readNamespace('en', 'openBeta') as { faqItems: Record<string, { q: string; a: string }> };
  assert.equal(Object.keys(page.faqItems).length, OPEN_BETA_PRICING_FAQS.length);
  OPEN_BETA_PRICING_FAQS.forEach((faq, i) => {
    assert.equal(page.faqItems[i].q, faq.question);
    assert.equal(page.faqItems[i].a, faq.answer);
  });
});

test('the open beta FAQ pages say nothing about plans, prices, refunds or promo offers as things you can use', () => {
  for (const faq of [...OPEN_BETA_PRICING_FAQS, ...homeFaqs(true)]) {
    assert.ok(faq.question.endsWith('?'), faq.question);
    assert.doesNotMatch(faq.answer, /<[a-z/]/);
  }
  for (const faq of OPEN_BETA_PRICING_FAQS) {
    assert.doesNotMatch(faq.answer.replace('AGPL-3.0', ''), /\d/, `a figure in "${faq.question}"`);
    assert.doesNotMatch(faq.answer.replace('nothing to refund', ''), /\$|€|per month|a month|founder|money-back|upgrade|subscription|refund/i, faq.question);
  }
  const homeBeta = homeFaqs(true);
  assert.equal(homeBeta.length, HOME_FAQS.length);
  homeBeta.forEach((faq, i) => {
    assert.equal(faq.question, HOME_FAQS[i].question);
    assert.doesNotMatch(faq.answer, /\bon the plans\b|paid plan|free trial|public alpha|refund|money-back/i, faq.question);
  });
});

test('with the switch off the FAQ sets are the arrays that shipped before', () => {
  assert.equal(homeFaqs(false), HOME_FAQS);
  assert.equal(pricingFaqs(false), PRICING_FAQS);
  assert.equal(pricingFaqs(true), OPEN_BETA_PRICING_FAQS);
});

function llmsInput(openBeta: boolean): LlmsInput {
  const sellable = catalog.plans.filter((plan) => plan.kind !== 'free').map(normalizePlan);
  return {
    siteUrl: 'https://reelbolt.test',
    name: 'ReelBolt',
    shortDescription: 'ReelBolt is an AI video team.',
    cta: { label: 'Talk to us', href: '/contact' },
    plans: sellable,
    currency: catalog.currency,
    taxNote: catalog.taxNote,
    posts: [],
    faqs: { home: homeFaqs(openBeta), pricing: pricingFaqs(openBeta) },
    runnerAvailable: false,
    runnerPath: '/runner',
    openBeta: openBeta ? normalizePlan(openBetaRow) : undefined,
  };
}

test('with the switch off llms.txt is byte-identical to the build without the field', () => {
  const without = llmsInput(false);
  delete without.openBeta;
  assert.equal(buildLlmsTxt(llmsInput(false)), buildLlmsTxt(without));
  assert.match(buildLlmsTxt(llmsInput(false)), /How pricing works/);
});

test('with the switch off llms.txt keeps the public alpha summary that shipped before', () => {
  for (const text of [buildLlmsTxt(llmsInput(false)), buildLlmsFullTxt(llmsInput(false))]) {
    assert.ok(
      text.includes('ReelBolt is in public alpha. It runs as a hosted service with a free trial and monthly plans, and the code is open source under AGPL-3.0. Self-hosting is free and the hosted service is the easy path; a commercial licence is available on request.'),
    );
    assert.doesNotMatch(text, /free open beta/i);
  }
});

test('with the switch on llms.txt and llms-full.txt describe the free open beta and name no plan or price', () => {
  for (const text of [buildLlmsTxt(llmsInput(true)), buildLlmsFullTxt(llmsInput(true))]) {
    assert.match(text, /## The free open beta/);
    assert.match(text, /free open beta/);
    assert.doesNotMatch(text, /How pricing works|Founder price|money-back|Refund and cancellation|credit packs|Promo codes are|\$\d|billed yearly|\bCreator\b|\bEnterprise\b|public alpha|free trial|paid plan/i);
    assert.match(text, /\[Free open beta\]\(https:\/\/reelbolt\.test\/pricing\)/);
  }
  const limits = buildLlmsTxt(llmsInput(true)).split('\n').find((line) => line.startsWith('- Limits:')) as string;
  assert.ok(limits.includes(openBetaRow.limits.maxResolution));
  assert.ok(limits.includes(`${openBetaRow.entitlements?.storageGb} GB`));
  assert.ok(limits.includes(`${openBetaRow.entitlements?.maxConcurrentExecutions} runs`));
});

test('the llms blog index describes hello-reelbolt without plans or credits on an open beta build only', () => {
  const post = { slug: 'hello-reelbolt', title: 'What ReelBolt is', description: 'Here is how credits and plans work today.', tags: [] };
  const on = buildLlmsTxt({ ...llmsInput(true), posts: [post] });
  const off = buildLlmsTxt({ ...llmsInput(false), posts: [post] });
  assert.match(on, /hello-reelbolt\): .*free open beta/);
  assert.doesNotMatch(on, /credits and plans work today/);
  assert.match(off, /Here is how credits and plans work today\./);
  assert.match(buildLlmsFullTxt({ ...llmsInput(true), posts: [post] }), /free open beta works/);
});

test('the plan gates read the open-beta row alone on an open beta build and the sellable plans otherwise', () => {
  const script = `
    import { planNamesFor, resolutionTiers, trialFacts } from './lib/audiences/plan-gates.ts';
    console.log(JSON.stringify({ gate: planNamesFor('videoGen'), tiers: resolutionTiers(), trial: trialFacts().credits }));
  `;
  const on = JSON.parse(onBuild(script)) as { gate: string[]; tiers: { resolution: string; plans: string[] }[]; trial: number };
  assert.deepEqual(on.gate, [openBetaRow.name]);
  assert.deepEqual(on.tiers, [{ resolution: openBetaRow.limits.maxResolution, plans: [openBetaRow.name] }]);
  assert.ok(on.trial > 0);
  const off = JSON.parse(offBuild(script)) as { gate: string[]; tiers: { plans: string[] }[] };
  assert.ok(!off.gate.includes(openBetaRow.name));
  assert.ok(off.gate.length > 0);
  assert.ok(off.tiers.every((tier) => !tier.plans.includes(openBetaRow.name)));
});

test('the blog note sits on every comparison and on the posts that state a plan, only on an open beta build', () => {
  assert.equal(openBetaNoteFor('reelbolt-vs-canva', false), undefined);
  for (const slug of ['reelbolt-vs-canva', 'reelbolt-vs-veed', ...POSTS_WITH_PLAN_CLAIMS]) {
    assert.equal(openBetaNoteFor(slug, true), OPEN_BETA_POST_NOTE, slug);
  }
  assert.equal(OPEN_BETA_POST_NOTE.split('\n').length, 1);
  const comparisons = readdirSync(join(siteRoot, 'content/blog'))
    .filter((f) => f.startsWith('reelbolt-vs-'))
    .map((f) => f.replace(/\.tsx?$/, ''));
  assert.equal(comparisons.length, 9);
  for (const slug of comparisons) {
    assert.equal(openBetaNoteFor(slug, true), OPEN_BETA_POST_NOTE, slug);
    assert.equal(openBetaNoteFor(slug, false), undefined, slug);
  }
  for (const slug of POSTS_WITH_PLAN_CLAIMS) assert.equal(openBetaNoteFor(slug, false), undefined, slug);
  assert.ok(POSTS_WITH_PLAN_CLAIMS.includes('whats-new-reelbolt-0-3'));
  assert.ok(POSTS_WITH_PLAN_CLAIMS.includes('edits-that-respect-speech'));
});

test('the pages that carry the switch read it from lib/open-beta and the offer markup is dropped under it', () => {
  const read = (path: string) => readFileSync(join(siteRoot, path), 'utf8');
  assert.match(read('components/pages/PricingPage.tsx'), /if \(OPEN_BETA\) return <OpenBetaPricingPage/);
  assert.match(read('lib/structured-data.ts'), /\.\.\.\(OPEN_BETA \? \{\} : \{ offers:/);
  assert.match(read('components/promo/PromoBanner.tsx'), /OPEN_BETA \|\| process\.env\.NEXT_PUBLIC_PROMO_BANNER === 'off'/);
  assert.match(read('components/layout/SiteFooter.tsx'), /!OPEN_BETA && \(/);
  assert.doesNotMatch(read('components/pages/OpenBetaPricingPage.tsx'), /pricingOffersSchema|plans\.map|PlanCard|PlanCtaButton|FounderStrip|MONEY_BACK|PromoBanner/);
});

test('nothing the open beta adds uses an internal word', () => {
  const files = [
    'lib/open-beta.ts',
    'lib/open-beta-faqs.ts',
    'lib/blog/open-beta-note.ts',
    'components/pages/OpenBetaPricingPage.tsx',
    ...localeCodes.flatMap((l) => ['openBeta.json', ...overlayFiles(l).map((f) => `${OVERLAY_DIR}/${f}`)].map((f) => `messages/${l}/${f}`)),
  ];
  for (const file of files) {
    assert.doesNotMatch(readFileSync(join(siteRoot, file), 'utf8'), /\bceo\b|\bmemo\b|DM-\d+|\bT-\d{3}\b|\bWP\d+\b/i, file);
  }
});
