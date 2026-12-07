import { ApiError } from '../api/client';
import type { LifecycleCheck } from '../api/types';

// Stable codes the API puts on ProblemDetails responses (ApplicationExceptionHandler). Their
// `detail` text is written for end users and never contains secrets or stack traces.
const USER_FACING_CODES = new Set([
  'ai_not_configured',
  'ai_auth_failed',
  'ai_rate_limited',
  'ai_timeout',
  'ai_unavailable',
  'ai_request_rejected',
  'ai_content_blocked',
  'ai_invalid_output',
  // Batched AI runs (AiChunkRunService): batch mode off, a run that cannot start, an active run.
  'batch_mode_disabled',
  'ai_batch_not_needed',
  'ai_batch_too_many_parts',
  'ai_batch_cannot_plan',
  'ai_batch_run_active',
  'invalid_status_transition',
  'validation_failed',
  // §5 lifecycle: failing exit checks, wrong state / skipped stage / lost race, role or separation of duties.
  'lifecycle_evidence_failed',
  'conflict',
  'forbidden',
  // ADR-004 phase 4: a later SRS version is not compared while an earlier one's review is unresolved.
  'srs_comparison_blocked',
]);

interface ProblemDetails {
  title?: unknown;
  detail?: unknown;
  code?: unknown;
  retryable?: unknown;
  message?: unknown;
}

function parseBody(err: ApiError): unknown {
  try {
    return JSON.parse(err.message) as unknown;
  } catch {
    return undefined; // plain-text body
  }
}

/** The machine-readable error code from an API ProblemDetails response, if any. */
export function apiErrorCode(err: unknown): string | null {
  if (!(err instanceof ApiError)) return null;
  const parsed = parseBody(err) as ProblemDetails | undefined;
  return parsed && typeof parsed === 'object' && typeof parsed.code === 'string' ? parsed.code : null;
}

/** The failing exit checks a lifecycle 409 (`lifecycle_evidence_failed`) carries, or []. */
export function failingChecksOf(err: unknown): LifecycleCheck[] {
  if (!(err instanceof ApiError)) return [];
  const parsed = parseBody(err) as { failingChecks?: unknown } | undefined;
  return parsed && Array.isArray(parsed.failingChecks) ? (parsed.failingChecks as LifecycleCheck[]) : [];
}

/** True when the API says trying the same request again later may succeed (rate limit, timeout, outage). */
export function isRetryableApiError(err: unknown): boolean {
  if (!(err instanceof ApiError)) return false;
  const parsed = parseBody(err) as ProblemDetails | undefined;
  return !!parsed && typeof parsed === 'object' && parsed.retryable === true;
}

/**
 * Turns an API failure into a short, user-facing sentence. Known application errors (AI provider
 * failures, rejected status changes, validation) show the API's own explanation - including for
 * 5xx AI errors, which previously all read "An unexpected error occurred". Anything else falls back
 * to the caller's wording so raw server output (or a stack trace) is never shown.
 */
export function apiErrorText(err: unknown, fallback: string): string {
  if (!(err instanceof ApiError)) return fallback;

  const parsed = parseBody(err);
  if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
    const problem = parsed as ProblemDetails;
    if (typeof problem.code === 'string' && USER_FACING_CODES.has(problem.code)) {
      const title = typeof problem.title === 'string' ? problem.title : '';
      const detail = typeof problem.detail === 'string' ? problem.detail : '';
      return [title, detail].filter(Boolean).join(' ') || fallback;
    }
  }

  if (err.status === 403) return 'You do not have permission to do that.';
  if (err.status === 404) {
    // A plain-text 404 is the API's own explanation (e.g. "No user with email ..."); a bare or
    // ProblemDetails 404 just means the thing is gone.
    const text = typeof parsed === 'string' ? parsed : parsed === undefined ? err.message : '';
    const usable = text && text !== 'Not Found' && text.length < 200 && !text.includes('\n');
    return usable ? text : 'That item no longer exists.';
  }
  if (err.status >= 500 || err.status === 0) return fallback;

  if (typeof parsed === 'string') return parsed;
  if (Array.isArray(parsed) && parsed.every((p) => typeof p === 'string')) return parsed.join(' ');
  if (parsed && typeof parsed === 'object') {
    const problem = parsed as ProblemDetails;
    const m = problem.message ?? problem.detail ?? problem.title;
    if (typeof m === 'string') return m;
  }
  return err.message && err.message.length < 200 && !err.message.includes('\n') ? err.message : fallback;
}
