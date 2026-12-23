import type { Page } from '@playwright/test';
import { test, expect } from '../support/apiGuard';

/**
 * Mocked login tests that have NO real equivalent yet. Cases 1-8, 10 and 11 now run for real in
 * tests/real/login.real.spec.ts (npm run test:real).
 *
 * Kept here:
 *  - 9. a 403 for a deactivated account. A real 403 needs an account that an administrator has
 *    deactivated (a database write), so it waits for an isolated test database.
 * No real credentials, no real backend calls: see ../support/apiGuard.ts.
 * The values below are fixed placeholders, not an account's details.
 */

// Password entry happens in these tests: never record traces, videos or screenshots.
test.use({ trace: 'off', video: 'off', screenshot: 'off' });

const MOCK_EMAIL = 'e2e.mock.user@example.invalid';
const MOCK_PASSWORD = 'placeholder-not-a-real-password';
const MOCK_TOKEN = 'mock-token-not-a-real-jwt';
const STORAGE_KEY = 'aireap.auth';


function loginForm(page: Page) {
  return {
    heading: page.getByRole('heading', { name: 'Sign in to your account' }),
    email: page.getByLabel('Email address'),
    password: page.getByLabel('Password', { exact: true }),
    showPassword: page.getByRole('button', { name: 'Show password' }),
    hidePassword: page.getByRole('button', { name: 'Hide password' }),
    rememberMe: page.getByLabel('Remember me'),
    submit: page.getByRole('button', { name: 'Sign in to Dashboard' }),
    submitting: page.getByRole('button', { name: 'Signing in…' }),
    serverError: page.locator('.alert.alert-danger'),
  };
}

/** Which storage holds the session, and its non-secret fields. The token is compared, never returned. */
async function readStoredSession(page: Page) {
  return page.evaluate(
    ({ key, expectedToken }) => {
      const parse = (raw: string | null) => {
        if (!raw) return null;
        const s = JSON.parse(raw);
        return { email: s.email, roles: s.roles, tokenMatchesMock: s.token === expectedToken };
      };
      return { local: parse(localStorage.getItem(key)), session: parse(sessionStorage.getItem(key)) };
    },
    { key: STORAGE_KEY, expectedToken: MOCK_TOKEN },
  );
}

async function openLogin(page: Page) {
  await page.goto('/login');
  await expect(loginForm(page).heading).toBeVisible();
}

test.describe('Login page (mocked API): no real equivalent yet', () => {
  test('9. 403 shows the deactivated-account message', async ({ page, apiGuard }) => {
    const message = 'This account has been deactivated. Contact an administrator.';
    apiGuard.setLoginResponse({ status: 403, body: message });
    await openLogin(page);
    const f = loginForm(page);
    await f.email.fill(MOCK_EMAIL);
    await f.password.fill(MOCK_PASSWORD);
    await f.submit.click();
    await expect(f.serverError).toHaveText(message);
    await expect(page).toHaveURL(/\/login$/);
    expect(await readStoredSession(page)).toEqual({ local: null, session: null });
  });
});
