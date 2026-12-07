// Analysis — "Generate Missing Acceptance Criteria": which functional requirements have no acceptance
// criterion yet, and which user stories to generate for so they get one. Criteria are generated per user
// story (POST /api/artifacts/{storyId}/generate-acceptance-criteria?onlyIfMissing=true), so a requirement is
// covered through its stories; the run itself reuses the one-at-a-time loop of bulk test generation.
//
// A requirement counts as covered — and is never generated for — when it already has:
//   - a user-story acceptance criterion (traceability matrix: FR -> story -> criterion), of any status; or
//   - a not-rejected acceptance criterion the SRS states (or an accepted AI suggestion) whose Covers IDs
//     include one of the requirement's source IDs.
// Existing criteria are never judged "incomplete" here and never topped up: the BA reviews them.
import { ARTIFACT_STATUS, ARTIFACT_TYPE_VALUES, isInactiveStatus } from '../api/types.ts';
import type { ArtifactSummary, TraceabilityRow } from '../api/types.ts';
import { countStates, type BulkProgress } from './bulkTestGeneration.ts';

export interface BulkCriteriaPlan {
  /** Functional requirements in scope (the selected source), rejected ones included. */
  totalRequirements: number;
  /** Requirements with no criterion that a usable user story can get one for, in code order. */
  missing: ArtifactSummary[];
  /** The user stories to generate for (not rejected, no criterion yet), each once, in the order of their first missing requirement. */
  stories: ArtifactSummary[];
  /** For each story to generate for: the codes of the missing requirements it covers. */
  storyRequirements: Record<string, string[]>;
  /** Requirements with no criterion and no usable user story (generate user stories first). */
  needsStory: ArtifactSummary[];
  /** Requirements that already have user-story criteria. */
  coveredByStoryCriteria: number;
  /** Requirements whose only criteria are ones the SRS states (requirement-level). */
  coveredBySourceCriteria: number;
  /** Rejected requirements (never built on). */
  rejected: number;
  /** Retired requirements (removed from a later SRS version; never built on). */
  retired?: number;
  /** Requirements whose links could not be read (matrix unavailable): skipped so nothing is duplicated. */
  unknown: number;
}

const ids = (value: unknown): string[] =>
  Array.isArray(value) ? value.filter((v): v is string => typeof v === 'string' && v.trim() !== '').map((v) => v.trim().toUpperCase()) : [];

// Payload keys arrive camelCase from the API; PascalCase is accepted too (stored generation payloads).
const field = (data: Record<string, unknown>, camel: string) => data[camel] ?? data[camel[0].toUpperCase() + camel.slice(1)];

/** Source IDs covered by not-rejected requirement-level (SRS-stated or accepted) acceptance criteria. */
export function statedCoverage(artifacts: ArtifactSummary[]): Set<string> {
  const covered = new Set<string>();
  for (const a of artifacts) {
    if (a.artifactType !== ARTIFACT_TYPE_VALUES.RequirementAcceptanceCriterion || isInactiveStatus(a.status)) continue;
    for (const id of ids(field(a.data ?? {}, 'coversSourceIds'))) covered.add(id);
  }
  return covered;
}

/**
 * The requirements and stories a bulk run generates for. `requirements` are the FRs in scope; `artifacts`
 * supplies the user stories and requirement-level criteria to look them up in; `matrix` the FR -> story ->
 * criterion links. Without the matrix every requirement is "unknown" and nothing is generated.
 */
export function planBulkCriteria(requirements: ArtifactSummary[], artifacts: ArtifactSummary[], matrix: TraceabilityRow[] | null): BulkCriteriaPlan {
  const rows = matrix ? new Map(matrix.map((r) => [r.functionalRequirementId, r])) : null;
  const stories = new Map(artifacts.filter((a) => a.artifactType === ARTIFACT_TYPE_VALUES.UserStory).map((a) => [a.id, a]));
  const stated = statedCoverage(artifacts);
  const plan: BulkCriteriaPlan = {
    totalRequirements: 0,
    missing: [],
    stories: [],
    storyRequirements: {},
    needsStory: [],
    coveredByStoryCriteria: 0,
    coveredBySourceCriteria: 0,
    rejected: 0,
    unknown: 0,
  };

  const frs = requirements
    .filter((a) => a.artifactType === ARTIFACT_TYPE_VALUES.FunctionalRequirement)
    .sort((a, b) => a.code.localeCompare(b.code, undefined, { numeric: true }));
  plan.totalRequirements = frs.length;

  for (const fr of frs) {
    if (fr.status === ARTIFACT_STATUS.Rejected) {
      plan.rejected++;
      continue;
    }
    if (fr.status === ARTIFACT_STATUS.Retired) {
      plan.retired = (plan.retired ?? 0) + 1;
      continue;
    }
    const row = rows?.get(fr.id);
    if (!row) {
      plan.unknown++;
      continue;
    }
    if (row.acceptanceCriteria.length > 0) {
      plan.coveredByStoryCriteria++;
      continue;
    }
    if (ids(field(fr.data ?? {}, 'sourceIds')).some((id) => stated.has(id))) {
      plan.coveredBySourceCriteria++;
      continue;
    }
    // No criterion reaches this requirement, so none of its stories has one: each usable story is a target.
    const usable = row.userStories.map((s) => stories.get(s.id)).filter((s): s is ArtifactSummary => !!s && !isInactiveStatus(s.status));
    if (usable.length === 0) {
      plan.needsStory.push(fr);
      continue;
    }
    plan.missing.push(fr);
    for (const story of usable) {
      if (!plan.storyRequirements[story.id]) {
        plan.storyRequirements[story.id] = [];
        plan.stories.push(story);
      }
      plan.storyRequirements[story.id].push(fr.code);
    }
  }
  return plan;
}

/** Requirements with no acceptance criterion at all (those a story can get one for, and those without a story). */
export const withoutCriteria = (plan: BulkCriteriaPlan) => plan.missing.length + plan.needsStory.length;

const plural = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`;

export const BUTTON_LABEL = 'Generate Missing Acceptance Criteria';

/** "Generate Missing Acceptance Criteria (21)" — the number of requirements a run will generate for. */
export function buttonLabel(plan: BulkCriteriaPlan | null): string {
  return plan ? `${BUTTON_LABEL} (${plan.missing.length})` : BUTTON_LABEL;
}

/** The coverage line under the button, e.g. "45 functional requirements · 23 without acceptance criteria · 22 covered". */
export function coverageText(plan: BulkCriteriaPlan): string {
  const parts = [plural(plan.totalRequirements, 'functional requirement', 'functional requirements')];
  parts.push(`${withoutCriteria(plan)} without acceptance criteria`);
  if (plan.coveredBySourceCriteria > 0) parts.push(`${plan.coveredBySourceCriteria} covered by acceptance criteria stated in the SRS`);
  if (plan.coveredByStoryCriteria > 0) parts.push(`${plan.coveredByStoryCriteria} with user-story acceptance criteria`);
  if (plan.rejected > 0) parts.push(`${plan.rejected} rejected`);
  if (plan.retired) parts.push(`${plan.retired} retired`);
  return parts.join(' · ');
}

/** What the run leaves alone, e.g. "2 requirements have no user story yet (FR-044, FR-045) — generate user stories first". */
export function skippedText(plan: BulkCriteriaPlan): string[] {
  const lines: string[] = [];
  if (plan.needsStory.length > 0) {
    lines.push(
      `${plural(plan.needsStory.length, 'requirement has', 'requirements have')} no user story yet (${plan.needsStory.map((r) => r.code).join(', ')}), so no acceptance criteria can be generated for ${plan.needsStory.length === 1 ? 'it' : 'them'}. Generate user stories first.`,
    );
  }
  if (plan.unknown > 0) {
    lines.push(`${plural(plan.unknown, 'requirement was', 'requirements were')} skipped because existing acceptance-criteria links could not be read.`);
  }
  return lines;
}

/** "Generating acceptance criteria: 3 of 19 user stories" while running (the one in progress counts as current). */
export function progressText(progress: BulkProgress): string {
  const c = countStates(progress);
  const total = progress.items.length;
  const current = Math.min(total, c.succeeded + c.failed + (c.running > 0 ? 1 : 0));
  return `Generating acceptance criteria: ${current} of ${plural(total, 'user story', 'user stories')}`;
}

/** The completion message: stories done, criteria added, failures. */
export function completionText(progress: BulkProgress, created: number): string {
  const c = countStates(progress);
  const total = progress.items.length;
  const added = `${plural(created, 'acceptance criterion', 'acceptance criteria')} added`;
  if (c.failed === 0) return `Acceptance criteria generated for ${c.succeeded} of ${plural(total, 'user story', 'user stories')}: ${added}.`;
  return `Acceptance criteria generated for ${c.succeeded} of ${plural(total, 'user story', 'user stories')}: ${added}; ${c.failed} failed. Use Retry on a failed story, or ${BUTTON_LABEL} again to retry every failed one.`;
}
