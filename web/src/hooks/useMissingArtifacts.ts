// "Generate Missing Artifacts": the shared state behind every such button. One run per project, kept outside
// React so every panel showing it (stage gaps, a check's "how to meet this", the lifecycle panel) shows the same
// progress, and a run keeps going when the user moves to another page. Requests go one at a time to the same
// endpoints as the individual Generate buttons; see lib/missingArtifacts for what is planned and why.
import { useCallback, useEffect, useState, useSyncExternalStore } from 'react';
import { artifactsApi } from '../api/artifacts';
import { requirementSourcesApi } from '../api/requirementSources';
import { traceabilityApi } from '../api/traceability';
import { ARTIFACT_TYPE_VALUES, isInactiveStatus } from '../api/types';
import { apiErrorText } from '../lib/errors';
import { activeBulkRun, busyText, claimBulkRun } from '../lib/generationGate';
import {
  SOURCE_KIND_TYPE,
  limitTargets,
  newRun,
  planKind,
  planMissing,
  type MissingInputs,
  type MissingKind,
  type MissingPlan,
  type MissingRun,
  type RunItem,
  type RunStep,
} from '../lib/missingArtifacts';
import { countLinked } from '../lib/regenerateConfirm';

type Listener = () => void;

const runs = new Map<string, MissingRun>();
const runListeners = new Set<Listener>();
const generatedListeners = new Map<string, Set<Listener>>();

const emitRuns = () => runListeners.forEach((l) => l());

function setRun(run: MissingRun) {
  runs.set(run.projectId, run);
  emitRuns();
}

/** Called after each kind a run generates, so pages showing the project's artifacts re-read them. */
export function onArtifactsGenerated(projectId: string, listener: Listener): () => void {
  const set = generatedListeners.get(projectId) ?? new Set<Listener>();
  set.add(listener);
  generatedListeners.set(projectId, set);
  return () => {
    set.delete(listener);
  };
}

const emitGenerated = (projectId: string) => generatedListeners.get(projectId)?.forEach((l) => l());

/** The project's current or last run (in this tab), or null. */
export function useMissingRun(projectId: string): MissingRun | null {
  return useSyncExternalStore(
    (l) => {
      runListeners.add(l);
      return () => runListeners.delete(l);
    },
    () => runs.get(projectId) ?? null,
  );
}

/** The label of the "Generate Missing …" run in progress on this project (any button, any kinds), or null. */
export function activeMissingRunLabel(projectId: string): string | null {
  const run = runs.get(projectId);
  return run?.running ? run.label : null;
}

export function clearMissingRun(projectId: string) {
  const run = runs.get(projectId);
  if (run && !run.running) {
    runs.delete(projectId);
    emitRuns();
  }
}

export function stopMissingRun(projectId: string) {
  const run = runs.get(projectId);
  if (run?.running && !run.stopRequested) setRun({ ...run, stopRequested: true });
}

// ---- Project data, shared by every panel on screen ---------------------------------------------------------

const inputCache = new Map<string, Promise<MissingInputs>>();

async function readInputs(projectId: string, token: string | null): Promise<MissingInputs> {
  const [artifacts, sources, matrix, gaps] = await Promise.all([
    artifactsApi.listForProject(projectId, token),
    requirementSourcesApi.listForProject(projectId, token),
    // Without the links nothing link-dependent is planned (the planners skip it as "could not be read").
    traceabilityApi.getMatrix(projectId, token).catch(() => null),
    traceabilityApi.getGaps(projectId, token).catch(() => null),
  ]);
  return { artifacts, sources, matrix, gaps };
}

/** The project data for one content version: read once however many panels ask. */
function cachedInputs(projectId: string, version: number, token: string | null): Promise<MissingInputs> {
  const key = `${projectId}|${version}|${token ?? ''}`;
  let p = inputCache.get(key);
  if (!p) {
    // Only the latest version of a project is worth keeping.
    for (const k of inputCache.keys()) if (k.startsWith(`${projectId}|`)) inputCache.delete(k);
    p = readInputs(projectId, token);
    p.catch(() => inputCache.delete(key));
    inputCache.set(key, p);
  }
  return p;
}

/**
 * The preview for `kinds` on this project: read when `enabled` (some kind is missing and the viewer may generate
 * it) and again whenever the project's content version changes (after any generation, approval or edit).
 */
export function useMissingPlan(projectId: string, kinds: readonly MissingKind[], version: number, token: string | null, enabled: boolean) {
  const [state, setState] = useState<{ key: string; plan: MissingPlan | null; error: string | null }>({ key: '', plan: null, error: null });
  const [attempt, setAttempt] = useState(0);
  const kindsKey = kinds.join(',');
  const key = `${projectId}|${version}|${kindsKey}|${attempt}`;
  useEffect(() => {
    if (!enabled || kinds.length === 0) return;
    let live = true;
    cachedInputs(projectId, version, token).then(
      (inputs) => live && setState({ key, plan: planMissing(kinds, inputs), error: null }),
      (err) => live && setState({ key, plan: null, error: apiErrorText(err, 'Could not read what is missing. Please try again.') }),
    );
    return () => {
      live = false;
    };
    // kindsKey stands for kinds (a fresh array each render); key is derived from the listed values.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [projectId, version, kindsKey, token, enabled, attempt]);
  const current = state.key === key;
  return {
    plan: current ? state.plan : null,
    error: current ? state.error : null,
    loading: enabled && kinds.length > 0 && !current,
    retry: useCallback(() => setAttempt((a) => a + 1), []),
  };
}

// ---- The run ---------------------------------------------------------------------------------------------

/** Stop after this many failures in a row (e.g. the AI provider is down): the rest would fail the same way. */
const MAX_CONSECUTIVE_FAILURES = 3;

const createdCount = (result: unknown) => (Array.isArray(result) ? result.length : result ? 1 : 0);

/**
 * One request for one planned item. Returns how many artifacts it added, or 'filled' when the gap was filled by
 * the time its turn came (re-checked here for kinds the server doesn't re-check itself).
 */
async function generateOne(projectId: string, kind: MissingKind, id: string, token: string | null): Promise<number | 'filled'> {
  switch (kind) {
    case 'stories': {
      const result = await artifactsApi.generateUserStoriesForRequirement(id, token);
      return createdCount(result) || 'filled'; // The server returns nothing when the FR already has a story.
    }
    case 'criteria': {
      const result = await artifactsApi.generateAcceptanceCriteria(id, token, { onlyIfMissing: true });
      return createdCount(result) || 'filled';
    }
    case 'tests': {
      if (countLinked(await artifactsApi.getRelationships(id, token), ARTIFACT_TYPE_VALUES.TestCase) > 0) return 'filled';
      return createdCount(await artifactsApi.generateTestCases(id, token));
    }
    default: {
      const type = SOURCE_KIND_TYPE[kind]!;
      const existing = await artifactsApi.listForProject(projectId, token, { type, requirementSourceId: id });
      if (existing.some((a) => a.artifactType === type && !isInactiveStatus(a.status))) return 'filled';
      const result =
        kind === 'solutionDesign'
          ? await requirementSourcesApi.generateDesign(id, token)
          : kind === 'dataEntities'
            ? await requirementSourcesApi.generateDataEntities(id, token)
            : kind === 'apiSpecs'
              ? await requirementSourcesApi.generateApiSpecs(id, token)
              : await requirementSourcesApi.generateTasks(id, token);
      return createdCount(result);
    }
  }
}

export interface StartOptions {
  projectId: string;
  kinds: readonly MissingKind[];
  token: string | null;
  /** Re-reads the lifecycle checks and counts (ProjectContext.bumpContent). */
  onRefresh: () => void;
  /** The button starting it ('panel' or 'check:<key>'); that button shows its progress. */
  origin?: string;
  /** Retry: request only these items (they are still re-planned and re-checked, so a filled one is skipped). */
  onlyIds?: Partial<Record<MissingKind, string[]>>;
}

/**
 * Generates every missing artifact of `kinds` that can be generated now, kind by kind in KIND_ORDER. Each kind is
 * planned from freshly read data when its turn comes, so criteria see the stories generated just before them.
 * Returns false when the run could not start (another bulk run holds the project).
 */
export async function startMissingRun({ projectId, kinds, token, onRefresh, origin, onlyIds }: StartOptions): Promise<boolean> {
  if (runs.get(projectId)?.running) return false;
  let run = newRun(projectId, kinds, Date.now(), { origin, onlyIds });
  const release = claimBulkRun(projectId, run.label);
  if (!release) {
    setRun({ ...run, running: false, error: busyText(activeBulkRun(projectId) ?? 'Another generation run') });
    return false;
  }
  setRun(run);

  // Every change starts from the stored run, which also carries Stop (stopMissingRun may be called at any time).
  const update = (patch: (r: MissingRun) => MissingRun) => {
    run = patch(runs.get(projectId) ?? run);
    setRun(run);
  };
  const stopRequested = () => runs.get(projectId)?.stopRequested === true;
  const patchStep = (kind: MissingKind, p: Partial<RunStep>) =>
    update((r) => ({ ...r, steps: r.steps.map((s) => (s.kind === kind ? { ...s, ...p } : s)) }));
  const patchItem = (kind: MissingKind, id: string, p: Partial<RunItem>) =>
    update((r) => ({ ...r, steps: r.steps.map((s) => (s.kind === kind ? { ...s, items: s.items.map((i) => (i.id === id ? { ...i, ...p } : i)) } : s)) }));

  let consecutiveFailures = 0;
  let abortReason: string | null = null;
  try {
    for (const { kind } of run.steps) {
      if (stopRequested() || abortReason) {
        patchStep(kind, { state: 'stopped', error: abortReason ?? undefined });
        continue;
      }
      patchStep(kind, { state: 'running' });
      let inputs: MissingInputs;
      try {
        inputs = await readInputs(projectId, token);
      } catch (err) {
        patchStep(kind, { state: 'failed-to-plan', error: apiErrorText(err, 'Could not read what is missing.') });
        continue;
      }
      const plan = limitTargets(planKind(kind, inputs), onlyIds ? (onlyIds[kind] ?? []) : undefined);
      // A retry reports only the items it retries; the why-not lines were shown by the run before.
      patchStep(kind, { items: plan.targets.map((t) => ({ id: t.id, code: t.code, state: 'pending' })), blocked: onlyIds ? [] : plan.blocked });

      let created = 0;
      let filled = 0;
      let stopped = false;
      for (const target of plan.targets) {
        if (stopRequested() || abortReason) {
          stopped = true;
          break;
        }
        patchItem(kind, target.id, { state: 'running' });
        try {
          const outcome = await generateOne(projectId, kind, target.id, token);
          consecutiveFailures = 0;
          if (outcome === 'filled') {
            filled++;
            patchItem(kind, target.id, { state: 'skipped' });
          } else {
            created += outcome;
            patchItem(kind, target.id, { state: 'succeeded' });
          }
          patchStep(kind, { created, alreadyFilled: filled });
        } catch (err) {
          const message = apiErrorText(err, 'Generation failed.');
          patchItem(kind, target.id, { state: 'failed', error: message });
          if (++consecutiveFailures >= MAX_CONSECUTIVE_FAILURES) abortReason = `Stopped after ${MAX_CONSECUTIVE_FAILURES} failures in a row. Last error: ${message}`;
        }
      }
      patchStep(kind, { state: stopped ? 'stopped' : 'done', created, alreadyFilled: filled, error: stopped && abortReason ? abortReason : undefined });
      if (created > 0) {
        emitGenerated(projectId);
        onRefresh();
      }
    }
  } finally {
    update((r) => ({ ...r, running: false }));
    release();
    onRefresh();
  }
  return true;
}
