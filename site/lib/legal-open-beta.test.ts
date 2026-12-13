import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';

import {
  BETA_CREDITS_NOTICE,
  BETA_FREE_NOTICE,
  BETA_LIABILITY_CAP,
  BETA_NO_PAYMENTS_NOTICE,
  BETA_OPERATOR_STATEMENT,
  BETA_PROVIDER_KEYS_NOTICE,
  LAST_UPDATED,
  LIABILITY_CAP,
  OPEN_BETA,
  OPERATOR_STATEMENT,
  PARTITA_IVA_LABEL,
  TERMS_LAST_UPDATED,
} from './legal-placeholders.ts';

const page = (name: string) =>
  readFileSync(new URL(`../app/(en)/legal/${name}/page.tsx`, import.meta.url), 'utf8');

const withFlag = (flag: string, script: string): unknown =>
  JSON.parse(
    execFileSync(process.execPath, ['--input-type=module', '-e', script], {
      cwd: new URL('..', import.meta.url),
      env: { ...process.env, NEXT_PUBLIC_OPEN_BETA: flag },
      encoding: 'utf8',
    }),
  );

const snapshot = `
import * as p from './lib/legal-placeholders.ts';
import { DPA_TEXTS, DPA_VERSION } from './lib/dpa.ts';
console.log(JSON.stringify({
  open: p.OPEN_BETA, last: p.LAST_UPDATED, terms: p.TERMS_LAST_UPDATED, op: p.OPERATOR_STATEMENT,
  cap: p.LIABILITY_CAP, dpaVersion: DPA_VERSION,
  en: DPA_TEXTS.en.clauses.map((c) => c.text).join(' '), it: DPA_TEXTS.it.clauses.map((c) => c.text).join(' '),
  label: DPA_TEXTS.en.versionLabel,
}));
`;

test('the open beta switch is off unless NEXT_PUBLIC_OPEN_BETA is exactly true', () => {
  assert.equal(OPEN_BETA, process.env.NEXT_PUBLIC_OPEN_BETA === 'true');
  for (const flag of ['', 'false', '1', 'TRUE']) {
    assert.equal((withFlag(flag, snapshot) as { open: boolean }).open, false);
  }
  assert.equal((withFlag('true', snapshot) as { open: boolean }).open, true);
});

test('with the switch off the identity, dates, cap and DPA are the current ones', () => {
  const off = withFlag('false', snapshot) as Record<string, string>;
  assert.equal(off.last, 'November 30th, 2026');
  assert.equal(off.terms, 'November 27th, 2026');
  assert.equal(off.dpaVersion, '2026-11-30');
  assert.match(off.op, new RegExp(PARTITA_IVA_LABEL.replace('.', '\\.')));
  assert.match(off.cap, /fees paid in the twelve \(12\) months/);
  assert.match(off.en, /as long as the Client's subscription/);
  assert.match(off.it, /Abbonamento/);
});

test('with the switch on the versions move and the DPA stops talking about subscriptions', () => {
  const on = withFlag('true', snapshot) as Record<string, string>;
  assert.equal(on.dpaVersion, '2026-12-07');
  assert.equal(on.last, 'December 7th, 2026');
  assert.equal(on.terms, 'December 7th, 2026');
  assert.match(on.label, /2026-12-07/);
  assert.doesNotMatch(on.en, /subscription/i);
  assert.doesNotMatch(on.it, /abbonamento/i);
  assert.match(on.en, /stored encrypted/);
  assert.match(on.it, /cifrata/);
  assert.equal(on.op, 'ReelBolt is operated by Tommaso Celano. Contact: hello@reelbolt.ai.');
  assert.match(on.cap, /fees paid in the twelve \(12\) months/);
  assert.doesNotMatch(on.op, /Via |IT\d{8,}|P\.IVA/);
});

test('the beta texts say free, no fees, no SLA, may change or end', () => {
  assert.match(BETA_FREE_NOTICE, /free open beta/);
  assert.match(BETA_FREE_NOTICE, /no fees/);
  assert.match(BETA_FREE_NOTICE, /no service level agreement/);
  assert.match(BETA_FREE_NOTICE, /change, be limited or end at any time/);
});

test('the beta texts say users own their keys, stored encrypted, content goes to their provider', () => {
  assert.match(BETA_PROVIDER_KEYS_NOTICE, /bring your own AI provider keys/);
  assert.match(BETA_PROVIDER_KEYS_NOTICE, /store them encrypted/);
  assert.match(BETA_PROVIDER_KEYS_NOTICE, /prompts, files\s+and media of a step go to the provider/);
});

test('credits are estimates, never money', () => {
  assert.match(BETA_CREDITS_NOTICE, /estimates/);
  assert.match(BETA_CREDITS_NOTICE, /no\s+cash value/);
});

test('no beta text names a payment provider or a refund promise', () => {
  const all = [
    BETA_FREE_NOTICE,
    BETA_CREDITS_NOTICE,
    BETA_PROVIDER_KEYS_NOTICE,
    BETA_NO_PAYMENTS_NOTICE,
  ].join(' ');
  assert.doesNotMatch(all, /Stripe|Paddle|merchant of record|money-back/i);
});

test('the settled beta text carries no decision marker, no Partita IVA and no earlier-payment record text', () => {
  const settled = [BETA_OPERATOR_STATEMENT, BETA_LIABILITY_CAP, BETA_NO_PAYMENTS_NOTICE].join(' ');
  assert.doesNotMatch(settled, /OPERATOR TO DECIDE/);
  assert.doesNotMatch(settled, /Via |IT\d{8,}|P\.IVA/);
  assert.doesNotMatch(settled, /paid before|invoice|billing record/i);
  assert.equal(BETA_LIABILITY_CAP, 'the fees paid in the twelve (12) months preceding the event giving rise to liability');
  assert.match(BETA_NO_PAYMENTS_NOTICE, /nothing to cancel and nothing to refund/);
});

test('with the switch off in this process the exported statements are the current ones', { skip: OPEN_BETA }, () => {
  assert.match(OPERATOR_STATEMENT, /Via |P\.IVA/);
  assert.equal(LAST_UPDATED, 'November 30th, 2026');
  assert.equal(TERMS_LAST_UPDATED, 'November 27th, 2026');
  assert.match(LIABILITY_CAP, /fees paid/);
});

test('each legal page selects its beta text with the one build-time switch', () => {
  for (const name of ['terms', 'privacy', 'refunds', 'acceptable-use']) {
    assert.match(page(name), /OPEN_BETA/, name);
  }
  assert.match(page('terms'), /id="refunds"/);
  assert.match(page('refunds'), /Payments &amp; Cancellation/);
});
