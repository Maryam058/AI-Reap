import type { Page, Response, TestInfo } from '@playwright/test';
import { test, expect, API_ORIGIN } from '../support/realGuard';
import { collectPageErrors, realLogin, unexpectedApiWrites } from '../support/realAuth';

/**
 * REAL E2E, read-only: Project Management as the Reviewer E2E account (Phase 2, Suite A).
 * Listing, search, stage filter, sorting, card/table view, project details, reload persistence and
 * Reviewer permissions, against the running frontend, API and database. Nothing is mocked.
 *
 * Read-only by construction:
 *  - realGuard lets through only one login POST and GETs; any other write aborts and closes the context;
 *  - realLogin stops unless the account is exactly a Reviewer (no create/edit/delete rights, no auto-extraction);
 *  - only links, the search box, the two selects, the view toggle and the "⋯" menu trigger are used.
 *    Menu items are inspected, never selected. No form is submitted.
 *  - every test ends by checking that no API request other than GET/HEAD and the login POST was sent.
 *
 * Expected values come from the real API responses the page itself loads (GET /api/projects,
 * GET /api/projects/{id}, GET /api/projects/{id}/lifecycle), never from hard-coded data, except the id of one
 * demo project the account is NOT a member of (to check access is denied).
 *
 * Each case is reported as PASS, FAIL or SKIPPED (a data-dependent check that the current data cannot
 * exercise, e.g. ordering with a single visible project). SKIPPED is never counted as PASS.
 *
 * Needs E2E_EMAIL and E2E_PASSWORD (environment or gitignored e2e-tests/.env). Never printed.
 */

/** A demo project the Reviewer E2E account is not a member of (DocsEngine). Only ever read. */
const NON_MEMBER_PROJECT_ID = '20f6e164-596c-451f-96a8-3c85d2afa592';
const NON_MEMBER_PROJECT_NAME = 'DocsEngine';
/** A random id that belongs to no project. */
const UNKNOWN_PROJECT_ID = '00000000-0000-4000-8000-00000000e2e0';

const STAGES = ['Draft', 'Requirements Gathering', 'Analysis', 'Design', 'Approved', 'Implementation', 'Testing', 'Completed'];
const REVIEWER_MENU = ['Open project', 'Lifecycle stage & approvals', 'SDLC Review'];

interface ApiProject {
  id: string;
  name: string;
  description?: string | null;
  domain?: string | null;
  targetUsers?: string | null;
  expectedTimeline?: string | null;
  status: number;
  createdAt: string;
  updatedAt: string;
}

type Outcome = { skipped: string } | void;

const summary: [string, string][] = [];

/** Per-test case runner: each case is a step, reported PASS / SKIPPED — reason / FAIL. */
function cases(testInfo: TestInfo) {
  return async (id: string, title: string, body: () => Promise<Outcome>) => {
    let result = 'FAIL';
    try {
      const outcome = await test.step(`${id}. ${title}`, body);
      result = outcome && 'skipped' in outcome ? `SKIPPED — ${outcome.skipped}` : 'PASS';
    } finally {
      summary.push([id, result]);
      testInfo.annotations.push({ type: `case ${id}`, description: result });
      console.log(`[case] ${id}: ${result}`);
    }
  };
}

const isApiGet = (path: string | RegExp) => (r: Response) => {
  if (r.request().method() !== 'GET') return false;
  const url = new URL(r.url());
  if (url.origin !== API_ORIGIN) return false;
  return typeof path === 'string' ? url.pathname.toLowerCase() === path.toLowerCase() : path.test(url.pathname);
};

const ui = (page: Page) => ({
  heading: page.getByRole('heading', { level: 1, name: 'Projects', exact: true }),
  // Scoped to the page toolbar: the app header has a second search box with the same accessible name.
  search: page.getByRole('group', { name: 'Filter and sort projects' }).getByRole('searchbox', { name: 'Search projects' }),
  // The selects sit inside their <label>, so their accessible name also holds the selected option's text.
  stage: page.getByRole('group', { name: 'Filter and sort projects' }).getByRole('combobox', { name: /^Lifecycle stage\b/ }),
  sort: page.getByRole('group', { name: 'Filter and sort projects' }).getByRole('combobox', { name: /^Sort\b/ }),
  count: page.locator('p.result-count'),
  cardNames: page.locator('article.project-card .project-card-name a'),
  tableRows: page.locator('table.data-table tbody tr'),
  cardView: page.getByRole('button', { name: 'Card view' }),
  tableView: page.getByRole('button', { name: 'Table view' }),
  noMatch: page.getByRole('heading', { name: 'No projects match', exact: true }),
  clearFilters: page.getByRole('button', { name: 'Clear filters' }),
  newProject: page.getByRole('link', { name: /New Project/ }),
});

const countText = (shown: number, total: number) => `${shown} of ${total} ${total === 1 ? 'project' : 'projects'}`;

/** Open /projects (full load) and return the real list the page received. */
async function openProjects(page: Page, query = ''): Promise<ApiProject[]> {
  // The previous page (e.g. the dashboard) also loads /api/projects: let it settle first, and accept only
  // a list request sent after this navigation started (a response from before it loses its body).
  await page.waitForLoadState('networkidle').catch(() => undefined);
  let navigating = false;
  const listP = page.waitForResponse((r) => navigating && isApiGet('/api/projects')(r));
  navigating = true;
  await page.goto(`/projects${query}`);
  const response = await listP;
  expect(response.status(), 'GET /api/projects').toBe(200);
  const list = (await response.json()) as ApiProject[];
  await expect(ui(page).heading).toBeVisible();
  if (list.length > 0) await expect(ui(page).count).toBeVisible();
  return list;
}

/** Names shown in the current view, in display order. */
async function shownNames(page: Page): Promise<string[]> {
  const u = ui(page);
  if ((await u.tableRows.count()) > 0) return u.tableRows.locator('td.cell-project > a').allInnerTexts();
  return u.cardNames.allInnerTexts();
}

/** The same ordering the page applies (SORTS in ProjectsPage.tsx); Array.prototype.sort is stable. */
const ORDER: Record<string, { label: string; compare: (a: ApiProject, b: ApiProject) => number }> = {
  updated: { label: 'Recently updated', compare: (a, b) => +new Date(b.updatedAt) - +new Date(a.updatedAt) },
  created: { label: 'Newest first', compare: (a, b) => +new Date(b.createdAt) - +new Date(a.createdAt) },
  name: { label: 'Name (A–Z)', compare: (a, b) => a.name.localeCompare(b.name) },
  progress: { label: 'Lifecycle stage', compare: (a, b) => b.status - a.status },
};

async function finish(page: Page, realGuard: { apiRequests: string[]; blockedWrites: string[] }, pageErrors: string[]) {
  // Let any delayed request show up; the guard would stop a write.
  await page.waitForLoadState('networkidle').catch(() => undefined);
  await page.waitForTimeout(1_000);
  expect(realGuard.blockedWrites, 'no write was attempted').toEqual([]);
  expect(unexpectedApiWrites(realGuard.apiRequests), 'only GETs and the login POST reached the API').toEqual([]);
  expect(pageErrors, 'no uncaught page errors').toEqual([]);
}

test.use({ trace: 'off', video: 'off', screenshot: 'off' });

test.afterAll(() => {
  const count = (p: RegExp) => summary.filter(([, r]) => p.test(r)).length;
  console.log(`[summary] projects.read: ${count(/^PASS$/)} PASS, ${count(/^FAIL/)} FAIL, ${count(/^SKIPPED/)} SKIPPED`);
});

test('PM-A1 listing: the list matches the real API', async ({ page, realGuard }, testInfo) => {
  const tc = cases(testInfo);
  const pageErrors = collectPageErrors(page);
  await realLogin(page);
  let list: ApiProject[] = [];

  await tc('L1', 'every project from the API is listed once, with its count and stage', async () => {
    list = await openProjects(page);
    expect(list.length, 'the Reviewer sees at least one project').toBeGreaterThan(0);
    await expect(ui(page).count).toHaveText(countText(list.length, list.length));
    const names = await shownNames(page);
    expect([...names].sort(), 'shown names = API names').toEqual(list.map((p) => p.name).sort());
    for (const p of list) {
      const card = page.locator('article.project-card').filter({ has: page.getByRole('link', { name: p.name, exact: true }) });
      await expect(card.locator('.project-card-stage .status-pill'), `${p.name} stage`).toHaveText(STAGES[p.status]);
      await expect(card.locator('.project-card-desc'), `${p.name} description`).toContainText((p.description || 'No description yet.').slice(0, 40));
    }
  });

  await tc('L2', 'a project the account is not a member of is not listed', async () => {
    if (list.some((p) => p.id.toLowerCase() === NON_MEMBER_PROJECT_ID)) return { skipped: `the account is a member of ${NON_MEMBER_PROJECT_NAME}` };
    await expect(page.getByRole('link', { name: NON_MEMBER_PROJECT_NAME, exact: true })).toHaveCount(0);
  });

  await tc('L3', 'the list survives a reload', async () => {
    const again = await openProjects(page);
    expect(again.map((p) => p.id).sort()).toEqual(list.map((p) => p.id).sort());
    await expect(ui(page).count).toHaveText(countText(list.length, list.length));
  });

  await finish(page, realGuard, pageErrors);
});

test('PM-A2 search: name, description and domain, no match, clear, reload', async ({ page, realGuard }, testInfo) => {
  const tc = cases(testInfo);
  const pageErrors = collectPageErrors(page);
  await realLogin(page);
  const list = await openProjects(page);
  const u = ui(page);
  const target = list[0];
  const matches = (q: string) => list.filter((p) => `${p.name} ${p.description ?? ''} ${p.domain ?? ''}`.toLowerCase().includes(q.trim().toLowerCase()));

  const searchFor = async (q: string) => {
    await u.search.fill(q);
    const expected = matches(q);
    await expect(u.count).toHaveText(countText(expected.length, list.length));
    if (expected.length) expect([...(await shownNames(page))].sort()).toEqual(expected.map((p) => p.name).sort());
    return expected;
  };

  await tc('S1', 'search by part of a name, case-insensitive, updates the URL', async () => {
    const q = target.name.slice(0, 8).toUpperCase();
    const found = await searchFor(q);
    expect(found.map((p) => p.id)).toContain(target.id);
    expect(new URL(page.url()).searchParams.get('q')).toBe(q);
  });

  await tc('S2', 'search by description text', async () => {
    const withDesc = list.find((p) => (p.description ?? '').trim().length >= 20);
    if (!withDesc) return { skipped: 'no visible project has a description' };
    const found = await searchFor(withDesc.description!.trim().slice(5, 20));
    expect(found.map((p) => p.id)).toContain(withDesc.id);
  });

  await tc('S3', 'search by domain text', async () => {
    const withDomain = list.find((p) => (p.domain ?? '').trim().length >= 6);
    if (!withDomain) return { skipped: 'no visible project has a domain' };
    const found = await searchFor(withDomain.domain!.trim().slice(0, 10));
    expect(found.map((p) => p.id)).toContain(withDomain.id);
  });

  await tc('S4', 'a search with no match shows "No projects match"; Clear filters restores the list', async () => {
    await u.search.fill('zz-e2e-no-such-project-zz');
    await expect(u.count).toHaveText(countText(0, list.length));
    await expect(u.noMatch).toBeVisible();
    await expect(u.cardNames).toHaveCount(0);
    await u.clearFilters.click();
    await expect(u.search).toHaveValue('');
    await expect(u.count).toHaveText(countText(list.length, list.length));
    expect(new URL(page.url()).search).toBe('');
  });

  await tc('S5', 'the search term survives a reload', async () => {
    const q = target.name.slice(0, 6);
    await u.search.fill(q);
    await expect(page).toHaveURL(/[?&]q=/);
    await page.reload();
    await expect(u.search).toHaveValue(q);
    await expect(u.count).toHaveText(countText(matches(q).length, list.length));
  });

  await tc('S6', 'a search term in the address bar is applied on first load', async () => {
    const q = target.name.slice(-6);
    await openProjects(page, `?q=${encodeURIComponent(q)}`);
    await expect(u.search).toHaveValue(q);
    await expect(u.count).toHaveText(countText(matches(q).length, list.length));
  });

  await finish(page, realGuard, pageErrors);
});

test('PM-A3 stage filter: matching stage, empty stage, awaiting approval, reload', async ({ page, realGuard }, testInfo) => {
  const tc = cases(testInfo);
  const pageErrors = collectPageErrors(page);
  await realLogin(page);
  const lifecycle = new Map<string, { pendingTransition?: unknown }>();
  page.on('response', async (r) => {
    const m = isApiGet(/^\/api\/projects\/[0-9a-f-]{36}\/lifecycle$/i)(r) ? new URL(r.url()).pathname.split('/')[3] : null;
    if (m && r.ok()) lifecycle.set(m.toLowerCase(), await r.json().catch(() => ({})));
  });
  const list = await openProjects(page);
  const u = ui(page);
  await page.waitForLoadState('networkidle');

  await tc('F1', 'filtering by a stage that has projects shows exactly those projects', async () => {
    const status = list[0].status;
    await u.stage.selectOption({ label: STAGES[status] });
    const expected = list.filter((p) => p.status === status);
    await expect(u.count).toHaveText(countText(expected.length, list.length));
    expect([...(await shownNames(page))].sort()).toEqual(expected.map((p) => p.name).sort());
    expect(new URL(page.url()).searchParams.get('stage')).toBe(String(status));
  });

  await tc('F2', 'a stage with no projects shows the empty state; Clear filters restores', async () => {
    const empty = STAGES.findIndex((_, s) => !list.some((p) => p.status === s));
    if (empty < 0) return { skipped: 'every stage has at least one visible project' };
    await u.stage.selectOption({ label: STAGES[empty] });
    await expect(u.count).toHaveText(countText(0, list.length));
    await expect(u.noMatch).toBeVisible();
    await u.clearFilters.click();
    await expect(u.stage).toHaveValue('all');
    await expect(u.count).toHaveText(countText(list.length, list.length));
  });

  await tc('F3', '"Awaiting Reviewer approval" shows the projects with a pending stage request', async () => {
    const sampled = list.filter((p) => lifecycle.has(p.id.toLowerCase()));
    expect(sampled.length, 'the page loaded the lifecycle state of the visible projects').toBe(Math.min(list.length, 30));
    const pending = sampled.filter((p) => !!lifecycle.get(p.id.toLowerCase())?.pendingTransition);
    await u.stage.selectOption({ value: 'pending' });
    await expect(u.count).toHaveText(countText(pending.length, list.length));
    if (pending.length === 0) {
      await expect(u.noMatch).toBeVisible();
      return { skipped: 'no visible project has a pending request: only the empty result was checked' };
    }
    expect([...(await shownNames(page))].sort()).toEqual(pending.map((p) => p.name).sort());
  });

  await tc('F4', 'the stage filter survives a reload, and combines with search', async () => {
    const status = list[0].status;
    await u.stage.selectOption({ label: STAGES[status] });
    await page.reload();
    await expect(u.stage).toHaveValue(String(status));
    await expect(u.count).toHaveText(countText(list.filter((p) => p.status === status).length, list.length));
    await u.search.fill('zz-e2e-no-such-project-zz');
    await expect(u.count).toHaveText(countText(0, list.length));
    await u.clearFilters.click();
    await expect(u.stage).toHaveValue('all');
    await expect(u.search).toHaveValue('');
  });

  await finish(page, realGuard, pageErrors);
});

test('PM-A4 sorting: every sort option, order, reload, invalid value', async ({ page, realGuard }, testInfo) => {
  const tc = cases(testInfo);
  const pageErrors = collectPageErrors(page);
  await realLogin(page);
  const list = await openProjects(page);
  const u = ui(page);

  await tc('O1', 'the default sort is "Recently updated"', async () => {
    await expect(u.sort).toHaveValue('updated');
    expect(await u.sort.locator('option').allInnerTexts()).toEqual(Object.values(ORDER).map((o) => o.label));
  });

  await tc('O2', 'each sort option is applied, put in the URL and kept after a reload', async () => {
    for (const key of ['created', 'name', 'progress', 'updated']) {
      await u.sort.selectOption(key);
      if (key === 'updated') await expect(page).not.toHaveURL(/[?&]sort=/);
      else await expect(page).toHaveURL(new RegExp(`[?&]sort=${key}`));
      await page.reload();
      await expect(u.sort).toHaveValue(key);
      await expect(u.count).toHaveText(countText(list.length, list.length));
    }
  });

  await tc('O3', 'the shown order matches each sort option', async () => {
    if (list.length < 2) return { skipped: `only ${list.length} project visible to the account: order cannot be checked` };
    for (const key of Object.keys(ORDER)) {
      await u.sort.selectOption(key);
      const expected = [...list].sort(ORDER[key].compare).map((p) => p.name);
      await expect.poll(() => shownNames(page), { message: `order for ${key}` }).toEqual(expected);
    }
  });

  await tc('O4', 'an invalid sort value in the URL falls back to "Recently updated"', async () => {
    await openProjects(page, '?sort=bogus');
    await expect(u.sort).toHaveValue('updated');
    await expect(u.count).toHaveText(countText(list.length, list.length));
  });

  await finish(page, realGuard, pageErrors);
});

test('PM-A5 card and table views', async ({ page, realGuard }, testInfo) => {
  const tc = cases(testInfo);
  const pageErrors = collectPageErrors(page);
  await realLogin(page);
  const list = await openProjects(page);
  const u = ui(page);

  await tc('W1', 'card view is the default', async () => {
    await expect(u.cardView).toHaveAttribute('aria-pressed', 'true');
    await expect(u.cardNames).toHaveCount(list.length);
    await expect(page.locator('table.data-table')).toHaveCount(0);
  });

  await tc('W2', 'table view lists every project with its stage and an Open link', async () => {
    await u.tableView.click();
    await expect(u.tableView).toHaveAttribute('aria-pressed', 'true');
    await expect(u.tableRows).toHaveCount(list.length);
    for (const p of list) {
      const row = u.tableRows.filter({ has: page.getByRole('link', { name: p.name, exact: true }) });
      await expect(row.locator('.status-pill')).toHaveText(STAGES[p.status]);
      await expect(row.getByRole('link', { name: `Open ${p.name}` })).toHaveAttribute('href', `/projects/${p.id}`);
      await expect(row.getByText(`Stage ${p.status + 1} of ${STAGES.length}`, { exact: false })).toBeVisible();
    }
  });

  await tc('W3', 'the chosen view survives a reload, and switching back works', async () => {
    await page.reload();
    await expect(u.tableView).toHaveAttribute('aria-pressed', 'true');
    await expect(u.tableRows).toHaveCount(list.length);
    await u.cardView.click();
    await expect(u.cardNames).toHaveCount(list.length);
    await page.reload();
    await expect(u.cardView).toHaveAttribute('aria-pressed', 'true');
  });

  await finish(page, realGuard, pageErrors);
});

test('PM-A6 details: open, fields match the API, reload, Back, unknown and non-member ids', async ({ page, realGuard }, testInfo) => {
  const tc = cases(testInfo);
  const pageErrors = collectPageErrors(page);
  await realLogin(page);
  const list = await openProjects(page);
  const target = list[0];
  const u = ui(page);
  let detail: ApiProject | null = null;

  const checkOverview = async (p: ApiProject) => {
    await expect(page).toHaveURL(new RegExp(`/projects/${p.id}$`, 'i'));
    await expect(page.getByRole('heading', { level: 1, name: p.name, exact: true })).toBeVisible();
    const desc = page.locator('.project-hero-desc');
    if (p.description) await expect(desc).toContainText(p.description.trim().slice(0, 60));
    else await expect(desc).toHaveText('No description yet.');
    const fact = (label: string) => page.locator('.project-hero-facts > div').filter({ has: page.locator('dt', { hasText: new RegExp(`^${label}$`) }) }).locator('dd');
    for (const [label, value] of [['Domain', p.domain], ['Target users', p.targetUsers], ['Timeline', p.expectedTimeline]] as const) {
      if (value) await expect(fact(label), label).toHaveText(value.replace(/\s+/g, ' ').trim());
      else await expect(fact(label), label).toHaveCount(0);
    }
  };

  await tc('D1', 'the card name link opens the overview, whose fields match GET /api/projects/{id}', async () => {
    const detailP = page.waitForResponse(isApiGet(`/api/projects/${target.id}`));
    await page.getByRole('link', { name: target.name, exact: true }).click();
    const r = await detailP;
    expect(r.status()).toBe(200);
    detail = (await r.json()) as ApiProject;
    expect(detail.id).toBe(target.id);
    expect(detail.name).toBe(target.name);
    await checkOverview(detail);
  });

  await tc('D2', 'the overview survives a reload', async () => {
    const detailP = page.waitForResponse(isApiGet(`/api/projects/${target.id}`));
    await page.reload();
    expect((await detailP).status()).toBe(200);
    await checkOverview(detail!);
  });

  await tc('D3', 'Back returns to the project list', async () => {
    await page.goBack();
    await expect(page).toHaveURL(/\/projects$/);
    await expect(u.heading).toBeVisible();
    await expect(u.count).toHaveText(countText(list.length, list.length));
  });

  await tc('D4', '"Open Project" on the card and "Open" in the table open the same project', async () => {
    const card = page.locator('article.project-card').filter({ has: page.getByRole('link', { name: target.name, exact: true }) });
    await card.getByRole('link', { name: 'Open Project' }).click();
    await checkOverview(detail!);
    await page.goBack();
    await u.tableView.click();
    await page.getByRole('link', { name: `Open ${target.name}` }).click();
    await checkOverview(detail!);
    await page.goBack();
    await u.cardView.click();
  });

  await tc('D5', 'an unknown project id shows an error page and no project data', async () => {
    const r = page.waitForResponse(isApiGet(`/api/projects/${UNKNOWN_PROJECT_ID}`));
    await page.goto(`/projects/${UNKNOWN_PROJECT_ID}`);
    const status = (await r).status();
    testInfo.annotations.push({ type: 'D5 API status', description: String(status) });
    expect([403, 404], 'denied or not found').toContain(status);
    const title = status === 404 ? 'Project not found' : 'Unable to load project';
    await expect(page.getByRole('heading', { name: title, exact: true })).toBeVisible();
    await expect(page.locator('#project-title')).toHaveCount(0);
    console.log(`[info] D5: unknown id -> API ${status}, UI "${title}"`);
  });

  await tc('D6', 'a project the account is not a member of cannot be opened by URL', async () => {
    if (list.some((p) => p.id.toLowerCase() === NON_MEMBER_PROJECT_ID)) return { skipped: `the account is a member of ${NON_MEMBER_PROJECT_NAME}` };
    const r = page.waitForResponse(isApiGet(`/api/projects/${NON_MEMBER_PROJECT_ID}`));
    await page.goto(`/projects/${NON_MEMBER_PROJECT_ID}`);
    const status = (await r).status();
    testInfo.annotations.push({ type: 'D6 API status', description: String(status) });
    expect([403, 404], 'denied').toContain(status);
    await expect(page.getByRole('heading', { name: /^(Project not found|Unable to load project)$/ })).toBeVisible();
    await expect(page.getByText(NON_MEMBER_PROJECT_NAME, { exact: true })).toHaveCount(0);
    console.log(`[info] D6: non-member id -> API ${status}`);
  });

  await finish(page, realGuard, pageErrors);
});

test('PM-A7 Reviewer permissions: no create, edit or delete anywhere', async ({ page, realGuard }, testInfo) => {
  const tc = cases(testInfo);
  const pageErrors = collectPageErrors(page);
  await realLogin(page);
  const list = await openProjects(page);
  const target = list[0];
  const u = ui(page);

  const menuItems = async (trigger: string) => {
    const button = page.getByRole('button', { name: trigger, exact: true }).first();
    await button.click();
    const menu = page.getByRole('menu', { name: trigger, exact: true });
    await expect(menu).toBeVisible();
    const items = (await menu.getByRole('menuitem').allInnerTexts()).map((s) => s.trim());
    await page.keyboard.press('Escape');
    await expect(menu).toHaveCount(0);
    return items;
  };

  await tc('P1', 'the Projects page has no "New Project" button', async () => {
    await expect(u.count).toBeVisible();
    await expect(u.newProject).toHaveCount(0);
  });

  await tc('P2', 'the card "⋯" menu offers no Edit or Delete', async () => {
    expect(await menuItems(`Actions for ${target.name}`)).toEqual(REVIEWER_MENU);
  });

  await tc('P3', 'the table "⋯" menu offers no Edit or Delete', async () => {
    await u.tableView.click();
    expect(await menuItems(`Actions for ${target.name}`)).toEqual(REVIEWER_MENU);
    await u.cardView.click();
  });

  await tc('P4', 'the overview has no "Edit Project" button and its menu offers no Edit or Delete', async () => {
    await page.getByRole('link', { name: target.name, exact: true }).click();
    await expect(page.getByRole('heading', { level: 1, name: target.name, exact: true })).toBeVisible();
    await expect(page.getByRole('link', { name: 'Edit Project' })).toHaveCount(0);
    expect(await menuItems('More project actions')).toEqual(REVIEWER_MENU.filter((i) => i !== 'Open project'));
  });

  await tc('P5', '/projects/new by URL shows "no access" and no form', async () => {
    await page.goto('/projects/new');
    await expect(page.getByRole('heading', { name: "You don't have access to this page" })).toBeVisible();
    await expect(page.getByText('Only administrators and business analysts can create projects.')).toBeVisible();
    await expect(page.getByLabel(/Project name/)).toHaveCount(0);
    await expect(page.getByRole('button', { name: /Create Project|Next/ })).toHaveCount(0);
    await page.getByRole('link', { name: 'Back to projects' }).click();
    await expect(u.heading).toBeVisible();
  });

  await tc('P6', '/projects/{id}/edit by URL shows "no access" and no form', async () => {
    await page.goto(`/projects/${target.id}/edit`);
    await expect(page.getByRole('heading', { name: "You don't have access to this page" })).toBeVisible();
    await expect(page.getByText('Only administrators and business analysts can edit projects.')).toBeVisible();
    await expect(page.getByLabel(/Project name/)).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Save Changes' })).toHaveCount(0);
  });

  await tc('P7', 'the Reviewer session never sent a project write', async () => {
    expect(realGuard.apiRequests.filter((r) => /^(POST|PUT|PATCH|DELETE) \/api\/projects/.test(r))).toEqual([]);
  });

  await finish(page, realGuard, pageErrors);
});
