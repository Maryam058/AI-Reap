import type { Page, BrowserContext } from '@playwright/test';
import { test, expect, API_ORIGIN } from '../support/apiGuard';

/**
 * Phase 3: session management and protected routes, against the app's real auth code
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

/** Every protected route in web/src/App.tsx (project routes with a placeholder id). */
const PROTECTED_ROUTES = [
  '/dashboard',
  '/projects',
  '/projects/new',
  '/projects/p-mock',
  '/projects/p-mock/edit',
  '/projects/p-mock/gathering',
  '/projects/p-mock/analysis',
  '/projects/p-mock/validation',
  '/projects/p-mock/design',
  '/projects/p-mock/development',
  '/projects/p-mock/testing',
  '/projects/p-mock/traceability',
  '/projects/p-mock/copilot',
  '/projects/p-mock/review',
  '/admin/users',
  '/admin/roles',
  '/admin/audit',
  '/admin/ai-usage',
  '/settings',
];

const greetingFor = (page: Page, user: MockUser) =>
  page.getByRole('heading', { name: new RegExp(`^Good (morning|afternoon|evening), ${user.displayName.split(' ')[0]}$`) });
const loginHeading = (page: Page) => page.getByRole('heading', { name: 'Sign in to your account' });
const anyGreeting = (page: Page) => page.getByRole('heading', { name: /^Good (morning|afternoon|evening), / });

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

test.describe('Session and protected routes (mocked API)', () => {
  // 1 ────────────────────────────────────────────────────────────────────────────────
  test('S1. signed out: every protected route redirects to /login and no data is requested', async ({ page, apiGuard }) => {
    for (const path of PROTECTED_ROUTES) {
      await page.goto(path);
      await expect(page, `visiting ${path}`).toHaveURL(/\/login$/);
      await expect(loginHeading(page)).toBeVisible();
    }
    expect(apiGuard.answeredGets, 'no API GET while signed out').toEqual([]);
  });

  test('S1b. signed in without the Administrator role: admin routes redirect to /projects', async ({ page, apiGuard }) => {
    await loginViaUi(page, apiGuard, ALPHA);
    for (const path of ['/admin/users', '/admin/roles', '/admin/audit', '/admin/ai-usage', '/settings']) {
      await page.goto(path);
      await expect(page, `visiting ${path}`).toHaveURL(/\/projects$/);
    }
  });

  // 2 ────────────────────────────────────────────────────────────────────────────────
  test('S2. mocked login stores exactly the session fields and later API calls carry the token', async ({ page, apiGuard }) => {
    await loginViaUi(page, apiGuard, ALPHA);

    const shape = await page.evaluate((key) => {
      const s = JSON.parse(localStorage.getItem(key) ?? '{}');
      return { keys: Object.keys(s).sort(), userId: s.userId, email: s.email, displayName: s.displayName, roles: s.roles };
    }, STORAGE_KEY);
    expect(shape).toEqual({
      keys: ['displayName', 'email', 'roles', 'token', 'userId'],
      userId: ALPHA.userId,
      email: ALPHA.email,
      displayName: ALPHA.displayName,
      roles: ALPHA.roles,
    });
    expect(await storedSession(page)).toEqual({ local: { email: ALPHA.email, tokenIs: 'alpha' }, session: null });

    // A fresh data load sends the stored token as a Bearer header. Compared in place.
    const projectsRequest = page.waitForRequest((r) => r.url() === `${API_ORIGIN}/api/projects` && r.method() === 'GET');
    await page.goto('/dashboard');
    const auth = (await projectsRequest).headers()['authorization'];
    expect(auth === `Bearer ${ALPHA.token}`, 'GET /api/projects carries the session token').toBe(true);
  });

  // 3 ────────────────────────────────────────────────────────────────────────────────
  test('S3. refreshing a protected page keeps a "Remember me" (localStorage) session', async ({ page, apiGuard }) => {
    await loginViaUi(page, apiGuard, ALPHA);
    await page.reload();
    await expect(page).toHaveURL(/\/dashboard$/);
    await expect(greetingFor(page, ALPHA)).toBeVisible();

    await page.goto('/projects');
    await page.reload();
    await expect(page).toHaveURL(/\/projects$/);
    expect(await storedSession(page)).toEqual({ local: { email: ALPHA.email, tokenIs: 'alpha' }, session: null });
  });

  test('S3b. refreshing keeps an unticked "Remember me" (sessionStorage) session in the same tab', async ({ page, apiGuard }) => {
    await loginViaUi(page, apiGuard, ALPHA, false);
    await page.reload();
    await expect(page).toHaveURL(/\/dashboard$/);
    await expect(greetingFor(page, ALPHA)).toBeVisible();
    expect(await storedSession(page)).toEqual({ local: null, session: { email: ALPHA.email, tokenIs: 'alpha' } });
  });

  test('S3c. an unticked "Remember me" session is not shared with a new tab', async ({ page, context, apiGuard }) => {
    await loginViaUi(page, apiGuard, ALPHA, false);
    const other = await newTab(context);
    await other.goto('/dashboard');
    await expect(other).toHaveURL(/\/login$/);
    await expect(greetingFor(page, ALPHA)).toBeVisible();
  });

  // 4 + 5 ────────────────────────────────────────────────────────────────────────────
  for (const remember of [true, false]) {
    test(`S4. Sign out clears the stored session (${remember ? 'localStorage' : 'sessionStorage'}) and protected routes then redirect`, async ({ page, apiGuard }) => {
      await loginViaUi(page, apiGuard, ALPHA, remember);
      await page.getByRole('button', { name: 'Sign out' }).click();
      await expect(page).toHaveURL(/\/login$/);
      expect(await storedSession(page)).toEqual({ local: null, session: null });

      const before = apiGuard.answeredGets.length;
      for (const path of ['/dashboard', '/projects', '/projects/p-mock/analysis', '/admin/users']) {
        await page.goto(path);
        await expect(page, `visiting ${path} after sign-out`).toHaveURL(/\/login$/);
      }
      expect(apiGuard.answeredGets.slice(before), 'no API GET after sign-out').toEqual([]);
    });
  }

  // 6 ────────────────────────────────────────────────────────────────────────────────
  /** Nothing from the signed-in shell or its pages is on screen. */
  async function expectNoProtectedContent(page: Page) {
    await expect(anyGreeting(page)).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Sign out' })).toHaveCount(0);
    await expect(page.getByRole('link', { name: 'Skip to content' })).toHaveCount(0);
    await expect(page.getByText(ALPHA.displayName)).toHaveCount(0);
  }

  /**
   * Back after sign-out must always land on /login with the sign-in page shown, nothing protected on
   * screen and the session still cleared. Staying on the protected URL with a blank page (the former
   * ProtectedRoute redirect race, fixed in ProtectedRoute.tsx) fails the test.
   */
  async function expectBackIsSafe(page: Page, step: string) {
    await expect(page, `${step}: Back after sign-out must redirect to /login, not stay on a blank protected page`).toHaveURL(/\/login$/);
    await expectNoProtectedContent(page);
    await expect(loginHeading(page)).toBeVisible();
    expect(await storedSession(page)).toEqual({ local: null, session: null });
  }

  test('S6. Back after sign-out (in-app navigation) never shows protected content', async ({ page, apiGuard }) => {
    await loginViaUi(page, apiGuard, ALPHA);
    await page.getByRole('link', { name: 'Projects', exact: true }).first().click();
    await expect(page).toHaveURL(/\/projects$/);
    await page.getByRole('button', { name: 'Sign out' }).click();
    await expect(page).toHaveURL(/\/login$/);

    const before = apiGuard.answeredGets.length;
    for (let i = 1; i <= 3; i++) {
      await page.goBack();
      await expectBackIsSafe(page, `Back #${i}`);
    }
    expect(apiGuard.answeredGets.slice(before), 'no API GET while going back').toEqual([]);
  });

  test('S6b. Back after sign-out (page opened by full load) never shows protected content', async ({ page, apiGuard }) => {
    await loginViaUi(page, apiGuard, ALPHA);
    await page.goto('/projects');
    await page.getByRole('button', { name: 'Sign out' }).click();
    await expect(page).toHaveURL(/\/login$/);

    const before = apiGuard.answeredGets.length;
    await page.goBack();
    await expectBackIsSafe(page, 'Back #1');
    expect(apiGuard.answeredGets.slice(before), 'no API GET while going back').toEqual([]);
  });

  // 7 ────────────────────────────────────────────────────────────────────────────────
  test('S7. a stored session without a usable token is treated as signed out', async ({ page }) => {
    const errors = collectPageErrors(page);
    const { token: _drop, ...noToken } = ALPHA;
    for (const [label, raw] of [
      ['token missing', JSON.stringify(noToken)],
      ['token empty', JSON.stringify({ ...ALPHA, token: '' })],
      ['token null', JSON.stringify({ ...ALPHA, token: null })],
    ] as const) {
      await seedRaw(page, raw);
      await page.goto('/dashboard');
      await expect(page, label).toHaveURL(/\/login$/);
      await expect(loginHeading(page)).toBeVisible();
    }
    expect(errors).toEqual([]);
  });

  // 8 ────────────────────────────────────────────────────────────────────────────────
  test('S8. malformed session values are ignored safely (redirect to /login, no page error)', async ({ page }) => {
    const errors = collectPageErrors(page);
    for (const [label, raw] of [
      ['invalid JSON', '{not json'],
      ['JSON null', 'null'],
      ['JSON string', '"abc"'],
      ['empty object', '{}'],
      ['empty string', ''],
    ] as const) {
      for (const area of ['local', 'session'] as const) {
        await page.evaluate(() => {
          localStorage.clear();
          sessionStorage.clear();
        }).catch(() => undefined);
        await seedRaw(page, raw, area);
        await page.goto('/dashboard');
        await expect(page, `${label} in ${area}Storage`).toHaveURL(/\/login$/);
        await expect(loginHeading(page)).toBeVisible();
        expect(await storedSession(page), `${label} in ${area}Storage is cleared`).toEqual({ local: null, session: null });
      }
    }
    expect(errors).toEqual([]);
  });

  // A session with a usable token but fields of the wrong shape. These used to crash ProtectedRoute
  // (roles.length) or Layout (roles.join, displayName in the avatar) with a blank page; loadState now
  // rejects any session saveState could not have written and clears it from both storages.
  const { roles: _noRoles, ...rolesMissing } = ALPHA;
  const { displayName: _noName, ...displayNameMissing } = ALPHA;
  for (const [label, session] of [
    ['roles missing', rolesMissing],
    ['roles not an array', { ...ALPHA, roles: 'BusinessAnalyst' }],
    ['roles null', { ...ALPHA, roles: null }],
    ['roles an empty string', { ...ALPHA, roles: '' }],
    ['roles a number', { ...ALPHA, roles: 5 }],
    ['roles an object', { ...ALPHA, roles: { 0: 'BusinessAnalyst' } }],
    ['roles of mixed types', { ...ALPHA, roles: ['BusinessAnalyst', 1, null] }],
    ['displayName a number', { ...ALPHA, displayName: 5 }],
    ['displayName an object', { ...ALPHA, displayName: { first: 'Alpha' } }],
    ['displayName missing', displayNameMissing],
  ] as const) {
    test(`S8. a token with ${label} is treated as signed out and cleared (no page error)`, async ({ page, apiGuard }) => {
      const errors = collectPageErrors(page);
      for (const area of ['local', 'session'] as const) {
        await page.evaluate(() => {
          localStorage.clear();
          sessionStorage.clear();
        }).catch(() => undefined);
        await seedRaw(page, JSON.stringify(session), area);
        await page.goto('/dashboard');
        await expect(page, `${label} in ${area}Storage`).toHaveURL(/\/login$/);
        await expect(loginHeading(page)).toBeVisible();
        await expect(anyGreeting(page)).toHaveCount(0);
        expect(await storedSession(page), `${label} in ${area}Storage is cleared`).toEqual({ local: null, session: null });
      }
      expect(errors).toEqual([]);
      expect(apiGuard.answeredGets, 'a rejected session sends no API request').toEqual([]);
    });
  }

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

  // 9 ────────────────────────────────────────────────────────────────────────────────
  test('S9. an API 401 (expired or invalidated token) clears both storages and returns to /login', async ({ page, apiGuard }) => {
    apiGuard.setGetResponse('/api/projects', { status: 401, body: '' });
    await seedRaw(page, JSON.stringify(ALPHA));
    await page.evaluate(({ key, raw }) => sessionStorage.setItem(key, raw), { key: STORAGE_KEY, raw: JSON.stringify(ALPHA) });
    await page.goto('/dashboard');
    await expect(page).toHaveURL(/\/login$/);
    await expect(loginHeading(page)).toBeVisible();
    expect(await storedSession(page)).toEqual({ local: null, session: null });
    expect(apiGuard.answeredGets).toContain('/api/projects');
  });

  test('S9b. a 403 does not sign the user out (only 401 does)', async ({ page, apiGuard }) => {
    apiGuard.setGetResponse('/api/projects', { status: 403, body: 'Forbidden' });
    await seedRaw(page, JSON.stringify(ALPHA));
    await page.goto('/dashboard');
    await expect(page.getByText('Unable to load the dashboard')).toBeVisible();
    await expect(page).toHaveURL(/\/dashboard$/);
    expect(await storedSession(page)).toEqual({ local: { email: ALPHA.email, tokenIs: 'alpha' }, session: null });
  });

  test('S9c. a token past its exp is not rejected client-side: the app waits for the API to say 401', async ({ page, apiGuard }) => {
    // Unsigned JWT-shaped placeholder whose exp is in the past. The app never decodes the token,
    // so with the API stubbed to 200 the session is still shown; with a 401 it is dropped (S9).
    const b64 = (o: object) => Buffer.from(JSON.stringify(o)).toString('base64url');
    const expired = `${b64({ alg: 'none', typ: 'JWT' })}.${b64({ sub: ALPHA.userId, exp: 1_000_000_000 })}.`;
    await seedRaw(page, JSON.stringify({ ...ALPHA, token: expired }));
    await page.goto('/dashboard');
    await expect(greetingFor(page, ALPHA)).toBeVisible();

    apiGuard.setGetResponse('/api/projects', { status: 401, body: '' });
    await page.reload();
    await expect(page).toHaveURL(/\/login$/);
    expect(await storedSession(page)).toEqual({ local: null, session: null });
  });

  // 10 ───────────────────────────────────────────────────────────────────────────────
  test('S10a. signing out in one tab signs out the other tab', async ({ page, context, apiGuard }) => {
    await loginViaUi(page, apiGuard, ALPHA);
    const tabB = await newTab(context);
    await tabB.goto('/dashboard');
    await expect(greetingFor(tabB, ALPHA)).toBeVisible();

    await page.getByRole('button', { name: 'Sign out' }).click();
    await expect(page).toHaveURL(/\/login$/);

    await expect(tabB).toHaveURL(/\/login$/);
    await expect(loginHeading(tabB)).toBeVisible();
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

  test('S10c. signing in in one tab signs in a signed-out tab on its next protected navigation', async ({ page, context, apiGuard }) => {
    const tabB = await newTab(context);
    await tabB.goto('/login');
    await loginViaUi(page, apiGuard, ALPHA);
    // Tab B's /login is public and does not redirect by itself; its next protected route uses the new session.
    await tabB.goto('/dashboard');
    await expect(greetingFor(tabB, ALPHA)).toBeVisible();
  });

  test('S10d. a tab with its own sessionStorage session keeps it when another tab changes user or signs out', async ({ page, context, apiGuard }) => {
    // Tab A: Alpha without "Remember me" (sessionStorage, this tab only).
    await loginViaUi(page, apiGuard, ALPHA, false);

    // Tab B: Bravo with "Remember me" (localStorage).
    const tabB = await newTab(context);
    await loginViaUi(tabB, apiGuard, BRAVO, true);

    // Tab A ignores the localStorage change: it is still Alpha.
    await expect(greetingFor(page, ALPHA)).toBeVisible();
    expect(await storedSession(page)).toEqual({ local: { email: BRAVO.email, tokenIs: 'bravo' }, session: { email: ALPHA.email, tokenIs: 'alpha' } });

    // Tab B signs out: tab A keeps its own session (documented behaviour in AuthContext).
    await tabB.getByRole('button', { name: 'Sign out' }).click();
    await expect(tabB).toHaveURL(/\/login$/);
    await page.reload();
    await expect(greetingFor(page, ALPHA)).toBeVisible();
    expect(await storedSession(page)).toEqual({ local: null, session: { email: ALPHA.email, tokenIs: 'alpha' } });
  });
});
