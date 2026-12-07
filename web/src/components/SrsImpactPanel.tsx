import { useEffect, useId, useState } from 'react';
import { requirementSourcesApi } from '../api/requirementSources';
import type { SrsImpactRequirement, SrsIncrementalPlan, SrsIncrementalStep, SrsVersionImpact } from '../api/types';
import { useAuth } from '../auth/AuthContext';
import { apiErrorText } from '../lib/errors';
import { newRequestId } from '../lib/srsComparison';
import {
  IMPACT_CATEGORY,
  STEP_KIND_LABEL,
  categorySummary,
  changedRequirements,
  confirmationText,
  impactHeadline,
  sortedRequirements,
  stepResultText,
  stepsToRun,
  toggleStep,
  type StepRunState,
} from '../lib/srsImpact';
import { IconAlert, IconCheckCircle, IconInfo, IconLayers, IconSparkles } from './icons';
import { Dialog } from './ui/Dialog';

type Tab = 'impact' | 'generate';

/**
 * Impact and incremental generation for a compared SRS version (ADR-004 phase 4).
 *  - Impact: which existing work traces to each changed requirement - direct or indirect, with the path and the reason.
 *    Read-only; nothing is modified because it appears here.
 *  - Incremental generation: a preview of what would be created for approved new and modified requirements (only what is
 *    missing, or what a modification affects), what is left alone and why; generation runs only after confirmation, one
 *    step at a time, and creates AI Generated artifacts for the normal review. Nothing is approved automatically.
 */
export function SrsImpactPanel({ versionId, versionNumber, refreshKey }: { versionId: string; versionNumber: number; refreshKey?: string }) {
  const { token, hasRole } = useAuth();
  const canGenerate = hasRole('BusinessAnalyst') || hasRole('Administrator');
  const baseId = useId();
  const [tab, setTab] = useState<Tab>('impact');

  return (
    <section className="srs-impact" aria-label={`Impact and incremental generation for version ${versionNumber}`}>
      <div className="srs-impact-tabs" role="tablist" aria-label="Impact and generation">
        <button
          type="button"
          role="tab"
          id={`${baseId}-impact-tab`}
          aria-selected={tab === 'impact'}
          aria-controls={`${baseId}-impact`}
          className={`srs-impact-tab ${tab === 'impact' ? 'is-active' : ''}`}
          onClick={() => setTab('impact')}
        >
          <IconLayers width={15} height={15} aria-hidden="true" /> Impact analysis
        </button>
        <button
          type="button"
          role="tab"
          id={`${baseId}-generate-tab`}
          aria-selected={tab === 'generate'}
          aria-controls={`${baseId}-generate`}
          className={`srs-impact-tab ${tab === 'generate' ? 'is-active' : ''}`}
          onClick={() => setTab('generate')}
        >
          <IconSparkles width={15} height={15} aria-hidden="true" /> Incremental generation
        </button>
      </div>
      <div role="tabpanel" id={`${baseId}-impact`} aria-labelledby={`${baseId}-impact-tab`} hidden={tab !== 'impact'}>
        {tab === 'impact' && <ImpactView versionId={versionId} token={token} refreshKey={refreshKey} />}
      </div>
      <div role="tabpanel" id={`${baseId}-generate`} aria-labelledby={`${baseId}-generate-tab`} hidden={tab !== 'generate'}>
        {tab === 'generate' && <GenerationView versionId={versionId} versionNumber={versionNumber} token={token} canGenerate={canGenerate} />}
      </div>
    </section>
  );
}

function ImpactView({ versionId, token, refreshKey }: { versionId: string; token: string | null; refreshKey?: string }) {
  const [impact, setImpact] = useState<SrsVersionImpact | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [showUnchanged, setShowUnchanged] = useState(false);

  useEffect(() => {
    let cancelled = false;
    requirementSourcesApi
      .getVersionImpact(versionId, token)
      .then((result) => {
        if (cancelled) return;
        setImpact(result);
        setError(null);
      })
      .catch((err) => !cancelled && setError(apiErrorText(err, 'The impact analysis could not be loaded.')));
    return () => {
      cancelled = true;
    };
  }, [versionId, token, refreshKey]);

  if (error) {
    return (
      <div className="alert alert-danger req-alert" role="alert">
        <IconAlert width={16} height={16} />
        <span>{error}</span>
      </div>
    );
  }
  if (!impact) {
    return (
      <p className="srs-versions-loading" role="status">
        <span className="btn-spinner" aria-hidden="true" /> Tracing the downstream work…
      </p>
    );
  }

  const sorted = sortedRequirements(impact.requirements);
  const rows = showUnchanged ? sorted : changedRequirements(sorted);
  const unchangedCount = impact.summary.unchanged;

  return (
    <div className="srs-impact-body">
      <p className="srs-impact-headline">{impactHeadline(impact)}</p>
      <p className="srs-impact-meta">
        {categorySummary(impact)}
        {impact.summary.unaffectedDownstream > 0 &&
          (impact.summary.unaffectedDownstream === 1
            ? ' · 1 downstream artifact traces only to unchanged requirements and is not affected'
            : ` · ${impact.summary.unaffectedDownstream} downstream artifacts trace only to unchanged requirements and are not affected`)}
      </p>

      {impact.byGroup.length > 0 && (
        <table className="srs-impact-groups">
          <caption className="sr-only">Affected artifacts by type</caption>
          <thead>
            <tr>
              <th scope="col">Affected work</th>
              <th scope="col">Direct</th>
              <th scope="col">Indirect</th>
              <th scope="col">Approved or later</th>
            </tr>
          </thead>
          <tbody>
            {impact.byGroup.map((g) => (
              <tr key={g.group}>
                <th scope="row">{g.group}</th>
                <td>{g.direct}</td>
                <td>{g.indirect}</td>
                <td>{g.approvedOrLater}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}

      <ul className="srs-impact-list" aria-label="Requirements and the work that traces to them">
        {rows.map((r) => (
          <ImpactRow key={r.changeId} requirement={r} />
        ))}
      </ul>
      {unchangedCount > 0 && (
        <button type="button" className="btn btn-ghost btn-sm" onClick={() => setShowUnchanged((s) => !s)} aria-expanded={showUnchanged}>
          {showUnchanged ? 'Hide unchanged requirements' : `Show ${unchangedCount} unchanged requirements`}
        </button>
      )}
    </div>
  );
}

function ImpactRow({ requirement: r }: { requirement: SrsImpactRequirement }) {
  const view = IMPACT_CATEGORY[r.category];
  return (
    <li className={`srs-impact-row ${r.effective ? '' : 'is-no-effect'}`}>
      <div className="srs-impact-row-head">
        <span className={`status-pill tone-${view.tone}`}>{view.label}</span>
        <span className="srs-impact-label">{r.label}</span>
        {r.code && r.code !== r.label && <span className="srs-impact-code">{r.code}</span>}
        {r.title && <span className="srs-impact-title">{r.title}</span>}
        {!r.effective && <span className="status-pill tone-neutral">No effect</span>}
      </div>
      <p className="srs-impact-explanation">{r.explanation}</p>
      {r.affected.length > 0 && (
        <details className="srs-impact-affected">
          <summary>
            {r.affected.length} affected · {r.affected.filter((a) => a.direct).length} direct, {r.affected.filter((a) => !a.direct).length} indirect
          </summary>
          <ul>
            {r.affected.map((a) => (
              <li key={a.id} className="srs-impact-artifact">
                <div className="srs-impact-artifact-head">
                  <span className="srs-impact-code">{a.code}</span>
                  <span className="srs-impact-group">{a.group}</span>
                  <span className={`status-pill ${a.direct ? 'tone-warning' : 'tone-info'}`}>{a.direct ? 'Direct' : `Indirect · ${a.hops} links`}</span>
                  <span className="srs-impact-status">{a.status}</span>
                  {a.openNotice && <span className="status-pill tone-neutral" title="An open impact notice already flags it for review.">Flagged</span>}
                </div>
                <div className="srs-impact-path">{a.path}</div>
                <div className="srs-impact-reason">{a.reason}</div>
              </li>
            ))}
          </ul>
        </details>
      )}
    </li>
  );
}

function GenerationView({ versionId, versionNumber, token, canGenerate }: { versionId: string; versionNumber: number; token: string | null; canGenerate: boolean }) {
  const [plan, setPlan] = useState<SrsIncrementalPlan | null>(null);
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [confirming, setConfirming] = useState<SrsIncrementalStep[] | null>(null);
  const [run, setRun] = useState<Map<string, StepRunState> | null>(null);
  const [running, setRunning] = useState(false);
  const [ranSteps, setRanSteps] = useState<SrsIncrementalStep[]>([]);

  const preview = async () => {
    setLoading(true);
    setError(null);
    try {
      const result = await requirementSourcesApi.previewIncrementalGeneration(versionId, token);
      setPlan(result);
      setSelected(new Set(result.steps.map((s) => s.key)));
    } catch (err) {
      setError(apiErrorText(err, 'The generation plan could not be loaded.'));
    } finally {
      setLoading(false);
    }
  };

  const execute = async (steps: SrsIncrementalStep[]) => {
    setConfirming(null);
    setRunning(true);
    setRanSteps(steps);
    const states = new Map<string, StepRunState>(steps.map((s) => [s.key, { status: 'pending' }]));
    setRun(new Map(states));
    let latest: SrsIncrementalPlan | null = null;
    for (const step of steps) {
      states.set(step.key, { status: 'running' });
      setRun(new Map(states));
      try {
        const result = await requirementSourcesApi.runIncrementalGenerationStep(
          versionId,
          { stepKey: step.key, stepToken: step.token, requestId: newRequestId() },
          token,
        );
        latest = result.plan;
        states.set(step.key, result.outcome === 'alreadyDone'
          ? { status: 'skipped', message: result.message }
          : { status: 'done', created: result.createdCodes });
        setRun(new Map(states));
      } catch (err) {
        states.set(step.key, { status: 'failed', message: apiErrorText(err, 'This step failed. Nothing more was generated.') });
        setRun(new Map(states));
        break;
      }
    }
    setRunning(false);
    if (latest) {
      setPlan(latest);
      setSelected(new Set(latest.steps.map((s) => s.key)));
    }
  };

  const toRun = plan ? stepsToRun(plan, selected) : [];
  const failed = run ? [...run.values()].some((s) => s.status === 'failed') : false;

  return (
    <div className="srs-impact-body">
      <p className="srs-impact-headline">
        Generates only for new and modified requirements of version {versionNumber} that a reviewer has approved, and only what is
        missing. Existing artifacts are never regenerated or changed. You see the plan first; nothing runs until you confirm it.
      </p>

      {!plan && (
        <button type="button" className="btn btn-secondary btn-sm" onClick={preview} disabled={loading}>
          {loading ? 'Preparing the preview…' : 'Preview what would be generated'}
        </button>
      )}

      {error && (
        <div className="alert alert-danger req-alert" role="alert">
          <IconAlert width={16} height={16} />
          <span>{error}</span>
        </div>
      )}

      {run && (
        <div className={`alert ${failed ? 'alert-danger' : 'alert-success'} req-alert`} role={failed ? 'alert' : 'status'}>
          {failed ? <IconAlert width={16} height={16} /> : <IconCheckCircle width={16} height={16} />}
          <div>
            <p>
              {running
                ? 'Generating…'
                : failed
                  ? 'A step failed and the remaining steps were not run. What was created is kept and is never generated again; preview again to retry what is still missing.'
                  : 'Generation finished. Everything created is AI Generated and waits for review; nothing was approved.'}
            </p>
            <ol className="srs-gen-run">
              {ranSteps.map((s) => (
                <li key={s.key}>
                  <strong>{s.description}</strong> — {stepResultText(run.get(s.key) ?? { status: 'pending' })}
                </li>
              ))}
            </ol>
          </div>
        </div>
      )}

      {plan && (
        <>
          <p className="srs-impact-meta">
            {plan.eligible.length === 0
              ? 'No requirement of this version is ready for generation yet.'
              : `${plan.eligible.length} approved ${plan.eligible.length === 1 ? 'requirement is' : 'requirements are'} eligible: ${plan.eligible.map((e) => e.code).join(', ')}.`}{' '}
            {plan.notForGeneration > 0 && `${plan.notForGeneration} removed or unchanged requirements are never generated for.`}
          </p>

          {plan.steps.length === 0 ? (
            <p className="srs-gen-empty">
              <IconInfo width={15} height={15} aria-hidden="true" /> Nothing to generate: every eligible requirement already has its downstream work.
            </p>
          ) : (
            <fieldset className="srs-gen-steps" disabled={running}>
              <legend>What would be created ({plan.resultStatus})</legend>
              {plan.steps.map((step) => (
                <label key={step.key} className="srs-gen-step">
                  <input
                    type="checkbox"
                    checked={selected.has(step.key)}
                    onChange={() => setSelected(toggleStep(plan, selected, step.key))}
                    disabled={!canGenerate}
                  />
                  <span>
                    <span className="srs-gen-step-title">
                      <span className="status-pill tone-info">{STEP_KIND_LABEL[step.kind]}</span> {step.description}
                      <span className={`status-pill tone-${step.requirementCategory === 'new' ? 'info' : 'warning'}`}>
                        {step.requirementCategory === 'new' ? 'New requirement' : 'Modified requirement'}
                      </span>
                    </span>
                    <span className="srs-gen-step-reason">{step.reason}</span>
                  </span>
                </label>
              ))}
            </fieldset>
          )}

          {plan.excluded.length > 0 && (
            <details className="srs-impact-affected">
              <summary>Not generated for ({plan.excluded.length})</summary>
              <ul>
                {plan.excluded.map((x) => (
                  <li key={x.changeId} className="srs-impact-artifact">
                    <div className="srs-impact-artifact-head">
                      <span className="srs-impact-code">{x.code ?? x.label}</span>
                      {x.code && x.code !== x.label && <span className="srs-impact-group">{x.label}</span>}
                    </div>
                    <div className="srs-impact-reason">{x.reason}</div>
                  </li>
                ))}
              </ul>
            </details>
          )}

          {plan.leftUnchanged.length > 0 && (
            <details className="srs-impact-affected">
              <summary>Existing work left unchanged ({plan.leftUnchanged.length})</summary>
              <ul>
                {plan.leftUnchanged.map((u) => (
                  <li key={`${u.artifactId}-${u.requirementCode}`} className="srs-impact-artifact">
                    <div className="srs-impact-artifact-head">
                      <span className="srs-impact-code">{u.code}</span>
                      <span className="srs-impact-status">{u.status}</span>
                    </div>
                    <div className="srs-impact-path">{u.path}</div>
                    <div className="srs-impact-reason">{u.reason}</div>
                  </li>
                ))}
              </ul>
            </details>
          )}

          <ul className="srs-gen-notes">
            {plan.notes.map((n) => (
              <li key={n}>{n}</li>
            ))}
          </ul>

          <div className="srs-gen-actions">
            <button type="button" className="btn btn-secondary btn-sm" onClick={preview} disabled={loading || running}>
              {loading ? 'Refreshing…' : 'Preview again'}
            </button>
            {canGenerate && plan.steps.length > 0 && (
              <button type="button" className="btn btn-primary btn-sm" disabled={toRun.length === 0 || running} onClick={() => setConfirming(toRun)}>
                {running ? 'Generating…' : `Generate selected (${toRun.length})`}
              </button>
            )}
            {!canGenerate && <span className="srs-impact-meta">Only a Business Analyst or Administrator can run generation.</span>}
          </div>
        </>
      )}

      {confirming && plan && (
        <Dialog
          title="Generate the selected artifacts?"
          onClose={() => setConfirming(null)}
          footer={
            <>
              <button type="button" className="btn btn-secondary" onClick={() => setConfirming(null)}>
                Cancel
              </button>
              <button type="button" className="btn btn-primary" onClick={() => execute(confirming)} data-autofocus>
                Generate
              </button>
            </>
          }
        >
          <p className="dialog-text">{confirmationText(confirming, plan.resultStatus)}</p>
          <ol className="srs-gen-run">
            {confirming.map((s) => (
              <li key={s.key}>{s.description}</li>
            ))}
          </ol>
        </Dialog>
      )}
    </div>
  );
}
