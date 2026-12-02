// Analysis — the one "Generate Missing Acceptance Criteria" action: the button with its count, the coverage
// line, what the run leaves alone, and the run's progress / completion with Retry for a failed story.
// State and requests live in RequirementWorkspace; this only renders them.
import type { BulkProgress } from '../lib/bulkTestGeneration';
import { countStates } from '../lib/bulkTestGeneration';
import {
  buttonLabel,
  completionText,
  coverageText,
  progressText,
  skippedText,
  withoutCriteria,
  type BulkCriteriaPlan,
} from '../lib/bulkAcceptanceCriteria';
import { IconAlert, IconCheckCircle, IconSparkles } from './icons';

export interface BulkCriteriaRun {
  plan: BulkCriteriaPlan;
  progress: BulkProgress;
  created: number;
}

export function BulkCriteriaPanel({
  plan,
  run,
  running,
  loading,
  disabledHint,
  retrying,
  onGenerate,
  onRetry,
}: {
  /** Coverage from the data on screen; null until the requirements and their links have loaded. */
  plan: BulkCriteriaPlan | null;
  /** The last run on this page for the selected source. */
  run: BulkCriteriaRun | null;
  running: boolean;
  loading: boolean;
  /** Why the button is unavailable (e.g. no functional requirements yet); undefined when it is available. */
  disabledHint?: string;
  /** The story id a single Retry is running for, if any. */
  retrying: string | null;
  onGenerate: () => void;
  onRetry: (storyId: string) => void;
}) {
  const nothingToDo = plan !== null && plan.missing.length === 0;
  const disabled = running || loading || disabledHint !== undefined || nothingToDo || retrying !== null;
  const title =
    disabledHint ??
    (loading
      ? 'Loading the requirements…'
      : nothingToDo
        ? 'Every functional requirement that has a user story already has acceptance criteria.'
        : 'Generates the acceptance criteria still needed, for every functional requirement without any, through its user stories. Requirements that already have acceptance criteria — generated for a story or stated in the SRS — are skipped, and existing criteria are never changed.');

  return (
    <div className="bulk-ac" id="sec-generate-ac">
      <div className="bulk-ac-row">
        <button
          type="button"
          className={`btn ${disabled ? 'btn-secondary' : 'btn-primary'} btn-sm`}
          disabled={disabled}
          aria-busy={running || undefined}
          onClick={onGenerate}
          title={title}
        >
          {running ? <span className="btn-spinner" aria-hidden="true" /> : <IconSparkles width={14} height={14} />}
          {running ? 'Generating…' : buttonLabel(plan)}
        </button>
        {loading && !running && <span className="muted bulk-tc-loading">Loading requirements…</span>}
      </div>
      {plan && plan.totalRequirements > 0 && (
        <p className="bulk-ac-coverage" data-testid="ac-coverage">
          {coverageText(plan)}
          {withoutCriteria(plan) === 0 && ' — nothing to generate.'}
        </p>
      )}
      {plan && !run && skippedText(plan).map((line) => (
        <p key={line} className="bulk-tc-skipped">
          {line}
        </p>
      ))}
      {run && <BulkCriteriaStatus run={run} retrying={retrying} onRetry={onRetry} />}
    </div>
  );
}

function BulkCriteriaStatus({ run, retrying, onRetry }: { run: BulkCriteriaRun; retrying: string | null; onRetry: (storyId: string) => void }) {
  const { plan, progress, created } = run;
  const c = countStates(progress);
  const total = progress.items.length;
  const failed = progress.items.filter((i) => i.state === 'failed');
  const done = c.succeeded + c.failed;
  const tone = progress.running || total === 0 ? 'info' : c.failed > 0 ? 'warning' : 'success';
  const skipped = skippedText(plan);
  return (
    <div className={`alert alert-${tone} req-alert bulk-tc-status bulk-ac-status`} role="status" aria-live="polite">
      {progress.running ? (
        <span className="btn-spinner" aria-hidden="true" />
      ) : tone === 'warning' ? (
        <IconAlert width={16} height={16} />
      ) : (
        <IconCheckCircle width={16} height={16} />
      )}
      <div className="bulk-tc-body">
        <strong>
          {progress.running
            ? progressText(progress)
            : total === 0
              ? 'No functional requirements need acceptance criteria.'
              : completionText(progress, created)}
        </strong>
        {progress.running && (
          <div className="progress-track" role="progressbar" aria-label="Acceptance criteria generation progress" aria-valuemin={0} aria-valuemax={total} aria-valuenow={done}>
            <div className="progress-fill" style={{ width: `${total ? (done / total) * 100 : 0}%` }} />
          </div>
        )}
        {total > 0 && (
          <p className="bulk-tc-counts">
            <span className="bulk-tc-count ok">{c.succeeded} done</span>
            <span className="bulk-tc-count fail">{c.failed} failed</span>
            <span className="bulk-tc-count wait">{c.pending + c.running} pending</span>
          </p>
        )}
        {skipped.map((line) => (
          <p key={line} className="bulk-tc-skipped">
            {line}
          </p>
        ))}
        {failed.length > 0 && (
          <ul className="bulk-tc-failures">
            {failed.map((f) => (
              <li key={f.id}>
                <span className="code">{f.code}</span>
                {plan.storyRequirements[f.id]?.length ? ` (${plan.storyRequirements[f.id].join(', ')})` : ''} {f.error}{' '}
                <button
                  type="button"
                  className="btn btn-ghost btn-sm"
                  disabled={progress.running || retrying !== null}
                  aria-label={`Retry ${f.code}`}
                  onClick={() => onRetry(f.id)}
                >
                  {retrying === f.id ? 'Retrying…' : 'Retry'}
                </button>
              </li>
            ))}
          </ul>
        )}
      </div>
    </div>
  );
}
