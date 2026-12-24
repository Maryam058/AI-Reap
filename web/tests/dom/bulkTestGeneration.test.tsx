// Testing — "Generate all test cases" calls the existing per-requirement endpoint once for each requirement
// without test cases (never for one that has them), one at a time; a failure is shown with Retry and the
// run continues. APIs are mocked; nothing reaches a server or an AI provider.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import type { ArtifactSummary, RequirementSource, TraceabilityGaps, TraceabilityRow } from '../../src/api/types';

const { fallback } = vi.hoisted(() => ({
  fallback: <T extends object>(known: T) =>
    new Proxy(known, { get: (target, key) => (target as Record<string | symbol, unknown>)[key] ?? (() => Promise.resolve(null)) }),
}));

const sources = vi.hoisted(() => ({ listForProject: vi.fn(), getClarificationQuestions: vi.fn() }));
const artifacts = vi.hoisted(() => ({ listForProject: vi.fn(), generateTestCases: vi.fn() }));
const traceability = vi.hoisted(() => ({ getMatrix: vi.fn(), getGaps: vi.fn() }));
vi.mock('../../src/api/requirementSources', () => ({ requirementSourcesApi: fallback(sources) }));
vi.mock('../../src/api/artifacts', () => ({ artifactsApi: fallback(artifacts) }));
vi.mock('../../src/api/traceability', () => ({ traceabilityApi: fallback(traceability) }));
vi.mock('../../src/api/aiRuns', () => ({ aiRunsApi: fallback({}) }));
vi.mock('../../src/api/projects', () => ({ projectsApi: fallback({ getMembers: () => Promise.resolve([]) }) }));
vi.mock('../../src/api/workRecords', () => ({ workRecordsApi: fallback({ list: () => Promise.resolve([]) }) }));
vi.mock('../../src/auth/AuthContext', () => ({
  useAuth: () => ({ token: 't', userId: 'u', roles: ['QA'], hasRole: (r: string) => r === 'QA' }),
}));

import { RequirementWorkspace } from '../../src/components/RequirementWorkspace';

const SOURCE = { id: 'src-1', projectId: 'p-1', sourceType: 1, rawText: 'notes', createdAt: '2026-11-30T00:00:00Z' } as unknown as RequirementSource;

const art = (id: string, code: string, artifactType: number): ArtifactSummary => ({
  id, projectId: 'p-1', artifactType, code, title: `${code} title`, priority: null, status: 1, origin: 0,
  requirementSourceId: 'src-1', data: {}, currentVersion: 1, createdAt: '', updatedAt: '',
});
const ref = (id: string) => ({ id, code: id.toUpperCase(), title: id });
const row = (id: string, tests: string[]): TraceabilityRow => ({
  functionalRequirementId: id, functionalRequirementCode: id, functionalRequirementTitle: id,
  businessObjectives: [], businessRules: [], userStories: [], acceptanceCriteria: [], designArtifacts: [],
  dataEntities: [], apiSpecifications: [], implementationTasks: [], testCases: tests.map(ref),
});

// Server state: FR-001 already has a test case; FR-002, FR-003 and NFR-001 have none.
let tested: Record<string, string[]>;
const listArtifacts = () => [
  art('f1', 'FR-001', 0),
  art('f2', 'FR-002', 0),
  art('f3', 'FR-003', 0),
  art('n1', 'NFR-001', 1),
  ...Object.values(tested).flat().map((id) => art(id, id.toUpperCase(), 10)),
];
const gaps = (): TraceabilityGaps => ({
  orphans: [], untracedNonFunctionalRequirements: [], nonFunctionalRequirementCount: 1,
  nonFunctionalTestCoverage: [{ id: 'n1', code: 'NFR-001', title: 'n1', category: null, testCases: (tested.n1 ?? []).map(ref) }],
});

const show = () =>
  render(
    <MemoryRouter>
      <RequirementWorkspace projectId="p-1" view="testing" />
    </MemoryRouter>,
  );

beforeEach(() => {
  tested = { f1: ['tc-1'] };
  sources.listForProject.mockResolvedValue([SOURCE]);
  sources.getClarificationQuestions.mockResolvedValue([]);
  artifacts.listForProject.mockImplementation(async () => listArtifacts());
  traceability.getMatrix.mockImplementation(async () => ['f1', 'f2', 'f3'].map((id) => row(id, tested[id] ?? [])));
  traceability.getGaps.mockImplementation(async () => gaps());
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe('Generate all test cases', () => {
  test('generates for each requirement without tests, continues past a failure, and offers Retry', async () => {
    artifacts.generateTestCases.mockImplementation(async (id: string) => {
      if (id === 'f2') throw new Error('timeout');
      tested[id] = [`tc-${id}`];
      return [];
    });
    show();
    const button = await screen.findByRole('button', { name: 'Generate all test cases' });
    await screen.findByText('FR-002 title');

    fireEvent.click(button);
    fireEvent.click(button); // a second click while running starts nothing

    const status = await waitFor(() => {
      const el = document.querySelector('.bulk-tc-status');
      expect(el?.textContent).toMatch(/Test cases generated for 2 of 3 requirements; 1 failed\./);
      return el as HTMLElement;
    });
    // Once per eligible requirement, in code order; never for FR-001, which already had a test case.
    expect(artifacts.generateTestCases.mock.calls.map((c) => c[0])).toEqual(['f2', 'f3', 'n1']);
    expect(within(status).getByText('2 generated')).toBeTruthy();
    expect(within(status).getByText('1 failed')).toBeTruthy();
    expect(within(status).getByText('0 pending')).toBeTruthy();
    expect(within(status).getByText(/1 requirement already has test cases/)).toBeTruthy();

    // The failed requirement shows its state and a Retry that calls the same endpoint again.
    expect(screen.getByText('Generation failed')).toBeTruthy();
    artifacts.generateTestCases.mockResolvedValueOnce([]);
    tested.f2 = ['tc-f2'];
    await act(async () => fireEvent.click(screen.getByRole('button', { name: 'Retry' })));
    await waitFor(() => expect(artifacts.generateTestCases).toHaveBeenLastCalledWith('f2', 't'));
    await waitFor(() => expect(document.querySelector('.bulk-tc-status')?.textContent).toMatch(/Test cases generated for 3 of 3 requirements\./));
  });

  test('shows progress while running and keeps per-requirement buttons disabled until it finishes', async () => {
    const pending: Array<() => void> = [];
    artifacts.generateTestCases.mockImplementation(
      (id: string) =>
        new Promise<never[]>((resolve) =>
          pending.push(() => {
            tested[id] = [`tc-${id}`];
            resolve([]);
          }),
        ),
    );
    show();
    await screen.findByText('FR-002 title');
    fireEvent.click(await screen.findByRole('button', { name: 'Generate all test cases' }));

    expect(await screen.findByText('Generating test cases: 1 of 3 requirements')).toBeTruthy();
    expect(screen.getAllByText('Queued').length).toBe(2);
    await act(async () => pending.shift()!());
    expect(await screen.findByText('Generating test cases: 2 of 3 requirements')).toBeTruthy();
    await act(async () => pending.shift()!());
    await act(async () => pending.shift()!());
    expect(await screen.findByText('Test cases generated for 3 of 3 requirements.')).toBeTruthy();
    expect(artifacts.generateTestCases).toHaveBeenCalledTimes(3);
  });

  test('when every requirement already has test cases, nothing is generated', async () => {
    tested = { f1: ['a'], f2: ['b'], f3: ['c'], n1: ['d'] };
    show();
    await screen.findByText('FR-002 title');
    fireEvent.click(await screen.findByRole('button', { name: 'Generate all test cases' }));
    expect(await screen.findByText('No requirements need test cases.')).toBeTruthy();
    expect(artifacts.generateTestCases).not.toHaveBeenCalled();
  });

  test('a single requirement can still be generated on its own', async () => {
    artifacts.generateTestCases.mockResolvedValue([]);
    show();
    await screen.findByText('FR-002 title');
    const first = (await screen.findAllByRole('button', { name: 'Generate test cases' }))[0];
    await act(async () => fireEvent.click(first));
    await waitFor(() => expect(artifacts.generateTestCases).toHaveBeenCalledTimes(1));
  });

  test('is disabled with a loading note until the requirements have loaded, not "generate FRs first"', async () => {
    let release!: () => void;
    artifacts.listForProject.mockImplementationOnce(() => new Promise((r) => (release = () => r(listArtifacts()))));
    show();
    const button = await screen.findByRole('button', { name: 'Generate all test cases' });
    await waitFor(() => expect(screen.getByText('Loading requirements…')).toBeTruthy());
    expect((button as HTMLButtonElement).disabled).toBe(true);
    expect(button.title).toBe('Loading the requirements…');
    await act(async () => release());
    await screen.findByText('FR-002 title');
    expect((screen.getByRole('button', { name: 'Generate all test cases' }) as HTMLButtonElement).disabled).toBe(false);
  });

  test('renders into the page-provided slot at the top of the stage, not inside the workspace', async () => {
    const slot = document.createElement('div');
    slot.id = 'top-slot';
    document.body.prepend(slot);
    try {
      render(
        <MemoryRouter>
          <RequirementWorkspace projectId="p-1" view="testing" actionsSlot={slot} />
        </MemoryRouter>,
      );
      await screen.findByText('FR-002 title');
      const button = screen.getByRole('button', { name: 'Generate all test cases' });
      expect(slot.contains(button)).toBe(true);
      expect(screen.getAllByRole('button', { name: 'Generate all test cases' })).toHaveLength(1);
      // The slot comes before the requirement list in the document.
      const firstRow = screen.getByText('FR-001 title');
      expect(button.compareDocumentPosition(firstRow) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    } finally {
      slot.remove();
    }
  });
});
