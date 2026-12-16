import { defineConfig, devices } from '@playwright/test';

/**
 * `reelbolt auth login` end to end against an isolated stack started with PUBLIC_API_ENABLED=true.
 * See "CLI sign-in" in README.md.
 */
export default defineConfig({
  testDir: './cli-login',
  testMatch: /\.spec\.ts$/,
  fullyParallel: false,
  workers: 1,
  retries: 0,
  timeout: 120_000,
  reporter: 'list',
  use: { ...devices['Desktop Chrome'], baseURL: process.env.BASE_URL, trace: 'off' },
});
