import { defineConfig, devices } from '@playwright/test';

/**
 * REAL end-to-end tests: the running AI-REAP frontend (http://localhost:5173), the real API
 * (http://localhost:5299) and the real database. Nothing is mocked.
 *
 * Safety rules (see tests/support/realGuard.ts):
 *  - only POST /api/auth/login (once) and GET requests reach the API; every other write is aborted
 *    and the browser context is closed at once, so the test cannot continue;
 *  - requests to any other host are aborted;
 *  - Chromium only, one worker, no retries, and the run stops at the first failure.
 *
 * Credentials come from E2E_EMAIL and E2E_PASSWORD: from the environment, or from a gitignored
 * e2e-tests/.env file if one exists. They are never logged; traces, video and screenshots stay off.
 *
 * Run: npm run test:real   (the mocked suites keep using playwright.config.ts)
 */
try {
  process.loadEnvFile('.env');
} catch {
  // No .env file: the variables must already be set in the environment.
}

export default defineConfig({
  testDir: './tests',
  testMatch: '**/*.real.spec.ts',
  fullyParallel: false,
  workers: 1,
  retries: 0,
  maxFailures: 1,
  forbidOnly: true,
  timeout: 90_000,
  expect: { timeout: 15_000 },
  outputDir: './test-results-real',
  reporter: [['list'], ['html', { open: 'never', outputFolder: 'playwright-report-real' }]],
  use: {
    baseURL: 'http://localhost:5173',
    // The test types a real password: never record traces, videos or screenshots.
    trace: 'off',
    video: 'off',
    screenshot: 'off',
    // A service worker could send requests the guard does not see.
    serviceWorkers: 'block',
  },
  projects: [{ name: 'chromium-real', use: { ...devices['Desktop Chrome'] } }],
});
