import type { Page, Locator } from '@playwright/test';
import { test, expect } from '../support/apiGuard';
import {
  nurseRouteResolver,
  BA_SESSION,
  PROJECT_ID,
  SOURCE_ID,
  FR_1,
  FR_2,
  FR_3,
  NFR_1,
  NFR_2,
  RAC_1,
  US_1,
  AC_1,
  DESIGN_1,
  TASK_1,
  TEST_1,
} from '../support/fixtures/nurseRoute';

/**
 * Phase 4: Nurse Route Management project workflow, read-only, against mocked data.
 *
 * Every backend GET is answered from tests/support/fixtures/nurseRoute.ts (shapes from web/src/api/types.ts)
 * and every write is blocked by the guard. On top of the guard, each test checks afterwards that:
 *  - the page attempted no write at all (no POST/PUT/PATCH/DELETE request, blocked or not);
 *  - every GET was answered by the fixtures (deterministic: no local 404 fallbacks);
 *  - no uncaught page error occurred.
 * State-changing controls (generate, upload, approve, reject, submit, edit, comment, review, detect, analyse)
 * are asserted visible only: these tests never click them.
 */

test.use({ trace: 'off', video: 'off', screenshot: 'off' });

const P = `/projects/${PROJECT_ID}`;

interface Watch {
  writes: string[];
  pageErrors: string[];
  allowedMisses: Set<string>;
}
let watch: Watch;

test.beforeEach(async ({ page, apiGuard }) => {
  watch = { writes: [], pageErrors: [], allowedMisses: new Set() };
  page.on('request', (r) => {
    if (r.method() !== 'GET' && r.method() !== 'HEAD' && r.method() !== 'OPTIONS') watch.writes.push(`${r.method()} ${new URL(r.url()).pathname}`);
  });
  page.on('pageerror', (e) => watch.pageErrors.push(e.message));
  apiGuard.setGetResolver(nurseRouteResolver);
  // Signed in as a Business Analyst (mock session; no login request is made).
  await page.goto('/login');
  await page.evaluate((s) => localStorage.setItem('aireap.auth', JSON.stringify(s)), BA_SESSION);
});

test.afterEach(async ({ apiGuard }) => {
  expect(watch.writes, 'no write request attempted').toEqual([]);
  expect(watch.pageErrors, 'no uncaught page errors').toEqual([]);
  expect(apiGuard.unstubbedGets.filter((g) => !watch.allowedMisses.has(g)), 'every GET answered by fixtures').toEqual([]);
});

const stageLink = (page: Page, n: number, name: string) => page.getByRole('navigation', { name: 'Project stages' }).getByRole('link', { name: new RegExp(`^Stage ${n} of 9: ${name},`) });
const stageHeading = (page: Page, name: string) => page.getByRole('heading', { level: 1, name, exact: true });
const card = (page: Page, artifact: { id: string }) => page.locator(`li#artifact-${artifact.id}`);
const cardToggle = (page: Page, artifact: { id: string }) => card(page, artifact).locator('.artifact-toggle');

/** A state-changing control: must be on screen, and is never clicked by these tests. */
async function expectPresentNotClicked(control: Locator) {
  await expect(control).toBeVisible();
}

async function openStage(page: Page, segment: string, heading: string) {
  await page.goto(`${P}/${segment}`);
  await expect(stageHeading(page, heading)).toBeVisible();
}

// ───────────────────────────────────────────────────────────────── A. Project navigation
test.describe('A. Project navigation', () => {
  test('A1. Projects page lists the projects with their stage, in card and table view', async ({ page }) => {
    await page.goto('/projects');
    await expect(page.getByRole('heading', { level: 1, name: 'Projects' })).toBeVisible();
    await expect(page.getByText('2 of 2 projects')).toBeVisible();
    await expect(page.getByRole('link', { name: 'Nurse Route Management', exact: true })).toBeVisible();
    await expect(page.getByRole('link', { name: 'Ward Supply Tracker', exact: true })).toBeVisible();
    await expect(page.getByText('Plan and track daily home-visit routes for community nurses.')).toBeVisible();

    await page.getByRole('button', { name: 'Table view' }).click();
    await expect(page.getByRole('button', { name: 'Table view' })).toHaveAttribute('aria-pressed', 'true');
    const table = page.getByRole('main').getByRole('table');
    await expect(table.getByRole('row', { name: /Nurse Route Management.*Analysis.*Stage 3 of 8/ })).toBeVisible();
    await expect(table.getByRole('row', { name: /Ward Supply Tracker.*Requirements Gathering.*Stage 2 of 8/ })).toBeVisible();

    await page.getByRole('button', { name: 'Card view' }).click();
    await expect(page.getByRole('button', { name: 'Card view' })).toHaveAttribute('aria-pressed', 'true');
  });

  test('A2. search filters by name and description, shows an empty state, and clears', async ({ page }) => {
    await page.goto('/projects');
    const search = page.getByRole('group', { name: 'Filter and sort projects' }).getByRole('searchbox', { name: 'Search projects' });

    await search.fill('nurse');
    await expect(page).toHaveURL(/[?&]q=nurse/);
    await expect(page.getByText('1 of 2 projects')).toBeVisible();
    await expect(page.getByRole('link', { name: 'Nurse Route Management', exact: true })).toBeVisible();
    await expect(page.getByRole('link', { name: 'Ward Supply Tracker', exact: true })).toHaveCount(0);

    await search.fill('consumable'); // matches the other project's description only
    await expect(page.getByRole('link', { name: 'Ward Supply Tracker', exact: true })).toBeVisible();
    await expect(page.getByRole('link', { name: 'Nurse Route Management', exact: true })).toHaveCount(0);

    await search.fill('zzz-no-match');
    await expect(page.getByText('No projects match')).toBeVisible();
    await page.getByRole('button', { name: 'Clear filters' }).click();
    await expect(search).toHaveValue('');
    await expect(page.getByText('2 of 2 projects')).toBeVisible();
  });

  test('A3. lifecycle stage filter and sort', async ({ page }) => {
    await page.goto('/projects');
    const toolbar = page.getByRole('group', { name: 'Filter and sort projects' });
    // Each select sits inside its <label>, so its accessible name also contains its options: find it by option.
    const stage = toolbar.getByRole('combobox').filter({ has: page.locator('option', { hasText: 'All stages' }) });
    const sort = toolbar.getByRole('combobox').filter({ has: page.locator('option', { hasText: 'Recently updated' }) });

    await stage.selectOption({ label: 'Analysis' });
    await expect(page.getByText('1 of 2 projects')).toBeVisible();
    await expect(page.getByRole('link', { name: 'Nurse Route Management', exact: true })).toBeVisible();
    await expect(page.getByRole('link', { name: 'Ward Supply Tracker', exact: true })).toHaveCount(0);

    await stage.selectOption({ label: 'Requirements Gathering' });
    await expect(page.getByRole('link', { name: 'Ward Supply Tracker', exact: true })).toBeVisible();
    await expect(page.getByRole('link', { name: 'Nurse Route Management', exact: true })).toHaveCount(0);

    await stage.selectOption({ label: 'All stages' });
    await sort.selectOption({ label: 'Name (A–Z)' });
    const names = page.getByRole('main').getByRole('link', { name: /^(Nurse Route Management|Ward Supply Tracker)$/ });
    await expect(names).toHaveText(['Nurse Route Management', 'Ward Supply Tracker']);
  });

  test('A4. opening Nurse Route Management shows its overview and stage map', async ({ page }) => {
    await page.goto('/projects');
    await page.getByRole('link', { name: 'Nurse Route Management', exact: true }).click();
    await expect(page).toHaveURL(new RegExp(`${P}$`));
    await expect(page.getByRole('heading', { level: 1, name: 'Nurse Route Management' })).toBeVisible();
    await expect(page.getByRole('heading', { name: 'The 9 stages of this project' })).toBeVisible();
    await expect(page.getByText('Status 3 of 8: Analysis')).toBeVisible();
    await expect(page.getByText('5 requirements · 1 user story')).toBeVisible();
    await expect(page.getByText('1 test case · 1/3 requirements tested')).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Stakeholders' })).toBeVisible();
    await expect(page.getByText('Community Nursing Lead')).toBeVisible();
  });

  test('A5. the stage navigator moves between every work stage', async ({ page }) => {
    await openStage(page, 'gathering', 'Gathering');
    const stages: [number, string, string][] = [
      [2, 'Analysis', 'analysis'],
      [3, 'Validation', 'validation'],
      [4, 'Design', 'design'],
      [5, 'Development', 'development'],
      [6, 'Testing', 'testing'],
      [7, 'Traceability', 'traceability'],
      [1, 'Gathering', 'gathering'],
    ];
    for (const [n, name, segment] of stages) {
      await stageLink(page, n, name).click();
      await expect(page, `stage ${name}`).toHaveURL(new RegExp(`${P}/${segment}$`));
      await expect(stageHeading(page, name)).toBeVisible();
    }
    // Navigator statuses come from the mocked lifecycle (project at Analysis).
    await expect(stageLink(page, 1, 'Gathering')).toHaveAccessibleName(/Completed/);
    await expect(stageLink(page, 2, 'Analysis')).toHaveAccessibleName(/In progress, current work/);
    await expect(stageLink(page, 4, 'Design')).toHaveAccessibleName(/Not started/);
  });

  test('A6. an unknown project id shows "Project not found" with a way back', async ({ page, apiGuard }) => {
    const missing = '/projects/6e0f4d4a-0000-4000-8000-0000000fffff';
    watch.allowedMisses.add(`GET http://localhost:5299/api${missing}`); // answered 404 locally on purpose
    await page.goto(`${missing}/analysis`);
    await expect(page.getByText('Project not found')).toBeVisible();
    await page.getByRole('link', { name: 'Back to projects' }).click();
    await expect(page).toHaveURL(/\/projects$/);
    expect([...new Set(apiGuard.unstubbedGets)]).toEqual([`GET http://localhost:5299/api${missing}`]);
  });
});

// ───────────────────────────────────────────────────────────────── B. Gathering
test.describe('B. Gathering', () => {
  test('B1. steps summarise real figures and each tab opens', async ({ page }) => {
    await openStage(page, 'gathering', 'Gathering');
    const steps = page.getByRole('list', { name: 'Steps in this stage' });
    await expect(steps.getByRole('button', { name: /Record stakeholders.*2 recorded/ })).toBeVisible();
    await expect(steps.getByRole('button', { name: /Upload your SRS.*1 source added/ })).toBeVisible();

    await page.getByRole('tab', { name: 'Stakeholders' }).click();
    await expect(page).toHaveURL(/tab=stakeholders/);
    await expect(page.getByText('Community Nursing Lead')).toBeVisible();
    await expect(page.getByText('Visit Coordinators')).toBeVisible();

    await page.getByRole('tab', { name: 'Members' }).click();
    await expect(page.getByText(BA_SESSION.displayName).first()).toBeVisible();

    await page.getByRole('tab', { name: 'Project context' }).click();
    await expect(page.getByRole('tabpanel')).toContainText('Objectives');
  });

  test('B2. requirement source tab shows the existing SRS and its version history', async ({ page }) => {
    await page.goto(`${P}/gathering?tab=sources`);
    await expect(page.getByRole('tab', { name: 'Nurse_Route_Management_SRS.docx' })).toBeVisible();
    // The versions panel is open by default for the working source.
    await expect(page.getByRole('button', { name: 'SRS document & versions' })).toHaveAttribute('aria-expanded', 'true');
    await expect(page.locator('.srs-version-number', { hasText: 'Version 1' }).first()).toBeVisible();
    // Version-2 upload is offered but disabled until a file is chosen; never used here.
    await expect(page.getByRole('button', { name: 'Upload as version 2' })).toBeDisabled();
  });

  test('B3. upload control is visible and accepts only PDF, Word and text (picker hint)', async ({ page }) => {
    await page.goto(`${P}/gathering?tab=sources`);
    await expect(page.getByRole('heading', { name: 'Add your requirements' })).toBeVisible();
    await expect(page.getByText('Supported formats: PDF (.pdf), Word (.docx) and plain text (.txt).')).toBeVisible();
    // The "Upload a document" option only: the SRS versions panel on the same tab has its own .req-upload
    // ("Upload a new version"), which renders once the versions load, so an unscoped .req-upload is ambiguous.
    const upload = page
      .locator('.intake-option')
      .filter({ has: page.getByRole('heading', { name: 'Upload a document' }) })
      .locator('.req-upload');
    await expect(upload.getByText('Choose file')).toBeVisible();
    await expect(upload.getByText('No file chosen')).toBeVisible();
    await expect(upload.locator('input[type="file"]')).toHaveAttribute('accept', '.txt,.pdf,.docx');
    await expect(upload.getByRole('button', { name: 'Upload', exact: true })).toBeDisabled();
    await expect(page.getByRole('button', { name: 'Add requirement source' })).toBeDisabled();
  });

  test('B4. choosing a file shows its name and enables Upload, without uploading', async ({ page }) => {
    await page.goto(`${P}/gathering?tab=sources`);
    // Scoped like B3: the SRS versions panel on this tab has its own .req-upload.
    const upload = page
      .locator('.intake-option')
      .filter({ has: page.getByRole('heading', { name: 'Upload a document' }) })
      .locator('.req-upload');
    await upload.locator('input[type="file"]').setInputFiles({ name: 'Nurse_Route_SRS_draft.txt', mimeType: 'text/plain', buffer: Buffer.from('NRM-FR-09 Mock line.') });
    await expect(upload.getByText('Nurse_Route_SRS_draft.txt')).toBeVisible();
    await expect(upload.getByText('Change file')).toBeVisible();
    await expectPresentNotClicked(upload.getByRole('button', { name: 'Upload', exact: true }));
    await expect(upload.getByRole('button', { name: 'Upload', exact: true })).toBeEnabled();
    // Nothing is sent until Upload is pressed (checked again by afterEach).
    expect(watch.writes).toEqual([]);
  });

  test('B5. gap: a disallowed file type is not rejected in the browser (only the picker hint filters it)', async ({ page }, testInfo) => {
    await page.goto(`${P}/gathering?tab=sources`);
    // Scoped like B3: the SRS versions panel on this tab has its own .req-upload.
    const upload = page
      .locator('.intake-option')
      .filter({ has: page.getByRole('heading', { name: 'Upload a document' }) })
      .locator('.req-upload');
    await upload.locator('input[type="file"]').setInputFiles({ name: 'route.exe', mimeType: 'application/octet-stream', buffer: Buffer.from('MZ') });
    // Current behaviour, recorded: the name is shown and Upload is enabled; the server is the only check.
    await expect(upload.getByText('route.exe')).toBeVisible();
    await expect(upload.getByRole('button', { name: 'Upload', exact: true })).toBeEnabled();
    testInfo.annotations.push({ type: 'gap', description: 'No client-side file type/size validation: a .exe enables Upload. Rejection is left to the API (not exercised: no upload is sent).' });
  });
});

// ───────────────────────────────────────────────────────────────── C. Analysis
test.describe('C. Analysis', () => {
  test('C1. FR, NFR and AC sections show the extracted requirements with counts', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    const tile = (label: string) => page.locator('.stat-tile').filter({ has: page.locator('.stat-label', { hasText: new RegExp(`^${label}$`) }) }).locator('.stat-value');
    for (const [label, value] of [['Functional requirements', '3'], ['Non-functional requirements', '2'], ['Business rules', '0'], ['User stories', '1'], ['Acceptance criteria', '1']]) {
      await expect(tile(label), label).toHaveText(value);
    }
    await expect(page.getByRole('button', { name: /^Functional Requirements Extracted from SRS\s*3$/ })).toBeVisible();
    await expect(page.getByRole('button', { name: /^Non-Functional Requirements Extracted from SRS\s*2$/ })).toBeVisible();
    await expect(page.getByRole('button', { name: /^Acceptance Criteria Extracted from SRS\s*1$/ })).toBeVisible();
    for (const a of [FR_1, FR_2, FR_3, NFR_1, NFR_2, RAC_1]) {
      await expect(card(page, a), a.code).toContainText(a.code);
    }
    await expect(card(page, FR_1)).toContainText('Approved');
    await expect(card(page, FR_2)).toContainText('Under Review');
    await expect(card(page, FR_3)).toContainText('Draft');
  });

  test('C2. an artifact card opens to its details and closes again', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    const toggle = cardToggle(page, FR_1);
    await expect(toggle).toHaveAttribute('aria-expanded', 'false');
    await toggle.click();
    await expect(toggle).toHaveAttribute('aria-expanded', 'true');
    const fr = card(page, FR_1);
    await expect(fr).toContainText('Extracted from SRS · NRM-FR-01');
    await expect(fr).toContainText('The system shall generate a daily visit route for each nurse.');
    await expect(fr).toContainText('Nurse');
    await expect(fr).toContainText('A route listing the day’s visits in order.');
    await expect(fr).toContainText('Explicit in source');
    await toggle.click();
    await expect(toggle).toHaveAttribute('aria-expanded', 'false');
  });

  test('C3. "History & links" lists the related artifacts', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    await cardToggle(page, FR_1).click();
    const fr = card(page, FR_1);
    await fr.getByRole('button', { name: 'History & links' }).click();
    await expect(fr.getByRole('button', { name: 'Hide history & links' })).toBeVisible();
    await expect(fr).toContainText('Related artifacts');
    await expect(fr).toContainText(`${US_1.code} ${US_1.title}`);
    await expect(fr).toContainText(`(${US_1.code} derived from this)`);
    await expect(fr).toContainText(`(${TASK_1.code} implements this)`);
    await expect(fr).toContainText(`(this tested by ${TEST_1.code})`);
  });

  test('C4. status-count filters and expand/collapse all work within a section', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    const visibleFrCodes = () => page.locator(`li.artifact-card:not([hidden])`).locator('.artifact-toggle .code').filter({ hasText: /^FR-/ });

    const approved = page.getByRole('button', { name: '1 approved' }).first();
    await approved.click();
    await expect(approved).toHaveAttribute('aria-pressed', 'true');
    await expect(visibleFrCodes()).toHaveText(['FR-001']);

    await approved.click(); // toggles the filter off
    await expect(visibleFrCodes()).toHaveCount(3);

    await page.getByRole('button', { name: '1 draft' }).first().click();
    await expect(visibleFrCodes()).toHaveText(['FR-003']);
    await page.getByRole('button', { name: '1 draft' }).first().click();

    await page.getByRole('button', { name: 'Expand all' }).first().click();
    await expect(cardToggle(page, FR_2)).toHaveAttribute('aria-expanded', 'true');
    await page.getByRole('button', { name: 'Collapse all' }).first().click();
    await expect(cardToggle(page, FR_2)).toHaveAttribute('aria-expanded', 'false');
  });

  test('C5. the section overview jumps to each section', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    const overview = page.getByRole('navigation', { name: 'Generated content' });
    await expect(overview.getByRole('button', { name: /^FR extracted from SRS\s*3$/ })).toBeVisible();
    await expect(overview.getByRole('button', { name: /^NFR extracted from SRS\s*2$/ })).toBeVisible();
    await expect(overview.getByRole('button', { name: /^AC extracted from SRS\s*1$/ })).toBeVisible();
    await expect(overview.getByRole('button', { name: /^User stories\s*1$/ })).toBeVisible();
    await overview.getByRole('button', { name: /^Acceptance criteria \(user stories\)\s*1$/ }).click();
    await expect(card(page, AC_1)).toBeInViewport();
  });

  test('C6. missing-artifact indicators reflect the failing exit checks', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    await expect(page.getByRole('heading', { name: 'What this stage still needs' })).toBeVisible();
    await expect(page.getByText('To finish this stage · 1 of 3 met')).toBeVisible();
    await expect(page.getByText('2 functional requirements have no user story').first()).toBeVisible();
    // 2 FRs without a story → 2 stories + 2 sets of criteria.
    // Offered beside the failing check, in both the stage-gaps panel and the exit-check list.
    const missing = page.getByRole('button', { name: 'Generate Missing User Stories and Acceptance Criteria (4)' });
    await expect(missing).toHaveCount(2);
    await expectPresentNotClicked(missing.first());
    // Per-card: FR-003 has no story, so its card offers one (never clicked).
    await cardToggle(page, FR_3).click();
    await expectPresentNotClicked(card(page, FR_3).getByRole('button', { name: 'Generate User Story' }));
  });

  test('C7. generation controls are shown but never triggered', async ({ page }) => {
    await openStage(page, 'analysis', 'Analysis');
    for (const name of [/^Regenerate analysis$/, /^Extract requirements \(FR \/ NFR \/ AC\)/, /^Generate user stories/, /^Extract business rules/]) {
      await expectPresentNotClicked(page.getByRole('button', { name }));
    }
    // Nothing to fill: the missing-criteria run is offered disabled.
    await expect(page.getByRole('button', { name: 'Generate Missing Acceptance Criteria (0)' })).toBeDisabled();
    expect(watch.writes).toEqual([]);
  });
});

// ───────────────────────────────────────────────────────────────── D. Validation
test.describe('D. Validation', () => {
  test('D1. readiness and status figures come from the mocked dashboard', async ({ page }) => {
    await openStage(page, 'validation', 'Validation');
    await expect(page.getByText('Validation readiness')).toBeVisible();
    await expect(page.locator('.readiness .status-pill')).toHaveText('Needs attention');
    for (const [label, value] of [['Requirements checked', '5'], ['Approved', '2'], ['Awaiting review', '1'], ['Rejected', '0'], ['Open clarifications', '0']]) {
      await expect(page.locator('.readiness .stat-tile').filter({ hasText: label }).locator('.stat-value'), label).toHaveText(value);
    }
    await expect(page.getByRole('heading', { name: 'No clarification questions' })).toBeVisible();
    await expect(page.getByRole('button', { name: /^Held for review\s*0$/ })).toBeVisible();
  });

  test('D2. lifecycle checklist and status are shown; no approval or submission is possible or attempted', async ({ page }) => {
    await page.goto(P);
    await expect(page.getByText('Status 3 of 8: Analysis')).toBeVisible();
    await expect(page.getByText('Owned by Business Analyst · next: Design')).toBeVisible();
    // The mocked state allows no lifecycle action, so none is offered as an enabled control.
    for (const name of [/^Advance/, /^Submit for approval/, /^Approve stage/, /^Withdraw/, /^Roll back/]) {
      const control = page.getByRole('button', { name });
      if (await control.count()) await expect(control.first()).toBeDisabled();
    }
    await openStage(page, 'validation', 'Validation');
    await expectPresentNotClicked(page.getByRole('button', { name: 'Analyze quality' }));
    await expectPresentNotClicked(page.getByRole('button', { name: 'Detect conflicts' }));
  });
});

// ───────────────────────────────────────────────────────────────── E. Design, Development, Testing, Traceability
test.describe('E. Design, Development, Testing and Traceability', () => {
  test('E1. Design lists the solution design and opens its details', async ({ page }) => {
    await openStage(page, 'design', 'Design');
    await expect(page.getByRole('button', { name: /^Solution Design\s*1$/ })).toBeVisible();
    // Cards on this page are not collapsible: their details are always shown.
    await expect(card(page, DESIGN_1).locator('.artifact-toggle')).toHaveCount(0);
    await expect(card(page, DESIGN_1)).toContainText('A route-planning service orders visits by planned time and travel distance.');
    await expect(card(page, DESIGN_1)).toContainText('Route planner');
    for (const name of [/^Solution design\s*1$/, /^Data entities$/, /^API specs$/]) {
      await expectPresentNotClicked(page.getByRole('button', { name }));
    }
    await expectPresentNotClicked(card(page, DESIGN_1).getByRole('button', { name: 'Record review' }));
  });

  test('E2. Development groups tasks under their requirement and opens task details', async ({ page }) => {
    await openStage(page, 'development', 'Development');
    await expect(page.getByRole('button', { name: /^Implementation Tasks\s*1$/ })).toBeVisible();
    await expect(page.getByRole('button', { name: /^FR-001 Generate a daily visit route for each nurse\s*1 task$/ })).toBeVisible();
    await expect(card(page, TASK_1).locator('.artifact-toggle')).toHaveCount(0);
    await expect(card(page, TASK_1)).toContainText('Order a nurse’s visits for the day by planned time.');
    await expect(card(page, TASK_1)).toContainText('Backend');
    await expectPresentNotClicked(page.getByRole('button', { name: /^Implementation tasks\s*1$/ }));
  });

  test('E3. Testing shows QA status, coverage and test-case details', async ({ page }) => {
    await openStage(page, 'testing', 'Testing');
    await expect(page.getByText('QA test results')).toBeVisible();
    await expect(page.getByText('0 / 1 passed by QA')).toBeVisible();
    const tile = (label: string) => page.locator('.stat-tile').filter({ has: page.locator('.stat-label', { hasText: new RegExp(`^${label}$`) }) }).locator('.stat-value');
    await expect(tile('Test cases')).toHaveText('1');
    await expect(tile('Requirements with tests')).toHaveText('1 / 3');

    await expect(card(page, TEST_1).locator('.artifact-toggle')).toHaveCount(0);
    await expect(card(page, TEST_1)).toContainText('Visits are listed earliest first.');
    await expect(card(page, TEST_1)).toContainText('Open the nurse’s route');

    for (const name of [/^Generate all test cases$/, /^Generate more$/, /^Generate test cases$/]) {
      await expectPresentNotClicked(page.getByRole('button', { name }).first());
    }
  });

  test('E4. "Open TC-001" deep-links to the focused test case', async ({ page }) => {
    await openStage(page, 'testing', 'Testing');
    await page.getByRole('link', { name: `Open ${TEST_1.code}` }).click();
    await expect(page).toHaveURL(new RegExp(`${P}/testing\\?source=${SOURCE_ID}&focus=${TEST_1.id}$`));
    await expect(card(page, TEST_1)).toBeInViewport();
  });

  test('E5. Traceability shows coverage gaps and the matrix, and filters to gaps', async ({ page }) => {
    await openStage(page, 'traceability', 'Traceability');
    await expect(page.getByRole('heading', { name: 'Coverage gaps' })).toBeVisible();
    await expect(page.getByText('2 functional requirements have no user story:')).toBeVisible();
    await expect(page.getByText('2 functional requirements have no test case:')).toBeVisible();
    await expect(page.getByText('1 of 2 non-functional requirements not traced to any story, design, task or test:')).toBeVisible();

    const matrix = page.getByRole('main').getByRole('table');
    await expect(matrix.getByRole('rowheader')).toHaveText([`${FR_1.code} ${FR_1.title}`, `${FR_2.code} ${FR_2.title}`, `${FR_3.code} ${FR_3.title}`]);
    const fr1Row = matrix.getByRole('row').filter({ has: page.getByRole('rowheader', { name: new RegExp(`^${FR_1.code}`) }) });
    for (const a of [US_1, AC_1, DESIGN_1, TASK_1, TEST_1]) {
      // Trace chips are inspectable by their tooltip (title); they are not links (see report).
      await expect(fr1Row.locator('.trace-chip', { hasText: a.code }), a.code).toHaveAttribute('title', a.title);
    }

    await page.getByLabel('Only requirements with gaps').check();
    await expect(matrix.getByRole('rowheader')).toHaveText([`${FR_2.code} ${FR_2.title}`, `${FR_3.code} ${FR_3.title}`]);
    await page.getByLabel('Only requirements with gaps').uncheck();
    await expect(matrix.getByRole('rowheader')).toHaveCount(3);
  });
});
