// Testing — "Generate all test cases": which requirements still need test cases, and a one-at-a-time run
// over them that calls the same per-requirement generator as each row's "Generate test cases" button.
// A failure is recorded and the run moves on; nothing here calls an AI provider itself.
import { ARTIFACT_STATUS, ARTIFACT_TYPE_VALUES } from '../api/types.ts';
import type { ArtifactSummary, TraceabilityGaps, TraceabilityRow } from '../api/types.ts';

export interface BulkTestPlan {
  /** Requirements to generate for, in code order: FRs and NFRs that are not rejected and have no test case. */
  eligible: ArtifactSummary[];
  /** Requirements that already have at least one linked test case (left alone: no duplicates). */
  alreadyCovered: number;
  /** Rejected requirements (never built on; the API refuses them too). */
  rejected: number;
  /** Retired requirements (removed from a later SRS version; never built on). */
  retired?: number;
  /** Requirements whose coverage could not be read (links unavailable), skipped so nothing is duplicated. */
  unknown: number;
}

/**
 * The requirements a bulk run generates for. Coverage comes from the traceability links the Testing page
 * already reads: the matrix for functional requirements, traceability-gaps for non-functional ones. When
 * the links for a requirement could not be read it is skipped rather than risk a second set.
 */
export function planBulkTestGeneration(
  artifacts: ArtifactSummary[],
  matrix: TraceabilityRow[] | null,
  gaps: TraceabilityGaps | null,
): BulkTestPlan {
  const frTests = matrix ? new Map(matrix.map((r) => [r.functionalRequirementId, r.testCases.length])) : null;
  const nfrTests = gaps?.nonFunctionalTestCoverage ? new Map(gaps.nonFunctionalTestCoverage.map((n) => [n.id, n.testCases.length])) : null;
  const plan: BulkTestPlan = { eligible: [], alreadyCovered: 0, rejected: 0, unknown: 0 };

  const requirements = artifacts
    .filter((a) => a.artifactType === ARTIFACT_TYPE_VALUES.FunctionalRequirement || a.artifactType === ARTIFACT_TYPE_VALUES.NonFunctionalRequirement)
    .sort((a, b) => a.code.localeCompare(b.code, undefined, { numeric: true }));

  for (const req of requirements) {
    if (req.status === ARTIFACT_STATUS.Rejected) {
      plan.rejected++;
      continue;
    }
    if (req.status === ARTIFACT_STATUS.Retired) {
      plan.retired = (plan.retired ?? 0) + 1;
      continue;
    }
    const counts = req.artifactType === ARTIFACT_TYPE_VALUES.FunctionalRequirement ? frTests : nfrTests;
    const tests = counts?.get(req.id);
    if (tests === undefined) plan.unknown++;
    else if (tests > 0) plan.alreadyCovered++;
    else plan.eligible.push(req);
  }
  return plan;
}

export type BulkItemState = 'pending' | 'running' | 'succeeded' | 'failed';

export interface BulkItem {
  id: string;
  code: string;
  state: BulkItemState;
  error?: string;
}

export interface BulkProgress {
  items: BulkItem[];
  running: boolean;
}

export function startProgress(eligible: ArtifactSummary[]): BulkProgress {
  return { items: eligible.map((r) => ({ id: r.id, code: r.code, state: 'pending' })), running: eligible.length > 0 };
}

/**
 * Generates for each pending item in turn (one request at a time, like pressing each row's button).
 * `onUpdate` receives a fresh progress object after every change. A failed item keeps its error and the
 * run continues with the next one.
 */
export async function runBulkTestGeneration(
  initial: BulkProgress,
  generate: (requirementId: string) => Promise<void>,
  onUpdate: (progress: BulkProgress) => void,
  errorText: (err: unknown) => string,
  afterEach?: (requirementId: string, succeeded: boolean) => Promise<void> | void,
): Promise<BulkProgress> {
  let progress = initial;
  const set = (id: string, patch: Partial<BulkItem>) => {
    progress = { ...progress, items: progress.items.map((i) => (i.id === id ? { ...i, ...patch } : i)) };
    onUpdate(progress);
  };

  for (const item of initial.items) {
    if (item.state !== 'pending') continue;
    set(item.id, { state: 'running', error: undefined });
    let succeeded = false;
    try {
      await generate(item.id);
      succeeded = true;
      set(item.id, { state: 'succeeded' });
    } catch (err) {
      set(item.id, { state: 'failed', error: errorText(err) });
    }
    try {
      await afterEach?.(item.id, succeeded);
    } catch {
      // A refresh failing must not stop the run; the next refresh (or a reload) catches up.
    }
  }
  progress = { ...progress, running: false };
  onUpdate(progress);
  return progress;
}

export function countStates(progress: BulkProgress): Record<BulkItemState, number> {
  const counts: Record<BulkItemState, number> = { pending: 0, running: 0, succeeded: 0, failed: 0 };
  for (const i of progress.items) counts[i.state]++;
  return counts;
}

const plural = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`;

/** "Generating test cases: 5 of 20 requirements" while running (the one in progress counts as current). */
export function progressText(progress: BulkProgress): string {
  const c = countStates(progress);
  const total = progress.items.length;
  const current = Math.min(total, c.succeeded + c.failed + (c.running > 0 ? 1 : 0));
  return `Generating test cases: ${current} of ${plural(total, 'requirement', 'requirements')}`;
}

/** The completion message: how many succeeded and how many failed. */
export function completionText(progress: BulkProgress): string {
  const c = countStates(progress);
  const total = progress.items.length;
  if (c.failed === 0) return `Test cases generated for ${c.succeeded} of ${plural(total, 'requirement', 'requirements')}.`;
  return `Test cases generated for ${c.succeeded} of ${plural(total, 'requirement', 'requirements')}; ${c.failed} failed. Use Retry on a failed requirement, or Generate all test cases again to retry every failed one.`;
}

/** What a run had nothing to do about, e.g. "3 already have test cases · 1 rejected requirement skipped". */
export function skippedText(plan: BulkTestPlan): string {
  const parts: string[] = [];
  if (plan.alreadyCovered > 0) parts.push(`${plural(plan.alreadyCovered, 'requirement already has', 'requirements already have')} test cases`);
  if (plan.rejected > 0) parts.push(`${plural(plan.rejected, 'rejected requirement', 'rejected requirements')} skipped`);
  if (plan.retired) parts.push(`${plural(plan.retired, 'retired requirement', 'retired requirements')} skipped`);
  if (plan.unknown > 0) parts.push(`${plural(plan.unknown, 'requirement', 'requirements')} skipped because existing test links could not be read`);
  return parts.join(' · ');
}
