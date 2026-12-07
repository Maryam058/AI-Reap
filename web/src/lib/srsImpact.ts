import type {
  SrsComparisonBlocker,
  SrsDocumentVersions,
  SrsImpactCategory,
  SrsImpactRequirement,
  SrsIncrementalPlan,
  SrsIncrementalStep,
  SrsVersion,
  SrsVersionImpact,
} from '../api/types.ts';

// SRS version impact and incremental generation (ADR-004 phase 4) — the wording and rules the panels show, kept apart
// from the components so they are tested. Nothing here changes anything: the server decides what is eligible.

export type ImpactTone = 'info' | 'warning' | 'danger' | 'neutral' | 'success';

export const IMPACT_CATEGORY: Record<SrsImpactCategory, { label: string; tone: ImpactTone; plural: string }> = {
  modified: { label: 'Modified', tone: 'warning', plural: 'modified' },
  removed: { label: 'Removed', tone: 'danger', plural: 'removed' },
  retired: { label: 'Retired', tone: 'neutral', plural: 'retired' },
  new: { label: 'New', tone: 'info', plural: 'new' },
  uncertain: { label: 'Uncertain', tone: 'warning', plural: 'uncertain' },
  unchanged: { label: 'Unchanged', tone: 'success', plural: 'unchanged' },
};

/** The order categories are shown in: changes that affect existing work first. */
export const IMPACT_CATEGORY_ORDER: SrsImpactCategory[] = ['modified', 'removed', 'retired', 'new', 'uncertain', 'unchanged'];

/** "3 modified · 1 removed · 4 new · 65 unchanged" (categories with none are left out). */
export function categorySummary(impact: Pick<SrsVersionImpact, 'summary'>): string {
  const s = impact.summary;
  const counts: Record<SrsImpactCategory, number> = {
    modified: s.modified, removed: s.removed, retired: s.retired, new: s.new, uncertain: s.uncertain, unchanged: s.unchanged,
  };
  return IMPACT_CATEGORY_ORDER.filter((c) => counts[c] > 0).map((c) => `${counts[c]} ${IMPACT_CATEGORY[c].plural}`).join(' · ') || 'No requirements';
}

/** One sentence on what the changes reach downstream. Never says anything was changed. */
export function impactHeadline(impact: Pick<SrsVersionImpact, 'summary' | 'versionNumber'>): string {
  const s = impact.summary;
  if (s.affectedArtifacts === 0) {
    return `No existing downstream work traces to the requirements changed in version ${impact.versionNumber}. Nothing has been modified.`;
  }
  const what = s.affectedArtifacts === 1 ? '1 downstream artifact traces' : `${s.affectedArtifacts} downstream artifacts trace`;
  return `${what} to the requirements changed in version ${impact.versionNumber} (${s.direct} directly, ${s.indirect} indirectly). ` +
    'They are shown for review only; nothing has been modified.';
}

/** The requirement rows worth listing first: those with affected work or a decision still to make. */
export function sortedRequirements(requirements: SrsImpactRequirement[]): SrsImpactRequirement[] {
  const rank = (r: SrsImpactRequirement) => IMPACT_CATEGORY_ORDER.indexOf(r.category);
  return [...requirements].sort((a, b) => rank(a) - rank(b) || Number(b.effective) - Number(a.effective) || a.label.localeCompare(b.label));
}

/** Rows to show by default: every changed requirement; unchanged ones only on request. */
export const changedRequirements = (requirements: SrsImpactRequirement[]) => requirements.filter((r) => r.category !== 'unchanged');

// ---- comparison blockers (decision 3) ----

/** The blockers that apply to this version (only a version waiting to be compared is ever blocked). */
export function blockersFor(document: Pick<SrsDocumentVersions, 'comparisonBlockers'>, version: Pick<SrsVersion, 'status' | 'versionNumber'>): SrsComparisonBlocker[] {
  if (version.status !== 0 && version.status !== 3) return [];
  return (document.comparisonBlockers ?? []).filter((b) => b.versionNumber < version.versionNumber);
}

/** Why the version cannot be compared yet, in one sentence, or null. */
export function blockedSummary(blockers: SrsComparisonBlocker[], versionNumber: number): string | null {
  if (blockers.length === 0) return null;
  const ba = blockers.filter((b) => b.waitingFor === 'Business Analyst').length;
  const reviewer = blockers.length - ba;
  const parts: string[] = [];
  if (ba > 0) parts.push(`${ba} ${ba === 1 ? 'decision' : 'decisions'} for a Business Analyst`);
  if (reviewer > 0) parts.push(`${reviewer} ${reviewer === 1 ? 'approval' : 'approvals'} for a Reviewer`);
  const earlier = [...new Set(blockers.map((b) => b.versionNumber))].sort((a, b) => a - b).map((n) => `version ${n}`).join(' and ');
  return `Version ${versionNumber} can be compared once the review of ${earlier} is finished: ${parts.join(' and ')} still open. ` +
    'Open review items are never closed automatically.';
}

// ---- incremental generation ----

export const STEP_KIND_LABEL: Record<SrsIncrementalStep['kind'], string> = {
  UserStories: 'User stories',
  AcceptanceCriteria: 'Acceptance criteria',
  TestCases: 'Test cases',
};

/**
 * The steps that will run for a selection, in plan order. A step that works on what an earlier step creates (criteria for
 * the stories created) runs only when that earlier step for the same requirement is selected too.
 */
export function stepsToRun(plan: Pick<SrsIncrementalPlan, 'steps'>, selected: ReadonlySet<string>): SrsIncrementalStep[] {
  return plan.steps.filter((step) => {
    if (!selected.has(step.key)) return false;
    if (!step.dependsOnEarlierStep) return true;
    const parent = plan.steps.find((s) => s.requirementArtifactId === step.requirementArtifactId && s.kind === 'UserStories');
    return !parent || selected.has(parent.key);
  });
}

/** A selection after toggling one step: deselecting stories also deselects the criteria that depend on them. */
export function toggleStep(plan: Pick<SrsIncrementalPlan, 'steps'>, selected: ReadonlySet<string>, key: string): Set<string> {
  const next = new Set(selected);
  const step = plan.steps.find((s) => s.key === key);
  if (!step) return next;
  if (next.has(key)) {
    next.delete(key);
    if (step.kind === 'UserStories') {
      plan.steps.filter((s) => s.dependsOnEarlierStep && s.requirementArtifactId === step.requirementArtifactId).forEach((s) => next.delete(s.key));
    }
  } else {
    next.add(key);
    if (step.dependsOnEarlierStep) {
      const parent = plan.steps.find((s) => s.requirementArtifactId === step.requirementArtifactId && s.kind === 'UserStories');
      if (parent) next.add(parent.key);
    }
  }
  return next;
}

/** What the confirmation says before anything is generated. */
export function confirmationText(steps: SrsIncrementalStep[], resultStatus: string): string {
  const calls = steps.reduce((n, s) => n + Math.max(1, s.aiCalls), 0);
  const requirements = new Set(steps.map((s) => s.requirementCode)).size;
  return `${steps.length} ${steps.length === 1 ? 'step' : 'steps'} for ${requirements} ${requirements === 1 ? 'requirement' : 'requirements'}, ` +
    `about ${calls} AI ${calls === 1 ? 'call' : 'calls'}. Everything created is ${resultStatus} and needs the normal review and approval; ` +
    'nothing is approved automatically and no existing artifact is changed.';
}

export type StepRunState = { status: 'pending' | 'running' | 'done' | 'skipped' | 'failed'; message?: string; created?: string[] };

/** One line for a step's result. */
export function stepResultText(state: StepRunState): string {
  switch (state.status) {
    case 'pending':
      return 'Waiting';
    case 'running':
      return 'Generating…';
    case 'done':
      return state.created && state.created.length > 0 ? `Created ${state.created.join(', ')}` : 'Nothing new was created';
    case 'skipped':
      return state.message ?? 'Already complete; nothing generated again';
    case 'failed':
      return state.message ?? 'Failed';
  }
}
