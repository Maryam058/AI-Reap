// "Generate again?" â€” every generation step asks first when saved artifacts already exist (read from what the
// server returns, never from a remembered click), generates straight away when none exist, Cancel sends nothing
// and changes nothing, "Yes, Generate Again" calls the existing endpoint once, and only one popup is ever open.
// APIs are mocked; nothing reaches a server or an AI provider.
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import type { ArtifactRelationship, ArtifactSummary, RequirementSource } from '../../src/api/types';
import type { WorkspaceView } from '../../src/components/RequirementWorkspace';

const { fallback } = vi.hoisted(() => ({
  fallback: <T extends object>(known: T) =>
    new Proxy(known, { get: (target, key) => (target as Record<string | symbol, unknown>)[key] ?? (() => Promise.resolve(null)) }),
}));

const sources = vi.hoisted(() => ({
  listForProject: vi.fn(),
  getClarificationQuestions: vi.fn(),
  generateUserStories: vi.fn(),
  generateBusinessRules: vi.fn(),
  generateDesign: vi.fn(),
  generateDataEntities: vi.fn(),
  generateApiSpecs: vi.fn(),
  generateTasks: vi.fn(),
}));
const artifacts = vi.hoisted(() => ({
  listForProject: vi.fn(),
  getRelationships: vi.fn(),
  generateTestCases: vi.fn(),
  generateAcceptanceCriteria: vi.fn(),
}));
vi.mock('../../src/api/requirementSources', () => ({ requirementSourcesApi: fallback(sources) }));
vi.mock('../../src/api/artifacts', () => ({ artifactsApi: fallback(artifacts) }));
vi.mock('../../src/api/traceability', () => ({ traceabilityApi: fallback({}) }));
vi.mock('../../src/api/aiRuns', () => ({ aiRunsApi: fallback({}) }));
vi.mock('../../src/api/projects', () => ({ projectsApi: fallback({ getMembers: () => Promise.resolve([]) }) }));
vi.mock('../../src/api/workRecords', () => ({ workRecordsApi: fallback({ list: () => Promise.resolve([]) }) }));
vi.mock('../../src/auth/AuthContext', () => ({
  useAuth: () => ({ token: 't', userId: 'u', roles: ['BusinessAnalyst'], hasRole: (r: string) => r === 'BusinessAnalyst' }),
}));

import { RequirementWorkspace } from '../../src/components/RequirementWorkspace';

const QUESTION = 'Artifacts have already been generated for this stage. Do you want to generate them again?';
const SOURCE = { id: 'src-1', projectId: 'p-1', sourceType: 1, rawText: 'notes', createdAt: '2026-12-01T00:00:00Z' } as unknown as RequirementSource;

const art = (id: string, code: string, artifactType: number): ArtifactSummary => ({
  id, projectId: 'p-1', artifactType, code, title: `${code} title`, priority: null, status: 1, origin: 0,
  requirementSourceId: 'src-1', data: {}, currentVersion: 1, createdAt: '', updatedAt: '',
});
const link = (id: string, type: number): ArtifactRelationship => ({
  relatedArtifactId: id, relatedArtifactCode: id, relatedArtifactTitle: id, relatedArtifactType: type, relationshipType: 0, isOutgoing: false,
});

let saved: ArtifactSummary[];
const show = (view: WorkspaceView) =>
  render(
    <MemoryRouter>
      <RequirementWorkspace projectId="p-1" view={view} />
    </MemoryRouter>,
  );
const dialog = () => screen.queryByRole('dialog');
// A generation button once the source's saved artifacts have loaded (until then it is disabled).
const ready = async (name: RegExp) => {
  const button = (await screen.findByRole('button', { name })) as HTMLButtonElement;
  await waitFor(() => expect(button.disabled).toBe(false));
  return button;
};

beforeEach(() => {
  saved = [art('f1', 'FR-001', 0)];
  sources.listForProject.mockResolvedValue([SOURCE]);
  sources.getClarificationQuestions.mockResolvedValue([]);
  artifacts.listForProject.mockImplementation(async () => saved);
  artifacts.getRelationships.mockResolvedValue([]);
  for (const fn of [sources.generateUserStories, sources.generateBusinessRules, sources.generateDesign, sources.generateDataEntities, sources.generateApiSpecs, sources.generateTasks]) {
    fn.mockResolvedValue([]);
  }
  artifacts.generateTestCases.mockResolvedValue([]);
  artifacts.generateAcceptanceCriteria.mockResolvedValue([]);
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe('first-time generation', () => {
  test('with nothing saved, generating user stories starts straight away without a popup', async () => {
    show('analysis');
    fireEvent.click(await ready(/Generate user stories/));
    await waitFor(() => expect(sources.generateUserStories).toHaveBeenCalledWith('src-1', 't'));
    expect(dialog()).toBeNull();
  });

  test('with nothing saved, each Design and Development step starts without a popup', async () => {
    show('design');
    fireEvent.click(await ready(/Data entities/));
    await waitFor(() => expect(sources.generateDataEntities).toHaveBeenCalledTimes(1));
    expect(dialog()).toBeNull();
    cleanup();
    show('development');
    fireEvent.click(await ready(/Implementation tasks/));
    await waitFor(() => expect(sources.generateTasks).toHaveBeenCalledTimes(1));
    expect(dialog()).toBeNull();
  });
});

describe('repeated generation', () => {
  test('saved user stories: the popup asks; Cancel sends nothing and leaves the saved stories unchanged', async () => {
    saved = [art('f1', 'FR-001', 0), art('s1', 'US-001', 3), art('s2', 'US-002', 3)];
    show('analysis');
    fireEvent.click(await ready(/Generate user stories/));

    expect(await screen.findByText(QUESTION, { exact: false })).toBeTruthy();
    expect(screen.getByText('2 user stories already exist.')).toBeTruthy();
    const loadsBefore = artifacts.listForProject.mock.calls.length;
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));

    await waitFor(() => expect(dialog()).toBeNull());
    expect(sources.generateUserStories).not.toHaveBeenCalled();
    expect(artifacts.listForProject.mock.calls.length).toBe(loadsBefore);
    expect(screen.getByText('US-001 title')).toBeTruthy();
    expect(screen.getByText('US-002 title')).toBeTruthy();
  });

  test('"Yes, Generate Again" calls the existing endpoint once', async () => {
    saved = [art('f1', 'FR-001', 0), art('r1', 'BR-001', 2)];
    show('analysis');
    fireEvent.click(await ready(/Extract business rules/));
    fireEvent.click(await screen.findByRole('button', { name: 'Yes, Generate Again' }));
    await waitFor(() => expect(sources.generateBusinessRules).toHaveBeenCalledTimes(1));
    expect(sources.generateBusinessRules).toHaveBeenCalledWith('src-1', 't');
    expect(dialog()).toBeNull();
  });

  test('a saved kind asks while an unsaved kind on the same stage does not', async () => {
    saved = [art('f1', 'FR-001', 0), art('d1', 'DSN-001', 6)];
    show('design');
    fireEvent.click(await ready(/API specs/));
    await waitFor(() => expect(sources.generateApiSpecs).toHaveBeenCalledTimes(1));
    expect(dialog()).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: /Solution design/ }));
    expect(await screen.findByText(QUESTION, { exact: false })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Yes, Generate Again' }));
    await waitFor(() => expect(sources.generateDesign).toHaveBeenCalledTimes(1));
  });

  test('Development: saved implementation tasks ask first; Escape cancels', async () => {
    saved = [art('f1', 'FR-001', 0), art('t1', 'TASK-001', 9)];
    show('development');
    fireEvent.click(await ready(/Implementation tasks/));
    expect(await screen.findByText(QUESTION, { exact: false })).toBeTruthy();
    fireEvent.keyDown(document, { key: 'Escape' });
    await waitFor(() => expect(dialog()).toBeNull());
    expect(sources.generateTasks).not.toHaveBeenCalled();
  });

  test('a second click while the popup is open never opens a second popup', async () => {
    saved = [art('f1', 'FR-001', 0), art('s1', 'US-001', 3)];
    show('analysis');
    const button = await ready(/Generate user stories/);
    fireEvent.click(button);
    await screen.findByText(QUESTION, { exact: false });
    fireEvent.click(button);
    await act(async () => {});
    expect(screen.getAllByRole('dialog').length).toBe(1);
    fireEvent.click(screen.getByRole('button', { name: 'Yes, Generate Again' }));
    await waitFor(() => expect(sources.generateUserStories).toHaveBeenCalledTimes(1));
  });
});

describe('per-item generation reads the saved links at click time', () => {
  test('Testing: a requirement with saved test cases asks; one without generates straight away', async () => {
    saved = [art('f1', 'FR-001', 0), art('f2', 'FR-002', 0), art('tc1', 'TC-001', 10)];
    artifacts.getRelationships.mockImplementation(async (id: string) => (id === 'f1' ? [link('tc1', 10)] : []));
    show('testing');
    await screen.findByText('FR-002 title');
    const buttons = await screen.findAllByRole('button', { name: /Generate test cases/ });
    expect(buttons.length).toBe(2);

    fireEvent.click(buttons[1]); // FR-002: no saved test cases
    await waitFor(() => expect(artifacts.generateTestCases).toHaveBeenCalledWith('f2', 't'));
    expect(dialog()).toBeNull();

    fireEvent.click(buttons[0]); // FR-001: one saved test case
    expect(await screen.findByText(QUESTION, { exact: false })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(dialog()).toBeNull());
    expect(artifacts.generateTestCases).toHaveBeenCalledTimes(1);
    expect(artifacts.getRelationships).toHaveBeenCalledWith('f1', 't');
  });

  test('a failed read of what is saved asks rather than regenerating unconfirmed', async () => {
    artifacts.getRelationships.mockRejectedValue(new Error('offline'));
    show('testing');
    fireEvent.click(await ready(/Generate test cases/));
    expect(await screen.findByText(QUESTION, { exact: false })).toBeTruthy();
    expect(artifacts.generateTestCases).not.toHaveBeenCalled();
  });
});
