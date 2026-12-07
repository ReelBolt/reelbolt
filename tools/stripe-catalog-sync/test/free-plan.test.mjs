import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { buildDesired } from '../lib/catalog.mjs';
import { REAL_CATALOG } from './helpers.mjs';

test('the non-purchasable free plan is skipped and never gets a provider price', async () => {
  const catalog = JSON.parse(await readFile(REAL_CATALOG, 'utf8'));
  assert.ok(catalog.plans.some((plan) => plan.id === 'open-beta' && plan.kind === 'free'));

  const desired = buildDesired(catalog);

  assert.ok(!desired.plans.some((plan) => plan.planId === 'open-beta'));
  assert.ok(desired.skippedPlans.some((plan) => plan.planId === 'open-beta'));
});
