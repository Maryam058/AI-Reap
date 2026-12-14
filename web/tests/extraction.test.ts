// v6 — when the workspace starts extraction by itself, what the extraction summary shows, and how
// acceptance-criterion suggestions are kept apart. The server decides what is due and what was extracted
// (NurseRouteExtractionTests); these helpers only read its answer.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { ArtifactSummary, ExtractionStatus, GenerateRequirementsResult } from '../src/api/types.ts';
import {
  extractionRows,
  gapLabel,
  generationSummary,
  isAcceptanceSuggestion,
  isFunctionalSuggestion,
  shouldAutoExtract,
} from '../src/lib/suggestions.ts';

const counts = (functional: number, nonFunctional: number, acceptanceCriteria: number) => ({
  functional,
  nonFunctional,
  acceptanceCriteria,
  total: functional + nonFunctional + acceptanceCriteria,
});

const status = (over: Partial<ExtractionStatus> = {}): ExtractionStatus => ({
  state: 'not_started',
  lastRunAt: null,
  promptTemplateVersion: null,
  analysisDone: true,
  autoExtract: true,
  present: counts(43, 14, 13),
  extracted: counts(0, 0, 0),
  otherIds: 0,
  missingIds: [],
  ids: [],
  suggestions: { pending: 0, alreadyCovered: 0, accepted: 0, rejected: 0, pendingFunctional: 0, pendingNonFunctional: 0, pendingAcceptanceCriteria: 0 },
  needsClarification: { openQuestions: 0, unclearRequirementSuggestions: 0, total: 0 },
  ...over,
});

const ready = { canWrite: true, busy: false, alreadyTried: false };

test('extraction starts by itself once the analysis is done and nothing was extracted yet', () => {
  assert.equal(shouldAutoExtract(status(), ready), true);
});

test('extraction does not start by itself before analysis, for readers, while busy, or a second time', () => {
  assert.equal(shouldAutoExtract(null, ready), false);
  assert.equal(shouldAutoExtract(status({ autoExtract: false, analysisDone: false }), ready), false);
  assert.equal(shouldAutoExtract(status(), { ...ready, canWrite: false }), false);
  assert.equal(shouldAutoExtract(status(), { ...ready, busy: true }), false);
  // A failed automatic run waits for an explicit Retry instead of looping.
  assert.equal(shouldAutoExtract(status(), { ...ready, alreadyTried: true }), false);
});

test('a source already extracted (or extracting) is never extracted again automatically', () => {
  assert.equal(shouldAutoExtract(status({ state: 'completed', autoExtract: false }), ready), false);
  assert.equal(shouldAutoExtract(status({ state: 'running', autoExtract: false }), ready), false);
});

test('the summary shows what the SRS states, what was extracted, what is missing, suggested and unclear', () => {
  const rows = extractionRows(
    status({
      state: 'completed',
      autoExtract: false,
      extracted: counts(43, 13, 13),
      missingIds: ['GUI-NF-11'],
      suggestions: { pending: 3, alreadyCovered: 1, accepted: 0, rejected: 0, pendingFunctional: 0, pendingNonFunctional: 2, pendingAcceptanceCriteria: 1 },
      needsClarification: { openQuestions: 5, unclearRequirementSuggestions: 1, total: 6 },
    }),
  );
  assert.deepEqual(
    rows.map((r) => [r.key, r.value, r.tone]),
    [
      ['present', '43 FR · 14 NFR · 13 AC', 'neutral'],
      ['extracted', '43 FR · 13 NFR · 13 AC', 'neutral'],
      ['missing', '1: GUI-NF-11', 'warning'],
      ['suggested', '0 FR · 2 NFR · 1 AC · 1 already covered', 'warning'],
      ['clarify', '5 open questions · 1 unclear requirement', 'warning'],
    ],
  );
});

test('a complete extraction shows nothing missing', () => {
  const rows = extractionRows(status({ state: 'completed', autoExtract: false, extracted: counts(43, 14, 13) }));
  assert.deepEqual(rows.find((r) => r.key === 'extracted'), { key: 'extracted', label: 'Extracted from the SRS', value: '43 FR · 14 NFR · 13 AC', tone: 'success' });
  assert.equal(rows.find((r) => r.key === 'missing')!.value, 'None');
  assert.equal(rows.find((r) => r.key === 'suggested')!.value, 'None');
  assert.equal(rows.find((r) => r.key === 'clarify')!.value, 'Nothing open');
});

test('an ID the SRS says is not a criterion is shown as such, never as not extracted yet (Triage AC-TA-050)', () => {
  const rows = extractionRows(
    status({
      state: 'completed',
      autoExtract: false,
      present: counts(104, 56, 133),
      extracted: counts(99, 46, 133),
      otherIds: 13,
      otherIdList: ['GAP-TA-025', 'TO-BE-01'],
      notCriterionIds: ['AC-TA-050'],
      missingIds: ['FR-TA-057'],
    }),
  );
  assert.equal(rows.find((r) => r.key === 'present')!.value, '104 FR · 56 NFR · 133 AC · 2 other IDs (GAP-TA-025, TO-BE-01) · Not a criterion: AC-TA-050');
  assert.equal(rows.find((r) => r.key === 'missing')!.value, '1: FR-TA-057');
  // An older API without the field: unchanged.
  const older = extractionRows(status({ state: 'completed', autoExtract: false, extracted: counts(43, 14, 13) }));
  assert.equal(older.find((r) => r.key === 'present')!.value, '43 FR · 14 NFR · 13 AC');
});

const suggestion = (requirementType: string): ArtifactSummary => ({
  id: requirementType,
  projectId: 'p',
  artifactType: 12,
  code: 'SUG-001',
  title: 't',
  priority: null,
  status: 0,
  origin: 0,
  requirementSourceId: 's',
  data: { requirementType },
  currentVersion: 1,
  createdAt: '2026-11-24T00:00:00Z',
  updatedAt: '2026-11-24T00:00:00Z',
});

test('a suggested acceptance criterion is neither a functional nor a non-functional suggestion', () => {
  assert.equal(isAcceptanceSuggestion(suggestion('AcceptanceCriterion')), true);
  assert.equal(isFunctionalSuggestion(suggestion('AcceptanceCriterion')), false);
  assert.equal(isFunctionalSuggestion(suggestion('Functional')), true);
  assert.equal(isAcceptanceSuggestion(suggestion('NonFunctional')), false);
  assert.equal(gapLabel('missing_acceptance'), 'Missing acceptance criterion');
});

test('the run summary counts extracted acceptance criteria apart from requirements', () => {
  const result: GenerateRequirementsResult = {
    functionalRequirements: [suggestion('x'), suggestion('y')],
    nonFunctionalRequirements: [suggestion('z')],
    acceptanceCriteria: [suggestion('a')],
    skippedDuplicates: 1,
    skippedAcceptanceCriteria: 2,
    suggestedRequirements: [],
  };
  assert.equal(
    generationSummary(result),
    'Extracted 2 functional and 1 non-functional requirements and 1 acceptance criterion · 3 already extracted (not added again) · 0 AI-suggested requirements to review.',
  );
});
