// SRS versions (lib/srsVersions): which sources the workspace analyses, the status wording (never claiming more than
// happened), the upload gate, withdrawal, download names and file checks. The rules themselves are the server's
// (SrsVersionTests / SrsVersionSqlTests in AiReap.Tests); these only shape what is shown.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { SRS_VERSION_STATUS, type SrsDocumentVersions, type SrsVersion } from '../src/api/types.ts';
import { baselineSummary, canWithdraw, downloadName, fileProblem, formatSize, isWorkingSource, reviewProgress, uploadBlockedReason, versionStatus } from '../src/lib/srsVersions.ts';

const version = (over: Partial<SrsVersion> = {}): SrsVersion => ({
  sourceId: 'v1',
  versionNumber: 1,
  fileName: 'SRS  Nurse Visit Scheduler & Route Planner.pdf',
  sourceType: 2,
  originalFormat: 'pdf',
  originalLength: 533679,
  sha256: '9be3',
  textLength: 18349,
  createdByUserId: 'ba-1',
  createdAt: '2026-11-24T10:18:27Z',
  status: null,
  isCurrent: true,
  ...over,
});

test('only version 1 of a document is a working source; an ordinary source without version fields is version 1', () => {
  assert.equal(isWorkingSource({}), true);
  assert.equal(isWorkingSource({ versionNumber: 1 }), true);
  assert.equal(isWorkingSource({ versionNumber: 2 }), false);
  assert.equal(isWorkingSource({ versionNumber: 7 }), false);
});

test('a version that was only uploaded is never described as compared, processed or current', () => {
  const uploaded = versionStatus(version({ status: SRS_VERSION_STATUS.Uploaded, versionNumber: 2 }));
  assert.equal(uploaded.label, 'Not compared yet');
  assert.match(uploaded.description, /nothing in the project has changed/);
  assert.doesNotMatch(uploaded.label, /current|approved|processed/i);
  assert.doesNotMatch(uploaded.description, /\bis (the )?current\b|approved|processed/i);
  assert.match(uploaded.description, /has not been compared with the current version/);
});

test('every status has its own plain label and tone', () => {
  const labels = [null, 0, 1, 2, 3, 4].map((s) => versionStatus(version({ status: s as SrsVersion['status'] })));
  assert.deepEqual(
    labels.map((l) => l.label),
    ['Baseline', 'Not compared yet', 'Comparing', 'Compared', 'Processing failed', 'Withdrawn'],
  );
  assert.equal(labels[4].tone, 'danger');
  assert.match(labels[4].description, /Nothing in the project was changed/);
  assert.match(labels[5].description, /Kept for the history/);
});

test('upload is blocked while a version waits, naming that version', () => {
  const pending: SrsDocumentVersions = {
    documentId: 'v1',
    projectId: 'p',
    currentVersionId: 'v1',
    currentVersionNumber: 1,
    pendingVersionId: 'v2',
    versions: [version(), version({ sourceId: 'v2', versionNumber: 2, status: SRS_VERSION_STATUS.Uploaded, isCurrent: false })],
  };
  assert.match(uploadBlockedReason(pending)!, /^Version 2 has not been compared yet\. Withdraw it/);
  assert.equal(uploadBlockedReason({ ...pending, pendingVersionId: null }), null);
});

test('only an unprocessed or failed later version can be withdrawn', () => {
  assert.deepEqual(
    [null, 0, 1, 2, 3, 4].map((s) => canWithdraw({ status: s as SrsVersion['status'] })),
    [false, true, false, false, true, false],
  );
});

test('download names keep the uploaded file name, and a text-only version gets a .txt name with its version', () => {
  assert.equal(downloadName(version()), 'SRS  Nurse Visit Scheduler & Route Planner.pdf');
  assert.equal(downloadName(version({ fileName: null, versionNumber: 2, originalFormat: 'docx' })), 'SRS version 2.docx');
  assert.equal(downloadName(version({ fileName: 'srs-v2.txt', versionNumber: 2, originalFormat: null })), 'srs-v2 (version 2).txt');
  assert.equal(downloadName(version({ fileName: null, versionNumber: 1, originalFormat: null }), 'Nurse SRS.pdf'), 'Nurse SRS (version 1).txt');
});

test('sizes read naturally', () => {
  assert.equal(formatSize(512), '512 bytes');
  assert.equal(formatSize(533679), '521 KB');
  assert.equal(formatSize(5 * 1024 * 1024), '5.0 MB');
  assert.equal(formatSize(null), '');
});

test('obviously wrong files are refused before upload; the size limit is the server\'s unless given', () => {
  assert.equal(fileProblem({ name: 'srs.pdf', size: 0 }), 'The file is empty.');
  assert.match(fileProblem({ name: 'srs.exe', size: 10 })!, /PDF \(\.pdf\), Word \(\.docx\) or plain text/);
  assert.equal(fileProblem({ name: 'SRS v2.DOCX', size: 10 }), null);
  assert.equal(fileProblem({ name: 'big.pdf', size: 50 * 1024 * 1024 }), null);
  assert.match(fileProblem({ name: 'big.pdf', size: 6 * 1024 * 1024 }, 5 * 1024 * 1024)!, /larger than 5\.0 MB/);
});

test('the active baseline and the latest compared version are worded apart, with the review progress', () => {
  assert.equal(baselineSummary({ activeBaselineVersionNumber: 1, latestComparedVersionNumber: 1 }), 'version 1 is the active baseline');
  assert.equal(baselineSummary({ activeBaselineVersionNumber: 1, latestComparedVersionNumber: 2 }), 'version 1 is the active baseline · version 2 compared, review in progress');
  const review = { required: 10, decided: 4, open: 6, awaitingApproval: 2, superseded: 0, accepted: 3, rejected: 1, complete: false };
  assert.equal(reviewProgress(review), "Review: 4 of 10 changes decided · 2 awaiting a reviewer’s approval.");
  assert.equal(reviewProgress({ ...review, decided: 10, open: 0, awaitingApproval: 0, complete: true }), 'Review complete: all 10 changes decided.');
  assert.equal(reviewProgress({ ...review, required: 0 }), 'No change needs a decision.');
  assert.equal(reviewProgress(null), null);
});
