import { ApiError, apiClient } from './client';
import type {
  AiPlanOperation,
  AiPlanResult,
  AnalyzeRequirementResult,
  ArtifactSummary,
  CreateRequirementSourceRequest,
  ExtractionStatus,
  GenerateAdditionalRequirementsResult,
  GenerateRequirementsResult,
  QualityFinding,
  RequirementSource,
  SrsChangeDecisionRequest,
  SrsChangeDecisionResult,
  SourceIdCoverage,
  SrsComparison,
  SrsDocumentVersions,
  SrsIncrementalPlan,
  SrsIncrementalStepResult,
  SrsVersionImpact,
} from './types';

const API_BASE_URL = import.meta.env.VITE_API_BASE_URL ?? 'http://localhost:5299';

export const requirementSourcesApi = {
  listForProject: (projectId: string, token: string | null) =>
    apiClient.get<RequirementSource[]>(`/api/projects/${projectId}/requirement-sources`, token),

  create: (projectId: string, request: CreateRequirementSourceRequest, token: string | null) =>
    apiClient.post<RequirementSource>(`/api/projects/${projectId}/requirement-sources`, request, token),

  // TXT only for now (see ADR-001 §4) — multipart upload, so it bypasses the JSON apiClient.
  upload: async (projectId: string, file: File, token: string | null): Promise<RequirementSource> => {
    const formData = new FormData();
    formData.append('file', file);

    const response = await fetch(`${API_BASE_URL}/api/projects/${projectId}/requirement-sources/upload`, {
      method: 'POST',
      headers: token ? { Authorization: `Bearer ${token}` } : undefined,
      body: formData,
    });

    if (!response.ok) {
      const text = await response.text().catch(() => '');
      throw new ApiError(response.status, text || response.statusText);
    }

    return (await response.json()) as RequirementSource;
  },

  // Returns the stored analysis (no AI call) when the source has one; regenerate analyses it again,
  // adding only questions that do not duplicate saved ones.
  analyze: (sourceId: string, token: string | null, regenerate = false) =>
    apiClient.post<AnalyzeRequirementResult>(
      `/api/requirement-sources/${sourceId}/analyze${regenerate ? '?regenerate=true' : ''}`,
      {},
      token,
    ),

  // The stored analysis, read without any AI call; undefined (204) when the source was never analysed.
  getAnalysis: (sourceId: string, token: string | null) =>
    apiClient.get<AnalyzeRequirementResult | undefined>(`/api/requirement-sources/${sourceId}/analysis`, token),

  // Dry run: how each configured AI provider would take this source. Contacts no AI provider.
  aiPlan: (sourceId: string, operation: AiPlanOperation, token: string | null) =>
    apiClient.get<AiPlanResult>(`/api/requirement-sources/${sourceId}/ai-plan?operation=${operation}`, token),

  // P0-4 — which requirement IDs in the source no saved, non-rejected FR/NFR cites. Read-only; refused
  // (403) to a user who may not read raw sources.
  sourceIdCoverage: (sourceId: string, token: string | null) =>
    apiClient.get<SourceIdCoverage>(`/api/requirement-sources/${sourceId}/source-id-coverage`, token),

  // The retained source text. Refused (403) to a user who may not read raw sources or is not a
  // member of the source's project.
  getById: (sourceId: string, token: string | null) =>
    apiClient.get<RequirementSource>(`/api/requirement-sources/${encodeURIComponent(sourceId)}`, token),

  // The kept original PDF/DOCX, as bytes, for the in-app viewer: fetched with the token, never through a
  // link, so it is never a URL a user could share or the browser could cache. 404 for a source with no
  // kept original (or in another project), 403 for a role that may not read raw sources.
  getOriginal: async (sourceId: string, token: string | null, signal?: AbortSignal): Promise<ArrayBuffer> => {
    const response = await fetch(`${API_BASE_URL}/api/requirement-sources/${encodeURIComponent(sourceId)}/original`, {
      headers: token ? { Authorization: `Bearer ${token}` } : undefined,
      cache: 'no-store',
      signal,
    });

    if (!response.ok) {
      const text = await response.text().catch(() => '');
      throw new ApiError(response.status, text || response.statusText);
    }

    return response.arrayBuffer();
  },

  // Keeps the PDF/DOCX of a source uploaded before originals were kept, so the viewer can show it.
  // 422 when the file's text is not the source's text (another document or version), 409 when the
  // source already has its original or was not uploaded as that type.
  attachOriginal: async (sourceId: string, file: File, token: string | null): Promise<RequirementSource> => {
    const formData = new FormData();
    formData.append('file', file);

    const response = await fetch(`${API_BASE_URL}/api/requirement-sources/${encodeURIComponent(sourceId)}/original`, {
      method: 'POST',
      headers: token ? { Authorization: `Bearer ${token}` } : undefined,
      body: formData,
    });

    if (!response.ok) {
      const text = await response.text().catch(() => '');
      throw new ApiError(response.status, text || response.statusText);
    }

    return (await response.json()) as RequirementSource;
  },

  // SRS versions — the document the source belongs to, with every version (oldest first). 403 for a role that
  // may not read raw sources; 404 for a source in another project.
  listVersions: (sourceId: string, token: string | null) =>
    apiClient.get<SrsDocumentVersions>(`/api/requirement-sources/${encodeURIComponent(sourceId)}/versions`, token),

  // A new version of that document. 409 when the file (or its text) is an existing version, or another version
  // is still waiting to be processed; the earlier versions are never changed.
  uploadVersion: async (sourceId: string, file: File, token: string | null): Promise<SrsDocumentVersions> => {
    const formData = new FormData();
    formData.append('file', file);

    const response = await fetch(`${API_BASE_URL}/api/requirement-sources/${encodeURIComponent(sourceId)}/versions`, {
      method: 'POST',
      headers: token ? { Authorization: `Bearer ${token}` } : undefined,
      body: formData,
    });

    if (!response.ok) {
      const text = await response.text().catch(() => '');
      throw new ApiError(response.status, text || response.statusText);
    }

    return (await response.json()) as SrsDocumentVersions;
  },

  // Phase 2: extracts the later version into staging and compares it with the project's requirements. Changes no
  // requirement. 409 when it cannot be started (already comparing, compared, withdrawn, or started at the same moment).
  processVersion: (versionId: string, token: string | null) =>
    apiClient.post<SrsComparison>(`/api/requirement-sources/${encodeURIComponent(versionId)}/process-version`, {}, token),

  // The stored comparison (read-only, no AI call).
  getComparison: (versionId: string, token: string | null) =>
    apiClient.get<SrsComparison>(`/api/requirement-sources/${encodeURIComponent(versionId)}/comparison`, token),

  // Phase 3: one decision on one change of a compared version. The requestId makes a repeat safe: the server answers it
  // with the decision it already made (replayed) instead of deciding twice.
  decideChange: (versionId: string, changeId: string, body: SrsChangeDecisionRequest, token: string | null) =>
    apiClient.post<SrsChangeDecisionResult>(
      `/api/requirement-sources/${encodeURIComponent(versionId)}/changes/${encodeURIComponent(changeId)}/decision`,
      body,
      token,
    ),

  // Phase 4: the downstream impact of a compared version's changes (read-only, no AI call).
  getVersionImpact: (versionId: string, token: string | null) =>
    apiClient.get<SrsVersionImpact>(`/api/requirement-sources/${encodeURIComponent(versionId)}/impact`, token),

  // Phase 4: what incremental generation would create, and what it leaves alone (read-only, no AI call).
  previewIncrementalGeneration: (versionId: string, token: string | null) =>
    apiClient.get<SrsIncrementalPlan>(`/api/requirement-sources/${encodeURIComponent(versionId)}/incremental-generation`, token),

  // Phase 4/5: runs one confirmed step of the previewed plan. requestId makes a repeat safe on any server instance: a repeat
  // of a completed request returns its original result (replayed) without an AI call.
  runIncrementalGenerationStep: (versionId: string, step: { stepKey: string; stepToken: string; requestId: string }, token: string | null) =>
    apiClient.post<SrsIncrementalStepResult>(
      `/api/requirement-sources/${encodeURIComponent(versionId)}/incremental-generation/steps`,
      { ...step, confirmed: true },
      token,
    ),

  // Withdraws a later version waiting to be processed (or whose processing failed). It is kept for the history.
  withdrawVersion: (versionId: string, reason: string | null, token: string | null) =>
    apiClient.post<SrsDocumentVersions>(
      `/api/requirement-sources/${encodeURIComponent(versionId)}/withdraw-version`,
      { reason },
      token,
    ),

  getClarificationQuestions: (sourceId: string, token: string | null) =>
    apiClient.get<ArtifactSummary[]>(`/api/requirement-sources/${sourceId}/clarification-questions`, token),

  // v6 — what the SRS states, what was extracted, what is missing or suggested, and whether to start extraction.
  extractionStatus: (sourceId: string, token: string | null) =>
    apiClient.get<ExtractionStatus>(`/api/requirement-sources/${sourceId}/extraction-status`, token),

  // Additional-requirements workflow — only after extraction, only when the person says yes / no.
  generateAdditionalRequirements: (sourceId: string, token: string | null) =>
    apiClient.post<GenerateAdditionalRequirementsResult>(`/api/requirement-sources/${sourceId}/additional-requirements/generate`, {}, token),

  declineAdditionalRequirements: (sourceId: string, token: string | null) =>
    apiClient.post<void>(`/api/requirement-sources/${sourceId}/additional-requirements/decline`, {}, token),

  generateRequirements: (sourceId: string, token: string | null) =>
    apiClient.post<GenerateRequirementsResult>(`/api/requirement-sources/${sourceId}/generate-requirements`, {}, token),

  generateUserStories: (sourceId: string, token: string | null) =>
    apiClient.post<ArtifactSummary[]>(`/api/requirement-sources/${sourceId}/generate-user-stories`, {}, token),

  generateBusinessRules: (sourceId: string, token: string | null) =>
    apiClient.post<ArtifactSummary[]>(`/api/requirement-sources/${sourceId}/generate-business-rules`, {}, token),

  analyzeQuality: (sourceId: string, token: string | null) =>
    apiClient.post<QualityFinding[]>(`/api/requirement-sources/${sourceId}/analyze-quality`, {}, token),

  generateDesign: (sourceId: string, token: string | null) =>
    apiClient.post<ArtifactSummary>(`/api/requirement-sources/${sourceId}/generate-design`, {}, token),

  generateDataEntities: (sourceId: string, token: string | null) =>
    apiClient.post<ArtifactSummary[]>(`/api/requirement-sources/${sourceId}/generate-data-entities`, {}, token),

  generateApiSpecs: (sourceId: string, token: string | null) =>
    apiClient.post<ArtifactSummary[]>(`/api/requirement-sources/${sourceId}/generate-api-specs`, {}, token),

  generateTasks: (sourceId: string, token: string | null) =>
    apiClient.post<ArtifactSummary[]>(`/api/requirement-sources/${sourceId}/generate-tasks`, {}, token),
};
