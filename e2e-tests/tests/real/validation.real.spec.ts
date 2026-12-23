import type { Page, Response } from '@playwright/test';
import { test, expect, API_ORIGIN, LOGIN_PATH } from '../support/realGuard';

/**
 * REAL E2E test of the Validation stage page, read-only: real login (Reviewer), then Nurse Visit Scheduler's
 * Validation page against the running frontend, API and database. Nothing is mocked.
 *
 * Read-only by construction:
 *  - the guard (realGuard) lets through only the login POST and GETs, and stops the test at the first other write;
 *  - the account must be a Reviewer and nothing else, checked BEFORE the project opens. On Validation a Reviewer
 *    cannot answer questions, run the quality check, start extraction or generate missing artifacts;
 *  - NEVER clicked: Detect conflicts (a Reviewer may run it; it calls the AI and records findings), Submit answer,
 *    Not applicable, Generate Missing…, Attach the original…, any approve/submit action, Ask Copilot, Next step.
 *    Only clicked: sign in, navigation links, the stage-intro toggle, Re-check (a GET), a source tab, a question's
 *    source link (GETs) and the viewer's Close button.
 *
 * Each case (V1–V12, V7b) is reported as PASS, FAIL or SKIPPED (a data-dependent branch that cannot be checked on
 * the current data). SKIPPED is never PASS. Results go to the console and the test's annotations.
 *
 * Needs E2E_EMAIL and E2E_PASSWORD (environment or gitignored e2e-tests/.env). Never printed.
 */

const PROJECT_ID = '39dc2184-fe58-4381-89d4-753685077a84';
const PROJECT_NAME = 'Nurse Visit Scheduler & Route Planner';
const SESSION_KEY = 'aireap.auth';
const FR = 0;
const NFR = 1;

type Outcome = { skipped: string } | void;

interface Seen {
  method: string;
  path: string;
  search: string;
  status: number;
  response: Response;
}

/** Every API response, in order. Only method, path, query and status are kept (never bodies or headers). */
function recordApi(page: Page): Seen[] {
  const seen: Seen[] = [];
  page.on('response', (r) => {
    const url = new URL(r.url());
    if (url.origin !== API_ORIGIN) return;
    seen.push({ method: r.request().method(), path: url.pathname, search: url.search, status: r.status(), response: r });
  });
  return seen;
}

const statTile = (page: Page, label: string) =>
  page.locator('.stat-tile').filter({ has: page.locator('.stat-label', { hasText: new RegExp(`^${label}$`) }) }).locator('.stat-value');

const plural = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`;

test.use({ trace: 'off', video: 'off', screenshot: 'off' });

test('real read-only: Validation page of Nurse Visit (V1–V12, V7b)', async ({ page, realGuard }, testInfo) => {
  const email = process.env.E2E_EMAIL;
  const password = process.env.E2E_PASSWORD;
  if (!email || !password) throw new Error('E2E_EMAIL and E2E_PASSWORD must be set (environment or e2e-tests/.env).');

  const pageErrors: string[] = [];
  page.on('pageerror', (e) => pageErrors.push(e.message));
  const seen = recordApi(page);

  const results: [string, string][] = [];
  const report = (id: string, result: string) => {
    results.push([id, result]);
    testInfo.annotations.push({ type: `case ${id}`, description: result });
    console.log(`[case] ${id}: ${result}`);
  };
  /** Runs one case as a step: PASS, SKIPPED (with the reason) or FAIL (then the test stops). */
  const tc = async (id: string, title: string, body: () => Promise<Outcome>) => {
    try {
      const outcome = await test.step(`${id}. ${title}`, body);
      report(id, outcome && 'skipped' in outcome ? `SKIPPED — ${outcome.skipped}` : 'PASS');
    } catch (e) {
      report(id, 'FAIL');
      throw e;
    }
  };

  /** The latest 200 GET response whose path matches (and, if given, whose query matches), as JSON. */
  const latestJson = async <T,>(path: RegExp, search: (s: string) => boolean = () => true): Promise<{ status: number; body: T | null }> => {
    let hit: Seen | undefined;
    await expect
      .poll(() => (hit = [...seen].reverse().find((s) => s.method === 'GET' && path.test(s.path) && search(s.search))) !== undefined, {
        message: `a GET ${path} response arrives`,
      })
      .toBe(true);
    const status = hit!.status;
    return { status, body: status === 200 ? ((await hit!.response.json()) as T) : null };
  };
  const countOf = (path: RegExp) => seen.filter((s) => s.method === 'GET' && path.test(s.path)).length;

  const validationPath = `/projects/${PROJECT_ID}/validation`;
  const section = (id: string) => page.locator(`#${id}`);

  // ---------------------------------------------------------------------------------------------------------- V1
  await tc('V1', 'real login (one attempt) and the account is exactly a Reviewer', async () => {
    await page.goto('/login');
    await expect(page.getByRole('heading', { name: 'Sign in to your account' })).toBeVisible();
    await page.getByLabel('Email address').fill(email);
    await page.getByLabel('Password', { exact: true }).fill(password);
    await page.getByLabel('Remember me').uncheck();
    const loginResponse = page.waitForResponse((r) => r.url() === `${API_ORIGIN}${LOGIN_PATH}` && r.request().method() === 'POST');
    await page.getByRole('button', { name: 'Sign in to Dashboard' }).click();
    // Stop on any failure: retrying could trip the server's failed-login throttle.
    expect((await loginResponse).status(), 'real login returns 200').toBe(200);
    expect(realGuard.loginRequests()).toBe(1);

    const stored = await page.evaluate((key) => {
      const raw = sessionStorage.getItem(key);
      return raw ? { roles: (JSON.parse(raw) as { roles?: unknown }).roles } : null;
    }, SESSION_KEY);
    expect(stored, 'session stored in sessionStorage').not.toBeNull();
    expect(stored!.roles, 'the E2E account has the Reviewer role only').toEqual(['Reviewer']);
    expect(await page.evaluate((key) => localStorage.getItem(key), SESSION_KEY), 'nothing persisted to localStorage').toBeNull();
    await expect(page).toHaveURL(/\/dashboard$/);
  });

  // ---------------------------------------------------------------------------------------------------------- V2
  await tc('V2', 'open Validation from the Nurse Visit project page', async () => {
    await page.getByRole('link', { name: 'Projects', exact: true }).first().click();
    await expect(page.getByRole('heading', { level: 1, name: 'Projects' })).toBeVisible();
    await page.getByRole('link', { name: PROJECT_NAME, exact: true }).click();
    await expect(page.getByRole('heading', { level: 1, name: PROJECT_NAME })).toBeVisible();

    await page.locator(`a[href^="${validationPath}"]`).first().click();
    await expect(page).toHaveURL(new RegExp(`${validationPath}(\\?.*)?$`, 'i'));
    await expect(page.getByRole('heading', { level: 1, name: 'Validation', exact: true })).toBeVisible();
    await expect(page.locator('.stage-header-summary')).toHaveText('Resolve questions, conflicts and quality issues.');
    // A Reviewer gets no quality-check button (Administrator / BusinessAnalyst only).
    await expect(page.getByRole('button', { name: 'Analyze quality' })).toHaveCount(0);
  });

  // ---------------------------------------------------------------------------------------------------------- V3
  await tc('V3', 'stage header badge and the "What happens in this stage?" panel', async () => {
    await expect(page.locator('.stage-header-eyebrow')).toContainText('Stage 3 of');
    await expect(page.locator('.phase-badge')).toHaveText(/^Project is in .+ · (This page is for the current stage|This page supports .+)$/);

    const toggle = page.getByRole('button', { name: 'What happens in this stage?' });
    const initial = (await toggle.getAttribute('aria-expanded')) === 'true';
    const body = page.locator('.stage-intro-body');
    if (!initial) {
      await toggle.click();
      await expect(toggle).toHaveAttribute('aria-expanded', 'true');
    }
    await expect(body).toBeVisible();
    await expect(body.locator('.stage-intro-list li')).toHaveText([
      'Answer open clarification questions',
      'Review potential conflicts between requirements',
      'Run a quality check and act on its findings',
    ]);
    await toggle.click();
    await expect(toggle).toHaveAttribute('aria-expanded', 'false');
    await expect(body).toBeHidden();
    if (initial) {
      // Leave it as it was.
      await toggle.click();
      await expect(toggle).toHaveAttribute('aria-expanded', 'true');
    }
  });

  // ---------------------------------------------------------------------------------------------------------- V4
  await tc('V4', 'readiness pill and tiles match the real API data', async () => {
    await page.waitForLoadState('networkidle');
    const dashboard = await latestJson<Record<string, number>>(new RegExp(`^/api/projects/${PROJECT_ID}/dashboard$`, 'i'));
    const artifacts = await latestJson<{ artifactType: number }[]>(new RegExp(`^/api/projects/${PROJECT_ID}/artifacts$`, 'i'), (s) => s === '');
    expect(dashboard.status, 'dashboard GET').toBe(200);
    expect(artifacts.status, 'project artifacts GET').toBe(200);
    const d = dashboard.body!;
    const requirements = artifacts.body!.filter((a) => a.artifactType === FR || a.artifactType === NFR).length;

    await expect(page.locator('section.readiness')).toBeVisible();
    await expect(statTile(page, 'Requirements checked')).toHaveText(String(requirements));
    await expect(statTile(page, 'Approved')).toHaveText(String(d.approvedCount));
    await expect(statTile(page, 'Awaiting review')).toHaveText(String(d.pendingReviewCount));
    await expect(statTile(page, 'Rejected')).toHaveText(String(d.rejectedCount));
    await expect(statTile(page, 'Open clarifications')).toHaveText(String(d.openClarificationCount));

    const expected =
      requirements === 0
        ? 'Not started'
        : d.openClarificationCount + d.pendingReviewCount + d.rejectedCount > 0
          ? 'Needs attention'
          : 'Ready for design';
    await expect(page.locator('section.readiness .status-pill')).toHaveText(expected);
    console.log(`[data] requirements=${requirements} approved=${d.approvedCount} awaiting=${d.pendingReviewCount} rejected=${d.rejectedCount} openCQ=${d.openClarificationCount} readiness="${expected}"`);
  });

  // ---------------------------------------------------------------------------------------------------------- V5
  await tc('V5', 'stage gaps panel, and Re-check reads the lifecycle again (GET only)', async () => {
    const heading = page.locator('#stage-gaps-validation');
    await expect(heading).toHaveText(/^(Needs attention|What this stage still needs|Nothing outstanding)$/);
    // A Reviewer may not generate anything: no "Generate Missing …" control anywhere on the page.
    await expect(page.getByRole('button', { name: /^Generate Missing/ })).toHaveCount(0);

    const lifecycle = new RegExp(`^/api/projects/${PROJECT_ID}/lifecycle$`, 'i');
    const before = countOf(lifecycle);
    const recheck = page.getByRole('button', { name: 'Re-check', exact: true });
    await expect(recheck).toBeEnabled();
    const next = page.waitForResponse((r) => r.request().method() === 'GET' && lifecycle.test(new URL(r.url()).pathname));
    await recheck.click();
    expect((await next).status(), 'lifecycle GET after Re-check').toBe(200);
    expect(countOf(lifecycle)).toBeGreaterThan(before);
    await expect(page.getByRole('button', { name: 'Re-check', exact: true })).toBeEnabled();
    await expect(heading).toHaveText(/^(Needs attention|What this stage still needs|Nothing outstanding)$/);
  });

  // Source tabs: the page lists only working sources (version 1), in API order.
  const sourcesRes = await latestJson<{ id: string; versionNumber?: number | null }[]>(new RegExp(`^/api/projects/${PROJECT_ID}/requirement-sources$`, 'i'));
  expect(sourcesRes.status, 'requirement sources GET').toBe(200);
  const working = sourcesRes.body!.filter((s) => (s.versionNumber ?? 1) <= 1);
  const tabs = page.getByRole('tablist', { name: 'Requirement sources' }).getByRole('tab');
  const selectedSourceId = async () => {
    const n = await tabs.count();
    for (let i = 0; i < n; i += 1) if ((await tabs.nth(i).getAttribute('aria-selected')) === 'true') return working[i].id;
    throw new Error('no source tab is selected');
  };

  /** Checks the clarification section against the API for the selected source. */
  const checkQuestions = async (sourceId: string) => {
    const res = await latestJson<{ data: { clarificationStatus: string } }[]>(new RegExp(`^/api/requirement-sources/${sourceId}/clarification-questions$`, 'i'));
    expect(res.status, 'clarification questions GET').toBe(200);
    const questions = res.body!;
    const open = questions.filter((q) => q.data.clarificationStatus === 'Open').length;
    if (questions.length === 0) {
      await expect(page.getByRole('heading', { name: 'No clarification questions' })).toBeVisible();
      await expect(section('sec-clarifications')).toHaveCount(0);
    } else {
      const sec = section('sec-clarifications');
      await expect(sec.locator('.gen-title')).toHaveText('Clarification questions');
      await expect(sec.locator('.gen-section-head .req-count')).toHaveText(String(questions.length));
      await expect(sec.locator('.gen-section-head .gen-summary')).toHaveText(open > 0 ? `${open} open` : 'All addressed');
      await expect(sec.locator('.cq-card')).toHaveCount(questions.length);
      const groups: [string, string][] = [
        ['Open', 'Open'],
        ['Answered', 'Answered'],
        ['Resolved', 'Resolved'],
        ['NotApplicable', 'Not applicable'],
      ];
      const present = groups.map(([s, label]) => ({ label, n: questions.filter((q) => q.data.clarificationStatus === s).length })).filter((g) => g.n > 0);
      if (present.length > 1) {
        await expect(sec.locator('.gen-group')).toHaveCount(present.length);
        for (const [i, g] of present.entries()) {
          await expect(sec.locator('.gen-group').nth(i).locator('.gen-group-title')).toHaveText(g.label);
          await expect(sec.locator('.gen-group').nth(i).locator('.gen-group-count')).toHaveText(plural(g.n, 'question', 'questions'));
        }
      }
    }
    return { total: questions.length, open };
  };

  let firstSourceId = '';

  // ---------------------------------------------------------------------------------------------------------- V7
  await tc('V7', 'clarification questions match the API; no answer controls for a Reviewer', async () => {
    firstSourceId = await selectedSourceId();
    const { total, open } = await checkQuestions(firstSourceId);
    console.log(`[data] source tab 1: questions=${total} open=${open}`);
    await expect(page.locator('textarea[aria-label^="Answer for"]')).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Submit answer', exact: true })).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Not applicable', exact: true })).toHaveCount(0);
  });

  // --------------------------------------------------------------------------------------------------------- V7b
  await tc('V7b', "open a question's source passage in the viewer (GETs only), then close it", async () => {
    const links = page.locator('#sec-clarifications .cq-source');
    if ((await links.count()) === 0) return { skipped: 'no clarification question on this source has a source link' };
    let link = page.locator('#sec-clarifications .cq-source:visible').first();
    if ((await link.count()) === 0) {
      // Its group is collapsed: open the group (display only).
      await page.locator('#sec-clarifications .gen-group').filter({ has: page.locator('.cq-source') }).first().locator('.gen-group-toggle').click();
      link = page.locator('#sec-clarifications .cq-source:visible').first();
    }
    const sourceGet = page.waitForResponse((r) => r.request().method() === 'GET' && /^\/api\/requirement-sources\/[^/]+$/i.test(new URL(r.url()).pathname));
    await link.click();
    const dialog = page.getByRole('dialog');
    await expect(dialog).toBeVisible();
    expect((await sourceGet).status(), 'source GET for the viewer').toBe(200);
    await expect(dialog.getByRole('heading', { level: 2 })).not.toBeEmpty();
    await page.waitForLoadState('networkidle');
    await expect(dialog.locator('.src-viewer-failed')).toHaveCount(0);
    const original = [...seen].reverse().find((s) => /\/original$/i.test(s.path));
    if (original) console.log(`[data] original document GET status=${original.status}`);
    await dialog.locator('.dialog-footer').getByRole('button', { name: 'Close', exact: true }).click();
    await expect(page.getByRole('dialog')).toHaveCount(0);
  });

  // ---------------------------------------------------------------------------------------------------------- V8
  await tc('V8', 'Held for review section is read-only and matches its count', async () => {
    const analysis = await latestJson<unknown>(new RegExp(`^/api/requirement-sources/${firstSourceId}/analysis$`, 'i'));
    if (analysis.status !== 200) return { skipped: `no stored analysis for this source (GET returned ${analysis.status})` };
    const sec = section('sec-held-for-review');
    await expect(sec.locator('.gen-title')).toHaveText('Held for review');
    const n = Number(await sec.locator('.gen-section-head .req-count').textContent());
    if (n === 0) {
      await expect(sec.getByRole('heading', { name: 'Nothing held for review' })).toBeVisible();
    } else {
      await expect(sec.locator('.held-card')).toHaveCount(n);
      await expect(sec.locator('.held-card .held-tag')).toHaveText(Array(n).fill('Not a clarification question'));
    }
    await expect(sec.locator('textarea')).toHaveCount(0);
    console.log(`[data] held for review=${n}`);
  });

  // ---------------------------------------------------------------------------------------------------------- V9
  await tc('V9', 'conflict panel is shown; Detect conflicts is NOT clicked', async () => {
    const sec = section('sec-consistency');
    await expect(sec.getByRole('heading', { level: 2, name: 'Duplicate & Conflict Detection' })).toBeVisible();
    await expect(sec.getByRole('button', { name: 'Detect conflicts', exact: true })).toBeEnabled();
    await expect(sec.locator('.conflict-findings')).toHaveCount(0);
    expect(seen.some((s) => /detect-conflicts/i.test(s.path)), 'no conflict detection request').toBe(false);
  });

  // --------------------------------------------------------------------------------------------------------- V10
  await tc('V10', 'planned "Completeness checks & AI suggestions" card', async () => {
    const card = page.locator('.planned-card').filter({ has: page.getByRole('heading', { name: 'Completeness checks & AI suggestions' }) });
    await expect(card).toBeVisible();
    await expect(card.locator('.nav-badge-planned')).toHaveText('Planned');
    await expect(card.locator('.planned-items li')).toHaveText(['Coverage of expected requirement categories', 'Suggested wording improvements', 'Readiness scoring']);
  });

  // ---------------------------------------------------------------------------------------------------------- V6
  await tc('V6', 'source tabs: one per working source, one selected, switching loads (GETs only)', async () => {
    await expect(tabs).toHaveCount(working.length);
    await expect(tabs.and(page.locator('[aria-selected="true"]'))).toHaveCount(1);
    console.log(`[data] working sources=${working.length}`);
    if (working.length < 2) return { skipped: `only ${working.length} source, so switching tabs cannot be tested (tab count and selection checked)` };

    const idx = working.findIndex((s) => s.id === firstSourceId);
    const target = idx === 0 ? 1 : 0;
    const otherId = working[target].id;
    const cq = page.waitForResponse((r) => r.request().method() === 'GET' && new URL(r.url()).pathname.toLowerCase() === `/api/requirement-sources/${otherId}/clarification-questions`.toLowerCase());
    await tabs.nth(target).click();
    expect((await cq).status()).toBe(200);
    await expect(tabs.nth(target)).toHaveAttribute('aria-selected', 'true');
    await page.waitForLoadState('networkidle');
    const { total, open } = await checkQuestions(otherId);
    console.log(`[data] source tab ${target + 1}: questions=${total} open=${open}`);
  });

  // --------------------------------------------------------------------------------------------------------- V11
  await tc('V11', 'Previous stage → Analysis, Back → Validation; Next step points to Design (not opened)', async () => {
    await expect(page.locator('.stage-next-card')).toHaveAttribute('href', `/projects/${PROJECT_ID}/design`);
    await expect(page.locator('.stage-next-card')).toContainText('Design');

    const prev = page.locator('.stage-next-prev');
    await expect(prev).toContainText('Previous stage');
    await expect(prev).toContainText('Analysis');
    await prev.click();
    await expect(page).toHaveURL(new RegExp(`/projects/${PROJECT_ID}/analysis$`, 'i'));
    await expect(page.getByRole('heading', { level: 1, name: 'Analysis', exact: true })).toBeVisible();

    await page.goBack();
    await expect(page).toHaveURL(new RegExp(`${validationPath}(\\?.*)?$`, 'i'));
    await expect(page.getByRole('heading', { level: 1, name: 'Validation', exact: true })).toBeVisible();
    await expect(page.locator('section.readiness')).toBeVisible();

    // Let any delayed request show up; the guard stops it if it is a write.
    await page.waitForLoadState('networkidle');
    await page.waitForTimeout(3_000);
  });

  // --------------------------------------------------------------------------------------------------------- V12
  await tc('V12', 'nothing but the login POST and GETs was sent; no page errors', async () => {
    expect(realGuard.blockedWrites).toEqual([]);
    const nonGet = realGuard.apiRequests.filter((r) => !r.startsWith('GET ') && !r.startsWith('HEAD '));
    expect(nonGet, 'only the login POST').toEqual([`POST ${LOGIN_PATH}`]);
    expect(pageErrors, 'no uncaught page errors').toEqual([]);
  });

  console.log(`[summary] ${results.map(([id, r]) => `${id}=${r.split(' ')[0]}`).join(' ')}`);
});

