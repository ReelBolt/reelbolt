import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';

const script = `
import { register } from 'node:module';
register('./lib/legal-render-hooks.mjs', import.meta.url);
const { renderToStaticMarkup } = await import('react-dom/server');
const { createElement } = await import('react');
const render = async (path) => {
  const mod = await import(path);
  return renderToStaticMarkup(createElement(mod.default))
    .replace(/<[^>]+>/g, ' ')
    .replace(/&amp;/g, '&')
    .replace(/&#x27;/g, "'")
    .replace(/\\s+/g, ' ');
};
const legal = (name) => './app/(en)/legal/' + name + '/page.tsx';
console.log(JSON.stringify({
  terms: await render(legal('terms')),
  privacy: await render(legal('privacy')),
  refunds: await render(legal('refunds')),
  acceptableUse: await render(legal('acceptable-use')),
  dpa: await render(legal('dpa-it')),
}));
`;

const renderPages = (flag: string): Record<string, string> =>
  JSON.parse(
    execFileSync(process.execPath, ['--no-warnings', '--input-type=module', '-e', script], {
      cwd: new URL('..', import.meta.url),
      env: { ...process.env, NEXT_PUBLIC_OPEN_BETA: flag },
      encoding: 'utf8',
      maxBuffer: 64 * 1024 * 1024,
    }),
  );

const paidProductText = /Stripe|Paddle|merchant of record|subscription|abbonamento|auto-?renew|money-back|14-day/i;
const firstVideoOffer = /first video|pricing|checkout/i;

test('with the switch on no legal page names a payment provider, a subscription, a refund promise or the first video', () => {
  const pages = renderPages('true');
  for (const [name, text] of Object.entries(pages)) {
    assert.ok(text.length > 300, name);
    assert.doesNotMatch(text, paidProductText, name);
    if (name !== 'privacy') assert.doesNotMatch(text, firstVideoOffer, name);
  }
  assert.doesNotMatch(pages.privacy, /homepage, features, pricing|settings, checkout/);
  assert.match(pages.refunds, /Payments & Cancellation/);
  assert.match(pages.refunds, /nothing to refund/i);
  assert.match(pages.terms, /free open beta/i);
  assert.doesNotMatch(pages.privacy, /two values/);
  assert.match(pages.privacy, /remembers that page so that you arrive there/);
  assert.doesNotMatch(pages.privacy, /plan=|sign-up button on the pricing page|pricing page/);
  for (const text of Object.values(pages)) {
    assert.doesNotMatch(text, /OPERATOR TO DECIDE|IT0\d{10}|P\.IVA|Via Fratelli|invoice records|accounting obligations|paid before/i);
  }
  assert.match(pages.terms, /operated by Tommaso Celano\. Contact: hello@reelbolt\.ai/);
});

test('with the switch off the legal pages keep the paid-product text', () => {
  const pages = renderPages('false');
  assert.match(pages.terms, /subscription/i);
  assert.match(pages.terms, /14-day/i);
  assert.match(pages.privacy, /Stripe|Paddle/);
  assert.match(pages.privacy, /Version 2026-11-30/);
  assert.match(pages.refunds, /Refund & Cancellation Policy/);
  assert.match(pages.acceptableUse, /first video/i);
  assert.match(pages.dpa, /Abbonamento/);
  assert.doesNotMatch(pages.terms, /OPERATOR TO DECIDE/);
  assert.match(pages.terms, /individual trader, at .*P\.IVA IT\d{11}/);
  assert.match(pages.privacy, /plan=creator/);
  assert.match(pages.privacy, /remembers those two values so that/);
  assert.match(pages.privacy, /accounting obligations/);
});
