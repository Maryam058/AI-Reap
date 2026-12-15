// Clicking a section's status count ("N draft", "N in review", "N approved"…) shows only those items (the same
// rule the count uses), opened in full; clicking it again restores the normal list. Statuses and actions are
// untouched. APIs are mocked; nothing reaches a server.
import { cleanup, fireEvent, render, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import type { ArtifactSummary, RequirementSource } from '../../src/api/types';

const { fallback } = vi.hoisted(() => ({
  fallback: <T extends object>(known: T) =>
    new Proxy(known, { get: (target, key) => (target as Record<string | symbol, unknown>)[key] ?? (() => Promise.resolve(null)) }),
}));

const sources = vi.hoisted(() => ({ listForProject: vi.fn(), getClarificationQuestions: vi.fn() }));
const artifacts = vi.hoisted(() => ({ listForProject: vi.fn(), updateStatus: vi.fn() }));
vi.mock('../../src/api/requirementSources', () => ({ requirementSourcesApi: fallback(sources) }));
vi.mock('../../src/api/artifacts', () => ({ artifactsApi: fallback(artifacts) }));
vi.mock('../../src/api/traceability', () => ({ traceabilityApi: fallback({}) }));
vi.mock('../../src/api/aiRuns', () => ({ aiRunsApi: fallback({}) }));
vi.mock('../../src/api/projects', () => ({ projectsApi: fallback({ getMembers: () => Promise.resolve([]) }) }));
vi.mock('../../src/auth/AuthContext', () => ({
  useAuth: () => ({ token: 't', userId: 'u', roles: ['BusinessAnalyst'], hasRole: (r: string) => r === 'BusinessAnalyst' }),
}));

import { RequirementWorkspace } from '../../src/components/RequirementWorkspace';

const SOURCE = { id: 'src-1', projectId: 'p-1', sourceType: 1, rawText: 'notes', createdAt: '2026-11-30T00:00:00Z' } as unknown as RequirementSource;

const art = (id: string, artifactType: number, status: number, data: Record<string, unknown>): ArtifactSummary =>
  ({
    id, projectId: 'p-1', artifactType, code: id, title: `${id} title`, priority: null, status, origin: 0,
    requirementSourceId: 'src-1', data, currentVersion: 1, createdAt: '2026-11-30T00:00:00Z', updatedAt: '2026-11-30T00:00:00Z',
  }) as unknown as ArtifactSummary;
const entity = (id: string, status: number) => art(id, 8, status, { fields: [], keys: [], indexes: [], relationships: `${id} relationships` });
const endpoint = (id: string, status: number, route: string) => art(id, 7, status, { purpose: `${id} purpose`, method: 'GET', route });

// Data entities (flat list): DE-1 AI Generated and DE-2 Draft are in the draft bucket; the rest are not.
// API specifications (grouped by resource): /users has one draft, /orders none, /items one.
const ITEMS = [
  entity('DE-1', 0),
  entity('DE-2', 1),
  entity('DE-3', 3),
  entity('DE-4', 3),
  entity('DE-5', 4),
  endpoint('API-1', 1, '/api/users'),
  endpoint('API-2', 3, '/api/users/{id}'),
  endpoint('API-3', 3, '/api/orders'),
  endpoint('API-4', 3, '/api/orders/{id}'),
  endpoint('API-5', 0, '/api/items'),
  art('SD-1', 6, 3, { overview: 'Approved design' }),
  art('SD-2', 6, 3, { overview: 'Approved design' }),
];

const show = () =>
  render(
    <MemoryRouter>
      <RequirementWorkspace projectId="p-1" view="design" />
    </MemoryRouter>,
  );

const section = (id: string) => document.getElementById(id) as HTMLElement;
const card = (id: string) => document.getElementById(`artifact-${id}`) as HTMLLIElement;
const shownCards = (sec: HTMLElement) =>
  [...sec.querySelectorAll<HTMLLIElement>('li.artifact-card')].filter((c) => !c.hidden && !c.closest('.gen-group[hidden]')).map((c) => c.id.replace('artifact-', ''));
const isExpanded = (c: HTMLLIElement) => !c.classList.contains('is-collapsed') && !(c.querySelector('.artifact-content') as HTMLElement | null)?.hidden;
const draftButton = (sec: HTMLElement) => within(sec).getByRole('button', { name: /^\d+ draft$/ });

beforeEach(() => {
  sources.listForProject.mockResolvedValue([SOURCE]);
  sources.getClarificationQuestions.mockResolvedValue([]);
  artifacts.listForProject.mockResolvedValue(ITEMS);
  artifacts.updateStatus.mockResolvedValue({});
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe('Draft count filter', () => {
  test('shows only the draft items, opened in full, and a second click restores the list', async () => {
    show();
    await waitFor(() => expect(section('sec-data')).toBeTruthy());
    const sec = section('sec-data');
    const btn = draftButton(sec);
    expect(btn.textContent).toBe('2 draft');
    expect(btn.getAttribute('aria-pressed')).toBe('false');
    expect(sec.querySelector('.gen-section-head .gen-summary')?.textContent).toBe('2 draft · 2 approved · 1 rejected');
    expect(shownCards(sec)).toEqual(['DE-1', 'DE-2', 'DE-3', 'DE-4', 'DE-5']);
    expect(['DE-1', 'DE-2'].map((id) => isExpanded(card(id)))).toEqual([false, false]);

    fireEvent.click(btn);
    expect(btn.getAttribute('aria-pressed')).toBe('true');
    expect(btn.classList.contains('is-active')).toBe(true);
    // Only the two draft-bucket items: no approved or rejected item slips in.
    expect(shownCards(sec)).toEqual(['DE-1', 'DE-2']);
    expect(isExpanded(card('DE-1'))).toBe(true);
    expect(isExpanded(card('DE-2'))).toBe(true);
    expect(within(card('DE-2')).getByText('DE-2 relationships')).toBeTruthy();
    // The counts still describe the whole section; statuses are not changed.
    expect(sec.querySelector('.gen-section-head .gen-summary')?.textContent).toBe('2 draft · 2 approved · 1 rejected');
    expect(artifacts.updateStatus).not.toHaveBeenCalled();

    fireEvent.click(btn);
    expect(btn.getAttribute('aria-pressed')).toBe('false');
    expect(shownCards(sec)).toEqual(['DE-1', 'DE-2', 'DE-3', 'DE-4', 'DE-5']);
    // Back to the normal list: cards are compact again.
    expect(['DE-1', 'DE-2', 'DE-3'].map((id) => isExpanded(card(id)))).toEqual([false, false, false]);
  });

  test('in a grouped section, groups without drafts are hidden and groups with drafts open', async () => {
    show();
    await waitFor(() => expect(section('sec-api')).toBeTruthy());
    const sec = section('sec-api');
    fireEvent.click(draftButton(sec));
    expect(shownCards(sec)).toEqual(['API-1', 'API-5']);
    expect(isExpanded(card('API-1'))).toBe(true);
    expect(isExpanded(card('API-5'))).toBe(true);
    const visibleGroups = [...sec.querySelectorAll<HTMLElement>('.gen-group')].filter((g) => !g.hidden);
    expect(visibleGroups.map((g) => g.querySelector('.gen-group-title')?.textContent)).toEqual(['/users', '/items']);
    expect(visibleGroups.every((g) => g.classList.contains('is-open'))).toBe(true);
    expect(visibleGroups[0].querySelector('.gen-group-count')?.textContent).toBe('1 draft of 2 endpoints');

    fireEvent.click(draftButton(sec));
    expect([...sec.querySelectorAll<HTMLElement>('.gen-group')].filter((g) => !g.hidden)).toHaveLength(3);
    expect(sec.querySelector('.gen-group-count')?.textContent).toBe('2 endpoints');
  });

  test('a section with no draft items has no clickable draft count', async () => {
    show();
    await waitFor(() => expect(section('sec-architecture')).toBeTruthy());
    const sec = section('sec-architecture');
    expect(sec.querySelector('.gen-section-head .gen-summary')?.textContent).toBe('2 approved');
    expect(within(sec).queryByRole('button', { name: /draft/ })).toBeNull();
  });

  test('every status count filters: approved and rejected show only their items', async () => {
    show();
    await waitFor(() => expect(section('sec-data')).toBeTruthy());
    const sec = section('sec-data');
    const approved = within(sec).getByRole('button', { name: '2 approved' });
    fireEvent.click(approved);
    expect(approved.getAttribute('aria-pressed')).toBe('true');
    expect(shownCards(sec)).toEqual(['DE-3', 'DE-4']);
    expect(isExpanded(card('DE-3'))).toBe(true);

    // Switching to another count replaces the filter.
    fireEvent.click(within(sec).getByRole('button', { name: '1 rejected' }));
    expect(shownCards(sec)).toEqual(['DE-5']);
    expect(approved.getAttribute('aria-pressed')).toBe('false');

    fireEvent.click(within(sec).getByRole('button', { name: '1 rejected' }));
    expect(shownCards(sec)).toEqual(['DE-1', 'DE-2', 'DE-3', 'DE-4', 'DE-5']);
  });

  test('approving from the "in review" filter closes the card and keeps it in place with its outcome', async () => {
    const pending = entity('DE-6', 2);
    artifacts.listForProject.mockResolvedValue([...ITEMS, pending]);
    artifacts.updateStatus.mockImplementation(() => {
      // Like the server: the next list load returns the recorded decision.
      const approved = { ...pending, status: 3, approvedVersion: 1 };
      artifacts.listForProject.mockResolvedValue([...ITEMS, approved]);
      return Promise.resolve(approved);
    });
    show();
    await waitFor(() => expect(section('sec-data')).toBeTruthy());
    const sec = section('sec-data');
    fireEvent.click(within(sec).getByRole('button', { name: '1 in review' }));
    expect(shownCards(sec)).toEqual(['DE-6']);
    expect(isExpanded(card('DE-6'))).toBe(true);

    fireEvent.click(within(card('DE-6')).getByRole('button', { name: 'Approve' }));
    await waitFor(() => expect(within(card('DE-6')).getByRole('status').textContent).toBe('Approved v1.'));
    expect(isExpanded(card('DE-6'))).toBe(false);
    expect(shownCards(sec)).toEqual(['DE-6']);
    // The active count stays clickable (now 0) so the filter can be switched off.
    const active = within(sec).getByRole('button', { name: '0 in review' });
    expect(active.getAttribute('aria-pressed')).toBe('true');
    fireEvent.click(active);
    expect(shownCards(sec)).toHaveLength(6);
    expect(within(sec).queryByRole('button', { name: /in review/ })).toBeNull();
  });

  test('each section filters on its own, and card actions still work while filtered', async () => {
    show();
    await waitFor(() => expect(section('sec-data')).toBeTruthy());
    fireEvent.click(draftButton(section('sec-data')));
    // The API section is unaffected.
    expect(shownCards(section('sec-api'))).toHaveLength(5);
    expect(draftButton(section('sec-api')).getAttribute('aria-pressed')).toBe('false');

    // DE-2 is a Draft: its existing "Submit for review" action still sends the same status move.
    fireEvent.click(within(card('DE-2')).getByRole('button', { name: 'Submit for review' }));
    await waitFor(() => expect(artifacts.updateStatus).toHaveBeenCalledWith('DE-2', { status: 2 }, 't'));
  });
});
