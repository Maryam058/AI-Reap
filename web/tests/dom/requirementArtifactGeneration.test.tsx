// Analysis — a functional requirement card offers "Generate User Story" / "Generate Acceptance Criteria" only for what
// that requirement is missing. Following an exit-check link (?source=&focus=) still opens and highlights the card.
// Generation calls the per-requirement / per-story endpoints once per click, never for existing artifacts, shows
// success or failure with Retry, and recalculates what is missing. APIs are mocked; nothing reaches a server or an AI.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import type { ArtifactSummary, RequirementSource, TraceabilityRow } from '../../src/api/types';

const { fallback } = vi.hoisted(() => ({
  fallback: <T extends object>(known: T) =>
    new Proxy(known, { get: (target, key) => (target as Record<string | symbol, unknown>)[key] ?? (() => Promise.resolve(null)) }),
}));

const sources = vi.hoisted(() => ({ listForProject: vi.fn(), getClarificationQuestions: vi.fn(), generateUserStories: vi.fn() }));
const artifacts = vi.hoisted(() => ({
  listForProject: vi.fn(),
  generateAcceptanceCriteria: vi.fn(),
  generateUserStoriesForRequirement: vi.fn(),
  updateStatus: vi.fn(),
  getRelationships: vi.fn(),
}));
const traceability = vi.hoisted(() => ({ getMatrix: vi.fn(), getGaps: vi.fn() }));
const auth = vi.hoisted(() => ({ roles: ['BusinessAnalyst'] as string[] }));
vi.mock('../../src/api/requirementSources', () => ({ requirementSourcesApi: fallback(sources) }));
vi.mock('../../src/api/artifacts', () => ({ artifactsApi: fallback(artifacts) }));
vi.mock('../../src/api/traceability', () => ({ traceabilityApi: fallback(traceability) }));
vi.mock('../../src/api/aiRuns', () => ({ aiRunsApi: fallback({}) }));
vi.mock('../../src/auth/AuthContext', () => ({
  useAuth: () => ({ token: 't', userId: 'u', roles: auth.roles, hasRole: (r: string) => auth.roles.includes(r) }),
}));

import { RequirementWorkspace } from '../../src/components/RequirementWorkspace';

const SOURCE = { id: 'src-1', projectId: 'p-1', sourceType: 1, rawText: 'notes', createdAt: '2026-12-01T00:00:00Z' } as unknown as RequirementSource;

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

// Server state: FR-001 has a story and criteria (approved), FR-002 a story without criteria, FR-003 nothing.
let storiesOf: Record<string, string[]>;
let criteriaOf: Record<string, string[]>;
const listArtifacts = () => [
  art('f1', 'FR-001', 0, {}, 3),
  art('f2', 'FR-002', 0, {}, 0),
  art('f3', 'FR-003', 0, {}, 0),
  ...Object.values(storiesOf).flat().map((id) => art(id, id.toUpperCase(), 3, {}, id === 's1' ? 3 : 0)),
  ...Object.values(criteriaOf).flat().map((id) => art(id, id.toUpperCase(), 4, { given: 'g', when: 'w', then: 't', kind: 'positive' }, id === 'ac1' ? 3 : 0)),
];
const matrix = () =>
  ['f1', 'f2', 'f3'].map((id) => {
    const stories = storiesOf[id] ?? [];
    return row(id, stories, stories.flatMap((s) => criteriaOf[s] ?? []));
  });

const show = (entry = '/') =>
  render(
    <MemoryRouter initialEntries={[entry]}>
      <RequirementWorkspace projectId="p-1" view="analysis" />
    </MemoryRouter>,
  );

const card = (id: string) => document.getElementById(`artifact-${id}`) as HTMLElement;
const cardButton = (id: string, label: RegExp) => within(card(id)).queryByRole('button', { name: label, hidden: true }) as HTMLButtonElement | null;
const storyButton = (id: string) => cardButton(id, /Generate User Story/);
const criteriaButton = (id: string) => cardButton(id, /Generate Acceptance Criteria/);
// Opens a card the way a person does (non-focused cards start compact).
const expand = (id: string) => {
  const toggle = within(card(id)).getByRole('button', { name: new RegExp(id.replace('f', 'FR-00')) });
  if (toggle.getAttribute('aria-expanded') !== 'true') fireEvent.click(toggle);
};
const loaded = () => waitFor(() => expect(card('f3')?.querySelector('.req-gen')).toBeTruthy(), { timeout: 5000 });

beforeEach(() => {
  Element.prototype.scrollIntoView = () => {}; // not implemented by jsdom
  auth.roles = ['BusinessAnalyst'];
  storiesOf = { f1: ['s1'], f2: ['s2'] };
  criteriaOf = { s1: ['ac1'] };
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

describe('Generate missing artifacts from a requirement card', () => {
  test('an exit-check link still opens and highlights the requirement, which offers both missing artifacts', async () => {
    show('/?source=src-1&focus=f3');
    await loaded();
    await waitFor(() => expect(card('f3').classList.contains('is-focused')).toBe(true));
    expect(within(card('f3')).getByRole('button', { name: /FR-003/ }).getAttribute('aria-expanded')).toBe('true');
    expect(card('f3').querySelector('.artifact-content')?.hasAttribute('hidden')).toBe(false);
    // Both missing: both shown; criteria wait for a story.
    expect(storyButton('f3')).toBeTruthy();
    expect(criteriaButton('f3')?.disabled).toBe(true);
    expect(within(card('f3')).getByText(/Generate the user story first/)).toBeTruthy();
    // The card's own review actions are unchanged.
    expect(within(card('f3')).getByRole('button', { name: 'Approve' })).toBeTruthy();
    expect(within(card('f3')).getByRole('button', { name: 'Edit' })).toBeTruthy();
  });

  test('only what is missing is offered: nothing when both exist, criteria only when the story exists', async () => {
    show();
    await loaded();
    expect(card('f1').querySelector('.req-gen')).toBeNull();
    expect(storyButton('f2')).toBeNull();
    expect(criteriaButton('f2')?.disabled).toBe(false);
  });

  test('Generate User Story: one request per click run, linked to the requirement; then the button goes and criteria open up', async () => {
    let finish: () => void = () => {};
    artifacts.generateUserStoriesForRequirement.mockImplementation(
      (id: string) =>
        new Promise((resolve) => {
          finish = () => {
            storiesOf[id] = ['s3'];
            resolve([art('s3', 'US-003', 3, {}, 0)]);
          };
        }),
    );
    show('/?source=src-1&focus=f3');
    await loaded();
    const button = storyButton('f3')!;
    fireEvent.click(button);
    fireEvent.click(button); // repeated click while running starts nothing
    const running = () => card('f3').querySelector('.req-gen-row button') as HTMLButtonElement;
    await waitFor(() => expect(running().textContent).toBe('Generating…'));
    expect(running().disabled).toBe(true);
    expect(running().getAttribute('aria-busy')).toBe('true');
    await act(async () => finish());

    await waitFor(() => expect(storyButton('f3')).toBeNull());
    expect(artifacts.generateUserStoriesForRequirement.mock.calls).toEqual([['f3', 't']]);
    expect(within(card('f3')).getByRole('status').textContent).toMatch(/1 user story generated: US-003\. It is AI Generated and waits for review; nothing was approved\./);
    expect(screen.queryByRole('dialog')).toBeNull();
    // Missing status recalculated: FR-003 now has a story, so criteria can be generated.
    await waitFor(() => expect(criteriaButton('f3')?.disabled).toBe(false));
    // The new story is listed (AI Generated, awaiting review) and "Show" opens it.
    expect(card('s3')).toBeTruthy();
    fireEvent.click(within(card('f3')).getByRole('button', { name: 'Show US-003' }));
    await waitFor(() => expect(card('s3').classList.contains('is-focused')).toBe(true));
    // Nothing else was generated or changed.
    expect(sources.generateUserStories).not.toHaveBeenCalled();
    expect(artifacts.generateAcceptanceCriteria).not.toHaveBeenCalled();
    expect(artifacts.updateStatus).not.toHaveBeenCalled();
  });

  test('Generate Acceptance Criteria re-reads coverage, generates only for this requirement’s story, and a failure offers Retry', async () => {
    artifacts.generateAcceptanceCriteria.mockRejectedValueOnce(new Error('timeout'));
    show();
    await loaded();
    expand('f2');
    fireEvent.click(criteriaButton('f2')!);
    await waitFor(() => expect(within(card('f2')).getByRole('alert').textContent).toMatch(/Generating acceptance criteria failed/));
    expect(criteriaButton('f2')?.textContent).toBe('Retry: Generate Acceptance Criteria');
    expect(artifacts.generateAcceptanceCriteria.mock.calls).toEqual([['s2', 't', { onlyIfMissing: true }]]);

    artifacts.generateAcceptanceCriteria.mockImplementationOnce(async (id: string) => {
      criteriaOf[id] = ['ac2'];
      return [art('ac2', 'AC-002', 4, { then: 't' }, 0)];
    });
    fireEvent.click(criteriaButton('f2')!);
    await waitFor(() => expect(criteriaButton('f2')).toBeNull());
    expect(within(card('f2')).getByRole('status').textContent).toMatch(/1 acceptance criterion generated: AC-002/);
    expect(artifacts.generateAcceptanceCriteria.mock.calls).toEqual([
      ['s2', 't', { onlyIfMissing: true }],
      ['s2', 't', { onlyIfMissing: true }],
    ]);
    // The approved FR-001 and its criteria were never touched.
    expect(artifacts.generateAcceptanceCriteria.mock.calls.some(([id]) => id === 's1')).toBe(false);
  });

  test('criteria added meanwhile are not duplicated: the click re-reads coverage and generates nothing', async () => {
    show();
    await loaded();
    expand('f2');
    criteriaOf.s2 = ['ac-elsewhere']; // generated in another tab after this page loaded
    fireEvent.click(criteriaButton('f2')!);
    await waitFor(() => expect(within(card('f2')).getByRole('status').textContent).toMatch(/already has acceptance criteria, so nothing was generated/));
    expect(artifacts.generateAcceptanceCriteria).not.toHaveBeenCalled();
    await waitFor(() => expect(criteriaButton('f2')).toBeNull());
  });

  test('a partial criteria run keeps what was saved, names the failed story, and Retry generates only what is still missing', async () => {
    storiesOf = { f1: ['s1'], f2: ['s2', 's4'] };
    artifacts.generateAcceptanceCriteria.mockImplementation(async (id: string) => {
      if (id === 's2') {
        criteriaOf.s2 = ['ac2'];
        return [art('ac2', 'AC-002', 4, { then: 't' }, 0)];
      }
      throw new Error('timeout');
    });
    show();
    await loaded();
    expand('f2');
    fireEvent.click(criteriaButton('f2')!);

    const alert = () => within(card('f2')).getByRole('alert').textContent ?? '';
    await waitFor(() =>
      expect(alert()).toMatch(
        /1 acceptance criterion generated: AC-002\. It is AI Generated .*Generating acceptance criteria failed for S4: the request did not complete .* Retry generates them only for user stories that still have none\./,
      ),
    );
    // FR-002 now counts as covered (S2 has a criterion), yet Retry stays offered for S4; the saved one can be shown.
    await waitFor(() => expect(card('ac2')).toBeTruthy());
    expect(criteriaButton('f2')?.textContent).toBe('Retry: Generate Acceptance Criteria');
    expect(criteriaButton('f2')?.disabled).toBe(false);
    expect(within(card('f2')).getByRole('button', { name: 'Show AC-002' })).toBeTruthy();

    // Retry: both stories are sent "only if missing"; the server skips S2 (empty result) and generates for S4.
    artifacts.generateAcceptanceCriteria.mockImplementation(async (id: string) => {
      if (id === 's2') return [];
      criteriaOf.s4 = ['ac4'];
      return [art('ac4', 'AC-004', 4, { then: 't' }, 0)];
    });
    fireEvent.click(criteriaButton('f2')!);
    await waitFor(() => expect(within(card('f2')).getByRole('status').textContent).toMatch(/1 acceptance criterion generated: AC-004\./));
    expect(criteriaButton('f2')).toBeNull();
    expect(within(card('f2')).queryByRole('alert')).toBeNull();
    expect(artifacts.generateAcceptanceCriteria.mock.calls.map(([id, , options]) => [id, options])).toEqual([
      ['s2', { onlyIfMissing: true }],
      ['s4', { onlyIfMissing: true }],
      ['s2', { onlyIfMissing: true }],
      ['s4', { onlyIfMissing: true }],
    ]);
    // Nothing duplicated or overwritten: one criterion per story.
    expect(criteriaOf).toEqual({ s1: ['ac1'], s2: ['ac2'], s4: ['ac4'] });
  });

  test('a card criteria run and Generate Missing Acceptance Criteria block each other', async () => {
    const bulkButton = () => document.querySelector('#sec-generate-ac button') as HTMLButtonElement;
    let finishCard: () => void = () => {};
    artifacts.generateAcceptanceCriteria.mockImplementationOnce(
      (id: string) =>
        new Promise((resolve) => {
          finishCard = () => {
            criteriaOf[id] = ['ac2'];
            resolve([art('ac2', 'AC-002', 4, { then: 't' }, 0)]);
          };
        }),
    );
    show();
    await loaded();
    expand('f2');
    await waitFor(() => expect(bulkButton().disabled).toBe(false));

    // The card runs: the bulk button is disabled and says why.
    fireEvent.click(criteriaButton('f2')!);
    await waitFor(() => expect(bulkButton().disabled).toBe(true));
    expect(bulkButton().title).toBe('Acceptance criteria are being generated for a requirement. Wait for it to finish.');
    fireEvent.click(bulkButton());
    await act(async () => finishCard());
    await waitFor(() => expect(within(card('f2')).getByRole('status').textContent).toMatch(/AC-002/));
    expect(artifacts.generateAcceptanceCriteria).toHaveBeenCalledTimes(1);

    // The bulk run runs (FR-003 gets a story to generate for): the card's criteria button is disabled and says why.
    storiesOf.f3 = ['s3'];
    let finishBulk: () => void = () => {};
    artifacts.generateAcceptanceCriteria.mockImplementation(
      (id: string) =>
        new Promise((resolve) => {
          finishBulk = () => {
            criteriaOf[id] = ['ac3'];
            resolve([art('ac3', 'AC-003', 4, { then: 't' }, 0)]);
          };
        }),
    );
    // A fresh page so the plan sees FR-003's story; its card then offers criteria.
    cleanup();
    show();
    await loaded();
    expand('f3');
    await waitFor(() => expect(criteriaButton('f3')?.disabled).toBe(false));
    fireEvent.click(bulkButton());
    await waitFor(() => expect(criteriaButton('f3')?.disabled).toBe(true));
    expect(within(card('f3')).getByText('Generate Missing Acceptance Criteria is running.')).toBeTruthy();
    await act(async () => finishBulk());
    await waitFor(() => expect(criteriaButton('f3')).toBeNull());
  });

  test('a card story run and the source-level Generate user stories block each other', async () => {
    // Pipeline step "Generate user stories" (its label, then the count of stories already generated).
    const sourceButton = () => screen.getAllByRole('button', { hidden: true }).find((b) => /^Generate user stories/.test(b.textContent ?? '')) as HTMLButtonElement;
    let finishCard: () => void = () => {};
    artifacts.generateUserStoriesForRequirement.mockImplementationOnce(
      (id: string) =>
        new Promise((resolve) => {
          finishCard = () => {
            storiesOf[id] = ['s3'];
            resolve([art('s3', 'US-003', 3, {}, 0)]);
          };
        }),
    );
    show('/?source=src-1&focus=f3');
    await loaded();
    await waitFor(() => expect(sourceButton().disabled).toBe(false));

    // The card runs: the source-level button is disabled.
    fireEvent.click(storyButton('f3')!);
    await waitFor(() => expect(sourceButton().disabled).toBe(true));
    fireEvent.click(sourceButton());
    expect(sources.generateUserStories).not.toHaveBeenCalled();
    await act(async () => finishCard());
    await waitFor(() => expect(sourceButton().disabled).toBe(false));

    // The source-level run runs (after its "Generate again?" confirmation): a card's story button is disabled and says why.
    storiesOf = { f1: ['s1'], f2: ['s2'] };
    cleanup();
    let finishSource: () => void = () => {};
    sources.generateUserStories.mockImplementation(() => new Promise((resolve) => (finishSource = () => resolve([]))));
    show('/?source=src-1&focus=f3');
    await loaded();
    fireEvent.click(sourceButton());
    fireEvent.click(await screen.findByRole('button', { name: 'Yes, Generate Again' }));
    await waitFor(() => expect(storyButton('f3')?.disabled).toBe(true));
    expect(within(card('f3')).getByText('User stories are being generated for the whole source.')).toBeTruthy();
    expect(artifacts.generateUserStoriesForRequirement).toHaveBeenCalledTimes(1);
    await act(async () => finishSource());
    await waitFor(() => expect(storyButton('f3')?.disabled).toBe(false));
  });

  test('roles that may not generate (Reviewer) see no Generate buttons', async () => {
    auth.roles = ['Reviewer'];
    show('/?source=src-1&focus=f3');
    await waitFor(() => expect(card('f3')).toBeTruthy(), { timeout: 5000 });
    await waitFor(() => expect(card('f3').classList.contains('is-focused')).toBe(true));
    expect(document.querySelector('.req-gen')).toBeNull();
  });
});
