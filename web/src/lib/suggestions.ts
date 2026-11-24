import {
  ARTIFACT_STATUS,
  type ArtifactSummary,
  type GenerateRequirementsResult,
  type RequirementProvenanceData,
  type SuggestedRequirementData,
} from '../api/types.ts';
import type { EvidenceLabel } from './evidence.ts';

// v5 — extraction first: requirements the source states are listed as extracted requirements; anything
// the AI proposes is an AI-suggested requirement, kept apart until a person accepts it (which creates a
// separate draft FR/NFR) or rejects it. These helpers only read what the server decided.

export const GAP_LABEL: Record<string, string> = {
  missing_capability: 'Missing capability',
  nfr_gap: 'Missing quality attribute',
  incomplete: 'Incomplete requirement',
  untestable: 'Not testable as written',
  ambiguous: 'Ambiguous requirement',
  conflicting: 'Conflicting requirements',
  objective_implied: 'Implied by a business objective',
  derived: 'Inferred from the source',
  assumption: 'Depends on an assumption',
};

export const gapLabel = (gap: string | null | undefined) => (gap && GAP_LABEL[gap]) || 'Possible gap';

export interface SuggestionGroups {
  pending: ArtifactSummary[];
  /** Awaiting a decision, but an existing requirement already covers it (shown apart). */
  covered: ArtifactSummary[];
  accepted: ArtifactSummary[];
  rejected: ArtifactSummary[];
}

export const isCoveredSuggestion = (s: ArtifactSummary) =>
  ((s.data as unknown as SuggestedRequirementData).coveredBy?.length ?? 0) > 0;

/** Awaiting a decision, already covered (awaiting, with coveredBy), accepted (Approved), rejected. */
export function splitSuggestions(items: ArtifactSummary[]): SuggestionGroups {
  const out: SuggestionGroups = { pending: [], covered: [], accepted: [], rejected: [] };
  for (const s of items) {
    if (s.status === ARTIFACT_STATUS.Approved) out.accepted.push(s);
    else if (s.status === ARTIFACT_STATUS.Rejected) out.rejected.push(s);
    else if (isCoveredSuggestion(s)) out.covered.push(s);
    else out.pending.push(s);
  }
  return out;
}

/** "FR-002 (FR-PDE-02)" for what covers a suggestion, and how it was matched. */
export function coverageLine(data: SuggestedRequirementData): string | null {
  const by = data.coveredBy ?? [];
  if (by.length === 0) return null;
  const names = by.map((o) => (o.sourceId ? `${o.code} (${o.sourceId})` : o.code)).join(', ');
  const how = data.coverageBasis === 'meaning' ? 'says the same thing in other words' : 'uses the same wording';
  return `Already covered by ${names}: the requirement ${how}.`;
}

export const isFunctionalSuggestion = (s: ArtifactSummary) =>
  (s.data as unknown as SuggestedRequirementData).requirementType !== 'NonFunctional';

/** Where a saved requirement came from, for its card; null for requirements made before v5. */
export function provenanceLabel(data: RequirementProvenanceData): EvidenceLabel | null {
  switch (data.provenance) {
    case 'srs':
      return { text: data.originalId ? `Extracted from SRS · ${data.originalId}` : 'Extracted from SRS', tone: 'success' };
    case 'clarification':
      return { text: 'From a clarification answer', tone: 'neutral' };
    case 'accepted_suggestion':
      return { text: `AI-suggested · accepted${data.suggestedFromCode ? ` (${data.suggestedFromCode})` : ''}`, tone: 'warning' };
    default:
      return null;
  }
}

/** How many of these requirements were extracted from the source, and how many came from accepted suggestions. */
export function provenanceCounts(items: ArtifactSummary[]): { extracted: number; accepted: number; other: number } {
  let extracted = 0;
  let accepted = 0;
  for (const a of items) {
    const p = (a.data as RequirementProvenanceData).provenance;
    if (p === 'srs' || p === 'clarification') extracted++;
    else if (p === 'accepted_suggestion') accepted++;
  }
  return { extracted, accepted, other: items.length - extracted - accepted };
}

/** One line describing what a generation run saved, keeping extracted and suggested apart. */
export function generationSummary(result: GenerateRequirementsResult | null): string | null {
  if (!result) return null;
  const frs = result.functionalRequirements.length;
  const nfrs = result.nonFunctionalRequirements.length;
  const suggested = result.suggestedRequirements?.length ?? 0;
  const parts = [`Extracted ${frs} functional and ${nfrs} non-functional requirement${frs + nfrs === 1 ? '' : 's'}`];
  if ((result.skippedDuplicates ?? 0) > 0) parts.push(`${result.skippedDuplicates} already extracted (not added again)`);
  const covered = result.coveredSuggestions ?? 0;
  const toReview = suggested - covered;
  parts.push(`${toReview} AI-suggested requirement${toReview === 1 ? '' : 's'} to review`);
  if (covered > 0) parts.push(`${covered} already covered by existing requirements (shown apart)`);
  if ((result.skippedSuggestions ?? 0) > 0) parts.push(`${result.skippedSuggestions} repeat${result.skippedSuggestions === 1 ? '' : 's'} of earlier suggestions left out`);
  return parts.join(' · ') + '.';
}
