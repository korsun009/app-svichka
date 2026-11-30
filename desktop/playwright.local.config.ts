import { defineConfig } from '@playwright/test'

export default defineConfig({
  testDir: './tests/e2e',
  testMatch: '**/*.local.spec.ts',
  outputDir: './test-results/e2e',
  globalSetup: './tests/e2e/local-setup.ts',
  timeout: 90_000,
  forbidOnly: true,
  retries: 0,
  workers: 1,
  reporter: process.argv.includes('--list') ? 'list' : [['list'], ['./tests/e2e/required-tests-reporter.ts']],
  use: {
    trace: 'retain-on-failure'
  }
})
