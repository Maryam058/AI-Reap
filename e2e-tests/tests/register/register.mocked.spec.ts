import type { Page } from '@playwright/test';
import { test, expect, API_ORIGIN, REGISTER_PATH } from '../support/apiGuard';

/**
 * Mocked registration tests that have NO real equivalent yet. R1-R9 (client-side validation, which sends
 * no sign-up) now run for real in tests/real/register.real.spec.ts (npm run test:real).
 *
 * Kept here, because each needs a real POST /api/auth/register:
 *  - R10 password-rule 400, R11 duplicate-email 400, R13 pending state: the request would reach the shared
 *    AIReapDb. Identity rejects these before inserting a user, but they need explicit approval first.
 *  - R12 network failure: cannot be produced for real without stopping the API.
 *  - R14 successful sign-up: creates a user, so it needs an isolated test database.
 * No account is ever created: POST /api/auth/register is answered by the guard from a mock (see
 * ../support/apiGuard.ts) and never reaches the backend. All values below are fixed placeholders.
 */

// Password entry happens in these tests: never record traces, videos or screenshots.
test.use({ trace: 'off', video: 'off', screenshot: 'off' });

const MOCK_NAME = 'Mockuser Register';
const MOCK_EMAIL = 'e2e.mock.register@example.invalid';
const MOCK_PASSWORD = 'Placeholder-Pass-1!';
const MOCK_TOKEN = 'mock-register-token-not-a-real-jwt';
const STORAGE_KEY = 'aireap.auth';

// Public sign-up never carries a role: the real API returns roles: [] (AuthController.Register).
const MOCK_REGISTER_RESPONSE = {
  token: MOCK_TOKEN,
  userId: '00000000-0000-0000-0000-00000000e2e1',
  email: MOCK_EMAIL,
  displayName: MOCK_NAME,
  roles: [],
};

function registerForm(page: Page) {
  const field = (label: string) => page.locator('.field').filter({ has: page.getByLabel(label, { exact: true }) });
  return {
    heading: page.getByRole('heading', { name: 'Create your account' }),
    fullName: page.getByLabel('Full name', { exact: true }),
    email: page.getByLabel('Work email', { exact: true }),
    password: page.getByLabel('Password', { exact: true }),
    confirm: page.getByLabel('Confirm password', { exact: true }),
    passwordToggle: field('Password').getByRole('button'),
    confirmToggle: field('Confirm password').getByRole('button'),
    submit: page.getByRole('button', { name: 'Create account' }),
    submitting: page.getByRole('button', { name: 'Creating account…' }),
    serverError: page.locator('.alert.alert-danger'),
    signInLink: page.getByRole('link', { name: 'Sign in' }),
  };
}

async function openRegister(page: Page) {
  await page.goto('/register');
  await expect(registerForm(page).heading).toBeVisible();
}

async function fillValidForm(page: Page) {
  const f = registerForm(page);
  await f.fullName.fill(MOCK_NAME);
  await f.email.fill(MOCK_EMAIL);
  await f.password.fill(MOCK_PASSWORD);
  await f.confirm.fill(MOCK_PASSWORD);
}

/** Which storage holds the session, and its non-secret fields. The token is compared, never returned. */
async function readStoredSession(page: Page) {
  return page.evaluate(
    ({ key, expectedToken }) => {
      const parse = (raw: string | null) => {
        if (!raw) return null;
        const s = JSON.parse(raw);
        return { email: s.email, displayName: s.displayName, roles: s.roles, tokenMatchesMock: s.token === expectedToken };
      };
      return { local: parse(localStorage.getItem(key)), session: parse(sessionStorage.getItem(key)) };
    },
    { key: STORAGE_KEY, expectedToken: MOCK_TOKEN },
  );
}

test.describe('Registration page (mocked API): no real equivalent yet', () => {
  test('R10. Identity password-rule rejection (400) is shown and nothing is stored', async ({ page, apiGuard }, testInfo) => {
    // The frontend only checks length; the API's Identity defaults also need upper, lower, digit and symbol.
    const messages = [
      'Passwords must have at least one non alphanumeric character.',
      'Passwords must have at least one uppercase (\'A\'-\'Z\').',
    ];
    apiGuard.setRegisterResponse({ status: 400, body: messages });
    await openRegister(page);
    await fillValidForm(page);
    await registerForm(page).submit.click();

    const alert = registerForm(page).serverError;
    for (const m of messages) await expect(alert).toContainText(m);
    await expect(page).toHaveURL(/\/register$/);
    expect(apiGuard.registerRequests()).toBe(1);
    expect(await readStoredSession(page)).toEqual({ local: null, session: null });
    testInfo.annotations.push({ type: 'observed alert text', description: (await alert.textContent()) ?? '' });
  });

  test('R11. duplicate email (400 from Identity) is shown and stays on /register', async ({ page, apiGuard }) => {
    const message = `Username '${MOCK_EMAIL}' is already taken.`;
    apiGuard.setRegisterResponse({ status: 400, body: [message] });
    await openRegister(page);
    await fillValidForm(page);
    await registerForm(page).submit.click();
    await expect(registerForm(page).serverError).toContainText(message);
    await expect(page).toHaveURL(/\/register$/);
  });

  test('R12. network failure shows the generic message', async ({ page, apiGuard }) => {
    apiGuard.setRegisterResponse({ status: 0, body: null, networkError: true });
    await openRegister(page);
    await fillValidForm(page);
    await registerForm(page).submit.click();
    await expect(registerForm(page).serverError).toHaveText('Registration failed. Please try again.');
    await expect(registerForm(page).submit).toBeEnabled();
  });

  test('R13. while the request is pending the button reads "Creating account…" and is disabled', async ({ page, apiGuard }) => {
    let release!: () => void;
    const gate = new Promise<void>((resolve) => (release = resolve));
    apiGuard.setRegisterResponse({ status: 400, body: ['Mock rejection.'], gate });
    await openRegister(page);
    await fillValidForm(page);
    await registerForm(page).submit.click();

    await expect(registerForm(page).submitting).toBeVisible();
    await expect(registerForm(page).submitting).toBeDisabled();

    release();
    await expect(registerForm(page).serverError).toContainText('Mock rejection.');
    await expect(registerForm(page).submit).toBeEnabled();
  });

  test('R14. mocked success: session saved, "Waiting for a role" shown, sign out returns to /login', async ({ page, apiGuard }) => {
    apiGuard.setRegisterResponse({ status: 200, body: MOCK_REGISTER_RESPONSE });
    const registerRequest = page.waitForRequest((r) => r.url() === `${API_ORIGIN}${REGISTER_PATH}` && r.method() === 'POST');

    await openRegister(page);
    await fillValidForm(page);
    await registerForm(page).submit.click();

    // Body carries exactly the three fields the API accepts, with the typed values. Compared in place, never printed.
    const sent = (await registerRequest).postDataJSON() as Record<string, unknown>;
    expect(Object.keys(sent).sort()).toEqual(['displayName', 'email', 'password']);
    expect(sent.displayName === MOCK_NAME && sent.email === MOCK_EMAIL && sent.password === MOCK_PASSWORD, 'register body carries the typed values').toBe(true);

    // A new account has no role, so the app shows the waiting card instead of the dashboard.
    await expect(page).toHaveURL(/\/dashboard$/);
    await expect(page.getByRole('heading', { name: 'Waiting for a role' })).toBeVisible();

    // Registration always "remembers": the session goes to localStorage.
    expect(await readStoredSession(page)).toEqual({
      local: { email: MOCK_EMAIL, displayName: MOCK_NAME, roles: [], tokenMatchesMock: true },
      session: null,
    });

    await page.getByRole('button', { name: 'Sign out' }).first().click();
    await expect(page).toHaveURL(/\/login$/);
    expect(await readStoredSession(page)).toEqual({ local: null, session: null });
    expect(apiGuard.registerRequests()).toBe(1);
  });
});
