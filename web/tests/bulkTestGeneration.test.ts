// Run with `npm test`. "Generate all test cases": which requirements are picked, and how a run proceeds
// (one at a time, failures recorded and the run continued). No API or AI provider is involved.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { ArtifactSummary, TraceabilityGaps, TraceabilityRow } from '../src/api/types.ts';
import { ARTIFACT_STATUS, ARTIFACT_TYPE_VALUES } from '../src/api/types.ts';
import {
  completionText,
  planBulkTestGeneration,
  progressText,
  runBulkTestGeneration,
  skippedText,
  startProgress,
  type BulkProgress,
} from '../src/lib/bulkTestGeneration.ts';

const FR = ARTIFACT_TYPE_VALUES.FunctionalRequirement;
const NFR = ARTIFACT_TYPE_VALUES.NonFunctionalRequirement;

function art(id: string, code: string, artifactType: number, status: number = ARTIFACT_STATUS.Draft): ArtifactSummary {
  return {
    id, projectId: 'p', artifactType, code, title: code, priority: null, status, origin: 0,
    requirementSourceId: 's', data: {}, currentVersion: 1, createdAt: '', updatedAt: '',
  };
}

const row = (id: string, tests: number): TraceabilityRow => ({
  functionalRequirementId: id, functionalRequirementCode: id, functionalRequirementTitle: id,
  businessObjectives: [], businessRules: [], userStories: [], acceptanceCriteria: [], designArtifacts: [],
  dataEntities: [], apiSpecifications: [], implementationTasks: [],
  testCases: Array.from({ length: tests }, (_, i) => ({ id: `${id}-tc${i}`, code: `TC-${i}`, title: '' })),
});

const gaps = (nfrs: [string, number][]): TraceabilityGaps => ({
  orphans: [], untracedNonFunctionalRequirements: [], nonFunctionalRequirementCount: nfrs.length,
  nonFunctionalTestCoverage: nfrs.map(([id, n]) => ({ id, code: id, title: id, category: null,
    testCases: Array.from({ length: n }, (_, i) => ({ id: `${id}-tc${i}`, code: `TC-${i}`, title: '' })) })),
});

test('picks FRs and NFRs without test cases, skips covered and rejected ones, in code order', () => {
  const artifacts = [
    art('f10', 'FR-010', FR),
    art('f2', 'FR-002', FR),
    art('f3', 'FR-003', FR, ARTIFACT_STATUS.Rejected),
    art('n1', 'NFR-001', NFR),
    art('n2', 'NFR-002', NFR),
    art('tc', 'TC-001', ARTIFACT_TYPE_VALUES.TestCase),
  ];
  const plan = planBulkTestGeneration(artifacts, [row('f10', 0), row('f2', 2), row('f3', 0)], gaps([['n1', 0], ['n2', 1]]));
  assert.deepEqual(plan.eligible.map((a) => a.code), ['FR-010', 'NFR-001']);
  assert.equal(plan.alreadyCovered, 2);
  assert.equal(plan.rejected, 1);
  assert.equal(plan.unknown, 0);
});

test('skips requirements whose links could not be read instead of risking duplicates', () => {
  const artifacts = [art('f1', 'FR-001', FR), art('n1', 'NFR-001', NFR)];
  const noLinks = planBulkTestGeneration(artifacts, null, null);
  assert.equal(noLinks.eligible.length, 0);
  assert.equal(noLinks.unknown, 2);
  const frOnly = planBulkTestGeneration(artifacts, [row('f1', 0)], null);
  assert.deepEqual(frOnly.eligible.map((a) => a.id), ['f1']);
  assert.equal(frOnly.unknown, 1);
  assert.match(skippedText(frOnly), /1 requirement skipped because existing test links could not be read/);
});

test('a run goes one at a time, records a failure and continues with the rest', async () => {
  const eligible = [art('a', 'FR-001', FR), art('b', 'FR-002', FR), art('c', 'NFR-001', NFR)];
  const calls: string[] = [];
  let inFlight = 0;
  let maxInFlight = 0;
  const snapshots: BulkProgress[] = [];
  const refreshed: [string, boolean][] = [];

  const final = await runBulkTestGeneration(
    startProgress(eligible),
    async (id) => {
      calls.push(id);
      inFlight++;
      maxInFlight = Math.max(maxInFlight, inFlight);
      await Promise.resolve();
      inFlight--;
      if (id === 'b') throw new Error('provider timeout');
    },
    (p) => snapshots.push(p),
    (err) => (err as Error).message,
    (id, ok) => void refreshed.push([id, ok]),
  );

  assert.deepEqual(calls, ['a', 'b', 'c']);
  assert.equal(maxInFlight, 1);
  assert.deepEqual(final.items.map((i) => i.state), ['succeeded', 'failed', 'succeeded']);
  assert.equal(final.items[1].error, 'provider timeout');
  assert.equal(final.running, false);
  assert.deepEqual(refreshed, [['a', true], ['b', false], ['c', true]]);
  // Progress while the second one runs: "2 of 3".
  const second = snapshots.find((p) => p.items[1].state === 'running')!;
  assert.equal(progressText(second), 'Generating test cases: 2 of 3 requirements');
  assert.match(completionText(final), /^Test cases generated for 2 of 3 requirements; 1 failed\./);
});

test('a failing refresh does not stop the run', async () => {
  const final = await runBulkTestGeneration(
    startProgress([art('a', 'FR-001', FR), art('b', 'FR-002', FR)]),
    async () => {},
    () => {},
    () => 'x',
    () => {
      throw new Error('refresh failed');
    },
  );
  assert.deepEqual(final.items.map((i) => i.state), ['succeeded', 'succeeded']);
  assert.equal(completionText(final), 'Test cases generated for 2 of 2 requirements.');
});

test('nothing eligible: the run is not marked as running', () => {
  assert.equal(startProgress([]).running, false);
});
