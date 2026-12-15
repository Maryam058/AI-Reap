/**
 * Controlled, fictional mock data for the "Nurse Route Management" project (Phase 4 UI tests).
 *
 * Shapes are the app's own: every object is checked against web/src/api/types.ts through `import type`
 * (erased at runtime, so nothing from the app is executed here). Artifact `data` payloads follow the
 * backend payload classes in src/AiReap.Application/Artifacts/Payloads (camelCase JSON).
 * No value comes from the real database.
 */
import type {
  AiPlanResult,
  AnalyzeRequirementResult,
  ArtifactSummary,
  ExtractionStatus,
  LifecycleStagePolicy,
  Project,
  ProjectDashboard,
  ProjectLifecycleState,
  ProjectMember,
  RequirementSource,
  SourceIdCoverage,
  Stakeholder,
  TraceabilityGaps,
  TraceabilityRow,
  AgentRunSummary,
  CopilotLimits,
  SrsDocumentVersions,
  ArtifactReview,
  ArtifactWorkRecord,
  ArtifactRelationship,
  ArtifactVersion,
  ImpactNotice,
} from '../../../../web/src/api/types';
import type { GetResolver } from '../apiGuard';

export const PROJECT_ID = '6e0f4d4a-0000-4000-8000-00000000a001';
export const SOURCE_ID = '6e0f4d4a-0000-4000-8000-00000000b001';
export const OTHER_PROJECT_ID = '6e0f4d4a-0000-4000-8000-00000000a002';
const T0 = '2026-12-01T09:00:00Z';
const T1 = '2026-12-10T14:30:00Z';

/** A signed-in Business Analyst: the role that sees the generation controls (which tests never click). */
export const BA_SESSION = {
  token: 'mock-token-ba-not-a-real-jwt',
  userId: '6e0f4d4a-0000-4000-8000-0000000c0001',
  email: 'e2e.ba@example.invalid',
  displayName: 'Bea Analyst',
  roles: ['BusinessAnalyst'],
};

export const PROJECT: Project = {
  id: PROJECT_ID,
  name: 'Nurse Route Management',
  description: 'Plan and track daily home-visit routes for community nurses.',
  businessProblem: 'Nurses lose time planning visit order by hand and coordinators cannot see who is where.',
  objectives: 'Cut route planning time; give coordinators a live view of visits.',
  scope: 'Route planning, visit reassignment and visit check-in. Billing is out of scope.',
  domain: 'Community healthcare',
  targetUsers: 'Community nurses, visit coordinators',
  technologyPreferences: null,
  constraints: null,
  expectedTimeline: null,
  status: 2, // Analysis
  createdAt: T0,
  updatedAt: T1,
};

/** A second project so the list and search have something to filter out. */
export const OTHER_PROJECT: Project = {
  id: OTHER_PROJECT_ID,
  name: 'Ward Supply Tracker',
  description: 'Track consumable stock on hospital wards.',
  status: 1,
  createdAt: T0,
  updatedAt: '2026-12-05T10:00:00Z',
};

const SRS_TEXT = [
  '1 Introduction',
  'This document specifies the Nurse Route Management system.',
  '2 Functional requirements',
  'NRM-FR-01 The system shall generate a daily visit route for each nurse.',
  'NRM-FR-02 The system shall let a coordinator reassign a visit to another nurse.',
  'NRM-FR-03 The system shall record the check-in time of each visit.',
  '3 Non-functional requirements',
  'NRM-NFR-01 Route generation shall complete within 5 seconds for 40 visits.',
  'NRM-NFR-02 Patient data shall be encrypted in transit.',
  '4 Acceptance criteria',
  'NRM-AC-01 Given a nurse with visits, when the route is generated, then visits are ordered by planned time.',
].join('\n');

export const SOURCE: RequirementSource = {
  id: SOURCE_ID,
  projectId: PROJECT_ID,
  sourceType: 2, // FileUpload
  rawText: SRS_TEXT,
  originalFileName: 'Nurse_Route_Management_SRS.docx',
  createdAt: T0,
  originalDocument: null,
  documentId: '6e0f4d4a-0000-4000-8000-00000000d001',
  versionNumber: 1,
  versionStatus: 2, // Processed
};

const id = (n: number) => `6e0f4d4a-0000-4000-8000-${String(n).padStart(12, '0')}`;

function artifact(n: number, artifactType: number, code: string, title: string, status: number, data: Record<string, unknown>, extra: Partial<ArtifactSummary> = {}): ArtifactSummary {
  return {
    id: id(n),
    projectId: PROJECT_ID,
    artifactType,
    code,
    title,
    priority: artifactType === 0 || artifactType === 1 ? 2 : null,
    status,
    origin: 0,
    requirementSourceId: SOURCE_ID,
    data,
    currentVersion: 1,
    createdAt: T0,
    updatedAt: T1,
    approvedVersion: status === 3 ? 1 : null,
    ...extra,
  };
}

const frData = (originalId: string, text: string, actor: string, expected: string) => ({
  actor,
  preconditions: null,
  inputs: null,
  processing: null,
  expectedResult: expected,
  dependencies: [],
  sourceReferences: [],
  sourceIds: [originalId],
  dependsOnSourceIds: [],
  requirementOrigin: 'explicit',
  derivationNote: null,
  assumedClarifications: [],
  evidence: [],
  evidenceStatus: null,
  unsupportedNumbers: [],
  evidenceCheck: null,
  description: text,
  provenance: 'srs',
  originalId,
  originalText: text,
});

export const FR_1 = artifact(1, 0, 'FR-001', 'Generate a daily visit route for each nurse', 3, frData('NRM-FR-01', 'The system shall generate a daily visit route for each nurse.', 'Nurse', 'A route listing the day’s visits in order.'));
export const FR_2 = artifact(2, 0, 'FR-002', 'Reassign a visit to another nurse', 2, frData('NRM-FR-02', 'The system shall let a coordinator reassign a visit to another nurse.', 'Coordinator', 'The visit appears on the new nurse’s route.'));
export const FR_3 = artifact(3, 0, 'FR-003', 'Record visit check-in time', 1, frData('NRM-FR-03', 'The system shall record the check-in time of each visit.', 'Nurse', 'The check-in time is stored with the visit.'));

const nfrData = (originalId: string, text: string, category: string, targetValue: string | null) => ({
  category,
  description: text,
  targetValue,
  assumptionStatus: targetValue ? 'confirmed' : null,
  sourceIds: [originalId],
  requirementOrigin: 'explicit',
  derivationNote: null,
  assumedClarifications: [],
  evidence: [],
  evidenceStatus: null,
  unsupportedNumbers: [],
  evidenceCheck: null,
  targetOrigin: targetValue ? 'stated' : null,
  targetSupport: null,
  provenance: 'srs',
  originalId,
  originalText: text,
  originalCategory: category,
});

export const NFR_1 = artifact(11, 1, 'NFR-001', 'Route generation completes within 5 seconds', 3, nfrData('NRM-NFR-01', 'Route generation shall complete within 5 seconds for 40 visits.', 'Performance', '5 seconds for 40 visits'));
export const NFR_2 = artifact(12, 1, 'NFR-002', 'Encrypt patient data in transit', 1, nfrData('NRM-NFR-02', 'Patient data shall be encrypted in transit.', 'Security', null));

export const RAC_1 = artifact(21, 13, 'RAC-001', 'Visits are ordered by planned time', 1, {
  description: 'Given a nurse with visits, when the route is generated, then visits are ordered by planned time.',
  sourceIds: ['NRM-AC-01'],
  coversSourceIds: ['NRM-FR-01'],
  covers: 'NRM-FR-01',
  requirementOrigin: 'explicit',
  evidence: [],
  evidenceStatus: null,
  evidenceCheck: null,
  provenance: 'srs',
  originalId: 'NRM-AC-01',
  originalText: 'Given a nurse with visits, when the route is generated, then visits are ordered by planned time.',
  given: 'a nurse with visits',
  when: 'the route is generated',
  then: 'visits are ordered by planned time',
});

export const US_1 = artifact(31, 3, 'US-001', 'As a nurse I want my day’s route generated', 1, {
  persona: 'Community nurse',
  valueStatement: 'so that I spend less time planning visit order',
});

export const AC_1 = artifact(41, 4, 'AC-001', 'Route lists every visit for the day', 1, {
  given: 'a nurse with 6 visits today',
  when: 'the route is generated',
  then: 'all 6 visits appear in the route',
  kind: 'positive',
});

export const DESIGN_1 = artifact(51, 6, 'DES-001', 'Route planning service design', 1, {
  architectureOverview: 'A route-planning service orders visits by planned time and travel distance.',
  modules: ['Route planner', 'Visit store'],
  integrationPoints: null,
  authentication: null,
  backgroundProcessing: null,
  caching: null,
  logging: null,
  deploymentConsiderations: null,
});

export const TASK_1 = artifact(61, 9, 'TASK-001', 'Implement route ordering', 1, {
  description: 'Order a nurse’s visits for the day by planned time.',
  taskType: 'Backend',
  dependencies: [],
  suggestedRole: 'Developer',
  estimate: '2d',
});

export const TEST_1 = artifact(71, 10, 'TC-001', 'Route lists visits in planned order', 1, {
  preconditions: 'A nurse has 3 visits with different planned times.',
  steps: ['Open the nurse’s route', 'Generate the route'],
  expectedResult: 'Visits are listed earliest first.',
  testKind: 'positive',
});

export const ARTIFACTS: ArtifactSummary[] = [FR_1, FR_2, FR_3, NFR_1, NFR_2, RAC_1, US_1, AC_1, DESIGN_1, TASK_1, TEST_1];

const ref = (a: ArtifactSummary) => ({ id: a.id, code: a.code, title: a.title });
const emptyRow = (fr: ArtifactSummary): TraceabilityRow => ({
  functionalRequirementId: fr.id,
  functionalRequirementCode: fr.code,
  functionalRequirementTitle: fr.title,
  businessObjectives: [],
  businessRules: [],
  userStories: [],
  acceptanceCriteria: [],
  designArtifacts: [],
  dataEntities: [],
  apiSpecifications: [],
  implementationTasks: [],
  testCases: [],
});

/** FR-001 is traced end to end; FR-002 and FR-003 have no story, task or test yet (the "missing" cases). */
export const MATRIX: TraceabilityRow[] = [
  { ...emptyRow(FR_1), userStories: [ref(US_1)], acceptanceCriteria: [ref(AC_1)], designArtifacts: [ref(DESIGN_1)], implementationTasks: [ref(TASK_1)], testCases: [ref(TEST_1)] },
  emptyRow(FR_2),
  emptyRow(FR_3),
];

export const GAPS: TraceabilityGaps = {
  orphans: [],
  untracedNonFunctionalRequirements: [ref(NFR_2)],
  nonFunctionalRequirementCount: 2,
  nonFunctionalTestCoverage: [
    { id: NFR_1.id, code: NFR_1.code, title: NFR_1.title, category: 'Performance', testCases: [] },
    { id: NFR_2.id, code: NFR_2.code, title: NFR_2.title, category: 'Security', testCases: [] },
  ],
};

export const DASHBOARD: ProjectDashboard = {
  functionalRequirementCount: 3,
  nonFunctionalRequirementCount: 2,
  businessRuleCount: 0,
  userStoryCount: 1,
  acceptanceCriterionCount: 1,
  openClarificationCount: 0,
  approvedCount: 2,
  pendingReviewCount: 1,
  rejectedCount: 0,
  conflictCount: 0,
  recentChanges: [{ code: 'FR-002', title: FR_2.title, artifactType: 'FunctionalRequirement', status: 'UnderReview', updatedAt: T1 }],
  openImpactNoticeCount: 0,
  testedFunctionalRequirementCount: 1,
  requirementsNeedingReviewCount: 3,
};

const noKinds = { functional: 0, nonFunctional: 0, acceptanceCriteria: 0, total: 0 };

/** Extraction already finished and autoExtract is false, so the page never starts extraction by itself. */
export const EXTRACTION: ExtractionStatus = {
  state: 'completed',
  lastRunAt: T1,
  promptTemplateVersion: 'v7',
  analysisDone: true,
  autoExtract: false,
  present: { functional: 3, nonFunctional: 2, acceptanceCriteria: 1, total: 6 },
  extracted: { functional: 3, nonFunctional: 2, acceptanceCriteria: 1, total: 6 },
  otherIds: 0,
  missingIds: [],
  ids: [
    { id: 'NRM-FR-01', kind: 'functional', section: '2', extracted: true, artifactCode: 'FR-001' },
    { id: 'NRM-FR-02', kind: 'functional', section: '2', extracted: true, artifactCode: 'FR-002' },
    { id: 'NRM-FR-03', kind: 'functional', section: '2', extracted: true, artifactCode: 'FR-003' },
    { id: 'NRM-NFR-01', kind: 'non_functional', section: '3', extracted: true, artifactCode: 'NFR-001' },
    { id: 'NRM-NFR-02', kind: 'non_functional', section: '3', extracted: true, artifactCode: 'NFR-002' },
    { id: 'NRM-AC-01', kind: 'acceptance_criterion', section: '4', extracted: true, artifactCode: 'RAC-001' },
  ],
  suggestions: { pending: 0, alreadyCovered: 0, accepted: 0, rejected: 0, pendingFunctional: 0, pendingNonFunctional: 0, pendingAcceptanceCriteria: 0 },
  needsClarification: { openQuestions: 0, unclearRequirementSuggestions: 0, total: 0 },
  gapAnalysis: { state: 'completed', gaps: [], hasGaps: false },
  additionalGeneration: { state: 'none_needed', lastRunAt: null, decidedAt: null, generated: noKinds },
};

export const ANALYSIS: AnalyzeRequirementResult = {
  actors: ['Nurse', 'Coordinator'],
  capabilities: ['Generate daily routes', 'Reassign visits', 'Record check-in'],
  dataElements: ['Visit', 'Route', 'Nurse'],
  notes: [],
  clarificationQuestions: [],
  reused: true,
  stale: false,
  analysisVersion: 'v7',
  analyzedAt: T1,
};

export const COVERAGE: SourceIdCoverage = {
  status: 'complete',
  definedCount: 5,
  covered: ['NRM-FR-01', 'NRM-FR-02', 'NRM-FR-03', 'NRM-NFR-01', 'NRM-NFR-02'],
  uncovered: [],
  coveredOnlyByRejected: [],
  mentionedOnly: [],
};

export function aiPlan(operation: 'analyze' | 'generate'): AiPlanResult {
  return {
    operation,
    requirementSourceId: SOURCE_ID,
    generatedAt: T1,
    context: { sourceTokens: 400, systemPromptTokens: 900, fixedContextTokens: { min: 0, max: 0, exact: true }, clarificationItems: 0, clarificationTokens: 0, businessObjectives: 0, documentExcerptCandidates: 0 },
    route: { primary: 'Mock', fallback: null, primaryCooldownUntil: null, expectedFirst: 'Mock', configurationError: null },
    providers: [],
    overall: { status: 'WithinLimits', summary: 'Mock plan: within limits.' },
    caveats: [],
  };
}

const POLICY_STAGES: [number, string, string, boolean][] = [
  [0, 'Draft', 'BusinessAnalyst', false],
  [1, 'Requirements Gathering', 'BusinessAnalyst', false],
  [2, 'Analysis', 'BusinessAnalyst', true],
  [3, 'Design', 'Developer', true],
  [4, 'Approved', 'BusinessAnalyst', false],
  [5, 'Implementation', 'Developer', false],
  [6, 'Testing', 'QA', true],
  [7, 'Completed', 'Reviewer', false],
];
export const POLICY: LifecycleStagePolicy[] = POLICY_STAGES.map(([status, label, ownerRole, gated]) => ({
  status,
  label,
  ownerRole,
  next: status < 7 ? status + 1 : null,
  leavingIsGated: gated,
  gateApproverRole: gated ? 'Reviewer' : null,
}));

/**
 * At Analysis with two failing exit checks. "analysis.chain" / "no-story" is one the app maps to a
 * missing-artifact kind (lib/missingArtifacts), so it drives the "Generate Missing …" indicator.
 * Every action flag is false: the stage can't be advanced, submitted or decided from these screens.
 */
export const LIFECYCLE: ProjectLifecycleState = {
  projectId: PROJECT_ID,
  status: 2,
  stageLabel: 'Analysis',
  ownerRole: 'BusinessAnalyst',
  nextStatus: 3,
  nextIsGated: true,
  requiresSignOff: true,
  exitChecks: [
    { label: 'Requirement sources analysed', passed: true, detail: '1 of 1 analysed' },
    {
      label: 'Every functional requirement has a user story and acceptance criteria',
      passed: false,
      detail: '2 functional requirements have no user story',
      guidance: {
        key: 'analysis.chain',
        kind: 'action',
        howTo: 'Write or generate a user story, with acceptance criteria, for each functional requirement.',
        dependsOn: [],
        blockers: [
          {
            reason: 'no-story',
            kind: 'action',
            title: 'Functional requirements without a user story',
            instruction: 'Add a user story to each.',
            fixRoles: ['Administrator', 'BusinessAnalyst'],
            callerCanFix: true,
            callerNote: null,
            assignees: [BA_SESSION.userId],
            destination: { area: 'analysis', section: null },
            items: [FR_2, FR_3].map((fr) => ({ artifactId: fr.id, code: fr.code, title: fr.title, artifactType: 0, status: fr.status, requirementSourceId: SOURCE_ID })),
            totalCount: 2,
            hiddenCount: 0,
          },
        ],
      },
    },
    { label: 'All requirements approved', passed: false, detail: '2 of 5 approved' },
  ],
  readyToAdvance: false,
  pendingTransition: null,
  evidenceGaps: [],
  actions: { canAdvance: false, canSubmitForApproval: false, canDecide: false, canWithdraw: false, canRollback: false, canOverride: false, advanceIsOverride: false, decideIsOverride: false },
  history: [],
};

export const STAKEHOLDERS: Stakeholder[] = [
  { id: id(901), projectId: PROJECT_ID, name: 'Community Nursing Lead', roleInProject: 'Sponsor', contactInfo: null },
  { id: id(902), projectId: PROJECT_ID, name: 'Visit Coordinators', roleInProject: 'Primary users', contactInfo: null },
];

export const MEMBERS: ProjectMember[] = [
  { id: id(911), projectId: PROJECT_ID, userId: BA_SESSION.userId, email: BA_SESSION.email, displayName: BA_SESSION.displayName, addedByUserId: BA_SESSION.userId, addedAt: T0, role: 'BusinessAnalyst', isActive: true },
];

export const AGENT_SUMMARY: AgentRunSummary = {
  projectId: PROJECT_ID,
  currentProjectStatus: 2,
  totalRuns: 0,
  active: 0,
  awaitingDecision: 0,
  failed: 0,
  completed: 0,
  rejected: 0,
  byLifecycleStage: [],
  recentRuns: [],
};

export const COPILOT_LIMITS: CopilotLimits = { maxQuestionChars: 2000 };

/** One SRS document with a single version (V1), the active baseline. */
export const SRS_VERSIONS: SrsDocumentVersions = {
  documentId: SOURCE.documentId!,
  projectId: PROJECT_ID,
  documentName: SOURCE.originalFileName,
  latestComparedVersionId: SOURCE_ID,
  latestComparedVersionNumber: 1,
  activeBaselineVersionId: SOURCE_ID,
  activeBaselineVersionNumber: 1,
  pendingVersionId: null,
  versions: [
    {
      sourceId: SOURCE_ID,
      versionNumber: 1,
      fileName: SOURCE.originalFileName,
      sourceType: 2,
      originalFormat: 'docx',
      originalLength: 18_432,
      sha256: null,
      textLength: SRS_TEXT.length,
      createdByUserId: BA_SESSION.userId,
      createdAt: T0,
      status: 2,
      isLatestCompared: true,
      isActiveBaseline: true,
      review: null,
    },
  ],
  comparisonBlockers: [],
};

export const NO_REVIEWS: ArtifactReview[] = [];
export const NO_WORK_RECORDS: ArtifactWorkRecord[] = [];

/** The second project, at Requirements Gathering, for the project list. */
export const OTHER_LIFECYCLE: ProjectLifecycleState = {
  ...LIFECYCLE,
  projectId: OTHER_PROJECT_ID,
  status: 1,
  stageLabel: 'Requirements Gathering',
  nextStatus: 2,
  nextIsGated: false,
  requiresSignOff: false,
  exitChecks: [{ label: 'A requirement source added', passed: false, detail: 'No sources yet' }],
};

/** Backend RelationshipType enum (src/AiReap.Domain/Enums/RelationshipType.cs), by position. */
const REL = { DerivedFrom: 0, Implements: 1, TestedBy: 2 } as const;
const rel = (a: ArtifactSummary, relationshipType: number, isOutgoing: boolean): ArtifactRelationship => ({
  relatedArtifactId: a.id,
  relatedArtifactCode: a.code,
  relatedArtifactTitle: a.title,
  relatedArtifactType: a.artifactType,
  relationshipType,
  isOutgoing,
});

/** FR-001's links: the story is derived from it, the task implements it, the test case tests it. */
export const RELATIONSHIPS: Record<string, ArtifactRelationship[]> = {
  [FR_1.id]: [rel(US_1, REL.DerivedFrom, false), rel(TASK_1, REL.Implements, false), rel(TEST_1, REL.TestedBy, true)],
};

export const versionsOf = (a: ArtifactSummary): ArtifactVersion[] => [
  { versionNumber: 1, data: a.data, changedByUserId: BA_SESSION.userId, changedAt: a.createdAt, reason: null, origin: a.origin, title: a.title, priority: a.priority, status: a.status },
];
export const NO_IMPACT_NOTICES: ImpactNotice[] = [];

const ok = (body: unknown) => ({ status: 200, body });

/**
 * Answers every backend GET the project screens make (found by visiting each route behind the guard).
 * Anything else falls through to the guard's local 404 and is listed in the test's annotations.
 */
export const nurseRouteResolver: GetResolver = (path, query) => {
  const p = `/api/projects/${PROJECT_ID}`;
  const s = `/api/requirement-sources/${SOURCE_ID}`;
  switch (path) {
    case '/api/projects':
      return ok([PROJECT, OTHER_PROJECT]);
    case '/api/notifications':
      return ok([]);
    case '/api/lifecycle/policy':
      return ok(POLICY);
    case p:
      return ok(PROJECT);
    case `${p}/lifecycle`:
      return ok(LIFECYCLE);
    case `${p}/dashboard`:
      return ok(DASHBOARD);
    case `${p}/artifacts`: {
      const type = query.get('type');
      const source = query.get('requirementSourceId');
      return ok(ARTIFACTS.filter((a) => (type === null || a.artifactType === Number(type)) && (!source || a.requirementSourceId === source)));
    }
    case `${p}/traceability-matrix`:
      return ok(MATRIX);
    case `${p}/traceability-gaps`:
      return ok(GAPS);
    case `${p}/requirement-sources`:
      return ok([SOURCE]);
    case `${p}/stakeholders`:
      return ok(STAKEHOLDERS);
    case `${p}/members`:
      return ok(MEMBERS);
    case `${p}/agent-runs/summary`:
      return ok(AGENT_SUMMARY);
    case `${p}/copilot/limits`:
      return ok(COPILOT_LIMITS);
    case `${s}/clarification-questions`:
      return ok([]);
    case `${s}/analysis`:
      return ok(ANALYSIS);
    case `${s}/extraction-status`:
      return ok(EXTRACTION);
    case `${s}/source-id-coverage`:
      return ok(COVERAGE);
    case `${s}/ai-plan`:
      return ok(aiPlan(query.get('operation') === 'generate' ? 'generate' : 'analyze'));
    case `/api/projects/${OTHER_PROJECT_ID}`:
      return ok(OTHER_PROJECT);
    case `/api/projects/${OTHER_PROJECT_ID}/lifecycle`:
      return ok(OTHER_LIFECYCLE);
    case `${s}/versions`:
      return ok(SRS_VERSIONS);
    default:
      for (const a of ARTIFACTS) {
        const base = `/api/artifacts/${a.id}`;
        if (path === `${base}/reviews`) return ok(NO_REVIEWS);
        if (path === `${base}/work-records`) return ok(NO_WORK_RECORDS);
        if (path === `${base}/versions`) return ok(versionsOf(a));
        if (path === `${base}/relationships`) return ok(RELATIONSHIPS[a.id] ?? []);
        if (path === `${base}/impact-notices`) return ok(NO_IMPACT_NOTICES);
      }
      return undefined;
  }
};
