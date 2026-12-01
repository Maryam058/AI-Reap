// Feedback for an approve/reject decision, shown on the artifact card itself (not only in the workspace
// banner, which is out of view when the card is far down the page). Wording only: the decision, its
// rules and the API are unchanged. A failed decision leaves the artifact as it was, so every failure
// message says the decision was not recorded and what to do next.
import { ApiError } from '../api/client';
import { apiErrorCode } from './errors';

export type DecisionKind = 'approve' | 'reject';

/** What a decision handler reports back to the card. */
export type DecisionOutcome = { ok: true; message: string } | { ok: false; message: string };

const verb = (kind: DecisionKind) => (kind === 'approve' ? 'approval' : 'rejection');

function problemDetail(err: ApiError): string {
  try {
    const parsed = JSON.parse(err.message) as { detail?: unknown };
    return typeof parsed?.detail === 'string' ? parsed.detail.trim() : '';
  } catch {
    return '';
  }
}

/** The success line for a recorded decision, e.g. "Approved v2." */
export function decisionSuccessText(kind: DecisionKind, version: number): string {
  return kind === 'approve' ? `Approved v${version}.` : `Rejected v${version}. Your reason is recorded in the review history.`;
}

/**
 * Turns a failed approve/reject request into one sentence for the card. Business-rule refusals (evidence,
 * separation of duties, state machine) keep the API's own explanation, which is written for end users.
 */
export function decisionErrorText(err: unknown, kind: DecisionKind): string {
  const notRecorded = `The ${verb(kind)} was not recorded.`;

  // fetch() itself failed: the API is not running or the network is down.
  if (!(err instanceof ApiError)) {
    return `Could not reach the server. ${notRecorded} Check your connection and try again.`;
  }

  const code = apiErrorCode(err);
  const detail = problemDetail(err);

  if (err.status === 401) {
    return `Your session has expired. ${notRecorded} Sign in again, then retry.`;
  }
  if (err.status === 403) {
    // The API's reason (e.g. "you are its author") when it gives one; otherwise a role refusal.
    return detail
      ? `${detail} ${notRecorded}`
      : `You do not have permission to ${kind} this artifact. ${notRecorded}`;
  }
  if (err.status === 404) {
    return `This artifact no longer exists or you can no longer see it. ${notRecorded} Reload the page.`;
  }
  if (err.status === 409 && code === 'conflict' && /is not the current version/i.test(detail)) {
    return `This artifact was changed after you opened it. ${notRecorded} The latest version is now shown: review it, then decide again.`;
  }
  if (err.status === 409 && code === 'invalid_status_transition') {
    return `${detail || 'This artifact is no longer awaiting a decision.'} ${notRecorded} Reload the page to see its current status.`;
  }
  if ((err.status === 409 || err.status === 400) && detail) {
    return detail.endsWith('.') ? `${detail} ${notRecorded}` : `${detail}. ${notRecorded}`;
  }
  if (err.status >= 500 || err.status === 0) {
    return `The server ran into a problem. ${notRecorded} Try again in a moment.`;
  }
  return `${notRecorded} Try again.`;
}

/** Whether the failure means the card is showing an out-of-date version (so the list should be reloaded). */
export function isStaleVersion(err: unknown): boolean {
  return err instanceof ApiError && err.status === 409 && apiErrorCode(err) === 'conflict' && /is not the current version/i.test(problemDetail(err));
}
