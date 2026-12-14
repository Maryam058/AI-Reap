// Run with `npm test`. A functional requirement card's "Generate User Story" / "Generate Acceptance Criteria": which
// artifacts count as missing (same criteria rules as the bulk run), and the texts shown. No API or AI provider is involved.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { ArtifactSummary, TraceabilityRow } from '../src/api/types.ts';
import { ARTIFACT_STATUS, ARTIFACT_TYPE_VALUES } from '../src/api/types.ts';
import { criteriaFailureText, generatedText, hasMissing, requirementNeeds, usableStories } from '../src/lib/requirementArtifacts.ts';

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

const fr = (id: string, data: Record<string, unknown> = {}, status: number = ARTIFACT_STATUS.Draft) => art(id, id.toUpperCase(), T.FunctionalRequirement, data, status);
const story = (id: string, status: number = ARTIFACT_STATUS.Approved) => art(id, id.toUpperCase(), T.UserStory, {}, status);

test('both missing: no user story, so criteria wait for one', () => {
  const f = fr('f1');
  const needs = requirementNeeds(f, [f], [row('f1', [])]);
  assert.deepEqual(needs, { story: 'missing', criteria: 'needs-story', criteriaStories: [] });
  assert.equal(hasMissing(needs), true);
});

test('story present, criteria missing: criteria are generated for its usable stories only', () => {
  const f = fr('f1');
  const s1 = story('s1');
  const s2 = story('s2', ARTIFACT_STATUS.Rejected);
  const needs = requirementNeeds(f, [f, s1, s2], [row('f1', ['s1', 's2'])])!;
  assert.equal(needs.story, 'present');
  assert.equal(needs.criteria, 'missing');
  assert.deepEqual(needs.criteriaStories.map((s) => s.id), ['s1']);
});

test('both present: nothing is offered', () => {
  const f = fr('f1');
  const needs = requirementNeeds(f, [f, story('s1')], [row('f1', ['s1'], ['ac1'])]);
  assert.deepEqual(needs, { story: 'present', criteria: 'present', criteriaStories: [] });
  assert.equal(hasMissing(needs), false);
});

test('criteria the SRS states for the requirement count as present (as in the bulk run)', () => {
  const f = fr('f1', { sourceIds: ['GUI-01'] });
  const rac = art('r1', 'RAC-001', T.RequirementAcceptanceCriterion, { coversSourceIds: ['gui-01'] }, ARTIFACT_STATUS.Approved);
  const needs = requirementNeeds(f, [f, story('s1'), rac], [row('f1', ['s1'])])!;
  assert.equal(needs.criteria, 'present');
  // A rejected stated criterion does not cover it.
  const rejected = { ...rac, status: ARTIFACT_STATUS.Rejected };
  assert.equal(requirementNeeds(f, [f, story('s1'), rejected], [row('f1', ['s1'])])!.criteria, 'missing');
});

test('only rejected or retired stories: the story is missing again', () => {
  const f = fr('f1');
  const needs = requirementNeeds(f, [f, story('s1', ARTIFACT_STATUS.Rejected), story('s2', ARTIFACT_STATUS.Retired)], [row('f1', ['s1', 's2'])])!;
  assert.equal(needs.story, 'missing');
  assert.equal(needs.criteria, 'needs-story');
});

test('a linked story this list cannot see counts as present, so nothing the server would skip is offered', () => {
  const f = fr('f1');
  assert.equal(requirementNeeds(f, [f], [row('f1', ['elsewhere'])])!.story, 'present');
});

test('nothing is offered for rejected or retired requirements, other types, or unknown links', () => {
  assert.equal(requirementNeeds(fr('f1', {}, ARTIFACT_STATUS.Rejected), [], [row('f1', [])]), null);
  assert.equal(requirementNeeds(fr('f1', {}, ARTIFACT_STATUS.Retired), [], [row('f1', [])]), null);
  assert.equal(requirementNeeds(art('n1', 'NFR-001', T.NonFunctionalRequirement), [], [row('n1', [])]), null);
  assert.equal(requirementNeeds(fr('f1'), [], null), null);
  assert.equal(requirementNeeds(fr('f1'), [], [row('other', [])]), null);
  assert.equal(hasMissing(null), false);
});

test('texts say what was generated and that nothing was approved', () => {
  assert.equal(generatedText('story', [story('s9')]), '1 user story generated: S9. It is AI Generated and waits for review; nothing was approved.');
  assert.equal(
    generatedText('criteria', [art('a1', 'AC-001', T.AcceptanceCriterion), art('a2', 'AC-002', T.AcceptanceCriterion)]),
    '2 acceptance criteria generated: AC-001, AC-002. They are AI Generated and wait for review; nothing was approved.',
  );
  assert.equal(
    generatedText('story', []),
    'No new user stories were generated: the requirement already has a user story, for example saved meanwhile from another window or by a teammate.',
  );
});

test('a partial run: Retry sends every usable story of the requirement, even though it now counts as covered', () => {
  const f = fr('f1');
  const s1 = story('s1');
  const s2 = story('s2', ARTIFACT_STATUS.AiGenerated);
  const rejected = story('s3', ARTIFACT_STATUS.Rejected);
  const retired = story('s4', ARTIFACT_STATUS.Retired);
  const all = [f, s1, s2, rejected, retired, art('a1', 'AC-001', T.AcceptanceCriterion)];
  const matrix = [row('f1', ['s1', 's2', 's3', 's4', 'unseen'], ['a1'])];
  assert.equal(requirementNeeds(f, all, matrix)!.criteria, 'present');
  assert.deepEqual(usableStories(f, all, matrix).map((s) => s.id), ['s1', 's2']);
  assert.deepEqual(usableStories(f, all, null), []);
});

test('a partial failure says what was saved, which stories failed and why, and what Retry does', () => {
  assert.equal(
    criteriaFailureText([art('a1', 'AC-001', T.AcceptanceCriterion)], [{ code: 'US-002', error: 'the request did not complete' }]),
    '1 acceptance criterion generated: AC-001. It is AI Generated and waits for review; nothing was approved. ' +
      'Generating acceptance criteria failed for US-002: the request did not complete. Retry generates them only for user stories that still have none.',
  );
  assert.equal(
    criteriaFailureText([], [{ code: 'US-002', error: 'Busy.' }, { code: 'US-003', error: 'Busy.' }]),
    'Generating acceptance criteria failed for US-002, US-003: Busy. Retry generates them only for user stories that still have none.',
  );
});
