import { useState } from 'react';
import { ArtifactEditDialog } from './ArtifactEditDialog';
import { IconCheck, IconChevronDown, IconEdit, IconSparkles, IconX } from './icons';
import { artifactsApi } from '../api/artifacts';
import { ARTIFACT_PRIORITY_LABELS, ARTIFACT_STATUS, type ArtifactSummary, type SuggestedRequirementData } from '../api/types';
import { useDisclosure } from '../lib/disclosure';
import { apiErrorText } from '../lib/errors';
import { quoteLabel } from '../lib/evidence';
import { AI_GENERATED_LABEL, PROPOSED_LABEL, coverageLine, gapLabel } from '../lib/suggestions';

// The server's NFR categories (AiVocabulary.NfrCategories).
export const NFR_CATEGORIES = ['Performance', 'Security', 'Availability', 'Scalability', 'Usability', 'Maintainability', 'Compliance', 'Observability'];

interface Props {
  suggestion: ArtifactSummary;
  /** Administrator/BusinessAnalyst: may edit, accept and reject (the server enforces the same). */
  canDecide: boolean;
  token: string | null;
  onChanged: () => void;
  collapsible?: boolean;
}

function Row({ label, value }: { label: string; value?: string | null }) {
  if (!value) return null;
  return (
    <p className="detail-row">
      <span className="detail-label">{label}</span>
      <span className="detail-value">{value}</span>
    </p>
  );
}

/**
 * v5 — one AI-suggested requirement. It is not a requirement of the source and not a project requirement:
 * the card says so, separates what the source actually says (verified quotes) from the AI's
 * recommendation, and shows the requirements that already cover part of it. Accept adds a NEW draft
 * FR/NFR (still to be reviewed and approved); Reject needs a reason; Edit changes the suggestion's
 * content before deciding. A decided suggestion is read-only.
 */
export function SuggestedRequirementCard({ suggestion, canDecide, token, onChanged, collapsible = false }: Props) {
  const data = suggestion.data as unknown as SuggestedRequirementData;
  const functional = data.requirementType !== 'NonFunctional';
  const pending = suggestion.status !== ARTIFACT_STATUS.Approved && suggestion.status !== ARTIFACT_STATUS.Rejected;
  const disclosure = useDisclosure(!collapsible);
  const expanded = !collapsible || disclosure.open;
  const [busy, setBusy] = useState(false);
  const [editing, setEditing] = useState(false);
  const [rejecting, setRejecting] = useState(false);
  const [reason, setReason] = useState('');
  const [error, setError] = useState<string | null>(null);
  // A non-functional suggestion is accepted under a category chosen here (prefilled with its own).
  const [category, setCategory] = useState(data.category ?? '');
  const covered = pending && (data.coveredBy?.length ?? 0) > 0;
  // An item the SRS itself proposes (not built): the source's words, never an AI recommendation.
  const proposed = data.gapType === 'proposed_in_source';
  const firstCover = data.coveredBy?.[0];

  const verified = (data.evidence ?? []).filter((q) => q.status === 'verified');
  const statusText =
    suggestion.status === ARTIFACT_STATUS.Approved
      ? `Accepted${data.acceptedArtifactCode ? ` as ${data.acceptedArtifactCode}` : ''}`
      : suggestion.status === ARTIFACT_STATUS.Rejected
        ? 'Rejected'
        : covered
          ? 'Already covered'
          : 'Awaiting decision';
  const statusTone =
    suggestion.status === ARTIFACT_STATUS.Approved ? 'success' : suggestion.status === ARTIFACT_STATUS.Rejected ? 'danger' : covered ? 'neutral' : 'warning';

  const run = async (fn: () => Promise<unknown>, failure: string) => {
    setBusy(true);
    setError(null);
    try {
      await fn();
      onChanged();
      return true;
    } catch (err) {
      setError(apiErrorText(err, failure));
      return false;
    } finally {
      setBusy(false);
    }
  };

  const needsCategory = !functional && !category;
  const accept = () => {
    if (needsCategory) {
      setError('Choose a category for this non-functional requirement before accepting it.');
      return;
    }
    return run(
      () => artifactsApi.acceptSuggestion(suggestion.id, suggestion.currentVersion, token, functional ? undefined : { category }),
      'The suggestion could not be accepted.',
    );
  };
  // Dismissing a covered suggestion is a rejection whose reason names what covers it (editable).
  const startDismiss = () => {
    setReason(firstCover ? `Already covered by ${firstCover.code}${firstCover.sourceId ? ` (${firstCover.sourceId})` : ''}.` : '');
    setRejecting(true);
  };
  const reject = async () => {
    if (!reason.trim()) {
      setError('Enter a reason to reject this suggestion.');
      return;
    }
    if (await run(() => artifactsApi.rejectSuggestion(suggestion.id, suggestion.currentVersion, reason.trim(), token), 'The suggestion could not be rejected.')) {
      setRejecting(false);
      setReason('');
    }
  };

  const title = (
    <>
      <span className="code">{suggestion.code}</span>
      <strong className="artifact-title">{suggestion.title}</strong>
    </>
  );

  return (
    <li className={`artifact-card suggestion-card tone-${statusTone}${collapsible ? ' is-collapsible' : ''}${expanded ? '' : ' is-collapsed'}`}>
      <div className="artifact-header">
        {collapsible ? (
          <button type="button" className="artifact-toggle" aria-expanded={expanded} onClick={disclosure.toggle}>
            <IconChevronDown width={15} height={15} className="gen-chevron" />
            {title}
          </button>
        ) : (
          title
        )}
        <span className="artifact-badges">
          {proposed ? (
            <span className="status-pill tone-neutral proposed-badge">{PROPOSED_LABEL}</span>
          ) : (
            <span className="ai-badge suggestion-badge">
              <IconSparkles width={12} height={12} aria-hidden="true" /> {AI_GENERATED_LABEL}
            </span>
          )}
          <span className="status-pill tone-neutral">
            {data.requirementType === 'AcceptanceCriterion' ? 'Acceptance criterion' : functional ? 'Functional' : 'Non-functional'}
          </span>
          {suggestion.priority !== null && <span className="status-pill tone-neutral">{ARTIFACT_PRIORITY_LABELS[suggestion.priority]}</span>}
          <span className={`status-pill tone-${statusTone}`}>{statusText}</span>
        </span>
      </div>

      {!expanded && <p className="artifact-preview">{proposed ? `${PROPOSED_LABEL} · ${data.originalText ?? data.reason}` : `${gapLabel(data.gapType)} · ${data.reason}`}</p>}

      <div className="artifact-content" hidden={!expanded}>
        <div className="artifact-body">
          {covered ? (
            <p className="suggestion-note suggestion-covered-note">
              {coverageLine(data)} It is shown so you can check; it is not added to the requirements. Dismiss it, or accept it anyway if it adds
              something the existing requirement does not say.
            </p>
          ) : pending && proposed ? (
            <p className="suggestion-note">
              The SRS lists this as proposed and not built. It is not one of the SRS&rsquo;s stated requirements and not an AI suggestion; it becomes a
              requirement only if you accept it.
            </p>
          ) : pending ? (
            <p className="suggestion-note">AI recommendation — not stated in the source. It becomes a requirement only if you accept it.</p>
          ) : suggestion.status === ARTIFACT_STATUS.Approved ? (
            <p className="suggestion-note">
              Accepted{data.acceptedArtifactCode ? ` — added as draft requirement ${data.acceptedArtifactCode}` : ''}, which is reviewed and approved like any other.
            </p>
          ) : null}
          {proposed ? (
            <>
              <Row label="In the SRS" value={data.originalText} />
              <Row label="Section" value={data.sourceSection ?? data.originalPassage?.heading ?? null} />
              <Row label="Today" value={data.currentState} />
              {data.movedFrom && <Row label="Previously" value={`${data.movedFrom.code} (v${data.movedFrom.version}), moved by a data correction`} />}
            </>
          ) : (
            <>
              <Row label="Gap" value={gapLabel(data.gapType)} />
              <Row label="Why" value={data.reason} />
            </>
          )}
          <Row label="Suggested" value={data.description} />
          {functional ? (
            <>
              <Row label="Actor" value={data.actor} />
              <Row label="Expected result" value={data.expectedResult} />
            </>
          ) : (
            <>
              {pending && canDecide ? (
                <label className="detail-row suggestion-category">
                  <span className="detail-label">Category</span>
                  <span className="detail-value">
                    <select
                      className="select-input"
                      value={category}
                      onChange={(e) => {
                        setCategory(e.target.value);
                        setError(null);
                      }}
                      aria-label={`Category for ${suggestion.code}`}
                      aria-invalid={needsCategory}
                    >
                      <option value="">Choose a category…</option>
                      {NFR_CATEGORIES.map((c) => (
                        <option key={c} value={c}>
                          {c}
                        </option>
                      ))}
                    </select>
                    {needsCategory && <span className="field-hint"> Required before accepting.</span>}
                  </span>
                </label>
              ) : (
                <Row label="Category" value={data.category} />
              )}
              <Row label="Proposed target" value={data.targetValue} />
            </>
          )}
          <Row label="Concerns" value={data.relatedSourceIds?.length ? data.relatedSourceIds.join(', ') : null} />
          <Row label="Objectives" value={data.businessObjectiveCodes?.length ? data.businessObjectiveCodes.join(', ') : null} />
          <Row label="Assumes" value={data.assumedClarifications?.length ? data.assumedClarifications.join(', ') : null} />

          <div className="detail-row suggestion-support">
            <span className="detail-label">In the source</span>
            <span className="detail-value">
              {verified.length > 0 ? (
                <ul className="suggestion-quotes">
                  {verified.map((q, i) => (
                    <li key={i}>
                      <span className={`status-pill tone-${quoteLabel(q).tone}`}>{q.sourceId ?? q.ref ?? quoteLabel(q).text}</span>{' '}
                      {q.quoteWithheld ? <em>Quote text withheld for your role</em> : <q>{q.quote}</q>}
                    </li>
                  ))}
                </ul>
              ) : (
                <em>Nothing in the source states this; it is the AI&apos;s recommendation only.</em>
              )}
            </span>
          </div>

          {data.overlaps?.length > 0 && (
            <div className="detail-row">
              <span className="detail-label">{covered ? 'Covered by' : 'Partly covered by'}</span>
              <span className="detail-value">
                <ul className="suggestion-quotes">
                  {data.overlaps.map((o) => (
                    <li key={o.code}>
                      <span className="code">{o.code}</span>
                      {o.sourceId && <span className="srs-id-chip">{o.sourceId}</span>} {o.title}{' '}
                      <span className="muted">
                        ({Math.round(o.similarity * 100)}% {o.basis === 'meaning' ? 'similar in meaning' : 'shared wording'})
                      </span>
                    </li>
                  ))}
                </ul>
              </span>
            </div>
          )}

          {!pending && <Row label={suggestion.status === ARTIFACT_STATUS.Rejected ? 'Rejection reason' : 'Note'} value={data.decisionReason} />}
        </div>

        {error && (
          <p className="error" role="alert">
            {error}
          </p>
        )}

        {pending && canDecide && (
          <div className="artifact-actions">
            <button type="button" className={`btn btn-sm ${covered ? 'btn-secondary' : 'btn-primary'}`} disabled={busy || needsCategory} onClick={accept}
              title={needsCategory ? 'Choose a category first.' : 'Adds this as a new draft requirement. It still has to be reviewed and approved.'}>
              <IconCheck width={14} height={14} />
              {covered ? 'Accept anyway' : 'Accept'}
            </button>
            <button type="button" className="btn btn-secondary btn-sm" disabled={busy} onClick={() => setEditing(true)}>
              <IconEdit width={14} height={14} />
              Edit
            </button>
            {!rejecting && (
              <button type="button" className="btn btn-secondary btn-sm" disabled={busy} onClick={covered ? startDismiss : () => setRejecting(true)}>
                <IconX width={14} height={14} />
                {covered ? 'Dismiss' : 'Reject'}
              </button>
            )}
          </div>
        )}

        {pending && canDecide && rejecting && (
          <div className="artifact-review">
            <textarea
              className="req-textarea"
              rows={2}
              value={reason}
              onChange={(e) => setReason(e.target.value)}
              placeholder="Why is this not needed?"
              aria-label={`Reason for rejecting ${suggestion.code}`}
            />
            <div className="artifact-actions">
              <button type="button" className="btn btn-danger btn-sm" disabled={busy} onClick={reject}>
                {covered ? 'Dismiss suggestion' : 'Reject suggestion'}
              </button>
              <button type="button" className="btn btn-ghost btn-sm" disabled={busy} onClick={() => { setRejecting(false); setError(null); }}>
                Cancel
              </button>
            </div>
          </div>
        )}
      </div>

      {editing && <ArtifactEditDialog artifact={suggestion} token={token} onClose={() => setEditing(false)} onSaved={onChanged} />}
    </li>
  );
}
