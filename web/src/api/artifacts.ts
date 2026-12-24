import { apiClient } from './client';
import type {
  AcceptSuggestionResult,
  ArtifactRelationship,
  ArtifactReview,
  ArtifactSummary,
  ArtifactVersion,
  ClarificationAnswerRequest,
  UpdateArtifactRequest,
  UpdateArtifactStatusRequest,
} from './types';

export const artifactsApi = {
  listForProject: (projectId: string, token: string | null, filters?: { type?: number; requirementSourceId?: string }) => {
    const params = new URLSearchParams();
    if (filters?.type !== undefined) params.set('type', String(filters.type));
    if (filters?.requirementSourceId) params.set('requirementSourceId', filters.requirementSourceId);
    const query = params.toString();
    return apiClient.get<ArtifactSummary[]>(`/api/projects/${projectId}/artifacts${query ? `?${query}` : ''}`, token);
  },

  update: (artifactId: string, request: UpdateArtifactRequest, token: string | null) =>
    apiClient.patch<ArtifactSummary>(`/api/artifacts/${artifactId}`, request, token),

  updateStatus: (artifactId: string, request: UpdateArtifactStatusRequest, token: string | null) =>
    apiClient.patch<ArtifactSummary>(`/api/artifacts/${artifactId}/status`, request, token),

  answerClarification: (artifactId: string, request: ClarificationAnswerRequest, token: string | null) =>
    apiClient.post<ArtifactSummary>(`/api/artifacts/${artifactId}/clarification-answer`, request, token),

  /** v5 — accept an AI-suggested requirement: creates a new FR/NFR in Draft (still to be reviewed). BA/Admin. */
  acceptSuggestion: (suggestionId: string, version: number, token: string | null, options?: { note?: string; category?: string }) =>
    apiClient.post<AcceptSuggestionResult>(`/api/artifacts/${suggestionId}/suggestion/accept`, { version, ...options }, token),

  /** v5 — reject an AI-suggested requirement (a reason is required). BA/Admin. */
  rejectSuggestion: (suggestionId: string, version: number, reason: string, token: string | null) =>
    apiClient.post<ArtifactSummary>(`/api/artifacts/${suggestionId}/suggestion/reject`, { version, reason }, token),

  /** REAP-045 — confirm an NFR's target as it stands in `version`. BA/Reviewer, never the NFR's author. */
  confirmNfrTarget: (artifactId: string, version: number, token: string | null) =>
    apiClient.post<ArtifactSummary>(`/api/artifacts/${artifactId}/nfr-confirmation`, { version }, token),

  /**
   * User stories for one functional requirement, linked to it (Analysis: "Generate User Story" on its card). Only if
   * missing: a requirement that already has a user story gets none (empty result, no AI call).
   */
  generateUserStoriesForRequirement: (functionalRequirementArtifactId: string, token: string | null) =>
    apiClient.post<ArtifactSummary[]>(`/api/artifacts/${functionalRequirementArtifactId}/generate-user-stories`, {}, token),

  /** Always called with onlyIfMissing (Analysis bulk run and a requirement card's "Generate Acceptance Criteria"): a story that already has criteria is left alone (empty result). */
  generateAcceptanceCriteria: (userStoryArtifactId: string, token: string | null, options?: { onlyIfMissing?: boolean }) =>
    apiClient.post<ArtifactSummary[]>(
      `/api/artifacts/${userStoryArtifactId}/generate-acceptance-criteria${options?.onlyIfMissing ? '?onlyIfMissing=true' : ''}`,
      {},
      token,
    ),

  generateTestCases: (functionalRequirementArtifactId: string, token: string | null) =>
    apiClient.post<ArtifactSummary[]>(`/api/artifacts/${functionalRequirementArtifactId}/generate-test-cases`, {}, token),

  getRelationships: (artifactId: string, token: string | null) =>
    apiClient.get<ArtifactRelationship[]>(`/api/artifacts/${artifactId}/relationships`, token),

  /** REAP-046 — user story `storyId` depends on user story `dependsOnArtifactId`. BA/Admin only. */
  addDependency: (storyId: string, dependsOnArtifactId: string, token: string | null) =>
    apiClient.post<ArtifactRelationship>(`/api/artifacts/${storyId}/dependencies`, { dependsOnArtifactId }, token),

  removeDependency: (storyId: string, dependsOnArtifactId: string, token: string | null) =>
    apiClient.delete<void>(`/api/artifacts/${storyId}/dependencies/${dependsOnArtifactId}`, token),

  getVersions: (artifactId: string, token: string | null) =>
    apiClient.get<ArtifactVersion[]>(`/api/artifacts/${artifactId}/versions`, token),

  getReviews: (artifactId: string, token: string | null) =>
    apiClient.get<ArtifactReview[]>(`/api/artifacts/${artifactId}/reviews`, token),

  /** Comment-only review of the current version (e.g. a Developer's design review). Never approves or rejects. */
  addCommentReview: (artifactId: string, comment: string, token: string | null) =>
    apiClient.post<ArtifactReview>(`/api/artifacts/${artifactId}/reviews`, { comment }, token),
};
