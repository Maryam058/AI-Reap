// SRS comparison view helpers (lib/srsComparison): filters, counts, labels and the extraction note. The classification
// is the server's (SrsRequirementComparer); these only shape what is shown.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { SrsChange, SrsComparison } from '../src/api/types.ts';
import { acceptEffect, changeActions, changeKindView, commentRequired, decisionLabel, extractionNote, filterChanges, filterCount, idLabel, itemKindLabel, matchLabel, outcomeView } from '../src/lib/srsComparison.ts';

test('a removed item (no staged kind) is named by its existing artifact code', () => {
  assert.equal(itemKindLabel({ itemKind: null, existingCode: 'FR-039' }), 'Functional requirement');
  assert.equal(itemKindLabel({ itemKind: null, existingCode: 'NFR-003' }), 'Non-functional requirement');
  assert.equal(itemKindLabel({ itemKind: null, existingCode: 'RAC-005' }), 'Acceptance criterion');
  assert.equal(itemKindLabel({ itemKind: 2, existingCode: 'FR-001' }), 'Acceptance criterion');
});

const change = (over: Partial<SrsChange>): SrsChange => ({
  id: Math.random().toString(36),
  kind: 0,
  matchBasis: 'id',
  confidence: 1,
  idChanged: false,
  reworded: false,
  explanation: '',
  candidates: [],
  reviewStatus: 0,
  ...over,
});

const changes = [
  change({ kind: 0 }),
  change({ kind: 0, reworded: true, confidence: 0.9 }),
  change({ kind: 1 }),
  change({ kind: 2, matchBasis: 'none', confidence: null }),
  change({ kind: 3, matchBasis: 'none', confidence: null }),
  change({ kind: 4, matchBasis: 'wording', confidence: 0.56 }),
];

test('"All changes" is everything except Unchanged; each filter shows its own kind', () => {
  assert.deepEqual(filterChanges(changes, 'changes').map((c) => c.kind), [1, 2, 3, 4]);
  assert.equal(filterChanges(changes, 'unchanged').length, 2);
  const open = changes.map((c) => ({ ...c, outcome: 'open' }) as SrsChange);
  assert.deepEqual(filterChanges(open, 'uncertain').map((c) => c.kind), [4]);
  assert.deepEqual(filterChanges(open, 'removed').map((c) => c.kind), [3]);
});

test('All changes and Unchanged counts come from the server summary', () => {
  const summary = { new: 4, modified: 3, unchanged: 65, removed: 1, uncertain: 1, idChanged: 1, reworded: 1 };
  assert.equal(filterCount({ summary, changes: [] }, 'changes'), 9);
  assert.equal(filterCount({ summary, changes: [] }, 'unchanged'), 65);
});

test('New, Modified, Uncertain and Removed list and count only changes still waiting for a decision', () => {
  const summary = { new: 3, modified: 1, unchanged: 0, removed: 1, uncertain: 0, idChanged: 0, reworded: 0 };
  const list = [
    change({ kind: 2, outcome: 'open' } as Partial<SrsChange>),
    change({ kind: 2, outcome: 'awaitingApproval', reviewStatus: 1 } as Partial<SrsChange>),
    change({ kind: 2, outcome: 'rejected', reviewStatus: 2 } as Partial<SrsChange>),
    change({ kind: 1, outcome: 'modificationRequested', reviewStatus: 3 } as Partial<SrsChange>),
    change({ kind: 3, outcome: 'retired', reviewStatus: 7 } as Partial<SrsChange>),
  ];
  assert.deepEqual(filterChanges(list, 'new').map((c) => c.outcome), ['open']);
  assert.equal(filterCount({ summary, changes: list }, 'new'), 1);
  assert.equal(filterCount({ summary, changes: list }, 'modified'), 1);
  assert.equal(filterCount({ summary, changes: list }, 'removed'), 0);
  assert.equal(filterChanges(list, 'changes').length, 5);
});

test('labels say plainly how something was matched, and never call a proposal approved', () => {
  assert.equal(matchLabel(changes[0]), 'Matched by ID');
  assert.equal(matchLabel(changes[1]), 'Matched by ID (90% similar)');
  assert.equal(matchLabel(change({ kind: 0, matchBasis: 'wording', idChanged: true, confidence: 0.97 })), 'Matched by wording, ID changed (97% similar)');
  assert.equal(matchLabel(changes[3]), 'No match in the project');
  assert.equal(matchLabel(changes[4]), 'Not in this version');
  assert.equal(matchLabel(changes[5]), 'Possible match (56% similar)');
  for (const k of [0, 1, 2, 3, 4] as const) assert.doesNotMatch(changeKindView(k).label, /approv/i);
});

test('a renumbering shows both IDs; otherwise the one the change has', () => {
  assert.equal(idLabel({ previousOriginalId: 'GUI-MP-03', latestOriginalId: 'GUI-MP-11', idChanged: true }), 'GUI-MP-03 → GUI-MP-11');
  assert.equal(idLabel({ previousOriginalId: 'GUI-RP-09', latestOriginalId: null, idChanged: false }), 'GUI-RP-09');
  assert.equal(idLabel({ previousOriginalId: null, latestOriginalId: null, idChanged: false }), 'No ID in the document');
});

test('the extraction note names ignored suggestions and any ID the document defines that was not extracted', () => {
  const extraction: SrsComparison['extraction'] = {
    functional: 44, nonFunctional: 15, acceptanceCriteria: 14, statedIdsInDocument: 73, missingIds: [], notStated: 0,
    ignoredSuggestions: 4, repeated: 1,
  };
  const ok = extractionNote(extraction);
  assert.match(ok.text, /^73 requirements were extracted from the whole document: 44 functional, 15 non-functional, 14 acceptance criteria\./);
  assert.match(ok.text, /4 AI suggestions were left out: suggestions are never treated as stated requirements/);
  assert.equal(ok.warning, null);
  assert.match(extractionNote({ ...extraction, missingIds: ['RO-02'] }).warning!, /defines an ID that was not extracted: RO-02/);
});

// ---- phase 3 review helpers ----

const reviewChange = (over: Partial<SrsChange>): SrsChange =>
  change({ decisionRequired: true, allowedDecisions: [0, 1, 2], outcome: 'open', decisions: [], ...over } as Partial<SrsChange>);

test('"To decide" lists what still waits for the BA or a reviewer, never decided or unchanged items', () => {
  const list = [
    reviewChange({ kind: 2, outcome: 'open' }),
    reviewChange({ kind: 1, outcome: 'modificationRequested', reviewStatus: 3 }),
    reviewChange({ kind: 3, outcome: 'awaitingApproval', reviewStatus: 6, allowedDecisions: [3, 4] }),
    reviewChange({ kind: 2, outcome: 'awaitingApproval', reviewStatus: 1, allowedDecisions: [] }),
    reviewChange({ kind: 0, outcome: 'notRequired', reviewStatus: 4, decisionRequired: false, allowedDecisions: [] }),
  ];
  assert.deepEqual(filterChanges(list, 'decide').map((c) => c.outcome), ['open', 'modificationRequested', 'awaitingApproval']);
  assert.equal(filterCount({ summary: { new: 0, modified: 0, unchanged: 0, removed: 0, uncertain: 0, idChanged: 0, reworded: 0 }, changes: list }, 'decide'), 3);
});

test('actions follow the allowed decisions, the role and who proposed a retirement', () => {
  const ba = { userId: 'ba-1', canDecide: true, canReviewRetirement: true };
  const reviewer = { userId: 'rev-1', canDecide: false, canReviewRetirement: true };
  const newItem = reviewChange({ kind: 2 });
  assert.deepEqual(changeActions(newItem, ba).map((a) => [a.label, a.blockedReason]), [
    ['Accept as new draft', null], ['Reject', null], ['Request modification', null],
  ]);
  assert.ok(changeActions(newItem, reviewer).every((a) => a.blockedReason?.includes('Business Analyst')));
  assert.deepEqual(changeActions(reviewChange({ kind: 3 }), ba).map((a) => a.label), ['Propose retirement', 'Keep requirement', 'Request modification']);

  const proposed = reviewChange({
    kind: 3, reviewStatus: 6, allowedDecisions: [3, 4],
    decisions: [{ id: 'd', changeId: 'c', versionNumber: 2, decision: 0, resolution: 0, fromStatus: 0, toStatus: 6, reviewerUserId: 'ba-1', reviewerRole: 'BusinessAnalyst', decidedAt: '' }],
  });
  assert.deepEqual(changeActions(proposed, reviewer).map((a) => [a.label, a.blockedReason]), [['Approve retirement', null], ['Reject retirement', null]]);
  assert.ok(changeActions(proposed, ba).every((a) => a.blockedReason === 'You proposed this retirement; someone else must decide it.'));
  assert.deepEqual(changeActions(reviewChange({ kind: 0, idChanged: true }), ba)[0].label, 'Confirm ID change');
});

test('outcomes never call something approved before a reviewer approved it, and comments are required where the server requires them', () => {
  assert.equal(outcomeView('awaitingApproval')!.label, 'Accepted · awaiting reviewer approval');
  assert.equal(outcomeView('approved')!.label, 'Accepted · approved');
  assert.equal(outcomeView('rejectedByReviewer')!.label, 'Rejected by the reviewer');
  assert.equal(outcomeView('notRequired'), null);
  for (const o of ['open', 'modificationRequested', 'awaitingApproval', 'applied', 'retired', 'rejected', 'superseded'] as const) {
    assert.doesNotMatch(outcomeView(o)!.label, /approved$/);
  }
  assert.deepEqual([0, 1, 2, 3, 4].map((k) => commentRequired(k as 0)), [false, true, true, false, true]);
  assert.equal(decisionLabel(5), 'Closed (a later version was compared)');
  assert.match(acceptEffect(reviewChange({ kind: 1, existingCode: 'FR-041' })), /approved version stays the approved one until another person approves/);
  assert.match(acceptEffect(reviewChange({ kind: 3, existingCode: 'FR-039' })), /Nothing changes until a reviewer \(not you, not its author\)/);
});
