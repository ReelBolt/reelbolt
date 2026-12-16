import { expect, request, test, type Page } from '@playwright/test';
import { execFileSync, spawn, spawnSync, type ChildProcess } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { randomBytes } from 'node:crypto';
import { loadStack, postToken, psql, sqlStr, Throwaways, user as stackUser } from '../fixtures/stack';

type User = { email: string; password: string };

const baseUrl = new URL(process.env.BASE_URL ?? 'http://invalid.invalid');
const stackDir = process.env.E2E_STACK_DIR ?? '';
const workDir = mkdtempSync(join(tmpdir(), 'reelbolt-cli-login-'));
const binary = join(workDir, 'reelbolt');

let env: NodeJS.ProcessEnv;
let login: ChildProcess | undefined;
let output = '';
const throwaways = new Throwaways('cli-login');

function seededUser(): User {
  return JSON.parse(readFileSync(join(stackDir, 'users.json'), 'utf8')).creator;
}

function cli(...args: string[]) {
  return spawnSync(binary, [...args, '--server', baseUrl.origin], { env, encoding: 'utf8', timeout: 30_000 });
}

function startLogin(flag: '--no-browser' | '--device') {
  output = '';
  login = spawn(binary, ['auth', 'login', flag, '--server', baseUrl.origin], { env, stdio: ['pipe', 'pipe', 'pipe'] });
  login.stdout!.on('data', (chunk) => (output += chunk));
  login.stderr!.on('data', (chunk) => (output += chunk));
}

async function printedUrl(path: string): Promise<URL> {
  const pattern = new RegExp(`https?://\\S+${path}\\?\\S+`);
  await expect.poll(() => output, { timeout: 20_000 }).toMatch(pattern);
  const printed = new URL(output.match(pattern)![0]);
  return new URL(printed.pathname + printed.search, baseUrl);
}

async function userWithoutTermsAcceptance(): Promise<User> {
  const api = await request.newContext({ baseURL: loadStack().baseUrl });
  const own = await request.newContext({ baseURL: loadStack().baseUrl });
  try {
    const admin = stackUser('admin');
    const adminSession = await postToken(api, admin.email, admin.password);
    expect(adminSession.status()).toBe(200);
    const email = `cli-login-noterms-${Date.now()}@e2e.test`;
    const created = await api.post('/api/v1/admin/users', {
      headers: { Authorization: `Bearer ${(await adminSession.json()).accessToken}` },
      data: { email, displayName: 'E2E cli-login noterms' },
    });
    expect(created.status(), await created.text()).toBeLessThan(300);
    const { temporaryPassword } = await created.json();
    const password = newPassword();
    const session = await postToken(own, email, temporaryPassword);
    expect(session.status()).toBe(200);
    const changed = await own.post('/api/v1/auth/change-password', {
      headers: { Authorization: `Bearer ${(await session.json()).accessToken}` },
      data: { currentPassword: temporaryPassword, newPassword: password },
    });
    expect(changed.status(), await changed.text()).toBeLessThan(300);
    return { email, password };
  } finally {
    await api.dispose();
    await own.dispose();
  }
}

function newPassword(): string {
  return `E2e-${randomBytes(9).toString('base64url')}-2b`;
}

async function expectHeldAtGate(page: Page, authorizeUrl: URL, gatePath: string) {
  await page.waitForURL((url) => url.pathname === gatePath && url.searchParams.has('next'));
  const response = await page.request.get(authorizeUrl.href, { maxRedirects: 0 });
  expect(response.status()).toBe(302);
  const location = new URL(response.headers().location, baseUrl);
  expect(location.pathname).toBe(gatePath);
  expect(location.searchParams.get('next')).toBe(authorizeUrl.pathname + authorizeUrl.search);
  expect(login!.exitCode).toBeNull();
  expect(cli('auth', 'status').status).not.toBe(0);
}

async function submitPassword(page: Page, user: User = seededUser()) {
  await page.waitForLoadState('networkidle');
  await page.locator('input[autocomplete="email"]').fill(user.email);
  await page.locator('input[autocomplete="current-password"]').fill(user.password);
  await page.locator('button[type="submit"]').click();
}

async function signInToDashboard(page: Page) {
  await page.goto('/app/login');
  await submitPassword(page);
  await page.waitForURL(/\/app\/dashboard/);
}

async function approveConsent(page: Page) {
  await expect(page.getByRole('button', { name: 'Approve' })).toBeVisible();
  expect(new URL(page.url()).pathname).toBe('/api/public/v1/oauth/authorize');
  await page.getByRole('button', { name: 'Approve' }).click();
  await page.waitForURL((url) => url.hostname === '127.0.0.1' && url.pathname === '/callback');
  await expect(page.locator('body')).toContainText('Signed in');
}

async function expectCliHoldsToken(email: string = seededUser().email) {
  await expect.poll(() => login!.exitCode, { timeout: 45_000 }).not.toBeNull();
  expect(login!.exitCode, output.replace(/https?:\/\/\S+/g, '<url>')).toBe(0);
  const status = cli('auth', 'status', '--json');
  expect(status.status, status.stderr).toBe(0);
  const { result } = JSON.parse(status.stdout);
  expect(result).toMatchObject({ identity: email });
  expect(result.scopes.length).toBeGreaterThan(0);
}

test.beforeAll(() => {
  expect(['localhost', '127.0.0.1'], 'BASE_URL must be an isolated stack on loopback').toContain(baseUrl.hostname);
  expect(stackDir, 'source e2e/.stack/<project>/env.sh first').not.toBe('');
  execFileSync('go', ['build', '-o', binary, './cmd/reelbolt'], { cwd: resolve(__dirname, '../../cli') });
});

test.beforeEach(() => {
  const home = mkdtempSync(join(workDir, 'home-'));
  env = {
    PATH: process.env.PATH,
    HOME: home,
    XDG_CONFIG_HOME: home,
    DBUS_SESSION_BUS_ADDRESS: `unix:path=${join(home, 'no-keyring')}`,
  };
});

test.afterEach(() => {
  login?.kill();
  login = undefined;
  cli('auth', 'logout');
});

test.afterAll(async () => {
  await throwaways.cleanup();
  rmSync(workDir, { recursive: true, force: true });
});

test('signed out: password sign-in, consent, callback, CLI holds a token', async ({ page }) => {
  startLogin('--no-browser');
  await page.goto((await printedUrl('/api/public/v1/oauth/authorize')).href);
  await page.waitForURL(/\/app\/login\?next=/);
  await submitPassword(page);
  await approveConsent(page);
  await expectCliHoldsToken();
});

test('already signed in: straight to consent, CLI holds a token', async ({ page }) => {
  await signInToDashboard(page);
  startLogin('--no-browser');
  const response = await page.goto((await printedUrl('/api/public/v1/oauth/authorize')).href);
  expect(response!.status()).toBe(200);
  expect(response!.request().redirectedFrom()).toBeNull();
  await approveConsent(page);
  await expectCliHoldsToken();
});

test('device flow, signed in: approve the code, CLI holds a token', async ({ page }) => {
  await signInToDashboard(page);
  startLogin('--device');
  await page.goto((await printedUrl('/api/public/v1/oauth/device')).href);
  expect(new URL(page.url()).pathname).toBe('/api/public/v1/oauth/device');
  const confirm = page.locator('input[name="confirm_code"]');
  if (!(await confirm.isVisible())) await page.getByRole('button', { name: 'Continue' }).click();
  await confirm.check();
  await page.getByRole('button', { name: 'Approve' }).click();
  await expectCliHoldsToken();
});

test('temporary password: held at change-password, no token until changed, then consent', async ({ page }) => {
  const user = await throwaways.create('must-change');
  psql(`UPDATE application_users SET must_change_password = true WHERE id = ${sqlStr(user.id)}`);
  startLogin('--no-browser');
  const authorizeUrl = await printedUrl('/api/public/v1/oauth/authorize');
  await page.goto(authorizeUrl.href);
  await page.waitForURL(/\/app\/login\?next=/);
  await submitPassword(page, user);
  await expectHeldAtGate(page, authorizeUrl, '/app/change-password');
  await page.waitForLoadState('networkidle');
  const replacement = newPassword();
  await page.locator('input[autocomplete="current-password"]').fill(user.password);
  await page.locator('input[autocomplete="new-password"]').nth(0).fill(replacement);
  await page.locator('input[autocomplete="new-password"]').nth(1).fill(replacement);
  await page.locator('button[type="submit"]').click();
  await approveConsent(page);
  await expectCliHoldsToken(user.email);
});

test('no current Terms acceptance: held at accept-terms, no token until accepted, then consent', async ({ page }) => {
  const user = await userWithoutTermsAcceptance();
  startLogin('--no-browser');
  const authorizeUrl = await printedUrl('/api/public/v1/oauth/authorize');
  await page.goto(authorizeUrl.href);
  await page.waitForURL(/\/app\/login\?next=/);
  await submitPassword(page, user);
  await expectHeldAtGate(page, authorizeUrl, '/app/accept-terms');
  await page.waitForLoadState('networkidle');
  await page.getByRole('checkbox').first().check();
  await page.locator('button[type="submit"]').click();
  await approveConsent(page);
  await expectCliHoldsToken(user.email);
});
