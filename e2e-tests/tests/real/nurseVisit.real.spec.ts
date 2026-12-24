import type { Page, Response } from '@playwright/test';
import { test, expect, API_ORIGIN, LOGIN_PATH } from '../support/realGuard';

/**
 * REAL E2E smoke test, read-only: real login, then Dashboard, Projects, Nurse Visit Scheduler and its
 * Analysis stage, all against the running frontend, API and database. Nothing is mocked.
 *
 * Read-only by construction:
 *  - the guard (realGuard) lets through only the login POST and GETs, and stops the test at the first
 *    other write;
 *  - the account must be a Reviewer and nothing else, checked BEFORE Analysis opens. Only
 *    Administrator/BusinessAnalyst may write there, and only they can trigger automatic extraction;
 *  - the only things clicked are the sign-in button and navigation links.
 *
 * Needs E2E_EMAIL and E2E_PASSWORD (environment or gitignored e2e-tests/.env). Never printed.
 */

const PROJECT_ID = '39dc2184-fe58-4381-89d4-753685077a84';
const PROJECT_NAME = 'Nurse Visit Scheduler & Route Planner';
const SESSION_KEY = 'aireap.auth';

const isApiGet = (path: string | RegExp) => (r: Response) => {
  if (r.request().method() !== 'GET') return false;
  const url = new URL(r.url());
  if (url.origin !== API_ORIGIN) return false;
  return typeof path === 'string' ? url.pathname.toLowerCase() === path.toLowerCase() : path.test(url.pathname);
};

const statTile = (page: Page, label: string) =>
  page.locator('.stat-tile').filter({ has: page.locator('.stat-label', { hasText: new RegExp(`^${label}$`) }) }).locator('.stat-value');

test.use({ trace: 'off', video: 'off', screenshot: 'off' });

test('real read-only smoke: login → dashboard → projects → Nurse Visit → Analysis', async ({ page, realGuard }) => {
  const email = process.env.E2E_EMAIL;
  const password = process.env.E2E_PASSWORD;
  if (!email || !password) throw new Error('E2E_EMAIL and E2E_PASSWORD must be set (environment or e2e-tests/.env).');

  const pageErrors: string[] = [];
  page.on('pageerror', (e) => pageErrors.push(e.message));

  await test.step('1. real login (one attempt only)', async () => {
    await page.goto('/login');
    await expect(page.getByRole('heading', { name: 'Sign in to your account' })).toBeVisible();
    await page.getByLabel('Email address').fill(email);
    await page.getByLabel('Password', { exact: true }).fill(password);
    // Unticked: the session lives in sessionStorage only and goes away with the browser context.
    await page.getByLabel('Remember me').uncheck();
    const loginResponse = page.waitForResponse((r) => r.url() === `${API_ORIGIN}${LOGIN_PATH}` && r.request().method() === 'POST');
    await page.getByRole('button', { name: 'Sign in to Dashboard' }).click();
    const status = (await loginResponse).status();
    // Stop on any failure: retrying could trip the server's failed-login throttle (5 per 15 min).
    expect(status, 'real login returns 200 (401 = wrong credentials, 403 = deactivated, 429 = throttled)').toBe(200);
    expect(realGuard.loginRequests()).toBe(1);
  });

  await test.step('2. Reviewer permissions are verified before anything else opens', async () => {
    const stored = await page.evaluate((key) => {
      const raw = sessionStorage.getItem(key);
      if (!raw) return null;
      return { roles: (JSON.parse(raw) as { roles?: unknown }).roles };
    }, SESSION_KEY);
    expect(stored, 'session stored in sessionStorage').not.toBeNull();
    // Exactly Reviewer: Administrator or BusinessAnalyst could auto-start AI extraction on Analysis.
    expect(stored!.roles, 'the E2E account has the Reviewer role only').toEqual(['Reviewer']);
    expect(await page.evaluate((key) => localStorage.getItem(key), SESSION_KEY), 'nothing persisted to localStorage').toBeNull();
  });

  await test.step('3. Dashboard loads with real data', async () => {
    await expect(page).toHaveURL(/\/dashboard$/);
    await expect(page.getByRole('heading', { name: /^Good (morning|afternoon|evening), / })).toBeVisible();
    await expect(page.getByText('Reviewer', { exact: true }).first()).toBeVisible();
  });

  await test.step('4. Projects page lists the real projects, including Nurse Visit', async () => {
    const listResponse = page.waitForResponse(isApiGet('/api/projects'));
    await page.getByRole('link', { name: 'Projects', exact: true }).first().click();
    const response = await listResponse;
    expect(response.status()).toBe(200);
    const projects = (await response.json()) as { id: string; name: string }[];
    expect(projects.length, 'the API returns at least one project').toBeGreaterThan(0);
    expect(projects.some((p) => p.id.toLowerCase() === PROJECT_ID), 'the E2E account can see Nurse Visit (is a member)').toBe(true);

    await expect(page.getByRole('heading', { level: 1, name: 'Projects' })).toBeVisible();
    const noun = projects.length === 1 ? 'project' : 'projects'; // the page uses the singular for one
    await expect(page.getByText(`${projects.length} of ${projects.length} ${noun}`)).toBeVisible();
    await expect(page.getByRole('link', { name: PROJECT_NAME, exact: true })).toBeVisible();
  });

  await test.step('5. open Nurse Visit Scheduler by its real project ID', async () => {
    const projectResponse = page.waitForResponse(isApiGet(`/api/projects/${PROJECT_ID}`));
    await page.getByRole('link', { name: PROJECT_NAME, exact: true }).click();
    const response = await projectResponse;
    expect(response.status(), 'project loads (403/404 = account not a project member)').toBe(200);
    await expect(page).toHaveURL(new RegExp(`/projects/${PROJECT_ID}`, 'i'));
    await expect(page.getByRole('heading', { level: 1, name: PROJECT_NAME })).toBeVisible();
  });

  await test.step('6. Analysis shows the real counts from the API', async () => {
    const dashboardResponse = page.waitForResponse(isApiGet(new RegExp(`^/api/projects/${PROJECT_ID}/dashboard$`, 'i')));
    // The overview has no stage navigator (only stage pages do); its sidebar and stage card link to Analysis.
    await page.locator(`a[href="/projects/${PROJECT_ID}/analysis"]`).first().click();
    await expect(page).toHaveURL(new RegExp(`/projects/${PROJECT_ID}/analysis$`, 'i'));
    await expect(page.getByRole('heading', { level: 1, name: 'Analysis', exact: true })).toBeVisible();

    const response = await dashboardResponse;
    expect(response.status()).toBe(200);
    const d = (await response.json()) as Record<string, number>;
    expect(d.functionalRequirementCount, 'Nurse Visit has real functional requirements').toBeGreaterThan(0);

    const tiles: [string, string][] = [
      ['Functional requirements', 'functionalRequirementCount'],
      ['Non-functional requirements', 'nonFunctionalRequirementCount'],
      ['Business rules', 'businessRuleCount'],
      ['User stories', 'userStoryCount'],
      ['Acceptance criteria', 'acceptanceCriterionCount'],
    ];
    for (const [label, field] of tiles) {
      await expect(statTile(page, label), `${label} tile shows the API value`).toHaveText(String(d[field]));
    }

    // The requirement list rendered from real data.
    await expect(page.getByRole('button', { name: /^Functional Requirements Extracted from SRS\s*\d+$/ })).toBeVisible();

    // Give any delayed request (e.g. an automatic extraction) time to show up; the guard stops it if it does.
    await page.waitForLoadState('networkidle');
    await page.waitForTimeout(3_000);
  });

  await test.step('7. nothing but the login POST and GETs was sent', async () => {
    expect(realGuard.blockedWrites).toEqual([]);
    const nonGet = realGuard.apiRequests.filter((r) => !r.startsWith('GET ') && !r.startsWith('HEAD '));
    expect(nonGet, 'only the login POST').toEqual([`POST ${LOGIN_PATH}`]);
    expect(pageErrors, 'no uncaught page errors').toEqual([]);
  });
});
