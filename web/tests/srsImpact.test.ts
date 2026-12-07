// SRS version impact and incremental generation (lib/srsImpact, ADR-004 phase 4): the wording of the impact summary
// (never claiming anything was modified), the comparison-blocked explanation, and the step selection rules (criteria for
// new stories never run without those stories). The rules themselves are the server's (SrsImpactAndIncrementalGenerationTests).
// Synthetic data only.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { SrsComparisonBlocker, SrsImpactRequirement, SrsIncrementalStep, SrsVersionImpact } from '../src/api/types.ts';
import {
  blockedSummary,
  blockersFor,
  categorySummary,
  changedRequirements,
  confirmationText,
  impactHeadline,
  sortedRequirements,
  stepResultText,
  stepsToRun,
  toggleStep,
} from '../src/lib/srsImpact.ts';

const summary = (over: Partial<SrsVersionImpact['summary']> = {}): SrsVersionImpact['summary'] => ({
  new: 4, modified: 3, removed: 1, retired: 0, unchanged: 65, uncertain: 1, affectedArtifacts: 10, direct: 6, indirect: 4,
  approvedOrLater: 8, unaffectedDownstream: 2, traceLinks: 10, openNotices: 0, ...over,
});

test('the category summary lists changes first and leaves out empty categories', () => {
  assert.equal(categorySummary({ summary: summary() }), '3 modified · 1 removed · 4 new · 1 uncertain · 65 unchanged');
  assert.equal(categorySummary({ summary: summary({ new: 0, modified: 0, removed: 0, uncertain: 0, unchanged: 0 }) }), 'No requirements');
});

test('the headline counts direct and indirect work and says nothing was modified', () => {
  assert.equal(
    impactHeadline({ summary: summary(), versionNumber: 2 }),
    '10 downstream artifacts trace to the requirements changed in version 2 (6 directly, 4 indirectly). They are shown for review only; nothing has been modified.',
  );
  assert.match(impactHeadline({ summary: summary({ affectedArtifacts: 0 }), versionNumber: 3 }), /No existing downstream work .* version 3\. Nothing has been modified\./);
});

const row = (over: Partial<SrsImpactRequirement>): SrsImpactRequirement => ({
  changeId: 'c', category: 'modified', changeKind: 1, outcome: 'open', effective: true, label: 'X', explanation: '', downstreamCount: 0, affected: [], ...over,
});

test('requirements are ordered modified, removed, retired, new, uncertain, unchanged; rejected ones after effective ones', () => {
  const rows = [
    row({ changeId: '1', category: 'unchanged', label: 'A' }),
    row({ changeId: '2', category: 'new', label: 'B' }),
    row({ changeId: '3', category: 'modified', label: 'C', effective: false }),
    row({ changeId: '4', category: 'modified', label: 'D' }),
    row({ changeId: '5', category: 'retired', label: 'E' }),
  ];
  assert.deepEqual(sortedRequirements(rows).map((r) => r.changeId), ['4', '3', '5', '2', '1']);
  assert.deepEqual(changedRequirements(rows).map((r) => r.changeId), ['2', '3', '4', '5']);
});

const blocker = (over: Partial<SrsComparisonBlocker>): SrsComparisonBlocker => ({
  versionId: 'v2', versionNumber: 2, changeId: 'c', kind: 2, label: 'RO-01', outcome: 'open', waitingFor: 'Business Analyst', action: 'Accept…', ...over,
});

test('only a version waiting to be compared is blocked, and the explanation says by whom and that nothing closes by itself', () => {
  const doc = { comparisonBlockers: [blocker({ changeId: 'a' }), blocker({ changeId: 'b' }), blocker({ changeId: 'c', waitingFor: 'Reviewer', outcome: 'awaitingApproval' })] };
  assert.equal(blockersFor(doc, { status: 0, versionNumber: 3 }).length, 3);
  assert.equal(blockersFor(doc, { status: 3, versionNumber: 3 }).length, 3); // failed: retried later, still blocked
  assert.equal(blockersFor(doc, { status: 2, versionNumber: 3 }).length, 0);
  assert.equal(blockersFor(doc, { status: null, versionNumber: 1 }).length, 0);
  assert.equal(
    blockedSummary(blockersFor(doc, { status: 0, versionNumber: 3 }), 3),
    'Version 3 can be compared once the review of version 2 is finished: 2 decisions for a Business Analyst and 1 approval for a Reviewer still open. Open review items are never closed automatically.',
  );
  assert.equal(blockedSummary([], 3), null);
});

const step = (over: Partial<SrsIncrementalStep>): SrsIncrementalStep => ({
  key: 'k', token: 't', kind: 'TestCases', action: 'create', requirementArtifactId: 'fr', requirementCode: 'FR-071', requirementCategory: 'new',
  targetIds: [], targetCodes: [], description: 'd', reason: 'r', dependsOnEarlierStep: false, aiCalls: 1, ...over,
});

const plan = {
  steps: [
    step({ key: 'stories', kind: 'UserStories' }),
    step({ key: 'criteria', kind: 'AcceptanceCriteria', dependsOnEarlierStep: true }),
    step({ key: 'tests', kind: 'TestCases' }),
    step({ key: 'tests2', kind: 'TestCases', requirementArtifactId: 'fr2', requirementCode: 'FR-012', requirementCategory: 'modified' }),
  ],
};

test('criteria for the stories a step creates never run without that step', () => {
  assert.deepEqual(stepsToRun(plan, new Set(['criteria', 'tests'])).map((s) => s.key), ['tests']);
  assert.deepEqual(stepsToRun(plan, new Set(['stories', 'criteria', 'tests2'])).map((s) => s.key), ['stories', 'criteria', 'tests2']);

  const all = new Set(plan.steps.map((s) => s.key));
  assert.deepEqual([...toggleStep(plan, all, 'stories')].sort(), ['tests', 'tests2']); // criteria go with their stories
  assert.deepEqual([...toggleStep(plan, new Set(['tests']), 'criteria')].sort(), ['criteria', 'stories', 'tests']); // and come back with them
});

test('the confirmation states the scope, the status of what is created, and that nothing is approved or changed', () => {
  assert.equal(
    confirmationText(plan.steps, 'AI Generated (awaiting review)'),
    '4 steps for 2 requirements, about 4 AI calls. Everything created is AI Generated (awaiting review) and needs the normal review and approval; nothing is approved automatically and no existing artifact is changed.',
  );
});

test('step results never claim more than happened', () => {
  assert.equal(stepResultText({ status: 'done', created: ['US-031', 'US-032'] }), 'Created US-031, US-032');
  assert.equal(stepResultText({ status: 'done', created: [] }), 'Nothing new was created');
  assert.equal(stepResultText({ status: 'skipped' }), 'Already complete; nothing generated again');
  assert.equal(stepResultText({ status: 'failed', message: 'AI unavailable' }), 'AI unavailable');
});
