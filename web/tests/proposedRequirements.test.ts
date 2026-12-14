// Count investigation 2026-12 (Phase 2): items the SRS lists as proposed and not built are shown apart from the
// extracted requirements and from AI suggestions, and "Extracted" counts SRS IDs (ExtractionStatusService /
// NurseRouteManagementCountTests decide; these helpers only read the answer).
import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { ArtifactSummary, ExtractionStatus } from '../src/api/types.ts';
import { additionalPanel, extractedItems, extractionRows, gapLabel, isProposedSuggestion, PROPOSED_LABEL } from '../src/lib/suggestions.ts';

const counts = (functional: number, nonFunctional: number, acceptanceCriteria: number) => ({
  functional,
  nonFunctional,
  acceptanceCriteria,
  total: functional + nonFunctional + acceptanceCriteria,
});

const status = (over: Partial<ExtractionStatus> = {}): ExtractionStatus => ({
  state: 'completed',
  lastRunAt: '2026-12-08T12:15:00Z',
  promptTemplateVersion: 'RequirementGeneration-v7',
  analysisDone: true,
  autoExtract: false,
  present: counts(65, 13, 0),
  extracted: counts(65, 13, 0),
  otherIds: 0,
  missingIds: [],
  ids: [],
  suggestions: { pending: 0, alreadyCovered: 0, accepted: 0, rejected: 0, pendingFunctional: 0, pendingNonFunctional: 0, pendingAcceptanceCriteria: 0 },
  needsClarification: { openQuestions: 0, unclearRequirementSuggestions: 0, total: 0 },
  ...over,
});

const row = (s: ExtractionStatus, key: string) => extractionRows(s).find((r) => r.key === key);

test('the corrected Nurse Route Management summary: 65 · 13 present and extracted, proposed items on their own row', () => {
  const s = status({ extractedWithoutId: counts(0, 0, 0), proposed: { functional: 11, nonFunctional: 7, pending: 18, total: 18 } });
  assert.equal(row(s, 'present')?.value, '65 FR · 13 NFR · 0 AC');
  assert.equal(row(s, 'extracted')?.value, '65 FR · 13 NFR · 0 AC');
  assert.equal(row(s, 'extracted')?.tone, 'success');
  assert.equal(row(s, 'missing')?.value, 'None');
  assert.deepEqual(row(s, 'proposed'), { key: 'proposed', label: PROPOSED_LABEL, value: '11 FR · 7 NFR', tone: 'neutral' });
  // Not AI suggestions.
  assert.equal(row(s, 'suggested')?.value, 'None');
  assert.deepEqual(extractionRows(s).map((r) => r.key), ['present', 'extracted', 'missing', 'proposed', 'suggested', 'clarify']);
});

test('items extracted without an SRS ID are shown next to the extracted IDs, never added to them', () => {
  const s = status({ extractedWithoutId: counts(11, 6, 0) });
  assert.equal(row(s, 'extracted')?.value, '65 FR · 13 NFR · 0 AC · 17 more without an SRS ID');
  assert.equal(row(s, 'proposed'), undefined);
});

test('a source with no IDs shows everything it extracted, as before', () => {
  const s = status({ present: counts(0, 0, 0), extracted: counts(0, 0, 0), extractedWithoutId: counts(4, 2, 0) });
  assert.equal(row(s, 'present')?.value, 'No requirement IDs found');
  assert.equal(row(s, 'extracted')?.value, '4 FR · 2 NFR · 0 AC');
  assert.equal(row(s, 'extracted')?.tone, 'success');
});

test('IDs that are not FR / NFR / AC are named on the present row', () => {
  const s = status({ otherIds: 2, otherIdList: ['BR-1', 'BR-2'] });
  assert.equal(row(s, 'present')?.value, '65 FR · 13 NFR · 0 AC · 2 other IDs (BR-1, BR-2)');
});

test('acceptance-criterion IDs that only FRs cite stay missing and get their own referenced row (Triage Assessment)', () => {
  const ac = Array.from({ length: 10 }, (_, i) => `AC-TA-${String(i + 1).padStart(3, '0')}`);
  const s = status({
    present: counts(104, 56, 125),
    extracted: counts(99, 46, 0),
    missingIds: ['FR-TA-046', ...ac],
    referencedIds: [{ id: 'NFR-TA-PERF-01', kind: 'non_functional', citedBy: ['FR-010'] }, ...ac.map((id) => ({ id, kind: 'acceptance_criterion' as const, citedBy: ['FR-001'] }))],
  });
  assert.equal(row(s, 'extracted')?.value, '99 FR · 46 NFR · 0 AC');
  assert.equal(row(s, 'missing')?.tone, 'warning');
  assert.match(row(s, 'missing')?.value ?? '', /^11: FR-TA-046, AC-TA-001/);
  assert.deepEqual(row(s, 'referenced'), {
    key: 'referenced',
    label: 'Referenced by other requirements (not extracted)',
    value: '1 NFR · 10 AC: NFR-TA-PERF-01, AC-TA-001, AC-TA-002, AC-TA-003, AC-TA-004, AC-TA-005, AC-TA-006, AC-TA-007…',
    tone: 'neutral',
  });
  assert.deepEqual(extractionRows(s).map((r) => r.key), ['present', 'extracted', 'missing', 'referenced', 'suggested', 'clarify']);
});

test('no referenced row when nothing is referenced', () => {
  assert.equal(row(status({ referencedIds: [] }), 'referenced'), undefined);
});

test('an older API answer (no new fields) reads exactly as before', () => {
  const s = status({ extracted: counts(43, 14, 13), present: counts(43, 14, 13) });
  assert.equal(row(s, 'extracted')?.value, '43 FR · 14 NFR · 13 AC');
  assert.deepEqual(extractedItems(s), counts(43, 14, 13));
  assert.deepEqual(extractionRows(s).map((r) => r.key), ['present', 'extracted', 'missing', 'suggested', 'clarify']);
});

test('the additional-requirements question counts every extracted item, with or without an ID', () => {
  const s = status({
    extractedWithoutId: counts(1, 0, 0),
    gapAnalysis: { state: 'completed', gaps: [], hasGaps: false },
    additionalGeneration: { state: 'none_needed', lastRunAt: null, decidedAt: null, generated: counts(0, 0, 0) },
  });
  assert.deepEqual(additionalPanel(s), { kind: 'none_needed', extracted: counts(66, 13, 0) });
});

test('a proposed item is recognised by its gap type and labelled as proposed in the SRS', () => {
  const proposed = { data: { gapType: 'proposed_in_source' } } as unknown as ArtifactSummary;
  const ai = { data: { gapType: 'missing_capability' } } as unknown as ArtifactSummary;
  assert.equal(isProposedSuggestion(proposed), true);
  assert.equal(isProposedSuggestion(ai), false);
  assert.equal(gapLabel('proposed_in_source'), 'Proposed in the SRS (not built)');
});
