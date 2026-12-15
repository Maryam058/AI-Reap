// v6 — the Requirements Analysis workspace starts extraction by itself once the analysis is done and
// nothing was extracted yet, shows progress while it runs, shows the extraction summary afterwards, and on
// failure shows the error with a Retry (no automatic loop). APIs are mocked; nothing reaches a server.
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import type { ExtractionStatus, GenerateRequirementsResult, RequirementSource } from '../../src/api/types';

// Any API method not given here resolves to null, so the workspace's optional reads simply show nothing.
const { fallback } = vi.hoisted(() => ({
  fallback: <T extends object>(known: T) =>
    new Proxy(known, { get: (target, key) => (target as Record<string | symbol, unknown>)[key] ?? (() => Promise.resolve(null)) }),
}));

const api = vi.hoisted(() => ({
  listForProject: vi.fn(),
  getClarificationQuestions: vi.fn(),
  getAnalysis: vi.fn(),
  extractionStatus: vi.fn(),
  generateRequirements: vi.fn(),
  aiPlan: vi.fn(),
}));
const artifacts = vi.hoisted(() => ({ listForProject: vi.fn() }));
vi.mock('../../src/api/requirementSources', () => ({ requirementSourcesApi: fallback(api) }));
vi.mock('../../src/api/artifacts', () => ({ artifactsApi: fallback(artifacts) }));
vi.mock('../../src/api/traceability', () => ({ traceabilityApi: fallback({}) }));
vi.mock('../../src/api/aiRuns', () => ({ aiRunsApi: fallback({}) }));
vi.mock('../../src/api/projects', () => ({ projectsApi: fallback({ getMembers: () => Promise.resolve([]) }) }));
vi.mock('../../src/api/workRecords', () => ({ workRecordsApi: fallback({ list: () => Promise.resolve([]) }) }));
vi.mock('../../src/auth/AuthContext', () => ({
  useAuth: () => ({ token: 't', userId: 'u', hasRole: (r: string) => r === 'BusinessAnalyst' }),
}));

import { RequirementWorkspace } from '../../src/components/RequirementWorkspace';

const SOURCE: RequirementSource = {
  id: 'src-1',
  projectId: 'p-1',
  sourceType: 2,
  rawText: 'SRS text',
  originalFileName: 'SRS  Nurse Visit Scheduler & Route Planner.pdf',
  createdAt: '2026-11-24T10:18:27Z',
} as unknown as RequirementSource;

const counts = (functional: number, nonFunctional: number, acceptanceCriteria: number) => ({
  functional,
  nonFunctional,
  acceptanceCriteria,
  total: functional + nonFunctional + acceptanceCriteria,
});

const status = (over: Partial<ExtractionStatus> = {}): ExtractionStatus => ({
  state: 'not_started',
  lastRunAt: null,
  promptTemplateVersion: null,
  analysisDone: true,
  autoExtract: true,
  present: counts(43, 14, 13),
  extracted: counts(0, 0, 0),
  otherIds: 0,
  missingIds: [],
  ids: [],
  suggestions: { pending: 0, alreadyCovered: 0, accepted: 0, rejected: 0, pendingFunctional: 0, pendingNonFunctional: 0, pendingAcceptanceCriteria: 0 },
  needsClarification: { openQuestions: 0, unclearRequirementSuggestions: 0, total: 0 },
  ...over,
});

const done = status({ state: 'completed', autoExtract: false, extracted: counts(43, 14, 13), promptTemplateVersion: 'RequirementGeneration-v6' });
const result: GenerateRequirementsResult = { functionalRequirements: [], nonFunctionalRequirements: [], acceptanceCriteria: [], suggestedRequirements: [] };

const show = () =>
  render(
    <MemoryRouter>
      <RequirementWorkspace projectId="p-1" view="analysis" />
    </MemoryRouter>,
  );

beforeEach(() => {
  api.listForProject.mockResolvedValue([SOURCE]);
  api.getClarificationQuestions.mockResolvedValue([]);
  // A stored analysis: the analysis step is done.
  api.getAnalysis.mockResolvedValue({ actors: [], capabilities: [], dataElements: [], notes: [], clarificationQuestions: [] });
  api.aiPlan.mockRejectedValue(new Error('no plan offline'));
  artifacts.listForProject.mockResolvedValue([]);
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe('Automatic extraction', () => {
  test('starts by itself after analysis, shows progress, then the extraction summary', async () => {
    let finish!: (r: GenerateRequirementsResult) => void;
    api.generateRequirements.mockReturnValue(new Promise<GenerateRequirementsResult>((resolve) => (finish = resolve)));
    api.extractionStatus.mockResolvedValueOnce(status()).mockResolvedValue(done);

    show();

    await waitFor(() => expect(api.generateRequirements).toHaveBeenCalledTimes(1));
    expect(api.generateRequirements).toHaveBeenCalledWith('src-1', 't');
    expect(await screen.findByText('Extracting the requirements stated in the SRS…')).toBeTruthy();

    finish(result);
    const summary = await waitFor(() => {
      const el = document.getElementById('sec-extraction-summary');
      expect(el).toBeTruthy();
      return el!;
    });
    expect(within(summary).getByText('Present in the SRS').nextElementSibling!.textContent).toBe('43 FR · 14 NFR · 13 AC');
    expect(within(summary).getByText('Extracted from the SRS').nextElementSibling!.textContent).toBe('43 FR · 14 NFR · 13 AC');
    expect(within(summary).getByText('Not extracted yet').nextElementSibling!.textContent).toBe('None');
    expect(screen.queryByText('Extracting the requirements stated in the SRS…')).toBeNull();
    // Once only: the completed status does not start it again.
    expect(api.generateRequirements).toHaveBeenCalledTimes(1);
  });

  test('does not start for a source that was already extracted', async () => {
    api.extractionStatus.mockResolvedValue(done);
    show();
    await screen.findByText('Extraction from the SRS');
    expect(api.generateRequirements).not.toHaveBeenCalled();
  });

  test('does not start before the analysis is done, and says it will start after it', async () => {
    api.getAnalysis.mockResolvedValue(undefined);
    api.extractionStatus.mockResolvedValue(status({ analysisDone: false, autoExtract: false }));
    show();
    expect(await screen.findByText(/Run AI analysis: extraction starts automatically when it finishes\./)).toBeTruthy();
    expect(api.generateRequirements).not.toHaveBeenCalled();
  });

  test('a failure shows the error with Retry, does not retry by itself, and Retry runs it again', async () => {
    api.generateRequirements.mockRejectedValueOnce(new Error('The AI provider is unavailable.')).mockResolvedValueOnce(result);
    api.extractionStatus.mockResolvedValueOnce(status()).mockResolvedValueOnce(status()).mockResolvedValue(done);

    show();

    const alert = await waitFor(() => {
      const el = document.getElementById('sec-extract-error');
      expect(el).toBeTruthy();
      return el!;
    });
    expect(within(alert).getByText('Requirement extraction did not finish.')).toBeTruthy();
    expect(within(alert).getByText('Nothing from this attempt was saved.')).toBeTruthy();
    expect(api.generateRequirements).toHaveBeenCalledTimes(1);

    fireEvent.click(within(alert).getByRole('button', { name: 'Retry extraction' }));
    await waitFor(() => expect(api.generateRequirements).toHaveBeenCalledTimes(2));
    await waitFor(() => expect(document.getElementById('sec-extract-error')).toBeNull());
    expect(await screen.findByText('Extraction from the SRS')).toBeTruthy();
  });
});
