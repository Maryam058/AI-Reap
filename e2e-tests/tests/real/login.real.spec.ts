import { test, expect } from '../support/realGuard';
import {
  loginForm,
  realCredentials,
  realLogin,
  submitLogin,
  storedSession,
  noAccountEmail,
  NO_ACCOUNT_PASSWORD,
  greetingFor,
  unexpectedApiWrites,
} from '../support/realAuth';

/**
 * REAL login tests (replace login.mocked.spec.ts cases 1-8, 10 and 11). The running frontend and the real
 * API answer every request; nothing is mocked.
 *
 * Database safety: a login only reads AspNetUsers (successful or not) and never writes: the API uses
 * CheckPasswordAsync, not Identity's lockout counter, and keeps its failed-login throttle in memory
 * (src/AiReap.Api/Auth/LoginThrottle.cs). Failed logins use unique addresses that have no account, so the
 * E2E account is never throttled. Any request other than GETs and the allowed login POSTs stops the test
 * (realGuard).
 *
 * Not converted (still in login.mocked.spec.ts): case 9, a 403 for a deactivated account. The only real way
 * to get one is an account deactivated by an administrator, which needs a database write.
 */

test.use({ trace: 'off', video: 'off', screenshot: 'off' });

async function openLogin(page: import('@playwright/test').Page) {
  await page.goto('/login');
  await expect(loginForm(page).heading).toBeVisible();
}

test.describe('Login page (real API)', () => {
  test.afterEach(async ({ realGuard }) => {
    expect(unexpectedApiWrites(realGuard.apiRequests), 'only GETs and login POSTs reached the API').toEqual([]);
  });

  test('1. shows heading, fields, ticked Remember me and submit button', async ({ page, realGuard }) => {
    await openLogin(page);
    const f = loginForm(page);
    await expect(f.email).toBeVisible();
    await expect(f.email).toHaveAttribute('type', 'email');
    await expect(f.password).toBeVisible();
    await expect(f.password).toHaveAttribute('type', 'password');
    await expect(f.rememberMe).toBeChecked();
    await expect(f.submit).toBeEnabled();
    await expect(page.getByRole('link', { name: 'Sign up' })).toBeVisible();
    expect(realGuard.apiRequests, 'the sign-in page calls no API').toEqual([]);
  });

  test('2. empty submit shows required errors and sends no request', async ({ page, realGuard }) => {
    await openLogin(page);
    const f = loginForm(page);
    await f.submit.click();
    await expect(page.getByText('Email is required.')).toBeVisible();
    await expect(page.getByText('Password is required.')).toBeVisible();
    await expect(f.email).toHaveAttribute('aria-invalid', 'true');
    await expect(f.password).toHaveAttribute('aria-invalid', 'true');
    expect(realGuard.loginRequests()).toBe(0);
    await expect(page).toHaveURL(/\/login$/);
  });

  test('3. invalid email format shows validation error and sends no request', async ({ page, realGuard }) => {
    await openLogin(page);
    const f = loginForm(page);
    await f.email.fill('not-an-email');
    await f.password.fill(NO_ACCOUNT_PASSWORD);
    await f.submit.click();
    await expect(page.getByText('Enter a valid email address.')).toBeVisible();
    await expect(page.getByText('Password is required.')).toHaveCount(0);
    expect(realGuard.loginRequests()).toBe(0);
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
    await f.password.fill(NO_ACCOUNT_PASSWORD);
    await expect(f.password).toHaveAttribute('type', 'password');
    await page.getByRole('button', { name: 'Show password' }).click();
    await expect(f.password).toHaveAttribute('type', 'text');
    await page.getByRole('button', { name: 'Hide password' }).click();
    await expect(f.password).toHaveAttribute('type', 'password');
  });

  test('6. signed-out visits to protected routes redirect to /login without calling the API', async ({ page, realGuard }) => {
    for (const path of ['/dashboard', '/projects', '/projects/x/analysis', '/admin/users', '/no-such-page']) {
      await page.goto(path);
      await expect(page, `visiting ${path}`).toHaveURL(/\/login$/);
      await expect(loginForm(page).heading).toBeVisible();
    }
    expect(realGuard.apiRequests, 'no API request while signed out').toEqual([]);
  });

  test('7. real 401: unknown account shows "Invalid email or password." and stores nothing', async ({ page, realGuard }) => {
    await openLogin(page);
    const { status, text } = await submitLogin(page, noAccountEmail('t7'), NO_ACCOUNT_PASSWORD, true);
    expect(status, 'the real API refuses an unknown account').toBe(401);
    expect(text).toBe('Invalid email or password.');
    await expect(loginForm(page).serverError).toHaveText('Invalid email or password.');
    await expect(page).toHaveURL(/\/login$/);
    expect(realGuard.loginRequests()).toBe(1);
    expect(await storedSession(page)).toEqual({ local: null, session: null });
  });

  test('7b. real 401: the E2E account with a wrong password gets the same message', async ({ page, realGuard }) => {
    // One failure for the E2E account from this address. A success in a later test clears it (RecordSuccess),
    // and the per-address limit is 5, so this cannot throttle the account.
    const { email } = realCredentials();
    await openLogin(page);
    const { status } = await submitLogin(page, email, NO_ACCOUNT_PASSWORD, true);
    expect(status, 'the real API refuses a wrong password').toBe(401);
    await expect(loginForm(page).serverError).toHaveText('Invalid email or password.');
    expect(await storedSession(page)).toEqual({ local: null, session: null });
    expect(realGuard.loginRequests()).toBe(1);
  });

  test('8. real 429: after 5 failures for one address the API throttles it and the page says so', async ({ page, realGuard }) => {
    // Six attempts for one address with no account. The throttle is in memory only (nothing is written).
    realGuard.allowLogins(6);
    const email = noAccountEmail('t8');
    await openLogin(page);
    for (let i = 1; i <= 5; i++) {
      const { status } = await submitLogin(page, email, NO_ACCOUNT_PASSWORD, true);
      expect(status, `failure ${i} is a 401`).toBe(401);
      await expect(loginForm(page).serverError).toHaveText('Invalid email or password.');
    }
    const { status, text } = await submitLogin(page, email, NO_ACCOUNT_PASSWORD, true);
    expect(status, 'the 6th attempt is throttled').toBe(429);
    expect(text).toMatch(/^Too many failed sign-in attempts for this account\. Try again in \d+ minutes?\.$/);
    await expect(loginForm(page).serverError).toHaveText(text);
    await expect(page).toHaveURL(/\/login$/);
    expect(realGuard.loginRequests()).toBe(6);
  });

  test('10. while the real request is pending the button reads "Signing in…" and is disabled', async ({ page, realGuard }) => {
    // The request is held 1.5 s before it is sent on; the answer is the real API's 401.
    realGuard.delayLogins(1_500);
    await openLogin(page);
    const f = loginForm(page);
    await f.email.fill(noAccountEmail('t10'));
    await f.password.fill(NO_ACCOUNT_PASSWORD);
    await f.submit.click();
    await expect(f.submitting).toBeVisible();
    await expect(f.submitting).toBeDisabled();
    await expect(f.serverError).toHaveText('Invalid email or password.');
    await expect(f.submit).toBeEnabled();
  });

  test.describe('11. successful real login', () => {
    for (const remember of [true, false]) {
      test(`Remember me ${remember ? 'ticked → localStorage' : 'unticked → sessionStorage'}, lands on /dashboard`, async ({ page, realGuard }) => {
        const loginRequest = page.waitForRequest((r) => r.url().endsWith('/api/auth/login') && r.method() === 'POST');
        await openLogin(page);
        const auth = await realLogin(page, remember);

        // The request carried the typed credentials as JSON. Compared in place, never printed.
        const { email, password } = realCredentials();
        const sent = (await loginRequest).postDataJSON() as { email?: string; password?: string };
        expect(sent.email === email && sent.password === password, 'login body carries the typed email and password').toBe(true);

        expect(auth.email.toLowerCase()).toBe(email.toLowerCase());
        await expect(greetingFor(page, auth)).toBeVisible();
        await expect(page.getByText('Reviewer', { exact: true }).first()).toBeVisible();

        const stored = await storedSession(page, auth.token);
        const expected = { email: auth.email, tokenIsReal: true };
        expect(stored).toEqual(remember ? { local: expected, session: null } : { local: null, session: expected });
        expect(realGuard.loginRequests()).toBe(1);
      });
    }
  });
});
