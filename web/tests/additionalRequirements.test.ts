// Additional-requirements workflow — which panel the workspace shows after extraction (ask, nothing needed,
// declined, running, failed with retry, generated), and how saved items are split between "extracted from the
// SRS" and "AI-generated". The server decides the state (AdditionalRequirementsWorkflowTests); these helpers
// only read its answer plus what this page is doing.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { ArtifactSummary, ExtractionStatus, RequirementGap } from '../src/api/types.ts';
import {
  AI_GENERATED_LABEL,
  additionalPanel,
  isAcceptedSuggestion,
  kindCountLines,
  needsClarification,
} from '../src/lib/suggestions.ts';

const counts = (functional: number, nonFunctional: number, acceptanceCriteria: number) => ({
  functional,
  nonFunctional,
  acceptanceCriteria,
  total: functional + nonFunctional + acceptanceCriteria,
});

const gap: RequirementGap = {
  kind: 'missing_acceptance',
  title: '30 of 43 functional requirements have no acceptance criterion',
  detail: 'No acceptance criterion in the SRS lists these requirements in its Covers column.',
  relatedIds: ['GUI-VS-04'],
};

const status = (
  state: NonNullable<ExtractionStatus['additionalGeneration']>['state'],
  over: Partial<ExtractionStatus> = {},
): ExtractionStatus => ({
  state: 'completed',
  lastRunAt: null,
  promptTemplateVersion: 'RequirementGeneration-v7',
  analysisDone: true,
  autoExtract: false,
  present: counts(43, 14, 13),
  extracted: counts(43, 14, 13),
  otherIds: 0,
  missingIds: [],
  ids: [],
  suggestions: { pending: 0, alreadyCovered: 0, accepted: 0, rejected: 0, pendingFunctional: 0, pendingNonFunctional: 0, pendingAcceptanceCriteria: 0 },
  needsClarification: { openQuestions: 0, unclearRequirementSuggestions: 0, total: 0 },
  gapAnalysis: { state: 'completed', gaps: state === 'none_needed' ? [] : [gap], hasGaps: state !== 'none_needed' },
  additionalGeneration: { state, lastRunAt: null, decidedAt: null, generated: counts(0, 0, 0) },
  ...over,
});

test('after extraction with gaps the person is asked, with the extracted counts and the gaps found', () => {
  const panel = additionalPanel(status('awaiting_decision'));
  assert.equal(panel.kind, 'ask');
  if (panel.kind !== 'ask') return;
  assert.deepEqual(kindCountLines(panel.extracted), ['43 Functional Requirements', '14 Non-Functional Requirements', '13 Acceptance Criteria']);
  assert.deepEqual(panel.gaps, [gap]);
});

test('nothing is offered before extraction has finished, or by an API without the workflow', () => {
  assert.equal(additionalPanel(null).kind, 'hidden');
  assert.equal(additionalPanel(status('not_available', { state: 'running' })).kind, 'hidden');
  assert.equal(additionalPanel(status('awaiting_decision', { additionalGeneration: undefined })).kind, 'hidden');
});

test('no gaps: the extracted requirements are ready for review', () => {
  const panel = additionalPanel(status('none_needed'));
  assert.equal(panel.kind, 'none_needed');
});

test('declined, generated and running come from the server', () => {
  assert.equal(additionalPanel(status('declined')).kind, 'declined');
  const generated = additionalPanel(status('completed', { additionalGeneration: { state: 'completed', lastRunAt: null, decidedAt: null, generated: counts(5, 3, 4) } }));
  assert.deepEqual(generated, { kind: 'completed', generated: counts(5, 3, 4) });
  assert.equal(additionalPanel(status('running')).kind, 'running');
});

test('a request in flight shows running; a failure here or on the server offers a retry', () => {
  assert.equal(additionalPanel(status('awaiting_decision'), { busy: true, error: null }).kind, 'running');
  assert.deepEqual(additionalPanel(status('awaiting_decision'), { busy: false, error: 'The AI provider is unavailable.' }), {
    kind: 'failed',
    error: 'The AI provider is unavailable.',
    gaps: [gap],
  });
  assert.deepEqual(additionalPanel(status('failed')), { kind: 'failed', error: null, gaps: [gap] });
});

const item = (data: Record<string, unknown>): ArtifactSummary => ({ data }) as unknown as ArtifactSummary;

test('accepted AI suggestions and clarification-type suggestions are told apart from extracted requirements', () => {
  assert.equal(isAcceptedSuggestion(item({ provenance: 'accepted_suggestion' })), true);
  assert.equal(isAcceptedSuggestion(item({ provenance: 'srs', originalId: 'GUI-SH-01' })), false);
  assert.equal(isAcceptedSuggestion(item({})), false); // made before provenance was tracked: listed with the extracted ones
  for (const g of ['ambiguous', 'conflicting', 'incomplete', 'untestable']) assert.equal(needsClarification(item({ gapType: g })), true);
  for (const g of ['missing_capability', 'nfr_gap', 'missing_acceptance', 'objective_implied']) assert.equal(needsClarification(item({ gapType: g })), false);
  assert.equal(AI_GENERATED_LABEL, 'AI-generated – Not explicitly stated in SRS');
});
