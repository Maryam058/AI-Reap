import type { Page, Locator } from '@playwright/test';
import { test, expect } from '../support/apiGuard';
import {
  nurseVisitResolver,
  BA_SESSION,
  PROJECT_ID,
  SOURCE_ID,
  SOURCE_FILE,
  COUNTS,
  FRS,
  NFRS,
  RACS,
  FR_1,
  FR_UNDER_REVIEW,
  FR_REJECTED,
  FR_DRAFT,
  NFR_1,
  RAC_ACCEPTED,
  SUG_UNCLEAR,
  SUG_PENDING,
  SUG_ACCEPTED,
  SUG_COVERED,
  US_1,
  AC_1,
  CQ_OPEN,
  DESIGN_1,
  DE_1,
  API_1,
  TASK_1,
  TC_1,
  TC_NFR,
  FRS_WITHOUT_STORY,
  SRS_IDS,
  expandCovers,
} from '../support/fixtures/nurseVisit';

/**
 * Phase 5: Nurse Visit Scheduler & Route Planner, read-only, against mocked data.
 *
 * The fixture follows the real project's structure: the committed Nurse Visit SRS and its recorded v6
 * extraction (43 FR, 14 NFR, 13 stated AC, 4 AI suggestions; see tests/support/fixtures/nurseVisit.ts).
 * Every backend GET is answered by the fixture and every write is blocked by the guard. After each test:
 *  - no write request was attempted (no POST/PUT/PATCH/DELETE, blocked or not);
 *  - every GET was answered by the fixture (no local 404 fallbacks);
 *  - no uncaught page error occurred.
 * State-changing controls (generate, upload, approve, reject, accept, submit, answer, ask, start, detect,
 * analyse) are asserted visible only: these tests never click them.
 */

test.use({ trace: 'off', video: 'off', screenshot: 'off' });

const P = `/projects/${PROJECT_ID}`;
const NAME = 'Nurse Visit Scheduler & Route Planner';

interface Watch {
  writes: string[];
  pageErrors: string[];
}
let watch: Watch;

test.beforeEach(async ({ page, apiGuard }) => {
  watch = { writes: [], pageErrors: [] };
  page.on('request', (r) => {
    if (r.method() !== 'GET' && r.method() !== 'HEAD' && r.method() !== 'OPTIONS') watch.writes.push(`${r.method()} ${new URL(r.url()).pathname}`);
  });
  page.on('pageerror', (e) => watch.pageErrors.push(e.message));
  apiGuard.setGetResolver(nurseVisitResolver);
  // Signed in as a Business Analyst (mock session; no login request is made).
  await page.goto('/login');
  await page.evaluate((s) => localStorage.setItem('aireap.auth', JSON.stringify(s)), BA_SESSION);
});

test.afterEach(async ({ apiGuard }) => {
  expect(watch.writes, 'no write request attempted').toEqual([]);
  expect(watch.pageErrors, 'no uncaught page errors').toEqual([]);
  expect(apiGuard.unstubbedGets, 'every GET answered by the fixture').toEqual([]);
});

const stageLink = (page: Page, n: number, name: string) => page.getByRole('navigation', { name: 'Project stages' }).getByRole('link', { name: new RegExp(`^Stage ${n} of 9: ${name},`) });
const stageHeading = (page: Page, name: string) => page.getByRole('heading', { level: 1, name, exact: true });
const card = (page: Page, a: { id: string }) => page.locator(`li#artifact-${a.id}`);
const cardToggle = (page: Page, a: { id: string }) => card(page, a).locator('.artifact-toggle');
const sectionButton = (page: Page, title: string, count: number) => page.getByRole('button', { name: new RegExp(`^${title}\\s*${count}$`) });
const statTile = (page: Page, label: string) => page.locator('.stat-tile').filter({ has: page.locator('.stat-label', { hasText: new RegExp(`^${label}$`) }) }).locator('.stat-value');
const projectLink = (page: Page, name: string) => page.getByRole('link', { name, exact: true });
const originalId = (a: { data: unknown }) => (a.data as { originalId: string }).originalId;

/** A state-changing control: must be on screen, and is never clicked by these tests. */
async function expectPresentNotClicked(control: Locator) {
  await expect(control).toBeVisible();
}

async function openStage(page: Page, segment: string, heading: string) {
  await page.goto(`${P}/${segment}`);
  await expect(stageHeading(page, heading)).toBeVisible();
}

// 41 FRs have no story (all but FR-001 and the rejected FR-005). A criterion is still needed only where no
// SRS-stated or accepted criterion covers the FR: 21 are covered by AC-01..13's "Covers" and one (GUI-RP-10)
// by the accepted RAC-014, leaving 19. So the checklist offers 41 stories + 19 criteria = 60.
const coveredIds = new Set([...RACS, RAC_ACCEPTED].flatMap((r) => (r.data as { coversSourceIds: string[] }).coversSourceIds));
const CRITERIA_NEEDED = FRS_WITHOUT_STORY.filter((f) => !coveredIds.has(originalId(f))).length;
const MISSING_TOTAL = FRS_WITHOUT_STORY.length + CRITERIA_NEEDED;

// ───────────────────────────────────────────────────────────────── A. Projects page and navigation
test.describe('A. Projects page and navigation', () => {
  test('A1. Projects page lists Nurse Visit with its stage, in card and table view', async ({ page }) => {
    await page.goto('/projects');
    await expect(page.getByRole('heading', { level: 1, name: 'Projects' })).toBeVisible();
    await expect(page.getByText('3 of 3 projects')).toBeVisible();
    for (const name of [NAME, 'Nurse Route Management', 'Triage Assessment Module']) await expect(projectLink(page, name)).toBeVisible();
    await expect(page.getByText('A two-screen, map-first Nurse Visit Scheduling tool: Visit Scheduler and Route Planner.')).toBeVisible();

    await page.getByRole('button', { name: 'Table view' }).click();
    await expect(page.getByRole('button', { name: 'Table view' })).toHaveAttribute('aria-pressed', 'true');
    const table = page.getByRole('main').getByRole('table');
    await expect(table.getByRole('row', { name: /Nurse Visit Scheduler & Route Planner.*Analysis.*Stage 3 of 8/ })).toBeVisible();
    await expect(table.getByRole('row', { name: /Nurse Route Management.*Design.*Stage 4 of 8/ })).toBeVisible();
    await page.getByRole('button', { name: 'Card view' }).click();
    await expect(page.getByRole('button', { name: 'Card view' })).toHaveAttribute('aria-pressed', 'true');
  });

  test('A2. search tells the two nurse projects apart and clears', async ({ page }) => {
    await page.goto('/projects');
    const search = page.getByRole('group', { name: 'Filter and sort projects' }).getByRole('searchbox', { name: 'Search projects' });
    await search.fill('nurse');
    await expect(page).toHaveURL(/[?&]q=nurse/);
    await expect(page.getByText('2 of 3 projects')).toBeVisible();
    await expect(projectLink(page, 'Triage Assessment Module')).toHaveCount(0);

    await search.fill('scheduler');
    await expect(page.getByText('1 of 3 projects')).toBeVisible();
    await expect(projectLink(page, NAME)).toBeVisible();
    await expect(projectLink(page, 'Nurse Route Management')).toHaveCount(0);

    await search.fill('zzz-no-match');
    await expect(page.getByText('No projects match')).toBeVisible();
    await page.getByRole('button', { name: 'Clear filters' }).click();
    await expect(search).toHaveValue('');
    await expect(page.getByText('3 of 3 projects')).toBeVisible();
  });

  test('A3. stage filter keeps only projects at Analysis', async ({ page }) => {
    await page.goto('/projects');
    const stage = page.getByRole('group', { name: 'Filter and sort projects' }).getByRole('combobox').filter({ has: page.locator('option', { hasText: 'All stages' }) });
    await stage.selectOption({ label: 'Analysis' });
    await expect(page.getByText('1 of 3 projects')).toBeVisible();
    await expect(projectLink(page, NAME)).toBeVisible();
    await stage.selectOption({ label: 'Design' });
    await expect(projectLink(page, 'Nurse Route Management')).toBeVisible();
    await expect(projectLink(page, NAME)).toHaveCount(0);
  });

  test('A4. the stage navigator reaches every stage, including AI Copilot and Review', async ({ page }) => {
    await openStage(page, 'gathering', 'Gathering');
    const stages: [number, string, string, string][] = [
      [2, 'Analysis', 'analysis', 'Analysis'],
      [3, 'Validation', 'validation', 'Validation'],
      [4, 'Design', 'design', 'Design'],
      [5, 'Development', 'development', 'Development'],
      [6, 'Testing', 'testing', 'Testing'],
      [7, 'Traceability', 'traceability', 'Traceability'],
      [8, 'AI Copilot', 'copilot', 'AI Copilot'],
      [9, 'Review', 'review', 'Review'],
      [1, 'Gathering', 'gathering', 'Gathering'],
    ];
    for (const [n, name, segment, heading] of stages) {
      await stageLink(page, n, name).click();
      await expect(page, `stage ${name}`).toHaveURL(new RegExp(`${P}/${segment}$`));
      await expect(stageHeading(page, heading)).toBeVisible();
    }
    // Statuses come from the mocked lifecycle (project at Analysis, which Analysis and Validation both serve).
    await expect(stageLink(page, 1, 'Gathering')).toHaveAccessibleName(/Completed/);
    await expect(stageLink(page, 2, 'Analysis')).toHaveAccessibleName(/In progress, current work/);
    await expect(stageLink(page, 3, 'Validation')).toHaveAccessibleName(/In progress, current work/);
    await expect(stageLink(page, 4, 'Design')).toHaveAccessibleName(/Not started/);
    await expect(stageLink(page, 8, 'AI Copilot')).toHaveAccessibleName(/Available anytime/);
    await expect(stageLink(page, 9, 'Review')).toHaveAccessibleName(/Available anytime/);
  });
});

// ───────────────────────────────────────────────────────────────── B. Overview
test.describe('B. Nurse Visit overview', () => {
  test('B1. overview shows the project, its lifecycle status and figures', async ({ page }) => {
    await page.goto('/projects');
    await projectLink(page, NAME).click();
    await expect(page).toHaveURL(new RegExp(`${P}$`));
    await expect(page.getByRole('heading', { level: 1, name: NAME })).toBeVisible();
    await expect(page.getByRole('heading', { name: 'The 9 stages of this project' })).toBeVisible();
    await expect(page.getByText('Status 3 of 8: Analysis')).toBeVisible();
    await expect(page.getByText('Owned by Business Analyst · next: Design')).toBeVisible();
    await expect(page.getByText(`${COUNTS.fr + COUNTS.nfr} requirements · 1 user story`)).toBeVisible();
    await expect(page.getByText(`2 test cases · 1/${COUNTS.fr} requirements tested`)).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Resolve 1 open clarification question' })).toBeVisible();
    await expect(page.getByText('Scheduling coordinators').first()).toBeVisible();
  });

  test('B2. lifecycle checklist is shown and offers no enabled lifecycle action', async ({ page }) => {
    await page.goto(P);
    await expect(page.getByText('Status 3 of 8: Analysis')).toBeVisible();
    for (const name of [/^Advance/, /^Submit for approval/, /^Approve stage/, /^Withdraw/, /^Roll back/]) {
      const control = page.getByRole('button', { name });
      if (await control.count()) await expect(control.first()).toBeDisabled();
    }
    await expect(page.getByText('Clarification questions answered').first()).toBeVisible();
    await expect(page.getByText('Every functional requirement has a story and acceptance criteria').first()).toBeVisible();
    await expectPresentNotClicked(page.getByRole('button', { name: `Generate Missing User Stories and Acceptance Criteria (${MISSING_TOTAL})` }).first());
  });
});

// ───────────────────────────────────────────────────────────────── C. Gathering and SRS
test.describe('C. Gathering and SRS', () => {
  test('C1. steps summarise the stakeholders and the source, and each tab opens', async ({ page }) => {
    await openStage(page, 'gathering', 'Gathering');
    const steps = page.getByRole('list', { name: 'Steps in this stage' });
    await expect(steps.getByRole('button', { name: /Record stakeholders.*3 recorded/ })).toBeVisible();
    await expect(steps.getByRole('button', { name: /Upload your SRS.*1 source added/ })).toBeVisible();
    await page.getByRole('tab', { name: 'Stakeholders' }).click();
    await expect(page).toHaveURL(/tab=stakeholders/);
    for (const s of ['Scheduling coordinators', 'Community nursing team', 'Release reviewers']) await expect(page.getByText(s)).toBeVisible();
    await page.getByRole('tab', { name: 'Members' }).click();
    await expect(page.getByText('Rafi Reviewer')).toBeVisible();
  });

  test('C2. the SRS tab shows the PDF source and its single version', async ({ page }) => {
    await page.goto(`${P}/gathering?tab=sources`);
    await expect(page.getByRole('tab', { name: SOURCE_FILE })).toBeVisible();
    await expect(page.getByRole('button', { name: 'SRS document & versions' })).toHaveAttribute('aria-expanded', 'true');
    await expect(page.locator('.srs-version-number', { hasText: 'Version 1' }).first()).toBeVisible();
    await expect(page.getByRole('button', { name: 'Upload as version 2' })).toBeDisabled();
  });

  test('C3. upload control stays idle; choosing a file enables Upload without sending it', async ({ page }) => {
    await page.goto(`${P}/gathering?tab=sources`);
    // The "Upload a document" option only: the SRS versions panel on this tab has its own .req-upload
    // ("Upload a new version"), which renders once the versions load, so an unscoped .req-upload is ambiguous.
    const upload = page
      .locator('.intake-option')
      .filter({ has: page.getByRole('heading', { name: 'Upload a document' }) })
      .locator('.req-upload');
    await expect(upload.locator('input[type="file"]')).toHaveAttribute('accept', '.txt,.pdf,.docx');
    await expect(upload.getByRole('button', { name: 'Upload', exact: true })).toBeDisabled();
    await upload.locator('input[type="file"]').setInputFiles({ name: 'Nurse_Visit_SRS_v2.pdf', mimeType: 'application/pdf', buffer: Buffer.from('%PDF-1.4 mock') });
    await expect(upload.getByText('Nurse_Visit_SRS_v2.pdf')).toBeVisible();
    await expectPresentNotClicked(upload.getByRole('button', { name: 'Upload', exact: true }));
    await expect(upload.getByRole('button', { name: 'Upload', exact: true })).toBeEnabled();
    expect(watch.writes).toEqual([]);
  });
});

// ───────────────────────────────────────────────────────────────── D. Analysis
test.describe('D. Analysis', () => {
  test('D1. extraction summary matches the SRS: 43 FR, 14 NFR, 13 AC and all 70 IDs cited', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    await expect(page.getByText(`${COUNTS.fr} FR · ${COUNTS.nfr} NFR · ${COUNTS.rac} AC`)).toHaveCount(2); // present and extracted
    await expect(page.getByText(`Every requirement ID in the source is cited (${SRS_IDS.length} IDs)`)).toBeVisible();
    await expect(sectionButton(page, 'Functional Requirements Extracted from SRS', COUNTS.fr)).toBeVisible();
    await expect(sectionButton(page, 'Non-Functional Requirements Extracted from SRS', COUNTS.nfr)).toBeVisible();
    await expect(sectionButton(page, 'Acceptance Criteria Extracted from SRS', COUNTS.rac)).toBeVisible();
    for (const [label, value] of [['Functional requirements', COUNTS.fr], ['Non-functional requirements', COUNTS.nfr], ['User stories', 1], ['Acceptance criteria', 1]] as const) {
      await expect(statTile(page, label), label).toHaveText(String(value));
    }
    // Every SRS family is present, each code paired with its SRS ID.
    for (const a of [FRS[0], FRS[7], FRS[22], FRS[30], FRS[40], NFRS[13]]) await expect(card(page, a), a.code).toContainText(`${a.code}${originalId(a)}`);
  });

  test('D2. FR card opens to the SRS wording, written priority, section and actor', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    await cardToggle(page, FR_1).click();
    await expect(cardToggle(page, FR_1)).toHaveAttribute('aria-expanded', 'true');
    const fr = card(page, FR_1);
    await expect(fr).toContainText('Extracted from SRS · GUI-SH-01');
    await expect(fr).toContainText('The app shall open with the title "Nurse Visit Scheduling", a wide layout and no visible left sidebar.');
    await expect(fr).toContainText('3.1 Application shell and preferences');
    await expect(fr).toContainText('Scheduling coordinator');
    await expect(fr).toContainText('Explicit in source');
    await cardToggle(page, FR_1).click();
    await expect(cardToggle(page, FR_1)).toHaveAttribute('aria-expanded', 'false');
  });

  test('D3. NFRs are grouped by category; an NFR keeps the SRS category beside the saved one; actions never used', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    // One group per saved category, sized from the v6 extraction (only the first starts open).
    const byCategory = new Map<string, number>();
    for (const n of NFRS) {
      const c = (n.data as { category: string }).category;
      byCategory.set(c, (byCategory.get(c) ?? 0) + 1);
    }
    for (const [category, n] of byCategory) {
      await expect(page.getByRole('button', { name: `Category ${category} ${n} requirement${n === 1 ? '' : 's'}` }), category).toBeVisible();
    }
    const deployability = NFRS.find((n) => originalId(n) === 'GUI-NF-10')!;
    await page.getByRole('button', { name: /^Category Maintainability / }).click();
    await cardToggle(page, deployability).click();
    const nfr = card(page, deployability);
    await expect(nfr).toContainText('Static asset URLs shall be relative so the app works under an IIS sub-path.');
    await expect(nfr).toContainText(/Category\s*Maintainability/i);
    await expect(nfr).toContainText(/Category as written\s*Deployability/i);
    await expectPresentNotClicked(nfr.getByRole('button', { name: 'Approve' }));
    await expectPresentNotClicked(nfr.getByRole('button', { name: 'Reject' }));
  });

  test('D4. stated acceptance criteria show their "Covers" cell and the IDs it verifies', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    for (const [rac, covers] of [[RACS[0], 'GUI-SH-01–03'], [RACS[3], 'GUI-VS-01–03, 14'], [RACS[9], 'GUI-RP-04, 06']] as const) {
      await cardToggle(page, rac).click();
      await expect(card(page, rac)).toContainText(covers);
      await expect(card(page, rac)).toContainText(expandCovers(covers).join(', '));
    }
    await expect(card(page, RACS[0])).toContainText('Opening the app shows the Visit Scheduler, top navigation with two items and no left sidebar.');
  });

  test('D5. status-count filters reflect the review state (38 draft, 1 in review, 3 approved, 1 rejected)', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    const visibleFr = () => page.locator('li.artifact-card:not([hidden])').locator('.artifact-toggle .code').filter({ hasText: /^FR-/ });
    const draftBucket = COUNTS.fr - 3 - 1 - 1; // AI Generated + Draft
    await expect(page.getByText(`${draftBucket} draft · 1 in review · 3 approved · 1 rejected`)).toBeVisible();

    const approved = page.getByRole('button', { name: '3 approved' }).first();
    await approved.click();
    await expect(approved).toHaveAttribute('aria-pressed', 'true');
    await expect(visibleFr()).toHaveText(['FR-001', 'FR-002', 'FR-003']);
    await approved.click();

    await page.getByRole('button', { name: '1 in review' }).first().click();
    await expect(visibleFr()).toHaveText([FR_UNDER_REVIEW.code]);
    await page.getByRole('button', { name: '1 in review' }).first().click();

    await page.getByRole('button', { name: '1 rejected' }).first().click();
    await expect(visibleFr()).toHaveText([FR_REJECTED.code]);
    await page.getByRole('button', { name: '1 rejected' }).first().click();

    await page.getByRole('button', { name: `${draftBucket} draft` }).first().click();
    await expect(visibleFr()).toHaveCount(draftBucket);
    await expect(visibleFr().first()).toHaveText(FR_DRAFT.code);
    await page.getByRole('button', { name: `${draftBucket} draft` }).first().click();
    await expect(visibleFr()).toHaveCount(COUNTS.fr);
  });

  test('D6. AI suggestions are kept apart in their four review states', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    await expect(page.getByText('Additional AI-generated requirements', { exact: true })).toBeVisible();
    await expect(sectionButton(page, 'Additional AI-Generated Non-Functional Requirements', 1)).toBeVisible();
    await expect(sectionButton(page, 'Requirements Needing Clarification', 2)).toBeVisible();
    await expect(sectionButton(page, 'AI-Generated — Not Added or Decided', 2)).toBeVisible();
    await expect(sectionButton(page, 'Accepted AI-Generated Requirements', 1)).toBeVisible();

    // Pending NFR suggestion: reason, gap and the SRS passage it relies on.
    const pending = page.locator('li.suggestion-card').filter({ hasText: SUG_PENDING.code });
    await expect(pending).toContainText('Missing quality attribute');
    await expect(pending).toContainText('Map performance is required but no measurable load-time target is stated.');
    await expect(pending).toContainText('under 3 seconds');
    for (const name of ['Accept', 'Reject']) await expectPresentNotClicked(pending.getByRole('button', { name, exact: true }));

    // Unclear suggestion sits with clarifications.
    await expect(page.locator('li.suggestion-card').filter({ hasText: SUG_UNCLEAR.code })).toContainText('Ambiguous requirement');

    // Accepted suggestion became RAC-014, listed apart from the SRS's own criteria.
    const accepted = card(page, RAC_ACCEPTED);
    await expect(accepted).toContainText(`AI-generated · accepted (${SUG_ACCEPTED.code}) · not stated in SRS`);
    await expect(accepted).toContainText('GUI-RP-10');
    await expect(page.getByText('1 already covered · 1 accepted · 0 rejected')).toBeVisible();
  });

  test('D7. a suggestion already covered names the requirement that covers it', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    await page.getByRole('button', { name: /Already covered by an extracted requirement/ }).click();
    const covered = page.locator('li.suggestion-card').filter({ hasText: SUG_COVERED.code });
    await expect(covered).toBeVisible();
    await expect(covered).toContainText('Already covered by FR-009 (GUI-VS-02): the requirement uses the same wording.');
  });

  test('D8. "History & links" on FR-001 lists its story, task and test', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    await cardToggle(page, FR_1).click();
    const fr = card(page, FR_1);
    await fr.getByRole('button', { name: 'History & links' }).click();
    await expect(fr).toContainText('Related artifacts');
    await expect(fr).toContainText(`(${US_1.code} derived from this)`);
    await expect(fr).toContainText(`(${TASK_1.code} implements this)`);
    await expect(fr).toContainText(`(this tested by ${TC_1.code})`);
  });

  test('D9. missing-artifact indicators count stories and uncovered criteria; generation is never started', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    expect(MISSING_TOTAL).toBe(60);
    const missing = page.getByRole('button', { name: `Generate Missing User Stories and Acceptance Criteria (${MISSING_TOTAL})` });
    await expect(missing).toHaveCount(2);
    await expectPresentNotClicked(missing.first());
    await expect(page.getByText(`${COUNTS.fr} functional requirements · ${CRITERIA_NEEDED} without acceptance criteria · 22 covered by acceptance criteria stated in the SRS · 1 with user-story acceptance criteria · 1 rejected`)).toBeVisible();
    // Criteria wait for stories: none can be generated yet.
    await expect(page.getByRole('button', { name: 'Generate Missing Acceptance Criteria (0)' })).toBeDisabled();
    for (const name of [/^Regenerate analysis$/, /^Extract requirements \(FR \/ NFR \/ AC\)/, /^Generate user stories/, /^Extract business rules/]) {
      await expectPresentNotClicked(page.getByRole('button', { name }));
    }
    await cardToggle(page, FRS[1]).click();
    await expectPresentNotClicked(card(page, FRS[1]).getByRole('button', { name: 'Generate User Story' }));
  });
});

// ───────────────────────────────────────────────────────────────── E. Validation
test.describe('E. Validation', () => {
  test('E1. readiness figures and the open clarification question', async ({ page }) => {
    await openStage(page, 'validation', 'Validation');
    await expect(page.locator('.readiness .status-pill')).toHaveText('Needs attention');
    for (const [label, value] of [['Requirements checked', COUNTS.fr + COUNTS.nfr], ['Approved', COUNTS.approved], ['Awaiting review', 1], ['Rejected', 1], ['Open clarifications', 1]] as const) {
      await expect(page.locator('.readiness .stat-tile').filter({ hasText: label }).locator('.stat-value'), label).toHaveText(String(value));
    }
    await expect(sectionButton(page, 'Clarification questions', 2)).toBeVisible();
    await expect(page.getByText((CQ_OPEN.data as { question: string }).question)).toBeVisible();
    await expect(page.locator('li', { hasText: CQ_OPEN.code }).getByText('Missing information', { exact: true })).toBeVisible();
    await expectPresentNotClicked(page.getByRole('button', { name: 'Submit answer' }));
    await expectPresentNotClicked(page.getByRole('button', { name: 'Not applicable' }));
  });

  test('E2. Validation lists the checks it owns: open questions and the quality run', async ({ page }) => {
    await openStage(page, 'validation', 'Validation');
    await expect(page.getByRole('heading', { name: 'What this stage still needs' })).toBeVisible();
    await expect(page.getByText('Clarification questions answered').first()).toBeVisible();
    await expect(page.getByText('Quality analysis run').first()).toBeVisible();
    // Story-chain and FR approval belong to Analysis, not Validation.
    await expect(page.getByText('Every functional requirement has a story and acceptance criteria')).toHaveCount(0);
    await expectPresentNotClicked(page.getByRole('button', { name: 'Analyze quality' }));
    await expectPresentNotClicked(page.getByRole('button', { name: 'Detect conflicts' }));
  });
});

// ───────────────────────────────────────────────────────────────── F. Design, Development, Testing
test.describe('F. Design, Development and Testing', () => {
  test('F1. Design shows the solution design, data entity and API specification', async ({ page }) => {
    await openStage(page, 'design', 'Design');
    await expect(sectionButton(page, 'Solution Design', 1)).toBeVisible();
    await expect(sectionButton(page, 'Data Entities', 1)).toBeVisible();
    await expect(sectionButton(page, 'API Specifications', 1)).toBeVisible();
    await expect(card(page, DESIGN_1)).toContainText('Leaflet map component');
    await expect(card(page, DE_1)).toContainText('TimeWindowStart');
    await expect(card(page, API_1)).toContainText('/visits?date={date}');
    await expectPresentNotClicked(card(page, DESIGN_1).getByRole('button', { name: 'Record review' }));
    await expectPresentNotClicked(card(page, DESIGN_1).getByRole('button', { name: 'Submit for review' }));
  });

  test('F2. Development groups the task under FR-001', async ({ page }) => {
    await openStage(page, 'development', 'Development');
    await expect(sectionButton(page, 'Implementation Tasks', 1)).toBeVisible();
    await expect(page.getByRole('button', { name: /^FR-001 The app shall open with the title "Nurse…\s*1 task$/ })).toBeVisible();
    await expect(card(page, TASK_1)).toContainText('collapse the sidebar');
    await expect(card(page, TASK_1)).toContainText('Frontend');
  });

  test('F3. Testing shows QA status and coverage for an FR and an NFR test', async ({ page }) => {
    await openStage(page, 'testing', 'Testing');
    await expect(page.getByText('0 / 2 passed by QA')).toBeVisible();
    await expect(page.getByText('Needs approval: 2')).toBeVisible();
    await expect(statTile(page, 'Test cases')).toHaveText('2');
    await expect(statTile(page, 'Requirements with tests')).toHaveText(`1 / ${COUNTS.fr}`);
    await expect(page.getByRole('button', { name: new RegExp(`^${NFR_1.code} .*1 test case$`) })).toBeVisible();
    await expect(card(page, TC_1)).toContainText('Title "Nurse Visit Scheduling", wide layout, no visible left sidebar.');
    await expect(card(page, TC_NFR)).toContainText('Each main task is one click from the toolbar.');
    for (const name of [/^Generate all test cases$/, /^Generate more$/]) await expectPresentNotClicked(page.getByRole('button', { name }).first());
  });

  test('F4. "Open TC-001" deep-links to the focused test case', async ({ page }) => {
    await openStage(page, 'testing', 'Testing');
    await page.getByRole('link', { name: `Open ${TC_1.code}` }).click();
    await expect(page).toHaveURL(new RegExp(`${P}/testing\\?source=${SOURCE_ID}&focus=${TC_1.id}$`));
    await expect(card(page, TC_1)).toBeInViewport();
  });
});

// ───────────────────────────────────────────────────────────────── G. Traceability and coverage
test.describe('G. Traceability and coverage', () => {
  test('G1. coverage gaps and the 43-row matrix; only FR-001 is traced end to end', async ({ page }) => {
    await openStage(page, 'traceability', 'Traceability');
    await expect(page.getByRole('heading', { name: 'Coverage gaps' })).toBeVisible();
    await expect(page.getByText(`${COUNTS.fr - 1} functional requirements have no user story:`)).toBeVisible();
    await expect(page.getByText(`${COUNTS.nfr - 1} of ${COUNTS.nfr} non-functional requirements not traced to any story, design, task or test:`)).toBeVisible();
    const matrix = page.getByRole('main').getByRole('table');
    await expect(matrix.getByRole('rowheader')).toHaveCount(COUNTS.fr);
    const fr1Row = matrix.getByRole('row').filter({ has: page.getByRole('rowheader', { name: new RegExp(`^${FR_1.code}`) }) });
    for (const a of [US_1, AC_1, DESIGN_1, DE_1, API_1, TASK_1, TC_1]) {
      await expect(fr1Row.locator('.trace-chip', { hasText: a.code }), a.code).toHaveAttribute('title', a.title);
    }
  });

  test('G2. "Only requirements with gaps" hides the fully traced FR-001', async ({ page }) => {
    await openStage(page, 'traceability', 'Traceability');
    const matrix = page.getByRole('main').getByRole('table');
    await page.getByLabel('Only requirements with gaps').check();
    await expect(matrix.getByRole('rowheader')).toHaveCount(COUNTS.fr - 1);
    await expect(matrix.getByRole('rowheader', { name: new RegExp(`^${FR_1.code} `) })).toHaveCount(0);
    await page.getByLabel('Only requirements with gaps').uncheck();
    await expect(matrix.getByRole('rowheader')).toHaveCount(COUNTS.fr);
  });
});

// ───────────────────────────────────────────────────────────────── H. Review and Copilot
test.describe('H. Review and Copilot', () => {
  test('H1. SDLC Review summarises the lifecycle so far (read-only)', async ({ page }) => {
    await openStage(page, 'review', 'Review');
    await expect(page.getByText('This page is read-only.', { exact: false })).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Lifecycle so far' })).toBeVisible();
    const metric = (label: string) => page.locator('.metric-card').filter({ has: page.getByText(label, { exact: true }) });
    await expect(metric('Total artifacts')).toContainText('85');
    await expect(metric('Requirements')).toContainText(`${COUNTS.fr} functional · ${COUNTS.nfr} non-functional · 0 business rules`);
    await expect(metric('Traceability coverage')).toContainText(`1 of ${COUNTS.fr} requirements traced`);
    await expect(page.getByRole('tab', { name: /Stages\s*3/ })).toBeVisible();
    await expect(page.getByRole('tab', { name: /Timeline\s*3/ })).toBeVisible();
    await expect(page.getByRole('tab', { name: new RegExp(`Traceability\\s*${COUNTS.fr}`) })).toBeVisible();
  });

  test('H2. Review stage list selects Analysis and shows its activity', async ({ page }) => {
    await openStage(page, 'review', 'Review');
    const stages = page.getByRole('navigation', { name: 'Lifecycle stages' });
    const analysis = stages.getByRole('button', { name: /Analysis/ });
    await expect(analysis).toContainText('75 created · 4 approvals · 1 AI ops');
    await analysis.click();
    await expect(page).toHaveURL(/[?&]stage=2/);
    await expect(analysis).toHaveAttribute('aria-pressed', 'true');
    await expect(page.locator('.rv-stage-detail')).toContainText(/Stage 3 of 8\s*Analysis/i);
  });

  test('H3. Review timeline lists the recorded events oldest first', async ({ page }) => {
    await page.goto(`${P}/review?tab=timeline`);
    await expect(page.getByRole('heading', { name: 'Project timeline' })).toBeVisible();
    await expect(page.getByText('3 events')).toBeVisible();
    // Each title shares its element with the stage label, so the order is checked on the panel's text.
    await expect(page.getByRole('tabpanel')).toContainText(
      new RegExp(`Project created[\\s\\S]*Requirement source added: ${SOURCE_FILE.replace('.', '\\.')}[\\s\\S]*Requirements extracted from the SRS`),
    );
  });

  test('H4. Copilot pre-fills a question from the link but never sends it', async ({ page }) => {
    await page.goto(`${P}/copilot?q=${encodeURIComponent('Which NFRs lack tests?')}`);
    await expect(stageHeading(page, 'AI Copilot')).toBeVisible();
    const box = page.getByRole('textbox', { name: 'Ask the project copilot' });
    await expect(box).toHaveValue('Which NFRs lack tests?');
    await expectPresentNotClicked(page.getByRole('button', { name: 'Ask', exact: true }));
    await expect(page.getByRole('button', { name: 'Ask', exact: true })).toBeEnabled();
    // Suggested questions send on click: shown only.
    await expectPresentNotClicked(page.getByLabel('Suggested questions').getByRole('button', { name: "What's still unresolved?" }));
    await page.waitForTimeout(500);
    expect(watch.writes).toEqual([]);
  });

  test('H5. Copilot question box: empty disables Ask; over the server limit shows an error', async ({ page }) => {
    await page.goto(`${P}/copilot`);
    const box = page.getByRole('textbox', { name: 'Ask the project copilot' });
    const ask = page.getByRole('button', { name: 'Ask', exact: true });
    await expect(box).toHaveValue('');
    await expect(ask).toBeDisabled();
    // The mocked limit is 500 characters (GET /copilot/limits).
    await box.fill('x'.repeat(501));
    await expect(page.locator('#copilot-q-length')).toBeVisible();
    await expect(box).toHaveAttribute('aria-invalid', 'true');
    await expect(ask).toBeDisabled();
    await box.fill('Which requirements are not yet approved?');
    await expect(page.locator('#copilot-q-length')).toHaveCount(0);
    await expect(ask).toBeEnabled();
  });

  test('H6. Copilot agent pipeline lists the six agents; no run is started', async ({ page }) => {
    await page.goto(`${P}/copilot?tab=pipeline`);
    await expect(page.getByRole('heading', { name: 'Agent pipeline' })).toBeVisible();
    await expect(page.getByText('Project lifecycle stage now: Analysis')).toBeVisible();
    await expect(page.getByText('No agent runs yet.')).toBeVisible();
    await expectPresentNotClicked(page.getByRole('button', { name: 'Start agent run' }));
  });

  test('H7. Copilot documents and audit trail load on request (GET only); upload is not used', async ({ page, apiGuard }) => {
    await page.goto(`${P}/copilot?tab=documents`);
    await page.getByRole('button', { name: 'Load documents' }).click();
    await expect(page.getByText('Scheduler_README.txt')).toBeVisible();
    await expect(page.getByText('4 chunks')).toBeVisible();
    await expectPresentNotClicked(page.getByRole('button', { name: 'Upload', exact: true }));

    await page.getByRole('tab', { name: 'AI audit trail' }).click();
    await page.getByRole('button', { name: 'Load audit trail' }).click();
    await expect(page.getByText('RequirementGeneration', { exact: true })).toBeVisible();
    await expect(page.getByText('RequirementAnalysis', { exact: true })).toBeVisible();
    expect(apiGuard.answeredGets).toContain(`/api/projects/${PROJECT_ID}/documents`);
    expect(apiGuard.answeredGets).toContain(`/api/projects/${PROJECT_ID}/ai-executions`);
  });
});
