// "Generate Missing Artifacts": which artifacts the failing lifecycle checks say are missing, which of them can be
// generated now through the existing generators, and which can't yet (and why). Pure planning and wording; the
// run itself (hooks/useMissingArtifacts) calls the same endpoints as the individual buttons:
//   - user stories       POST /api/artifacts/{frId}/generate-user-stories          (server: only if the FR has none)
//   - acceptance criteria POST /api/artifacts/{storyId}/generate-acceptance-criteria?onlyIfMissing=true
//   - test cases         POST /api/artifacts/{reqId}/generate-test-cases          (planned only for requirements with none)
//   - solution design, data entities, API specs, implementation tasks
//                        POST /api/requirement-sources/{id}/generate-…            (planned only for a source with none of that kind)
// The source-level generators plan for the whole source, so running one again where some exist could repeat them;
// such gaps are explained, never generated here. Nothing is approved or changed: everything new arrives for review.
import { ARTIFACT_TYPE_VALUES, isInactiveStatus } from '../api/types.ts';
import type { ArtifactSummary, CheckGuidance, LifecycleCheck, RequirementSource, TraceabilityGaps, TraceabilityRow } from '../api/types.ts';
import { planBulkCriteria } from './bulkAcceptanceCriteria.ts';
import { planBulkTestGeneration } from './bulkTestGeneration.ts';
import { isWorkingSource } from './srsVersions.ts';

export type MissingKind = 'stories' | 'criteria' | 'solutionDesign' | 'dataEntities' | 'apiSpecs' | 'tasks' | 'tests';

/** Generation order: each kind may build on the ones before it (criteria on stories, tasks on the design). */
export const KIND_ORDER: readonly MissingKind[] = ['stories', 'criteria', 'solutionDesign', 'dataEntities', 'apiSpecs', 'tasks', 'tests'];

const T = ARTIFACT_TYPE_VALUES;

/** The artifact type each source-level kind creates. */
export const SOURCE_KIND_TYPE: Partial<Record<MissingKind, number>> = {
  solutionDesign: T.DesignArtifact,
  dataEntities: T.DataEntity,
  apiSpecs: T.ApiSpecification,
  tasks: T.ImplementationTask,
};

export const isSourceKind = (kind: MissingKind) => SOURCE_KIND_TYPE[kind] !== undefined;

// Which failing check (by guidance key) and blocker reason a kind can fill. Keys and reasons are the backend's
// (ExitCheckKeys / BlockerReasons); a check or reason not listed here is not about a generatable artifact
// (approvals, results, sign-offs, …) and adds nothing.
const CHECK_KINDS: Record<string, Record<string, MissingKind[]>> = {
  'analysis.stories-approved': { 'none-yet': ['stories'] },
  'analysis.criteria-approved': { 'none-yet': ['criteria'] },
  'analysis.chain': { 'no-story': ['stories', 'criteria'], 'no-criteria': ['criteria'] },
  'design.solution-approved': { 'none-yet': ['solutionDesign'] },
  'design.developer-review': { 'none-yet': ['solutionDesign'] },
  'design.api-approved': { 'none-yet': ['apiSpecs'] },
  'design.db-approved': { 'none-yet': ['dataEntities'] },
  'approved.tasks-approved': { 'none-yet': ['tasks'] },
  'approved.fr-has-task': { 'no-task': ['tasks'] },
  'impl.tasks-completed': { 'none-yet': ['tasks'] },
  'impl.frs-implemented': { 'no-task': ['tasks'] },
  'testing.tests-approved': { 'none-yet': ['tests'] },
  'testing.fr-has-approved-test': { 'no-test': ['tests'] },
  'testing.tests-passed': { 'none-yet': ['tests'] },
  'testing.frs-verified': { 'no-task': ['tasks'], 'no-test': ['tests'] },
  // "Traced end to end" = a story, acceptance criteria, a solution design in the FR's source, a task and a test case.
  'testing.fully-traced': { 'trace-gaps': ['stories', 'criteria', 'solutionDesign', 'tasks', 'tests'] },
};

/** The check keys and blocker reasons this maps, for the guard test against the backend catalog. */
export const MAPPED_CHECKS: Readonly<Record<string, Readonly<Record<string, readonly MissingKind[]>>>> = CHECK_KINDS;

const ordered = (kinds: Iterable<MissingKind>): MissingKind[] => {
  const set = new Set(kinds);
  return KIND_ORDER.filter((k) => set.has(k));
};

/** The kinds one check's guidance says are missing, in generation order. */
export function kindsForGuidance(guidance: CheckGuidance | null | undefined): MissingKind[] {
  if (!guidance || !Array.isArray(guidance.blockers)) return [];
  const byReason = CHECK_KINDS[guidance.key];
  if (!byReason) return [];
  return ordered(guidance.blockers.flatMap((b) => byReason[b.reason] ?? []));
}

/** The kinds a set of checks says are missing (failing checks only), in generation order. */
export function kindsForChecks(checks: readonly LifecycleCheck[]): MissingKind[] {
  return ordered(checks.filter((c) => !c.passed).flatMap((c) => kindsForGuidance(c.guidance)));
}

const WRITERS = ['Administrator', 'BusinessAnalyst'];
const TEST_WRITERS = ['Administrator', 'BusinessAnalyst', 'QA'];

/** The roles the kind's endpoint allows (ArtifactsController / DesignController [Authorize] attributes). */
export const kindRoles = (kind: MissingKind) => (kind === 'tests' ? TEST_WRITERS : WRITERS);

export const mayGenerate = (kind: MissingKind, hasRole: (role: string) => boolean) => kindRoles(kind).some(hasRole);

export interface MissingInputs {
  /** Every artifact of the project (all sources). */
  artifacts: ArtifactSummary[];
  sources: RequirementSource[];
  /** FR -> story/criteria/design/task/test links; null when it could not be read. */
  matrix: TraceabilityRow[] | null;
  gaps: TraceabilityGaps | null;
}

/** One request a run makes: an artifact (FR, story, requirement) or a requirement source. */
export interface PlanTarget {
  id: string;
  code: string;
}

export interface KindPlan {
  kind: MissingKind;
  /** The requests to make now, in order. */
  targets: PlanTarget[];
  /** How many missing artifacts the requests fill (requirements, or sources for design and tasks). */
  missing: number;
  /** Requirements that become eligible once an earlier kind in the same run has been generated (criteria after stories). */
  afterEarlier: number;
  /** Things that are missing but are not generated, each with why and what to do instead. */
  blocked: string[];
  /** Requirements or sources that already have this kind (left alone). */
  alreadyHave: number;
}

const plural = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`;

const codeList = (codes: string[], max = 6) =>
  codes.length <= max ? codes.join(', ') : `${codes.slice(0, max).join(', ')} and ${codes.length - max} more`;

const byCode = (a: { code: string }, b: { code: string }) => a.code.localeCompare(b.code, undefined, { numeric: true });

function sourceName(source: RequirementSource | undefined): string {
  if (!source) return 'an unknown source';
  const name = (source.originalFileName ?? source.rawText ?? '').trim().replace(/\s+/g, ' ');
  return name.length > 40 ? `${name.slice(0, 40)}…` : name || 'an untitled source';
}

function activeFrs(inputs: MissingInputs): ArtifactSummary[] {
  return inputs.artifacts.filter((a) => a.artifactType === T.FunctionalRequirement && !isInactiveStatus(a.status)).sort(byCode);
}

/** Why an FR's source can't be generated from: none, or a later SRS version (the server refuses both). */
function sourceProblem(fr: ArtifactSummary, sources: Map<string, RequirementSource>): 'none' | 'later' | null {
  if (!fr.requirementSourceId) return 'none';
  const source = sources.get(fr.requirementSourceId);
  if (source && !isWorkingSource(source)) return 'later';
  return null;
}

function planStories(inputs: MissingInputs): KindPlan {
  const plan: KindPlan = { kind: 'stories', targets: [], missing: 0, afterEarlier: 0, blocked: [], alreadyHave: 0 };
  const rows = inputs.matrix ? new Map(inputs.matrix.map((r) => [r.functionalRequirementId, r])) : null;
  const stories = new Map(inputs.artifacts.filter((a) => a.artifactType === T.UserStory).map((a) => [a.id, a]));
  const sources = new Map(inputs.sources.map((s) => [s.id, s]));
  const unknown: string[] = [];
  const noSource: string[] = [];
  const later: string[] = [];
  for (const fr of activeFrs(inputs)) {
    const row = rows?.get(fr.id);
    if (!row) {
      unknown.push(fr.code);
      continue;
    }
    // Same rule as the server's "has a story": one that is not rejected or retired.
    if (row.userStories.some((s) => { const st = stories.get(s.id); return !!st && !isInactiveStatus(st.status); })) {
      plan.alreadyHave++;
      continue;
    }
    const problem = sourceProblem(fr, sources);
    if (problem === 'none') noSource.push(fr.code);
    else if (problem === 'later') later.push(fr.code);
    else plan.targets.push({ id: fr.id, code: fr.code });
  }
  plan.missing = plan.targets.length;
  if (noSource.length) plan.blocked.push(`${codeList(noSource)} ${noSource.length === 1 ? 'has' : 'have'} no requirement source, so no user story can be traced to a document.`);
  if (later.length) plan.blocked.push(`${codeList(later)} ${later.length === 1 ? 'comes' : 'come'} from a later SRS version; generate for ${later.length === 1 ? 'it' : 'them'} through that version's change review.`);
  if (unknown.length) plan.blocked.push(`${plural(unknown.length, 'requirement was', 'requirements were')} skipped because ${unknown.length === 1 ? 'its' : 'their'} existing links could not be read.`);
  return plan;
}

function planCriteria(inputs: MissingInputs, storiesPlan: KindPlan | null): KindPlan {
  const bulk = planBulkCriteria(inputs.artifacts.filter((a) => a.artifactType === T.FunctionalRequirement), inputs.artifacts, inputs.matrix);
  const plan: KindPlan = {
    kind: 'criteria',
    targets: bulk.stories.map((s) => ({ id: s.id, code: s.code })),
    missing: bulk.missing.length,
    afterEarlier: 0,
    blocked: [],
    alreadyHave: bulk.coveredByStoryCriteria + bulk.coveredBySourceCriteria,
  };
  // Requirements with no user story get criteria through the stories this run generates first, if it does.
  const comingStories = new Set(storiesPlan?.targets.map((t) => t.id) ?? []);
  const later = bulk.needsStory.filter((fr) => comingStories.has(fr.id));
  const stuck = bulk.needsStory.filter((fr) => !comingStories.has(fr.id));
  plan.afterEarlier = later.length;
  if (stuck.length) {
    plan.blocked.push(
      `${codeList(stuck.map((r) => r.code))} ${stuck.length === 1 ? 'has' : 'have'} no user story yet, so no acceptance criteria can be generated for ${stuck.length === 1 ? 'it' : 'them'}. Generate user stories first.`,
    );
  }
  if (bulk.unknown) plan.blocked.push(`${plural(bulk.unknown, 'requirement was', 'requirements were')} skipped because existing acceptance-criteria links could not be read.`);
  return plan;
}

function planTests(inputs: MissingInputs): KindPlan {
  const bulk = planBulkTestGeneration(inputs.artifacts, inputs.matrix, inputs.gaps);
  const plan: KindPlan = {
    kind: 'tests',
    targets: bulk.eligible.map((r) => ({ id: r.id, code: r.code })),
    missing: bulk.eligible.length,
    afterEarlier: 0,
    blocked: [],
    alreadyHave: bulk.alreadyCovered,
  };
  if (bulk.unknown) plan.blocked.push(`${plural(bulk.unknown, 'requirement was', 'requirements were')} skipped because existing test links could not be read.`);
  return plan;
}

const SOURCE_NOUN: Partial<Record<MissingKind, [string, string, string]>> = {
  // [what, plural, where it is generated by hand]
  solutionDesign: ['a solution design', 'solution designs', 'Design › Generate solution design'],
  dataEntities: ['data entities', 'data entities', 'Design › Generate data entities'],
  apiSpecs: ['API specifications', 'API specifications', 'Design › Generate API specs'],
  tasks: ['implementation tasks', 'implementation tasks', 'Development › Generate tasks'],
};

function planSourceKind(kind: MissingKind, inputs: MissingInputs): KindPlan {
  const type = SOURCE_KIND_TYPE[kind]!;
  const plan: KindPlan = { kind, targets: [], missing: 0, afterEarlier: 0, blocked: [], alreadyHave: 0 };
  const frsBySource = new Map<string, ArtifactSummary[]>();
  for (const fr of activeFrs(inputs)) {
    if (!fr.requirementSourceId) continue;
    frsBySource.set(fr.requirementSourceId, [...(frsBySource.get(fr.requirementSourceId) ?? []), fr]);
  }
  const existing = new Set(
    inputs.artifacts.filter((a) => a.artifactType === type && !isInactiveStatus(a.status) && a.requirementSourceId).map((a) => a.requirementSourceId!),
  );
  const rows = inputs.matrix ? new Map(inputs.matrix.map((r) => [r.functionalRequirementId, r])) : null;
  const sources = new Map(inputs.sources.map((s) => [s.id, s]));
  const [, , where] = SOURCE_NOUN[kind]!;
  const later: string[] = [];

  // Only sources that have requirements to build on; in the order the sources are listed.
  const ids = [...frsBySource.keys()].sort((a, b) => {
    const ia = inputs.sources.findIndex((s) => s.id === a);
    const ib = inputs.sources.findIndex((s) => s.id === b);
    return (ia < 0 ? Number.MAX_SAFE_INTEGER : ia) - (ib < 0 ? Number.MAX_SAFE_INTEGER : ib);
  });
  for (const sourceId of ids) {
    const source = sources.get(sourceId);
    if (source && !isWorkingSource(source)) {
      later.push(sourceName(source));
      continue;
    }
    if (!existing.has(sourceId)) {
      plan.targets.push({ id: sourceId, code: sourceName(source) });
      continue;
    }
    plan.alreadyHave++;
    // Tasks are traced per requirement: say which requirements a source that already has tasks leaves uncovered.
    if (kind === 'tasks' && rows) {
      const uncovered = frsBySource.get(sourceId)!.filter((fr) => {
        const row = rows.get(fr.id);
        return row && row.implementationTasks.length === 0;
      });
      if (uncovered.length) {
        plan.blocked.push(
          `${codeList(uncovered.map((f) => f.code))} in “${sourceName(source)}” ${uncovered.length === 1 ? 'has' : 'have'} no implementation task, but that source already has tasks. ` +
            `Generating tasks again plans the whole source and could repeat existing ones, so it isn't done automatically: use ${where} (it asks before generating again).`,
        );
      }
    }
  }
  plan.missing = plan.targets.length;
  if (later.length) plan.blocked.push(`${codeList(later, 3)} ${later.length === 1 ? 'is a later SRS version' : 'are later SRS versions'}: changes are generated through the version's change review.`);
  return plan;
}

export interface MissingPlan {
  kinds: KindPlan[];
}

/**
 * What a run over `kinds` would generate now. Criteria count the user stories the same run generates first
 * (afterEarlier); each kind is re-planned from fresh data when its turn comes, so this is the preview.
 */
export function planMissing(kinds: readonly MissingKind[], inputs: MissingInputs): MissingPlan {
  const wanted = ordered(kinds);
  const out: KindPlan[] = [];
  let stories: KindPlan | null = null;
  for (const kind of wanted) {
    let plan: KindPlan;
    if (kind === 'stories') plan = stories = planStories(inputs);
    else if (kind === 'criteria') plan = planCriteria(inputs, stories);
    else if (kind === 'tests') plan = planTests(inputs);
    else plan = planSourceKind(kind, inputs);
    out.push(plan);
  }
  return { kinds: out };
}

/** Plans one kind from fresh data during a run (earlier kinds have already been generated, so nothing is "after"). */
export function planKind(kind: MissingKind, inputs: MissingInputs): KindPlan {
  return planMissing([kind], inputs).kinds[0];
}

/** Requests the run makes now (criteria for stories generated in the same run are extra, counted separately). */
export const requestCount = (plan: MissingPlan) => plan.kinds.reduce((n, k) => n + k.targets.length, 0);

/** Anything at all the button can do: a request now, or criteria after stories. */
export const hasWork = (plan: MissingPlan) => plan.kinds.some((k) => k.targets.length > 0 || k.afterEarlier > 0);

export const KIND_LABEL: Record<MissingKind, string> = {
  stories: 'User stories',
  criteria: 'Acceptance criteria',
  solutionDesign: 'Solution design',
  dataEntities: 'Data entities',
  apiSpecs: 'API specifications',
  tasks: 'Implementation tasks',
  tests: 'Test cases',
};

/** One line per kind for the preview, e.g. "User stories for 25 functional requirements". */
export function kindSummary(k: KindPlan): string {
  switch (k.kind) {
    case 'stories':
      return k.missing ? `User stories for ${plural(k.missing, 'functional requirement', 'functional requirements')}` : 'User stories: none missing';
    case 'criteria': {
      const now = k.missing ? `Acceptance criteria for ${plural(k.missing, 'functional requirement', 'functional requirements')} (${plural(k.targets.length, 'user story', 'user stories')})` : '';
      const after = k.afterEarlier ? `${now ? ', then ' : 'Acceptance criteria for '}${plural(k.afterEarlier, 'requirement', 'requirements')} once ${k.afterEarlier === 1 ? 'its story is' : 'their stories are'} generated` : '';
      return now || after ? `${now}${after}` : 'Acceptance criteria: none missing';
    }
    case 'tests':
      return k.missing ? `Test cases for ${plural(k.missing, 'requirement', 'requirements')}` : 'Test cases: none missing';
    default: {
      const [what] = SOURCE_NOUN[k.kind]!;
      const label = KIND_LABEL[k.kind];
      return k.missing ? `${label}: ${what} for ${plural(k.missing, 'requirement source', 'requirement sources')} that ${k.missing === 1 ? 'has' : 'have'} none` : `${label}: none missing`;
    }
  }
}

export const BUTTON_LABEL = 'Generate Missing Artifacts';

/** What the button names, per kind: "Generate Missing User Stories". */
const KIND_BUTTON_NOUN: Record<MissingKind, string> = {
  stories: 'User Stories',
  criteria: 'Acceptance Criteria',
  solutionDesign: 'Solution Designs',
  dataEntities: 'Data Entities',
  apiSpecs: 'API Specifications',
  tasks: 'Implementation Tasks',
  tests: 'Test Cases',
};

/**
 * The action's name for these kinds: one kind names it ("Generate Missing User Stories"), two name both
 * ("Generate Missing User Stories and Acceptance Criteria"), more are "Generate Missing Artifacts".
 */
export function actionLabel(kinds: readonly MissingKind[]): string {
  const k = ordered(kinds);
  if (k.length === 1) return `Generate Missing ${KIND_BUTTON_NOUN[k[0]]}`;
  if (k.length === 2) return `Generate Missing ${KIND_BUTTON_NOUN[k[0]]} and ${KIND_BUTTON_NOUN[k[1]]}`;
  return BUTTON_LABEL;
}

/**
 * The missing items a run fills: requirements without user stories, without acceptance criteria (now, or once
 * this run's stories exist), without test cases, and requirement sources without a design or tasks.
 */
export const missingCount = (plan: MissingPlan) => plan.kinds.reduce((n, k) => n + k.missing + k.afterEarlier, 0);

/** "Generate Missing User Stories (64)": the action's name and the missing items it fills now. */
export function buttonLabel(plan: MissingPlan | null, kinds?: readonly MissingKind[]): string {
  const label = actionLabel(kinds ?? plan?.kinds.map((k) => k.kind) ?? []);
  if (!plan) return label;
  const n = missingCount(plan);
  return n > 0 ? `${label} (${n})` : label;
}

// ---- Run progress ------------------------------------------------------------------------------------------

export type StepState = 'pending' | 'running' | 'done' | 'stopped' | 'failed-to-plan';

export interface RunItem {
  id: string;
  code: string;
  state: 'pending' | 'running' | 'succeeded' | 'skipped' | 'failed';
  error?: string;
}

export interface RunStep {
  kind: MissingKind;
  state: StepState;
  items: RunItem[];
  /** Artifacts the step added. */
  created: number;
  /** Planned items found already filled at request time (another run or person got there first). */
  alreadyFilled: number;
  blocked: string[];
  error?: string;
}

export interface MissingRun {
  projectId: string;
  kinds: MissingKind[];
  /** The action's name ("Generate Missing User Stories"), also used for the bulk-run lock. */
  label: string;
  /** Which button started it ('panel', or 'check:<key>' for a checklist row), so only that button reports it. */
  origin: string;
  /** A retry: only these planned items (by kind) are requested; anything else still missing is left for later. */
  onlyIds?: Partial<Record<MissingKind, string[]>>;
  steps: RunStep[];
  running: boolean;
  stopRequested: boolean;
  /** The run could not start (e.g. the project data could not be read). */
  error?: string;
  /** Date.now() when it started. */
  startedAt: number;
}

export function newRun(
  projectId: string,
  kinds: readonly MissingKind[],
  startedAt = Date.now(),
  options: { origin?: string; onlyIds?: Partial<Record<MissingKind, string[]>> } = {},
): MissingRun {
  const k = ordered(kinds);
  return {
    projectId,
    kinds: k,
    label: actionLabel(k),
    origin: options.origin ?? 'panel',
    onlyIds: options.onlyIds,
    steps: k.map((kind) => ({ kind, state: 'pending', items: [], created: 0, alreadyFilled: 0, blocked: [] })),
    running: true,
    stopRequested: false,
    startedAt,
  };
}

export function runTotals(run: MissingRun) {
  let created = 0, succeeded = 0, failed = 0, skipped = 0, pending = 0, total = 0;
  for (const s of run.steps) {
    created += s.created;
    for (const i of s.items) {
      total++;
      if (i.state === 'succeeded') succeeded++;
      else if (i.state === 'failed') failed++;
      else if (i.state === 'skipped') skipped++;
      else pending++;
    }
  }
  const planFailures = run.steps.filter((s) => s.state === 'failed-to-plan').length;
  return { created, succeeded, failed, skipped, pending, total, planFailures };
}

/** "Generating user stories: 3 of 25" while running. */
export function runProgressText(run: MissingRun): string {
  const step = run.steps.find((s) => s.state === 'running');
  if (!step) return run.stopRequested ? 'Stopping after the current request…' : 'Checking what is missing…';
  const done = step.items.filter((i) => i.state !== 'pending' && i.state !== 'running').length;
  const current = Math.min(step.items.length, done + (step.items.some((i) => i.state === 'running') ? 1 : 0));
  const label = KIND_LABEL[step.kind].toLowerCase();
  if (step.items.length === 0) return `Checking ${label}…`;
  return `${run.stopRequested ? 'Stopping after the current request · ' : ''}Generating ${label}: ${current} of ${step.items.length}`;
}

export type RunTone = 'info' | 'success' | 'warning' | 'error';

export function runTone(run: MissingRun): RunTone {
  if (run.running) return 'info';
  if (run.error) return 'error';
  const t = runTotals(run);
  if (t.failed > 0 || t.planFailures > 0 || run.steps.some((s) => s.state === 'stopped')) return t.succeeded > 0 ? 'warning' : 'error';
  return 'success';
}

/** The completion headline: success, partial success, nothing to do, or stopped. */
export function runCompletionText(run: MissingRun): string {
  if (run.error) return run.error;
  const t = runTotals(run);
  const added = plural(t.created, 'artifact', 'artifacts');
  const stopped = run.steps.some((s) => s.state === 'stopped');
  if (t.total === 0 && t.planFailures === 0) return stopped ? 'Stopped before anything was generated.' : 'Nothing was missing that could be generated now.';
  const parts = [`${added} added from ${plural(t.succeeded, 'request', 'requests')}`];
  if (t.skipped) parts.push(`${t.skipped} already filled by then`);
  if (t.failed) parts.push(`${t.failed} failed`);
  if (t.planFailures) parts.push(`${plural(t.planFailures, 'step', 'steps')} could not be checked`);
  let text = `${stopped ? 'Stopped' : t.failed || t.planFailures ? 'Partly done' : 'Done'}: ${parts.join(' · ')}.`;
  if (t.failed || t.planFailures || stopped) text += ` Use ${run.label} again to continue: only what is still missing is generated.`;
  return text;
}

/** The items that failed, by kind: what "Retry failed" requests again (nothing that succeeded). */
export function failedItems(run: MissingRun): Partial<Record<MissingKind, string[]>> {
  const out: Partial<Record<MissingKind, string[]>> = {};
  for (const s of run.steps) {
    const ids = s.items.filter((i) => i.state === 'failed').map((i) => i.id);
    if (ids.length) out[s.kind] = ids;
  }
  return out;
}

export const failedCount = (run: MissingRun) => Object.values(failedItems(run)).reduce((n, ids) => n + (ids?.length ?? 0), 0);

/** A plan cut down to a retry's items (each still re-checked by the run before it is requested). */
export function limitTargets(plan: KindPlan, onlyIds: readonly string[] | undefined): KindPlan {
  if (!onlyIds) return plan;
  const keep = new Set(onlyIds);
  const targets = plan.targets.filter((t) => keep.has(t.id));
  return { ...plan, targets, missing: targets.length, afterEarlier: 0 };
}

export const ITEM_STATE_LABEL: Record<RunItem['state'], string> = {
  pending: 'waiting',
  running: 'generating',
  succeeded: 'generated',
  skipped: 'already filled, skipped',
  failed: 'failed',
};

export const NEEDS_REVIEW_NOTE = 'Everything generated arrives as AI Generated and still needs review and approval; nothing existing was changed.';

