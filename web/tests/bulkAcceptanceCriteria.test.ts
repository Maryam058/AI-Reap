// Run with `npm test`. "Generate Missing Acceptance Criteria": which functional requirements count as missing
// criteria, which user stories a run generates for, and the texts shown. No API or AI provider is involved.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { ArtifactSummary, TraceabilityRow } from '../src/api/types.ts';
import { ARTIFACT_STATUS, ARTIFACT_TYPE_VALUES } from '../src/api/types.ts';
import {
  buttonLabel,
  completionText,
  coverageText,
  planBulkCriteria,
  progressText,
  skippedText,
  statedCoverage,
  withoutCriteria,
} from '../src/lib/bulkAcceptanceCriteria.ts';
import { runBulkTestGeneration, startProgress, type BulkProgress } from '../src/lib/bulkTestGeneration.ts';

const T = ARTIFACT_TYPE_VALUES;

function art(id: string, code: string, artifactType: number, data: Record<string, unknown> = {}, status: number = ARTIFACT_STATUS.Draft): ArtifactSummary {
  return {
    id, projectId: 'p', artifactType, code, title: code, priority: null, status, origin: 0,
    requirementSourceId: 's', data, currentVersion: 1, createdAt: '', updatedAt: '',
  };
}

const ref = (id: string) => ({ id, code: id.toUpperCase(), title: id });
const row = (id: string, stories: string[], criteria: string[] = []): TraceabilityRow => ({
  functionalRequirementId: id, functionalRequirementCode: id, functionalRequirementTitle: id,
  businessObjectives: [], businessRules: [], userStories: stories.map(ref), acceptanceCriteria: criteria.map(ref),
  designArtifacts: [], dataEntities: [], apiSpecifications: [], implementationTasks: [], testCases: [],
});

// A Nurse-like source: FR-001 is covered by an SRS-stated criterion (AC-01 covers GUI-SH-01), FR-002 already has a
// user-story criterion, FR-003 and FR-004 have none (FR-004 has two stories), FR-005 has no story, FR-006 is
// rejected, FR-007's only story is rejected, and FR-010 has none and shares US-003 with FR-003.
function world() {
  const frs = [
    art('f1', 'FR-001', T.FunctionalRequirement, { sourceIds: ['GUI-SH-01'] }),
    art('f2', 'FR-002', T.FunctionalRequirement, { sourceIds: ['GUI-SH-02'] }),
    art('f3', 'FR-003', T.FunctionalRequirement, { sourceIds: ['GUI-VS-06'] }),
    art('f4', 'FR-004', T.FunctionalRequirement, { sourceIds: ['GUI-VS-09'] }),
    art('f5', 'FR-005', T.FunctionalRequirement, { sourceIds: [] }),
    art('f6', 'FR-006', T.FunctionalRequirement, {}, ARTIFACT_STATUS.Rejected),
    art('f7', 'FR-007', T.FunctionalRequirement, { sourceIds: ['GUI-MP-05'] }),
    art('f10', 'FR-010', T.FunctionalRequirement, { sourceIds: ['GUI-VS-12'] }),
  ];
  const others = [
    art('s1', 'US-001', T.UserStory), art('s2', 'US-002', T.UserStory), art('s3', 'US-003', T.UserStory),
    art('s4', 'US-004', T.UserStory), art('s5', 'US-005', T.UserStory),
    art('s7', 'US-007', T.UserStory, {}, ARTIFACT_STATUS.Rejected),
    art('rac1', 'RAC-001', T.RequirementAcceptanceCriterion, { coversSourceIds: ['GUI-SH-01', 'GUI-SH-03'] }),
    art('rac9', 'RAC-009', T.RequirementAcceptanceCriterion, { coversSourceIds: ['GUI-VS-06'] }, ARTIFACT_STATUS.Rejected),
    art('ac1', 'AC-001', T.AcceptanceCriterion),
  ];
  const matrix = [
    row('f1', ['s1']), row('f2', ['s2'], ['ac1']), row('f3', ['s3']), row('f4', ['s4', 's5']),
    row('f5', []), row('f6', ['s1']), row('f7', ['s7']), row('f10', ['s3']),
  ];
  return { frs, all: [...frs, ...others], matrix };
}

test('only requirements without any criterion are planned; stated and story criteria count as coverage', () => {
  const { frs, all, matrix } = world();
  const plan = planBulkCriteria(frs, all, matrix);

  assert.deepEqual(plan.missing.map((r) => r.code), ['FR-003', 'FR-004', 'FR-010']);
  assert.equal(plan.coveredBySourceCriteria, 1); // FR-001 via RAC-001
  assert.equal(plan.coveredByStoryCriteria, 1); // FR-002 via AC-001
  assert.equal(plan.rejected, 1); // FR-006
  assert.deepEqual(plan.needsStory.map((r) => r.code), ['FR-005', 'FR-007']); // no story / only a rejected story
  assert.equal(plan.unknown, 0);
  assert.equal(plan.totalRequirements, 8);
  assert.equal(withoutCriteria(plan), 5);
});

test('each target story is generated once, never a story of a covered requirement, and lists the requirements it serves', () => {
  const { frs, all, matrix } = world();
  const plan = planBulkCriteria(frs, all, matrix);

  assert.deepEqual(plan.stories.map((s) => s.code), ['US-003', 'US-004', 'US-005']);
  assert.deepEqual(plan.storyRequirements.s3, ['FR-003', 'FR-010']);
  assert.ok(!plan.stories.some((s) => ['US-001', 'US-002', 'US-007'].includes(s.code)));
});

test('a rejected stated criterion is not coverage; PascalCase payload keys are read too', () => {
  const covered = statedCoverage([
    art('a', 'RAC-1', T.RequirementAcceptanceCriterion, { CoversSourceIds: ['gui-sh-01'] }),
    art('b', 'RAC-2', T.RequirementAcceptanceCriterion, { coversSourceIds: ['GUI-VS-06'] }, ARTIFACT_STATUS.Rejected),
  ]);
  assert.deepEqual([...covered], ['GUI-SH-01']);

  const fr = art('f', 'FR-001', T.FunctionalRequirement, { SourceIds: ['GUI-SH-01'] });
  const plan = planBulkCriteria([fr], [fr, art('a', 'RAC-1', T.RequirementAcceptanceCriterion, { CoversSourceIds: ['GUI-SH-01'] })], [row('f', ['s'])]);
  assert.equal(plan.coveredBySourceCriteria, 1);
  assert.equal(plan.missing.length, 0);
});

test('without the traceability matrix nothing is generated: every requirement is unknown', () => {
  const { frs, all } = world();
  const plan = planBulkCriteria(frs, all, null);

  assert.equal(plan.missing.length, 0);
  assert.equal(plan.stories.length, 0);
  assert.equal(plan.unknown, 7); // all but the rejected one
  assert.match(skippedText(plan).join(' '), /7 requirements were skipped because existing acceptance-criteria links could not be read/);
});

test('a fully covered source plans nothing', () => {
  const fr = art('f', 'FR-001', T.FunctionalRequirement);
  const plan = planBulkCriteria([fr], [fr, art('s', 'US-001', T.UserStory)], [row('f', ['s'], ['ac'])]);

  assert.equal(plan.missing.length, 0);
  assert.equal(plan.stories.length, 0);
  assert.equal(buttonLabel(plan), 'Generate Missing Acceptance Criteria (0)');
});

test('button, coverage and skipped texts', () => {
  const { frs, all, matrix } = world();
  const plan = planBulkCriteria(frs, all, matrix);

  assert.equal(buttonLabel(null), 'Generate Missing Acceptance Criteria');
  assert.equal(buttonLabel(plan), 'Generate Missing Acceptance Criteria (3)');
  assert.equal(
    coverageText(plan),
    '8 functional requirements · 5 without acceptance criteria · 1 covered by acceptance criteria stated in the SRS · 1 with user-story acceptance criteria · 1 rejected',
  );
  assert.deepEqual(skippedText(plan), [
    '2 requirements have no user story yet (FR-005, FR-007), so no acceptance criteria can be generated for them. Generate user stories first.',
  ]);
});

test('a run goes story by story, records a failure and continues; the texts count stories and criteria', async () => {
  const { frs, all, matrix } = world();
  const plan = planBulkCriteria(frs, all, matrix);
  const calls: string[] = [];
  const updates: BulkProgress[] = [];

  const final = await runBulkTestGeneration(
    startProgress(plan.stories),
    async (id) => {
      calls.push(id);
      if (id === 's4') throw new Error('timeout');
    },
    (p) => updates.push(p),
    (err) => (err as Error).message,
  );

  assert.deepEqual(calls, ['s3', 's4', 's5']);
  assert.equal(progressText(updates[0]), 'Generating acceptance criteria: 1 of 3 user stories');
  assert.equal(
    completionText(final, 4),
    'Acceptance criteria generated for 2 of 3 user stories: 4 acceptance criteria added; 1 failed. Use Retry on a failed story, or Generate Missing Acceptance Criteria again to retry every failed one.',
  );
  assert.equal(final.items.find((i) => i.id === 's4')?.error, 'timeout');

  const ok = { ...final, items: final.items.map((i) => ({ ...i, state: 'succeeded' as const })) };
  assert.equal(completionText(ok, 1), 'Acceptance criteria generated for 3 of 3 user stories: 1 acceptance criterion added.');
});

test('re-planning after a partial run skips stories whose requirements now have criteria (retry adds no duplicates)', () => {
  const { frs, all, matrix } = world();
  // US-003 succeeded (FR-003 and FR-010 now have criteria); US-004 failed; US-005 succeeded (FR-004 covered).
  const after = matrix.map((r) => (['f3', 'f10', 'f4'].includes(r.functionalRequirementId) ? { ...r, acceptanceCriteria: [ref('new')] } : r));
  const plan = planBulkCriteria(frs, all, after);

  assert.equal(plan.missing.length, 0);
  assert.equal(plan.stories.length, 0);
  assert.equal(plan.coveredByStoryCriteria, 4);
});
