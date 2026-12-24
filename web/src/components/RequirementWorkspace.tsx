import { useEffect, useRef, useState, type ReactNode } from 'react';
import { createPortal } from 'react-dom';
import { glossary } from '../lib/glossary';
import { Link, useSearchParams } from 'react-router-dom';
import { phasePath } from '../lib/workAreas';
import { sectionForArtifactType } from '../lib/checkGuidance';
import { useAuth } from '../auth/AuthContext';
import { apiErrorText } from '../lib/errors';
import { readsRawSources } from '../lib/access';
import { planButtonHint } from '../lib/aiPlan';
import { requirementSourcesApi } from '../api/requirementSources';
import { artifactsApi } from '../api/artifacts';
import { traceabilityApi } from '../api/traceability';
import { useRegenerateConfirm } from '../hooks/useRegenerateConfirm';
import { countLinked, existingCountText } from '../lib/regenerateConfirm';
import {
  ARTIFACT_TYPE_VALUES,
  type AiPlanResult,
  type AnalyzeRequirementResult,
  type ArtifactSummary,
  type ClarificationQuestionData,
  type ExtractionStatus,
  type GenerateRequirementsResult,
  type QualityFinding,
  type RequirementSource,
  type SourceIdCoverage,
  type TraceabilityGaps,
  type TraceabilityRow,
} from '../api/types';
import { nfrTestRows, orphansAmong } from '../lib/traceabilityGaps';
import { artifactTypeName } from '../lib/lifecycleReview';
import { coverageNotice } from '../lib/sourceIdCoverage';
import { canGenerateDownstream } from '../lib/downstreamGeneration';
import {
  completionText,
  countStates,
  planBulkTestGeneration,
  progressText,
  runBulkTestGeneration,
  skippedText,
  startProgress,
  type BulkProgress,
  type BulkTestPlan,
} from '../lib/bulkTestGeneration';
import { planBulkCriteria, type BulkCriteriaPlan } from '../lib/bulkAcceptanceCriteria';
import { BulkCriteriaPanel } from './BulkCriteriaPanel';
import { NEEDS_STORY_HINT, criteriaFailureText, requirementNeeds, usableStories, type RequirementArtifactKind } from '../lib/requirementArtifacts';
import { RequirementArtifactActions, type RequirementGeneration } from './RequirementArtifactActions';
import { analysisCompletenessNotice, generationCompletenessNotice, type CompletenessNotice } from '../lib/completeness';
import { latestRequest, nextStamp, type DisclosureRequest } from '../lib/disclosure';
import { BUCKET_LABEL, bucketOf, type RequirementBucket } from '../lib/requirements';
import { apiResourceOf, byField, groupByRequirement, groupByValue, plural, statusSummary, type ArtifactGroup } from '../lib/grouping';
import { decisionRequest } from '../lib/artifactDecision';
import { decisionErrorText, decisionSuccessText, isStaleVersion, type DecisionKind, type DecisionOutcome } from '../lib/decisionFeedback';
import { ClarificationQuestionCard } from './ClarificationQuestionCard';
import { HeldForReviewSection } from './HeldForReviewSection';
import { heldForReviewItems } from '../lib/heldForReview';
import { ArtifactCard } from './ArtifactCard';
import { SuggestedRequirementCard } from './SuggestedRequirementCard';
import {
  AI_GENERATED_LABEL,
  additionalPanel,
  extractionRows,
  generationSummary,
  isAcceptanceSuggestion,
  isAcceptedSuggestion,
  isFunctionalSuggestion,
  kindCountLines,
  needsClarification,
  provenanceCounts,
  shouldAutoExtract,
  splitSuggestions,
  isProposedSuggestion,
  type AdditionalPanel,
} from '../lib/suggestions';
import { CollectionGroup, CollectionGroups, CollectionSection, GeneratedOverview, StatusCounts, type OverviewItem } from './GeneratedCollection';
import { EmptyState } from './ui/EmptyState';
import { AiRunPanel } from './AiRunPanel';
import { SrsVersionsPanel } from './SrsVersionsPanel';
import { isWorkingSource } from '../lib/srsVersions';
import { activeBulkRun, busyText, claimBulkRun } from '../lib/generationGate';
import { activeMissingRunLabel } from '../hooks/useMissingArtifacts';
import { onArtifactsGenerated } from '../hooks/useMissingArtifacts';
import { IconAlert, IconCheck, IconCheckCircle, IconChevronDown, IconDocument, IconInbox, IconLock, IconSparkles, IconUpload, IconX } from './icons';

/** Which SDLC phase's slice of the requirement pipeline to render. Each phase page mounts its own view. */
export type WorkspaceView = 'gathering' | 'analysis' | 'validation' | 'design' | 'development' | 'testing';

export function RequirementWorkspace({
  projectId,
  view,
  onChange,
  actionsSlot,
}: {
  projectId: string;
  view: WorkspaceView;
  onChange?: () => void;
  /**
   * Where the page wants this stage's top-level actions (Testing: "Generate all test cases" and its
   * progress) — an element at the top of the page, above page-level summaries. Omitted: rendered in place.
   */
  actionsSlot?: HTMLElement | null;
}) {
  const { token, hasRole } = useAuth();
  const canWrite = hasRole('Administrator') || hasRole('BusinessAnalyst');
  const canReview = canWrite || hasRole('Reviewer');
  // §4 — QA generates and manages test cases (the API allows QA to edit TestCase artifacts only).
  const canManageTests = canWrite || hasRole('QA');
  // S2 — a Developer's source list carries ids only (no text or file name); the raw input is not shown.
  const showRawInput = readsRawSources(hasRole);

  const [sources, setSources] = useState<RequirementSource[]>([]);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [newText, setNewText] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [uploadFile, setUploadFile] = useState<File | null>(null);

  const [analysis, setAnalysis] = useState<AnalyzeRequirementResult | null>(null);
  // P0-7 — the last Generate response (response-only completeness; gone on reload or source change).
  const [generation, setGeneration] = useState<GenerateRequirementsResult | null>(null);
  // v6 — what the SRS states vs what was extracted (GET .../extraction-status), for the selected source.
  const [extraction, setExtraction] = useState<{ sourceId: string; status: ExtractionStatus } | null>(null);
  // Sources whose automatic extraction was already started on this page: a failed one waits for Retry.
  const autoExtractTried = useRef<Set<string>>(new Set());
  const [extractError, setExtractError] = useState<string | null>(null);
  // Additional-requirements workflow: the error of the last generate request on this page (retry offered).
  const [additionalError, setAdditionalError] = useState<string | null>(null);
  const [questions, setQuestions] = useState<ArtifactSummary[]>([]);
  const [artifacts, setArtifacts] = useState<ArtifactSummary[]>([]);
  const [qualityFindings, setQualityFindings] = useState<QualityFinding[] | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  // One shared "generate again?" confirmation for every generation step below; shown only over saved artifacts.
  const { confirmRegenerate, regenerateDialog } = useRegenerateConfirm();
  // Read-only traceability links, used only to group generated items by their requirement.
  const [matrix, setMatrix] = useState<TraceabilityRow[] | null>(null);
  // NFR test coverage and work linked to no requirement (traceability-gaps); null when unavailable.
  const [gaps, setGaps] = useState<TraceabilityGaps | null>(null);
  // Requirements whose test-case generation succeeded in this session (used when links are unavailable).
  const [testsGeneratedFor, setTestsGeneratedFor] = useState<ReadonlySet<string>>(new Set());
  // "Generate all test cases": the last bulk run on this page (plan + per-requirement progress), and a
  // guard so a second click while one runs never starts another.
  const [bulkTests, setBulkTests] = useState<{ plan: BulkTestPlan; progress: BulkProgress } | null>(null);
  const bulkTestsActive = useRef(false);
  const [bulkTestsStarting, setBulkTestsStarting] = useState(false);
  // "Generate Missing Acceptance Criteria": the last run on this page (the source it ran for, its plan, per-story
  // progress and how many criteria it added), and a guard so a second click while one runs starts nothing.
  const [bulkCriteria, setBulkCriteria] = useState<{ sourceId: string; plan: BulkCriteriaPlan; progress: BulkProgress; created: number } | null>(null);
  const bulkCriteriaActive = useRef(false);
  const [bulkCriteriaStarting, setBulkCriteriaStarting] = useState(false);
  // Open-and-show requests: a section (overview jump) or a requirement group (after generating its tests).
  const [revealSection, setRevealSection] = useState<{ id: string; request: DisclosureRequest } | null>(null);
  const [revealGroup, setRevealGroup] = useState<{ key: string; request: DisclosureRequest } | null>(null);
  // Deep links from lifecycle guidance: ?source=<requirement source>&focus=<artifact id>, or ?section=<anchor>.
  const [params] = useSearchParams();
  const requestedSource = params.get('source');
  const requestedFocus = params.get('focus');
  const requestedSection = params.get('section');
  const [focus, setFocus] = useState<{ id: string; request: DisclosureRequest } | null>(null);
  // The source whose artifacts are currently loaded, so a deep link never acts on a previous source's list.
  const [loadedFor, setLoadedFor] = useState<string | null>(null);
  const handledLink = useRef<string | null>(null);
  // Dry-run AI plans for Analyze / Generate (estimates; no AI provider is contacted to make them).
  const [aiPlans, setAiPlans] = useState<{
    sourceId: string | null;
    analyze: AiPlanResult | null;
    generate: AiPlanResult | null;
    loading: boolean;
    failed: boolean;
  }>({ sourceId: null, analyze: null, generate: null, loading: false, failed: false });
  // Bumped after an Analyze / Generate run: a run can start a provider cool-down or add clarifications.
  const [planStamp, setPlanStamp] = useState(0);
  // P0-4 — the selected source's requirement-ID coverage, read from the server (the generate response
  // is not kept); null when it could not be read.
  const [coverage, setCoverage] = useState<{ sourceId: string | null; value: SourceIdCoverage | null }>({ sourceId: null, value: null });

  const selectedSource = sources.find((s) => s.id === selectedId) ?? null;
  // The source shown now, so a long bulk run refreshes the current tab rather than the one it started on.
  const selectedIdRef = useRef(selectedId);
  selectedIdRef.current = selectedId;

  // "Generate Missing Artifacts" (lifecycle checks) may add artifacts while this page is open: re-read the tab shown.
  useEffect(
    () =>
      onArtifactsGenerated(projectId, () => {
        const current = selectedIdRef.current;
        if (current) void loadDerived(current);
      }),
    // loadDerived reads the latest state through refs and setters; re-subscribing per render is unnecessary.
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [projectId],
  );
  // While a "Generate Missing …" run (from any checklist row or stage panel) runs on this project, a single generation
  // here could fill the same gap twice. Checked through the run itself: its label names the kinds it generates.
  const missingRunBlocks = () => {
    const label = activeMissingRunLabel(projectId);
    if (!label) return false;
    setError(busyText(label));
    return true;
  };

  const loadSources = async () => {
    try {
      // A later SRS version (V2, V3, …) is never a source to analyse on its own: it is listed in the document's
      // version history (SrsVersionsPanel) and processed only through the version workflow.
      const list = (await requirementSourcesApi.listForProject(projectId, token)).filter(isWorkingSource);
      setSources(list);
      if (!selectedId && list.length > 0) {
        setSelectedId(list.find((s) => s.id === requestedSource)?.id ?? list[0].id);
      }
    } catch (err) {
      setError(apiErrorText(err, 'Failed to load requirement sources.'));
    }
  };

  const loadDerived = async (sourceId: string) => {
    try {
      const [q, a, m, stored, g, ex] = await Promise.all([
        requirementSourcesApi.getClarificationQuestions(sourceId, token),
        artifactsApi.listForProject(projectId, token, { requirementSourceId: sourceId }),
        // Grouping is a presentation nicety: without the links the lists simply render ungrouped.
        traceabilityApi.getMatrix(projectId, token).catch(() => null),
        // The stored analysis (read-only, never calls the AI): revisiting a source shows it instead of
        // asking for a new run. Roles that may not read it simply get no summary.
        requirementSourcesApi.getAnalysis(sourceId, token).catch(() => undefined),
        // Like the matrix: without it NFR test cases are listed ungrouped and no unlinked-work notice is shown.
        traceabilityApi.getGaps(projectId, token).catch(() => null),
        // v6 — without it no extraction summary is shown and extraction does not start by itself.
        requirementSourcesApi.extractionStatus(sourceId, token).catch(() => null),
      ]);
      setExtraction(ex ? { sourceId, status: ex } : null);
      setQuestions(q);
      setAnalysis(stored ?? null);
      setArtifacts(a.filter((x) => x.artifactType !== ARTIFACT_TYPE_VALUES.ClarificationQuestion));
      setMatrix(m);
      setGaps(g);
      setLoadedFor(sourceId);
    } catch (err) {
      setError(apiErrorText(err, 'Failed to load requirement data.'));
    }
  };

  useEffect(() => {
    loadSources();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [projectId]);

  // A deep link to another source (e.g. following a second guidance link on the same page) switches to it.
  useEffect(() => {
    if (requestedSource && requestedSource !== selectedId && sources.some((s) => s.id === requestedSource)) {
      setSelectedId(requestedSource);
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [requestedSource, sources]);

  useEffect(() => {
    setAnalysis(null);
    setGeneration(null);
    setExtraction(null);
    setExtractError(null);
    setAdditionalError(null);
    setQualityFindings(null);
    setLoadedFor(null);
    if (selectedId) {
      loadDerived(selectedId);
    } else {
      setQuestions([]);
      setArtifacts([]);
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [selectedId]);

  // Clarifications (added, or answered - a new version) change what Generate must carry.
  const clarificationKey = questions.map((q) => `${q.id}:${q.currentVersion}`).join(',');
  const showsAiPlan = canWrite && view === 'analysis';

  useEffect(() => {
    if (!showsAiPlan || !selectedId) return;
    let cancelled = false;
    setAiPlans((prev) =>
      prev.sourceId === selectedId
        ? { ...prev, loading: true }
        : { sourceId: selectedId, analyze: null, generate: null, loading: true, failed: false },
    );
    Promise.allSettled([
      requirementSourcesApi.aiPlan(selectedId, 'analyze', token),
      requirementSourcesApi.aiPlan(selectedId, 'generate', token),
    ]).then(([analyze, generate]) => {
      if (cancelled) return;
      setAiPlans({
        sourceId: selectedId,
        analyze: analyze.status === 'fulfilled' ? analyze.value : null,
        generate: generate.status === 'fulfilled' ? generate.value : null,
        loading: false,
        failed: analyze.status === 'rejected' || generate.status === 'rejected',
      });
    });
    return () => {
      cancelled = true;
    };
  }, [showsAiPlan, selectedId, clarificationKey, planStamp, token]);

  const plansForSelected = aiPlans.sourceId === selectedId ? aiPlans : null;

  // Resolves to whether the action succeeded, so callers only show a success state after a real success.
  const runAction = async (key: string, fn: () => Promise<void>) => {
    setBusy(key);
    setError(null);
    try {
      await fn();
      onChange?.();
      return true;
    } catch (err) {
      // AI provider/validation failures and rejected status changes carry a user-facing explanation.
      setError(apiErrorText(err, 'Action failed. Please try again.'));
      return false;
    } finally {
      setBusy(null);
      if (key === 'analyze' || key === 'generate-requirements') setPlanStamp((n) => n + 1);
    }
  };

  const onCreateSource = () =>
    runAction('create-source', async () => {
      const created = await requirementSourcesApi.create(projectId, { sourceType: 1, rawText: newText }, token);
      setNewText('');
      await loadSources();
      setSelectedId(created.id);
    });

  const onUploadFile = () =>
    uploadFile &&
    runAction('upload-source', async () => {
      const created = await requirementSourcesApi.upload(projectId, uploadFile, token);
      setUploadFile(null);
      await loadSources();
      setSelectedId(created.id);
    });

  // A source that already has an analysis is only analysed again on an explicit, confirmed regenerate;
  // otherwise the server returns the stored analysis without calling the AI.
  const analysisDone = analysis !== null || questions.length > 0;
  const onAnalyze = async () => {
    if (!selectedId) return;
    const sourceId = selectedId;
    const regenerate = analysisDone;
    if (
      regenerate &&
      !(await confirmRegenerate({
        existing: 1,
        detail:
          'The source is sent to the AI again. Saved clarification questions, answers and reviews are kept unchanged; only new questions that do not duplicate saved ones are added.',
      }))
    ) {
      return;
    }
    if (selectedIdRef.current !== sourceId) return;
    return runAction('analyze', async () => {
      const result = await requirementSourcesApi.analyze(sourceId, token, regenerate);
      await loadDerived(sourceId);
      setAnalysis(result);
    });
  };

  const onAnswer = (artifactId: string, answer: string, notApplicable: boolean) =>
    runAction(`answer-${artifactId}`, async () => {
      await artifactsApi.answerClarification(artifactId, { answer, notApplicable }, token);
      if (selectedId) await loadDerived(selectedId);
    });

  // v6 — extraction of what the SRS states (FR, NFR, acceptance criteria), with AI suggestions kept apart.
  // Started by itself once the analysis is done (see the effect below), or by the button / Retry.
  const runExtraction = (auto: boolean) => {
    if (!selectedId) return;
    const sourceId = selectedId;
    if (auto) autoExtractTried.current.add(sourceId);
    setExtractError(null);
    return runAction('generate-requirements', async () => {
      setGeneration(null); // a failed run must not leave the previous run's notice showing
      try {
        const result = await requirementSourcesApi.generateRequirements(sourceId, token);
        setGeneration(result);
      } catch (err) {
        setExtractError(apiErrorText(err, 'Requirement extraction failed. Please try again.'));
        await loadDerived(sourceId);
        throw err;
      }
      await loadDerived(sourceId);
    });
  };
  // The button and Retry: asked first when this source already has extracted requirements or criteria.
  const onGenerateRequirements = async () => {
    if (!selectedId) return;
    const sourceId = selectedId;
    const extracted = functionalRequirements.length + nonFunctionalRequirements.length + sourceCriteria.length;
    if (!(await confirmRegenerate({ existing: extracted, detail: existingCountText(extracted, ['requirement or acceptance criterion', 'requirements and acceptance criteria']) }))) return;
    if (selectedIdRef.current !== sourceId) return;
    return runExtraction(false);
  };

  // Additional-requirements workflow — only when the person says yes; extraction is never repeated. A failure
  // keeps its message for the Retry panel; a retry or a second request never duplicates a suggestion.
  const onGenerateAdditional = async () => {
    if (!selectedId) return;
    const sourceId = selectedId;
    if (!(await confirmRegenerate({ existing: suggestions.length, detail: existingCountText(suggestions.length, ['AI-suggested requirement', 'AI-suggested requirements']) }))) return;
    if (selectedIdRef.current !== sourceId) return;
    setAdditionalError(null);
    return runAction('generate-additional', async () => {
      try {
        await requirementSourcesApi.generateAdditionalRequirements(sourceId, token);
      } catch (err) {
        setAdditionalError(apiErrorText(err, 'Generating additional requirements failed. Please try again.'));
        await loadDerived(sourceId);
        throw err;
      }
      await loadDerived(sourceId);
    });
  };

  // "No, continue with the extracted requirements": recorded on the server, nothing is generated.
  const onDeclineAdditional = () => {
    if (!selectedId) return;
    const sourceId = selectedId;
    setAdditionalError(null);
    return runAction('decline-additional', async () => {
      await requirementSourcesApi.declineAdditionalRequirements(sourceId, token);
      await loadDerived(sourceId);
    });
  };

  const extractionStatus = extraction && extraction.sourceId === selectedId ? extraction.status : null;
  useEffect(() => {
    if (!selectedId || loadedFor !== selectedId) return;
    if (shouldAutoExtract(extractionStatus, { canWrite, busy: busy !== null, alreadyTried: autoExtractTried.current.has(selectedId) })) {
      void runExtraction(true);
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [extractionStatus, selectedId, loadedFor, canWrite, busy]);

  // A source-level generation step: asked first when the source already has saved items of that kind.
  const runSourceGeneration = async (key: string, existing: number, noun: [string, string], generate: (sourceId: string) => Promise<unknown>) => {
    if (!selectedId || missingRunBlocks()) return;
    const sourceId = selectedId;
    if (!(await confirmRegenerate({ existing, detail: existingCountText(existing, noun) }))) return;
    if (selectedIdRef.current !== sourceId) return;
    return runAction(key, async () => {
      await generate(sourceId);
      await loadDerived(sourceId);
    });
  };

  const onGenerateStories = () =>
    runSourceGeneration('generate-stories', userStories.length, ['user story', 'user stories'], (id) => requirementSourcesApi.generateUserStories(id, token));

  const onGenerateBusinessRules = () =>
    runSourceGeneration('generate-rules', businessRules.length, ['business rule', 'business rules'], (id) => requirementSourcesApi.generateBusinessRules(id, token));

  const onAnalyzeQuality = () =>
    selectedId &&
    runAction('analyze-quality', async () => {
      const findings = await requirementSourcesApi.analyzeQuality(selectedId, token);
      setQualityFindings(findings);
    });

  // Per story / per requirement: what is saved is read at click time from the artifact's own links.
  const linkedCount = (artifactId: string, artifactType: number) => async () =>
    countLinked(await artifactsApi.getRelationships(artifactId, token), artifactType);

  // Generates acceptance criteria for every functional requirement of the selected source that has none, through
  // its user stories, one story at a time (?onlyIfMissing=true: a story that has criteria by then is left alone).
  // Coverage is re-read first, so a requirement with criteria - user-story ones or ones the SRS states - is never
  // given more. Nothing is overwritten, so there is no "generate again?" question; a failure is recorded and the
  // run continues with the next story.
  const onGenerateMissingCriteria = async () => {
    // Never alongside a requirement card's own criteria run: both could target the same user story.
    if (bulkCriteriaActive.current || !selectedId || [...reqGenActive.current].some((k) => k.endsWith('|criteria'))) return;
    const sourceId = selectedId;
    const release = claimBulkRun(projectId, 'Generate Missing Acceptance Criteria');
    if (!release) {
      setError(busyText(activeBulkRun(projectId) ?? 'Another generation run'));
      return;
    }
    bulkCriteriaActive.current = true;
    setBulkCriteriaStarting(true);
    setError(null);
    try {
      let plan: BulkCriteriaPlan;
      try {
        const [all, m] = await Promise.all([
          artifactsApi.listForProject(projectId, token),
          traceabilityApi.getMatrix(projectId, token).catch(() => null),
        ]);
        plan = planBulkCriteria(all.filter((a) => a.requirementSourceId === sourceId), all, m);
      } catch (err) {
        setError(apiErrorText(err, 'Could not read the requirements and their acceptance criteria. Please try again.'));
        return;
      } finally {
        setBulkCriteriaStarting(false);
      }
      const start = startProgress(plan.stories);
      setBulkCriteria({ sourceId, plan, progress: start, created: 0 });
      if (plan.stories.length === 0) return;
      let created = 0;
      await runBulkTestGeneration(
        start,
        async (storyId) => {
          const result = await artifactsApi.generateAcceptanceCriteria(storyId, token, { onlyIfMissing: true });
          created += Array.isArray(result) ? result.length : 0;
        },
        (progress) => setBulkCriteria({ sourceId, plan, progress, created }),
        (err) => apiErrorText(err, 'Generation failed.'),
        async (_id, succeeded) => {
          if (succeeded && selectedIdRef.current === sourceId) await loadDerived(sourceId);
        },
      );
      onChange?.();
    } finally {
      bulkCriteriaActive.current = false;
      release();
    }
  };

  // Retries one failed story of the last run (same onlyIfMissing request), without re-running the others.
  const onRetryCriteria = (storyId: string) =>
    runAction(`generate-ac-${storyId}`, async () => {
      const result = await artifactsApi.generateAcceptanceCriteria(storyId, token, { onlyIfMissing: true });
      const added = Array.isArray(result) ? result.length : 0;
      setBulkCriteria((prev) =>
        prev && {
          ...prev,
          created: prev.created + added,
          progress: {
            ...prev.progress,
            items: prev.progress.items.map((i) => (i.id === storyId ? { ...i, state: 'succeeded' as const, error: undefined } : i)),
          },
        },
      );
      if (selectedId) await loadDerived(selectedId);
      onChange?.();
    });

  // A functional requirement card's "Generate User Story" / "Generate Acceptance Criteria": only the missing artifact,
  // only for that requirement, linked to it (stories: POST .../generate-user-stories; criteria: the requirement's user
  // stories through the existing per-story request). Both are "only if missing" on the server, so nothing existing is
  // changed or duplicated and nothing is approved - hence no "generate again?" question. One run per requirement and
  // kind at a time; a failure keeps its message and offers Retry, which generates only what is still missing.
  const [reqGen, setReqGen] = useState<Record<string, RequirementGeneration>>({});
  const reqGenActive = useRef<Set<string>>(new Set());
  const reqGenKey = (frId: string, kind: RequirementArtifactKind) => `${frId}|${kind}`;
  const reqGenRunning = (kind: RequirementArtifactKind) => Object.entries(reqGen).some(([k, g]) => k.endsWith(`|${kind}`) && g.state === 'running');
  const onGenerateForRequirement = async (fr: ArtifactSummary, kind: RequirementArtifactKind) => {
    const key = reqGenKey(fr.id, kind);
    if (reqGenActive.current.has(key) || !selectedId) return;
    const sourceId = selectedId;
    const previous = reqGen[key];
    reqGenActive.current.add(key);
    const set = (g: RequirementGeneration) => setReqGen((prev) => ({ ...prev, [key]: g }));
    set({ state: 'running' });
    const failedText = kind === 'story' ? 'Generating the user story failed. Please try again.' : 'Generating acceptance criteria failed. Please try again.';
    const created: ArtifactSummary[] = [];
    try {
      let alreadyCovered = false;
      if (kind === 'story') {
        const result = await artifactsApi.generateUserStoriesForRequirement(fr.id, token);
        if (Array.isArray(result)) created.push(...result);
      } else {
        // Coverage is re-read at click time, so criteria added meanwhile (another tab, a bulk run) are never duplicated.
        const [all, m] = await Promise.all([artifactsApi.listForProject(projectId, token), traceabilityApi.getMatrix(projectId, token)]);
        const current = all.find((a) => a.id === fr.id) ?? fr;
        const needs = requirementNeeds(current, all, m);
        if (!needs) {
          set({ state: 'failed', error: `${fr.code} can no longer be generated for: it is rejected or retired, or its links could not be read.` });
          return;
        }
        if (needs.criteria === 'needs-story') {
          set({ state: 'failed', error: NEEDS_STORY_HINT });
          return;
        }
        // A Retry after a partial run: the requirement already counts as covered, so every usable story is sent
        // again and the server ("only if missing") generates only for the ones still without criteria.
        const retry = previous?.state === 'failed' && !!previous.retryable;
        const targets = needs.criteria === 'missing' ? needs.criteriaStories : retry ? usableStories(current, all, m) : [];
        alreadyCovered = needs.criteria === 'present' && !retry;
        // One story failing does not stop the others; what each saves is kept and never generated again.
        const failures: { code: string; error: string }[] = [];
        for (const story of targets) {
          try {
            const result = await artifactsApi.generateAcceptanceCriteria(story.id, token, { onlyIfMissing: true });
            if (Array.isArray(result)) created.push(...result);
          } catch (err) {
            failures.push({ code: story.code, error: apiErrorText(err, 'the request did not complete (for example a timeout or a lost connection).') });
          }
        }
        if (failures.length > 0) {
          set({ state: 'failed', retryable: true, created: [...created], error: criteriaFailureText(created, failures) });
          if (created.length > 0) onChange?.();
          return;
        }
      }
      set({ state: 'done', created, alreadyCovered });
      onChange?.();
    } catch (err) {
      set({ state: 'failed', retryable: true, created: [...created], error: apiErrorText(err, failedText) });
      if (created.length > 0) onChange?.();
    } finally {
      reqGenActive.current.delete(key);
      // What was saved - all of it, or part of it before a failure - shows in its section, and the card's
      // missing-artifact check is recalculated from the fresh links.
      if (selectedIdRef.current === sourceId) await loadDerived(sourceId);
    }
  };

  const onGenerateTestCases = async (functionalRequirementId: string) => {
    if (missingRunBlocks()) return;
    if (
      !(await confirmRegenerate({
        existing: linkedCount(functionalRequirementId, ARTIFACT_TYPE_VALUES.TestCase),
        detail: 'This requirement already has test cases. Existing test cases are kept; only new ones are added.',
      }))
    )
      return;
    const succeeded = await runAction(`generate-tc-${functionalRequirementId}`, async () => {
      await artifactsApi.generateTestCases(functionalRequirementId, token);
      if (selectedId) await loadDerived(selectedId);
    });
    if (succeeded) {
      setTestsGeneratedFor((prev) => new Set(prev).add(functionalRequirementId));
      setRevealGroup({ key: functionalRequirementId, request: { stamp: nextStamp(), open: true } });
      // A retried requirement from a bulk run now counts as generated in that run's summary.
      setBulkTests((prev) =>
        prev && {
          ...prev,
          progress: {
            ...prev.progress,
            items: prev.progress.items.map((i) => (i.id === functionalRequirementId ? { ...i, state: 'succeeded' as const, error: undefined } : i)),
          },
        },
      );
    }
  };

  // Generates test cases for every requirement in the project that has none yet, one at a time, through the
  // same endpoint as each row's button. Coverage is re-read first so requirements with tests are never
  // given a second set; a failure is recorded and the run continues with the next requirement.
  const onGenerateAllTestCases = async () => {
    if (bulkTestsActive.current) return;
    const release = claimBulkRun(projectId, 'Generate all test cases');
    if (!release) {
      setError(busyText(activeBulkRun(projectId) ?? 'Another generation run'));
      return;
    }
    bulkTestsActive.current = true;
    setBulkTestsStarting(true);
    setError(null);
    try {
      let plan: BulkTestPlan;
      try {
        const [all, m, g] = await Promise.all([
          artifactsApi.listForProject(projectId, token),
          traceabilityApi.getMatrix(projectId, token).catch(() => null),
          traceabilityApi.getGaps(projectId, token).catch(() => null),
        ]);
        plan = planBulkTestGeneration(all, m, g);
      } catch (err) {
        setError(apiErrorText(err, 'Could not read the project requirements. Please try again.'));
        return;
      } finally {
        setBulkTestsStarting(false);
      }
      const start = startProgress(plan.eligible);
      setBulkTests({ plan, progress: start });
      if (plan.eligible.length === 0) return;
      await runBulkTestGeneration(
        start,
        async (id) => {
          await artifactsApi.generateTestCases(id, token);
        },
        (progress) => setBulkTests({ plan, progress }),
        (err) => apiErrorText(err, 'Generation failed.'),
        async (id, succeeded) => {
          if (!succeeded) return;
          setTestsGeneratedFor((prev) => new Set(prev).add(id));
          const current = selectedIdRef.current;
          if (current) await loadDerived(current);
        },
      );
      onChange?.();
    } finally {
      bulkTestsActive.current = false;
      release();
    }
  };

  const onGenerateDesign = () =>
    runSourceGeneration('generate-design', designArtifacts.length, ['solution design', 'solution designs'], (id) => requirementSourcesApi.generateDesign(id, token));

  const onGenerateDataEntities = () =>
    runSourceGeneration('generate-data-entities', dataEntities.length, ['data entity', 'data entities'], (id) => requirementSourcesApi.generateDataEntities(id, token));

  const onGenerateApiSpecs = () =>
    runSourceGeneration('generate-api-specs', apiSpecifications.length, ['API spec', 'API specs'], (id) => requirementSourcesApi.generateApiSpecs(id, token));

  const onGenerateTasks = () =>
    runSourceGeneration('generate-tasks', implementationTasks.length, ['implementation task', 'implementation tasks'], (id) => requirementSourcesApi.generateTasks(id, token));

  // §24 — a review decision, with the reviewer's comment (the reason, for a rejection) recorded on it.
  // Resolves to the outcome, which the card shows beside its own Approve/Reject buttons (the workspace
  // banner is out of view when the card is far down the page). On success the card's status changes
  // straight from the API response, then the lists refresh for the knock-on effects (traceability, gaps).
  // On failure nothing changes, so the reviewer can retry; the comment is kept.
  // S1 — made on the version the card showed; a 409 (changed since) reloads the list so the card shows
  // the latest version to decide on.
  const decideArtifact = async (id: string, status: number, comment: string | undefined, version: number): Promise<DecisionOutcome> => {
    const kind: DecisionKind = status === 3 ? 'approve' : 'reject';
    setBusy(`${kind}-${id}`);
    try {
      const updated = await artifactsApi.updateStatus(id, decisionRequest(status, comment, version), token);
      setArtifacts((list) =>
        list.map((a) =>
          a.id === id && typeof updated?.status === 'number'
            ? { ...a, status: updated.status, currentVersion: updated.currentVersion, approvedVersion: updated.approvedVersion, updatedAt: updated.updatedAt }
            : a,
        ),
      );
      onChange?.();
      if (selectedId) void loadDerived(selectedId);
      return { ok: true, message: decisionSuccessText(kind, updated?.currentVersion ?? version) };
    } catch (err) {
      if (isStaleVersion(err) && selectedId) void loadDerived(selectedId);
      return { ok: false, message: decisionErrorText(err, kind) };
    } finally {
      setBusy(null);
    }
  };

  const onApprove = (id: string, comment: string | undefined, version: number) => decideArtifact(id, 3, comment, version); // 3 = Approved
  const onReject = (id: string, comment: string | undefined, version: number) => decideArtifact(id, 4, comment, version); // 4 = Rejected

  // §24 workflow moves other than approve/reject (submit for review, return to draft, reopen).
  const onChangeStatus = (id: string, status: number) =>
    runAction(`status-${id}`, async () => {
      await artifactsApi.updateStatus(id, { status }, token);
      if (selectedId) await loadDerived(selectedId);
    });

  const functionalRequirements = artifacts.filter((a) => a.artifactType === ARTIFACT_TYPE_VALUES.FunctionalRequirement);
  const nonFunctionalRequirements = artifacts.filter((a) => a.artifactType === ARTIFACT_TYPE_VALUES.NonFunctionalRequirement);
  const businessRules = artifacts.filter((a) => a.artifactType === ARTIFACT_TYPE_VALUES.BusinessRule);
  const userStories = artifacts.filter((a) => a.artifactType === ARTIFACT_TYPE_VALUES.UserStory);
  const acceptanceCriteria = artifacts.filter((a) => a.artifactType === ARTIFACT_TYPE_VALUES.AcceptanceCriterion);
  // v6 — acceptance criteria the SRS states (or accepted suggestions), never mixed with user-story criteria.
  const sourceCriteria = artifacts.filter((a) => a.artifactType === ARTIFACT_TYPE_VALUES.RequirementAcceptanceCriterion);
  const designArtifacts = artifacts.filter((a) => a.artifactType === ARTIFACT_TYPE_VALUES.DesignArtifact);
  const dataEntities = artifacts.filter((a) => a.artifactType === ARTIFACT_TYPE_VALUES.DataEntity);
  const apiSpecifications = artifacts.filter((a) => a.artifactType === ARTIFACT_TYPE_VALUES.ApiSpecification);
  const implementationTasks = artifacts.filter((a) => a.artifactType === ARTIFACT_TYPE_VALUES.ImplementationTask);
  const testCases = artifacts.filter((a) => a.artifactType === ARTIFACT_TYPE_VALUES.TestCase);
  // v5 — AI-suggested requirements: never requirements until accepted, so kept out of every list above.
  const allSuggestions = artifacts.filter((a) => a.artifactType === ARTIFACT_TYPE_VALUES.SuggestedRequirement);
  // Items the SRS proposes but has not built are listed apart: neither extracted requirements nor AI suggestions.
  const proposedItems = allSuggestions.filter(isProposedSuggestion);
  const suggestions = allSuggestions.filter((s) => !isProposedSuggestion(s));
  const suggestionGroups = splitSuggestions(suggestions);
  const requirementOrigins = provenanceCounts([...functionalRequirements, ...nonFunctionalRequirements]);
  // Extracted from the SRS (or made before provenance was tracked) vs added by accepting an AI suggestion:
  // shown in separate sections, so nothing AI-generated is ever listed as stated by the SRS.
  const extractedFrs = functionalRequirements.filter((a) => !isAcceptedSuggestion(a));
  const extractedNfrs = nonFunctionalRequirements.filter((a) => !isAcceptedSuggestion(a));
  const extractedCriteria = sourceCriteria.filter((a) => !isAcceptedSuggestion(a));
  const acceptedGenerated = [...functionalRequirements, ...nonFunctionalRequirements, ...sourceCriteria].filter(isAcceptedSuggestion);
  // Pending AI suggestions by section: additions by type, and those questioning a stated requirement.
  const pendingAdditions = suggestionGroups.pending.filter((s) => !needsClarification(s));
  const generatedFr = pendingAdditions.filter(isFunctionalSuggestion);
  const generatedNfr = pendingAdditions.filter((s) => !isFunctionalSuggestion(s) && !isAcceptanceSuggestion(s));
  const generatedAc = pendingAdditions.filter(isAcceptanceSuggestion);
  const unclearSuggestions = suggestionGroups.pending.filter(needsClarification);

  // P0-4 — re-read the coverage whenever the source's FRs/NFRs change (generated, edited, approved or
  // rejected). Only for users who may read raw sources; the server refuses anyone else.
  const coverageKey = [...functionalRequirements, ...nonFunctionalRequirements]
    .map((a) => `${a.id}:${a.currentVersion}:${a.status}`)
    .join(',');
  useEffect(() => {
    if (!showRawInput || !selectedId || loadedFor !== selectedId) return;
    let cancelled = false;
    requirementSourcesApi
      .sourceIdCoverage(selectedId, token)
      .then((value) => !cancelled && setCoverage({ sourceId: selectedId, value }))
      .catch(() => !cancelled && setCoverage({ sourceId: selectedId, value: null }));
    return () => {
      cancelled = true;
    };
  }, [showRawInput, selectedId, loadedFor, coverageKey, token]);
  const coverageForSelected = coverage.sourceId === selectedId ? coverageNotice(coverage.value) : null;
  const analysisCompleteness = analysisCompletenessNotice(analysis);
  const generationCompleteness = generationCompletenessNotice(generation);

  const openQuestionCount = questions.filter((q) => (q.data as { clarificationStatus?: string }).clarificationStatus === 'Open').length;

  const needsFr = functionalRequirements.length === 0;
  const needsFrHint = needsFr ? 'Generate functional requirements first' : undefined;

  const isGathering = view === 'gathering';
  // This stage's artifacts that trace to no requirement (generated when no cited code could be linked).
  const stageTypes: Record<WorkspaceView, number[]> = {
    gathering: [],
    analysis: [ARTIFACT_TYPE_VALUES.BusinessRule, ARTIFACT_TYPE_VALUES.UserStory, ARTIFACT_TYPE_VALUES.AcceptanceCriterion],
    validation: [],
    design: [ARTIFACT_TYPE_VALUES.DataEntity, ARTIFACT_TYPE_VALUES.ApiSpecification],
    development: [ARTIFACT_TYPE_VALUES.ImplementationTask],
    testing: [ARTIFACT_TYPE_VALUES.TestCase],
  };
  const unlinked = orphansAmong(gaps, artifacts.map((a) => a.id)).filter((o) => stageTypes[view].includes(o.artifactType));
  const phaseArtifactCount =
    view === 'analysis'
      ? functionalRequirements.length + nonFunctionalRequirements.length + sourceCriteria.length + allSuggestions.length + businessRules.length + userStories.length + acceptanceCriteria.length
      : view === 'design'
        ? designArtifacts.length + dataEntities.length + apiSpecifications.length
        : view === 'development'
          ? implementationTasks.length
          : view === 'testing'
            ? testCases.length
            : 0;

  const onArtifactSaved = () => {
    if (selectedId) loadDerived(selectedId);
    // Lets page-level summaries (e.g. Testing's QA results) reload after an edit or a recorded result.
    onChange?.();
  };

  // Presentation-only groupings, built from payload fields and the existing traceability links.
  const frGroups = groupByValue(extractedFrs, byField('actor'), 'No actor specified');
  const nfrGroups = groupByValue(extractedNfrs, byField('category'), 'Uncategorized');
  const ruleGroups = groupByRequirement(businessRules, functionalRequirements, matrix, 'businessRules');
  const storyGroups = groupByRequirement(userStories, functionalRequirements, matrix, 'userStories');
  const criteriaGroups = groupByRequirement(acceptanceCriteria, functionalRequirements, matrix, 'acceptanceCriteria');
  const apiGroups = groupByValue(apiSpecifications, apiResourceOf, 'Other routes');
  const taskGroups =
    groupByRequirement(implementationTasks, functionalRequirements, matrix, 'implementationTasks') ??
    groupByValue(implementationTasks, byField('taskType'), 'Other');
  const taskGroupedByType = taskGroups !== null && !taskGroups.some((g) => g.requirementId);
  // Testing lists every requirement (for QA, including those without tests yet) so generation happens in place.
  // Test cases verify functional and non-functional requirements alike; NFR rows come from traceability-gaps.
  const testRequirements = [...functionalRequirements, ...nonFunctionalRequirements];
  const testGroups = groupByRequirement(testCases, testRequirements, matrix ? [...matrix, ...nfrTestRows(gaps)] : null, 'testCases', {
    includeEmpty: canManageTests,
  });
  const coveredRequirements = testGroups ? testGroups.filter((g) => g.requirementId && g.items.length > 0).length : 0;

  const reveal = (id: string) => (revealSection?.id === id ? revealSection.request : null);
  const jumpTo = (id: string) => {
    setRevealSection({ id, request: { stamp: nextStamp(), open: true } });
    const reduceMotion = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches;
    requestAnimationFrame(() => document.getElementById(id)?.scrollIntoView({ behavior: reduceMotion ? 'auto' : 'smooth', block: 'start' }));
  };
  const overview = (items: OverviewItem[]) => <GeneratedOverview items={items.filter((i) => i.count > 0)} onJump={jumpTo} />;

  // Act on a guidance deep link once, after the requested source's artifacts have loaded: open the
  // artifact's section, group and card (the card scrolls itself into view and is highlighted), or
  // scroll to the requested section. A target not in this list (e.g. not visible to this user) is ignored.
  useEffect(() => {
    if (!requestedFocus && !requestedSection) return;
    if (!selectedId || loadedFor !== selectedId) return;
    if (requestedSource && requestedSource !== selectedId && sources.some((s) => s.id === requestedSource)) return;
    const link = `${selectedId}|${requestedFocus ?? ''}|${requestedSection ?? ''}`;
    if (handledLink.current === link) return;
    handledLink.current = link;

    const target = requestedFocus ? artifacts.find((a) => a.id === requestedFocus) : undefined;
    if (target) {
      const request = { stamp: nextStamp(), open: true };
      setFocus({ id: target.id, request });
      const section = isAcceptedSuggestion(target) ? 'sec-accepted-generated' : sectionForArtifactType(target.artifactType);
      if (section) setRevealSection({ id: section, request });
      return;
    }

    if (requestedSection) {
      // Some anchors (conflicts, quality) render in panels that load on their own; retry briefly.
      const reduceMotion = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches;
      const timers = [0, 400, 1200].map((delay) =>
        window.setTimeout(() => {
          const el = document.getElementById(requestedSection);
          if (el && !el.dataset.guidanceScrolled) {
            el.dataset.guidanceScrolled = '1';
            setRevealSection({ id: requestedSection, request: { stamp: nextStamp(), open: true } });
            el.scrollIntoView({ behavior: reduceMotion ? 'auto' : 'smooth', block: 'start' });
          }
        }, delay),
      );
      return () => timers.forEach((t) => window.clearTimeout(t));
    }
  }, [requestedFocus, requestedSection, requestedSource, selectedId, loadedFor, artifacts, sources]);

  const reviewProps = { canReview, canEdit: canWrite, token, onApprove, onReject, onChangeStatus, onSaved: onArtifactSaved, focus };
  // Opens a generated artifact in its own section and brings its card into view (the guidance-link focus).
  const showArtifact = (a: ArtifactSummary) => {
    const request = { stamp: nextStamp(), open: true };
    setFocus({ id: a.id, request });
    const section = sectionForArtifactType(a.artifactType);
    if (section) setRevealSection({ id: section, request });
  };
  // Analysis, Business Analyst / Administrator only (the generation endpoints' roles): each functional requirement
  // card offers to generate what it is missing, from the artifacts and links on screen.
  const requirementActions =
    view === 'analysis' && canWrite && loadedFor === selectedId
      ? (a: ArtifactSummary) =>
          a.artifactType === ARTIFACT_TYPE_VALUES.FunctionalRequirement ? (
            <RequirementArtifactActions
              code={a.code}
              needs={requirementNeeds(a, artifacts, matrix)}
              generation={{ story: reqGen[reqGenKey(a.id, 'story')], criteria: reqGen[reqGenKey(a.id, 'criteria')] }}
              blocked={{
                story: busy === 'generate-stories' ? 'User stories are being generated for the whole source.' : undefined,
                criteria: bulkCriteriaRunning ? 'Generate Missing Acceptance Criteria is running.' : undefined,
              }}
              onGenerate={(kind) => void onGenerateForRequirement(a, kind)}
              onShow={showArtifact}
            />
          ) : null
      : undefined;
  // `done` — how many items this step has already produced for the source; shown as a completed state.
  // The button stays usable: running it again calls the generator again, exactly as before.
  const generateButton = (key: string, label: string, busyLabel: string, run: () => unknown, disabled: boolean, primary = false, hint?: string, done = 0) => {
    const running = busy === key;
    const isDone = done > 0 && !running;
    return (
      <button
        type="button"
        className={`btn ${primary && !isDone ? 'btn-primary' : 'btn-secondary'} btn-sm${isDone ? ' btn-done' : ''}`}
        disabled={running || disabled}
        aria-busy={running || undefined}
        onClick={run}
        title={hint ?? (isDone ? `${done} already generated for this source. Running it again calls the AI generator again.` : undefined)}
      >
        {running ? <span className="btn-spinner" aria-hidden="true" /> : isDone ? <IconCheck width={14} height={14} /> : primary && <IconSparkles width={14} height={14} />}
        {running ? busyLabel : label}
        {isDone && <span className="btn-count">{done}</span>}
      </button>
    );
  };

  const bulkTestsRunning = bulkTestsStarting || bulkTests?.progress.running === true;
  const bulkCriteriaRunning = bulkCriteriaStarting || bulkCriteria?.progress.running === true;
  // Acceptance-criteria coverage of the selected source's FRs, from the data on screen (re-read at click time).
  const criteriaPlan = loadedFor === selectedId && matrix ? planBulkCriteria(functionalRequirements, artifacts, matrix) : null;
  // Test-case generation for one requirement: Generate → Generating… → ✓ Generated (+ Generate more, which adds another set).
  const testGenerateActions = (frId: string, generated: boolean) => {
    const fr = testRequirements.find((a) => a.id === frId);
    if (fr && !canGenerateDownstream(fr.status)) return null;
    const key = `generate-tc-${frId}`;
    const bulkItem = bulkTests?.progress.items.find((i) => i.id === frId);
    if (busy === key || bulkItem?.state === 'running') {
      return (
        <button type="button" className="btn btn-secondary btn-sm" disabled aria-busy="true">
          <span className="btn-spinner" aria-hidden="true" />
          Generating…
        </button>
      );
    }
    if (bulkItem?.state === 'pending' && bulkTestsRunning) {
      return <span className="gen-queued">Queued</span>;
    }
    if (bulkItem?.state === 'failed' && !generated) {
      return (
        <>
          <span className="gen-failed" title={bulkItem.error}>
            <IconX width={13} height={13} /> Generation failed
          </span>
          <button type="button" className="btn btn-secondary btn-sm" disabled={bulkTestsRunning || busy !== null} onClick={() => onGenerateTestCases(frId)}>
            Retry
          </button>
        </>
      );
    }
    if (generated) {
      return (
        <>
          <span className="gen-done" role="status">
            <IconCheck width={13} height={13} /> Test cases generated
          </span>
          <button
            type="button"
            className="btn btn-ghost btn-sm"
            disabled={bulkTestsRunning}
            onClick={() => onGenerateTestCases(frId)}
            title="Generates an additional set of AI test cases for this requirement. Existing test cases are kept."
          >
            Generate more
          </button>
        </>
      );
    }
    return (
      <button type="button" className="btn btn-secondary btn-sm" disabled={bulkTestsRunning} onClick={() => onGenerateTestCases(frId)}>
        <IconSparkles width={14} height={14} />
        Generate test cases
      </button>
    );
  };

  // Testing's top-level action. Shown at the top of the page (actionsSlot) when the page provides one.
  const testsLoading = selectedId !== null && loadedFor !== selectedId;
  const testActions = canManageTests && view === 'testing' && (
    <div className="req-pipeline" id="sec-generate-all-tests">
      <PipelineStep n={1} title="Generate test cases">
        <button
          type="button"
          className={`btn ${!testsLoading && testRequirements.length > coveredRequirements ? 'btn-primary' : 'btn-secondary'} btn-sm`}
          disabled={bulkTestsRunning || testsLoading || needsFr || (busy?.startsWith('generate-tc-') ?? false)}
          aria-busy={bulkTestsRunning || undefined}
          onClick={onGenerateAllTestCases}
          title={
            testsLoading
              ? 'Loading the requirements…'
              : needsFrHint ??
                'Generates test cases for every requirement in this project that has none yet, one at a time, with the same generator as each requirement’s button. Requirements that already have test cases are skipped.'
          }
        >
          {bulkTestsRunning ? <span className="btn-spinner" aria-hidden="true" /> : <IconSparkles width={14} height={14} />}
          {bulkTestsRunning ? 'Generating…' : 'Generate all test cases'}
        </button>
        {testsLoading && !bulkTestsRunning && <span className="muted bulk-tc-loading">Loading requirements…</span>}
      </PipelineStep>
      {bulkTests && <BulkTestStatus plan={bulkTests.plan} progress={bulkTests.progress} />}
    </div>
  );

  return (
    <div className="req">
      {regenerateDialog}
      {actionsSlot && testActions && createPortal(testActions, actionsSlot)}
      {error && (
        <div className="alert alert-danger req-alert" role="alert">
          <IconAlert width={16} height={16} />
          <span>{error}</span>
        </div>
      )}

      {isGathering && canWrite && (
        <div className="req-intake">
          <div className="intake-head">
            <h3>Add your requirements</h3>
            <p>Upload your Software Requirements Specification (SRS), or paste notes. The original text is kept exactly as you add it.</p>
          </div>
          <div className="intake-options">
            <div className="intake-option intake-upload">
              <h4>
                <IconUpload width={16} height={16} aria-hidden="true" /> Upload a document
              </h4>
              <p className="intake-formats">Supported formats: PDF (.pdf), Word (.docx) and plain text (.txt).</p>
              <div className="req-upload">
                <label className="btn btn-secondary req-file-btn">
                  <IconUpload width={15} height={15} />
                  {uploadFile ? 'Change file' : 'Choose file'}
                  <input
                    type="file"
                    accept=".txt,.pdf,.docx"
                    onChange={(e) => setUploadFile(e.target.files?.[0] ?? null)}
                  />
                </label>
                <span className="req-file-name" title={uploadFile?.name}>
                  {uploadFile ? uploadFile.name : 'No file chosen'}
                </span>
                <button
                  type="button"
                  className="btn btn-primary"
                  disabled={!uploadFile || busy === 'upload-source'}
                  onClick={onUploadFile}
                >
                  {busy === 'upload-source' ? 'Uploading…' : 'Upload'}
                </button>
              </div>
            </div>
            <div className="intake-option">
              {/* Plain textarea, not a rich-text editor — intentional (PDF §6), not an oversight.
                  This raw text is sent to the LLM as a flat string either way, so WYSIWYG
                  formatting would be stored and displayed but never consumed by the pipeline. */}
              <label className="field">
                <span className="field-label intake-label">
                  <IconDocument width={16} height={16} aria-hidden="true" /> Or paste text
                </span>
                <textarea
                  className="req-textarea"
                  value={newText}
                  onChange={(e) => setNewText(e.target.value)}
                  rows={4}
                  placeholder="Paste stakeholder notes, an email thread, or a rough brief…"
                />
              </label>
              <div className="req-intake-actions">
                <button
                  type="button"
                  className="btn btn-secondary"
                  disabled={!newText.trim() || busy === 'create-source'}
                  onClick={onCreateSource}
                >
                  {busy === 'create-source' ? 'Saving…' : 'Add requirement source'}
                </button>
              </div>
            </div>
          </div>
        </div>
      )}

      {sources.length === 0 && (
        <EmptyState
          icon={<IconInbox width={20} height={20} />}
          title={isGathering ? 'No requirement sources yet' : 'No requirements yet'}
          description={
            isGathering
              ? canWrite
                ? 'Paste notes or upload a document above. Every later lifecycle stage — Analysis, Design and beyond — builds on this raw input.'
                : 'A business analyst needs to add a requirement source before anything appears here.'
              : 'Start by capturing the business needs for this project. This work area uses the requirement sources added during Requirements Gathering.'
          }
          action={
            !isGathering && (
              <Link to={phasePath(projectId, 'gathering')} className="btn btn-primary">
                Start Requirements Gathering
              </Link>
            )
          }
        />
      )}

      {sources.length > 0 && (
        <div className="req-sources" role="tablist" aria-label="Requirement sources">
          <span className="req-sources-label">Source</span>
          {sources.map((s) => (
            <button
              key={s.id}
              type="button"
              role="tab"
              aria-selected={s.id === selectedId}
              className={`req-source ${s.id === selectedId ? 'active' : ''}`}
              onClick={() => setSelectedId(s.id)}
              title={showRawInput ? s.rawText : undefined}
            >
              {s.originalFileName ? <IconUpload width={13} height={13} /> : <IconDocument width={13} height={13} />}
              {showRawInput ? (
                <span>
                  {(s.originalFileName ?? s.rawText).slice(0, 40)}
                  {(s.originalFileName ?? s.rawText).length > 40 ? '…' : ''}
                </span>
              ) : (
                <span>Source {sources.length - sources.indexOf(s)}</span>
              )}
            </button>
          ))}
        </div>
      )}

      {selectedSource && (
        <div className="req-detail">
          {isGathering && showRawInput && (
            <div className="req-original">
              <div className="req-original-head">
                <IconLock width={13} height={13} />
                <span>Original input</span>
                <span className="req-original-note">Never overwritten by AI output</span>
              </div>
              <pre>{selectedSource.rawText}</pre>
            </div>
          )}

          {showRawInput && selectedSource.sourceType === 2 && (isGathering || view === 'analysis') && (
            <SrsVersionsPanel key={selectedSource.id} projectId={projectId} sourceId={selectedSource.id} canWrite={canWrite} />
          )}

          {isGathering && sources.length > 0 && (
            <p className="req-next-hint">
              Input captured. <Link to={phasePath(projectId, 'analysis')}>Continue to Requirements Analysis →</Link>
            </p>
          )}

          {canWrite && view === 'analysis' && (
            <div className="req-pipeline" id="sec-ai-analysis">
              <PipelineStep n={1} title="Analyze">
                {generateButton(
                  'analyze',
                  !analysisDone ? 'Run AI analysis' : analysis?.stale ? 'Regenerate analysis (out of date)' : 'Regenerate analysis',
                  'Analyzing…',
                  onAnalyze,
                  false,
                  !analysisDone || analysis?.stale === true,
                  analysisDone
                    ? 'This source is already analysed. Regenerating calls the AI again and adds only questions not already saved.'
                    : planButtonHint(plansForSelected?.analyze ?? null),
                )}
                {selectedId && (
                  <AiRunPanel
                    sourceId={selectedId}
                    operation="analyze"
                    plan={plansForSelected?.analyze ?? null}
                    token={token}
                    canWrite={canWrite}
                    confirmStart={() => confirmRegenerate({ existing: analysisDone ? 1 : 0 })}
                    onChanged={() => setPlanStamp((n) => n + 1)}
                    onSaved={() => {
                      loadDerived(selectedId);
                      onChange?.();
                    }}
                  />
                )}
              </PipelineStep>
              <PipelineStep n={2} title="Specify">
                {/* An analysis that raised no questions is complete: Generate depends on the analysis, not on a question count. */}
                {/* v6 — starts by itself when the analysis finishes; the button is for a re-run or a retry. */}
                {generateButton('generate-requirements', 'Extract requirements (FR / NFR / AC)', 'Extracting…', onGenerateRequirements, !analysisDone, false, !analysisDone ? 'Run AI analysis first — extraction then starts automatically' : planButtonHint(plansForSelected?.generate ?? null), functionalRequirements.length + nonFunctionalRequirements.length + sourceCriteria.length)}
                {analysisDone && selectedId && (
                  <AiRunPanel
                    sourceId={selectedId}
                    operation="generate"
                    plan={plansForSelected?.generate ?? null}
                    token={token}
                    canWrite={canWrite}
                    confirmStart={() => {
                      const extracted = functionalRequirements.length + nonFunctionalRequirements.length + sourceCriteria.length;
                      return confirmRegenerate({ existing: extracted, detail: existingCountText(extracted, ['requirement or acceptance criterion', 'requirements and acceptance criteria']) });
                    }}
                    onChanged={() => setPlanStamp((n) => n + 1)}
                    onSaved={() => {
                      loadDerived(selectedId);
                      onChange?.();
                    }}
                  />
                )}
                {generateButton('generate-stories', 'Generate user stories', 'Generating…', onGenerateStories, needsFr || reqGenRunning('story'), false, needsFrHint, userStories.length)}
                {generateButton('generate-rules', 'Extract business rules', 'Generating…', onGenerateBusinessRules, needsFr, false, needsFrHint, businessRules.length)}
              </PipelineStep>
              <PipelineStep n={3} title="Acceptance criteria">
                <BulkCriteriaPanel
                  plan={criteriaPlan}
                  run={bulkCriteria && bulkCriteria.sourceId === selectedId ? bulkCriteria : null}
                  running={bulkCriteriaRunning}
                  loading={selectedId !== null && loadedFor !== selectedId}
                  disabledHint={needsFrHint ?? (reqGenRunning('criteria') ? 'Acceptance criteria are being generated for a requirement. Wait for it to finish.' : undefined)}
                  retrying={busy?.startsWith('generate-ac-') ? busy.slice('generate-ac-'.length) : null}
                  onGenerate={onGenerateMissingCriteria}
                  onRetry={onRetryCriteria}
                />
              </PipelineStep>
            </div>
          )}

          {canWrite && view === 'validation' && (
            <div className="req-pipeline">
              <PipelineStep n={1} title="Quality check">
                {generateButton('analyze-quality', 'Analyze quality', 'Analyzing…', onAnalyzeQuality, needsFr, true, needsFrHint)}
              </PipelineStep>
            </div>
          )}

          {canWrite && view === 'design' && (
            <div className="req-pipeline">
              <PipelineStep n={1} title="Generate design">
                {generateButton('generate-design', 'Solution design', 'Generating…', onGenerateDesign, needsFr, true, needsFrHint, designArtifacts.length)}
                {generateButton('generate-data-entities', 'Data entities', 'Generating…', onGenerateDataEntities, needsFr, false, needsFrHint, dataEntities.length)}
                {generateButton('generate-api-specs', 'API specs', 'Generating…', onGenerateApiSpecs, needsFr, false, needsFrHint, apiSpecifications.length)}
              </PipelineStep>
            </div>
          )}

          {canWrite && view === 'development' && (
            <div className="req-pipeline">
              <PipelineStep n={1} title="Plan implementation">
                {generateButton('generate-tasks', 'Implementation tasks', 'Generating…', onGenerateTasks, needsFr, true, needsFrHint, implementationTasks.length)}
              </PipelineStep>
            </div>
          )}

          {actionsSlot === undefined && testActions}

          {!isGathering && unlinked.length > 0 && (
            <div className="alert alert-warning req-alert" role="status">
              <IconAlert width={16} height={16} />
              <span>
                {unlinked.length} item{unlinked.length === 1 ? ' is' : 's are'} not linked to any requirement, so traceability cannot follow{' '}
                {unlinked.length === 1 ? 'it' : 'them'}: {unlinked.map((o) => `${o.code} (${artifactTypeName(o.artifactType).toLowerCase()})`).join(', ')}.{' '}
                <Link to={phasePath(projectId, 'traceability')}>Link them in Traceability</Link>.
              </span>
            </div>
          )}

          {view === 'analysis' && analysisCompleteness && <CompletenessAlert notice={analysisCompleteness} id="sec-analysis-completeness" />}
          {view === 'analysis' && analysis && <AnalysisSummaryPanel analysis={analysis} />}

          {view === 'analysis' && openQuestionCount > 0 && (
            <p className="req-next-hint warn">
              {openQuestionCount} clarification {openQuestionCount === 1 ? 'question is' : 'questions are'} still open.{' '}
              <Link to={phasePath(projectId, 'validation')}>Resolve them in Requirements Validation →</Link>
            </p>
          )}

          {view === 'validation' && qualityFindings && (
            <div className="req-ai-panel" id="sec-quality">
              <div className="req-ai-panel-head">
                <span className="ai-badge">
                  <IconSparkles width={12} height={12} /> AI Generated — Human Review Required
                </span>
                <h3>Quality analysis</h3>
              </div>
              {qualityFindings.length === 0 ? (
                <p className="req-all-clear">
                  <IconCheckCircle width={16} height={16} /> No quality issues found.
                </p>
              ) : (
                <ul className="req-findings">
                  {qualityFindings.map((f, i) => (
                    <li key={i}>
                      <div className="req-finding-title">
                        <span className="code">{f.artifactCode}</span>
                        <strong>{f.artifactTitle}</strong>
                      </div>
                      <p className="req-finding-issue">
                        <span className="detail-label">Issue</span>
                        {f.issue}
                      </p>
                      <p className="req-finding-fix">
                        <span className="detail-label">Recommendation</span>
                        {f.recommendation}
                      </p>
                    </li>
                  ))}
                </ul>
              )}
            </div>
          )}

          {view === 'validation' && questions.length === 0 && (
            <EmptyState
              compact
              icon={<IconCheckCircle width={18} height={18} />}
              title="No clarification questions"
              description={
                analysis
                  ? 'The analysis found no material ambiguity, contradiction or missing information that needs a question.'
                  : 'Questions appear here after Requirements Analysis flags missing or ambiguous information.'
              }
            />
          )}

          {view === 'validation' && questions.length > 0 && (
            <ClarificationSection questions={questions} openCount={openQuestionCount} canAnswer={canWrite} onAnswer={onAnswer} />
          )}

          {view === 'validation' && analysis && showRawInput && selectedId && (
            <HeldForReviewSection items={heldForReviewItems(analysis, selectedId)} />
          )}

          {view === 'analysis' && (
            <>
              {phaseArtifactCount === 0 && (
                <EmptyState
                  compact
                  icon={<IconDocument width={18} height={18} />}
                  title="No structured requirements yet"
                  description={canWrite ? 'Run AI analysis. When it finishes, the requirements and acceptance criteria the SRS states are extracted automatically.' : 'A business analyst has not extracted requirements from this source yet.'}
                />
              )}
              {busy === 'generate-requirements' && (
                <div className="alert alert-info req-alert" role="status" aria-live="polite" id="sec-extracting">
                  <span className="btn-spinner" aria-hidden="true" />
                  <div>
                    <strong>Extracting the requirements stated in the SRS…</strong>
                    <div>
                      AI-REAP reads the whole document and extracts every stated functional and non-functional requirement and
                      acceptance criterion with its own ID, wording, priority and category. Nothing is rewritten or added. When it
                      finishes, AI-REAP checks for gaps and asks you before generating any additional requirements. This can take a few minutes.
                    </div>
                  </div>
                </div>
              )}
              {extractError && busy !== 'generate-requirements' && (
                <div className="alert alert-danger req-alert" role="alert" id="sec-extract-error">
                  <IconAlert width={16} height={16} />
                  <div>
                    <strong>Requirement extraction did not finish.</strong>
                    <div>{extractError}</div>
                    <div>Nothing from this attempt was saved.</div>
                    {canWrite && (
                      <button type="button" className="btn btn-secondary btn-sm" onClick={onGenerateRequirements}>
                        Retry extraction
                      </button>
                    )}
                  </div>
                </div>
              )}
              {extractionStatus && extractionStatus.state === 'not_started' && !extractionStatus.analysisDone && extractionStatus.present.total > 0 && (
                <div className="alert alert-info req-alert" role="status">
                  <IconDocument width={16} height={16} />
                  <div>
                    This SRS states {extractionStatus.present.functional} functional and {extractionStatus.present.nonFunctional} non-functional
                    requirements and {extractionStatus.present.acceptanceCriteria} acceptance criteria.
                    {canWrite ? ' Run AI analysis: extraction starts automatically when it finishes.' : ' They have not been extracted yet.'}
                  </div>
                </div>
              )}
              {extractionStatus && extractionStatus.state !== 'not_started' && <ExtractionSummary status={extractionStatus} />}
              <AdditionalRequirementsPanel
                panel={additionalPanel(extractionStatus, { busy: busy === 'generate-additional', error: additionalError })}
                canDecide={canWrite}
                busy={busy !== null}
                onGenerate={onGenerateAdditional}
                onDecline={onDeclineAdditional}
              />
              {overview([
                { id: 'sec-functional', label: 'FR extracted from SRS', count: extractedFrs.length },
                { id: 'sec-nonfunctional', label: 'NFR extracted from SRS', count: extractedNfrs.length },
                { id: 'sec-source-criteria', label: 'AC extracted from SRS', count: extractedCriteria.length },
                { id: 'sec-generated-fr', label: 'AI-generated FR', count: generatedFr.length },
                { id: 'sec-generated-nfr', label: 'AI-generated NFR', count: generatedNfr.length },
                { id: 'sec-generated-ac', label: 'AI-generated AC', count: generatedAc.length },
                { id: 'sec-needs-clarification', label: 'Needs clarification', count: unclearSuggestions.length + (extractionStatus?.needsClarification.openQuestions ?? 0) },
                { id: 'sec-accepted-generated', label: 'Accepted AI-generated', count: acceptedGenerated.length },
                { id: 'sec-rules', label: 'Business rules', count: businessRules.length },
                { id: 'sec-stories', label: 'User stories', count: userStories.length },
                { id: 'sec-criteria', label: 'Acceptance criteria (user stories)', count: acceptanceCriteria.length },
              ])}
              {generation && (
                <div className="alert alert-info req-alert" role="status" id="sec-generation-summary">
                  <IconSparkles width={16} height={16} />
                  <div>{generationSummary(generation)}</div>
                </div>
              )}
              {generationCompleteness && <CompletenessAlert notice={generationCompleteness} id="sec-completeness" />}
              {coverageForSelected && functionalRequirements.length + nonFunctionalRequirements.length > 0 && (
                <div className={`alert alert-${coverageForSelected.tone} req-alert`} role="status" id="sec-id-coverage">
                  {coverageForSelected.tone === 'success' ? <IconCheckCircle width={16} height={16} /> : <IconAlert width={16} height={16} />}
                  <div>
                    <strong>{coverageForSelected.title}</strong>
                    {coverageForSelected.details.map((line) => (
                      <div key={line}>{line}</div>
                    ))}
                  </div>
                </div>
              )}
              {extractedFrs.length + extractedNfrs.length + extractedCriteria.length > 0 && (
                <div className="req-part-heading" id="sec-extracted">
                  <h3>Requirements extracted from the SRS</h3>
                  <p>
                    {extractedLine(requirementOrigins)} Each extracted requirement keeps its identifier, wording, priority and category from
                    the source and links back to the passage it came from.
                  </p>
                </div>
              )}
              {extractedFrs.length > 0 && (
                <ArtifactSection id="sec-functional" title="Functional Requirements Extracted from SRS" noun={['requirement', 'requirements']} items={extractedFrs}
                  groups={frGroups} groupEyebrow="Actor" reveal={reveal('sec-functional')} {...reviewProps} cardExtra={requirementActions} />
              )}
              {extractedNfrs.length > 0 && (
                <ArtifactSection id="sec-nonfunctional" title="Non-Functional Requirements Extracted from SRS" noun={['requirement', 'requirements']} items={extractedNfrs}
                  groups={nfrGroups} groupEyebrow="Category" reveal={reveal('sec-nonfunctional')} {...reviewProps} />
              )}
              {extractedCriteria.length > 0 && (
                <ArtifactSection id="sec-source-criteria" title="Acceptance Criteria Extracted from SRS" noun={['criterion', 'criteria']} items={extractedCriteria}
                  reveal={reveal('sec-source-criteria')} {...reviewProps} />
              )}
              {proposedItems.length > 0 && (
                <CollectionSection
                  id="sec-proposed"
                  title="Proposed in the SRS (Not Built)"
                  count={proposedItems.length}
                  summary={`${proposedItems.filter(isFunctionalSuggestion).length} FR · ${proposedItems.filter((s) => !isFunctionalSuggestion(s)).length} NFR · from the SRS, not AI-generated`}
                  description="Items the SRS itself lists as proposed and not yet built. They are not requirements the SRS states, and not AI suggestions: each shows the SRS wording and section. Accepting one adds it as a draft requirement that is reviewed and approved like any other."
                  bulkControls={proposedItems.length > 1}
                  reveal={reveal('sec-proposed')}
                >
                  <ul className="artifact-list">
                    {proposedItems.map((s) => (
                      <SuggestedRequirementCard key={s.id} suggestion={s} canDecide={canWrite} token={token} onChanged={onArtifactSaved} collapsible={proposedItems.length > 1} />
                    ))}
                  </ul>
                </CollectionSection>
              )}
              {(suggestions.length > 0 || (extractionStatus?.needsClarification.openQuestions ?? 0) > 0) && (
                <SuggestedRequirementsSections
                  sections={{ fr: generatedFr, nfr: generatedNfr, ac: generatedAc, unclear: unclearSuggestions }}
                  groups={suggestionGroups}
                  openQuestions={extractionStatus?.needsClarification.openQuestions ?? 0}
                  canDecide={canWrite}
                  token={token}
                  onChanged={onArtifactSaved}
                  reveal={reveal}
                />
              )}
              {acceptedGenerated.length > 0 && (
                <ArtifactSection id="sec-accepted-generated" title="Accepted AI-Generated Requirements" noun={['requirement', 'requirements']} items={acceptedGenerated}
                  reveal={reveal('sec-accepted-generated')} {...reviewProps} cardExtra={requirementActions} />
              )}
              {businessRules.length > 0 && (
                <ArtifactSection id="sec-rules" title="Business Rules" noun={['rule', 'rules']} items={businessRules}
                  groups={ruleGroups} reveal={reveal('sec-rules')} {...reviewProps} />
              )}
              {userStories.length > 0 && (
                <ArtifactSection id="sec-stories" title="User Stories" noun={['story', 'stories']} items={userStories}
                  groups={storyGroups} reveal={reveal('sec-stories')} {...reviewProps} />
              )}
              {acceptanceCriteria.length > 0 && (
                <ArtifactSection id="sec-criteria" title="Acceptance Criteria — generated for user stories" noun={['criterion', 'criteria']} items={acceptanceCriteria}
                  groups={criteriaGroups} reveal={reveal('sec-criteria')} {...reviewProps} />
              )}
            </>
          )}

          {view === 'design' && (
            <>
              {phaseArtifactCount === 0 && (
                <EmptyState
                  compact
                  icon={<IconInbox width={18} height={18} />}
                  title="No design artifacts yet"
                  description={needsFr ? 'Generate functional requirements in Requirements Analysis first — design is derived from them.' : 'Generate a solution design, data entities and API specifications from the requirements.'}
                />
              )}
              {overview([
                { id: 'sec-architecture', label: 'Solution design', count: designArtifacts.length },
                { id: 'sec-data', label: 'Data entities', count: dataEntities.length },
                { id: 'sec-api', label: 'API specifications', count: apiSpecifications.length },
              ])}
              {designArtifacts.length > 0 && (
                <ArtifactSection id="sec-architecture" title="Solution Design" noun={['design', 'designs']} items={designArtifacts}
                  reveal={reveal('sec-architecture')} {...reviewProps} />
              )}
              {dataEntities.length > 0 && (
                <ArtifactSection id="sec-data" title="Data Entities" noun={['entity', 'entities']} items={dataEntities}
                  reveal={reveal('sec-data')} {...reviewProps} />
              )}
              {apiSpecifications.length > 0 && (
                <ArtifactSection id="sec-api" title="API Specifications" noun={['endpoint', 'endpoints']} items={apiSpecifications}
                  groups={apiGroups} groupEyebrow="Resource" reveal={reveal('sec-api')} {...reviewProps} />
              )}
            </>
          )}

          {view === 'development' && (
            <>
              {phaseArtifactCount === 0 && (
                <EmptyState
                  compact
                  icon={<IconInbox width={18} height={18} />}
                  title="No implementation tasks yet"
                  description={needsFr ? 'Generate functional requirements first — tasks are derived from them.' : 'Generate implementation tasks from the requirements and design.'}
                />
              )}
              {implementationTasks.length > 0 && (
                <ArtifactSection id="sec-tasks" title="Implementation Tasks" noun={['task', 'tasks']} items={implementationTasks}
                  groups={taskGroups} groupEyebrow={taskGroupedByType ? 'Type' : undefined} reveal={reveal('sec-tasks')} {...reviewProps} />
              )}
            </>
          )}

          {view === 'testing' && (
            <>
              {testGroups ? (
                // Grouped by requirement: each requirement shows its test cases and generates them in place.
                (testCases.length > 0 || (canManageTests && testRequirements.length > 0)) && (
                  <ArtifactSection
                    id="sec-tests"
                    title="Test Cases"
                    noun={['test case', 'test cases']}
                    items={testCases}
                    groups={testGroups}
                    emptyGroupLabel="Not generated yet"
                    summary={`${coveredRequirements} of ${testRequirements.length} requirements covered`}
                    groupActions={canManageTests ? (g) => g.requirementId && testGenerateActions(g.requirementId, g.items.length > 0) : undefined}
                    groupReveal={(g) => (revealGroup && revealGroup.key === g.key ? revealGroup.request : null)}
                    reveal={reveal('sec-tests')}
                    {...reviewProps}
                    canEdit={canManageTests}
                  />
                )
              ) : (
                <>
                  {canManageTests && testRequirements.length > 0 && (
                    <section className="req-section">
                      <div className="req-section-head">
                        <h3>Generate test cases per requirement</h3>
                        <span className="req-count">{testRequirements.length}</span>
                      </div>
                      <ul className="tc-source-list">
                        {testRequirements.map((fr) => (
                          <li key={fr.id}>
                            <span className="code">{fr.code}</span>
                            <span className="tc-source-title">{fr.title}</span>
                            <span className="tc-source-actions">{testGenerateActions(fr.id, testsGeneratedFor.has(fr.id))}</span>
                          </li>
                        ))}
                      </ul>
                    </section>
                  )}
                  {testCases.length > 0 && (
                    <ArtifactSection id="sec-tests" title="Test Cases" noun={['test case', 'test cases']} items={testCases} reveal={reveal('sec-tests')} {...reviewProps} canEdit={canManageTests} />
                  )}
                </>
              )}
              {phaseArtifactCount === 0 && (needsFr || !canManageTests) && (
                <EmptyState
                  compact
                  icon={<IconInbox width={18} height={18} />}
                  title="No test cases yet"
                  description={needsFr ? 'Generate functional requirements first — test cases are derived from them.' : 'Test cases have not been generated from these requirements yet.'}
                />
              )}
            </>
          )}
        </div>
      )}
    </div>
  );
}

// P0-7 — the completeness notice of the last Analyze/Generate result (lib/completeness).
function extractedLine(counts: { extracted: number; accepted: number; other: number }): string {
  const parts = [`${counts.extracted} extracted from the source`];
  if (counts.accepted > 0) parts.push(`${counts.accepted} added from accepted AI suggestions`);
  if (counts.other > 0) parts.push(`${counts.other} generated before extraction tracking`);
  return parts.join(' · ') + '.';
}

/**
 * v6 — what the SRS states, what was extracted, what is still missing, what the AI generated to fill gaps
 * and what still needs clarification, from GET .../extraction-status (no AI call).
 */
function ExtractionSummary({ status }: { status: ExtractionStatus }) {
  const rows = extractionRows(status);
  const running = status.state === 'running';
  return (
    <div className={`alert alert-${running ? 'info' : status.missingIds.length === 0 ? 'success' : 'warning'} req-alert`} role="status" id="sec-extraction-summary">
      {running ? <span className="btn-spinner" aria-hidden="true" /> : status.missingIds.length === 0 ? <IconCheckCircle width={16} height={16} /> : <IconAlert width={16} height={16} />}
      <div>
        <strong>{running ? 'Extraction is running for this SRS…' : 'Extraction from the SRS'}</strong>
        {rows.map((row) => (
          <p className="detail-row" key={row.key} data-row={row.key}>
            <span className="detail-label">{row.label}</span>
            <span className="detail-value">{row.value}</span>
          </p>
        ))}
      </div>
    </div>
  );
}

/**
 * Additional-requirements workflow — after extraction: the question (with what was extracted and the gaps
 * found), "nothing missing", the person's "no", generation in progress, a failure with Retry (extraction is
 * not repeated), or what was generated. Nothing is generated unless the person presses "Yes".
 */
function AdditionalRequirementsPanel({
  panel,
  canDecide,
  busy,
  onGenerate,
  onDecline,
}: {
  panel: AdditionalPanel;
  canDecide: boolean;
  busy: boolean;
  onGenerate: () => void;
  onDecline: () => void;
}) {
  if (panel.kind === 'hidden') return null;
  const extractedList = (counts: Parameters<typeof kindCountLines>[0]) => (
    <ul className="additional-counts">
      {kindCountLines(counts).map((line) => (
        <li key={line}>{line}</li>
      ))}
    </ul>
  );
  const gapList = (gaps: Extract<AdditionalPanel, { kind: 'ask' }>['gaps']) =>
    gaps.length > 0 && (
      <ul className="additional-gaps">
        {gaps.map((g) => (
          <li key={`${g.kind}-${g.title}`}>
            <strong>{g.title}</strong> — {g.detail}
            {g.relatedIds.length > 0 && (
              <span className="additional-gap-ids">
                {' '}
                ({g.relatedIds.slice(0, 10).join(', ')}
                {g.relatedIds.length > 10 ? `, +${g.relatedIds.length - 10} more` : ''})
              </span>
            )}
          </li>
        ))}
      </ul>
    );

  switch (panel.kind) {
    case 'ask':
      return (
        <div className="alert alert-info req-alert additional-panel" role="region" aria-label="Additional requirements" id="sec-additional">
          <IconSparkles width={16} height={16} />
          <div>
            <strong>Requirement extraction completed!</strong>
            <p>We extracted:</p>
            {extractedList(panel.extracted)}
            <p>Our analysis identified additional requirements that may improve the completeness of your SRS:</p>
            {gapList(panel.gaps)}
            {canDecide ? (
              <>
                <p>
                  <strong>Would you like AI-REAP to generate additional requirements?</strong> They are marked &ldquo;{AI_GENERATED_LABEL}&rdquo;,
                  kept apart from the extracted requirements, and none is added until you accept it.
                </p>
                <div className="additional-actions">
                  <button type="button" className="btn btn-primary btn-sm" onClick={onGenerate} disabled={busy}>
                    Yes, Generate Additional Requirements
                  </button>
                  <button type="button" className="btn btn-secondary btn-sm" onClick={onDecline} disabled={busy}>
                    No, Continue with Extracted Requirements
                  </button>
                </div>
              </>
            ) : (
              <p>A Business Analyst can choose whether AI-REAP generates additional requirements.</p>
            )}
          </div>
        </div>
      );
    case 'none_needed':
      return (
        <div className="alert alert-success req-alert additional-panel" role="status" id="sec-additional">
          <IconCheckCircle width={16} height={16} />
          <div>
            <strong>Requirement extraction completed!</strong>
            <p>We extracted:</p>
            {extractedList(panel.extracted)}
            <p>No additional requirements were identified. Your existing SRS requirements are ready for review.</p>
          </div>
        </div>
      );
    case 'declined':
      return (
        <div className="alert alert-info req-alert additional-panel" role="status" id="sec-additional">
          <IconCheckCircle width={16} height={16} />
          <div>
            <strong>Continuing with the extracted requirements.</strong>
            <p>No additional requirements were generated. The extracted requirements are ready for review.</p>
            {canDecide && (
              <div className="additional-actions">
                <button type="button" className="btn btn-secondary btn-sm" onClick={onGenerate} disabled={busy}>
                  Generate additional requirements after all
                </button>
              </div>
            )}
          </div>
        </div>
      );
    case 'running':
      return (
        <div className="alert alert-info req-alert additional-panel" role="status" aria-live="polite" id="sec-additional">
          <span className="btn-spinner" aria-hidden="true" />
          <div>
            <strong>Generating additional requirements…</strong>
            <p>
              AI-REAP is comparing the whole SRS with every extracted requirement to find what is genuinely missing. The extraction is not
              repeated, and nothing that was extracted is changed.
            </p>
          </div>
        </div>
      );
    case 'failed':
      return (
        <div className="alert alert-danger req-alert additional-panel" role="alert" id="sec-additional">
          <IconAlert width={16} height={16} />
          <div>
            <strong>Additional requirement generation did not finish.</strong>
            {panel.error && <p>{panel.error}</p>}
            <p>Your extracted requirements are unchanged. Retrying only generates the additional requirements — the extraction is not repeated.</p>
            {canDecide && (
              <div className="additional-actions">
                <button type="button" className="btn btn-primary btn-sm" onClick={onGenerate} disabled={busy}>
                  Retry generation
                </button>
                <button type="button" className="btn btn-secondary btn-sm" onClick={onDecline} disabled={busy}>
                  No, Continue with Extracted Requirements
                </button>
              </div>
            )}
          </div>
        </div>
      );
    case 'completed': {
      const g = panel.generated;
      const total = g.functional + g.nonFunctional + g.acceptanceCriteria;
      return (
        <div className="alert alert-info req-alert additional-panel" role="status" id="sec-additional">
          <IconSparkles width={16} height={16} />
          <div>
            <strong>Additional requirements generated</strong>
            <p>
              {total === 0
                ? 'The AI found nothing genuinely missing beyond the extracted requirements.'
                : `${g.functional} functional · ${g.nonFunctional} non-functional · ${g.acceptanceCriteria} acceptance criteria, marked "${AI_GENERATED_LABEL}" and listed below, apart from the extracted requirements. Accept, edit or reject each one.`}
            </p>
            {canDecide && (
              <div className="additional-actions">
                <button type="button" className="btn btn-secondary btn-sm" onClick={onGenerate} disabled={busy}>
                  Check again for missing requirements
                </button>
                <span className="additional-note">Suggestions already made (accepted, rejected or pending) are never added again.</span>
              </div>
            )}
          </div>
        </div>
      );
    }
  }
}

/**
 * Additional AI-generated requirements, apart from the extracted ones and marked as not stated in the SRS:
 * functional, non-functional and acceptance criteria awaiting a decision (accept, edit or reject), then the
 * requirements needing clarification (suggestions that question a stated requirement, and open clarification
 * questions), then those not added (already covered) and the decided ones. Nothing here is a requirement until
 * accepted, and accepting adds a draft requirement that still needs review and approval.
 */
function SuggestedRequirementsSections({
  sections,
  groups,
  openQuestions,
  canDecide,
  token,
  onChanged,
  reveal,
}: {
  sections: { fr: ArtifactSummary[]; nfr: ArtifactSummary[]; ac: ArtifactSummary[]; unclear: ArtifactSummary[] };
  groups: ReturnType<typeof splitSuggestions>;
  openQuestions: number;
  canDecide: boolean;
  token: string | null;
  onChanged: () => void;
  reveal: (id: string) => DisclosureRequest | null;
}) {
  const decided = [...groups.accepted, ...groups.rejected];
  const list = (items: ArtifactSummary[]) => (
    <ul className="artifact-list">
      {items.map((s) => (
        <SuggestedRequirementCard key={s.id} suggestion={s} canDecide={canDecide} token={token} onChanged={onChanged} collapsible={items.length > 1} />
      ))}
    </ul>
  );
  const generatedSection = (id: string, title: string, items: ArtifactSummary[], what: string) =>
    items.length > 0 && (
      <CollectionSection
        id={id}
        title={title}
        count={items.length}
        summary={`${AI_GENERATED_LABEL} · awaiting decision`}
        description={`${what} The AI proposes these where the SRS seems to leave a gap; each says why, and what the SRS does say. None is a requirement until a Business Analyst accepts it — accepting adds it as a draft that is reviewed and approved like any other.`}
        bulkControls={items.length > 1}
        reveal={reveal(id)}
      >
        {list(items)}
      </CollectionSection>
    );
  return (
    <>
      <div className="req-part-heading" id="sec-suggested">
        <h3>Additional AI-generated requirements</h3>
        <p>{AI_GENERATED_LABEL}. Kept separate from the requirements extracted from the SRS, which they never change.</p>
      </div>
      {generatedSection('sec-generated-fr', 'Additional AI-Generated Functional Requirements', sections.fr, 'Capabilities the SRS implies but does not state.')}
      {generatedSection('sec-generated-nfr', 'Additional AI-Generated Non-Functional Requirements', sections.nfr, 'Quality attributes the SRS does not cover.')}
      {generatedSection('sec-generated-ac', 'Additional AI-Generated Acceptance Criteria', sections.ac, 'Checks for stated requirements that no acceptance criterion verifies.')}
      {(sections.unclear.length > 0 || openQuestions > 0) && (
        <CollectionSection
          id="sec-needs-clarification"
          title="Requirements Needing Clarification"
          count={sections.unclear.length + openQuestions}
          summary={`${sections.unclear.length} unclear requirement${sections.unclear.length === 1 ? '' : 's'} · ${openQuestions} open clarification question${openQuestions === 1 ? '' : 's'}`}
          description="Stated requirements the AI found ambiguous, incomplete, conflicting or not testable as written, each with a proposed rewording to accept, edit or reject. Open clarification questions are answered in the Clarify step."
          reveal={reveal('sec-needs-clarification')}
        >
          {sections.unclear.length > 0 ? list(sections.unclear) : <p className="muted">No AI-generated rewording to review.</p>}
        </CollectionSection>
      )}
      {groups.covered.length + decided.length > 0 && (
        <CollectionSection
          id="sec-generated-reviewed"
          title="AI-Generated — Not Added or Decided"
          count={groups.covered.length + decided.length}
          summary={`${groups.covered.length} already covered · ${groups.accepted.length} accepted · ${groups.rejected.length} rejected`}
          reveal={reveal('sec-generated-reviewed')}
        >
          <CollectionGroups>
            {groups.covered.length > 0 && (
              <CollectionGroup eyebrow="Not added" label="Already covered by an extracted requirement" count={groups.covered.length}
                countLabel={plural(groups.covered.length, 'suggestion', 'suggestions')} summary="Dismiss, or accept anyway">
                {list(groups.covered)}
              </CollectionGroup>
            )}
            {decided.length > 0 && (
              <CollectionGroup eyebrow="Decided" label="Accepted and rejected suggestions" count={decided.length}
                countLabel={plural(decided.length, 'suggestion', 'suggestions')}>
                {list(decided)}
              </CollectionGroup>
            )}
          </CollectionGroups>
        </CollectionSection>
      )}
    </>
  );
}

function CompletenessAlert({ notice, id }: { notice: CompletenessNotice; id: string }) {
  return (
    <div className={`alert alert-${notice.tone} req-alert`} role="status" id={id}>
      {notice.tone === 'success' ? <IconCheckCircle width={16} height={16} /> : <IconAlert width={16} height={16} />}
      <div>
        <strong>{notice.title}</strong>
        {notice.details.map((line) => (
          <div key={line}>{line}</div>
        ))}
      </div>
    </div>
  );
}

/** Progress and outcome of a "Generate all test cases" run: counts, a progress bar while running, failures. */
function BulkTestStatus({ plan, progress }: { plan: BulkTestPlan; progress: BulkProgress }) {
  const c = countStates(progress);
  const total = progress.items.length;
  const skipped = skippedText(plan);
  const failed = progress.items.filter((i) => i.state === 'failed');
  const done = c.succeeded + c.failed;
  const tone = progress.running || total === 0 ? 'info' : c.failed > 0 ? 'warning' : 'success';
  return (
    <div className={`alert alert-${tone} req-alert bulk-tc-status`} role="status" aria-live="polite">
      {progress.running ? (
        <span className="btn-spinner" aria-hidden="true" />
      ) : tone === 'warning' ? (
        <IconAlert width={16} height={16} />
      ) : (
        <IconCheckCircle width={16} height={16} />
      )}
      <div className="bulk-tc-body">
        <strong>{progress.running ? progressText(progress) : total === 0 ? 'No requirements need test cases.' : completionText(progress)}</strong>
        {progress.running && (
          <div className="progress-track" role="progressbar" aria-label="Test case generation progress" aria-valuemin={0} aria-valuemax={total} aria-valuenow={done}>
            <div className="progress-fill" style={{ width: `${total ? (done / total) * 100 : 0}%` }} />
          </div>
        )}
        {total > 0 && (
          <p className="bulk-tc-counts">
            <span className="bulk-tc-count ok">{c.succeeded} generated</span>
            <span className="bulk-tc-count fail">{c.failed} failed</span>
            <span className="bulk-tc-count wait">{c.pending + c.running} pending</span>
          </p>
        )}
        {skipped && <p className="bulk-tc-skipped">{skipped}.</p>}
        {failed.length > 0 && (
          <ul className="bulk-tc-failures">
            {failed.map((f) => (
              <li key={f.id}>
                <span className="code">{f.code}</span> {f.error}
              </li>
            ))}
          </ul>
        )}
      </div>
    </div>
  );
}

function PipelineStep({ n, title, children }: { n: number; title: string; children: ReactNode }) {
  return (
    <div className="req-step">
      <div className="req-step-head">
        <span className="req-step-num">{n}</span>
        <span className="req-step-title">{title}</span>
      </div>
      <div className="req-step-actions">{children}</div>
    </div>
  );
}

// Chips shown per summary row, and characters of notes shown, before "Show more".
const VISIBLE_CHIPS = 8;
const NOTES_PREVIEW_CHARS = 280;

function AnalysisSummaryPanel({ analysis }: { analysis: AnalyzeRequirementResult }) {
  const [open, setOpen] = useState(true);
  const [notesOpen, setNotesOpen] = useState(true);
  const bodyId = 'req-analysis-summary-body';
  const notesId = 'req-analysis-notes-body';
  return (
    <div className="req-ai-panel">
      <div className="req-ai-panel-head">
        <span className="ai-badge">
          <IconSparkles width={12} height={12} /> AI Generated — Human Review Required
        </span>
        <h3>
          <button type="button" className="gen-toggle" aria-expanded={open} aria-controls={bodyId} onClick={() => setOpen((v) => !v)}>
            <IconChevronDown width={16} height={16} className="gen-chevron" />
            <span className="gen-title">Analysis summary</span>
          </button>
        </h3>
      </div>
      <div id={bodyId} hidden={!open}>
        <dl className="req-summary">
          <SummaryRow label="Actors" items={analysis.actors} />
          <SummaryRow label="Capabilities" items={analysis.capabilities} />
          <SummaryRow label="Data elements" items={analysis.dataElements} />
        </dl>
        {analysis.notes.length > 0 && (
          <div className="req-notes">
            <button
              type="button"
              className="gen-toggle req-notes-toggle"
              aria-expanded={notesOpen}
              aria-controls={notesId}
              onClick={() => setNotesOpen((v) => !v)}
            >
              <IconChevronDown width={14} height={14} className="gen-chevron" />
              <span className="detail-label">Notes</span>
            </button>
            <div id={notesId} hidden={!notesOpen}>
              <ExpandableText text={analysis.notes.join(' ')} />
            </div>
          </div>
        )}
        <AnalysisChecks analysis={analysis} />
      </div>
    </div>
  );
}

const RETRIEVAL_LABELS: Record<string, string> = {
  used: 'searched for each accepted question',
  'no-documents': 'not searched: the project has no indexed documents',
  'stale-only': 'not searched: the project documents need re-indexing',
  failed: 'search failed; questions were saved without document passages',
  'not-run': 'not searched: no question was accepted',
};

// What the server checked before saving questions: the AI's rejected proposals (with reasons), how
// project documents were searched, and - after a regeneration - how the run relates to saved questions.
function AnalysisChecks({ analysis }: { analysis: AnalyzeRequirementResult }) {
  const [open, setOpen] = useState(false);
  const rejected = analysis.rejectedCandidates ?? [];
  const retrieval = analysis.retrieval;
  const reconciliation = analysis.reconciliation;
  if (rejected.length === 0 && !retrieval && !reconciliation) return null;
  const bodyId = 'req-analysis-checks-body';
  return (
    <div className="req-notes">
      <button type="button" className="gen-toggle req-notes-toggle" aria-expanded={open} aria-controls={bodyId} onClick={() => setOpen((v) => !v)}>
        <IconChevronDown width={14} height={14} className="gen-chevron" />
        <span className="detail-label">
          Question validation · {rejected.length} proposed question{rejected.length === 1 ? '' : 's'} not saved
        </span>
      </button>
      <div id={bodyId} hidden={!open}>
        {retrieval && (
          <p className="req-notes-text">
            Project documents: {RETRIEVAL_LABELS[retrieval.projectDocuments] ?? retrieval.projectDocuments}
            {retrieval.projectDocuments === 'used' && ` (${retrieval.queries} searches, ${retrieval.passagesAttached} passages attached)`}
            {retrieval.error && ` — ${retrieval.error}`}. Answered-elsewhere checks search the source text itself.
          </p>
        )}
        {reconciliation && (
          <p className="req-notes-text">
            Regenerated against {reconciliation.existingQuestions} saved question{reconciliation.existingQuestions === 1 ? '' : 's'}
            {reconciliation.raisedAgain.length > 0 && `; raised again (not re-added): ${reconciliation.raisedAgain.join(', ')}`}
            {reconciliation.notRaisedAgain.length > 0 && `; open questions this run did not raise: ${reconciliation.notRaisedAgain.join(', ')} (kept — review them)`}.
          </p>
        )}
        {rejected.length > 0 && (
          <ul className="req-rejected-list">
            {rejected.map((r, i) => (
              <li key={`${i}-${r.question}`}>
                <span className="req-rejected-question">{r.question}</span>
                <span className="req-rejected-reasons">{r.reasons.map((x) => x.message).join(' ')}</span>
              </li>
            ))}
          </ul>
        )}
      </div>
    </div>
  );
}

function ExpandableText({ text }: { text: string }) {
  const [showAll, setShowAll] = useState(false);
  const long = text.length > NOTES_PREVIEW_CHARS;
  const shown = long && !showAll ? `${text.slice(0, NOTES_PREVIEW_CHARS).trimEnd()}…` : text;
  return (
    <p className="req-notes-text">
      {shown}
      {long && (
        <>
          {' '}
          <button type="button" className="req-show-more" aria-expanded={showAll} onClick={() => setShowAll((v) => !v)}>
            {showAll ? 'Show less' : 'Show more'}
          </button>
        </>
      )}
    </p>
  );
}

function SummaryRow({ label, items }: { label: string; items: string[] }) {
  const [showAll, setShowAll] = useState(false);
  const hidden = items.length - VISIBLE_CHIPS;
  const shown = hidden > 0 && !showAll ? items.slice(0, VISIBLE_CHIPS) : items;
  return (
    <div className="req-summary-row">
      <dt>{label}</dt>
      <dd>
        {items.length === 0 ? (
          <span className="req-none">—</span>
        ) : (
          shown.map((item, i) => (
            <span key={i} className="req-chip">
              {item}
            </span>
          ))
        )}
        {hidden > 0 && (
          <button type="button" className="req-show-more" aria-expanded={showAll} onClick={() => setShowAll((v) => !v)}>
            {showAll ? 'Show less' : `+${hidden} more`}
          </button>
        )}
      </dd>
    </div>
  );
}

/** The glossary entry that explains each artifact section (lib/glossary). */
const SECTION_GLOSSARY: Record<string, string> = {
  'sec-functional': 'fr',
  'sec-nonfunctional': 'nfr',
  'sec-rules': 'businessRule',
  'sec-stories': 'userStory',
  'sec-criteria': 'acceptanceCriteria',
  'sec-architecture': 'designArtifact',
  'sec-data': 'dataEntity',
  'sec-api': 'apiSpec',
  'sec-tasks': 'task',
  'sec-tests': 'testCase',
};

function ArtifactSection({
  id,
  title,
  noun,
  items,
  groups,
  groupEyebrow,
  emptyGroupLabel,
  summary,
  description,
  reveal,
  groupActions,
  groupReveal,
  canReview,
  canEdit,
  token,
  onApprove,
  onReject,
  onChangeStatus,
  onSaved,
  onGenerateTestCases,
  focus,
  cardExtra,
}: {
  id?: string;
  title: string;
  /** Singular and plural item name, for group counts ("5 test cases"). */
  noun: [string, string];
  items: ArtifactSummary[];
  /** Null or omitted when the data supports no meaningful grouping: the items render as one compact list. */
  groups?: ArtifactGroup[] | null;
  groupEyebrow?: string;
  emptyGroupLabel?: string;
  summary?: string;
  /** What these items are, in plain words; defaults to the glossary entry for the section. */
  description?: string;
  reveal?: DisclosureRequest | null;
  groupActions?: (group: ArtifactGroup) => ReactNode;
  groupReveal?: (group: ArtifactGroup) => DisclosureRequest | null;
  canReview: boolean;
  canEdit: boolean;
  token: string | null;
  onApprove: (id: string, comment: string | undefined, version: number) => Promise<DecisionOutcome>;
  onReject: (id: string, comment: string | undefined, version: number) => Promise<DecisionOutcome>;
  onChangeStatus: (id: string, status: number) => Promise<unknown>;
  onSaved: () => void;
  onGenerateTestCases?: (id: string) => Promise<unknown>;
  /** A guidance deep link's target: its group and card open, and the card is highlighted. */
  focus?: { id: string; request: DisclosureRequest } | null;
  /** Extra actions on a card (Analysis requirements: generate what the requirement is missing). */
  cardExtra?: (artifact: ArtifactSummary) => ReactNode;
}) {
  // A lone item is shown in full; in a collection, cards start compact.
  const collapsible = items.length > 1;
  const changeStatus = async (artifactId: string, status: number) => {
    await onChangeStatus(artifactId, status);
  };
  const generateTests = onGenerateTestCases && (async (frId: string) => void (await onGenerateTestCases(frId)));
  // Status filter, toggled from a count ("8 in review", "12 approved"…). While on, only the items that were in
  // that status when it was clicked are shown (the rest stay mounted, hidden) and the request opens the
  // section, their groups and their cards; later clicks or Expand/Collapse all still win. The members are
  // fixed at the click, so an item approved from an "in review" filter stays in place, closed, with its
  // outcome, instead of vanishing. Off restores the normal list and each card's own open state.
  const [statusFilter, setStatusFilter] = useState<{ bucket: RequirementBucket; ids: ReadonlySet<string>; request: DisclosureRequest } | null>(null);
  const activeFilter = statusFilter && items.some((a) => statusFilter.ids.has(a.id)) ? statusFilter : null;
  const filterOpen = activeFilter?.request ?? null;
  const toggleStatus = (bucket: RequirementBucket) =>
    setStatusFilter(
      activeFilter?.bucket === bucket
        ? null
        : { bucket, ids: new Set(items.filter((a) => bucketOf(a.status) === bucket).map((a) => a.id)), request: { stamp: nextStamp(), open: true } },
    );
  const inFilter = (a: ArtifactSummary) => activeFilter !== null && activeFilter.ids.has(a.id);
  const filteredOut = (a: ArtifactSummary) => activeFilter !== null && !activeFilter.ids.has(a.id);
  const list = (members: ArtifactSummary[]) => (
    <ul className="artifact-list">
      {members.map((a) => (
        <ArtifactCard
          hidden={filteredOut(a)}
          key={a.id}
          artifact={a}
          canReview={canReview}
          canEdit={canEdit}
          token={token}
          onApprove={onApprove}
          onReject={onReject}
          onChangeStatus={changeStatus}
          onSaved={onSaved}
          onGenerateTestCases={generateTests}
          collapsible={collapsible}
          reveal={latestRequest(focus?.id === a.id ? focus.request : null, inFilter(a) ? filterOpen : null)}
          focused={focus?.id === a.id}
          extraActions={cardExtra?.(a)}
        />
      ))}
    </ul>
  );
  // Small collections open every group; larger ones open only the first group with content.
  const firstFilled = groups?.findIndex((g) => g.items.length > 0) ?? -1;

  return (
    <CollectionSection
      id={id}
      title={title}
      count={items.length}
      summary={<StatusCounts items={items} lead={summary} active={activeFilter?.bucket ?? null} onToggle={toggleStatus} />}
      description={description ?? (id ? SECTION_GLOSSARY[id] && glossary(SECTION_GLOSSARY[id])?.definition : undefined)}
      bulkControls={collapsible || (groups?.length ?? 0) > 1}
      reveal={latestRequest(reveal, filterOpen)}
    >
      {groups ? (
        <CollectionGroups>
          {groups.map((g, i) => {
            const matches = activeFilter ? g.items.filter(inFilter).length : 0;
            return (
              <CollectionGroup
                key={g.key}
                code={g.code}
                eyebrow={g.requirementId ? undefined : groupEyebrow}
                label={g.label}
                count={g.items.length}
                countLabel={
                  activeFilter
                    ? `${matches} ${BUCKET_LABEL[activeFilter.bucket].toLowerCase()} of ${plural(g.items.length, noun[0], noun[1])}`
                    : plural(g.items.length, noun[0], noun[1])
                }
                emptyLabel={emptyGroupLabel}
                summary={statusSummary(g.items)}
                actions={groupActions?.(g)}
                defaultOpen={items.length <= 6 || i === firstFilled}
                reveal={latestRequest(
                  focus && g.items.some((a) => a.id === focus.id) ? focus.request : groupReveal?.(g),
                  matches > 0 ? filterOpen : null,
                )}
                hidden={activeFilter !== null && matches === 0}
              >
                {list(g.items)}
              </CollectionGroup>
            );
          })}
        </CollectionGroups>
      ) : (
        list(items)
      )}
    </CollectionSection>
  );
}

const CLARIFICATION_ORDER: { status: ClarificationQuestionData['clarificationStatus']; label: string }[] = [
  { status: 'Open', label: 'Open' },
  { status: 'Answered', label: 'Answered' },
  { status: 'Resolved', label: 'Resolved' },
  { status: 'NotApplicable', label: 'Not applicable' },
];

/** Clarification questions grouped by their existing status, open questions first and expanded. */
function ClarificationSection({
  questions,
  openCount,
  canAnswer,
  onAnswer,
}: {
  questions: ArtifactSummary[];
  openCount: number;
  canAnswer: boolean;
  onAnswer: (artifactId: string, answer: string, notApplicable: boolean) => Promise<unknown>;
}) {
  const statusOf = (q: ArtifactSummary) => (q.data as unknown as ClarificationQuestionData).clarificationStatus;
  const groups = CLARIFICATION_ORDER.map((o) => ({ ...o, items: questions.filter((q) => statusOf(q) === o.status) })).filter((g) => g.items.length > 0);
  const answer = async (artifactId: string, text: string, notApplicable: boolean) => {
    await onAnswer(artifactId, text, notApplicable);
  };
  const list = (items: ArtifactSummary[]) => (
    <ul className="cq-list">
      {items.map((q) => (
        <ClarificationQuestionCard key={q.id} artifact={q} canAnswer={canAnswer} onAnswer={answer} />
      ))}
    </ul>
  );

  return (
    <CollectionSection
      id="sec-clarifications"
      title="Clarification questions"
      count={questions.length}
      summary={openCount > 0 ? `${openCount} open` : 'All addressed'}
      description={glossary('clarification')?.definition}
      bulkControls={groups.length > 1}
    >
      {groups.length > 1 ? (
        <CollectionGroups>
          {groups.map((g, i) => (
            <CollectionGroup
              key={g.status}
              label={g.label}
              count={g.items.length}
              countLabel={plural(g.items.length, 'question', 'questions')}
              defaultOpen={g.status === 'Open' || (openCount === 0 && i === 0)}
            >
              {list(g.items)}
            </CollectionGroup>
          ))}
        </CollectionGroups>
      ) : (
        list(questions)
      )}
    </CollectionSection>
  );
}
