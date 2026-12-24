import { useEffect, useRef, useState } from 'react';
import { requirementSourcesApi } from '../api/requirementSources';
import { SRS_VERSION_STATUS, type SrsChange, type SrsChangeDecisionRequest, type SrsComparison, type SrsDocumentVersions, type SrsVersion, type SourceReference } from '../api/types';
import { useAuth } from '../auth/AuthContext';
import { personLabel, useMemberNames } from '../hooks/useMemberNames';
import { useDisclosure, type DisclosureRequest } from '../lib/disclosure';
import { apiErrorText } from '../lib/errors';
import { formatFullDateTime } from '../lib/format';
import {
  VERSION_ACCEPT,
  baselineSummary,
  canWithdraw,
  downloadName,
  fileProblem,
  formatSize,
  reviewProgress,
  uploadBlockedReason,
  versionStatus,
} from '../lib/srsVersions';
import { IconAlert, IconCheckCircle, IconChevronDown, IconDocument, IconEye, IconUpload } from './icons';
import { SourceDocumentViewer } from './SourceDocumentViewer';
import { SrsComparisonPanel } from './SrsComparisonPanel';
import { SrsImpactPanel } from './SrsImpactPanel';
import { blockedSummary, blockersFor } from '../lib/srsImpact';
import { Dialog } from './ui/Dialog';

/**
 * SRS Documents & Versions — the version history of the selected SRS document: every version with its file,
 * uploader, date and processing status, which one is the active baseline and which the latest compared, view /
 * download for each, upload of a new version, withdrawal of one that was not processed, and the review of a compared
 * version's changes. Uploading never changes an earlier version; a compared version becomes the active baseline only
 * when its review is complete.
 */
export function SrsVersionsPanel({
  projectId,
  sourceId,
  canWrite,
  reveal,
}: {
  projectId: string;
  sourceId: string;
  canWrite: boolean;
  reveal?: DisclosureRequest | null;
}) {
  const { token, userId, hasRole } = useAuth();
  const reviewer = {
    userId,
    canDecide: hasRole('BusinessAnalyst') || hasRole('Administrator'),
    canReviewRetirement: hasRole('Reviewer') || hasRole('BusinessAnalyst') || hasRole('Administrator'),
  };
  const names = useMemberNames(projectId);
  const { open, toggle } = useDisclosure(true, reveal);
  const bodyId = `srs-versions-body-${sourceId}`;

  const [document, setDocument] = useState<SrsDocumentVersions | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [file, setFile] = useState<File | null>(null);
  const [busy, setBusy] = useState<'upload' | 'withdraw' | `download:${string}` | `compare:${string}` | `show:${string}` | null>(null);
  const [comparison, setComparison] = useState<SrsComparison | null>(null);
  const [message, setMessage] = useState<{ kind: 'success' | 'error'; text: string } | null>(null);
  const [viewing, setViewing] = useState<SrsVersion | null>(null);
  const [withdrawing, setWithdrawing] = useState<SrsVersion | null>(null);
  const [reason, setReason] = useState('');
  const [withdrawError, setWithdrawError] = useState<string | null>(null);
  const fileInput = useRef<HTMLInputElement>(null);

  // The workspace keys this panel by source, so a different source mounts a fresh panel (no state to reset here).
  useEffect(() => {
    let cancelled = false;
    requirementSourcesApi
      .listVersions(sourceId, token)
      .then((d) => !cancelled && setDocument(d))
      .catch((err) => !cancelled && setLoadError(apiErrorText(err, 'The version history could not be loaded.')));
    return () => {
      cancelled = true;
    };
  }, [sourceId, token]);

  const blocked = document ? uploadBlockedReason(document) : null;
  const chosenProblem = file ? fileProblem(file) : null;

  const clearFile = () => {
    setFile(null);
    if (fileInput.current) fileInput.current.value = '';
  };

  const onUpload = async () => {
    if (!file || chosenProblem || blocked) return;
    setBusy('upload');
    setMessage(null);
    try {
      const updated = await requirementSourcesApi.uploadVersion(sourceId, file, token);
      setDocument(updated);
      clearFile();
      const added = updated.versions[updated.versions.length - 1];
      setMessage({
        kind: 'success',
        text: `Version ${added.versionNumber} uploaded. It is stored and has not been compared yet; version ${updated.activeBaselineVersionNumber} stays the active baseline and nothing in the project has changed.`,
      });
    } catch (err) {
      setMessage({ kind: 'error', text: apiErrorText(err, 'The new version could not be uploaded. Nothing was saved.') });
    } finally {
      setBusy(null);
    }
  };

  const onDownload = async (version: SrsVersion) => {
    setBusy(`download:${version.sourceId}`);
    setMessage(null);
    try {
      const blob = version.originalFormat
        ? new Blob([await requirementSourcesApi.getOriginal(version.sourceId, token)], {
            type: version.originalFormat === 'pdf' ? 'application/pdf' : 'application/vnd.openxmlformats-officedocument.wordprocessingml.document',
          })
        : new Blob([(await requirementSourcesApi.getById(version.sourceId, token)).rawText], { type: 'text/plain;charset=utf-8' });
      const url = URL.createObjectURL(blob);
      const link = window.document.createElement('a');
      link.href = url;
      link.download = downloadName(version, document?.documentName);
      link.click();
      setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch (err) {
      setMessage({ kind: 'error', text: apiErrorText(err, `Version ${version.versionNumber} could not be downloaded.`) });
    } finally {
      setBusy(null);
    }
  };

  // Phase 2: extract the version into staging and compare it. Changes no requirement; may take a few minutes (AI).
  const onCompare = async (version: SrsVersion) => {
    setBusy(`compare:${version.sourceId}`);
    setMessage(null);
    try {
      const result = await requirementSourcesApi.processVersion(version.sourceId, token);
      setComparison(result);
      setDocument(await requirementSourcesApi.listVersions(sourceId, token));
      setMessage({ kind: 'success', text: `Version ${version.versionNumber} was compared with the project's requirements. Nothing has changed yet: the differences below wait for review.` });
    } catch (err) {
      setMessage({ kind: 'error', text: apiErrorText(err, `Version ${version.versionNumber} could not be compared. Nothing was saved; you can try again.`) });
      setDocument(await requirementSourcesApi.listVersions(sourceId, token).catch(() => document));
    } finally {
      setBusy(null);
    }
  };

  // Phase 3: one decision on one change. The new comparison replaces the shown one, and the version list is read again
  // (the review progress and, once complete, the active baseline move with it). Errors go back to the change's form.
  const onDecide = async (change: SrsChange, request: SrsChangeDecisionRequest) => {
    if (!comparison) return;
    const result = await requirementSourcesApi.decideChange(comparison.versionId, change.id, request, token);
    setComparison(result.comparison);
    setDocument(await requirementSourcesApi.listVersions(sourceId, token).catch(() => document));
  };

  const onToggleComparison = async (version: SrsVersion) => {
    if (comparison?.versionId === version.sourceId) {
      setComparison(null);
      return;
    }
    setBusy(`show:${version.sourceId}`);
    setMessage(null);
    try {
      setComparison(await requirementSourcesApi.getComparison(version.sourceId, token));
    } catch (err) {
      setMessage({ kind: 'error', text: apiErrorText(err, 'The comparison could not be loaded.') });
    } finally {
      setBusy(null);
    }
  };

  const onWithdraw = async () => {
    if (!withdrawing) return;
    setBusy('withdraw');
    setWithdrawError(null);
    try {
      const updated = await requirementSourcesApi.withdrawVersion(withdrawing.sourceId, reason.trim() || null, token);
      setDocument(updated);
      setMessage({ kind: 'success', text: `Version ${withdrawing.versionNumber} was withdrawn. It is kept in the history; nothing in the project was changed.` });
      setWithdrawing(null);
      setReason('');
    } catch (err) {
      setWithdrawError(apiErrorText(err, 'The version could not be withdrawn.'));
    } finally {
      setBusy(null);
    }
  };

  const viewReference = (version: SrsVersion): SourceReference => ({
    label: `Version ${version.versionNumber}`,
    start: 0,
    sourceId: version.sourceId,
    line: 0,
    endLine: 0,
    anchor: '',
    heading: version.fileName ?? null,
  });


  return (
    <section className="req-ai-panel srs-versions" aria-labelledby={`${bodyId}-title`} id="sec-srs-versions">
      <div className="req-ai-panel-head">
        <h3 id={`${bodyId}-title`}>
          <button type="button" className="gen-toggle" aria-expanded={open} aria-controls={bodyId} onClick={toggle}>
            <IconChevronDown width={16} height={16} className="gen-chevron" />
            <span className="gen-title">SRS document &amp; versions</span>
          </button>
        </h3>
        {document && (
          <span className="srs-versions-summary">
            {document.versions.length === 1 ? '1 version' : `${document.versions.length} versions`}
            {` · ${baselineSummary(document)}`}
          </span>
        )}
      </div>

      <div id={bodyId} hidden={!open} className="srs-versions-body">
        <p className="srs-versions-intro">
          Every version of this document is kept unchanged and can be viewed or downloaded. Uploading a new version adds
          it to this history; it does not replace or change an earlier version, and nothing in the project changes until
          it has been compared and the changes reviewed.
        </p>

        {loadError && (
          <div className="alert alert-danger req-alert" role="alert">
            <IconAlert width={16} height={16} />
            <span>{loadError}</span>
          </div>
        )}

        {!document && !loadError && (
          <p className="srs-versions-loading" role="status">
            <span className="btn-spinner" aria-hidden="true" /> Loading the version history…
          </p>
        )}

        {message && (
          <div className={`alert ${message.kind === 'success' ? 'alert-success' : 'alert-danger'} req-alert`} role={message.kind === 'success' ? 'status' : 'alert'}>
            {message.kind === 'success' ? <IconCheckCircle width={16} height={16} /> : <IconAlert width={16} height={16} />}
            <span>{message.text}</span>
          </div>
        )}

        {document && (
          <ol className="srs-version-list" aria-label="Versions, newest first">
            {[...document.versions].reverse().map((version) => {
              const status = versionStatus(version);
              const size = formatSize(version.originalLength);
              // Phase 4: a version waiting to be compared while an earlier version's review is unresolved.
              const blockers = blockersFor(document, version);
              const blockedText = blockedSummary(blockers, version.versionNumber);
              return (
                <li key={version.sourceId} className={`srs-version ${version.isActiveBaseline ? 'is-current' : ''}`}>
                  <div className="srs-version-main">
                    <div className="srs-version-title">
                      <span className="srs-version-number">Version {version.versionNumber}</span>
                      {version.isActiveBaseline && (
                        <span className="status-pill tone-approved" title="The version the project's approved requirements stand for.">
                          Active baseline
                        </span>
                      )}
                      {version.isLatestCompared && !version.isActiveBaseline && (
                        <span className="status-pill tone-info" title="Compared; it becomes the active baseline when its review is complete.">
                          Latest compared
                        </span>
                      )}
                      <span className={`status-pill tone-${status.tone}`} title={status.description}>
                        {status.label}
                      </span>
                    </div>
                    <div className="srs-version-file">
                      <IconDocument width={14} height={14} aria-hidden="true" />
                      <span className="srs-version-filename" title={version.fileName ?? undefined}>
                        {version.fileName ?? 'Pasted text'}
                      </span>
                      {(version.originalFormat || size) && (
                        <span className="srs-version-meta">
                          {[version.originalFormat?.toUpperCase(), size].filter(Boolean).join(' · ')}
                        </span>
                      )}
                    </div>
                    <div className="srs-version-meta">
                      Uploaded {formatFullDateTime(version.createdAt)} by {personLabel(version.createdByUserId, null, names, userId)}
                    </div>
                    <p className="srs-version-status-note">{status.description}</p>
                    {version.statusNote && <p className="srs-version-status-note">Reason: {version.statusNote}</p>}
                    {reviewProgress(version.review) && <p className="srs-version-status-note srs-version-review">{reviewProgress(version.review)}</p>}
                    {blockedText && (
                      <div className="srs-version-blocked" role="note">
                        <p>
                          <IconAlert width={14} height={14} aria-hidden="true" /> {blockedText}
                        </p>
                        <details>
                          <summary>Decisions to complete first ({blockers.length})</summary>
                          <ul>
                            {blockers.map((b) => (
                              <li key={b.changeId}>
                                <span className="srs-blocker-who">{b.waitingFor}</span> {b.action}
                              </li>
                            ))}
                          </ul>
                        </details>
                      </div>
                    )}
                  </div>
                  <div className="srs-version-actions">
                    <button type="button" className="btn btn-secondary btn-sm" onClick={() => setViewing(version)}>
                      <IconEye width={14} height={14} /> View
                    </button>
                    <button
                      type="button"
                      className="btn btn-secondary btn-sm"
                      onClick={() => onDownload(version)}
                      disabled={busy === `download:${version.sourceId}`}
                    >
                      {busy === `download:${version.sourceId}` ? 'Downloading…' : 'Download'}
                    </button>
                    {canWrite && (version.status === SRS_VERSION_STATUS.Uploaded || version.status === SRS_VERSION_STATUS.Failed) && (
                      <button
                        type="button"
                        className="btn btn-primary btn-sm"
                        onClick={() => onCompare(version)}
                        disabled={busy !== null || blockers.length > 0}
                        title={blockedText ?? "Extract every requirement from this version and compare it with the project's requirements. Nothing in the project changes."}
                      >
                        {busy === `compare:${version.sourceId}` ? 'Comparing… (a few minutes)' : version.status === SRS_VERSION_STATUS.Failed ? 'Compare again' : 'Compare with the project'}
                      </button>
                    )}
                    {version.status === SRS_VERSION_STATUS.Processed && (
                      <button
                        type="button"
                        className="btn btn-secondary btn-sm"
                        aria-expanded={comparison?.versionId === version.sourceId}
                        onClick={() => onToggleComparison(version)}
                        disabled={busy === `show:${version.sourceId}`}
                      >
                        {comparison?.versionId === version.sourceId ? 'Hide comparison' : busy === `show:${version.sourceId}` ? 'Loading…' : 'Show comparison'}
                      </button>
                    )}
                    {canWrite && canWithdraw(version) && (
                      <button
                        type="button"
                        className="btn btn-ghost btn-sm"
                        onClick={() => {
                          setWithdrawError(null);
                          setWithdrawing(version);
                        }}
                      >
                        Withdraw
                      </button>
                    )}
                  </div>
                </li>
              );
            })}
          </ol>
        )}

        {comparison && document?.versions.some((v) => v.sourceId === comparison.versionId) && (
          <>
            <SrsComparisonPanel comparison={comparison} reviewer={reviewer} names={names} onDecide={onDecide} />
            <SrsImpactPanel
              versionId={comparison.versionId}
              versionNumber={comparison.versionNumber}
              refreshKey={comparison.changes.map((c) => `${c.reviewStatus}:${c.outcome}`).join('|')}
            />
          </>
        )}

        {document && canWrite && (
          <div className="srs-version-upload">
            <h4>
              <IconUpload width={15} height={15} aria-hidden="true" /> Upload a new version
            </h4>
            {blocked ? (
              <p className="srs-versions-blocked">{blocked}</p>
            ) : (
              <>
                <p className="intake-formats">
                  PDF (.pdf), Word (.docx) or plain text (.txt). The whole document is compared later, so upload the complete
                  latest SRS, not only its new sections. A file identical to an existing version is refused.
                </p>
                <div className="req-upload">
                  <label className="btn btn-secondary req-file-btn">
                    <IconUpload width={15} height={15} />
                    {file ? 'Change file' : 'Choose file'}
                    <input ref={fileInput} type="file" accept={VERSION_ACCEPT} onChange={(e) => setFile(e.target.files?.[0] ?? null)} />
                  </label>
                  <span className="req-file-name" title={file?.name}>
                    {file ? file.name : 'No file chosen'}
                  </span>
                  <button type="button" className="btn btn-primary" disabled={!file || !!chosenProblem || busy === 'upload'} onClick={onUpload}>
                    {busy === 'upload' ? 'Uploading…' : `Upload as version ${document.versions.length + 1}`}
                  </button>
                </div>
                {chosenProblem && <p className="field-error-text">{chosenProblem}</p>}
              </>
            )}
          </div>
        )}
      </div>

      {viewing && (
        <SourceDocumentViewer
          reference={viewReference(viewing)}
          purpose={`Version ${viewing.versionNumber}${viewing.fileName ? ` — ${viewing.fileName}` : ''}`}
          wholeDocument
          onClose={() => setViewing(null)}
        />
      )}

      {withdrawing && (
        <Dialog
          title={`Withdraw version ${withdrawing.versionNumber}?`}
          onClose={() => busy !== 'withdraw' && setWithdrawing(null)}
          footer={
            <>
              <button type="button" className="btn btn-secondary" onClick={() => setWithdrawing(null)} disabled={busy === 'withdraw'}>
                Cancel
              </button>
              <button type="button" className="btn btn-danger" onClick={onWithdraw} disabled={busy === 'withdraw'} data-autofocus>
                {busy === 'withdraw' ? 'Withdrawing…' : 'Withdraw version'}
              </button>
            </>
          }
        >
          <p className="dialog-text">
            The version and its file stay in the history, marked as withdrawn, and are never compared. Nothing in the project
            changes. You can then upload a different file as the next version.
          </p>
          <label className="field">
            <span className="field-label">Reason (optional)</span>
            <textarea className="req-textarea" rows={3} maxLength={1000} value={reason} onChange={(e) => setReason(e.target.value)} />
          </label>
          {withdrawError && <p className="field-error-text">{withdrawError}</p>}
        </Dialog>
      )}
    </section>
  );
}
