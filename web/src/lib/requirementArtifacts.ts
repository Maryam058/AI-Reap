// Analysis — a functional requirement card's "Generate User Story" / "Generate Acceptance Criteria": which of the
// requirement's downstream artifacts are missing, so its card offers to generate only those.
//
// - User story: present when the requirement has a linked user story that is not rejected or retired (the same rule
//   as the server's per-requirement generation, UserStoryService.GenerateStoriesForRequirementAsync). A linked story
//   this list cannot see counts as present, so nothing is offered that the server would skip anyway.
// - Acceptance criteria: exactly the rules of "Generate Missing Acceptance Criteria" (planBulkCriteria), so the card
//   and the bulk run never disagree: a user-story criterion of any status, or an SRS-stated criterion covering one of
//   the requirement's source IDs, counts as present. Criteria are generated per user story, so a requirement without
//   a usable user story needs one first.
// Rejected or retired requirements, and requirements whose links could not be read, are offered nothing.
import { ARTIFACT_TYPE_VALUES, isInactiveStatus } from '../api/types.ts';
import type { ArtifactSummary, TraceabilityRow } from '../api/types.ts';
import { planBulkCriteria } from './bulkAcceptanceCriteria.ts';

export type RequirementArtifactKind = 'story' | 'criteria';

export interface RequirementNeeds {
  story: 'present' | 'missing';
  /** 'needs-story': no acceptance criterion, and no user story to write one for yet. */
  criteria: 'present' | 'missing' | 'needs-story';
  /** When criteria are missing: the requirement's usable user stories to generate them for. */
  criteriaStories: ArtifactSummary[];
}

/**
 * What one functional requirement still lacks, from the artifacts and links on screen (re-read before generating).
 * Null when nothing may be offered: not a functional requirement, rejected or retired, or its links are unknown.
 */
export function requirementNeeds(
  requirement: ArtifactSummary,
  artifacts: ArtifactSummary[],
  matrix: TraceabilityRow[] | null,
): RequirementNeeds | null {
  if (requirement.artifactType !== ARTIFACT_TYPE_VALUES.FunctionalRequirement || isInactiveStatus(requirement.status)) return null;
  const row = matrix?.find((r) => r.functionalRequirementId === requirement.id);
  if (!row || row.retired) return null;

  const byId = new Map(artifacts.map((a) => [a.id, a]));
  const hasStory = row.userStories.some((ref) => {
    const story = byId.get(ref.id);
    return !story || !isInactiveStatus(story.status);
  });

  const plan = planBulkCriteria([requirement], artifacts, matrix);
  const criteria: RequirementNeeds['criteria'] = plan.missing.length > 0 ? 'missing' : plan.needsStory.length > 0 ? 'needs-story' : 'present';
  return { story: hasStory ? 'present' : 'missing', criteria, criteriaStories: criteria === 'missing' ? plan.stories : [] };
}

/**
 * The requirement's linked user stories that are not rejected or retired (and that this list can see): the stories a
 * criteria Retry sends again. After a partial failure the requirement counts as covered (one of its stories has a
 * criterion), so the stories still without one are found by the server: "only if missing" returns at once, with no
 * AI call, for a story that already has criteria.
 */
export function usableStories(requirement: ArtifactSummary, artifacts: ArtifactSummary[], matrix: TraceabilityRow[] | null): ArtifactSummary[] {
  const row = matrix?.find((r) => r.functionalRequirementId === requirement.id);
  if (!row) return [];
  const byId = new Map(artifacts.map((a) => [a.id, a]));
  return row.userStories
    .map((ref) => byId.get(ref.id))
    .filter((s): s is ArtifactSummary => !!s && s.artifactType === ARTIFACT_TYPE_VALUES.UserStory && !isInactiveStatus(s.status));
}

/** Whether the card has anything to offer. */
export const hasMissing = (needs: RequirementNeeds | null): boolean => !!needs && (needs.story === 'missing' || needs.criteria !== 'present');

export const GENERATE_LABEL: Record<RequirementArtifactKind, string> = {
  story: 'Generate User Story',
  criteria: 'Generate Acceptance Criteria',
};

const NOUN: Record<RequirementArtifactKind, [string, string]> = {
  story: ['user story', 'user stories'],
  criteria: ['acceptance criterion', 'acceptance criteria'],
};

/** "1 user story generated: US-046. It is AI Generated and waits for review; nothing was approved." */
export function generatedText(kind: RequirementArtifactKind, created: ArtifactSummary[]): string {
  const [one, many] = NOUN[kind];
  if (created.length === 0) {
    return `No new ${many} were generated: ${kind === 'story' ? 'the requirement already has a user story' : 'its user stories already have acceptance criteria'}, for example saved meanwhile from another window or by a teammate.`;
  }
  const codes = created.map((a) => a.code).join(', ');
  return `${created.length} ${created.length === 1 ? one : many} generated: ${codes}. ${created.length === 1 ? 'It is' : 'They are'} AI Generated and ${created.length === 1 ? 'waits' : 'wait'} for review; nothing was approved.`;
}

/**
 * A criteria run where some user stories failed: what was saved (kept, never generated again), which stories failed
 * and why, and what Retry does. E.g. "1 acceptance criterion generated: AC-010. … Failed for US-002: timeout. Retry …".
 */
export function criteriaFailureText(created: ArtifactSummary[], failures: { code: string; error: string }[]): string {
  const saved = created.length > 0 ? `${generatedText('criteria', created)} ` : '';
  const codes = failures.map((f) => f.code).join(', ');
  const sentence = (s: string) => (/[.!?]$/.test(s.trim()) ? s.trim() : `${s.trim()}.`);
  const reasons = [...new Set(failures.map((f) => sentence(f.error)))].join(' ');
  return `${saved}Generating acceptance criteria failed for ${codes}: ${reasons} Retry generates them only for user stories that still have none.`;
}

/** Why "Generate Acceptance Criteria" cannot run yet. */
export const NEEDS_STORY_HINT = 'Acceptance criteria are written for a user story. Generate the user story first.';
