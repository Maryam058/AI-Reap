import {
  CHANGE_REVIEW_STATUS,
  REQUIREMENT_CHANGE_KIND,
  SRS_CHANGE_DECISION,
  STAGED_REQUIREMENT_KIND,
  type RequirementChangeKind,
  type SrsChange,
  type SrsChangeDecisionKind,
  type SrsChangeOutcome,
  type SrsComparison,
} from '../api/types.ts';

// SRS version comparison (phase 2) — wording and filtering for the comparison view, kept apart so it is tested.
// The classification itself is the server's (SrsRequirementComparer); this never re-decides it.

export type ChangeFilter = 'decide' | 'changes' | 'new' | 'modified' | 'uncertain' | 'removed' | 'unchanged';

export const CHANGE_FILTERS: { key: ChangeFilter; label: string }[] = [
  { key: 'decide', label: 'To decide' },
  { key: 'changes', label: 'All changes' },
  { key: 'new', label: 'New' },
  { key: 'modified', label: 'Modified' },
  { key: 'uncertain', label: 'Uncertain' },
  { key: 'removed', label: 'Removed' },
  { key: 'unchanged', label: 'Unchanged' },
];

const KIND_OF_FILTER: Record<Exclude<ChangeFilter, 'changes' | 'decide'>, RequirementChangeKind> = {
  new: REQUIREMENT_CHANGE_KIND.New,
  modified: REQUIREMENT_CHANGE_KIND.Modified,
  uncertain: REQUIREMENT_CHANGE_KIND.Uncertain,
  removed: REQUIREMENT_CHANGE_KIND.Removed,
  unchanged: REQUIREMENT_CHANGE_KIND.Unchanged,
};

/**
 * "All changes" is everything a person needs to look at: every classification except Unchanged, decided or not.
 * New, Modified, Uncertain and Removed show only what still waits for a decision, so a decided change leaves them.
 * Unchanged lists every unchanged item (most need no decision).
 */
export function filterChanges(changes: SrsChange[], filter: ChangeFilter): SrsChange[] {
  if (filter === 'decide') return changes.filter(waitingForDecision);
  if (filter === 'changes') return changes.filter((c) => c.kind !== REQUIREMENT_CHANGE_KIND.Unchanged);
  if (filter === 'unchanged') return changes.filter((c) => c.kind === REQUIREMENT_CHANGE_KIND.Unchanged);
  return changes.filter((c) => c.kind === KIND_OF_FILTER[filter] && waitingForDecision(c));
}

/** The count on each filter: what that filter lists. All changes and Unchanged come from the server summary. */
export function filterCount(comparison: Pick<SrsComparison, 'summary' | 'changes'>, filter: ChangeFilter): number {
  const s = comparison.summary;
  switch (filter) {
    case 'changes':
      return s.new + s.modified + s.uncertain + s.removed;
    case 'unchanged':
      return s.unchanged;
    default:
      return filterChanges(comparison.changes, filter).length;
  }
}

export type ChangeTone = 'neutral' | 'info' | 'success' | 'warning' | 'danger';

export function changeKindView(kind: RequirementChangeKind): { label: string; tone: ChangeTone } {
  switch (kind) {
    case REQUIREMENT_CHANGE_KIND.New:
      return { label: 'New', tone: 'success' };
    case REQUIREMENT_CHANGE_KIND.Modified:
      return { label: 'Modified', tone: 'warning' };
    case REQUIREMENT_CHANGE_KIND.Removed:
      return { label: 'Removed', tone: 'danger' };
    case REQUIREMENT_CHANGE_KIND.Uncertain:
      return { label: 'Uncertain', tone: 'info' };
    default:
      return { label: 'Unchanged', tone: 'neutral' };
  }
}

export function itemKindLabel(change: Pick<SrsChange, 'itemKind' | 'existingCode'>): string {
  switch (change.itemKind) {
    case STAGED_REQUIREMENT_KIND.Functional:
      return 'Functional requirement';
    case STAGED_REQUIREMENT_KIND.NonFunctional:
      return 'Non-functional requirement';
    case STAGED_REQUIREMENT_KIND.AcceptanceCriterion:
      return 'Acceptance criterion';
    default:
      // A removed item has no staged kind: its existing artifact's code says what it is.
      if (change.existingCode?.startsWith('RAC-')) return 'Acceptance criterion';
      if (change.existingCode?.startsWith('NFR-')) return 'Non-functional requirement';
      if (change.existingCode?.startsWith('FR-')) return 'Functional requirement';
      return 'Requirement';
  }
}

/** The SRS ID shown for a change: "GUI-MP-03 → GUI-MP-11" for a renumbering, else the one ID it has. */
export function idLabel(change: Pick<SrsChange, 'latestOriginalId' | 'previousOriginalId' | 'idChanged'>): string {
  const latest = change.latestOriginalId ?? null;
  const previous = change.previousOriginalId ?? null;
  if (change.idChanged && previous && latest) return `${previous} → ${latest}`;
  return latest ?? previous ?? 'No ID in the document';
}

/** How the item was matched, in plain words. */
export function matchLabel(change: Pick<SrsChange, 'matchBasis' | 'confidence' | 'kind' | 'idChanged'>): string {
  const pct = change.confidence != null ? ` (${Math.round(change.confidence * 100)}% similar)` : '';
  if (change.kind === REQUIREMENT_CHANGE_KIND.New) return 'No match in the project';
  if (change.kind === REQUIREMENT_CHANGE_KIND.Removed) return 'Not in this version';
  if (change.kind === REQUIREMENT_CHANGE_KIND.Uncertain) return `Possible match${pct}`;
  if (change.matchBasis === 'id') return change.confidence === 1 ? 'Matched by ID' : `Matched by ID${pct}`;
  return change.idChanged ? `Matched by wording, ID changed${pct}` : `Matched by wording${pct}`;
}

/** What extraction covered, and anything the document states that was not extracted (never hidden). */
export function extractionNote(extraction: SrsComparison['extraction']): { text: string; warning: string | null } {
  const total = extraction.functional + extraction.nonFunctional + extraction.acceptanceCriteria;
  const parts = [
    `${extraction.functional} functional`,
    `${extraction.nonFunctional} non-functional`,
    `${extraction.acceptanceCriteria} acceptance ${extraction.acceptanceCriteria === 1 ? 'criterion' : 'criteria'}`,
  ];
  let text = `${total} requirements were extracted from the whole document: ${parts.join(', ')}.`;
  if (extraction.ignoredSuggestions > 0) {
    text += ` ${extraction.ignoredSuggestions} AI suggestion${extraction.ignoredSuggestions === 1 ? ' was' : 's were'} left out: suggestions are never treated as stated requirements.`;
  }
  const missing = extraction.missingIds;
  const warning = missing.length
    ? `The document defines ${missing.length === 1 ? 'an ID' : `${missing.length} IDs`} that ${missing.length === 1 ? 'was' : 'were'} not extracted: ${missing.slice(0, 12).join(', ')}${missing.length > 12 ? ', …' : ''}. Check ${missing.length === 1 ? 'it' : 'them'} before reviewing.`
    : null;
  return { text, warning };
}

// ---- phase 3: the BA review -------------------------------------------------------------------------

/** Where a change stands, for its pill. Never calls something approved that a reviewer has not approved. */
export function outcomeView(outcome: SrsChangeOutcome): { label: string; tone: ChangeTone } | null {
  switch (outcome) {
    case 'open':
      return { label: 'Needs a decision', tone: 'warning' };
    case 'modificationRequested':
      return { label: 'Modification requested', tone: 'warning' };
    case 'awaitingApproval':
      return { label: 'Accepted · awaiting reviewer approval', tone: 'info' };
    case 'approved':
      return { label: 'Accepted · approved', tone: 'success' };
    case 'applied':
      return { label: 'Accepted · ID recorded', tone: 'success' };
    case 'retired':
      return { label: 'Retired', tone: 'neutral' };
    case 'rejected':
      return { label: 'Rejected', tone: 'neutral' };
    case 'rejectedByReviewer':
      return { label: 'Rejected by the reviewer', tone: 'danger' };
    case 'superseded':
      return { label: 'Closed: a later version was compared', tone: 'neutral' };
    case 'resultMissing':
      return { label: 'Accepted · requirement no longer exists', tone: 'danger' };
    default:
      return null;
  }
}

export function decisionLabel(kind: SrsChangeDecisionKind): string {
  switch (kind) {
    case SRS_CHANGE_DECISION.Accept:
      return 'Accepted';
    case SRS_CHANGE_DECISION.Reject:
      return 'Rejected';
    case SRS_CHANGE_DECISION.RequestModification:
      return 'Requested a modification';
    case SRS_CHANGE_DECISION.ApproveRetirement:
      return 'Approved the retirement';
    case SRS_CHANGE_DECISION.RejectRetirement:
      return 'Rejected the retirement';
    default:
      return 'Closed (a later version was compared)';
  }
}

/** A comment is required to reject, to request a modification and to reject a retirement (the server checks too). */
export const commentRequired = (kind: SrsChangeDecisionKind): boolean =>
  kind === SRS_CHANGE_DECISION.Reject || kind === SRS_CHANGE_DECISION.RequestModification || kind === SRS_CHANGE_DECISION.RejectRetirement;

export interface ReviewerContext {
  userId: string | null;
  /** Business Analyst or Administrator: decides changes. */
  canDecide: boolean;
  /** Reviewer, Business Analyst or Administrator: decides a proposed retirement. */
  canReviewRetirement: boolean;
}

export interface ChangeAction {
  kind: SrsChangeDecisionKind;
  label: string;
  /** Why it is not offered to this person, shown instead of the button (null: offered). */
  blockedReason: string | null;
}

/**
 * The decisions this person can make on a change now: the server's allowed decisions, worded for the change, limited by
 * role and separation of duties (who proposed a retirement may not decide it). The server enforces all of it again.
 */
export function changeActions(change: SrsChange, who: ReviewerContext): ChangeAction[] {
  const removed = change.kind === REQUIREMENT_CHANGE_KIND.Removed;
  const proposer = change.decisions.filter((d) => d.decision === SRS_CHANGE_DECISION.Accept).at(-1)?.reviewerUserId ?? null;
  return change.allowedDecisions
    .filter((kind) => kind !== SRS_CHANGE_DECISION.Supersede)
    .map((kind) => {
      const retirementStep = kind === SRS_CHANGE_DECISION.ApproveRetirement || kind === SRS_CHANGE_DECISION.RejectRetirement;
      let blockedReason: string | null = null;
      if (retirementStep) {
        if (!who.canReviewRetirement) blockedReason = 'A Reviewer, Business Analyst or Administrator decides a retirement.';
        else if (proposer && proposer === who.userId) blockedReason = 'You proposed this retirement; someone else must decide it.';
      } else if (!who.canDecide) {
        blockedReason = 'A Business Analyst or Administrator decides SRS changes.';
      }
      return { kind, label: actionLabel(kind, change, removed), blockedReason };
    });
}

function actionLabel(kind: SrsChangeDecisionKind, change: SrsChange, removed: boolean): string {
  switch (kind) {
    case SRS_CHANGE_DECISION.Accept:
      if (removed) return 'Propose retirement';
      if (change.kind === REQUIREMENT_CHANGE_KIND.New) return 'Accept as new draft';
      if (change.kind === REQUIREMENT_CHANGE_KIND.Modified) return 'Accept revision';
      if (change.kind === REQUIREMENT_CHANGE_KIND.Unchanged) return 'Confirm ID change';
      return 'Accept…';
    case SRS_CHANGE_DECISION.Reject:
      return removed ? 'Keep requirement' : 'Reject';
    case SRS_CHANGE_DECISION.RequestModification:
      return 'Request modification';
    case SRS_CHANGE_DECISION.ApproveRetirement:
      return 'Approve retirement';
    case SRS_CHANGE_DECISION.RejectRetirement:
      return 'Reject retirement';
    default:
      return '';
  }
}

/** What accepting will do, said before it is done. */
export function acceptEffect(change: SrsChange): string {
  switch (change.kind) {
    case REQUIREMENT_CHANGE_KIND.New:
      return 'Adds it as a Draft requirement authored by you. It then goes through the normal review; you cannot approve it yourself.';
    case REQUIREMENT_CHANGE_KIND.Modified:
      return `Creates a new version of ${change.existingCode ?? 'the requirement'} with this wording. An approved requirement goes to Under Review and its approved version stays the approved one until another person approves this revision. Downstream work is flagged for review, never changed.`;
    case REQUIREMENT_CHANGE_KIND.Removed:
      return `Proposes retiring ${change.existingCode ?? 'the requirement'}. Nothing changes until a reviewer (not you, not its author) approves the retirement; its history and links are kept.`;
    case REQUIREMENT_CHANGE_KIND.Unchanged:
      return `Records the new ID on ${change.existingCode ?? 'the requirement'}. Its wording, status and approval stay as they are.`;
    default:
      return 'Choose which existing requirement this is (a new version of it is created for review), or add it as a new draft. It is never merged by itself.';
  }
}

/** Changes that still wait for someone, shown by the "To decide" filter. */
export function waitingForDecision(change: SrsChange): boolean {
  return change.outcome === 'open' || change.outcome === 'modificationRequested' || change.reviewStatus === CHANGE_REVIEW_STATUS.RetirementProposed;
}

/** A new id for one decision request: a retried or double-submitted request reuses it, so it is never decided twice. */
export function newRequestId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') return crypto.randomUUID();
  return 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, (c) => {
    const r = (Math.random() * 16) | 0;
    return (c === 'x' ? r : (r & 0x3) | 0x8).toString(16);
  });
}
