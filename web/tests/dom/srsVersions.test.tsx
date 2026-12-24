// SRS document & versions — the panel lists every version (newest first) with its status and which one is current,
// uploads a new version without claiming it is current, shows a refused duplicate's reason, withdraws a pending
// version after confirmation, and the workspace never offers a later version as a source tab. APIs are mocked;
// nothing reaches a server. "V2" here is a fixture, not the real extended SRS.
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import type { RequirementSource, SrsChange, SrsChangeDecision, SrsComparison, SrsDocumentVersions, SrsIncrementalPlan, SrsReviewSummary, SrsVersion, SrsVersionImpact } from '../../src/api/types';

const { fallback } = vi.hoisted(() => ({
  fallback: <T extends object>(known: T) =>
    new Proxy(known, { get: (target, key) => (target as Record<string | symbol, unknown>)[key] ?? (() => Promise.resolve(null)) }),
}));

const api = vi.hoisted(() => ({
  listForProject: vi.fn(),
  listVersions: vi.fn(),
  uploadVersion: vi.fn(),
  withdrawVersion: vi.fn(),
  getClarificationQuestions: vi.fn(),
  getAnalysis: vi.fn(),
  extractionStatus: vi.fn(),
  aiPlan: vi.fn(),
}));
const artifacts = vi.hoisted(() => ({ listForProject: vi.fn() }));
vi.mock('../../src/api/requirementSources', () => ({ requirementSourcesApi: fallback(api) }));
vi.mock('../../src/api/artifacts', () => ({ artifactsApi: fallback(artifacts) }));
vi.mock('../../src/api/traceability', () => ({ traceabilityApi: fallback({}) }));
vi.mock('../../src/api/aiRuns', () => ({ aiRunsApi: fallback({}) }));
vi.mock('../../src/api/projects', () => ({
  projectsApi: fallback({ getMembers: () => Promise.resolve([{ userId: 'ba-1', displayName: 'Dana Lee' }]) }),
}));
const auth = vi.hoisted(() => ({ roles: ['BusinessAnalyst'] as string[] }));
vi.mock('../../src/auth/AuthContext', () => ({
  useAuth: () => ({ token: 't', userId: 'ba-2', hasRole: (r: string) => auth.roles.includes(r) }),
}));

import { ApiError } from '../../src/api/client';
import { RequirementWorkspace } from '../../src/components/RequirementWorkspace';
import { SrsVersionsPanel } from '../../src/components/SrsVersionsPanel';

const v = (over: Partial<SrsVersion>): SrsVersion => ({
  sourceId: 'v1',
  versionNumber: 1,
  fileName: 'SRS  Nurse Visit Scheduler & Route Planner.pdf',
  sourceType: 2,
  originalFormat: 'pdf',
  originalLength: 533679,
  sha256: 'aa',
  textLength: 18349,
  createdByUserId: 'ba-1',
  createdAt: '2026-11-24T10:18:27Z',
  status: null,
  isLatestCompared: true,
  isActiveBaseline: true,
  ...over,
});

const onlyV1: SrsDocumentVersions = {
  documentId: 'v1',
  projectId: 'p-1',
  documentName: 'SRS  Nurse Visit Scheduler & Route Planner.pdf',
  latestComparedVersionId: 'v1',
  latestComparedVersionNumber: 1,
  activeBaselineVersionId: 'v1',
  activeBaselineVersionNumber: 1,
  pendingVersionId: null,
  versions: [v({})],
};

const withV2: SrsDocumentVersions = {
  ...onlyV1,
  documentName: 'SRS Nurse Route v2 (fixture).pdf',
  pendingVersionId: 'v2',
  versions: [
    v({}),
    v({ sourceId: 'v2', versionNumber: 2, fileName: 'SRS Nurse Route v2 (fixture).pdf', createdByUserId: 'ba-2', status: 0, isLatestCompared: false, isActiveBaseline: false }),
  ],
};

beforeEach(() => {
  auth.roles = ['BusinessAnalyst'];
  Object.values(api).forEach((m) => m.mockReset());
  artifacts.listForProject.mockReset().mockResolvedValue([]);
  api.getClarificationQuestions.mockResolvedValue([]);
  api.listVersions.mockResolvedValue(onlyV1);
});
afterEach(cleanup);

const panel = (canWrite = true) => render(<SrsVersionsPanel projectId="p-1" sourceId="v1" canWrite={canWrite} />);

describe('SrsVersionsPanel', () => {
  test('lists the versions newest first, marks the active baseline, and does not call a merely uploaded version the baseline', async () => {
    api.listVersions.mockResolvedValue(withV2);
    panel();

    const list = await screen.findByRole('list', { name: 'Versions, newest first' });
    const items = within(list).getAllByRole('listitem');
    expect(items).toHaveLength(2);
    expect(within(items[0]).getByText('Version 2')).toBeTruthy();
    expect(within(items[0]).getByText('Not compared yet')).toBeTruthy();
    expect(within(items[0]).queryByText('Active baseline')).toBeNull();
    expect(within(items[0]).queryByText('Latest compared')).toBeNull();
    expect(within(items[0]).getByText(/by You/)).toBeTruthy();
    expect(within(items[1]).getByText('Active baseline')).toBeTruthy();
    expect(within(items[1]).getByText('Baseline')).toBeTruthy();
    expect(await within(items[1]).findByText(/by Dana Lee/)).toBeTruthy();
    expect(screen.getByText('2 versions · version 1 is the active baseline')).toBeTruthy();
    // A version waits, so no further upload is offered - only the reason.
    expect(screen.getByText(/Version 2 has not been compared yet\. Withdraw it/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Upload as version/ })).toBeNull();
  });

  test('uploading a new version adds it and says plainly that version 1 stays the active baseline', async () => {
    api.uploadVersion.mockResolvedValue(withV2);
    panel();

    const button = await screen.findByRole('button', { name: 'Upload as version 2' });
    expect((button as HTMLButtonElement).disabled).toBe(true);
    const input = document.querySelector('.srs-version-upload input[type=file]') as HTMLInputElement;
    const file = new File(['%PDF'], 'SRS Nurse Route v2 (fixture).pdf', { type: 'application/pdf' });
    fireEvent.change(input, { target: { files: [file] } });
    fireEvent.click(button);

    await screen.findByText(/Version 2 uploaded\. It is stored and has not been compared yet; version 1 stays the active baseline/);
    expect(api.uploadVersion).toHaveBeenCalledWith('v1', file, 't');
    expect(screen.getAllByRole('listitem')).toHaveLength(2);
  });

  test('a refused duplicate shows the server\'s reason and keeps the history as it was', async () => {
    api.uploadVersion.mockRejectedValue(
      new ApiError(409, JSON.stringify({ code: 'conflict', detail: 'This file is identical to version 1 of the document. Nothing was uploaded.' })),
    );
    panel();

    const input = (await screen.findByRole('button', { name: 'Upload as version 2' })).closest('.srs-version-upload')!.querySelector('input')!;
    fireEvent.change(input, { target: { files: [new File(['%PDF'], 'copy.pdf')] } });
    fireEvent.click(screen.getByRole('button', { name: 'Upload as version 2' }));

    expect((await screen.findByRole('alert')).textContent).toContain('identical to version 1');
    expect(screen.getAllByRole('listitem')).toHaveLength(1);
  });

  test('a wrong file type is refused before anything is sent', async () => {
    panel();
    const input = (await screen.findByRole('button', { name: 'Upload as version 2' })).closest('.srs-version-upload')!.querySelector('input')!;
    fireEvent.change(input, { target: { files: [new File(['x'], 'srs.exe')] } });

    expect(screen.getByText(/Choose a PDF \(\.pdf\), Word \(\.docx\) or plain text/)).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Upload as version 2' }) as HTMLButtonElement).disabled).toBe(true);
    expect(api.uploadVersion).not.toHaveBeenCalled();
  });

  test('withdrawing asks first, sends the reason, and keeps the version in the history', async () => {
    api.listVersions.mockResolvedValue(withV2);
    api.withdrawVersion.mockResolvedValue({
      ...withV2,
      pendingVersionId: null,
      versions: [withV2.versions[0], { ...withV2.versions[1], status: 4, statusNote: 'Wrong draft' }],
    });
    panel();

    fireEvent.click(await screen.findByRole('button', { name: 'Withdraw' }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getByRole('textbox'), { target: { value: 'Wrong draft' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Withdraw version' }));

    await screen.findByText(/Version 2 was withdrawn\. It is kept in the history/);
    expect(api.withdrawVersion).toHaveBeenCalledWith('v2', 'Wrong draft', 't');
    expect(screen.getByText('Withdrawn')).toBeTruthy();
    expect(screen.getByText('Reason: Wrong draft')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Upload as version 3' })).toBeTruthy();
  });

  test('a reader without write access sees the history but no upload or withdraw', async () => {
    api.listVersions.mockResolvedValue(withV2);
    panel(false);

    await screen.findByText('Version 2');
    expect(screen.queryByRole('button', { name: 'Withdraw' })).toBeNull();
    expect(screen.queryByText('Upload a new version')).toBeNull();
    expect(screen.getAllByRole('button', { name: /View/ })).toHaveLength(2);
  });

  test('a load failure is shown, not an empty history', async () => {
    api.listVersions.mockRejectedValue(new ApiError(403, ''));
    panel();

    expect((await screen.findByRole('alert')).textContent).toContain('You do not have permission');
    expect(screen.queryByRole('list')).toBeNull();
  });
});

const open = { decisionRequired: true, allowedDecisions: [0, 1, 2], outcome: 'open', decisions: [] as SrsChangeDecision[] };
const notRequired = { decisionRequired: false, allowedDecisions: [], outcome: 'notRequired', decisions: [] as SrsChangeDecision[] };
const reviewOf = (over: Partial<SrsReviewSummary> = {}): SrsReviewSummary =>
  ({ required: 4, decided: 0, open: 4, awaitingApproval: 0, superseded: 0, accepted: 0, rejected: 0, complete: false, ...over });

describe('SRS comparison (phase 2)', () => {
  const comparison = {
    versionId: 'v2', versionNumber: 2, documentId: 'v1', status: 2, comparedAt: '2026-12-02T12:00:00Z',
    summary: { new: 1, modified: 1, unchanged: 1, removed: 1, uncertain: 1, idChanged: 0, reworded: 0 },
    extraction: { functional: 4, nonFunctional: 0, acceptanceCriteria: 0, statedIdsInDocument: 4, missingIds: [], notStated: 0, ignoredSuggestions: 2, repeated: 0 },
    review: reviewOf(),
    changes: [
      { id: 'c1', kind: 4, itemKind: 0, latestOriginalId: 'GUI-VS-16', latestText: 'Toast and Undo.', matchBasis: 'wording', confidence: 0.56, idChanged: false, reworded: false, explanation: 'Partly matches FR-021 (56%). A person decides.', candidates: [{ artifactId: 'a21', code: 'FR-021', originalId: 'GUI-VS-14', similarity: 0.56 }], reviewStatus: 0, ...open },
      { id: 'c2', kind: 1, itemKind: 0, latestOriginalId: 'GUI-PG-01', previousOriginalId: 'GUI-PG-01', existingCode: 'FR-041', previousText: 'At most 15 rows a page.', latestText: 'At most 25 rows a page.', matchBasis: 'id', confidence: 0.8, idChanged: false, reworded: false, explanation: 'Same ID (GUI-PG-01) as FR-041, changed: numbers 15 → 25.', candidates: [], reviewStatus: 0, ...open },
      { id: 'c3', kind: 2, itemKind: 0, latestOriginalId: 'RO-01', latestText: 'Propose the shortest order.', matchBasis: 'none', idChanged: false, reworded: false, explanation: 'No existing requirement has the ID RO-01.', candidates: [], reviewStatus: 0, ...open },
      { id: 'c4', kind: 3, previousOriginalId: 'GUI-RP-09', existingCode: 'FR-039', previousText: 'Saved schedules mode.', matchBasis: 'none', idChanged: false, reworded: false, explanation: 'FR-039 (GUI-RP-09) was in the earlier version.', candidates: [], reviewStatus: 0, ...open },
      { id: 'c5', kind: 0, itemKind: 0, latestOriginalId: 'GUI-SH-01', previousOriginalId: 'GUI-SH-01', existingCode: 'FR-001', previousText: 'Same.', latestText: 'Same.', matchBasis: 'id', confidence: 1, idChanged: false, reworded: false, explanation: 'Same ID and wording.', candidates: [], reviewStatus: 4, ...notRequired },
    ],
  };

  test('comparing a version shows the changes waiting for a decision and says nothing has changed yet', async () => {
    api.listVersions.mockResolvedValueOnce(withV2).mockResolvedValue({ ...withV2, pendingVersionId: null, versions: [withV2.versions[0], { ...withV2.versions[1], status: 2 }] });
    (api as unknown as { processVersion: ReturnType<typeof vi.fn> }).processVersion = vi.fn().mockResolvedValue(comparison);
    panel();

    fireEvent.click(await screen.findByRole('button', { name: 'Compare with the project' }));

    await screen.findByText(/Version 2 was compared with the project's requirements\. Nothing has changed yet/);
    expect(screen.getByText(/Nothing changes in the project until a change is decided/)).toBeTruthy();
    // "To decide" by default while anything waits: here everything except the Unchanged item.
    const list = screen.getByRole('list', { name: 'Changes' });
    expect(within(list).getAllByRole('listitem')).toHaveLength(4);
    expect(within(list).queryByText('GUI-SH-01')).toBeNull();
    expect(within(list).getByText('At most 15 rows a page.')).toBeTruthy();
    expect(within(list).getByText('At most 25 rows a page.')).toBeTruthy();
    expect(within(list).getByText(/Possible matches: FR-021 \(GUI-VS-14\) 56%/)).toBeTruthy();
    expect(screen.getByText(/2 AI suggestions were left out/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: /approve/i })).toBeNull(); // nothing here approves a requirement

    fireEvent.click(screen.getByRole('button', { name: /^Unchanged/ }));
    expect(within(screen.getByRole('list', { name: 'Changes' })).getAllByRole('listitem')).toHaveLength(1);
    fireEvent.click(screen.getByRole('button', { name: /^Removed/ }));
    expect(within(screen.getByRole('list', { name: 'Changes' })).getByText('GUI-RP-09')).toBeTruthy();
  });

  test('a comparison that could not start shows why and changes nothing', async () => {
    api.listVersions.mockResolvedValue(withV2);
    (api as unknown as { processVersion: ReturnType<typeof vi.fn> }).processVersion = vi.fn().mockRejectedValue(
      new ApiError(409, JSON.stringify({ code: 'conflict', detail: 'This version was withdrawn, or another request started comparing it, at the same moment.' })),
    );
    panel();

    fireEvent.click(await screen.findByRole('button', { name: 'Compare with the project' }));

    expect((await screen.findByRole('alert')).textContent).toContain('another request started comparing it');
    expect(screen.queryByRole('list', { name: 'Changes' })).toBeNull();
  });

  test('a compared version offers Show comparison, read without running anything', async () => {
    api.listVersions.mockResolvedValue({ ...withV2, pendingVersionId: null, versions: [withV2.versions[0], { ...withV2.versions[1], status: 2 }] });
    (api as unknown as { getComparison: ReturnType<typeof vi.fn> }).getComparison = vi.fn().mockResolvedValue(comparison);
    panel(false); // a reader: can see the comparison, cannot start one

    expect(screen.queryByRole('button', { name: 'Compare with the project' })).toBeNull();
    fireEvent.click(await screen.findByRole('button', { name: 'Show comparison' }));
    expect(await screen.findByText('What changed in version 2')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Hide comparison' }));
    expect(screen.queryByText('What changed in version 2')).toBeNull();
  });
});

describe('RequirementWorkspace with a later version', () => {
  const v1Source = {
    id: 'v1', projectId: 'p-1', sourceType: 2, rawText: 'V1 text', originalFileName: 'SRS.pdf', createdAt: '2026-11-24T10:18:27Z',
    documentId: 'v1', versionNumber: 1, versionStatus: null,
  } as unknown as RequirementSource;
  const v2Source = {
    id: 'v2', projectId: 'p-1', sourceType: 2, rawText: 'V2 text', originalFileName: 'SRS v2.pdf', createdAt: '2026-12-02T10:00:00Z',
    documentId: 'v1', versionNumber: 2, versionStatus: 0,
  } as unknown as RequirementSource;

  test('never offers V2 as a source tab or loads its data, and shows it in the version history instead', async () => {
    // Newest first, as the API lists them: without the filter V2 would be selected by default.
    api.listForProject.mockResolvedValue([v2Source, v1Source]);
    api.listVersions.mockResolvedValue(withV2);
    render(
      <MemoryRouter>
        <RequirementWorkspace projectId="p-1" view="analysis" />
      </MemoryRouter>,
    );

    const tabs = await screen.findByRole('tablist', { name: 'Requirement sources' });
    expect(within(tabs).getAllByRole('tab')).toHaveLength(1);
    expect(within(tabs).getByRole('tab').textContent).toContain('SRS.pdf');
    await waitFor(() => expect(api.listVersions).toHaveBeenCalledWith('v1', 't'));
    expect(api.getClarificationQuestions).not.toHaveBeenCalledWith('v2', expect.anything());
    expect(api.extractionStatus).not.toHaveBeenCalledWith('v2', expect.anything());
    expect(await screen.findByText('SRS document & versions')).toBeTruthy();
  });
});

describe('SRS change review (phase 3)', () => {
  const change = (over: Partial<SrsChange>): SrsChange => ({
    id: 'c', kind: 2, itemKind: 0, matchBasis: 'none', confidence: null, idChanged: false, reworded: false, explanation: 'x', candidates: [],
    reviewStatus: 0, decisionRequired: true, allowedDecisions: [0, 1, 2], outcome: 'open', decisions: [], ...over,
  });
  const newItem = change({ id: 'c3', latestOriginalId: 'RO-01', latestText: 'Propose the shortest order.', explanation: 'No existing requirement has the ID RO-01.' });
  const uncertain = change({
    id: 'c1', kind: 4, latestOriginalId: 'GUI-VS-16', latestText: 'Toast and Undo.', matchBasis: 'wording', confidence: 0.56,
    candidates: [{ artifactId: 'a21', code: 'FR-021', originalId: 'GUI-VS-14', similarity: 0.56 }],
  });
  const compared = (changes: SrsChange[], review: Partial<SrsReviewSummary> = {}): SrsComparison => ({
    versionId: 'v2', versionNumber: 2, documentId: 'v1', status: 2, comparedAt: '2026-12-02T12:00:00Z',
    summary: { new: 1, modified: 0, unchanged: 0, removed: 0, uncertain: 1, idChanged: 0, reworded: 0 },
    extraction: { functional: 2, nonFunctional: 0, acceptanceCriteria: 0, statedIdsInDocument: 2, missingIds: [], notStated: 0, ignoredSuggestions: 0, repeated: 0 },
    changes, review: reviewOf({ required: changes.length, open: changes.length, ...review }),
  });
  const processed: SrsDocumentVersions = {
    ...withV2,
    pendingVersionId: null,
    latestComparedVersionId: 'v2',
    latestComparedVersionNumber: 2,
    versions: [
      { ...withV2.versions[0], isLatestCompared: false, isActiveBaseline: true },
      { ...withV2.versions[1], status: 2, isLatestCompared: true, isActiveBaseline: false, review: reviewOf({ required: 2, open: 2 }) },
    ],
  };
  const mocked = api as unknown as { getComparison: ReturnType<typeof vi.fn>; decideChange: ReturnType<typeof vi.fn> };

  const openComparison = async (comparison: SrsComparison) => {
    api.listVersions.mockResolvedValue(processed);
    mocked.getComparison = vi.fn().mockResolvedValue(comparison);
    mocked.decideChange = vi.fn();
    panel();
    fireEvent.click(await screen.findByRole('button', { name: 'Show comparison' }));
    return screen.findByRole('list', { name: 'Changes' });
  };

  test('the version list keeps the active baseline and the latest compared version apart, with the review progress', async () => {
    api.listVersions.mockResolvedValue(processed);
    panel();

    const items = within(await screen.findByRole('list', { name: 'Versions, newest first' })).getAllByRole('listitem');
    expect(within(items[0]).getByText('Latest compared')).toBeTruthy();
    expect(within(items[0]).queryByText('Active baseline')).toBeNull();
    expect(within(items[0]).getByText('Review: 0 of 2 changes decided.')).toBeTruthy();
    expect(within(items[1]).getByText('Active baseline')).toBeTruthy();
    expect(screen.getByText('2 versions · version 1 is the active baseline · version 2 compared, review in progress')).toBeTruthy();
  });

  test('accepting a new requirement says what it does first, sends one request id, and shows the result and who decided', async () => {
    const list = await openComparison(compared([newItem, uncertain]));
    const decided: SrsComparison = compared(
      [{ ...newItem, reviewStatus: 1, outcome: 'awaitingApproval', allowedDecisions: [], resultArtifactCode: 'FR-046', resultVersion: 1, resultStatus: 1,
        decisions: [{ id: 'd1', changeId: 'c3', versionNumber: 2, decision: 0, resolution: 0, fromStatus: 0, toStatus: 1, reviewerUserId: 'ba-2', reviewerRole: 'BusinessAnalyst', decidedAt: '2026-12-02T13:00:00Z', comment: 'Agreed with the client.' }] },
       uncertain],
      { decided: 1, open: 1, awaitingApproval: 1 });
    mocked.decideChange.mockResolvedValue({ replayed: false, decision: decided.changes[0].decisions[0], comparison: decided });

    const row = within(list).getByText('RO-01').closest('li')!;
    fireEvent.click(within(row as HTMLElement).getByRole('button', { name: 'Accept as new draft' }));
    expect(within(row as HTMLElement).getByText(/Adds it as a Draft requirement authored by you\. .*you cannot approve it yourself/)).toBeTruthy();
    fireEvent.change(within(row as HTMLElement).getByLabelText('Comment (optional)'), { target: { value: 'Agreed with the client.' } });
    fireEvent.click(within(row as HTMLElement).getByRole('button', { name: /Confirm: Accept as new draft/ }));

    await screen.findByText('Accepted · awaiting reviewer approval');
    expect(mocked.decideChange).toHaveBeenCalledTimes(1);
    const [versionId, changeId, body, token] = mocked.decideChange.mock.calls[0];
    expect([versionId, changeId, token]).toEqual(['v2', 'c3', 't']);
    expect(body).toMatchObject({ decision: 0, comment: 'Agreed with the client.', resolution: 0, candidateArtifactId: null });
    expect(body.requestId).toMatch(/^[0-9a-f-]{36}$/);
    expect(screen.getByText(/Created FR-046 · now Draft/)).toBeTruthy();
    expect(screen.getByText(/by You \(Business Analyst\)/)).toBeTruthy();
    expect(screen.getByText(/“Agreed with the client\.”/)).toBeTruthy();
  });

  test('rejecting and requesting a modification need a comment before they can be confirmed', async () => {
    const list = await openComparison(compared([newItem]));
    const row = within(list).getByText('RO-01').closest('li') as HTMLElement;

    fireEvent.click(within(row).getByRole('button', { name: 'Reject' }));
    const confirm = within(row).getByRole('button', { name: /Confirm: Reject/ }) as HTMLButtonElement;
    expect(confirm.disabled).toBe(true);
    fireEvent.change(within(row).getByLabelText('Reason (required)'), { target: { value: '   ' } });
    expect(confirm.disabled).toBe(true);
    fireEvent.click(within(row).getByRole('button', { name: 'Cancel' }));

    fireEvent.click(within(row).getByRole('button', { name: 'Request modification' }));
    expect(within(row).getByLabelText('What needs to change (required)')).toBeTruthy();
    expect(mocked.decideChange).not.toHaveBeenCalled();
  });

  test('an uncertain match is never accepted without choosing a candidate or "new", and sends the choice', async () => {
    const list = await openComparison(compared([uncertain]));
    mocked.decideChange.mockResolvedValue({ replayed: false, decision: {}, comparison: compared([{ ...uncertain, reviewStatus: 1, outcome: 'awaitingApproval', allowedDecisions: [] }]) });
    const row = within(list).getByText('GUI-VS-16').closest('li') as HTMLElement;

    fireEvent.click(within(row).getByRole('button', { name: 'Accept…' }));
    const confirm = within(row).getByRole('button', { name: /Confirm: Accept/ }) as HTMLButtonElement;
    expect(confirm.disabled).toBe(true);
    fireEvent.click(within(row).getByRole('radio', { name: /FR-021 \(GUI-VS-14\)/ }));
    fireEvent.click(confirm);

    await waitFor(() => expect(mocked.decideChange).toHaveBeenCalled());
    expect(mocked.decideChange.mock.calls[0][2]).toMatchObject({ decision: 0, resolution: 1, candidateArtifactId: 'a21' });
  });

  test('a refused decision shows the reason, changes nothing, and a retry repeats the same request id', async () => {
    const list = await openComparison(compared([newItem]));
    mocked.decideChange.mockRejectedValue(
      new ApiError(409, JSON.stringify({ code: 'conflict', detail: 'This change was decided, or the requirement it affects was edited, at the same moment.' })),
    );
    const row = within(list).getByText('RO-01').closest('li') as HTMLElement;

    fireEvent.click(within(row).getByRole('button', { name: 'Accept as new draft' }));
    fireEvent.click(within(row).getByRole('button', { name: /Confirm/ }));
    expect((await within(row).findByRole('alert')).textContent).toContain('at the same moment');
    fireEvent.click(within(row).getByRole('button', { name: /Confirm/ }));

    await waitFor(() => expect(mocked.decideChange).toHaveBeenCalledTimes(2));
    expect(mocked.decideChange.mock.calls[1][2].requestId).toBe(mocked.decideChange.mock.calls[0][2].requestId);
    expect(within(row).getByText('Needs a decision')).toBeTruthy();
  });

  test('a reviewer cannot decide changes, can decide a retirement someone else proposed, and the proposer cannot', async () => {
    const proposedBy = (userId: string) => change({
      id: 'c4', kind: 3, previousOriginalId: 'GUI-RP-09', existingCode: 'FR-039', previousText: 'Saved schedules mode.', reviewStatus: 6,
      outcome: 'awaitingApproval', allowedDecisions: [3, 4],
      decisions: [{ id: 'd', changeId: 'c4', versionNumber: 2, decision: 0, resolution: 0, fromStatus: 0, toStatus: 6, reviewerUserId: userId, reviewerRole: 'BusinessAnalyst', decidedAt: '2026-12-02T13:00:00Z' }],
    });
    auth.roles = ['Reviewer'];
    let list = await openComparison(compared([newItem, proposedBy('ba-1')]));
    expect(within(list).queryByRole('button', { name: 'Accept as new draft' })).toBeNull();
    expect(within(list).getByText('A Business Analyst or Administrator decides SRS changes.')).toBeTruthy();
    expect(within(list).getByRole('button', { name: 'Approve retirement' })).toBeTruthy();
    expect(within(list).getByRole('button', { name: 'Reject retirement' })).toBeTruthy();
    cleanup();

    auth.roles = ['BusinessAnalyst', 'Reviewer'];
    list = await openComparison(compared([proposedBy('ba-2')])); // ba-2 is the signed-in user
    expect(within(list).queryByRole('button', { name: 'Approve retirement' })).toBeNull();
    expect(within(list).getByText('You proposed this retirement; someone else must decide it.')).toBeTruthy();
  });
});

describe('SRS impact and incremental generation (phase 4)', () => {
  const comparisonOf = (): SrsComparison => ({
    versionId: 'v2', versionNumber: 2, documentId: 'v1', status: 2, comparedAt: '2026-12-02T12:00:00Z',
    summary: { new: 1, modified: 1, unchanged: 0, removed: 0, uncertain: 0, idChanged: 0, reworded: 0 },
    extraction: { functional: 2, nonFunctional: 0, acceptanceCriteria: 0, statedIdsInDocument: 2, missingIds: [], notStated: 0, ignoredSuggestions: 0, repeated: 0 },
    changes: [], review: reviewOf({ required: 0, complete: true }),
  });
  const compared: SrsDocumentVersions = {
    ...withV2,
    pendingVersionId: null,
    latestComparedVersionId: 'v2',
    latestComparedVersionNumber: 2,
    versions: [
      { ...withV2.versions[0], isLatestCompared: false, isActiveBaseline: true },
      { ...withV2.versions[1], status: 2, isLatestCompared: true, isActiveBaseline: false, review: reviewOf({ required: 2, decided: 1, open: 1, awaitingApproval: 1 }) },
    ],
  };
  const impact: SrsVersionImpact = {
    versionId: 'v2', versionNumber: 2, documentId: 'v1', maxHops: 6,
    summary: { new: 1, modified: 1, removed: 0, retired: 0, unchanged: 0, uncertain: 0, affectedArtifacts: 2, direct: 1, indirect: 1, approvedOrLater: 2, unaffectedDownstream: 0, traceLinks: 2, openNotices: 0 },
    byGroup: [{ group: 'User stories', direct: 1, indirect: 0, approvedOrLater: 1 }, { group: 'Acceptance criteria', direct: 0, indirect: 1, approvedOrLater: 1 }],
    requirements: [{
      changeId: 'c1', category: 'modified', changeKind: 1, outcome: 'approved', effective: true, label: 'GUI-PG-01', code: 'FR-012', title: 'Plan a day',
      explanation: 'GUI-PG-01 (FR-012) is modified in version 2; 2 downstream artifacts trace to it and may need review.', downstreamCount: 2,
      affected: [
        { id: 'a1', code: 'US-004', title: 'Story', artifactType: 'UserStory', group: 'User stories', status: 'Approved', direct: true, hops: 1, relationshipType: 'DerivedFrom', path: 'US-004 derived from FR-012', reason: 'US-004 derived from FR-012, which is modified in version 2.', approvedOrLater: true, openNotice: true },
        { id: 'a2', code: 'AC-010', title: 'Criterion', artifactType: 'AcceptanceCriterion', group: 'Acceptance criteria', status: 'Approved', direct: false, hops: 2, relationshipType: 'DerivedFrom', path: 'AC-010 derived from US-004 derived from FR-012', reason: 'AC-010 derived from US-004, which traces to FR-012 (modified in version 2) - 2 links away.', approvedOrLater: true, openNotice: false },
      ],
    }],
  };
  const step = (key: string, kind: 'UserStories' | 'AcceptanceCriteria' | 'TestCases', description: string, dependsOnEarlierStep = false) => ({
    key, token: `t-${key}`, kind, action: 'create', requirementArtifactId: 'fr71', requirementCode: 'FR-071', requirementCategory: 'new' as const,
    targetIds: [], targetCodes: [], description, reason: 'FR-071 is new in version 2 and has none.', dependsOnEarlierStep, aiCalls: 1,
  });
  const plan = (steps = [step('s', 'UserStories', 'Generate user stories for FR-071'), step('c', 'AcceptanceCriteria', 'Generate acceptance criteria for the stories created for FR-071', true), step('t', 'TestCases', 'Generate test cases for FR-071')]): SrsIncrementalPlan => ({
    versionId: 'v2', versionNumber: 2, steps, notForGeneration: 1, resultStatus: 'AI Generated (awaiting review)',
    eligible: [{ changeId: 'c2', artifactId: 'fr71', code: 'FR-071', label: 'RO-01', artifactType: 'FunctionalRequirement', category: 'new', approvedVersion: 1 }],
    excluded: [{ changeId: 'c3', label: 'RO-02', code: 'FR-072', category: 'new', outcome: 'awaitingApproval', reason: 'Waiting for a reviewer to approve the draft FR-072. Generation waits for that approval.' }],
    leftUnchanged: [], notes: ['Nothing is approved automatically.'],
  });
  const mocked = api as unknown as Record<string, ReturnType<typeof vi.fn>>;

  const open = async () => {
    api.listVersions.mockResolvedValue(compared);
    mocked.getComparison = vi.fn().mockResolvedValue(comparisonOf());
    mocked.getVersionImpact = vi.fn().mockResolvedValue(impact);
    mocked.previewIncrementalGeneration = vi.fn().mockResolvedValue(plan());
    mocked.runIncrementalGenerationStep = vi.fn();
    panel();
    fireEvent.click(await screen.findByRole('button', { name: 'Show comparison' }));
    return screen.findByRole('region', { name: 'Impact and incremental generation for version 2' });
  };

  test('a version uploaded during review cannot be compared, and says which decisions come first and for whom', async () => {
    api.listVersions.mockResolvedValue({
      ...compared,
      pendingVersionId: 'v3',
      versions: [...compared.versions, v({ sourceId: 'v3', versionNumber: 3, fileName: 'SRS v3 (fixture).pdf', status: 0, isLatestCompared: false, isActiveBaseline: false })],
      comparisonBlockers: [
        { versionId: 'v2', versionNumber: 2, changeId: 'b1', kind: 2, label: 'RO-02', outcome: 'open', waitingFor: 'Business Analyst', action: 'Accept, reject or request a modification of the new requirement RO-02.' },
        { versionId: 'v2', versionNumber: 2, changeId: 'b2', kind: 2, label: 'RO-01', outcome: 'awaitingApproval', waitingFor: 'Reviewer', resultCode: 'FR-071', resultVersion: 1, action: 'Approve or reject the draft FR-071 created for RO-01.' },
      ],
    });
    panel();

    const v3 = within(await screen.findByRole('list', { name: 'Versions, newest first' })).getAllByRole('listitem')[0];
    expect((within(v3).getByRole('button', { name: 'Compare with the project' }) as HTMLButtonElement).disabled).toBe(true);
    expect(within(v3).getByRole('note').textContent).toContain(
      'Version 3 can be compared once the review of version 2 is finished: 1 decision for a Business Analyst and 1 approval for a Reviewer still open. Open review items are never closed automatically.',
    );
    expect(within(v3).getByText('Approve or reject the draft FR-071 created for RO-01.')).toBeTruthy();
  });

  test('the impact tab shows direct and indirect work with the path and reason, read-only', async () => {
    const region = await open();
    expect(await within(region).findByText(/2 downstream artifacts trace to the requirements changed in version 2 \(1 directly, 1 indirectly\)/)).toBeTruthy();
    fireEvent.click(within(region).getByText('2 affected · 1 direct, 1 indirect'));
    expect(within(region).getByText('AC-010 derived from US-004 derived from FR-012')).toBeTruthy();
    expect(within(region).getByText('Indirect · 2 links')).toBeTruthy();
    expect(within(region).getByText('Flagged')).toBeTruthy();
    expect(mocked.runIncrementalGenerationStep).not.toHaveBeenCalled();
  });

  test('generation previews first, runs nothing until confirmed, then runs the confirmed steps in order', async () => {
    const region = await open();
    fireEvent.click(within(region).getByRole('tab', { name: 'Incremental generation' }));
    fireEvent.click(within(region).getByRole('button', { name: 'Preview what would be generated' }));
    expect(await within(region).findByText('Generate user stories for FR-071')).toBeTruthy();
    expect(within(region).getByText('Waiting for a reviewer to approve the draft FR-072. Generation waits for that approval.')).toBeTruthy();

    // Unticking the stories also unticks the criteria for them.
    fireEvent.click(within(region).getByRole('checkbox', { name: /Generate user stories for FR-071/ }));
    expect((within(region).getByRole('checkbox', { name: /acceptance criteria for the stories created/ }) as HTMLInputElement).checked).toBe(false);
    fireEvent.click(within(region).getByRole('checkbox', { name: /Generate user stories for FR-071/ }));
    fireEvent.click(within(region).getByRole('checkbox', { name: /acceptance criteria for the stories created/ }));

    fireEvent.click(within(region).getByRole('button', { name: 'Generate selected (3)' }));
    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toContain('nothing is approved automatically and no existing artifact is changed');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    expect(mocked.runIncrementalGenerationStep).not.toHaveBeenCalled();

    const after = plan([]);
    mocked.runIncrementalGenerationStep
      .mockResolvedValueOnce({ stepKey: 's', outcome: 'created', createdCodes: ['US-031'], skippedDuplicates: 0, message: '', plan: plan() })
      .mockResolvedValueOnce({ stepKey: 'c', outcome: 'created', createdCodes: ['AC-090'], skippedDuplicates: 0, message: '', plan: plan() })
      .mockResolvedValueOnce({ stepKey: 't', outcome: 'alreadyDone', createdCodes: [], skippedDuplicates: 0, message: 'Nothing to do: this step is already complete. Nothing was generated again.', plan: after });
    fireEvent.click(within(region).getByRole('button', { name: 'Generate selected (3)' }));
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Generate' }));

    expect(await within(region).findByText(/Generation finished\. Everything created is AI Generated and waits for review; nothing was approved\./)).toBeTruthy();
    const sent = mocked.runIncrementalGenerationStep.mock.calls.map((c) => c[1]);
    expect(sent.map(({ stepKey, stepToken }) => ({ stepKey, stepToken }))).toEqual([
      { stepKey: 's', stepToken: 't-s' }, { stepKey: 'c', stepToken: 't-c' }, { stepKey: 't', stepToken: 't-t' },
    ]);
    expect(new Set(sent.map((b) => b.requestId)).size).toBe(3); // one request id per step
    expect(within(region).getByText(/Created US-031/)).toBeTruthy();
    expect(within(region).getByText(/already complete/)).toBeTruthy();
    expect(within(region).getByText('Nothing to generate: every eligible requirement already has its downstream work.', { exact: false })).toBeTruthy();
  });

  test('a failed step stops the run and says what was kept and how to retry', async () => {
    const region = await open();
    fireEvent.click(within(region).getByRole('tab', { name: 'Incremental generation' }));
    fireEvent.click(within(region).getByRole('button', { name: 'Preview what would be generated' }));
    await within(region).findByText('Generate user stories for FR-071');
    mocked.runIncrementalGenerationStep
      .mockResolvedValueOnce({ stepKey: 's', outcome: 'created', createdCodes: ['US-031'], skippedDuplicates: 0, message: '', plan: plan() })
      .mockRejectedValueOnce(new ApiError(503, JSON.stringify({ code: 'ai_unavailable', detail: 'The AI service could not be reached. Try again shortly.' })));
    fireEvent.click(within(region).getByRole('button', { name: 'Generate selected (3)' }));
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Generate' }));

    const alert = await within(region).findByRole('alert');
    expect(alert.textContent).toContain('A step failed and the remaining steps were not run. What was created is kept and is never generated again');
    expect(alert.textContent).toContain('The AI service could not be reached.');
    expect(mocked.runIncrementalGenerationStep).toHaveBeenCalledTimes(2);
  });

  test('a reviewer sees the preview but cannot run generation', async () => {
    auth.roles = ['Reviewer'];
    const region = await open();
    fireEvent.click(within(region).getByRole('tab', { name: 'Incremental generation' }));
    fireEvent.click(within(region).getByRole('button', { name: 'Preview what would be generated' }));
    await within(region).findByText('Generate user stories for FR-071');
    expect(within(region).queryByRole('button', { name: /Generate selected/ })).toBeNull();
    expect(within(region).getByText('Only a Business Analyst or Administrator can run generation.')).toBeTruthy();
  });
});
