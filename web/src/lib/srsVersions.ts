import { SRS_VERSION_STATUS, type RequirementSource, type SrsDocumentVersions, type SrsVersion } from '../api/types.ts';

// SRS versions — the wording and rules the versions panel shows, kept apart from the component so they are tested.

/**
 * A source the workspace analyses and generates from: version 1 of its document (every ordinary source). A later
 * version (V2, V3, …) is processed only through the version workflow, so it is never offered as a source tab -
 * the server refuses whole-source AI runs on it too.
 */
export const isWorkingSource = (source: Pick<RequirementSource, 'versionNumber'>): boolean => (source.versionNumber ?? 1) <= 1;

export type VersionTone = 'neutral' | 'info' | 'success' | 'warning' | 'danger' | 'approved';

export interface VersionStatusView {
  label: string;
  tone: VersionTone;
  description: string;
}

/** What a version's processing status means, in plain words. Never claims more than happened. */
export function versionStatus(version: Pick<SrsVersion, 'status' | 'versionNumber'>): VersionStatusView {
  switch (version.status) {
    case null:
    case undefined:
      return {
        label: 'Baseline',
        tone: 'neutral',
        description: 'The original document. Its requirements were extracted by the normal analysis.',
      };
    case SRS_VERSION_STATUS.Uploaded:
      return {
        label: 'Not compared yet',
        tone: 'info',
        description: 'Stored with its original file. It has not been compared with the current version, so nothing in the project has changed.',
      };
    case SRS_VERSION_STATUS.Processing:
      return {
        label: 'Comparing',
        tone: 'info',
        description: 'Its requirements are being extracted and compared with the current version.',
      };
    case SRS_VERSION_STATUS.Processed:
      return {
        label: 'Compared',
        tone: 'success',
        description: 'Its requirements were extracted and compared with the project. The differences wait for review; nothing in the project has changed yet.',
      };
    case SRS_VERSION_STATUS.Failed:
      return {
        label: 'Processing failed',
        tone: 'danger',
        description: 'Extraction or comparison did not finish. Nothing in the project was changed. It can be withdrawn.',
      };
    case SRS_VERSION_STATUS.Withdrawn:
      return {
        label: 'Withdrawn',
        tone: 'neutral',
        description: 'Withdrawn before it was processed. Kept for the history; nothing in the project was changed.',
      };
    default:
      return { label: 'Unknown', tone: 'neutral', description: '' };
  }
}

/** Why a new version cannot be uploaded now, or null when it can. */
export function uploadBlockedReason(document: Pick<SrsDocumentVersions, 'pendingVersionId' | 'versions'>): string | null {
  if (!document.pendingVersionId) return null;
  const pending = document.versions.find((v) => v.sourceId === document.pendingVersionId);
  const name = pending ? `Version ${pending.versionNumber}` : 'A version';
  return `${name} has not been compared yet. Withdraw it, or wait until it has been processed, before uploading another version.`;
}

/** Whether a person may withdraw this version: a later version not yet processed, or whose processing failed. */
export const canWithdraw = (version: Pick<SrsVersion, 'status'>): boolean =>
  version.status === SRS_VERSION_STATUS.Uploaded || version.status === SRS_VERSION_STATUS.Failed;

/** The name a downloaded copy is saved under: the uploaded file name, else a name for the version's text. */
export function downloadName(version: Pick<SrsVersion, 'fileName' | 'versionNumber' | 'originalFormat'>, documentName?: string | null): string {
  if (version.originalFormat) return version.fileName?.trim() || `SRS version ${version.versionNumber}.${version.originalFormat}`;
  const base = (version.fileName ?? documentName ?? 'SRS').replace(/\.[^.]+$/, '').trim() || 'SRS';
  return `${base} (version ${version.versionNumber}).txt`;
}

/** "1.2 MB", "84 KB", "512 bytes". */
export function formatSize(bytes: number | null | undefined): string {
  if (bytes == null || bytes < 0) return '';
  if (bytes < 1024) return `${bytes} bytes`;
  if (bytes < 1024 * 1024) return `${Math.round(bytes / 1024)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
}

/** The file types a version may be uploaded as (the same as any requirement document). */
export const VERSION_ACCEPT = '.pdf,.docx,.txt';

/**
 * Refuses an obviously wrong file before it is sent. The server checks the content, and its configured size limit
 * (answered as 413 with the limit), as for any upload; a limit is checked here only when one is given.
 */
export function fileProblem(file: Pick<File, 'name' | 'size'>, maxBytes?: number): string | null {
  if (file.size === 0) return 'The file is empty.';
  if (!/\.(pdf|docx|txt)$/i.test(file.name)) return 'Choose a PDF (.pdf), Word (.docx) or plain text (.txt) file.';
  if (maxBytes != null && file.size > maxBytes) return `The file is larger than ${formatSize(maxBytes)}.`;
  return null;
}

/** A compared version's review progress in plain words, or null before it is compared. */
export function reviewProgress(review: SrsVersion['review']): string | null {
  if (!review) return null;
  if (review.required === 0) return 'No change needs a decision.';
  if (review.complete) return `Review complete: all ${review.required} changes decided.`;
  const parts = [`${review.decided} of ${review.required} changes decided`];
  if (review.awaitingApproval > 0) parts.push(`${review.awaitingApproval} awaiting a reviewer’s approval`);
  if (review.superseded > 0) parts.push(`${review.superseded} closed when a later version was compared`);
  return `Review: ${parts.join(' · ')}.`;
}

/**
 * The document's two "current" notions, kept apart: the version the approved requirements stand for (active baseline)
 * and the latest compared version, which becomes the baseline only when its review is complete.
 */
export function baselineSummary(document: Pick<SrsDocumentVersions, 'activeBaselineVersionNumber' | 'latestComparedVersionNumber'>): string {
  const baseline = `version ${document.activeBaselineVersionNumber} is the active baseline`;
  return document.latestComparedVersionNumber !== document.activeBaselineVersionNumber
    ? `${baseline} · version ${document.latestComparedVersionNumber} compared, review in progress`
    : baseline;
}
