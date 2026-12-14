import {
  ARTIFACT_STATUS,
  type ArtifactSummary,
  type ExtractionKindCounts,
  type ExtractionStatus,
  type GenerateRequirementsResult,
  type RequirementGap,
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
  missing_acceptance: 'Missing acceptance criterion',
  incomplete: 'Incomplete requirement',
  untestable: 'Not testable as written',
  ambiguous: 'Ambiguous requirement',
  conflicting: 'Conflicting requirements',
  objective_implied: 'Implied by a business objective',
  derived: 'Inferred from the source',
  assumption: 'Depends on an assumption',
  proposed_in_source: 'Proposed in the SRS (not built)',
};

/** The marking of an item the SRS itself lists as proposed and not built (never an AI suggestion). */
export const PROPOSED_LABEL = 'Proposed in the SRS (not built)';

/** An item the SRS proposes but has not built: kept apart from AI suggestions and from extracted requirements. */
export const isProposedSuggestion = (s: ArtifactSummary) =>
  (s.data as unknown as SuggestedRequirementData).gapType === 'proposed_in_source';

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

/** v6 — a suggested requirement-level acceptance criterion (neither FR nor NFR). */
export const isAcceptanceSuggestion = (s: ArtifactSummary) =>
  (s.data as unknown as SuggestedRequirementData).requirementType === 'AcceptanceCriterion';

export const isFunctionalSuggestion = (s: ArtifactSummary) =>
  !isAcceptanceSuggestion(s) && (s.data as unknown as SuggestedRequirementData).requirementType !== 'NonFunctional';

/** v6 — whether the workspace should start extraction by itself now: the server says it is due (analysis
 *  done, never extracted, nothing saved), a writer is looking, nothing else is running, and it has not
 *  already been tried for this source in this page (a failure then waits for an explicit retry). */
export function shouldAutoExtract(
  status: ExtractionStatus | null,
  opts: { canWrite: boolean; busy: boolean; alreadyTried: boolean },
): boolean {
  return !!status && status.autoExtract && status.state === 'not_started' && opts.canWrite && !opts.busy && !opts.alreadyTried;
}

/** v6 — the five things a person needs to see after extraction, in order, as label/value rows. */
export function extractionRows(status: ExtractionStatus): { key: string; label: string; value: string; tone: 'neutral' | 'success' | 'warning' }[] {
  const kinds = (c: ExtractionStatus['present']) =>
    `${c.functional} FR · ${c.nonFunctional} NFR · ${c.acceptanceCriteria} AC`;
  const missing = status.missingIds.length;
  const s = status.suggestions;
  const unclear = status.needsClarification;
  // extracted counts SRS IDs; items extracted without an SRS ID are shown next to it, or instead of it when the SRS
  // has no IDs at all (then every extracted item is one without an ID).
  const withoutId = status.extractedWithoutId ?? { functional: 0, nonFunctional: 0, acceptanceCriteria: 0, total: 0 };
  const extracted =
    status.present.total === 0 && withoutId.total > 0
      ? kinds(withoutId)
      : `${kinds(status.extracted)}${withoutId.total > 0 ? ` · ${withoutId.total} more without an SRS ID` : ''}`;
  const extractedTotal = status.extracted.total + withoutId.total;
  const proposed = status.proposed;
  const other = status.otherIdList ?? [];
  // IDs the SRS itself says are not criteria (a numbering note): shown as such, never "not extracted yet".
  const notCriteria = status.notCriterionIds ?? [];
  const rows: { key: string; label: string; value: string; tone: 'neutral' | 'success' | 'warning' }[] = [
    {
      key: 'present',
      label: 'Present in the SRS',
      value:
        status.present.total === 0
          ? 'No requirement IDs found'
          : `${kinds(status.present)}${other.length > 0 ? ` · ${other.length} other ID${other.length === 1 ? '' : 's'} (${other.slice(0, 6).join(', ')}${other.length > 6 ? '…' : ''})` : ''}${notCriteria.length > 0 ? ` · Not a criterion: ${notCriteria.join(', ')}` : ''}`,
      tone: 'neutral',
    },
    { key: 'extracted', label: 'Extracted from the SRS', value: extracted, tone: missing === 0 && extractedTotal > 0 ? 'success' : 'neutral' },
    {
      key: 'missing',
      label: 'Not extracted yet',
      value: missing === 0 ? 'None' : `${missing}: ${status.missingIds.slice(0, 12).join(', ')}${missing > 12 ? '…' : ''}`,
      tone: missing === 0 ? 'success' : 'warning',
    },
  ];
  // Missing IDs that requirements of another kind cite (AC IDs an FR lists): a reference, never an extraction.
  const referenced = status.referencedIds ?? [];
  if (referenced.length > 0) {
    const byKind = (k: string) => referenced.filter((r) => r.kind === k).length;
    const parts = [
      ['functional', 'FR'],
      ['non_functional', 'NFR'],
      ['acceptance_criterion', 'AC'],
    ]
      .filter(([k]) => byKind(k) > 0)
      .map(([k, label]) => `${byKind(k)} ${label}`);
    rows.push({
      key: 'referenced',
      label: 'Referenced by other requirements (not extracted)',
      value: `${parts.join(' · ')}: ${referenced.slice(0, 8).map((r) => r.id).join(', ')}${referenced.length > 8 ? '…' : ''}`,
      tone: 'neutral',
    });
  }
  if (proposed && proposed.total > 0) {
    rows.push({ key: 'proposed', label: PROPOSED_LABEL, value: `${proposed.functional} FR · ${proposed.nonFunctional} NFR`, tone: 'neutral' });
  }
  return [
    ...rows,
    {
      key: 'suggested',
      label: 'Additional AI-generated (to review)',
      value:
        s.pending === 0 && s.alreadyCovered === 0
          ? 'None'
          : `${s.pendingFunctional} FR · ${s.pendingNonFunctional} NFR · ${s.pendingAcceptanceCriteria} AC${s.alreadyCovered > 0 ? ` · ${s.alreadyCovered} already covered` : ''}`,
      tone: s.pending > 0 ? 'warning' : 'neutral',
    },
    {
      key: 'clarify',
      label: 'Needs clarification',
      value: unclear.total === 0 ? 'Nothing open' : `${unclear.openQuestions} open question${unclear.openQuestions === 1 ? '' : 's'} · ${unclear.unclearRequirementSuggestions} unclear requirement${unclear.unclearRequirementSuggestions === 1 ? '' : 's'}`,
      tone: unclear.total > 0 ? 'warning' : 'neutral',
    },
  ];
}

/** The marking every AI-generated (suggested) requirement carries, wherever it is shown. */
export const AI_GENERATED_LABEL = 'AI-generated – Not explicitly stated in SRS';

/** Gap types that question a stated requirement (unclear, incomplete, conflicting, untestable) rather than add one. */
export const CLARIFICATION_GAPS: ReadonlySet<string> = new Set(['ambiguous', 'conflicting', 'incomplete', 'untestable']);

export const needsClarification = (s: ArtifactSummary) =>
  CLARIFICATION_GAPS.has((s.data as unknown as SuggestedRequirementData).gapType ?? '');

/** A saved FR / NFR / SRS criterion that was added by accepting an AI suggestion (not extracted from the SRS). */
export const isAcceptedSuggestion = (a: ArtifactSummary) =>
  (a.data as RequirementProvenanceData).provenance === 'accepted_suggestion';

/** "43 Functional Requirements", "14 Non-Functional Requirements", "13 Acceptance Criteria". */
export function kindCountLines(c: ExtractionKindCounts): string[] {
  const n = (count: number, one: string, many: string) => `${count} ${count === 1 ? one : many}`;
  return [
    n(c.functional, 'Functional Requirement', 'Functional Requirements'),
    n(c.nonFunctional, 'Non-Functional Requirement', 'Non-Functional Requirements'),
    n(c.acceptanceCriteria, 'Acceptance Criterion', 'Acceptance Criteria'),
  ];
}

/**
 * Additional-requirements workflow — what the workspace shows after extraction, from GET .../extraction-status
 * plus what this page is doing now (a generate / decline request in flight, or the error of the last one):
 *   ask          gaps found, no decision yet: the question with "Yes, generate" / "No, continue";
 *   none_needed  no gaps: the extracted requirements are ready for review (nothing is offered);
 *   declined     the person chose to continue with the extracted requirements (they may still generate);
 *   running      generation is in progress (here or in another tab);
 *   failed       the last generation did not finish: retry, extraction is not repeated;
 *   completed    generated: how many of each, to review below (a re-check never duplicates);
 *   hidden       extraction has not finished, or an older API without this workflow.
 */
export type AdditionalPanel =
  | { kind: 'hidden' }
  | { kind: 'ask'; extracted: ExtractionKindCounts; gaps: RequirementGap[] }
  | { kind: 'none_needed'; extracted: ExtractionKindCounts }
  | { kind: 'declined'; extracted: ExtractionKindCounts; gaps: RequirementGap[] }
  | { kind: 'running' }
  | { kind: 'failed'; error: string | null; gaps: RequirementGap[] }
  | { kind: 'completed'; generated: ExtractionKindCounts };

/** Everything extracted, by kind: the SRS IDs extracted plus the items extracted without an SRS ID. */
export function extractedItems(status: ExtractionStatus): ExtractionKindCounts {
  const w = status.extractedWithoutId;
  if (!w) return status.extracted;
  const functional = status.extracted.functional + w.functional;
  const nonFunctional = status.extracted.nonFunctional + w.nonFunctional;
  const acceptanceCriteria = status.extracted.acceptanceCriteria + w.acceptanceCriteria;
  return { functional, nonFunctional, acceptanceCriteria, total: functional + nonFunctional + acceptanceCriteria };
}

export function additionalPanel(
  status: ExtractionStatus | null,
  page: { busy: boolean; error: string | null } = { busy: false, error: null },
): AdditionalPanel {
  if (page.busy) return { kind: 'running' };
  const gen = status?.additionalGeneration;
  if (!status || status.state !== 'completed' || !gen || gen.state === 'not_available') {
    return page.error ? { kind: 'failed', error: page.error, gaps: [] } : { kind: 'hidden' };
  }
  const gaps = status.gapAnalysis?.gaps ?? [];
  if (page.error) return { kind: 'failed', error: page.error, gaps };
  switch (gen.state) {
    case 'running':
      return { kind: 'running' };
    case 'failed':
      return { kind: 'failed', error: null, gaps };
    case 'completed':
      return { kind: 'completed', generated: gen.generated };
    case 'declined':
      return { kind: 'declined', extracted: extractedItems(status), gaps };
    case 'none_needed':
      return { kind: 'none_needed', extracted: extractedItems(status) };
    case 'awaiting_decision':
      return { kind: 'ask', extracted: extractedItems(status), gaps };
    default:
      return { kind: 'hidden' };
  }
}

/** Where a saved requirement came from, for its card; null for requirements made before v5. */
export function provenanceLabel(data: RequirementProvenanceData): EvidenceLabel | null {
  switch (data.provenance) {
    case 'srs':
      return { text: data.originalId ? `Extracted from SRS · ${data.originalId}` : 'Extracted from SRS', tone: 'success' };
    case 'clarification':
      return { text: 'From a clarification answer', tone: 'neutral' };
    case 'accepted_suggestion':
      return { text: `AI-generated · accepted${data.suggestedFromCode ? ` (${data.suggestedFromCode})` : ''} · not stated in SRS`, tone: 'warning' };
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
  // v6 responses also list the acceptance criteria extracted; older ones have no such field.
  const acs = result.acceptanceCriteria?.length;
  const parts = [
    `Extracted ${frs} functional and ${nfrs} non-functional requirement${frs + nfrs === 1 ? '' : 's'}` +
      (acs === undefined ? '' : ` and ${acs} acceptance criteri${acs === 1 ? 'on' : 'a'}`),
  ];
  const skipped = (result.skippedDuplicates ?? 0) + (result.skippedAcceptanceCriteria ?? 0);
  if (skipped > 0) parts.push(`${skipped} already extracted (not added again)`);
  const covered = result.coveredSuggestions ?? 0;
  const toReview = suggested - covered;
  parts.push(`${toReview} AI-suggested requirement${toReview === 1 ? '' : 's'} to review`);
  if (covered > 0) parts.push(`${covered} already covered by existing requirements (shown apart)`);
  if ((result.skippedSuggestions ?? 0) > 0) parts.push(`${result.skippedSuggestions} repeat${result.skippedSuggestions === 1 ? '' : 's'} of earlier suggestions left out`);
  return parts.join(' · ') + '.';
}
