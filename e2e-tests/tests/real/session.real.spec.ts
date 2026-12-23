import type { Page } from '@playwright/test';
import { test, expect, API_ORIGIN } from '../support/realGuard';
import {
  SESSION_KEY,
  realLogin,
  storedSession,
  seedRaw,
  collectPageErrors,
  loginHeading,
  anyGreeting,
  greetingFor,
  unexpectedApiWrites,
  type RealAuth,
} from '../support/realAuth';

/**
 * REAL session and protected-route tests (replace most of session.mocked.spec.ts). Real login with the
 * E2E account (Reviewer only), the real API's real answers (200 with the real token, 401 for a bad or
 * expired one), real navigation. Read-only: only GETs and the login POST reach the API (realGuard), and
 * sign-out is client-side only (AuthContext.logout sends no request).
 *
 * S7/S8 seed malformed values into browser storage on purpose: that IS the input under test (how the app
 * treats a corrupted saved session). They need no backend and send no request; the real API stays reachable.
 *
 * Not converted (still in session.mocked.spec.ts):
 *  - S8b "Waiting for a role": needs a real account with no role, i.e. a new registration.
 *  - S9b a 403 does not sign out: no GET the UI makes returns a real 403 to the E2E account.
 *  - S10b a different user signs in in another tab: needs a second real account.
 * S10d is converted for the sign-out half only (the "other user" half needs a second account).
 */

test.use({ trace: 'off', video: 'off', screenshot: 'off' });

/** Every protected route in web/src/App.tsx. Project routes use an id that does not exist. */
const NO_PROJECT = '00000000-0000-0000-0000-000000000000';
const PROTECTED_ROUTES = [
  '/dashboard',
  '/projects',
  '/projects/new',
  `/projects/${NO_PROJECT}`,
  `/projects/${NO_PROJECT}/edit`,
  `/projects/${NO_PROJECT}/gathering`,
  `/projects/${NO_PROJECT}/analysis`,
  `/projects/${NO_PROJECT}/validation`,
  `/projects/${NO_PROJECT}/design`,
  `/projects/${NO_PROJECT}/development`,
  `/projects/${NO_PROJECT}/testing`,
  `/projects/${NO_PROJECT}/traceability`,
  `/projects/${NO_PROJECT}/copilot`,
  `/projects/${NO_PROJECT}/review`,
  '/admin/users',
  '/admin/roles',
  '/admin/audit',
  '/admin/ai-usage',
  '/settings',
];

const apiGets = (apiRequests: readonly string[]) => apiRequests.filter((r) => r.startsWith('GET '));

/** A session shaped exactly like the one the app saves, with a token the real API will refuse. */
function wellShapedSession(token: string) {
  return {
    token,
    userId: '00000000-0000-0000-0000-00000000e2e9',
    email: 'e2e.no-account.session@example.invalid',
    displayName: 'Placeholder Session',
    roles: ['Reviewer'],
  };
}

async function expectNoProtectedContent(page: Page, auth: RealAuth) {
  await expect(anyGreeting(page)).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Sign out' })).toHaveCount(0);
  await expect(page.getByRole('link', { name: 'Skip to content' })).toHaveCount(0);
  await expect(page.getByText(auth.displayName)).toHaveCount(0);
}

test.describe('Session and protected routes (real API)', () => {
  test.afterEach(async ({ realGuard }) => {
    expect(unexpectedApiWrites(realGuard.apiRequests), 'only GETs and login POSTs reached the API').toEqual([]);
  });

  test('S1. signed out: every protected route redirects to /login and no data is requested', async ({ page, realGuard }) => {
    for (const path of PROTECTED_ROUTES) {
      await page.goto(path);
      await expect(page, `visiting ${path}`).toHaveURL(/\/login$/);
      await expect(loginHeading(page)).toBeVisible();
    }
    expect(realGuard.apiRequests, 'no API request while signed out').toEqual([]);
  });

  test('S1b. signed in as a Reviewer (not Administrator): admin routes redirect to /projects', async ({ page }) => {
    await realLogin(page, true);
    for (const path of ['/admin/users', '/admin/roles', '/admin/audit', '/admin/ai-usage', '/settings']) {
      await page.goto(path);
      await expect(page, `visiting ${path}`).toHaveURL(/\/projects$/);
      await expect(page.getByRole('heading', { level: 1, name: 'Projects' })).toBeVisible();
    }
  });

  test('S2. real login stores exactly the session fields and later API calls carry the real token', async ({ page }) => {
    const auth = await realLogin(page, true);
    const shape = await page.evaluate((key) => {
      const s = JSON.parse(localStorage.getItem(key) ?? '{}');
      return { keys: Object.keys(s).sort(), userId: s.userId, email: s.email, displayName: s.displayName, roles: s.roles };
    }, SESSION_KEY);
    expect(shape).toEqual({
      keys: ['displayName', 'email', 'roles', 'token', 'userId'],
      userId: auth.userId,
      email: auth.email,
      displayName: auth.displayName,
      roles: auth.roles,
    });
    expect(await storedSession(page, auth.token)).toEqual({ local: { email: auth.email, tokenIsReal: true }, session: null });

    // A fresh data load sends the stored token as a Bearer header, and the real API accepts it.
    const projectsRequest = page.waitForRequest((r) => r.url() === `${API_ORIGIN}/api/projects` && r.method() === 'GET');
    const projectsResponse = page.waitForResponse((r) => r.url() === `${API_ORIGIN}/api/projects` && r.request().method() === 'GET');
    await page.goto('/dashboard');
    const authHeader = (await projectsRequest).headers()['authorization'];
    expect(authHeader === `Bearer ${auth.token}`, 'GET /api/projects carries the session token').toBe(true);
    expect((await projectsResponse).status(), 'the real API accepts the token').toBe(200);
  });

  test('S3. refreshing a protected page keeps a "Remember me" (localStorage) session', async ({ page }) => {
    const auth = await realLogin(page, true);
    await page.reload();
    await expect(page).toHaveURL(/\/dashboard$/);
    await expect(greetingFor(page, auth)).toBeVisible();
    await page.goto('/projects');
    await page.reload();
    await expect(page).toHaveURL(/\/projects$/);
    await expect(page.getByRole('heading', { level: 1, name: 'Projects' })).toBeVisible();
    expect(await storedSession(page, auth.token)).toEqual({ local: { email: auth.email, tokenIsReal: true }, session: null });
  });

  test('S3b. refreshing keeps an unticked "Remember me" (sessionStorage) session in the same tab', async ({ page }) => {
    const auth = await realLogin(page, false);
    await page.reload();
    await expect(page).toHaveURL(/\/dashboard$/);
    await expect(greetingFor(page, auth)).toBeVisible();
    expect(await storedSession(page, auth.token)).toEqual({ local: null, session: { email: auth.email, tokenIsReal: true } });
  });

  test('S3c. an unticked "Remember me" session is not shared with a new tab', async ({ page, context }) => {
    const auth = await realLogin(page, false);
    const other = await context.newPage();
    await other.goto('/dashboard');
    await expect(other).toHaveURL(/\/login$/);
    await expect(greetingFor(page, auth)).toBeVisible();
  });

  for (const remember of [true, false]) {
    test(`S4. Sign out clears the stored session (${remember ? 'localStorage' : 'sessionStorage'}) and protected routes then redirect`, async ({ page, realGuard }) => {
      await realLogin(page, remember);
      await page.getByRole('button', { name: 'Sign out' }).click();
      await expect(page).toHaveURL(/\/login$/);
      expect(await storedSession(page)).toEqual({ local: null, session: null });

      const before = realGuard.apiRequests.length;
      for (const path of ['/dashboard', '/projects', `/projects/${NO_PROJECT}/analysis`, '/admin/users']) {
        await page.goto(path);
        await expect(page, `visiting ${path} after sign-out`).toHaveURL(/\/login$/);
      }
      expect(realGuard.apiRequests.slice(before), 'no API request after sign-out').toEqual([]);
    });
  }

  async function expectBackIsSafe(page: Page, auth: RealAuth, step: string) {
    await expect(page, `${step}: Back after sign-out must redirect to /login, not stay on a blank protected page`).toHaveURL(/\/login$/);
    await expectNoProtectedContent(page, auth);
    await expect(loginHeading(page)).toBeVisible();
    expect(await storedSession(page)).toEqual({ local: null, session: null });
  }

  test('S6. Back after sign-out (in-app navigation) never shows protected content', async ({ page, realGuard }) => {
    const auth = await realLogin(page, true);
    await page.getByRole('link', { name: 'Projects', exact: true }).first().click();
    await expect(page).toHaveURL(/\/projects$/);
    await page.getByRole('button', { name: 'Sign out' }).click();
    await expect(page).toHaveURL(/\/login$/);
    const before = realGuard.apiRequests.length;
    for (let i = 1; i <= 3; i++) {
      await page.goBack();
      await expectBackIsSafe(page, auth, `Back #${i}`);
    }
    expect(realGuard.apiRequests.slice(before), 'no API request while going back').toEqual([]);
  });

  test('S6b. Back after sign-out (page opened by full load) never shows protected content', async ({ page, realGuard }) => {
    const auth = await realLogin(page, true);
    await page.goto('/projects');
    await expect(page.getByRole('heading', { level: 1, name: 'Projects' })).toBeVisible();
    await page.getByRole('button', { name: 'Sign out' }).click();
    await expect(page).toHaveURL(/\/login$/);
    const before = realGuard.apiRequests.length;
    await page.goBack();
    await expectBackIsSafe(page, auth, 'Back #1');
    expect(realGuard.apiRequests.slice(before), 'no API request while going back').toEqual([]);
  });

  test('S7. a stored session without a usable token is treated as signed out', async ({ page, realGuard }) => {
    const errors = collectPageErrors(page);
    const { token: _drop, ...noToken } = wellShapedSession('x');
    for (const [label, raw] of [
      ['token missing', JSON.stringify(noToken)],
      ['token empty', JSON.stringify(wellShapedSession(''))],
      ['token null', JSON.stringify({ ...wellShapedSession('x'), token: null })],
    ] as const) {
      await seedRaw(page, raw);
      await page.goto('/dashboard');
      await expect(page, label).toHaveURL(/\/login$/);
      await expect(loginHeading(page)).toBeVisible();
    }
    expect(errors).toEqual([]);
    expect(realGuard.apiRequests, 'nothing sent with an unusable session').toEqual([]);
  });

  test('S8. malformed session values are ignored safely (redirect to /login, no page error)', async ({ page, realGuard }) => {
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
    expect(realGuard.apiRequests).toEqual([]);
  });

  const base = wellShapedSession('placeholder-token-the-api-would-refuse');
  const { roles: _noRoles, ...rolesMissing } = base;
  const { displayName: _noName, ...displayNameMissing } = base;
  for (const [label, session] of [
    ['roles missing', rolesMissing],
    ['roles not an array', { ...base, roles: 'Reviewer' }],
    ['roles null', { ...base, roles: null }],
    ['roles an empty string', { ...base, roles: '' }],
    ['roles a number', { ...base, roles: 5 }],
    ['roles an object', { ...base, roles: { 0: 'Reviewer' } }],
    ['roles of mixed types', { ...base, roles: ['Reviewer', 1, null] }],
    ['displayName a number', { ...base, displayName: 5 }],
    ['displayName an object', { ...base, displayName: { first: 'Placeholder' } }],
    ['displayName missing', displayNameMissing],
  ] as const) {
    test(`S8. a token with ${label} is treated as signed out and cleared (no page error)`, async ({ page, realGuard }) => {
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
      expect(realGuard.apiRequests, 'a rejected session sends no API request').toEqual([]);
    });
  }

  test('S9. a token the real API refuses (401) clears both storages and returns to /login', async ({ page, realGuard }) => {
    const raw = JSON.stringify(wellShapedSession('not-a-valid-jwt'));
    await seedRaw(page, raw);
    await page.evaluate(({ key, raw }) => sessionStorage.setItem(key, raw), { key: SESSION_KEY, raw });
    const projects = page.waitForResponse((r) => r.url() === `${API_ORIGIN}/api/projects` && r.request().method() === 'GET');
    await page.goto('/dashboard');
    expect((await projects).status(), 'the real API refuses the token').toBe(401);
    await expect(page).toHaveURL(/\/login$/);
    await expect(loginHeading(page)).toBeVisible();
    expect(await storedSession(page)).toEqual({ local: null, session: null });
    expect(apiGets(realGuard.apiRequests)).toContain('GET /api/projects');
  });

  test('S9c. an expired-looking token is not rejected client-side: it is sent, the real API says 401, the app signs out', async ({ page }) => {
    // Unsigned JWT-shaped placeholder whose exp is in the past. The app never decodes the token itself.
    const b64 = (o: object) => Buffer.from(JSON.stringify(o)).toString('base64url');
    const expired = `${b64({ alg: 'none', typ: 'JWT' })}.${b64({ sub: 'placeholder', exp: 1_000_000_000 })}.`;
    await seedRaw(page, JSON.stringify(wellShapedSession(expired)));
    const request = page.waitForRequest((r) => r.url() === `${API_ORIGIN}/api/projects` && r.method() === 'GET');
    const response = page.waitForResponse((r) => r.url() === `${API_ORIGIN}/api/projects` && r.request().method() === 'GET');
    await page.goto('/dashboard');
    expect((await request).headers()['authorization'] === `Bearer ${expired}`, 'the expired token was sent, not dropped client-side').toBe(true);
    expect((await response).status(), 'the real API refuses it').toBe(401);
    await expect(page).toHaveURL(/\/login$/);
    expect(await storedSession(page)).toEqual({ local: null, session: null });
  });

  test('S10a. signing out in one tab signs out the other tab', async ({ page, context }) => {
    const auth = await realLogin(page, true);
    const tabB = await context.newPage();
    await tabB.goto('/dashboard');
    await expect(greetingFor(tabB, auth)).toBeVisible();
    await page.getByRole('button', { name: 'Sign out' }).click();
    await expect(page).toHaveURL(/\/login$/);
    await expect(tabB).toHaveURL(/\/login$/);
    await expect(loginHeading(tabB)).toBeVisible();
  });

  test('S10c. signing in in one tab signs in a signed-out tab on its next protected navigation', async ({ page, context }) => {
    const tabB = await context.newPage();
    await tabB.goto('/login');
    const auth = await realLogin(page, true);
    await tabB.goto('/dashboard');
    await expect(greetingFor(tabB, auth)).toBeVisible();
  });

  test('S10d. a tab with its own sessionStorage session keeps it when another tab signs in and out (same account)', async ({ page, context, realGuard }) => {
    realGuard.allowLogins(2);
    // Tab A: no "Remember me" (sessionStorage, this tab only).
    const authA = await realLogin(page, false);
    // Tab B: "Remember me" (localStorage), a second real login of the same account.
    const tabB = await context.newPage();
    await tabB.goto('/login');
    const authB = await realLogin(tabB, true);

    await expect(greetingFor(page, authA)).toBeVisible();
    expect(await storedSession(page, authA.token), "tab A's own session is untouched").toMatchObject({ session: { email: authA.email, tokenIsReal: true } });
    expect(await storedSession(tabB, authB.token)).toMatchObject({ local: { email: authB.email, tokenIsReal: true } });

    await tabB.getByRole('button', { name: 'Sign out' }).click();
    await expect(tabB).toHaveURL(/\/login$/);
    await page.reload();
    await expect(greetingFor(page, authA)).toBeVisible();
    expect(await storedSession(page, authA.token)).toEqual({ local: null, session: { email: authA.email, tokenIsReal: true } });
    expect(realGuard.loginRequests()).toBe(2);
  });
});
