// Covers the v5 extracted/suggested labels RequirementWorkspace and the cards show. Extraction, routing,
// duplicate checks and the accept/reject decision are tested on the server (RequirementExtractionTests).
import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { ArtifactSummary, GenerateRequirementsResult } from '../src/api/types.ts';
import { coverageLine, gapLabel, generationSummary, provenanceCounts, provenanceLabel, splitSuggestions } from '../src/lib/suggestions.ts';

let n = 0;
const artifact = (status: number, data: Record<string, unknown> = {}): ArtifactSummary => ({
  id: `a-${++n}`,
  projectId: 'p',
  artifactType: 12,
  code: 'SUG-001',
  title: 't',
  priority: null,
  status,
  origin: 0,
  requirementSourceId: 's',
  data,
  currentVersion: 1,
  createdAt: '2026-11-23T00:00:00Z',
  updatedAt: '2026-11-23T00:00:00Z',
});

test('suggestions awaiting a decision, already covered, accepted and rejected are kept apart', () => {
  const coveredOne = artifact(0, { coveredBy: [{ code: 'FR-002', sourceId: 'FR-PDE-02', title: 't', similarity: 0.93, basis: 'meaning' }] });
  const groups = splitSuggestions([artifact(0), artifact(3), artifact(4), artifact(1), coveredOne]);
  assert.equal(groups.pending.length, 2);
  assert.deepEqual(groups.covered, [coveredOne]);
  assert.equal(groups.accepted.length, 1);
  assert.equal(groups.rejected.length, 1);
});

test('an extracted requirement is labelled with its source ID', () => {
  assert.deepEqual(provenanceLabel({ provenance: 'srs', originalId: 'FR-PDE-07' }), { text: 'Extracted from SRS · FR-PDE-07', tone: 'success' });
});

test('an accepted suggestion is labelled AI-suggested, never extracted', () => {
  assert.equal(provenanceLabel({ provenance: 'accepted_suggestion', suggestedFromCode: 'SUG-002' })?.text, 'AI-generated · accepted (SUG-002) · not stated in SRS');
});

test('a requirement made before extraction tracking gets no provenance label', () => {
  assert.equal(provenanceLabel({}), null);
});

test('extracted, accepted-suggestion and older requirements are counted separately', () => {
  assert.deepEqual(
    provenanceCounts([
      artifact(0, { provenance: 'srs' }),
      artifact(0, { provenance: 'clarification' }),
      artifact(1, { provenance: 'accepted_suggestion' }),
      artifact(0, {}),
    ]),
    { extracted: 2, accepted: 1, other: 1 },
  );
});

test('the generation summary reports extracted and suggested requirements separately', () => {
  const result: GenerateRequirementsResult = {
    functionalRequirements: [artifact(0), artifact(0)],
    nonFunctionalRequirements: [artifact(0)],
    skippedDuplicates: 4,
    suggestedRequirements: [artifact(0), artifact(0)],
    skippedSuggestions: 2,
    coveredSuggestions: 1,
  };
  assert.equal(
    generationSummary(result),
    'Extracted 2 functional and 1 non-functional requirements · 4 already extracted (not added again) · 1 AI-suggested requirement to review · 1 already covered by existing requirements (shown apart) · 2 repeats of earlier suggestions left out.',
  );
});

test('the generation summary handles a response without suggestions (older API)', () => {
  assert.equal(
    generationSummary({ functionalRequirements: [artifact(0)], nonFunctionalRequirements: [] }),
    'Extracted 1 functional and 0 non-functional requirement · 0 AI-suggested requirements to review.',
  );
  assert.equal(generationSummary(null), null);
});

test('gap labels fall back for an unknown gap type', () => {
  assert.equal(gapLabel('nfr_gap'), 'Missing quality attribute');
  assert.equal(gapLabel('weird'), 'Possible gap');
});

test('the coverage line names what covers a suggestion and whether by meaning or wording', () => {
  const base = { requirementType: 'Functional' as const, reason: 'r', gapType: 'missing_capability', relatedSourceIds: [], businessObjectiveCodes: [], overlaps: [] };
  assert.equal(
    coverageLine({ ...base, coveredBy: [{ code: 'FR-002', sourceId: 'FR-PDE-02', title: 't', similarity: 0.93, basis: 'meaning' }], coverageBasis: 'meaning' }),
    'Already covered by FR-002 (FR-PDE-02): the requirement says the same thing in other words.',
  );
  assert.equal(coverageLine({ ...base, coveredBy: [{ code: 'FR-009', title: 't', similarity: 0.8 }], coverageBasis: 'wording' }),
    'Already covered by FR-009: the requirement uses the same wording.');
  assert.equal(coverageLine(base), null);
});
