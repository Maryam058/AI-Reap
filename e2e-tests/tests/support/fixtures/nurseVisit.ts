/**
 * Mock data for the "Nurse Visit Scheduler & Route Planner" project (Phase 5 UI tests).
 *
 * Where the structure comes from (read-only, nothing is written outside e2e-tests):
 *  - The SRS text and its requirement IDs: the repo's committed test fixture
 *    tests/AiReap.Tests/Fixtures/NurseRoute/nurse-route.srs.txt (the Nurse Visit SRS:
 *    GUI-SH/VS/MP/RP/PG functional families, GUI-NF non-functional, AC-01..13 with "Covers").
 *  - The extracted requirements: the recorded v6 extraction response in the same folder
 *    (nurse-route.v6-response.json): 43 FR, 14 NFR, 13 stated AC and 4 AI suggestions, with their real
 *    titles, actors, priorities, categories, original IDs/text and evidence quotes.
 *  - Shapes: web/src/api/types.ts through `import type` (erased at runtime) and the backend payload
 *    classes in src/AiReap.Application/Artifacts/Payloads (camelCase JSON).
 * Nothing is read from the database. GUIDs, people, statuses, review state and the small downstream
 * chain (story, criteria, design, data entity, API, task, tests, questions) are fictional.
 */
import * as fs from 'node:fs';
import * as path from 'node:path';
import type {
  AgentDefinition,
  AgentRun,
  AgentRunSummary,
  AiExecution,
  AiPlanResult,
  AnalyzeRequirementResult,
  ArtifactRelationship,
  ArtifactReview,
  ArtifactSummary,
  ArtifactVersion,
  BlockerGroup,
  ArtifactWorkRecord,
  CopilotLimits,
  ExtractionStatus,
  ImpactNotice,
  LifecycleReview,
  LifecycleStagePolicy,
  Project,
  ProjectDashboard,
  ProjectDocument,
  ProjectLifecycleState,
  ProjectMember,
  RequirementSource,
  SourceIdCoverage,
  SrsDocumentVersions,
  StageActivity,
  StageReviewSummary,
  Stakeholder,
  SuggestedRequirementData,
  TraceabilityGaps,
  TraceabilityRow,
} from '../../../../web/src/api/types';
import type { GetResolver } from '../apiGuard';

// ───────────────────────────────────────────────────────────── source material (repo test fixtures)
const FIXTURE_DIR = path.resolve(__dirname, '../../../../tests/AiReap.Tests/Fixtures/NurseRoute');
export const SRS_TEXT = fs.readFileSync(path.join(FIXTURE_DIR, 'nurse-route.srs.txt'), 'utf8').replace(/\r\n/g, '\n');

interface V6Evidence { from: string; quote: string; sourceId: string | null; ref: string | null }
interface V6Fr {
  title: string; actor: string; priority: string; originalId: string; originalText: string; originalPriority: string | null;
  description: string; preconditions: string | null; inputs: string | null; processing: string | null; expectedResult: string | null;
  dependencies: string[]; businessObjectiveCodes: string[]; sourceReferences: string[]; sourceIds: string[]; dependsOnSourceIds: string[];
  requirementOrigin: string; derivationNote: string | null; assumedClarifications: string[]; evidence: V6Evidence[];
}
interface V6Nfr {
  title: string; category: string; originalId: string; originalText: string; originalPriority: string | null; originalCategory: string | null;
  description: string; targetValue: string | null; targetOrigin: string | null; sourceIds: string[]; requirementOrigin: string;
  derivationNote: string | null; assumedClarifications: string[]; evidence: V6Evidence[];
}
interface V6Ac { title: string; originalId: string; originalText: string; covers: string; coversSourceIds: string[]; evidence: V6Evidence[] }
interface V6Suggestion {
  type: 'Functional' | 'NonFunctional' | 'AcceptanceCriterion'; title: string; description: string; actor: string | null; category: string | null;
  targetValue: string | null; reason: string; gapType: string; relatedSourceIds: string[]; businessObjectiveCodes: string[];
  requirementOrigin: string; assumedClarifications: string[]; evidence: V6Evidence[];
}
interface V6Response { functionalRequirements: V6Fr[]; nonFunctionalRequirements: V6Nfr[]; statedAcceptanceCriteria: V6Ac[]; suggestedRequirements: V6Suggestion[] }
const V6 = JSON.parse(fs.readFileSync(path.join(FIXTURE_DIR, 'nurse-route.v6-response.json'), 'utf8')) as V6Response;

/** The SRS heading each ID first appears under, as the source text lays it out (e.g. "3.2 Visit Scheduler"). */
const SECTION_OF: Record<string, string> = (() => {
  const out: Record<string, string> = {};
  let heading = '';
  for (const line of SRS_TEXT.split('\n')) {
    if (/^\d+(\.\d+)?\.? [A-Z]/.test(line)) heading = line.trim();
    for (const m of line.matchAll(/\b(GUI-[A-Z]{2}-\d{2}|AC-\d{2})\b/g)) if (!(m[1] in out)) out[m[1]] = heading;
  }
  return out;
})();
const sectionNumber = (id: string) => (SECTION_OF[id] ?? '').split(' ')[0].replace(/\.$/, '');

// ───────────────────────────────────────────────────────────── identities
const gid = (n: number) => `7a1c0e55-0000-4000-8000-${String(n).padStart(12, '0')}`;
export const PROJECT_ID = gid(0xa001);
export const SOURCE_ID = gid(0xb001);
export const NURSE_ROUTE_ID = gid(0xa002);
export const TRIAGE_ID = gid(0xa003);
const T0 = '2026-11-24T09:00:00Z';
const T1 = '2026-11-24T17:35:00Z';
const T2 = '2026-12-12T11:20:00Z';

/** A signed-in Business Analyst (mock session; no login request is made). */
export const BA_SESSION = {
  token: 'mock-token-nv-ba-not-a-real-jwt',
  userId: gid(0xc001),
  email: 'e2e.nv.ba@example.invalid',
  displayName: 'Nadia Analyst',
  roles: ['BusinessAnalyst'],
};
const REVIEWER_ID = gid(0xc002);

export const PROJECT: Project = {
  id: PROJECT_ID,
  name: 'Nurse Visit Scheduler & Route Planner',
  description: 'A two-screen, map-first Nurse Visit Scheduling tool: Visit Scheduler and Route Planner.',
  businessProblem: 'The Voice Resource Management app shows many screens; coordinators need one map-first place to schedule visits and plan routes.',
  objectives: 'Schedule nurse visits on a map; plan, save and export routes.',
  scope: 'Application shell, Visit Scheduler, Route Planner and shared components. Scheduling and routing algorithms are out of scope.',
  domain: 'Community healthcare',
  targetUsers: 'Scheduling coordinators',
  technologyPreferences: 'Streamlit, Leaflet 1.9.4, OpenStreetMap',
  constraints: null,
  expectedTimeline: null,
  status: 2, // Analysis
  createdAt: T0,
  updatedAt: T2,
};

/** Two other projects so search and filters have something to tell apart ("nurse" matches two). */
export const NURSE_ROUTE: Project = {
  id: NURSE_ROUTE_ID,
  name: 'Nurse Route Management',
  description: 'Plan and track daily home-visit routes for community nurses.',
  status: 3,
  createdAt: '2026-12-08T09:00:00Z',
  updatedAt: '2026-12-10T09:00:00Z',
};
export const TRIAGE: Project = {
  id: TRIAGE_ID,
  name: 'Triage Assessment Module',
  description: 'Structured emergency triage assessments.',
  status: 1,
  createdAt: '2026-11-01T09:00:00Z',
  updatedAt: '2026-11-20T09:00:00Z',
};

export const SOURCE_FILE = 'Nurse_Visit_Scheduler_SRS.pdf';
export const SOURCE: RequirementSource = {
  id: SOURCE_ID,
  projectId: PROJECT_ID,
  sourceType: 2, // FileUpload
  rawText: SRS_TEXT,
  originalFileName: SOURCE_FILE,
  createdAt: T0,
  originalDocument: null, // only on a single-source read; the list never carries it
  documentId: SOURCE_ID,
  versionNumber: 1,
  versionStatus: null,
};

// ───────────────────────────────────────────────────────────── artifacts
const STATUS = { AiGenerated: 0, Draft: 1, UnderReview: 2, Approved: 3, Rejected: 4 } as const;
const PRIORITY: Record<string, number> = { Low: 0, Medium: 1, High: 2, Critical: 3 };
let seq = 0;
function artifact(artifactType: number, code: string, title: string, status: number, data: object, priority: number | null = null, extra: Partial<ArtifactSummary> = {}): ArtifactSummary {
  seq += 1;
  return {
    id: gid(0x10000 + seq),
    projectId: PROJECT_ID,
    artifactType,
    code,
    title,
    priority,
    status,
    origin: 0,
    requirementSourceId: SOURCE_ID,
    data: data as Record<string, unknown>,
    currentVersion: 1,
    createdAt: T1,
    updatedAt: status === STATUS.AiGenerated ? T1 : T2,
    approvedVersion: status === STATUS.Approved ? 1 : null,
    ...extra,
  };
}
const pad = (n: number) => String(n).padStart(3, '0');
/** RequirementEvidence.CheckVersion: the server stamps every checked payload with it. */
const EVIDENCE_CHECK = 'SourceEvidence-v1';
const verified = (ev: V6Evidence[]) => ev.map((e) => ({ ...e, status: 'verified' as const }));

/** Review state (fictional): a few FRs decided, the rest still as the AI produced them. */
const FR_STATUS: Record<number, number> = { 1: STATUS.Approved, 2: STATUS.Approved, 3: STATUS.Approved, 4: STATUS.UnderReview, 5: STATUS.Rejected, 6: STATUS.Draft };

export const FRS: ArtifactSummary[] = V6.functionalRequirements.map((f, i) => {
  const { title, priority, businessObjectiveCodes: _bo, ...rest } = f;
  return artifact(0, `FR-${pad(i + 1)}`, title, FR_STATUS[i + 1] ?? STATUS.AiGenerated, {
    ...rest,
    evidence: verified(f.evidence),
    evidenceStatus: 'verified',
    unsupportedNumbers: [],
    evidenceCheck: EVIDENCE_CHECK,
    sourceSection: SECTION_OF[f.originalId] ?? null,
    provenance: 'srs',
  }, PRIORITY[priority] ?? 1);
});

export const NFRS: ArtifactSummary[] = V6.nonFunctionalRequirements.map((n, i) =>
  artifact(1, `NFR-${pad(i + 1)}`, n.title, i === 0 ? STATUS.Approved : STATUS.AiGenerated, {
    ...n,
    assumptionStatus: null,
    targetSupport: null,
    evidence: verified(n.evidence),
    evidenceStatus: 'verified',
    unsupportedNumbers: [],
    evidenceCheck: EVIDENCE_CHECK,
    provenance: 'srs',
    // Kept only when the SRS's own category differs from the saved one (RequirementGenerationService).
    originalCategory: n.originalCategory && n.originalCategory.toLowerCase() !== n.category.toLowerCase() ? n.originalCategory : null,
  }, 1),
);

/**
 * The IDs a "Covers" cell names, as the server saves them (SrsIdExtractor.References): "GUI-SH-01–03" is a
 * range, "GUI-VS-01–03, 14" and "GUI-RP-04, 06" continue the last family with a bare number.
 */
export function expandCovers(covers: string): string[] {
  const out: string[] = [];
  let family = '';
  for (const part of covers.split(/,\s*/)) {
    const m = /^(?:([A-Z]+(?:-[A-Z]+)*)-)?(\d+)(?:[–—-](\d+))?$/.exec(part.trim());
    if (!m) continue;
    if (m[1]) family = m[1];
    const first = Number(m[2]);
    const last = m[3] ? Number(m[3]) : first;
    for (let n = first; n <= last; n++) out.push(`${family}-${String(n).padStart(m[2].length, '0')}`);
  }
  return out;
}

export const RACS: ArtifactSummary[] = V6.statedAcceptanceCriteria.map((a, i) =>
  artifact(13, `RAC-${pad(i + 1)}`, a.title, STATUS.AiGenerated, {
    description: a.originalText,
    sourceIds: [a.originalId],
    coversSourceIds: a.coversSourceIds.length ? a.coversSourceIds : expandCovers(a.covers),
    covers: a.covers,
    sourceSection: SECTION_OF[a.originalId] ?? null,
    requirementOrigin: 'explicit',
    evidence: verified(a.evidence),
    evidenceStatus: 'verified',
    evidenceCheck: EVIDENCE_CHECK,
    provenance: 'srs',
    originalId: a.originalId,
    originalText: a.originalText,
  }),
);

/**
 * The four AI suggestions in four review states the Analysis screen shows apart:
 *  SUG-001 (ambiguous screen width)  → pending, "needs clarification"
 *  SUG-002 (map load time)           → pending NFR addition
 *  SUG-003 (save-error criterion)    → accepted, became RAC-014 (accepted_suggestion)
 *  SUG-004 (Fill gaps disabled)      → already covered by the FR citing GUI-VS-02
 */
const [S1, S2, S3, S4] = V6.suggestedRequirements;
const fillGapsFr = FRS.find((f) => (f.data as { originalId?: string }).originalId === 'GUI-VS-02')!;
function suggestionData(s: V6Suggestion, extra: Partial<SuggestedRequirementData> = {}): SuggestedRequirementData {
  return {
    requirementType: s.type,
    description: s.description,
    actor: s.actor,
    category: s.category,
    targetValue: s.targetValue,
    reason: s.reason,
    gapType: s.gapType,
    relatedSourceIds: s.relatedSourceIds,
    businessObjectiveCodes: s.businessObjectiveCodes,
    assumedClarifications: s.assumedClarifications,
    requirementOrigin: s.requirementOrigin,
    evidence: s.evidence.map((e) => ({ ...e, status: 'verified' as const })),
    evidenceStatus: 'verified',
    overlaps: [],
    ...extra,
  };
}
const RAC_ACCEPTED_ID = gid(0x20014);
export const SUG_UNCLEAR = artifact(12, 'SUG-001', S1.title, STATUS.AiGenerated, suggestionData(S1), 1);
export const SUG_PENDING = artifact(12, 'SUG-002', S2.title, STATUS.AiGenerated, suggestionData(S2), 1);
export const SUG_ACCEPTED = artifact(12, 'SUG-003', S3.title, STATUS.Approved, suggestionData(S3, {
  decision: 'accepted', decidedByUserId: BA_SESSION.userId, decidedAt: T2, acceptedArtifactId: RAC_ACCEPTED_ID, acceptedArtifactCode: 'RAC-014',
}), 1);
export const SUG_COVERED = artifact(12, 'SUG-004', S4.title, STATUS.AiGenerated, suggestionData(S4, {
  coveredBy: [{ code: fillGapsFr.code, sourceId: 'GUI-VS-02', title: fillGapsFr.title, similarity: 0.97, basis: 'wording' }],
  coverageBasis: 'wording',
}), 1);
export const SUGGESTIONS = [SUG_UNCLEAR, SUG_PENDING, SUG_ACCEPTED, SUG_COVERED];

/** The accepted suggestion as a requirement-level criterion: listed apart from the SRS's own. */
export const RAC_ACCEPTED: ArtifactSummary = {
  ...artifact(13, 'RAC-014', S3.title, STATUS.Draft, {
    description: S3.description,
    sourceIds: [],
    coversSourceIds: S3.relatedSourceIds,
    covers: S3.relatedSourceIds.join(', '),
    requirementOrigin: 'derived',
    evidence: verified(S3.evidence),
    evidenceStatus: 'verified',
    evidenceCheck: EVIDENCE_CHECK,
    provenance: 'accepted_suggestion',
    suggestedFromId: SUG_ACCEPTED.id,
    suggestedFromCode: SUG_ACCEPTED.code,
  }),
  id: RAC_ACCEPTED_ID,
};

// The downstream chain for FR-001 (GUI-SH-01), fictional, so later stages have something to show.
export const FR_1 = FRS[0];
export const FR_REJECTED = FRS[4];
export const FR_UNDER_REVIEW = FRS[3];
export const FR_DRAFT = FRS[5];
export const NFR_1 = NFRS[0];

export const US_1 = artifact(3, 'US-001', 'Open straight into the Visit Scheduler', STATUS.Draft, {
  persona: 'Scheduling coordinator',
  valueStatement: 'so that I start scheduling visits without hunting through menus',
}, 2);
export const AC_1 = artifact(4, 'AC-001', 'App opens on the Visit Scheduler with no left sidebar', STATUS.Draft, {
  given: 'a coordinator opens the app',
  when: 'the first screen loads',
  then: 'the Visit Scheduler is shown with the title "Nurse Visit Scheduling" and no left sidebar',
  kind: 'positive',
});
export const CQ_OPEN = artifact(5, 'CQ-001', 'Minimum supported screen width', STATUS.AiGenerated, {
  question: 'What is the minimum supported screen width, and is tablet use in scope?',
  reason: 'Section 2.5 asks to confirm the minimum width and tablet use but gives no answer.',
  clarificationStatus: 'Open',
  answer: null,
  kind: 'missing',
  impact: 'The side-panel and map layout rules depend on it.',
  requirementRefs: ['2.5'],
});
export const CQ_ANSWERED = artifact(5, 'CQ-002', 'Saved style preferences', STATUS.Approved, {
  question: 'Should style preferences persist after the session ends?',
  reason: 'GUI-SH-05 says per-session but the README mentions saved preferences.',
  clarificationStatus: 'Answered',
  answer: 'Per session only for this release.',
  kind: 'ambiguous',
  impact: null,
  requirementRefs: ['GUI-SH-05'],
});
export const DESIGN_1 = artifact(6, 'DES-001', 'Map-first two-screen shell', STATUS.Draft, {
  architectureOverview: 'A Streamlit wide-layout shell with top navigation; each screen embeds a Leaflet map component and a resizable side panel.',
  modules: ['Application shell', 'Visit Scheduler', 'Route Planner', 'Map components'],
  integrationPoints: 'OpenStreetMap tiles',
  authentication: 'Demo identity only (not a secure login)',
  backgroundProcessing: 'Speech model loads in the background',
  caching: null,
  logging: null,
  deploymentConsiderations: 'Static asset URLs are relative; CSP allows scripts from the app origin only.',
});
export const DE_1 = artifact(8, 'DE-001', 'Visit', STATUS.Draft, {
  fields: [
    { name: 'VisitId', dataType: 'uuid', required: true },
    { name: 'PatientId', dataType: 'uuid', required: true },
    { name: 'NurseId', dataType: 'uuid', required: false },
    { name: 'TimeWindowStart', dataType: 'datetime', required: true },
  ],
  keys: ['VisitId'],
  relationships: 'Visit → Patient (many to one); Visit → Nurse (many to one)',
  indexes: ['NurseId'],
});
export const API_1 = artifact(7, 'API-001', 'List scheduled visits', STATUS.Draft, {
  purpose: 'Returns the day’s visits for the schedule map.',
  method: 'GET',
  route: '/visits?date={date}',
  request: null,
  response: 'Visit[]',
  validation: 'date is required',
  authorization: 'Demo identity',
});
export const TASK_1 = artifact(9, 'TASK-001', 'Hide the left sidebar and set the app title', STATUS.Draft, {
  description: 'Set the page title to "Nurse Visit Scheduling", use the wide layout and collapse the sidebar.',
  taskType: 'Frontend',
  dependencies: [],
  suggestedRole: 'Developer',
  estimate: '0.5d',
}, 2);
export const TC_1 = artifact(10, 'TC-001', 'App opens on the Visit Scheduler', STATUS.Draft, {
  preconditions: 'The app is deployed with the default configuration.',
  steps: ['Open the app URL', 'Look at the first screen'],
  expectedResult: 'Title "Nurse Visit Scheduling", wide layout, no visible left sidebar.',
  testKind: 'positive',
}, 2);
export const TC_NFR = artifact(10, 'TC-002', 'Every main task reachable in one click', STATUS.Draft, {
  preconditions: 'The Visit Scheduler is open.',
  steps: ['List the main tasks', 'Reach each from the toolbar'],
  expectedResult: 'Each main task is one click from the toolbar.',
  testKind: 'usability',
}, 1);

export const ARTIFACTS: ArtifactSummary[] = [
  ...FRS, ...NFRS, ...RACS, RAC_ACCEPTED, ...SUGGESTIONS,
  US_1, AC_1, CQ_OPEN, CQ_ANSWERED, DESIGN_1, DE_1, API_1, TASK_1, TC_1, TC_NFR,
];
const byStatus = (list: ArtifactSummary[], s: number) => list.filter((a) => a.status === s).length;

// ───────────────────────────────────────────────────────────── traceability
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
/** FR-001 is traced end to end; the other 42 have nothing downstream yet. */
export const MATRIX: TraceabilityRow[] = FRS.map((fr, i) =>
  i === 0
    ? { ...emptyRow(fr), userStories: [ref(US_1)], acceptanceCriteria: [ref(AC_1)], designArtifacts: [ref(DESIGN_1)], dataEntities: [ref(DE_1)], apiSpecifications: [ref(API_1)], implementationTasks: [ref(TASK_1)], testCases: [ref(TC_1)] }
    : emptyRow(fr),
);
export const GAPS: TraceabilityGaps = {
  orphans: [],
  untracedNonFunctionalRequirements: NFRS.slice(1).map(ref),
  nonFunctionalRequirementCount: NFRS.length,
  nonFunctionalTestCoverage: NFRS.map((n, i) => ({ id: n.id, code: n.code, title: n.title, category: (n.data as { category: string }).category, testCases: i === 0 ? [ref(TC_NFR)] : [] })),
};

// ───────────────────────────────────────────────────────────── stage figures
const requirements = [...FRS, ...NFRS];
export const COUNTS = {
  fr: FRS.length,
  nfr: NFRS.length,
  rac: RACS.length,
  approved: byStatus(requirements, STATUS.Approved),
  underReview: byStatus(requirements, STATUS.UnderReview),
  rejected: byStatus(requirements, STATUS.Rejected),
};
export const DASHBOARD: ProjectDashboard = {
  functionalRequirementCount: COUNTS.fr,
  nonFunctionalRequirementCount: COUNTS.nfr,
  businessRuleCount: 0,
  userStoryCount: 1,
  acceptanceCriterionCount: 1,
  openClarificationCount: 1,
  approvedCount: COUNTS.approved,
  pendingReviewCount: COUNTS.underReview,
  rejectedCount: COUNTS.rejected,
  conflictCount: 0,
  recentChanges: [{ code: FR_UNDER_REVIEW.code, title: FR_UNDER_REVIEW.title, artifactType: 'FunctionalRequirement', status: 'UnderReview', updatedAt: T2 }],
  openImpactNoticeCount: 0,
  testedFunctionalRequirementCount: 1,
  requirementsNeedingReviewCount: requirements.length - COUNTS.approved - COUNTS.rejected,
};

/** Every SRS ID with the kind and section the source gives it. All 70 extracted, nothing missing. */
const kindOf = (id: string) => (id.startsWith('AC-') ? 'acceptance_criterion' : id.startsWith('GUI-NF-') ? 'non_functional' : 'functional');
const codeOf: Record<string, string> = Object.fromEntries(
  [...FRS, ...NFRS, ...RACS].map((a) => [(a.data as { originalId: string }).originalId, a.code]),
);
export const SRS_IDS = Object.keys(codeOf);
const kinds = { functional: COUNTS.fr, nonFunctional: COUNTS.nfr, acceptanceCriteria: COUNTS.rac, total: COUNTS.fr + COUNTS.nfr + COUNTS.rac };
/** Extraction finished and autoExtract is false, so the page never starts extraction by itself. */
export const EXTRACTION: ExtractionStatus = {
  state: 'completed',
  lastRunAt: T1,
  promptTemplateVersion: 'v6',
  analysisDone: true,
  autoExtract: false,
  present: kinds,
  extracted: kinds,
  otherIds: 0,
  missingIds: [],
  ids: SRS_IDS.map((id) => ({ id, kind: kindOf(id), section: sectionNumber(id), extracted: true, artifactCode: codeOf[id] })),
  suggestions: { pending: 2, alreadyCovered: 1, accepted: 1, rejected: 0, pendingFunctional: 0, pendingNonFunctional: 2, pendingAcceptanceCriteria: 0 },
  needsClarification: { openQuestions: 1, unclearRequirementSuggestions: 1, total: 2 },
  gapAnalysis: { state: 'completed', gaps: [], hasGaps: false },
  additionalGeneration: { state: 'none_needed', lastRunAt: null, decidedAt: null, generated: { functional: 0, nonFunctional: 0, acceptanceCriteria: 0, total: 0 } },
};

export const ANALYSIS: AnalyzeRequirementResult = {
  actors: ['Scheduling coordinator', 'Nurse'],
  capabilities: ['Schedule visits on a map', 'Plan routes by voice or text', 'Save and export routes', 'Style preferences'],
  dataElements: ['Visit', 'Patient', 'Nurse', 'Route', 'Stop'],
  notes: [],
  clarificationQuestions: [],
  reused: true,
  stale: false,
  analysisVersion: 'v7',
  analyzedAt: T0,
};

export const COVERAGE: SourceIdCoverage = {
  status: 'complete',
  definedCount: SRS_IDS.length,
  covered: SRS_IDS,
  uncovered: [],
  coveredOnlyByRejected: [],
  mentionedOnly: [],
};

export function aiPlan(operation: 'analyze' | 'generate'): AiPlanResult {
  return {
    operation,
    requirementSourceId: SOURCE_ID,
    generatedAt: T2,
    context: { sourceTokens: 4600, systemPromptTokens: 900, fixedContextTokens: { min: 0, max: 0, exact: true }, clarificationItems: 1, clarificationTokens: 40, businessObjectives: 0, documentExcerptCandidates: 0 },
    route: { primary: 'Mock', fallback: null, primaryCooldownUntil: null, expectedFirst: 'Mock', configurationError: null },
    providers: [],
    overall: { status: 'WithinLimits', summary: 'Mock plan: within limits.' },
    caveats: [],
  };
}

// ───────────────────────────────────────────────────────────── lifecycle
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
  status, label, ownerRole, next: status < 7 ? status + 1 : null, leavingIsGated: gated, gateApproverRole: gated ? 'Reviewer' : null,
}));

/** FRs without a user story: all but FR-001 and the rejected one. The checklist names the first 10. */
export const FRS_WITHOUT_STORY = FRS.filter((f, i) => i !== 0 && f.status !== STATUS.Rejected);
const SHOWN = 10;
function blocker(reason: string, title: string, instruction: string, area: string, items: ArtifactSummary[], shown: number): BlockerGroup {
  return {
    reason, kind: 'action' as const, title, instruction, fixRoles: ['Administrator', 'BusinessAnalyst'], callerCanFix: true, callerNote: null,
    assignees: [BA_SESSION.userId], destination: { area, section: null },
    items: items.slice(0, shown).map((a) => ({ artifactId: a.id, code: a.code, title: a.title, artifactType: a.artifactType, status: a.status, requirementSourceId: SOURCE_ID })),
    totalCount: items.length, hiddenCount: Math.max(0, items.length - shown),
  };
}
export const LIFECYCLE: ProjectLifecycleState = {
  projectId: PROJECT_ID,
  status: 2,
  stageLabel: 'Analysis',
  ownerRole: 'BusinessAnalyst',
  nextStatus: 3,
  nextIsGated: true,
  requiresSignOff: true,
  // Labels, details, guidance keys, blocker reasons and destination areas as the backend builds them
  // (LifecycleEvidenceService, ExitCheckCatalog); the selection and counts are this fixture's.
  exitChecks: [
    { label: 'AI requirement analysis run', passed: true, detail: 'Requirement analysis has been run.' },
    {
      label: 'Clarification questions answered',
      passed: false,
      detail: '1 clarification question(s) still open.',
      guidance: {
        key: 'analysis.questions',
        kind: 'action',
        howTo: 'Answer every open clarification question.',
        dependsOn: [],
        blockers: [blocker('open-questions', 'Open clarification questions', 'Answer or mark not applicable.', 'validation', [CQ_OPEN], 1)],
      },
    },
    {
      label: 'Functional requirements approved',
      passed: false,
      detail: `${COUNTS.fr - 3} of ${COUNTS.fr} functional requirements still need approval.`,
      guidance: { key: 'analysis.frs-approved', kind: 'approval', howTo: 'Approve each functional requirement.', dependsOn: [], blockers: [] },
    },
    { label: 'Quality analysis run', passed: false, detail: 'Requirement quality analysis has not been run yet.', guidance: { key: 'analysis.quality-run', kind: 'action', howTo: 'Run the requirement quality analysis.', dependsOn: [], blockers: [blocker('not-run', 'Quality analysis not run', 'Run it from Validation.', 'validation', [], 0)] } },
    {
      label: 'Every functional requirement has a story and acceptance criteria',
      passed: false,
      detail: `${FRS_WITHOUT_STORY.length} functional requirements have no user story.`,
      guidance: {
        key: 'analysis.chain',
        kind: 'action',
        howTo: 'Give every functional requirement a user story with acceptance criteria.',
        dependsOn: [],
        blockers: [blocker('no-story', 'Functional requirements without a user story', 'Add a user story to each.', 'analysis', FRS_WITHOUT_STORY, SHOWN)],
      },
    },
  ],
  readyToAdvance: false,
  pendingTransition: null,
  evidenceGaps: [],
  actions: { canAdvance: false, canSubmitForApproval: false, canDecide: false, canWithdraw: false, canRollback: false, canOverride: false, advanceIsOverride: false, decideIsOverride: false },
  history: [],
};
const otherLifecycle = (p: Project): ProjectLifecycleState => ({
  ...LIFECYCLE,
  projectId: p.id,
  status: p.status,
  stageLabel: POLICY[p.status].label,
  ownerRole: POLICY[p.status].ownerRole,
  nextStatus: p.status + 1,
  exitChecks: [{ label: 'Stage work recorded', passed: false, detail: 'Mock' }],
});

export const STAKEHOLDERS: Stakeholder[] = [
  { id: gid(0x901), projectId: PROJECT_ID, name: 'Scheduling coordinators', roleInProject: 'Primary users', contactInfo: null },
  { id: gid(0x902), projectId: PROJECT_ID, name: 'Community nursing team', roleInProject: 'Visit staff', contactInfo: null },
  { id: gid(0x903), projectId: PROJECT_ID, name: 'Release reviewers', roleInProject: 'Sign-off', contactInfo: null },
];
export const MEMBERS: ProjectMember[] = [
  { id: gid(0x911), projectId: PROJECT_ID, userId: BA_SESSION.userId, email: BA_SESSION.email, displayName: BA_SESSION.displayName, addedByUserId: BA_SESSION.userId, addedAt: T0, role: 'BusinessAnalyst', isActive: true },
  { id: gid(0x912), projectId: PROJECT_ID, userId: REVIEWER_ID, email: 'e2e.nv.reviewer@example.invalid', displayName: 'Rafi Reviewer', addedByUserId: BA_SESSION.userId, addedAt: T0, role: 'Reviewer', isActive: true },
];

export const AGENT_SUMMARY: AgentRunSummary = {
  projectId: PROJECT_ID, currentProjectStatus: 2, totalRuns: 0, active: 0, awaitingDecision: 0, failed: 0, completed: 0, rejected: 0, byLifecycleStage: [], recentRuns: [],
};
export const AGENT_RUNS: AgentRun[] = [];

/** Backend agents (src/AiReap.Application/Agents/Implementations), in AgentKind order as the orchestrator lists them. */
export const AGENTS: AgentDefinition[] = [
  [0, 'Requirements Agent', 'Analyses the raw requirement source (actors, capabilities, data) and raises clarification questions for anything missing.', 'Requirement source (raw text, retained verbatim).', 'Clarification questions (ClarificationQuestion artifacts).', 'BusinessAnalyst', [1], 'Works in Requirements Gathering: analyses the raw source and raises clarification questions, preparing the evidence Analysis needs (analysis run, questions answered).'],
  [1, 'Analysis Agent', 'Generates functional/non-functional requirements, business rules, user stories and acceptance criteria, then checks them for quality problems and conflicts.', 'Requirement source and answered clarification questions.', 'FR, NFR, BusinessRule, UserStory, AcceptanceCriterion artifacts; quality and conflict findings.', 'BusinessAnalyst', [2], 'Drafts the Analysis work: requirements, rules, stories and acceptance criteria, plus quality and conflict checks. People approve them to satisfy Analysis.'],
  [2, 'Architecture Agent', 'Proposes the solution architecture, data entities and API contracts for the requirements.', 'Functional requirements and clarifications from the Analysis stage.', 'DesignArtifact, DataEntity and ApiSpecification artifacts.', 'Developer', [3], 'Drafts the Design work: architecture, data entities and API contracts, for Developer review and approval.'],
  [3, 'Development Planning Agent', 'Breaks the functional requirements and design into implementation tasks with types, priorities, dependencies and estimates.', 'Functional requirements plus design, data entity and API artifacts.', 'ImplementationTask artifacts linked to the requirements they implement.', 'Developer', [4], 'Drafts the implementation plan in the Approved stage: tasks linked to requirements, for approval before Implementation.'],
  [4, 'QA Agent', 'Generates positive, negative, boundary, permission and validation test cases for each functional requirement, and quality test cases (performance, security, availability...) for each non-functional requirement.', 'Functional and non-functional requirements.', 'TestCase artifacts linked (TestedBy) to their requirements.', 'QA', [6], 'Drafts test cases for Testing. Verification evidence comes from QA recording outcomes, not from the drafts.'],
  [5, 'Review Agent', 'Reports lifecycle readiness from the project\'s exit checks: what still blocks the current stage and the Design → Approved and Testing → Completed gates, and any earlier stage whose evidence no longer holds.', 'The project\'s lifecycle exit checks (artifacts, human reviews and approvals, work records, conflicts, impact notices).', 'A readiness report for the human Reviewer. Read-only: creates, approves and advances nothing.', 'Reviewer', [3, 6], 'Readiness support for the Reviewer at the Design → Approved and Testing → Completed gates. The report is not evidence and approves nothing.'],
].map(([agent, displayName, responsibility, inputs, outputs, role, lifecycleStages, lifecycleContribution]) => ({
  agent: agent as number,
  order: agent as number,
  displayName: displayName as string,
  responsibility: responsibility as string,
  inputs: inputs as string,
  outputs: outputs as string,
  approverRoles: ['Administrator', role as string],
  lifecycleStages: lifecycleStages as number[],
  lifecycleContribution: lifecycleContribution as string,
}));

/** The two AI calls the project's history records: the analysis run and the v6 extraction. */
export const AI_EXECUTIONS: AiExecution[] = [
  { id: gid(0xe002), operationType: 'RequirementGeneration', userId: BA_SESSION.userId, timestamp: T1, model: 'mock-model', promptTemplateVersion: 'v6', inputReference: SOURCE_ID, outputJson: '{"functionalRequirements":[]}', accepted: true, producedArtifactId: null },
  { id: gid(0xe001), operationType: 'RequirementAnalysis', userId: BA_SESSION.userId, timestamp: T0, model: 'mock-model', promptTemplateVersion: 'v7', inputReference: SOURCE_ID, outputJson: '{"actors":[]}', accepted: true, producedArtifactId: null },
];
export const DOCUMENTS: ProjectDocument[] = [
  { id: gid(0xd001), projectId: PROJECT_ID, fileName: 'Scheduler_README.txt', contentType: 'text/plain', uploadedAt: T0, uploadedByUserId: BA_SESSION.userId, chunkCount: 4 },
];
export const COPILOT_LIMITS: CopilotLimits = { maxQuestionChars: 500 };

/** One SRS document with a single version (V1), the active baseline. */
export const SRS_VERSIONS: SrsDocumentVersions = {
  documentId: SOURCE_ID,
  projectId: PROJECT_ID,
  documentName: SOURCE_FILE,
  latestComparedVersionId: SOURCE_ID,
  latestComparedVersionNumber: 1,
  activeBaselineVersionId: SOURCE_ID,
  activeBaselineVersionNumber: 1,
  pendingVersionId: null,
  versions: [{
    sourceId: SOURCE_ID, versionNumber: 1, fileName: SOURCE_FILE, sourceType: 2, originalFormat: 'pdf', originalLength: 211_000, sha256: null,
    textLength: SRS_TEXT.length, createdByUserId: BA_SESSION.userId, createdAt: T0, status: 2, isLatestCompared: true, isActiveBaseline: true, review: null,
  }],
  comparisonBlockers: [],
};

// ───────────────────────────────────────────────────────────── SDLC review (GET /lifecycle-review)
const noActivity: StageActivity = {
  artifactsCreated: 0, aiGenerated: 0, manual: 0, artifactsEdited: 0, versionsRecorded: 0, approvals: 0, rejections: 0, comments: 0,
  aiOperations: 0, agentStepsRun: 0, tasksCompleted: 0, testsPassed: 0, testsFailed: 0, testsBlocked: 0, requirementSourcesAdded: 0, touchedArtifactIds: [],
};
const typeCount = (artifactType: number) => {
  const n = ARTIFACTS.filter((a) => a.artifactType === artifactType).length;
  return { artifactType, count: n, aiGenerated: n, manual: 0 };
};
const reviewTypes = [0, 1, 3, 4, 5, 6, 7, 8, 9, 10, 12, 13].map(typeCount);
const analysisCreated = ARTIFACTS.filter((a) => [0, 1, 12, 13].includes(a.artifactType));
export const REVIEW: LifecycleReview = {
  projectId: PROJECT_ID,
  projectName: PROJECT.name,
  currentStatus: 2,
  isCompleted: false,
  completedAt: null,
  historyComplete: true,
  definition: { description: PROJECT.description, businessProblem: PROJECT.businessProblem, objectives: PROJECT.objectives, scope: PROJECT.scope, createdByUserId: BA_SESSION.userId, createdAt: T0, updatedAt: T2 },
  totals: {
    totalArtifacts: ARTIFACTS.length, aiGenerated: ARTIFACTS.length, manual: 0, unattributedArtifacts: 0, byType: reviewTypes,
    versions: ARTIFACTS.length, reviews: COUNTS.approved + COUNTS.rejected, aiOperations: AI_EXECUTIONS.length, agentRuns: 0,
    tasksCompleted: 0, testsPassed: 0, testsFailed: 0, testsBlocked: 0, functionalRequirements: COUNTS.fr, fullyTracedFunctionalRequirements: 1,
    traceabilityCoveragePercent: Math.round((1 / COUNTS.fr) * 100),
  },
  stages: POLICY.map((p): StageReviewSummary => {
    const state = p.status < 2 ? 0 : p.status === 2 ? 1 : 2;
    const entered = p.status === 0 ? T0 : p.status === 1 ? T0 : p.status === 2 ? T1 : null;
    return {
      stage: p.status,
      label: p.label,
      ownerRole: p.ownerRole,
      state,
      visits: entered ? [{ enteredAt: entered, leftAt: state === 0 ? (p.status === 0 ? T0 : T1) : null, enteredBy: 1, enteredByUserId: BA_SESSION.userId, enteredByRole: 'BusinessAnalyst' }] : [],
      firstEnteredAt: entered,
      completedAt: state === 0 ? (p.status === 0 ? T0 : T1) : null,
      historyUnavailable: false,
      createdArtifactIds: p.status === 2 ? analysisCreated.map((a) => a.id) : [],
      createdByType: p.status === 2 ? [0, 1, 12, 13].map(typeCount) : [],
      activity: p.status === 2
        ? { ...noActivity, artifactsCreated: analysisCreated.length, aiGenerated: analysisCreated.length, approvals: COUNTS.approved, rejections: COUNTS.rejected, aiOperations: 1 }
        : p.status === 1 ? { ...noActivity, aiOperations: 1, requirementSourcesAdded: 1 } : noActivity,
      transitions: [],
    };
  }),
  artifacts: ARTIFACTS.map((a) => ({
    id: a.id, code: a.code, title: a.title, artifactType: a.artifactType, status: a.status, origin: a.origin, currentVersion: 1, approvedVersion: a.approvedVersion,
    versionCount: 1, createdByUserId: BA_SESSION.userId, createdAt: a.createdAt, updatedAt: a.updatedAt, createdInStage: 2, servesStage: 2,
    requirementSourceId: a.requirementSourceId, ai: null, latestReview: null, reviewCount: 0, latestWork: null, links: [],
  })),
  requirementSources: [{ id: SOURCE_ID, sourceType: 2, fileName: SOURCE_FILE, createdByUserId: BA_SESSION.userId, createdAt: T0, createdInStage: 1, versionNumber: 1, versionStatus: null }],
  // Oldest first, as the page says the server sends it.
  timeline: [
    { at: T0, kind: 0, title: 'Project created', detail: null, actorUserId: BA_SESSION.userId, actorRole: 'BusinessAnalyst', stage: 0, count: 1, artifactIds: [] },
    { at: T0, kind: 2, title: `Requirement source added: ${SOURCE_FILE}`, detail: null, actorUserId: BA_SESSION.userId, actorRole: 'BusinessAnalyst', stage: 1, count: 1, artifactIds: [] },
    { at: T1, kind: 3, title: 'Requirements extracted from the SRS', detail: 'RequirementGeneration v6', actorUserId: BA_SESSION.userId, actorRole: 'BusinessAnalyst', stage: 2, count: analysisCreated.length, artifactIds: [] },
  ],
  traceability: MATRIX,
};

// ───────────────────────────────────────────────────────────── per-artifact reads
const REL = { DerivedFrom: 0, Implements: 1, TestedBy: 2 } as const;
const rel = (a: ArtifactSummary, relationshipType: number, isOutgoing: boolean): ArtifactRelationship => ({
  relatedArtifactId: a.id, relatedArtifactCode: a.code, relatedArtifactTitle: a.title, relatedArtifactType: a.artifactType, relationshipType, isOutgoing,
});
export const RELATIONSHIPS: Record<string, ArtifactRelationship[]> = {
  [FR_1.id]: [rel(US_1, REL.DerivedFrom, false), rel(TASK_1, REL.Implements, false), rel(TC_1, REL.TestedBy, true)],
};
/** FR-005 was rejected by the reviewer, with a reason. */
export const REVIEWS: Record<string, ArtifactReview[]> = {
  [FR_REJECTED.id]: [{
    id: gid(0xf001), reviewerUserId: REVIEWER_ID, reviewerRole: 'Reviewer', decision: 1, comment: 'Duplicates the theme rule in GUI-SH-04.', versionNumber: 1, reviewedAt: T2,
  }],
};
const versionsOf = (a: ArtifactSummary): ArtifactVersion[] => [
  { versionNumber: 1, data: a.data, changedByUserId: BA_SESSION.userId, changedAt: a.createdAt, reason: null, origin: a.origin, title: a.title, priority: a.priority, status: a.status },
];
const NO_WORK: ArtifactWorkRecord[] = [];
const NO_NOTICES: ImpactNotice[] = [];

const ok = (body: unknown) => ({ status: 200, body });
const ARTIFACT_BY_ID = new Map(ARTIFACTS.map((a) => [a.id, a]));

/**
 * Answers every backend GET the Nurse Visit screens make (found by visiting each route behind the guard).
 * Anything else falls through to the guard's local 404 and fails the test.
 */
export const nurseVisitResolver: GetResolver = (url, query) => {
  const p = `/api/projects/${PROJECT_ID}`;
  const s = `/api/requirement-sources/${SOURCE_ID}`;
  switch (url) {
    case '/api/projects': return ok([PROJECT, NURSE_ROUTE, TRIAGE]);
    case '/api/notifications': return ok([]);
    case '/api/lifecycle/policy': return ok(POLICY);
    case '/api/agents': return ok(AGENTS);
    case p: return ok(PROJECT);
    case `${p}/lifecycle`: return ok(LIFECYCLE);
    case `${p}/lifecycle-review`: return ok(REVIEW);
    case `${p}/dashboard`: return ok(DASHBOARD);
    case `${p}/artifacts`: {
      const type = query.get('type');
      const source = query.get('requirementSourceId');
      return ok(ARTIFACTS.filter((a) => (type === null || a.artifactType === Number(type)) && (!source || a.requirementSourceId === source)));
    }
    case `${p}/traceability-matrix`: return ok(MATRIX);
    case `${p}/traceability-gaps`: return ok(GAPS);
    case `${p}/requirement-sources`: return ok([SOURCE]);
    case `${p}/stakeholders`: return ok(STAKEHOLDERS);
    case `${p}/members`: return ok(MEMBERS);
    case `${p}/agent-runs`: return ok(AGENT_RUNS);
    case `${p}/agent-runs/summary`: return ok(AGENT_SUMMARY);
    case `${p}/copilot/limits`: return ok(COPILOT_LIMITS);
    case `${p}/documents`: return ok(DOCUMENTS);
    case `${p}/ai-executions`: return ok(AI_EXECUTIONS);
    case s: return ok(SOURCE);
    case `${s}/clarification-questions`: return ok([CQ_OPEN, CQ_ANSWERED]);
    case `${s}/analysis`: return ok(ANALYSIS);
    case `${s}/extraction-status`: return ok(EXTRACTION);
    case `${s}/source-id-coverage`: return ok(COVERAGE);
    case `${s}/ai-plan`: return ok(aiPlan(query.get('operation') === 'generate' ? 'generate' : 'analyze'));
    case `${s}/versions`: return ok(SRS_VERSIONS);
  }
  for (const other of [NURSE_ROUTE, TRIAGE]) {
    if (url === `/api/projects/${other.id}`) return ok(other);
    if (url === `/api/projects/${other.id}/lifecycle`) return ok(otherLifecycle(other));
  }
  const m = /^\/api\/artifacts\/([0-9a-f-]{36})\/(reviews|work-records|versions|relationships|impact-notices)$/.exec(url);
  const a = m && ARTIFACT_BY_ID.get(m[1]);
  if (m && a) {
    switch (m[2]) {
      case 'reviews': return ok(REVIEWS[a.id] ?? []);
      case 'work-records': return ok(NO_WORK);
      case 'versions': return ok(versionsOf(a));
      case 'relationships': return ok(RELATIONSHIPS[a.id] ?? []);
      case 'impact-notices': return ok(NO_NOTICES);
    }
  }
  return undefined;
};
