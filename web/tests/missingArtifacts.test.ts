// "Generate Missing Artifacts": which failing checks map to which generatable kinds, what a run plans (only what
// is missing, never what exists), what it explains instead of generating, and the run's wording.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import type { ArtifactSummary, LifecycleCheck, RequirementSource, TraceabilityGaps, TraceabilityRow } from '../src/api/types.ts';
import {
  MAPPED_CHECKS,
  actionLabel,
  buttonLabel,
  failedCount,
  failedItems,
  hasWork,
  kindSummary,
  kindsForChecks,
  limitTargets,
  mayGenerate,
  missingCount,
  newRun,
  planMissing,
  requestCount,
  runCompletionText,
  runTone,
  type MissingInputs,
  type MissingRun,
} from '../src/lib/missingArtifacts.ts';
import { activeBulkRun, claimBulkRun } from '../src/lib/generationGate.ts';

const FR = 0, NFR = 1, STORY = 3, AC = 4, DESIGN = 6, API = 7, ENTITY = 8, TASK = 9;
const APPROVED = 3, REJECTED = 4;

const art = (id: string, code: string, artifactType: number, extra: Partial<ArtifactSummary> = {}): ArtifactSummary =>
  ({
    id, projectId: 'p', artifactType, code, title: code, priority: null, status: 0, origin: 0,
    requirementSourceId: 's1', data: {}, currentVersion: 1, createdAt: '', updatedAt: '', ...extra,
  }) as ArtifactSummary;
const ref = (id: string) => ({ id, code: id, title: id });
const row = (id: string, links: Partial<Record<'userStories' | 'acceptanceCriteria' | 'implementationTasks' | 'testCases' | 'designArtifacts', string[]>> = {}): TraceabilityRow => ({
  functionalRequirementId: id, functionalRequirementCode: id, functionalRequirementTitle: id,
  businessObjectives: [], businessRules: [], dataEntities: [], apiSpecifications: [],
  userStories: (links.userStories ?? []).map(ref), acceptanceCriteria: (links.acceptanceCriteria ?? []).map(ref),
  designArtifacts: (links.designArtifacts ?? []).map(ref), implementationTasks: (links.implementationTasks ?? []).map(ref),
  testCases: (links.testCases ?? []).map(ref),
});
const source = (id: string, extra: Partial<RequirementSource> = {}) =>
  ({ id, projectId: 'p', sourceType: 1, rawText: `Source ${id}`, createdAt: '', ...extra }) as RequirementSource;
const gaps = (nfrs: Record<string, string[]> = {}): TraceabilityGaps => ({
  orphans: [], untracedNonFunctionalRequirements: [], nonFunctionalRequirementCount: Object.keys(nfrs).length,
  nonFunctionalTestCoverage: Object.entries(nfrs).map(([id, tests]) => ({ id, code: id, title: id, category: null, testCases: tests.map(ref) })),
});
const check = (key: string, reasons: string[], passed = false): LifecycleCheck => ({
  label: key, passed, detail: '',
  guidance: { key, kind: 'action', howTo: '', dependsOn: [], blockers: reasons.map((reason) => ({ reason }) as never) },
});

// ---- Which checks offer it ---------------------------------------------------------------------------------

test('failing checks map to the kinds they report missing, in generation order', () => {
  assert.deepEqual(kindsForChecks([check('analysis.chain', ['no-story'])]), ['stories', 'criteria']);
  assert.deepEqual(kindsForChecks([check('analysis.chain', ['no-criteria'])]), ['criteria']);
  assert.deepEqual(kindsForChecks([check('testing.frs-verified', ['no-test', 'no-task', 'not-implemented'])]), ['tasks', 'tests']);
  assert.deepEqual(kindsForChecks([check('testing.fully-traced', ['trace-gaps'])]), ['stories', 'criteria', 'solutionDesign', 'tasks', 'tests']);
  assert.deepEqual(kindsForChecks([check('design.api-approved', ['none-yet']), check('design.db-approved', ['none-yet'])]), ['dataEntities', 'apiSpecs']);
});

test('approvals, results, passed checks and unknown checks offer nothing', () => {
  assert.deepEqual(kindsForChecks([check('analysis.stories-approved', ['needs-approval'])]), []);
  assert.deepEqual(kindsForChecks([check('testing.tests-passed', ['no-result', 'failed'])]), []);
  assert.deepEqual(kindsForChecks([check('analysis.chain', ['no-story'], true)]), []);
  assert.deepEqual(kindsForChecks([check('some.new-check', ['none-yet'])]), []);
  assert.deepEqual(kindsForChecks([{ label: 'x', passed: false, detail: '' }]), []);
});

test('every mapped check key and blocker reason exists in the backend catalog', () => {
  const catalog = readFileSync(new URL('../../src/AiReap.Application/Lifecycle/ExitCheckCatalog.cs', import.meta.url), 'utf8');
  const reasons = readFileSync(new URL('../../src/AiReap.Application/Lifecycle/ExitCheckGuidance.cs', import.meta.url), 'utf8');
  for (const [key, byReason] of Object.entries(MAPPED_CHECKS)) {
    assert.ok(catalog.includes(`"${key}"`), `check key ${key} is not in ExitCheckCatalog.cs`);
    for (const reason of Object.keys(byReason)) assert.ok(reasons.includes(`"${reason}"`), `blocker reason ${reason} is not in BlockerReasons`);
  }
});

test('only the roles the endpoints allow may generate; QA only test cases', () => {
  const as = (...roles: string[]) => (r: string) => roles.includes(r);
  assert.equal(mayGenerate('stories', as('BusinessAnalyst')), true);
  assert.equal(mayGenerate('tasks', as('Administrator')), true);
  assert.equal(mayGenerate('stories', as('QA')), false);
  assert.equal(mayGenerate('tests', as('QA')), true);
  assert.equal(mayGenerate('tests', as('Developer', 'Reviewer')), false);
  assert.equal(mayGenerate('solutionDesign', as('Reviewer')), false);
});

// ---- Planning ----------------------------------------------------------------------------------------------

function nurseLike(): MissingInputs {
  // FR-1 has a story with criteria; FR-2 a story without criteria; FR-3 only a rejected story; FR-4 nothing;
  // FR-5 is rejected; FR-6 has no source; FR-7 comes from a later SRS version.
  return {
    sources: [source('s1'), source('s2', { versionNumber: 2, documentId: 's1' })],
    artifacts: [
      art('f1', 'FR-1', FR), art('f2', 'FR-2', FR), art('f3', 'FR-3', FR), art('f4', 'FR-4', FR),
      art('f5', 'FR-5', FR, { status: REJECTED }), art('f6', 'FR-6', FR, { requirementSourceId: null }), art('f7', 'FR-7', FR, { requirementSourceId: 's2' }),
      art('us1', 'US-1', STORY), art('us2', 'US-2', STORY), art('us3', 'US-3', STORY, { status: REJECTED }),
      art('ac1', 'AC-1', AC),
      art('n1', 'NFR-1', NFR),
    ],
    matrix: [
      row('f1', { userStories: ['us1'], acceptanceCriteria: ['ac1'], testCases: ['tc1'] }),
      row('f2', { userStories: ['us2'] }),
      row('f3', { userStories: ['us3'] }),
      row('f4'), row('f5'), row('f6'), row('f7'),
    ],
    gaps: gaps({ n1: [] }),
  };
}

test('user stories: only active requirements with no usable story; others are explained, not skipped silently', () => {
  const [stories] = planMissing(['stories'], nurseLike()).kinds;
  assert.deepEqual(stories.targets.map((t) => t.code), ['FR-3', 'FR-4']);
  assert.equal(stories.alreadyHave, 2);
  assert.equal(stories.blocked.length, 2);
  assert.match(stories.blocked[0], /FR-6 has no requirement source/);
  assert.match(stories.blocked[1], /FR-7 comes from a later SRS version/);
});

test('criteria wait for stories generated in the same run, and say "generate user stories first" otherwise', () => {
  const both = planMissing(['stories', 'criteria'], nurseLike());
  const criteria = both.kinds[1];
  assert.deepEqual(criteria.targets.map((t) => t.code), ['US-2']); // FR-2's story; FR-1 is covered.
  assert.equal(criteria.afterEarlier, 2); // FR-3 and FR-4, once their stories exist.
  assert.match(criteria.blocked.join(' '), /FR-6, FR-7 have no user story yet/);

  const alone = planMissing(['criteria'], nurseLike()).kinds[0];
  assert.equal(alone.afterEarlier, 0);
  assert.match(alone.blocked[0], /FR-3, FR-4, FR-6, FR-7 have no user story yet.*Generate user stories first/);
});

test('test cases: every active FR and NFR with none; never one that has tests', () => {
  const [tests] = planMissing(['tests'], nurseLike()).kinds;
  assert.deepEqual(tests.targets.map((t) => t.code), ['FR-2', 'FR-3', 'FR-4', 'FR-6', 'FR-7', 'NFR-1']);
  assert.equal(tests.alreadyHave, 1);
});

test('no links readable: nothing link-dependent is planned, and the skip is explained', () => {
  const inputs = { ...nurseLike(), matrix: null, gaps: null };
  const plan = planMissing(['stories', 'criteria', 'tests'], inputs);
  assert.equal(requestCount(plan), 0);
  assert.equal(hasWork(plan), false);
  for (const k of plan.kinds) assert.match(k.blocked.join(' '), /could not be read/);
});

test('design and tasks: only for working sources with requirements and none of that kind', () => {
  const inputs: MissingInputs = {
    sources: [source('s1'), source('s2'), source('s3'), source('v2', { versionNumber: 2, documentId: 's1' })],
    artifacts: [
      art('a', 'FR-1', FR), art('b', 'FR-2', FR), art('c', 'FR-3', FR, { requirementSourceId: 's2' }), art('d', 'FR-4', FR, { requirementSourceId: 'v2' }),
      art('t1', 'TASK-1', TASK), art('dz', 'DES-1', DESIGN, { requirementSourceId: 's2', status: REJECTED }),
      art('e', 'ENT-1', ENTITY), art('api', 'API-1', API, { requirementSourceId: 's2' }),
      // s3 has no requirements: nothing to build on.
    ],
    matrix: [row('a', { implementationTasks: ['t1'] }), row('b'), row('c'), row('d')],
    gaps: gaps(),
  };
  const plan = planMissing(['solutionDesign', 'dataEntities', 'apiSpecs', 'tasks'], inputs);
  const [design, entities, apis, tasks] = plan.kinds;
  assert.deepEqual(design.targets.map((t) => t.id), ['s1', 's2']); // s2's only design is rejected.
  assert.deepEqual(entities.targets.map((t) => t.id), ['s2']);
  assert.deepEqual(apis.targets.map((t) => t.id), ['s1']);
  assert.deepEqual(tasks.targets.map((t) => t.id), ['s2']);
  // s1 has tasks, but FR-2 has none: explained, never regenerated (the source-level run could repeat tasks).
  assert.match(tasks.blocked[0], /FR-2 in “Source s1” has no implementation task, but that source already has tasks/);
  assert.match(tasks.blocked[1], /later SRS version/);
  assert.equal(design.alreadyHave, 0);
  assert.equal(tasks.alreadyHave, 1);
});

test('nothing missing: no work, no count on the button', () => {
  const inputs: MissingInputs = {
    sources: [source('s1')],
    artifacts: [art('f1', 'FR-1', FR, { status: APPROVED }), art('us1', 'US-1', STORY), art('ac1', 'AC-1', AC)],
    matrix: [row('f1', { userStories: ['us1'], acceptanceCriteria: ['ac1'], testCases: ['tc'] })],
    gaps: gaps(),
  };
  const plan = planMissing(['stories', 'criteria', 'tests'], inputs);
  assert.equal(hasWork(plan), false);
  assert.equal(buttonLabel(plan), 'Generate Missing Artifacts');
  assert.equal(kindSummary(plan.kinds[0]), 'User stories: none missing');
});

test('preview wording and the button count', () => {
  const plan = planMissing(['stories', 'criteria'], nurseLike());
  // 2 FRs without a story + criteria for 1 FR now and 2 once their stories exist: 5 missing items.
  assert.equal(missingCount(plan), 5);
  assert.equal(requestCount(plan), 3);
  assert.equal(buttonLabel(plan), 'Generate Missing User Stories and Acceptance Criteria (5)');
  assert.equal(buttonLabel(planMissing(['stories'], nurseLike())), 'Generate Missing User Stories (2)');
  assert.equal(kindSummary(plan.kinds[0]), 'User stories for 2 functional requirements');
  assert.equal(kindSummary(plan.kinds[1]), 'Acceptance criteria for 1 functional requirement (1 user story), then 2 requirements once their stories are generated');
  assert.equal(buttonLabel(null), 'Generate Missing Artifacts');
});

// ---- Run outcome -------------------------------------------------------------------------------------------

const finished = (steps: Partial<MissingRun['steps'][number]>[], extra: Partial<MissingRun> = {}): MissingRun => {
  const run = newRun('p', ['stories', 'criteria']);
  return { ...run, running: false, steps: run.steps.map((s, i) => ({ ...s, state: 'done', ...steps[i] })), ...extra };
};
const items = (...states: ('succeeded' | 'failed' | 'skipped' | 'pending')[]) => states.map((state, i) => ({ id: `i${i}`, code: `X-${i}`, state }));

test('completion: success, partial success, stopped, nothing to do, could not start', () => {
  const ok = finished([{ items: items('succeeded', 'succeeded'), created: 5 }, { items: items('succeeded'), created: 3 }]);
  assert.equal(runCompletionText(ok), 'Done: 8 artifacts added from 3 requests.');
  assert.equal(runTone(ok), 'success');

  const partial = finished([{ items: items('succeeded', 'failed', 'skipped'), created: 2 }, {}]);
  assert.equal(runCompletionText(partial), 'Partly done: 2 artifacts added from 1 request · 1 already filled by then · 1 failed. Use Generate Missing User Stories and Acceptance Criteria again to continue: only what is still missing is generated.');
  assert.equal(runTone(partial), 'warning');

  const allFailed = finished([{ items: items('failed') }, {}]);
  assert.equal(runTone(allFailed), 'error');

  const stopped = finished([{ items: items('succeeded', 'pending'), created: 1, state: 'stopped' }, { state: 'stopped' }]);
  assert.match(runCompletionText(stopped), /^Stopped: 1 artifact added from 1 request\. Use Generate Missing User Stories and Acceptance Criteria again/);

  assert.equal(runCompletionText(finished([{}, {}])), 'Nothing was missing that could be generated now.');
  assert.equal(runCompletionText(finished([{}, {}], { error: 'busy' })), 'busy');
  assert.equal(runTone(finished([{}, {}], { error: 'busy' })), 'error');
});

test('the action is named after what it generates: one kind, two kinds, or several', () => {
  assert.equal(actionLabel(['stories']), 'Generate Missing User Stories');
  assert.equal(actionLabel(['criteria']), 'Generate Missing Acceptance Criteria');
  assert.equal(actionLabel(['tests']), 'Generate Missing Test Cases');
  assert.equal(actionLabel(['tasks']), 'Generate Missing Implementation Tasks');
  assert.equal(actionLabel(['solutionDesign']), 'Generate Missing Solution Designs');
  assert.equal(actionLabel(['criteria', 'stories']), 'Generate Missing User Stories and Acceptance Criteria'); // generation order
  assert.equal(actionLabel(['stories', 'criteria', 'tests']), 'Generate Missing Artifacts');
  const run = newRun('p', ['tests'], 0, { origin: 'check:testing.fr-has-approved-test' });
  assert.equal(run.label, 'Generate Missing Test Cases');
  assert.equal(run.origin, 'check:testing.fr-has-approved-test');
  assert.equal(newRun('p', ['tests']).origin, 'panel');
});

test('retry: only the failed items, nothing that succeeded or was skipped', () => {
  const run = finished([{ items: items('succeeded', 'failed', 'skipped', 'failed'), created: 1 }, { items: items('failed') }]);
  assert.deepEqual(failedItems(run), { stories: ['i1', 'i3'], criteria: ['i0'] });
  assert.equal(failedCount(run), 3);
  assert.deepEqual(failedItems(finished([{ items: items('succeeded') }, {}])), {});

  const plan = planMissing(['stories'], nurseLike()).kinds[0];
  assert.ok(plan.targets.length >= 2);
  const limited = limitTargets(plan, [plan.targets[1].id, 'gone-by-now']);
  assert.deepEqual(limited.targets, [plan.targets[1]]); // an id no longer missing is simply not requested
  assert.equal(limited.missing, 1);
  assert.equal(limitTargets(plan, undefined), plan);
  assert.deepEqual(limitTargets(plan, []).targets, []);
});

// ---- One bulk run per project ------------------------------------------------------------------------------

test('a project holds one bulk run at a time; other projects are independent', () => {
  const release = claimBulkRun('p1', 'Generate Missing Artifacts');
  assert.ok(release);
  assert.equal(activeBulkRun('p1'), 'Generate Missing Artifacts');
  assert.equal(claimBulkRun('p1', 'Generate all test cases'), null);
  const other = claimBulkRun('p2', 'Generate all test cases');
  assert.ok(other);
  release!();
  release!(); // twice is harmless
  assert.equal(activeBulkRun('p1'), null);
  other!();
});
