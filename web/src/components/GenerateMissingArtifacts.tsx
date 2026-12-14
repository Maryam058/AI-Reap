// "Generate Missing …": the bulk action wherever the lifecycle checks report missing artifacts. Beside each failing
// checklist item (variant "compact", one per check) it is named after what that check lacks with the number of
// missing items ("Generate Missing User Stories (64)"); above a stage's checklist (variant "full") it fills every
// gap the checks report, in dependency order. Shown only when a failing check names a kind the viewer may
// generate; it says what can't be generated yet and why, lists the IDs a run processes with each one's outcome,
// and can retry only the items that failed. One run per project (hooks/useMissingArtifacts); only the button that
// started it reports it, the others wait. The individual Generate buttons on each page are unchanged.
import { useState, useSyncExternalStore } from 'react';
import type { LifecycleCheck } from '../api/types';
import { useAuth } from '../auth/AuthContext';
import { useOptionalProjectContext } from '../context/ProjectContext';
import { clearMissingRun, startMissingRun, stopMissingRun, useMissingPlan, useMissingRun } from '../hooks/useMissingArtifacts';
import { activeBulkRun, busyText, subscribeBulkRuns } from '../lib/generationGate';
import {
  ITEM_STATE_LABEL,
  KIND_LABEL,
  NEEDS_REVIEW_NOTE,
  actionLabel,
  buttonLabel,
  failedCount,
  failedItems,
  hasWork,
  kindSummary,
  kindsForChecks,
  mayGenerate,
  runCompletionText,
  runProgressText,
  runTone,
  runTotals,
  type MissingKind,
  type MissingRun,
  type RunStep,
} from '../lib/missingArtifacts';
import { IconAlert, IconCheckCircle, IconInfo, IconSparkles, IconX } from './icons';

const VISIBLE_FAILURES = 8;
const VISIBLE_IDS = 24;

const noop = () => {};

export function GenerateMissingArtifacts({
  projectId,
  checks,
  kinds: kindsProp,
  variant = 'full',
  origin = 'panel',
}: {
  projectId: string;
  /** The checks shown next to it; the kinds come from the failing ones. */
  checks?: readonly LifecycleCheck[];
  /** Or the kinds directly (e.g. one check's guidance). */
  kinds?: readonly MissingKind[];
  /** full: a panel with the per-kind preview and run details. compact: one block beside a checklist item. */
  variant?: 'full' | 'compact';
  /** Which button this is ('panel', or 'check:<key>' beside a check): a run reports only where it was started. */
  origin?: string;
}) {
  const { token, hasRole } = useAuth();
  const ctx = useOptionalProjectContext();
  const version = ctx?.contentVersion ?? 0;
  const refresh = ctx?.bumpContent ?? noop;
  const missing = kindsProp ?? kindsForChecks(checks ?? []);
  const allowed = missing.filter((k) => mayGenerate(k, hasRole));
  const run = useMissingRun(projectId);
  const otherRun = useSyncExternalStore(subscribeBulkRuns, () => activeBulkRun(projectId));
  const { plan, loading, error, retry } = useMissingPlan(projectId, allowed, version, token, allowed.length > 0);
  const [starting, setStarting] = useState(false);
  // The run this button started (now or earlier, until dismissed): once it fills every gap the checks pass and
  // offer nothing, but its summary stays until dismissed or the page is left.
  const relevantRun = run && run.origin === origin ? run : null;
  const compact = variant === 'compact';

  const start = async (kinds: readonly MissingKind[], onlyIds?: Partial<Record<MissingKind, string[]>>) => {
    setStarting(true);
    try {
      await startMissingRun({ projectId, kinds, token, onRefresh: refresh, origin, onlyIds });
    } finally {
      setStarting(false);
    }
  };
  const retryFailed = (r: MissingRun) => {
    const ids = failedItems(r);
    void start(Object.keys(ids) as MissingKind[], ids);
  };

  // Nothing missing here, or nothing this viewer may generate (the guidance already says who can), and no run to report.
  if (allowed.length === 0 && !relevantRun) return null;
  const otherBusy = otherRun !== null && !relevantRun?.running ? busyText(otherRun) : null;
  if (allowed.length === 0) {
    return (
      <section className={`gma${compact ? ' gma-compact' : ''}`} aria-label={relevantRun!.label}>
        <RunStatus run={relevantRun!} compact={compact} onDismiss={() => clearMissingRun(projectId)} onRetry={otherBusy || starting ? undefined : retryFailed} />
      </section>
    );
  }
  const running = relevantRun?.running === true;
  const blockedNow = plan ? plan.kinds.flatMap((k) => k.blocked) : [];
  const canRun = !!plan && hasWork(plan);
  // Context-aware: no eligible work, nothing to explain and no run to report - no panel.
  if (!running && !relevantRun && plan && !canRun && blockedNow.length === 0) return null;

  const label = actionLabel(allowed);
  const busyElsewhere = !running ? otherBusy : null;
  const disabled = running || starting || loading || !canRun || busyElsewhere !== null;
  const title = busyElsewhere
    ? busyElsewhere
    : running
      ? 'A run is in progress for this project.'
      : loading
        ? 'Checking what is missing…'
        : !canRun
          ? 'Nothing missing here can be generated automatically right now; see why below.'
          : `Generates only what is missing, one request at a time, through the same generators as the individual Generate buttons: ${allowed.map((k) => KIND_LABEL[k].toLowerCase()).join(', ')}. Existing artifacts are never changed or generated again, and everything new still needs review.`;

  // Beside one check a single kind is already named by the button; the per-kind lines add something only for more.
  const showKinds = !compact || allowed.length > 1;
  return (
    <section className={`gma${compact ? ' gma-compact' : ''}`} aria-label={label}>
      <div className="gma-head">
        {!compact && (
          <div className="gma-intro">
            <strong>
              <IconSparkles width={15} height={15} aria-hidden="true" /> Missing artifacts
            </strong>
            <p className="muted">Fill every gap these checks report in one go, in order (user stories before their acceptance criteria). Only what is missing is generated; nothing existing is changed.</p>
          </div>
        )}
        <div className="gma-actions">
          <button type="button" className={`btn btn-sm ${disabled ? 'btn-secondary' : 'btn-primary'}`} disabled={disabled} aria-busy={running || undefined} onClick={() => void start(allowed)} title={title}>
            {running ? <span className="btn-spinner" aria-hidden="true" /> : <IconSparkles width={14} height={14} />}
            {running ? 'Generating…' : buttonLabel(plan, allowed)}
          </button>
          {running && (
            <button type="button" className="btn btn-sm btn-ghost" onClick={() => stopMissingRun(projectId)} disabled={relevantRun?.stopRequested}>
              {relevantRun?.stopRequested ? 'Stopping…' : 'Stop'}
            </button>
          )}
        </div>
      </div>

      {loading && !running && <p className="muted gma-line">Checking what is missing…</p>}
      {error && !running && (
        <p className="gma-line gma-error" role="alert">
          <IconAlert width={13} height={13} /> {error}{' '}
          <button type="button" className="btn btn-ghost btn-sm" onClick={retry}>
            Try again
          </button>
        </p>
      )}
      {busyElsewhere && <p className="gma-line muted">{busyElsewhere}</p>}

      {plan && !running && !relevantRun && (
        <>
          {showKinds && (
            <ul className="gma-kinds">
              {plan.kinds
                .filter((k) => k.targets.length > 0 || k.afterEarlier > 0)
                .map((k) => (
                  <li key={k.kind}>{kindSummary(k)}</li>
                ))}
            </ul>
          )}
          <Blocked lines={blockedNow} />
        </>
      )}

      {relevantRun && (
        <RunStatus run={relevantRun} compact={compact} onDismiss={() => clearMissingRun(projectId)} onRetry={busyElsewhere || starting ? undefined : retryFailed} />
      )}
    </section>
  );
}

function Blocked({ lines }: { lines: string[] }) {
  if (lines.length === 0) return null;
  return (
    <div className="gma-blocked">
      <p className="gma-blocked-head">
        <IconInfo width={13} height={13} aria-hidden="true" /> Not generated automatically:
      </p>
      <ul>
        {lines.map((l) => (
          <li key={l}>{l}</li>
        ))}
      </ul>
    </div>
  );
}

function stepLine(step: RunStep): string {
  const label = KIND_LABEL[step.kind];
  if (step.state === 'failed-to-plan') return `${label}: could not check what is missing (${step.error ?? 'unknown error'}).`;
  if (step.state === 'pending') return `${label}: waiting.`;
  const n = step.items.length;
  const ok = step.items.filter((i) => i.state === 'succeeded').length;
  const failed = step.items.filter((i) => i.state === 'failed').length;
  const notRun = step.items.filter((i) => i.state === 'pending').length;
  if (step.state === 'running' && n === 0) return `${label}: checking…`;
  if (n === 0) return step.state === 'stopped' ? `${label}: not started.` : `${label}: nothing missing.`;
  const parts = [`${step.created} added (${ok} of ${n} done)`];
  if (step.alreadyFilled) parts.push(`${step.alreadyFilled} already filled`);
  if (failed) parts.push(`${failed} failed`);
  if (notRun && step.state !== 'running') parts.push(`${notRun} not started`);
  return `${label}: ${parts.join(' · ')}`;
}

/** The IDs one step processes, each with its outcome (generated, skipped, failed, waiting). */
function StepIds({ step }: { step: RunStep }) {
  const [showAll, setShowAll] = useState(false);
  if (step.items.length === 0) return null;
  const shown = showAll ? step.items : step.items.slice(0, VISIBLE_IDS);
  return (
    <ul className="gma-ids" aria-label={`${KIND_LABEL[step.kind]}: IDs processed`}>
      {shown.map((i) => {
        const what = ITEM_STATE_LABEL[i.state];
        return (
          <li key={i.id} className={`gma-id is-${i.state}`} title={i.error ? `${i.code}: ${what} (${i.error})` : `${i.code}: ${what}`}>
            {i.state === 'running' && <span className="btn-spinner" aria-hidden="true" />}
            <span className="code">{i.code}</span>
            <span className="sr-only">: {what}</span>
          </li>
        );
      })}
      {step.items.length > VISIBLE_IDS && (
        <li>
          <button type="button" className="btn btn-ghost btn-sm" onClick={() => setShowAll((v) => !v)} aria-expanded={showAll}>
            {showAll ? 'Show fewer' : `Show all ${step.items.length}`}
          </button>
        </li>
      )}
    </ul>
  );
}

function RunStatus({ run, compact, onDismiss, onRetry }: { run: MissingRun; compact: boolean; onDismiss: () => void; onRetry?: (run: MissingRun) => void }) {
  const tone = runTone(run);
  const t = runTotals(run);
  const current = run.steps.find((s) => s.state === 'running');
  const currentDone = current ? current.items.filter((i) => i.state !== 'pending' && i.state !== 'running').length : 0;
  const failures = run.steps.flatMap((s) => s.items.filter((i) => i.state === 'failed').map((i) => ({ ...i, kind: s.kind })));
  const blocked = run.steps.flatMap((s) => s.blocked);
  const stopReason = run.steps.find((s) => s.error && s.state === 'stopped')?.error;
  const [showAll, setShowAll] = useState(false);
  const shownFailures = showAll ? failures : failures.slice(0, VISIBLE_FAILURES);
  const alertTone = tone === 'error' ? 'danger' : tone;
  const retryable = !run.running ? failedCount(run) : 0;
  // A step with IDs, or (beside a check with more than one kind) every step, gets its own line.
  const steps = compact && run.steps.length === 1 ? [] : run.steps;
  const single = compact && run.steps.length === 1 ? run.steps[0] : null;

  return (
    <div className={`alert alert-${alertTone} gma-status`} role="status" aria-live="polite">
      {run.running ? <span className="btn-spinner" aria-hidden="true" /> : tone === 'success' ? <IconCheckCircle width={16} height={16} /> : <IconAlert width={16} height={16} />}
      <div className="gma-status-body">
        <strong>{run.running ? runProgressText(run) : runCompletionText(run)}</strong>
        {run.running && current && current.items.length > 0 && (
          <div
            className="progress-track"
            role="progressbar"
            aria-label={`${KIND_LABEL[current.kind]} generation progress`}
            aria-valuemin={0}
            aria-valuemax={current.items.length}
            aria-valuenow={currentDone}
          >
            <div className="progress-fill" style={{ width: `${(currentDone / current.items.length) * 100}%` }} />
          </div>
        )}
        {!run.error && steps.length > 0 && (
          <ul className="gma-steps">
            {steps.map((s) => (
              <li key={s.kind} className={`gma-step is-${s.state}`}>
                {stepLine(s)}
                <StepIds step={s} />
              </li>
            ))}
          </ul>
        )}
        {!run.error && single && <StepIds step={single} />}
        {stopReason && <p className="gma-line">{stopReason}</p>}
        {failures.length > 0 && (
          <ul className="gma-failures">
            {shownFailures.map((f) => (
              <li key={`${f.kind}|${f.id}`}>
                <span className="code">{f.code}</span> {KIND_LABEL[f.kind].toLowerCase()}: {f.error}
              </li>
            ))}
            {failures.length > VISIBLE_FAILURES && (
              <li>
                <button type="button" className="btn btn-ghost btn-sm" onClick={() => setShowAll((v) => !v)} aria-expanded={showAll}>
                  {showAll ? 'Show fewer' : `Show all ${failures.length} failures`}
                </button>
              </li>
            )}
          </ul>
        )}
        {retryable > 0 && (
          <div className="gma-retry">
            <button type="button" className="btn btn-sm btn-secondary" onClick={() => onRetry?.(run)} disabled={!onRetry} title="Requests only the items that failed again; nothing that was generated is generated again.">
              Retry failed ({retryable})
            </button>
          </div>
        )}
        <Blocked lines={blocked} />
        {!run.running && t.created > 0 && <p className="gma-line muted">{NEEDS_REVIEW_NOTE}</p>}
      </div>
      {!run.running && (
        <button type="button" className="btn btn-ghost btn-sm gma-dismiss" onClick={onDismiss} aria-label="Dismiss the run summary">
          <IconX width={13} height={13} />
        </button>
      )}
    </div>
  );
}
