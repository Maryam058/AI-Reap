// Triage Assessment acceptance criteria (2026-12-09): a requirement-level acceptance criterion the SRS writes as a
// Given / When / Then table row shows the three cells as written, the Related cell and the requirement IDs it verifies.
// A criterion stated in one sentence (no Given/When/Then) shows none of those rows. APIs are mocked.
import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, test, vi } from 'vitest';
import type { ArtifactSummary } from '../../src/api/types';

vi.mock('../../src/api/artifacts', () => ({ artifactsApi: new Proxy({}, { get: () => () => Promise.resolve(null) }) }));
vi.mock('../../src/auth/AuthContext', () => ({
  useAuth: () => ({ token: 't', userId: 'u', roles: ['Reviewer'], hasRole: (r: string) => r === 'Reviewer' }),
}));

import { ArtifactCard } from '../../src/components/ArtifactCard';

const criterion = (data: Record<string, unknown>): ArtifactSummary =>
  ({
    id: 'rac-50a', projectId: 'p-1', artifactType: 13, code: 'RAC-050', title: 'The six nerve-root checkboxes become visible', priority: null,
    status: 0, origin: 0, requirementSourceId: 'src-1', data, currentVersion: 1, createdAt: '2026-12-09T00:00:00Z',
    updatedAt: '2026-12-09T00:00:00Z', createdByUserId: 'someone',
  }) as unknown as ArtifactSummary;

const row = {
  description: 'The loss-of-muscle-power checkbox is checked\nThe tab renders\nThe six nerve-root checkboxes become visible',
  originalText: 'The loss-of-muscle-power checkbox is checked\nThe tab renders\nThe six nerve-root checkboxes become visible',
  originalId: 'AC-TA-050a',
  provenance: 'srs',
  sourceSection: '17.7 Per-Tab Field and Validation Criteria',
  given: 'The loss-of-muscle-power checkbox is checked',
  when: 'The tab renders',
  then: 'The six nerve-root checkboxes become visible',
  covers: 'BR-TA-017',
  coversSourceIds: ['BR-TA-017'],
  requirementOrigin: 'explicit',
  evidence: [],
  evidenceStatus: 'verified',
};

const show = (data: Record<string, unknown>) =>
  render(
    <ArtifactCard
      artifact={criterion(data)}
      canReview={false}
      canEdit={false}
      token="t"
      onApprove={async () => ({ ok: true }) as never}
      onReject={async () => ({ ok: true }) as never}
      onSaved={() => {}}
    />,
  );

afterEach(cleanup);

describe('a stated acceptance criterion from a Given / When / Then table', () => {
  test('shows Given, When and Then as written, with the section, Related cell and verified IDs', () => {
    show(row);

    expect(screen.getByText('Given')).toBeTruthy();
    expect(screen.getByText('The loss-of-muscle-power checkbox is checked')).toBeTruthy();
    expect(screen.getByText('When')).toBeTruthy();
    expect(screen.getByText('The tab renders')).toBeTruthy();
    // The title is the Then cell too, so read the Then row itself.
    const thenRow = screen.getByText('Then').closest('.detail-row') as HTMLElement;
    expect(thenRow.querySelector('.detail-value')!.textContent).toBe('The six nerve-root checkboxes become visible');
    expect(screen.getByText('17.7 Per-Tab Field and Validation Criteria')).toBeTruthy();
    expect(screen.getAllByText('BR-TA-017').length).toBe(2); // "Covers as written" and "Verifies"
    // Description equals the SRS wording, so it is not repeated as "Criterion".
    expect(screen.queryByText('Criterion')).toBeNull();
  });

  test('a criterion stated in one sentence shows no Given / When / Then rows', () => {
    show({ ...row, given: undefined, when: undefined, then: undefined, description: 'Opening the app shows the scheduler.', originalText: 'Opening the app shows the scheduler.' });

    expect(screen.queryByText('Given')).toBeNull();
    expect(screen.queryByText('When')).toBeNull();
    expect(screen.queryByText('Then')).toBeNull();
  });
});
