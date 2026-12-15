import type { Page } from '@playwright/test';
import { test, expect, LOGIN_PATH, API_ORIGIN } from '../support/apiGuard';

/**
 * Phase 1: mocked login tests (inspection report cases 1-11).
 * No real credentials, no real backend calls: see ../support/apiGuard.ts.
 * The values below are fixed placeholders, not an account's details.
 */

// Password entry happens in these tests: never record traces, videos or screenshots.
test.use({ trace: 'off', video: 'off', screenshot: 'off' });

const MOCK_EMAIL = 'e2e.mock.user@example.invalid';
const MOCK_PASSWORD = 'placeholder-not-a-real-password';
const MOCK_TOKEN = 'mock-token-not-a-real-jwt';
const STORAGE_KEY = 'aireap.auth';

const MOCK_AUTH_RESPONSE = {
  token: MOCK_TOKEN,
  userId: '00000000-0000-0000-0000-00000000e2e0',
  email: MOCK_EMAIL,
  displayName: 'Mockuser E2E',
  roles: ['BusinessAnalyst'],
};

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

test.describe('Login page (mocked API)', () => {
  test('1. shows heading, fields, ticked Remember me and submit button', async ({ page }) => {
    await openLogin(page);
    const f = loginForm(page);
    await expect(f.email).toBeVisible();
    await expect(f.email).toHaveAttribute('type', 'email');
    await expect(f.password).toBeVisible();
    await expect(f.password).toHaveAttribute('type', 'password');
    await expect(f.rememberMe).toBeChecked();
    await expect(f.submit).toBeEnabled();
    await expect(page.getByRole('link', { name: 'Sign up' })).toBeVisible();
  });

  test('2. empty submit shows required errors and sends no request', async ({ page, apiGuard }) => {
    await openLogin(page);
    const f = loginForm(page);
    await f.submit.click();
    await expect(page.getByText('Email is required.')).toBeVisible();
    await expect(page.getByText('Password is required.')).toBeVisible();
    await expect(f.email).toHaveAttribute('aria-invalid', 'true');
    await expect(f.password).toHaveAttribute('aria-invalid', 'true');
    expect(apiGuard.loginRequests()).toBe(0);
    await expect(page).toHaveURL(/\/login$/);
  });

  test('3. invalid email format shows validation error', async ({ page, apiGuard }) => {
    await openLogin(page);
    const f = loginForm(page);
    await f.email.fill('not-an-email');
    await f.password.fill(MOCK_PASSWORD);
    await f.submit.click();
    await expect(page.getByText('Enter a valid email address.')).toBeVisible();
    await expect(page.getByText('Password is required.')).toHaveCount(0);
    expect(apiGuard.loginRequests()).toBe(0);
  });

  test('4. typing in a field clears that field error', async ({ page }) => {
    await openLogin(page);
    const f = loginForm(page);
    await f.submit.click();
    await expect(page.getByText('Email is required.')).toBeVisible();
    await expect(page.getByText('Password is required.')).toBeVisible();

    await f.email.fill('a');
    await expect(page.getByText('Email is required.')).toHaveCount(0);
    await expect(page.getByText('Password is required.')).toBeVisible();

    await f.password.fill('x');
    await expect(page.getByText('Password is required.')).toHaveCount(0);
  });

  test('5. show/hide password toggles the input type', async ({ page }) => {
    await openLogin(page);
    const f = loginForm(page);
    await f.password.fill(MOCK_PASSWORD);
    await expect(f.password).toHaveAttribute('type', 'password');
    await f.showPassword.click();
    await expect(f.password).toHaveAttribute('type', 'text');
    await f.hidePassword.click();
    await expect(f.password).toHaveAttribute('type', 'password');
  });

  test('6. signed-out visits to protected routes redirect to /login', async ({ page }) => {
    for (const path of ['/dashboard', '/projects', '/projects/x/analysis', '/admin/users', '/no-such-page']) {
      await page.goto(path);
      await expect(page, `visiting ${path}`).toHaveURL(/\/login$/);
      await expect(loginForm(page).heading).toBeVisible();
    }
  });

  test('7. 401 shows "Invalid email or password." and stays on /login', async ({ page, apiGuard }) => {
    apiGuard.setLoginResponse({ status: 401, body: 'Invalid email or password.' });
    await openLogin(page);
    const f = loginForm(page);
    await f.email.fill(MOCK_EMAIL);
    await f.password.fill(MOCK_PASSWORD);
    await f.submit.click();
    await expect(f.serverError).toHaveText('Invalid email or password.');
    await expect(page).toHaveURL(/\/login$/);
    expect(apiGuard.loginRequests()).toBe(1);
    expect(await readStoredSession(page)).toEqual({ local: null, session: null });
  });

  test('8. 429 shows the too-many-attempts message', async ({ page, apiGuard }) => {
    const message = 'Too many failed sign-in attempts for this account. Try again in 15 minutes.';
    apiGuard.setLoginResponse({ status: 429, body: message, headers: { 'retry-after': '900' } });
    await openLogin(page);
    const f = loginForm(page);
    await f.email.fill(MOCK_EMAIL);
    await f.password.fill(MOCK_PASSWORD);
    await f.submit.click();
    await expect(f.serverError).toHaveText(message);
    await expect(page).toHaveURL(/\/login$/);
  });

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

  test('10. while the request is pending the button reads "Signing in…" and is disabled', async ({ page, apiGuard }) => {
    let release!: () => void;
    const gate = new Promise<void>((resolve) => (release = resolve));
    apiGuard.setLoginResponse({ status: 401, body: 'Invalid email or password.', gate });
    await openLogin(page);
    const f = loginForm(page);
    await f.email.fill(MOCK_EMAIL);
    await f.password.fill(MOCK_PASSWORD);
    await f.submit.click();

    await expect(f.submitting).toBeVisible();
    await expect(f.submitting).toBeDisabled();

    release();
    await expect(f.serverError).toHaveText('Invalid email or password.');
    await expect(f.submit).toBeEnabled();
  });

  test.describe('11. successful mocked login', () => {
    for (const remember of [true, false]) {
      test(`Remember me ${remember ? 'ticked → localStorage' : 'unticked → sessionStorage'}, lands on /dashboard`, async ({ page, apiGuard }) => {
        apiGuard.setLoginResponse({ status: 200, body: MOCK_AUTH_RESPONSE });
        const loginRequest = page.waitForRequest((r) => r.url() === `${API_ORIGIN}${LOGIN_PATH}` && r.method() === 'POST');

        await openLogin(page);
        const f = loginForm(page);
        await f.email.fill(MOCK_EMAIL);
        await f.password.fill(MOCK_PASSWORD);
        if (!remember) await f.rememberMe.uncheck();
        await f.submit.click();

        // The request carries the typed credentials as JSON. Compared in place, never printed.
        const sent = (await loginRequest).postDataJSON() as { email?: string; password?: string };
        expect(sent.email === MOCK_EMAIL && sent.password === MOCK_PASSWORD, 'login body carries the typed email and password').toBe(true);

        await expect(page).toHaveURL(/\/dashboard$/);
        await expect(page.getByRole('heading', { name: /^Good (morning|afternoon|evening), Mockuser$/ })).toBeVisible();
        await expect(page.getByText('BusinessAnalyst', { exact: true }).first()).toBeVisible();

        const stored = await readStoredSession(page);
        const expected = { email: MOCK_EMAIL, roles: ['BusinessAnalyst'], tokenMatchesMock: true };
        if (remember) {
          expect(stored).toEqual({ local: expected, session: null });
        } else {
          expect(stored).toEqual({ local: null, session: expected });
        }
        expect(apiGuard.loginRequests()).toBe(1);
      });
    }
  });
});
