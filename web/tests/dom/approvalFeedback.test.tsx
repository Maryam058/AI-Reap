// Approve/Reject feedback is shown inside the artifact card: a success line and the new status straight
// from the API response, or a specific failure message with the status left as it was and the buttons
// available to retry. Covers Data Entities in Design and an FR in Analysis (one card component serves every
// stage). APIs are mocked; nothing reaches a server.
import { cleanup, fireEvent, render, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { ApiError } from '../../src/api/client';
import type { ArtifactSummary, RequirementSource } from '../../src/api/types';
import { decisionErrorText, decisionSuccessText, isStaleVersion } from '../../src/lib/decisionFeedback';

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
  useAuth: () => ({ token: 't', userId: 'u', roles: ['Administrator'], hasRole: (r: string) => r === 'Administrator' }),
}));

import { RequirementWorkspace } from '../../src/components/RequirementWorkspace';

const SOURCE = { id: 'src-1', projectId: 'p-1', sourceType: 1, rawText: 'notes', createdAt: '2026-11-30T00:00:00Z' } as unknown as RequirementSource;

const art = (id: string, artifactType: number, status: number, data: Record<string, unknown>, currentVersion = 1): ArtifactSummary =>
  ({
    id, projectId: 'p-1', artifactType, code: id, title: `${id} title`, priority: null, status, origin: 0,
    requirementSourceId: 'src-1', data, currentVersion, createdAt: '2026-11-30T00:00:00Z', updatedAt: '2026-11-30T00:00:00Z',
    createdByUserId: 'someone-else',
  }) as unknown as ArtifactSummary;
const entity = (id: string, status = 0) => art(id, 8, status, { fields: [], keys: [], indexes: [], relationships: `${id} relationships` });

const problem = (status: number, code: string, detail: string, title = 'The request conflicts with the current state.') =>
  new ApiError(status, JSON.stringify({ status, code, title, detail }));

const show = (view: 'design' | 'analysis' = 'design') =>
  render(
    <MemoryRouter>
      <RequirementWorkspace projectId="p-1" view={view} />
    </MemoryRouter>,
  );

const card = (id: string) => document.getElementById(`artifact-${id}`) as HTMLLIElement;
const pill = (id: string) => card(id).querySelector('.artifact-badges .status-pill') as HTMLElement;
const openCard = (id: string) => {
  const toggle = card(id).querySelector<HTMLButtonElement>('.artifact-toggle');
  if (toggle && toggle.getAttribute('aria-expanded') === 'false') fireEvent.click(toggle);
};
const button = (id: string, name: string) => within(card(id)).queryByRole('button', { name });
const comment = (id: string) => within(card(id)).getByLabelText(`Review comment for ${id}`) as HTMLInputElement;
const banner = () => document.querySelector('.req-alert');

let list: ArtifactSummary[];
// Like the server: a recorded decision is what the next list load returns.
const records = (updated: ArtifactSummary) => {
  list = list.map((a) => (a.id === updated.id ? updated : a));
  return updated;
};

beforeEach(() => {
  list = [entity('DE-001'), entity('DE-002')];
  sources.listForProject.mockResolvedValue([SOURCE]);
  sources.getClarificationQuestions.mockResolvedValue([]);
  artifacts.listForProject.mockImplementation(() => Promise.resolve(list));
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe('decision messages', () => {
  test('each failure kind gets its own message, and every one says nothing was recorded', () => {
    const cases: [unknown, RegExp][] = [
      [problem(409, 'conflict', 'v1 is not the current version of DE-001 (v2). This artifact changed since you loaded it. Reload and try again.'), /changed after you opened it.*latest version is now shown/],
      [new ApiError(401, ''), /session has expired.*Sign in again/],
      [new ApiError(403, ''), /do not have permission to approve this artifact/],
      [problem(403, 'forbidden', 'You cannot approve FR-041: you are its author.', 'You are not allowed to do this.'), /^You cannot approve FR-041: you are its author\./],
      [new ApiError(500, 'boom\n at Stack.trace'), /server ran into a problem.*Try again in a moment/],
      [new TypeError('Failed to fetch'), /Could not reach the server/],
      [problem(409, 'conflict', 'FR-008 cannot be approved: evidence-unverified.'), /^FR-008 cannot be approved: evidence-unverified\./],
      [problem(409, 'invalid_status_transition', 'An artifact cannot move from Approved to Approved.', 'Invalid status change.'), /cannot move from Approved.*Reload the page/],
      [new ApiError(404, ''), /no longer exists/],
    ];
    for (const [err, expected] of cases) {
      const text = decisionErrorText(err, 'approve');
      expect(text).toMatch(expected);
      expect(text).toContain('The approval was not recorded.');
      expect(text).not.toContain('Stack.trace');
    }
    expect(decisionErrorText(new ApiError(500, ''), 'reject')).toContain('The rejection was not recorded.');
    expect(decisionSuccessText('approve', 2)).toBe('Approved v2.');
    expect(decisionSuccessText('reject', 1)).toMatch(/^Rejected v1\./);
    expect(isStaleVersion(cases[0][0])).toBe(true);
    expect(isStaleVersion(cases[6][0])).toBe(false);
  });
});

describe('approve/reject feedback on the card', () => {
  test('a Data Entity approval shows success in the card and the status changes from the API response', async () => {
    artifacts.updateStatus.mockImplementation(() => Promise.resolve(records({ ...entity('DE-001', 3), approvedVersion: 1 } as ArtifactSummary)));
    show();
    await waitFor(() => expect(card('DE-001')).toBeTruthy());
    openCard('DE-001');
    expect(pill('DE-001').textContent).toBe('AI Generated');

    fireEvent.click(button('DE-001', 'Approve')!);
    await waitFor(() => expect(within(card('DE-001')).getByRole('status').textContent).toBe('Approved v1.'));
    expect(artifacts.updateStatus).toHaveBeenCalledWith('DE-001', { status: 3, comment: undefined, version: 1 }, 't');
    expect(pill('DE-001').textContent).toBe('Approved');
    // Approved: no more Approve/Reject on this card; the other card is untouched.
    expect(button('DE-001', 'Approve')).toBeNull();
    expect(pill('DE-002').textContent).toBe('AI Generated');
    expect(within(card('DE-001')).queryByRole('alert')).toBeNull();
    // The decision is made: the card closes, its outcome still shown under the header.
    expect(card('DE-001').classList.contains('is-collapsed')).toBe(true);
    expect((card('DE-001').querySelector('.artifact-content') as HTMLElement).hidden).toBe(true);
  });

  test('a rejection with a reason shows success and the Rejected status', async () => {
    artifacts.updateStatus.mockImplementation(() => Promise.resolve(records(entity('DE-002', 4))));
    show();
    await waitFor(() => expect(card('DE-002')).toBeTruthy());
    openCard('DE-002');
    fireEvent.change(comment('DE-002'), { target: { value: 'Not in the SRS.' } });
    fireEvent.click(button('DE-002', 'Reject')!);
    await waitFor(() => expect(within(card('DE-002')).getByRole('status').textContent).toMatch(/^Rejected v1\./));
    expect(artifacts.updateStatus).toHaveBeenCalledWith('DE-002', { status: 4, comment: 'Not in the SRS.', version: 1 }, 't');
    expect(pill('DE-002').textContent).toBe('Rejected');
    expect(comment('DE-002').value).toBe('');
  });

  test('a server failure shows in the card, keeps the status and comment, and a retry succeeds', async () => {
    artifacts.updateStatus.mockRejectedValueOnce(new ApiError(500, 'Internal Server Error')).mockImplementationOnce(() => Promise.resolve(records(entity('DE-001', 3))));
    show();
    await waitFor(() => expect(card('DE-001')).toBeTruthy());
    openCard('DE-001');
    fireEvent.change(comment('DE-001'), { target: { value: 'Looks right' } });
    fireEvent.click(button('DE-001', 'Approve')!);

    const alert = await within(card('DE-001')).findByRole('alert');
    expect(alert.textContent).toMatch(/server ran into a problem/);
    expect(pill('DE-001').textContent).toBe('AI Generated');
    expect(comment('DE-001').value).toBe('Looks right');
    expect(banner()).toBeNull(); // shown on the card, not (only) in the far-away banner
    expect((button('DE-001', 'Approve') as HTMLButtonElement).disabled).toBe(false);

    fireEvent.click(button('DE-001', 'Approve')!);
    await waitFor(() => expect(within(card('DE-001')).getByRole('status').textContent).toBe('Approved v1.'));
    expect(within(card('DE-001')).queryByRole('alert')).toBeNull();
    expect(pill('DE-001').textContent).toBe('Approved');
  });

  test('a version conflict explains it and reloads the list so the card shows the latest version', async () => {
    artifacts.updateStatus.mockRejectedValue(
      problem(409, 'conflict', 'v1 is not the current version of DE-001 (v2). This artifact changed since you loaded it. Reload and try again.'),
    );
    show();
    await waitFor(() => expect(card('DE-001')).toBeTruthy());
    openCard('DE-001');
    const loadsBefore = artifacts.listForProject.mock.calls.length;
    list = [art('DE-001', 8, 0, { fields: [], keys: [], indexes: [], relationships: 'edited' }, 2), entity('DE-002')];

    fireEvent.click(button('DE-001', 'Approve')!);
    const alert = await within(card('DE-001')).findByRole('alert');
    expect(alert.textContent).toMatch(/changed after you opened it.*not recorded.*decide again/);
    await waitFor(() => expect(artifacts.listForProject.mock.calls.length).toBeGreaterThan(loadsBefore));
    await waitFor(() => expect(card('DE-001').querySelector('.work-record-head .muted')?.textContent).toBe('v2'));
    expect(pill('DE-001').textContent).toBe('AI Generated');
    expect(within(card('DE-001')).getByRole('alert')).toBeTruthy(); // message survives the reload
  });

  test('expired session and permission refusals get their own messages', async () => {
    artifacts.updateStatus.mockRejectedValueOnce(new ApiError(401, '')).mockRejectedValueOnce(new ApiError(403, ''));
    show();
    await waitFor(() => expect(card('DE-001')).toBeTruthy());
    openCard('DE-001');
    fireEvent.click(button('DE-001', 'Approve')!);
    expect((await within(card('DE-001')).findByRole('alert')).textContent).toMatch(/session has expired/);
    fireEvent.click(button('DE-001', 'Approve')!);
    await waitFor(() => expect(within(card('DE-001')).getByRole('alert').textContent).toMatch(/do not have permission to approve/));
    expect(pill('DE-001').textContent).toBe('AI Generated');
  });

  test('the same card feedback applies to a functional requirement in Analysis', async () => {
    list = [art('FR-001', 0, 0, { description: 'The system shall plan routes.' })];
    artifacts.updateStatus.mockRejectedValue(problem(409, 'conflict', 'FR-001 cannot be approved: evidence-unverified (a cited source quote was not found).'));
    show('analysis');
    await waitFor(() => expect(card('FR-001')).toBeTruthy());
    openCard('FR-001');
    fireEvent.click(button('FR-001', 'Approve')!);
    const alert = await within(card('FR-001')).findByRole('alert');
    expect(alert.textContent).toMatch(/^FR-001 cannot be approved: evidence-unverified.*The approval was not recorded\.$/);
    expect(pill('FR-001').textContent).toBe('AI Generated');
  });
});
