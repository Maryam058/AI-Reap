// "Generate Missing Artifacts": shown only when a failing check reports missing artifacts the viewer may generate;
// a run calls the existing per-item endpoints only for what is missing (stories, then criteria for them), re-checks
// before requests the server doesn't guard, explains what it can't generate, stops after repeated failures and
// never runs alongside another bulk run. APIs are mocked; nothing reaches a server or an AI provider.
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import type { ArtifactSummary, LifecycleCheck, RequirementSource, TraceabilityGaps, TraceabilityRow } from '../../src/api/types';

const { fallback } = vi.hoisted(() => ({
  fallback: <T extends object>(known: T) =>
    new Proxy(known, { get: (target, key) => (target as Record<string | symbol, unknown>)[key] ?? (() => Promise.resolve(null)) }),
}));

const sources = vi.hoisted(() => ({ listForProject: vi.fn(), generateDesign: vi.fn(), generateTasks: vi.fn() }));
const artifacts = vi.hoisted(() => ({
  listForProject: vi.fn(),
  generateUserStoriesForRequirement: vi.fn(),
  generateAcceptanceCriteria: vi.fn(),
  generateTestCases: vi.fn(),
  getRelationships: vi.fn(),
}));
const traceability = vi.hoisted(() => ({ getMatrix: vi.fn(), getGaps: vi.fn() }));
const auth = vi.hoisted(() => ({ roles: ['BusinessAnalyst'] as string[] }));
const project = vi.hoisted(() => ({ bumpContent: vi.fn() }));
vi.mock('../../src/api/requirementSources', () => ({ requirementSourcesApi: fallback(sources) }));
vi.mock('../../src/api/artifacts', () => ({ artifactsApi: fallback(artifacts) }));
vi.mock('../../src/api/traceability', () => ({ traceabilityApi: fallback(traceability) }));
vi.mock('../../src/auth/AuthContext', () => ({
  useAuth: () => ({ token: 't', userId: 'u', roles: auth.roles, hasRole: (r: string) => auth.roles.includes(r) }),
}));
vi.mock('../../src/context/ProjectContext', () => ({
  useOptionalProjectContext: () => ({ contentVersion: 0, bumpContent: project.bumpContent }),
}));

import { CheckList } from '../../src/components/CheckList';
import { GenerateMissingArtifacts } from '../../src/components/GenerateMissingArtifacts';
import { activeMissingRunLabel } from '../../src/hooks/useMissingArtifacts';
import { claimBulkRun } from '../../src/lib/generationGate';

const art = (id: string, code: string, artifactType: number, extra: Partial<ArtifactSummary> = {}): ArtifactSummary =>
  ({
    id, projectId: 'p', artifactType, code, title: code, priority: null, status: 0, origin: 0,
    requirementSourceId: 's1', data: {}, currentVersion: 1, createdAt: '', updatedAt: '', ...extra,
  }) as ArtifactSummary;
const ref = (id: string) => ({ id, code: id, title: id });
const row = (id: string, stories: string[], criteria: string[], tests: string[] = []): TraceabilityRow => ({
  functionalRequirementId: id, functionalRequirementCode: id, functionalRequirementTitle: id,
  businessObjectives: [], businessRules: [], dataEntities: [], apiSpecifications: [], designArtifacts: [], implementationTasks: [],
  userStories: stories.map(ref), acceptanceCriteria: criteria.map(ref), testCases: tests.map(ref),
});
const GAPS: TraceabilityGaps = { orphans: [], untracedNonFunctionalRequirements: [], nonFunctionalRequirementCount: 0, nonFunctionalTestCoverage: [] };
const SOURCE = { id: 's1', projectId: 'p', sourceType: 1, rawText: 'SRS', createdAt: '' } as RequirementSource;

const failing = (key: string, reason: string): LifecycleCheck => ({
  label: key, passed: false, detail: '',
  guidance: { key, kind: 'action', howTo: '', dependsOn: [], blockers: [{ reason } as never] },
});
const CHAIN = failing('analysis.chain', 'no-story');

// Server state. FR-1 has a story with criteria, FR-2 a story without criteria, FR-3 and FR-4 no story.
let stories: Record<string, string[]>;
let criteria: Record<string, string[]>; // by story
let tests: Record<string, string[]>;
const frIds = ['f1', 'f2', 'f3', 'f4'];
const serve = () => {
  artifacts.listForProject.mockImplementation(async () => [
    ...frIds.map((id, i) => art(id, `FR-${i + 1}`, 0)),
    ...Object.values(stories).flat().map((s) => art(s, s.toUpperCase(), 3)),
    ...Object.values(criteria).flat().map((c) => art(c, c.toUpperCase(), 4)),
  ]);
  traceability.getMatrix.mockImplementation(async () =>
    frIds.map((id) => row(id, stories[id] ?? [], (stories[id] ?? []).flatMap((s) => criteria[s] ?? []), tests[id] ?? [])),
  );
};

let projectSeq = 0;
const show = (props: { checks?: LifecycleCheck[]; kinds?: ('stories' | 'criteria' | 'tests')[] }) => {
  const projectId = `p-${++projectSeq}`; // the run and the data cache are per project: a fresh one per test
  render(
    <MemoryRouter>
      <GenerateMissingArtifacts projectId={projectId} {...props} />
    </MemoryRouter>,
  );
  return projectId;
};

beforeEach(() => {
  auth.roles = ['BusinessAnalyst'];
  stories = { f1: ['us1'], f2: ['us2'] };
  criteria = { us1: ['ac1'] };
  tests = {};
  sources.listForProject.mockResolvedValue([SOURCE]);
  traceability.getGaps.mockResolvedValue(GAPS);
  serve();
  artifacts.generateUserStoriesForRequirement.mockImplementation(async (frId: string) => {
    stories[frId] = [`us-${frId}`];
    return [art(`us-${frId}`, `US-${frId}`, 3)];
  });
  artifacts.generateAcceptanceCriteria.mockImplementation(async (storyId: string) => {
    criteria[storyId] = [`ac-${storyId}a`, `ac-${storyId}b`];
    return criteria[storyId].map((c) => art(c, c, 4));
  });
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe('Generate Missing Artifacts', () => {
  test('previews the missing kinds with counts, then fills only what is missing: stories first, then their criteria', async () => {
    show({ checks: [CHAIN] });
    const button = await screen.findByRole('button', { name: /Generate Missing User Stories and Acceptance Criteria \(5\)/ });
    expect(screen.getByText('User stories for 2 functional requirements')).toBeTruthy();
    expect(screen.getByText(/Acceptance criteria for 1 functional requirement \(1 user story\), then 2 requirements once their stories are generated/)).toBeTruthy();

    fireEvent.click(button);
    await screen.findByText(/^Done: /);

    expect(artifacts.generateUserStoriesForRequirement.mock.calls.map((c) => c[0])).toEqual(['f3', 'f4']);
    // Criteria for FR-2's existing story and the two new stories; never for US-1, which already has criteria.
    expect(artifacts.generateAcceptanceCriteria.mock.calls.map((c) => [c[0], c[2]])).toEqual([
      ['us2', { onlyIfMissing: true }],
      ['us-f3', { onlyIfMissing: true }],
      ['us-f4', { onlyIfMissing: true }],
    ]);
    expect(screen.getByText('Done: 8 artifacts added from 5 requests.')).toBeTruthy();
    expect(screen.getByText(/User stories: 2 added \(2 of 2 done\)/)).toBeTruthy();
    expect(screen.getByText(/still needs review and approval/)).toBeTruthy();
    expect(project.bumpContent).toHaveBeenCalled();
  });

  test('the run summary stays when the checks pass afterwards, until dismissed', async () => {
    const projectId = `p-${++projectSeq}`;
    const view = (checks: LifecycleCheck[]) => (
      <MemoryRouter>
        <GenerateMissingArtifacts projectId={projectId} checks={checks} />
      </MemoryRouter>
    );
    const { rerender, container } = render(view([CHAIN]));
    fireEvent.click(await screen.findByRole('button', { name: /Generate Missing User Stories and Acceptance Criteria \(5\)/ }));
    await screen.findByText(/^Done: /);
    rerender(view([{ ...CHAIN, passed: true, guidance: null }])); // the lifecycle re-read: the check passes now
    expect(screen.getByText('Done: 8 artifacts added from 5 requests.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Generate Missing/ })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Dismiss the run summary' }));
    expect(container.querySelector('.gma')).toBeNull();
  });

  test('a story the server reports as already there counts as "already filled", not as added', async () => {
    artifacts.generateUserStoriesForRequirement.mockImplementation(async (frId: string) => {
      stories[frId] = [`us-${frId}`]; // someone else's story arrived first: the endpoint adds nothing
      return [];
    });
    show({ kinds: ['stories'] });
    fireEvent.click(await screen.findByRole('button', { name: /Generate Missing User Stories \(2\)/ }));
    await screen.findByText(/^Done: /);
    expect(screen.getByText('Done: 0 artifacts added from 0 requests · 2 already filled by then.')).toBeTruthy();
  });

  test('roles the endpoints refuse see no button; QA sees it only for test cases', async () => {
    auth.roles = ['Developer', 'Reviewer'];
    show({ checks: [CHAIN, failing('testing.fr-has-approved-test', 'no-test')] });
    expect(screen.queryByRole('button', { name: /Generate Missing/ })).toBeNull();
    cleanup();

    auth.roles = ['QA'];
    show({ checks: [CHAIN, failing('testing.fr-has-approved-test', 'no-test')] });
    await screen.findByRole('button', { name: /Generate Missing Test Cases \(4\)/ }); // no FR has a test yet
    expect(screen.getByText('Test cases for 4 requirements')).toBeTruthy();
    expect(screen.queryByText(/User stories/)).toBeNull();
  });

  test('nothing missing: no panel at all', async () => {
    stories = { f1: ['us1'], f2: ['us2'], f3: ['us3'], f4: ['us4'] };
    criteria = { us1: ['a'], us2: ['b'], us3: ['c'], us4: ['d'] };
    serve();
    const { container } = render(
      <MemoryRouter>
        <GenerateMissingArtifacts projectId={`p-${++projectSeq}`} checks={[CHAIN]} />
      </MemoryRouter>,
    );
    await waitFor(() => expect(traceability.getMatrix).toHaveBeenCalled());
    await waitFor(() => expect(container.querySelector('.gma')).toBeNull());
  });

  test('a missing prerequisite is explained and nothing is generated for it', async () => {
    criteria = { us1: ['ac1'], us2: ['ac2'] };
    serve();
    show({ kinds: ['criteria'] }); // e.g. "No acceptance criteria yet": stories are not part of this action
    await screen.findByText('Not generated automatically:');
    expect(screen.getByText(/FR-3, FR-4 have no user story yet, so no acceptance criteria can be generated for them\. Generate user stories first\./)).toBeTruthy();
    const button = screen.getByRole('button', { name: 'Generate Missing Acceptance Criteria' });
    expect((button as HTMLButtonElement).disabled).toBe(true);
  });

  test('test cases are re-checked right before each request: one that has a test by then is not requested', async () => {
    artifacts.getRelationships.mockImplementation(async (id: string) =>
      id === 'f1' ? [{ relatedArtifactId: 'tc9', relatedArtifactCode: 'TC-9', relatedArtifactTitle: 'tc', relatedArtifactType: 10, relationshipType: 3, isOutgoing: true }] : [],
    );
    artifacts.generateTestCases.mockImplementation(async (id: string) => [art(`tc-${id}`, `TC-${id}`, 10)]);
    show({ kinds: ['tests'] });
    fireEvent.click(await screen.findByRole('button', { name: /Generate Missing Test Cases \(4\)/ }));
    await screen.findByText(/^Done: /);
    expect(artifacts.generateTestCases.mock.calls.map((c) => c[0])).toEqual(['f2', 'f3', 'f4']);
    expect(screen.getByText('Done: 3 artifacts added from 3 requests · 1 already filled by then.')).toBeTruthy();
  });

  test('after 3 failures in a row the run stops, says why, and offers to continue', async () => {
    artifacts.getRelationships.mockResolvedValue([]);
    artifacts.generateTestCases.mockRejectedValue(new Error('provider down'));
    show({ kinds: ['tests'] });
    fireEvent.click(await screen.findByRole('button', { name: /Generate Missing Test Cases \(4\)/ }));
    await screen.findByText(/Stopped after 3 failures in a row\. Last error: Generation failed\./);
    expect(artifacts.generateTestCases.mock.calls.map((c) => c[0])).toEqual(['f1', 'f2', 'f3']); // FR-4 not attempted
    expect(screen.getByText(/^Stopped: 0 artifacts added from 0 requests · 3 failed\. Use Generate Missing Test Cases again to continue/)).toBeTruthy();
    expect(screen.getByText(/Test cases: 0 added \(0 of 4 done\) · 3 failed · 1 not started/)).toBeTruthy();
    // The button is back, so the user can continue once the problem is fixed.
    expect((screen.getByRole('button', { name: /Generate Missing Test Cases \(4\)/ }) as HTMLButtonElement).disabled).toBe(false);
  });

  test('never alongside another bulk run on the same project', async () => {
    const projectId = `p-${projectSeq + 1}`;
    const release = claimBulkRun(projectId, 'Generate all test cases')!;
    show({ kinds: ['stories'] });
    const button = await screen.findByRole('button', { name: /Generate Missing User Stories \(2\)/ });
    expect((button as HTMLButtonElement).disabled).toBe(true);
    expect(screen.getByText(/Generate all test cases is already running for this project/)).toBeTruthy();
    fireEvent.click(button);
    expect(artifacts.generateUserStoriesForRequirement).not.toHaveBeenCalled();
    release();
  });

  test('the run lists the IDs it processes with each outcome', async () => {
    show({ checks: [CHAIN] });
    fireEvent.click(await screen.findByRole('button', { name: /Generate Missing User Stories and Acceptance Criteria \(5\)/ }));
    await screen.findByText(/^Done: /);
    const storyIds = screen.getByRole('list', { name: 'User stories: IDs processed' });
    expect(storyIds.textContent).toContain('FR-3: generated');
    expect(storyIds.textContent).toContain('FR-4: generated');
    const criteriaIds = screen.getByRole('list', { name: 'Acceptance criteria: IDs processed' });
    expect(criteriaIds.textContent).toContain('US2: generated');
  });

  test('"Retry failed" requests only the items that failed, never the ones that succeeded', async () => {
    artifacts.getRelationships.mockResolvedValue([]);
    let down = true;
    artifacts.generateTestCases.mockImplementation(async (id: string) => {
      if (down && id === 'f2') throw new Error('provider down');
      tests[id] = [`tc-${id}`];
      return [art(`tc-${id}`, `TC-${id}`, 10)];
    });
    show({ kinds: ['tests'] });
    fireEvent.click(await screen.findByRole('button', { name: /Generate Missing Test Cases \(4\)/ }));
    await screen.findByText(/^Partly done: /);
    expect(artifacts.generateTestCases.mock.calls.map((c) => c[0])).toEqual(['f1', 'f2', 'f3', 'f4']);
    expect(screen.getByRole('list', { name: 'Test cases: IDs processed' }).textContent).toContain('FR-2: failed');

    down = false;
    artifacts.generateTestCases.mockClear();
    fireEvent.click(screen.getByRole('button', { name: 'Retry failed (1)' }));
    await screen.findByText('Done: 1 artifact added from 1 request.');
    expect(artifacts.generateTestCases.mock.calls.map((c) => c[0])).toEqual(['f2']);
  });

  test('beside each failing check: its own button named after what it lacks, reporting only its own run', async () => {
    artifacts.getRelationships.mockResolvedValue([]);
    artifacts.generateTestCases.mockImplementation(async (id: string) => [art(`tc-${id}`, `TC-${id}`, 10)]);
    const projectId = `p-${++projectSeq}`;
    render(
      <MemoryRouter>
        <CheckList
          expandFirst={false}
          projectId={projectId}
          checks={[failing('analysis.stories-approved', 'none-yet'), failing('testing.fr-has-approved-test', 'no-test'), failing('analysis.frs-approved', 'needs-approval')]}
        />
      </MemoryRouter>,
    );
    const stories = await screen.findByRole('button', { name: /Generate Missing User Stories \(2\)/ });
    const testsButton = await screen.findByRole('button', { name: /Generate Missing Test Cases \(4\)/ });
    expect(stories).toBeTruthy();
    // An approval check gets no generate button (its guidance links to where approval is done).
    expect(screen.getAllByRole('button', { name: /^Generate Missing/ })).toHaveLength(2);

    fireEvent.click(testsButton);
    await screen.findByText(/^Done: 4 artifacts added/);
    expect(screen.getAllByText(/^Done: /)).toHaveLength(1); // the stories row doesn't repeat the tests run
    expect(artifacts.generateUserStoriesForRequirement).not.toHaveBeenCalled();
  });

  test('while one checklist button runs, the others wait', async () => {
    let finish!: () => void;
    artifacts.getRelationships.mockResolvedValue([]);
    artifacts.generateTestCases.mockImplementation(() => new Promise((resolve) => { finish = () => resolve([]); }));
    const projectId = `p-${++projectSeq}`;
    render(
      <MemoryRouter>
        <CheckList expandFirst={false} projectId={projectId} checks={[failing('analysis.stories-approved', 'none-yet'), failing('testing.fr-has-approved-test', 'no-test')]} />
      </MemoryRouter>,
    );
    const stories = await screen.findByRole('button', { name: /Generate Missing User Stories \(2\)/ });
    fireEvent.click(await screen.findByRole('button', { name: /Generate Missing Test Cases \(4\)/ }));
    await waitFor(() => expect((stories as HTMLButtonElement).disabled).toBe(true));
    expect(screen.getByText(/Generate Missing Test Cases is already running for this project/)).toBeTruthy();
    fireEvent.click(stories);
    expect(artifacts.generateUserStoriesForRequirement).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: 'Stop' }));
    finish();
    await screen.findByText(/^Stopped/);
  });

  test('a run from any button is visible to the workspace single generations, whatever its label', async () => {
    let finish!: () => void;
    artifacts.getRelationships.mockResolvedValue([]);
    artifacts.generateTestCases.mockImplementation(() => new Promise((resolve) => { finish = () => resolve([]); }));
    const projectId = show({ kinds: ['tests'] });
    expect(activeMissingRunLabel(projectId)).toBeNull();
    fireEvent.click(await screen.findByRole('button', { name: /Generate Missing Test Cases \(4\)/ }));
    await waitFor(() => expect(activeMissingRunLabel(projectId)).toBe('Generate Missing Test Cases'));
    fireEvent.click(screen.getByRole('button', { name: 'Stop' }));
    finish();
    await screen.findByText(/^Stopped/);
    expect(activeMissingRunLabel(projectId)).toBeNull();
  });
});
