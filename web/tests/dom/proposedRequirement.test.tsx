// Count investigation 2026-12 (Phase 2): an item the SRS proposes (not built) shows the SRS wording, section and
// "Today", is labelled as proposed in the SRS, and never carries the AI-generated marking.
import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, test, vi } from 'vitest';
import type { ArtifactSummary } from '../../src/api/types';

vi.mock('../../src/api/artifacts', () => ({ artifactsApi: { acceptSuggestion: vi.fn(), rejectSuggestion: vi.fn(), update: vi.fn() } }));

import { SuggestedRequirementCard } from '../../src/components/SuggestedRequirementCard';
import { AI_GENERATED_LABEL, PROPOSED_LABEL } from '../../src/lib/suggestions';

const suggestion = (data: Record<string, unknown>): ArtifactSummary =>
  ({
    id: 'sug-18', projectId: 'p-1', artifactType: 12, code: 'SUG-018', title: 'Real accounts and session expiry', priority: null, status: 0, origin: 0,
    requirementSourceId: 'src-1', data, currentVersion: 2, createdAt: '2026-12-08T00:00:00Z', updatedAt: '2026-12-08T00:00:00Z', createdByUserId: 'someone',
  }) as unknown as ArtifactSummary;

const proposed = {
  requirementType: 'NonFunctional', category: 'Security', description: 'Real accounts, secret credentials, reset and session expiry',
  reason: 'The SRS lists this as proposed and not built (10. Limitations and production requirements).', gapType: 'proposed_in_source',
  provenance: 'srs_proposed', relatedSourceIds: [], businessObjectiveCodes: [], overlaps: [], evidence: [],
  originalText: 'Real accounts, secret credentials, reset and session expiry', sourceSection: '10. Limitations and production requirements',
  currentState: 'PINs are derived from the ID and listed on the preview page',
  movedFrom: { code: 'NFR-019', artifactType: 'NonFunctionalRequirement', version: 1 },
};

afterEach(cleanup);

describe('a proposed item from the SRS', () => {
  test('shows the SRS wording, section, today and history, labelled proposed - not AI-generated', () => {
    render(<SuggestedRequirementCard suggestion={suggestion(proposed)} canDecide={false} token="t" onChanged={() => {}} />);

    expect(screen.getByText(PROPOSED_LABEL)).toBeTruthy();
    expect(screen.queryByText(AI_GENERATED_LABEL, { exact: false })).toBeNull();
    expect(screen.getAllByText('Real accounts, secret credentials, reset and session expiry').length).toBeGreaterThan(0);
    expect(screen.getByText('10. Limitations and production requirements')).toBeTruthy();
    expect(screen.getByText('PINs are derived from the ID and listed on the preview page')).toBeTruthy();
    expect(screen.getByText('NFR-019 (v1), moved by a data correction')).toBeTruthy();
    expect(screen.getByText(/lists this as proposed and not built\. It is not one of the SRS/)).toBeTruthy();
    expect(screen.queryByText('Missing capability')).toBeNull();
  });

  test('an AI suggestion still carries the AI-generated marking and its gap', () => {
    render(
      <SuggestedRequirementCard
        suggestion={suggestion({ ...proposed, gapType: 'missing_capability', provenance: null, originalText: null, sourceSection: null, currentState: null, movedFrom: null })}
        canDecide={false}
        token="t"
        onChanged={() => {}}
      />,
    );

    expect(screen.getByText(AI_GENERATED_LABEL, { exact: false })).toBeTruthy();
    expect(screen.queryByText(PROPOSED_LABEL)).toBeNull();
    expect(screen.getByText('Missing capability')).toBeTruthy();
  });
});
