import { useId, useRef, useState } from 'react';
import {
  REQUIREMENT_CHANGE_KIND,
  SRS_CHANGE_DECISION,
  SRS_CHANGE_RESOLUTION,
  type SrsChange,
  type SrsChangeDecisionKind,
  type SrsChangeDecisionRequest,
  type SrsChangeResolution,
  type SrsComparison,
} from '../api/types';
import { personLabel } from '../hooks/useMemberNames';
import { apiErrorText } from '../lib/errors';
import { formatFullDateTime } from '../lib/format';
import {
  CHANGE_FILTERS,
  acceptEffect,
  changeActions,
  changeKindView,
  commentRequired,
  decisionLabel,
  extractionNote,
  filterChanges,
  filterCount,
  idLabel,
  itemKindLabel,
  matchLabel,
  newRequestId,
  outcomeView,
  type ChangeAction,
  type ChangeFilter,
  type ReviewerContext,
} from '../lib/srsComparison';
import { IconAlert, IconInfo } from './icons';

export interface SrsComparisonPanelProps {
  comparison: SrsComparison;
  /** Who is looking, for which decisions to offer (the server enforces roles and separation of duties again). */
  reviewer?: ReviewerContext;
  names?: Map<string, string>;
  /** Sends one decision; resolves when it is recorded (the panel is then given the new comparison). */
  onDecide?: (change: SrsChange, request: SrsChangeDecisionRequest) => Promise<void>;
}

/**
 * SRS comparison and its review (ADR-004 phases 2-3): what a later version states, compared with the project's
 * requirements, and the Business Analyst's decision on each change. A decision never approves anything: an accepted
 * change becomes a draft, a revision under review, a recorded ID or a retirement proposal, decided by the normal workflow.
 */
export function SrsComparisonPanel({ comparison, reviewer, names = new Map(), onDecide }: SrsComparisonPanelProps) {
  const waiting = filterCount(comparison, 'decide');
  const [filter, setFilter] = useState<ChangeFilter>(waiting > 0 ? 'decide' : 'changes');
  // A decided change closes and leaves the "waiting" filters; this line says what was recorded.
  const [lastDecision, setLastDecision] = useState<string | null>(null);
  const filtersRef = useRef<HTMLDivElement>(null);
  const scrollRef = useRef<HTMLDivElement>(null);
  const shown = filterChanges(comparison.changes, filter);
  const decide = onDecide
    ? async (change: SrsChange, request: SrsChangeDecisionRequest) => {
        await onDecide(change, request);
        const label = idLabel(change);
        setLastDecision(`${decisionLabel(request.decision)}: ${label === 'No ID in the document' ? change.title ?? 'the change' : label}.`);
      }
    : undefined;
  const note = extractionNote(comparison.extraction);
  const review = comparison.review;

  return (
    <div className="srs-comparison" aria-label={`Comparison of version ${comparison.versionNumber}`}>
      <div className="srs-comparison-head">
        <h4>What changed in version {comparison.versionNumber}</h4>
        {comparison.comparedAt && <span className="srs-versions-summary">Compared {formatFullDateTime(comparison.comparedAt)}</span>}
      </div>

      <p className="srs-comparison-notice" role="note">
        <IconInfo width={14} height={14} aria-hidden="true" />
        <span>
          {review.complete
            ? `Review complete: all ${review.required} changes were decided and nothing waits for approval. This version is the document's active baseline.`
            : `Nothing changes in the project until a change is decided. Accepting one creates a draft, a revision for review, or a retirement proposal; an approved requirement stays approved until a reviewer approves its revision. ${review.decided} of ${review.required} decided${review.awaitingApproval ? `, ${review.awaitingApproval} awaiting a reviewer` : ''}.`}
        </span>
      </p>

      <p className="srs-versions-intro">{note.text}</p>
      {note.warning && (
        <div className="alert alert-warning req-alert" role="alert">
          <IconAlert width={16} height={16} />
          <span>{note.warning}</span>
        </div>
      )}

      <div ref={filtersRef} className="srs-comparison-filters" role="group" aria-label="Show">
        {CHANGE_FILTERS.map((f) => (
          <button
            key={f.key}
            type="button"
            className={`srs-filter ${filter === f.key ? 'active' : ''}`}
            aria-pressed={filter === f.key}
            onClick={() => {
              setFilter(f.key);
              setLastDecision(null);
              // Bring the chosen section into view, starting at its first change.
              scrollRef.current?.scrollTo({ top: 0 });
              filtersRef.current?.scrollIntoView?.({ behavior: 'smooth', block: 'start' });
            }}
          >
            {f.label} <span className="srs-filter-count">{filterCount(comparison, f.key)}</span>
          </button>
        ))}
      </div>

      {lastDecision && (
        <p className="srs-versions-intro srs-last-decision" role="status">
          {lastDecision} It is listed under All changes.
        </p>
      )}

      {shown.length === 0 ? (
        <p className="srs-versions-intro" role="status">
          {filter === 'decide'
            ? 'Nothing waits for a decision.'
            : filter === 'changes'
              ? 'No differences: every requirement in this version matches the project.'
              : 'Nothing in this group.'}
        </p>
      ) : (
        <div ref={scrollRef} className="srs-change-scroll">
          <ul className="srs-change-list" aria-label="Changes">
            {shown.map((change) => (
              <ChangeRow key={change.id} change={change} reviewer={reviewer} names={names} onDecide={decide} />
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}

function ChangeRow({
  change,
  reviewer,
  names,
  onDecide,
}: {
  change: SrsChange;
  reviewer?: ReviewerContext;
  names: Map<string, string>;
  onDecide?: SrsComparisonPanelProps['onDecide'];
}) {
  const kind = changeKindView(change.kind);
  const outcome = outcomeView(change.outcome);
  const showPrevious = change.kind !== REQUIREMENT_CHANGE_KIND.New && change.previousText;
  const showLatest = change.kind !== REQUIREMENT_CHANGE_KIND.Removed && change.latestText;
  const actions = reviewer && onDecide ? changeActions(change, reviewer) : [];
  const [choosing, setChoosing] = useState<ChangeAction | null>(null);

  return (
    <li className={`srs-change kind-${kind.label.toLowerCase()}`}>
      <div className="srs-change-head">
        <span className={`status-pill tone-${kind.tone}`}>{kind.label}</span>
        <span className="srs-change-id">{idLabel(change)}</span>
        <span className="srs-version-meta">{itemKindLabel(change)}</span>
        {change.existingCode && <span className="srs-version-meta">· {change.existingCode}</span>}
        {change.reworded && <span className="status-pill tone-neutral">Reworded</span>}
        {change.idChanged && <span className="status-pill tone-warning">ID changed — confirm</span>}
        {outcome && <span className={`status-pill tone-${outcome.tone} srs-change-outcome`}>{outcome.label}</span>}
      </div>
      {change.title && <p className="srs-change-title">{change.title}</p>}

      {(showPrevious || showLatest) && (
        <div className={`srs-change-texts ${showPrevious && showLatest ? 'two' : ''}`}>
          {showPrevious && (
            <div className="srs-change-text">
              <span className="detail-label">{change.kind === REQUIREMENT_CHANGE_KIND.Removed ? 'Earlier version' : 'Current requirement'}</span>
              <p>{change.previousText}</p>
            </div>
          )}
          {showLatest && (
            <div className="srs-change-text">
              <span className="detail-label">Version as uploaded</span>
              <p>{change.latestText}</p>
            </div>
          )}
        </div>
      )}

      <p className="srs-change-why">{change.explanation}</p>
      {change.candidates.length > 0 && change.kind === REQUIREMENT_CHANGE_KIND.Uncertain && (
        <p className="srs-version-meta">
          Possible matches: {change.candidates.map((c) => `${c.code}${c.originalId ? ` (${c.originalId})` : ''} ${Math.round(c.similarity * 100)}%`).join(', ')}
        </p>
      )}
      <p className="srs-version-meta">
        {matchLabel(change)}
        {change.sourceSection ? ` · ${change.sourceSection}` : ''}
        {change.evidenceStatus ? ` · evidence ${change.evidenceStatus}` : ''}
        {!change.decisionRequired ? ' · No decision needed' : ''}
      </p>

      {change.resultArtifactCode && (
        <p className="srs-change-result">
          {change.kind === REQUIREMENT_CHANGE_KIND.Removed
            ? `${change.resultArtifactCode} v${change.resultVersion}`
            : change.kind === REQUIREMENT_CHANGE_KIND.New || (change.resultVersion ?? 0) === 1
              ? `Created ${change.resultArtifactCode}`
              : `${change.resultArtifactCode} v${change.resultVersion}`}
          {change.resultStatus != null ? ` · now ${statusWord(change.resultStatus)}` : ''}
        </p>
      )}

      {change.decisions.length > 0 && (
        <ol className="srs-decision-history" aria-label="Decisions">
          {change.decisions.map((d) => (
            <li key={d.id}>
              <span className="srs-decision-what">{decisionLabel(d.decision)}</span>{' '}
              {d.reviewerRole === 'System' ? 'by the system' : `by ${personLabel(d.reviewerUserId, d.reviewerRole, names, reviewer?.userId ?? null)}`} ·{' '}
              {formatFullDateTime(d.decidedAt)}
              {d.comment && <span className="srs-decision-comment"> — “{d.comment}”</span>}
            </li>
          ))}
        </ol>
      )}

      {actions.length > 0 && !choosing && (
        <div className="srs-change-actions">
          {actions.map((a) =>
            a.blockedReason ? null : (
              <button
                key={a.kind}
                type="button"
                className={`btn btn-sm ${a.kind === SRS_CHANGE_DECISION.Accept || a.kind === SRS_CHANGE_DECISION.ApproveRetirement ? 'btn-primary' : 'btn-secondary'}`}
                onClick={() => setChoosing(a)}
              >
                {a.label}
              </button>
            ),
          )}
          {actions.every((a) => a.blockedReason) && <span className="srs-version-meta">{actions[0].blockedReason}</span>}
        </div>
      )}

      {choosing && onDecide && <DecisionForm change={change} action={choosing} onCancel={() => setChoosing(null)} onDecide={onDecide} onDone={() => setChoosing(null)} />}
    </li>
  );
}

function statusWord(status: number): string {
  return ['AI generated', 'Draft', 'Under review', 'Approved', 'Rejected', 'Implemented', 'Verified', 'Retired'][status] ?? 'unknown';
}

function DecisionForm({
  change,
  action,
  onCancel,
  onDecide,
  onDone,
}: {
  change: SrsChange;
  action: ChangeAction;
  onCancel: () => void;
  onDecide: NonNullable<SrsComparisonPanelProps['onDecide']>;
  onDone: () => void;
}) {
  const id = useId();
  // One id per opened form: pressing Confirm again after a failure (or twice) repeats the same request.
  const [requestId] = useState(newRequestId);
  const [comment, setComment] = useState('');
  const uncertain = change.kind === REQUIREMENT_CHANGE_KIND.Uncertain && action.kind === SRS_CHANGE_DECISION.Accept;
  const [choice, setChoice] = useState<string | null>(null); // a candidate's artifact id, or 'new'
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const needsComment = commentRequired(action.kind);
  const ready = (!needsComment || comment.trim().length > 0) && (!uncertain || choice !== null) && comment.length <= 2000;

  const submit = async () => {
    if (!ready || busy) return;
    setBusy(true);
    setError(null);
    const resolution: SrsChangeResolution = uncertain
      ? choice === 'new'
        ? SRS_CHANGE_RESOLUTION.AddAsNew
        : SRS_CHANGE_RESOLUTION.MatchCandidate
      : SRS_CHANGE_RESOLUTION.Default;
    try {
      await onDecide(change, {
        decision: action.kind as SrsChangeDecisionKind,
        comment: comment.trim() || null,
        requestId,
        resolution,
        candidateArtifactId: uncertain && choice !== 'new' ? choice : null,
      });
      onDone();
    } catch (e) {
      setError(apiErrorText(e, 'The decision could not be recorded. Nothing was changed; try again.'));
      setBusy(false);
    }
  };

  return (
    <div className="srs-decision-form" role="group" aria-label={action.label}>
      {(action.kind === SRS_CHANGE_DECISION.Accept || action.kind === SRS_CHANGE_DECISION.ApproveRetirement) && (
        <p className="srs-version-meta">
          {action.kind === SRS_CHANGE_DECISION.ApproveRetirement
            ? `Retires ${change.existingCode ?? 'the requirement'}: it leaves every active list, keeps its history and links, and everything built on it is flagged for review.`
            : acceptEffect(change)}
        </p>
      )}

      {uncertain && (
        <fieldset className="srs-decision-choice">
          <legend className="detail-label">This requirement is</legend>
          {change.candidates.map((c) => (
            <label key={c.artifactId}>
              <input type="radio" name={`${id}-choice`} value={c.artifactId} checked={choice === c.artifactId} onChange={() => setChoice(c.artifactId)} />{' '}
              {c.code}
              {c.originalId ? ` (${c.originalId})` : ''} — a new version of it is created for review
            </label>
          ))}
          <label>
            <input type="radio" name={`${id}-choice`} value="new" checked={choice === 'new'} onChange={() => setChoice('new')} /> A new requirement (added as a draft)
          </label>
        </fieldset>
      )}

      <label className="detail-label" htmlFor={`${id}-comment`}>
        {needsComment ? (action.kind === SRS_CHANGE_DECISION.RequestModification ? 'What needs to change (required)' : 'Reason (required)') : 'Comment (optional)'}
      </label>
      <textarea id={`${id}-comment`} className="input" rows={2} maxLength={2000} value={comment} onChange={(e) => setComment(e.target.value)} />

      {error && (
        <div className="alert alert-danger req-alert" role="alert">
          <IconAlert width={16} height={16} />
          <span>{error}</span>
        </div>
      )}

      <div className="srs-change-actions">
        <button type="button" className="btn btn-primary btn-sm" disabled={!ready || busy} onClick={submit}>
          {busy ? <span className="btn-spinner" aria-hidden="true" /> : null} Confirm: {action.label.replace('…', '')}
        </button>
        <button type="button" className="btn btn-ghost btn-sm" disabled={busy} onClick={onCancel}>
          Cancel
        </button>
      </div>
    </div>
  );
}
