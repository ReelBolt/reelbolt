import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync, statSync } from 'node:fs';
import { join } from 'node:path';

import { DPA_EN, DPA_IT, DPA_VERSION } from './dpa.ts';
import { HOSTING_PROVIDER, LAST_UPDATED, OPEN_BETA, TERMS_LAST_UPDATED } from './legal-placeholders.ts';

const privacyPage = readFileSync(new URL('../app/(en)/legal/privacy/page.tsx', import.meta.url), 'utf8');
const termsPage = readFileSync(new URL('../app/(en)/legal/terms/page.tsx', import.meta.url), 'utf8');

test('English and Italian carry the same clauses, sub-processors and measures', () => {
  assert.deepEqual(DPA_EN.clauses.map((c) => c.id), DPA_IT.clauses.map((c) => c.id));
  assert.equal(DPA_EN.clauses.length, 11);
  // Names keep the source's own wording per language ('R2 ed e-mail'), so compare the company.
  const company = (n: string) => n.split(/[ ,]/)[0];
  assert.deepEqual(DPA_EN.subprocessors.map((r) => company(r.name)), DPA_IT.subprocessors.map((r) => company(r.name)));
  assert.deepEqual(DPA_EN.subprocessors.map((r) => r.location.startsWith('Also outside')),
    DPA_IT.subprocessors.map((r) => r.location.startsWith('Anche fuori')));
  assert.equal(DPA_EN.measures.length, DPA_IT.measures.length);
  assert.equal(DPA_EN.subprocessors.length, DPA_IT.subprocessors.length);
});

test('Appendix A names Nuremberg, Higgsfield and Power BI in both languages', () => {
  for (const t of [DPA_EN, DPA_IT]) {
    const rows = JSON.stringify(t.subprocessors);
    assert.match(rows, /Higgsfield/);
    assert.match(rows, /Power BI/);
  }
  assert.match(DPA_EN.subprocessors[0].location, /Falkenstein and Nuremberg/);
  assert.match(DPA_IT.subprocessors[0].location, /Falkenstein e Norimberga/);
});

test('Appendix A does not name Meta, and Nuremberg is in both the Privacy page and Appendix A', () => {
  assert.doesNotMatch(JSON.stringify([DPA_EN.subprocessors, DPA_IT.subprocessors]), /Meta/);
  assert.doesNotMatch(privacyPage, /Italian original/);
  assert.match(privacyPage, /the English text prevails/);
  assert.match(HOSTING_PROVIDER, /Nuremberg/);
  assert.match(DPA_EN.subprocessors[0].location, /Nuremberg/);
  assert.match(DPA_IT.subprocessors[0].location, /Norimberga/);
  for (const t of [DPA_EN, DPA_IT]) {
    const r2 = t.subprocessors.find((r) => r.name.includes('(R2)'))!;
    assert.doesNotMatch(r2.location, /European Union|Unione Europea/);
  }
});

test('English prevails and the Italian is a translation, in both languages', () => {
  assert.match(DPA_EN.intro, /The English version prevails; the Italian version is a translation provided for convenience\./);
  assert.match(DPA_IT.intro, /Prevale la versione inglese; la versione italiana è una traduzione fornita per comodità\./);
  assert.match(DPA_EN.intro, /you have the authority to accept for it/);
  assert.match(DPA_IT.intro, /confermi di avere l'autorità di accettare per essa/);
  const itPage = readFileSync(new URL('../app/(en)/legal/dpa-it/page.tsx', import.meta.url), 'utf8');
  assert.match(itPage, /Italian translation of the Data Processing Agreement/);
  assert.doesNotMatch(itPage, /original/i);
  assert.doesNotMatch(readFileSync(new URL('./dpa.ts', import.meta.url), 'utf8'), /original Italian|Italian original/);
});

test("Italian says 'Termini di servizio' and never \"Termini d'uso\" anywhere in site/", () => {
  const root = new URL('..', import.meta.url).pathname;
  const hits: string[] = [];
  const walk = (dir: string) => {
    for (const name of readdirSync(dir)) {
      if (['node_modules', '.next', 'out', '.git'].includes(name)) continue;
      const full = join(dir, name);
      if (statSync(full).isDirectory()) walk(full);
      else if (/\.(tsx?|json|md|mdx)$/.test(name) && !full.endsWith('dpa.test.ts') && /Termini d'uso/.test(readFileSync(full, 'utf8'))) hits.push(full);
    }
  };
  walk(root);
  assert.deepEqual(hits, []);
});

test('the sub-processor appendix names the source list', () => {
  const names = DPA_EN.subprocessors.map((r) => r.name).join('|');
  for (const need of ['Hetzner', 'Cloudflare', 'Grafana', 'Anthropic', 'OpenAI', 'fal.ai', 'Black Forest Labs', 'MiniMax', 'Fish Audio', 'ipinfo.io']) {
    assert.ok(names.includes(need), need);
  }
  const bfl = DPA_EN.subprocessors.find((r) => r.name.startsWith('Black Forest'));
  assert.match(bfl?.activity ?? '', /train its models/);
});

test('the DPA keeps the numbers of the source and shows no partner text', () => {
  const all = JSON.stringify([DPA_EN, DPA_IT]);
  assert.match(DPA_EN.clauses.find((c) => c.id === '15.8')!.text, /within 48 hours/);
  assert.match(DPA_EN.clauses.find((c) => c.id === '15.6')!.text, /at least 30 days/);
  assert.match(DPA_EN.clauses.find((c) => c.id === '15.10')!.text, /at most once a year/);
  assert.match(DPA_EN.measures.join(' '), /30 days/);
  assert.doesNotMatch(all, /Partner|Allegato|bozza|draft/i);
  // Every in-text cross reference exists.
  const ids = new Set(DPA_EN.clauses.map((c) => c.id));
  for (const m of JSON.stringify(DPA_EN).matchAll(/clause (15\.\d+)/g)) assert.ok(ids.has(m[1]), m[1]);
});

test('the DPA is versioned with the Privacy Policy and accepted through the Terms', { skip: OPEN_BETA }, () => {
  assert.equal(DPA_VERSION, '2026-11-30');
  assert.match(DPA_EN.versionLabel, /Version 2026-11-30, effective November 30th, 2026/);
  assert.match(DPA_IT.versionLabel, /Versione 2026-11-30, in vigore dal 30 novembre 2026/);
  assert.match(LAST_UPDATED, /November 30th, 2026/);
  assert.match(TERMS_LAST_UPDATED, /November 27th, 2026/);
  assert.match(privacyPage, /id="dpa"/);
  assert.match(privacyPage, /<DpaDocument lang="en" \/>/);
  const flat = termsPage.replace(/\s+/g, ' ');
  assert.match(flat, /Data Processing Agreement\.<\/strong>/);
  assert.match(flat, /href="\/legal\/privacy#dpa"/);
  assert.match(flat, /you accept it when you accept them, with no separate step/);
});

test('the sub-processor rows for transcription match the vendor table in both languages', () => {
  const row = (t: typeof DPA_EN, name: string) => t.subprocessors.find((r) => r.name.startsWith(name))!.activity;
  assert.match(row(DPA_EN, 'Fish Audio'), /Speech synthesis.*and transcription.*language hint when one is set.*voice-over line, whole/);
  assert.match(row(DPA_IT, 'Fish Audio'), /Sintesi vocale.*e trascrizione.*quando impostata.*battuta di voce fuori campo generata, intera/);
  for (const [t, re] of [[DPA_EN, /transcription.*Azure OpenAI.*with its file name/], [DPA_IT, /trascrizione.*Azure OpenAI.*nome di file/]] as const) {
    assert.match(row(t, 'OpenAI'), re);
  }
  assert.match(row(DPA_EN, 'fal.ai'), /transcription.*ElevenLabs' speech-to-text model.*language hint when one is set.*voice-over line, whole/);
  assert.match(row(DPA_IT, 'fal.ai'), /trascrizione.*modello di riconoscimento vocale di ElevenLabs.*quando impostata.*battuta di voce fuori campo generata, intera/);
});
