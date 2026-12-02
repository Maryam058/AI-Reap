// One confirmation for every "generate / extract again" action across the lifecycle stages. Whether it is shown
// depends only on what is already saved (the persisted artifacts the action would add to), never on whether the
// button was clicked before. With nothing saved yet, generation starts straight away as it always has.

import type { ArtifactRelationship } from '../api/types';

export const REGENERATE_TITLE = 'Generate again?';
export const REGENERATE_QUESTION = 'Artifacts have already been generated for this stage. Do you want to generate them again?';
export const REGENERATE_CONFIRM_LABEL = 'Yes, Generate Again';

/** True when the action would run over saved artifacts, so it needs an explicit confirmation first. */
export function needsRegenerateConfirm(existingCount: number | null | undefined): boolean {
  return typeof existingCount === 'number' && existingCount > 0;
}

/** How many saved artifacts of `artifactType` are linked to an artifact (either direction), from its relationships. */
export function countLinked(relationships: readonly ArtifactRelationship[] | null | undefined, artifactType: number): number {
  if (!relationships) return 0;
  return new Set(relationships.filter((r) => r.relatedArtifactType === artifactType).map((r) => r.relatedArtifactId)).size;
}

/** The secondary line under the question: how many already exist, in plain words. */
export function existingCountText(count: number, noun: [string, string]): string {
  return `${count} ${count === 1 ? noun[0] : noun[1]} already ${count === 1 ? 'exists' : 'exist'}.`;
}
