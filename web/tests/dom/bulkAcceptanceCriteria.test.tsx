// Analysis — "Generate Missing Acceptance Criteria" calls the per-story endpoint (?onlyIfMissing) once for each
// user story of a requirement without any criterion, one at a time, never for a covered requirement; progress,
// completion, failure and Retry are shown; the per-story "Generate acceptance criteria" button is gone, while
// reviewing a criterion still works. APIs are mocked; nothing reaches a server or an AI provider.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import type { ArtifactSummary, RequirementSource, TraceabilityRow } from '../../src/api/types';

const { fallback } = vi.hoisted(() => ({
  fallback: <T extends object>(known: T) =>
    new Proxy(known, { get: (target, key) => (target as Record<string | symbol, unknown>)[key] ?? (() => Promise.resolve(null)) }),
}));

const sources = vi.hoisted(() => ({ listForProject: vi.fn(), getClarificationQuestions: vi.fn() }));
const artifacts = vi.hoisted(() => ({ listForProject: vi.fn(), generateAcceptanceCriteria: vi.fn(), updateStatus: vi.fn(), getRelationships: vi.fn() }));
const traceability = vi.hoisted(() => ({ getMatrix: vi.fn(), getGaps: vi.fn() }));
vi.mock('../../src/api/requirementSources', () => ({ requirementSourcesApi: fallback(sources) }));
vi.mock('../../src/api/artifacts', () => ({ artifactsApi: fallback(artifacts) }));
vi.mock('../../src/api/traceability', () => ({ traceabilityApi: fallback(traceability) }));
vi.mock('../../src/api/aiRuns', () => ({ aiRunsApi: fallback({}) }));
vi.mock('../../src/auth/AuthContext', () => ({
  useAuth: () => ({ token: 't', userId: 'u', roles: ['BusinessAnalyst'], hasRole: (r: string) => r === 'BusinessAnalyst' }),
}));

import { RequirementWorkspace } from '../../src/components/RequirementWorkspace';

const SOURCE = { id: 'src-1', projectId: 'p-1', sourceType: 1, rawText: 'notes', createdAt: '2026-11-30T00:00:00Z' } as unknown as RequirementSource;

const art = (id: string, code: string, artifactType: number, data: Record<string, unknown> = {}, status = 1): ArtifactSummary =>
  ({
    id, projectId: 'p-1', artifactType, code, title: `${code} title`, priority: null, status, origin: 0,
    requirementSourceId: 'src-1', data, currentVersion: 1, createdAt: '', updatedAt: '', createdByUserId: 'someone-else',
  }) as unknown as ArtifactSummary;
const ref = (id: string) => ({ id, code: id.toUpperCase(), title: id });
const row = (id: string, stories: string[], criteria: string[]): TraceabilityRow => ({
  functionalRequirementId: id, functionalRequirementCode: id, functionalRequirementTitle: id,
  businessObjectives: [], businessRules: [], userStories: stories.map(ref), acceptanceCriteria: criteria.map(ref),
  designArtifacts: [], dataEntities: [], apiSpecifications: [], implementationTasks: [], testCases: [],
});

// Server state: FR-001 is covered by an SRS-stated criterion, FR-004 by AC-001 (user story US-004); FR-002 (US-002)
// and FR-003 (US-003) have no criterion; FR-005 has no user story.
let criteria: Record<string, string[]>;
const storyOf: Record<string, string> = { f2: 's2', f3: 's3', f4: 's4' };
const listArtifacts = () => [
  art('f1', 'FR-001', 0, { sourceIds: ['GUI-SH-01'] }),
  art('f2', 'FR-002', 0, { sourceIds: ['GUI-VS-06'] }),
  art('f3', 'FR-003', 0, { sourceIds: ['GUI-VS-09'] }),
  art('f4', 'FR-004', 0, { sourceIds: ['GUI-VS-12'] }),
  art('f5', 'FR-005', 0, { sourceIds: [] }),
  art('s1', 'US-001', 3), art('s2', 'US-002', 3), art('s3', 'US-003', 3), art('s4', 'US-004', 3),
  art('rac1', 'RAC-001', 13, { description: 'Opening the app shows the Visit Scheduler.', coversSourceIds: ['GUI-SH-01'] }, 3),
  ...Object.values(criteria).flat().map((id) => art(id, id.toUpperCase(), 4, { given: 'g', when: 'w', then: 't', kind: 'positive' }, 0)),
];
const matrix = () =>
  ['f1', 'f2', 'f3', 'f4', 'f5'].map((id) => row(id, id === 'f1' ? ['s1'] : storyOf[id] ? [storyOf[id]] : [], criteria[storyOf[id] ?? ''] ?? []));

const show = () =>
  render(
    <MemoryRouter>
      <RequirementWorkspace projectId="p-1" view="analysis" />
    </MemoryRouter>,
  );

const generateButton = () => screen.findByRole('button', { name: /^Generate Missing Acceptance Criteria/ }, { timeout: 5000 });
// The analysis view loads several reads before the count is known; wait for the label rather than a fixed state.
const expectLabel = (label: string) =>
  waitFor(() => expect(screen.getByRole('button', { name: /^Generate Missing Acceptance Criteria/ }).textContent).toBe(label), { timeout: 5000 });
const status = () => document.querySelector('.bulk-ac-status') as HTMLElement | null;

beforeEach(() => {
  criteria = { s4: ['ac1'] };
  sources.listForProject.mockResolvedValue([SOURCE]);
  sources.getClarificationQuestions.mockResolvedValue([]);
  artifacts.listForProject.mockImplementation(async () => listArtifacts());
  artifacts.getRelationships.mockResolvedValue([]);
  traceability.getMatrix.mockImplementation(async () => matrix());
  traceability.getGaps.mockResolvedValue(null);
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe('Generate Missing Acceptance Criteria', () => {
  test('shows the count of requirements it will generate for and the coverage', async () => {
    show();
    await generateButton();
    await expectLabel('Generate Missing Acceptance Criteria (2)');
    expect(screen.getByTestId('ac-coverage').textContent).toBe(
      '5 functional requirements · 3 without acceptance criteria · 1 covered by acceptance criteria stated in the SRS · 1 with user-story acceptance criteria',
    );
    expect(screen.getByText(/1 requirement has no user story yet \(FR-005\)/)).toBeTruthy();
  });

  test('one click generates for every story of an uncovered requirement, once, without asking; a failure gets Retry', async () => {
    artifacts.generateAcceptanceCriteria.mockImplementation(async (id: string) => {
      if (id === 's3') throw new Error('timeout');
      criteria[id] = [`ac-${id}-1`, `ac-${id}-2`];
      return criteria[id].map((c) => art(c, c, 4));
    });
    show();
    const button = await generateButton();
    await expectLabel('Generate Missing Acceptance Criteria (2)');

    fireEvent.click(button);
    fireEvent.click(button); // a second click while running starts nothing

    await waitFor(() => expect(status()?.textContent).toMatch(/Acceptance criteria generated for 1 of 2 user stories: 2 acceptance criteria added; 1 failed\./));
    // No "generate again?" question: nothing existing is overwritten.
    expect(screen.queryByRole('dialog')).toBeNull();
    // Once per target story, in requirement order, always with onlyIfMissing; never US-001 (FR-001 is covered
    // by the SRS) or US-004 (FR-004 already has AC-001).
    expect(artifacts.generateAcceptanceCriteria.mock.calls).toEqual([
      ['s2', 't', { onlyIfMissing: true }],
      ['s3', 't', { onlyIfMissing: true }],
    ]);
    const s = status()!;
    expect(within(s).getByText('1 done')).toBeTruthy();
    expect(within(s).getByText('1 failed')).toBeTruthy();
    expect(within(s).getByText(/US-003/).parentElement?.textContent).toMatch(/US-003 \(FR-003\) Generation failed\./);
    // The coverage is refreshed: FR-002 now has criteria, so only FR-003 is left.
    await expectLabel('Generate Missing Acceptance Criteria (1)');

    // Retry calls the same endpoint for the failed story only.
    artifacts.generateAcceptanceCriteria.mockImplementationOnce(async (id: string) => {
      criteria[id] = [`ac-${id}-1`];
      return [art(`ac-${id}-1`, 'AC-9', 4)];
    });
    await act(async () => fireEvent.click(within(s).getByRole('button', { name: 'Retry US-003' })));
    await waitFor(() => expect(artifacts.generateAcceptanceCriteria).toHaveBeenLastCalledWith('s3', 't', { onlyIfMissing: true }));
    await waitFor(() => expect(status()?.textContent).toMatch(/generated for 2 of 2 user stories: 3 acceptance criteria added\./));
    expect(artifacts.generateAcceptanceCriteria).toHaveBeenCalledTimes(3);
    await expectLabel('Generate Missing Acceptance Criteria (0)');
    expect(((await generateButton()) as HTMLButtonElement).disabled).toBe(true);
  });

  test('shows progress while running and disables the button until it finishes', async () => {
    const pending: Array<() => void> = [];
    artifacts.generateAcceptanceCriteria.mockImplementation(
      (id: string) =>
        new Promise((resolve) =>
          pending.push(() => {
            criteria[id] = [`ac-${id}`];
            resolve([art(`ac-${id}`, 'AC', 4)]);
          }),
        ),
    );
    show();
    const button = await generateButton();
    await expectLabel('Generate Missing Acceptance Criteria (2)');
    fireEvent.click(button);

    await waitFor(() => expect(status()?.textContent).toMatch(/Generating acceptance criteria: 1 of 2 user stories/));
    const running = screen.getByRole('button', { name: 'Generating…' }) as HTMLButtonElement;
    expect(running.disabled).toBe(true);
    expect(screen.getByRole('progressbar', { name: 'Acceptance criteria generation progress' })).toBeTruthy();

    await act(async () => pending.shift()!());
    await waitFor(() => expect(status()?.textContent).toMatch(/2 of 2 user stories/));
    await act(async () => pending.shift()!());
    await waitFor(() => expect(status()?.textContent).toMatch(/Acceptance criteria generated for 2 of 2 user stories: 2 acceptance criteria added\./));
  });

  test('a run that finds nothing missing (re-read at click time) makes no request', async () => {
    show();
    const button = await generateButton();
    await expectLabel('Generate Missing Acceptance Criteria (2)');
    // Another user generated meanwhile: the click re-reads coverage and finds nothing left to do.
    criteria = { s2: ['x'], s3: ['y'], s4: ['ac1'] };
    fireEvent.click(button);

    await waitFor(() => expect(status()?.textContent).toMatch(/No functional requirements need acceptance criteria\./));
    expect(artifacts.generateAcceptanceCriteria).not.toHaveBeenCalled();
  });
});

describe('individual acceptance-criteria generation is removed; review still works', () => {
  test('no story card offers "Generate acceptance criteria", and a criterion can still be approved', async () => {
    artifacts.updateStatus.mockImplementation(async () => ({ ...art('ac1', 'AC1', 4, {}, 3), approvedVersion: 1 }));
    show();
    await screen.findByText('US-002 title');
    expect(screen.queryByRole('button', { name: /^Generate acceptance criteria$/i })).toBeNull();

    const card = document.getElementById('artifact-ac1') as HTMLElement;
    const toggle = card.querySelector<HTMLButtonElement>('.artifact-toggle');
    if (toggle && toggle.getAttribute('aria-expanded') === 'false') fireEvent.click(toggle);
    fireEvent.click(within(card).getByRole('button', { name: 'Approve' }));
    await waitFor(() => expect(artifacts.updateStatus).toHaveBeenCalledWith('ac1', { status: 3, comment: undefined, version: 1 }, 't'));
    await waitFor(() => expect(within(card).getByRole('status').textContent).toBe('Approved v1.'));
  });
});
