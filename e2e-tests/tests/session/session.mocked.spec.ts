import type { Page, BrowserContext } from '@playwright/test';
import { test, expect } from '../support/apiGuard';

/**
 * Mocked session tests that have NO real equivalent yet. All other session and protected-route cases now
 * run for real in tests/real/session.real.spec.ts (npm run test:real).
 *
 * Kept here:
 *  - S8b "Waiting for a role": needs a real account with no role, i.e. a new registration (isolated DB).
 *  - S9b a 403 does not sign out: no GET the UI makes returns a real 403 to the E2E account.
 *  - S10b a different user signs in in another tab: needs a second real account.
 *
 * Originally Phase 3: session management and protected routes, against the app's real auth code
 * (web/src/auth/AuthContext.tsx, api/client.ts, components/ProtectedRoute.tsx) with every API call
 * answered by the guard. What the app does, and what these tests rely on:
 *  - The session is JSON under "aireap.auth": localStorage ("Remember me") or sessionStorage (not);
 *    on load sessionStorage wins. A session not shaped like the one the app saves (invalid JSON, no
 *    token, roles not a list of strings, a non-string name/email/id) is cleared from both storages.
 *  - The token is never decoded client-side: expiry/invalidity is only learnt from a 401 on an API
 *    call that carried it, which clears both storages and signs the tab out.
 *  - Other tabs follow localStorage via the "storage" event (sign-out; a different user reloads the tab).
 * All values are fixed placeholders. Tokens are compared in place, never printed.
 */

test.use({ trace: 'off', video: 'off', screenshot: 'off' });

const STORAGE_KEY = 'aireap.auth';
const MOCK_PASSWORD = 'placeholder-not-a-real-password';

interface MockUser {
  token: string;
  userId: string;
  email: string;
  displayName: string;
  roles: string[];
}

const ALPHA: MockUser = {
  token: 'mock-token-alpha-not-a-real-jwt',
  userId: '00000000-0000-0000-0000-0000000a1f0a',
  email: 'e2e.alpha@example.invalid',
  displayName: 'Alpha Mock',
  roles: ['BusinessAnalyst'],
};
const BRAVO: MockUser = {
  token: 'mock-token-bravo-not-a-real-jwt',
  userId: '00000000-0000-0000-0000-0000000b7a40',
  email: 'e2e.bravo@example.invalid',
  displayName: 'Bravo Mock',
  roles: ['Reviewer'],
};

const greetingFor = (page: Page, user: MockUser) =>
  page.getByRole('heading', { name: new RegExp(`^Good (morning|afternoon|evening), ${user.displayName.split(' ')[0]}$`) });

/** Sign in through the real login form; the guard answers the request with this user. */
async function loginViaUi(page: Page, guard: { setLoginResponse: (m: { status: number; body: unknown }) => void }, user: MockUser, remember = true) {
  guard.setLoginResponse({ status: 200, body: user });
  await page.goto('/login');
  await page.getByLabel('Email address').fill(user.email);
  await page.getByLabel('Password', { exact: true }).fill(MOCK_PASSWORD);
  if (!remember) await page.getByLabel('Remember me').uncheck();
  await page.getByRole('button', { name: 'Sign in to Dashboard' }).click();
  await expect(page).toHaveURL(/\/dashboard$/);
  await expect(greetingFor(page, user)).toBeVisible();
}

/** Put a raw value in storage from the app's origin (on /login, which needs no session). */
async function seedRaw(page: Page, raw: string, area: 'local' | 'session' = 'local') {
  await page.goto('/login');
  await page.evaluate(({ key, raw, area }) => (area === 'local' ? localStorage : sessionStorage).setItem(key, raw), { key: STORAGE_KEY, raw, area });
}

/** Which storages hold a session, and for whom. Token compared against the known mock tokens only. */
async function storedSession(page: Page) {
  return page.evaluate(
    ({ key, tokens }) => {
      const read = (raw: string | null) => {
        if (raw === null) return null;
        try {
          const s = JSON.parse(raw);
          return { email: s?.email ?? null, tokenIs: (Object.entries(tokens).find(([, t]) => t === s?.token) ?? ['other'])[0] };
        } catch {
          return { email: null, tokenIs: 'unparsable' };
        }
      };
      return { local: read(localStorage.getItem(key)), session: read(sessionStorage.getItem(key)) };
    },
    { key: STORAGE_KEY, tokens: { alpha: ALPHA.token, bravo: BRAVO.token } },
  );
}

function collectPageErrors(page: Page) {
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(e.message));
  return errors;
}

async function newTab(context: BrowserContext) {
  return context.newPage();
}

test.describe('Session (mocked API): no real equivalent yet', () => {
  test('S8b. a valid session with no roles yet still shows "Waiting for a role" and keeps the session', async ({ page }) => {
    const errors = collectPageErrors(page);
    const noRole = { ...ALPHA, roles: [] };
    for (const area of ['local', 'session'] as const) {
      await page.evaluate(() => {
        localStorage.clear();
        sessionStorage.clear();
      }).catch(() => undefined);
      await seedRaw(page, JSON.stringify(noRole), area);
      await page.goto('/dashboard');
      await expect(page, `${area}Storage`).toHaveURL(/\/dashboard$/);
      await expect(page.getByRole('heading', { name: 'Waiting for a role' })).toBeVisible();
      const kept = { email: ALPHA.email, tokenIs: 'alpha' };
      expect(await storedSession(page)).toEqual(area === 'local' ? { local: kept, session: null } : { local: null, session: kept });
    }
    await page.getByRole('button', { name: 'Sign out' }).first().click();
    await expect(page).toHaveURL(/\/login$/);
    expect(await storedSession(page)).toEqual({ local: null, session: null });
    expect(errors).toEqual([]);
  });

  test('S9b. a 403 does not sign the user out (only 401 does)', async ({ page, apiGuard }) => {
    apiGuard.setGetResponse('/api/projects', { status: 403, body: 'Forbidden' });
    await seedRaw(page, JSON.stringify(ALPHA));
    await page.goto('/dashboard');
    await expect(page.getByText('Unable to load the dashboard')).toBeVisible();
    await expect(page).toHaveURL(/\/dashboard$/);
    expect(await storedSession(page)).toEqual({ local: { email: ALPHA.email, tokenIs: 'alpha' }, session: null });
  });

  test('S10b. a different user signing in in one tab switches the other tab to that user', async ({ page, context, apiGuard }) => {
    await loginViaUi(page, apiGuard, ALPHA);
    const tabB = await newTab(context);
    await tabB.goto('/dashboard');
    await expect(greetingFor(tabB, ALPHA)).toBeVisible();

    // Tab A signs in as Bravo (the login page does not require signing out first).
    await loginViaUi(page, apiGuard, BRAVO);

    // Tab B reloads on the user change and now shows Bravo, never Alpha.
    await expect(greetingFor(tabB, BRAVO)).toBeVisible();
    await expect(greetingFor(tabB, ALPHA)).toHaveCount(0);
    expect(await storedSession(tabB)).toEqual({ local: { email: BRAVO.email, tokenIs: 'bravo' }, session: null });
  });
});
