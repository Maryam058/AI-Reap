import type { Page } from '@playwright/test';
import { expect, API_ORIGIN, LOGIN_PATH } from './realGuard';

/**
 * Real sign-in helpers for the REAL E2E suites. Credentials come from E2E_EMAIL / E2E_PASSWORD
 * (environment or the gitignored e2e-tests/.env) and are never printed. The token from the real
 * API is only ever compared in place, never logged or attached.
 */

export const SESSION_KEY = 'aireap.auth';

/** Placeholder password for addresses that have no account. Never a real credential. */
export const NO_ACCOUNT_PASSWORD = 'placeholder-not-a-real-password';

/**
 * An address with no account, unique per call: a failed real login with it only reads the user table
 * (FindByEmailAsync) and counts one failure in the API's in-memory LoginThrottle for that address,
 * so the E2E account itself is never throttled.
 */
export function noAccountEmail(tag: string): string {
  return `e2e.no-account.${tag}.${Date.now()}${Math.floor(Math.random() * 1000)}@example.invalid`;
}

export function realCredentials(): { email: string; password: string } {
  const email = process.env.E2E_EMAIL;
  const password = process.env.E2E_PASSWORD;
  if (!email || !password) throw new Error('E2E_EMAIL and E2E_PASSWORD must be set (environment or e2e-tests/.env).');
  return { email, password };
}

/** The real login response body (AuthResponse). Holds the token: compare it, never print it. */
export interface RealAuth {
  token: string;
  userId: string;
  email: string;
  displayName: string;
  roles: string[];
}

export const loginForm = (page: Page) => ({
  heading: page.getByRole('heading', { name: 'Sign in to your account' }),
  email: page.getByLabel('Email address'),
  password: page.getByLabel('Password', { exact: true }),
  rememberMe: page.getByLabel('Remember me'),
  submit: page.getByRole('button', { name: 'Sign in to Dashboard' }),
  submitting: page.getByRole('button', { name: 'Signing in…' }),
  serverError: page.locator('.alert.alert-danger'),
});

export const loginHeading = (page: Page) => loginForm(page).heading;
export const anyGreeting = (page: Page) => page.getByRole('heading', { name: /^Good (morning|afternoon|evening), / });
export const greetingFor = (page: Page, auth: Pick<RealAuth, 'displayName'>) =>
  page.getByRole('heading', { name: new RegExp(`^Good (morning|afternoon|evening), ${escapeRegExp(auth.displayName.split(' ')[0])}$`) });

export function escapeRegExp(s: string): string {
  return s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

/** Submit the real login form once and return the real API's status (and body on 200). */
export async function submitLogin(page: Page, email: string, password: string, remember: boolean): Promise<{ status: number; body: RealAuth | null; text: string }> {
  const f = loginForm(page);
  if (!/\/login$/.test(page.url())) await page.goto('/login');
  await expect(f.heading).toBeVisible();
  await f.email.fill(email);
  await f.password.fill(password);
  if (remember) await f.rememberMe.check();
  else await f.rememberMe.uncheck();
  const responseP = page.waitForResponse((r) => r.url() === `${API_ORIGIN}${LOGIN_PATH}` && r.request().method() === 'POST');
  await f.submit.click();
  const response = await responseP;
  const status = response.status();
  const text = await response.text();
  return { status, body: status === 200 ? (JSON.parse(text) as RealAuth) : null, text: status === 200 ? '' : text };
}

/**
 * Sign in as the E2E account through the real form. Stops at once on any non-200 (a retry could trip
 * the server's throttle), and stops unless the account is exactly a Reviewer: Administrator and
 * BusinessAnalyst can start writes (e.g. automatic extraction) just by opening some pages.
 */
export async function realLogin(page: Page, remember = false): Promise<RealAuth> {
  const { email, password } = realCredentials();
  const { status, body } = await submitLogin(page, email, password, remember);
  expect(status, 'real login returns 200 (401 = wrong credentials, 403 = deactivated, 429 = throttled)').toBe(200);
  expect(body!.roles, 'the E2E account has the Reviewer role only').toEqual(['Reviewer']);
  await expect(page).toHaveURL(/\/dashboard$/);
  await expect(greetingFor(page, body!)).toBeVisible();
  return body!;
}

/** Which storages hold a session, for whom, and whether its token is the given real one (compared in page). */
export async function storedSession(page: Page, realToken?: string) {
  return page.evaluate(
    ({ key, realToken }) => {
      const read = (raw: string | null) => {
        if (raw === null) return null;
        try {
          const s = JSON.parse(raw);
          return { email: s?.email ?? null, tokenIsReal: realToken !== undefined && s?.token === realToken };
        } catch {
          return { email: null, tokenIsReal: false };
        }
      };
      return { local: read(localStorage.getItem(key)), session: read(sessionStorage.getItem(key)) };
    },
    { key: SESSION_KEY, realToken },
  );
}

/** Put a raw value in storage from the app's origin (on /login, which needs no session). */
export async function seedRaw(page: Page, raw: string, area: 'local' | 'session' = 'local') {
  await page.goto('/login');
  await page.evaluate(({ key, raw, area }) => (area === 'local' ? localStorage : sessionStorage).setItem(key, raw), { key: SESSION_KEY, raw, area });
}

export function collectPageErrors(page: Page): string[] {
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(e.message));
  return errors;
}

/** API requests other than GET/HEAD and the login POST. Must stay empty in every real test. */
export function unexpectedApiWrites(apiRequests: readonly string[]): string[] {
  return apiRequests.filter((r) => !r.startsWith('GET ') && !r.startsWith('HEAD ') && r !== `POST ${LOGIN_PATH}`);
}
