using System.Text.Json;
using AiReap.Application.Artifacts;
using AiReap.Application.Common;
using AiReap.Application.Files;
using AiReap.Application.Persistence;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiReap.Application.RequirementSources;

public interface ISrsVersionService
{
    // The document the source belongs to, with all its versions. Null when the source does not exist or is in a
    // project the caller is not a member of (not told apart). Refused (403) to a caller who may not read raw sources.
    Task<SrsDocumentVersionsResponse?> GetVersionsAsync(Guid sourceId, CancellationToken cancellationToken = default);

    // A new version of the document the source belongs to (any of its versions may be named). Refused (409) when the
    // file or its text is an existing version, or another version is still waiting to be processed.
    Task<SrsDocumentVersionsResponse> UploadVersionAsync(
        Guid sourceId, string fileName, string text, OriginalDocumentUpload? original, CancellationToken cancellationToken = default);

    // Withdraws a later version that is waiting to be processed (Uploaded) or whose processing failed. Kept, never
    // deleted; its number stays taken.
    Task<SrsDocumentVersionsResponse?> WithdrawAsync(Guid versionId, string? reason, CancellationToken cancellationToken = default);
}

// SRS version management. Each version is a RequirementSource - so its text, original file, page map, source viewer
// and evidence work exactly as for any source - linked to its document's version-1 source (DocumentGroupId).
// Uploading a version never changes or deletes an earlier one: version 1 is not even updated (a null
// DocumentGroupId means "version 1"). A new version starts Uploaded and is not current until its processing
// completed (Processed); requirement extraction and comparison are the next phase of the workflow.
public class SrsVersionService : ISrsVersionService
{
    private const int MaxReasonLength = 1000;

    private readonly IAiReapDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly IOriginalDocumentStore _originals;
    private readonly OriginalDocumentOptions _originalOptions;
    private readonly ILogger<SrsVersionService> _logger;

    public SrsVersionService(
        IAiReapDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess, IOriginalDocumentStore originals,
        OriginalDocumentOptions originalOptions, ILogger<SrsVersionService>? logger = null)
    {
        _db = db;
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _originals = originals;
        _originalOptions = originalOptions;
        _logger = logger ?? NullLogger<SrsVersionService>.Instance;
    }

    public async Task<SrsDocumentVersionsResponse?> GetVersionsAsync(Guid sourceId, CancellationToken cancellationToken = default)
    {
        var source = await FindAsync(sourceId, cancellationToken);
        return source is null ? null : await BuildAsync(SrsVersions.DocumentIdOf(source), cancellationToken);
    }

    public async Task<SrsDocumentVersionsResponse> UploadVersionAsync(
        Guid sourceId, string fileName, string text, OriginalDocumentUpload? original, CancellationToken cancellationToken = default)
    {
        var named = await FindAsync(sourceId, cancellationToken) ?? throw new KeyNotFoundException($"RequirementSource {sourceId} not found.");
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new RequestValidationException("No extractable text was found in this file.");
        }

        var documentId = SrsVersions.DocumentIdOf(named);
        var versions = await LoadVersionsAsync(documentId, cancellationToken);
        var files = await LoadFilesAsync(versions, cancellationToken);

        if (versions.FirstOrDefault(SrsVersions.IsPending) is { } pending)
        {
            throw new ConflictException(
                $"Version {SrsVersions.VersionOf(pending)} of this document is still waiting to be processed. " +
                "Process or withdraw it before uploading another version.");
        }

        // Duplicate detection: the same file (SHA-256 of the bytes) or the same text (ignoring white space) as any
        // version that was not withdrawn. A withdrawn version may be uploaded again.
        var sha = original is null ? null : OriginalDocumentFormats.Sha256(original.Content.Span);
        var normalized = SrsVersions.NormalizedText(text);
        foreach (var existing in versions.Where(v => v.ProcessingStatus != SrsVersionStatus.Withdrawn))
        {
            if (sha is not null && files.TryGetValue(existing.Id, out var file) && string.Equals(file.Sha256, sha, StringComparison.OrdinalIgnoreCase))
            {
                throw new DuplicateSrsVersionException(SrsVersions.VersionOf(existing), sameFile: true);
            }

            if (SrsVersions.NormalizedText(existing.RawText) == normalized)
            {
                throw new DuplicateSrsVersionException(SrsVersions.VersionOf(existing), sameFile: false);
            }
        }

        var now = DateTime.UtcNow;
        var version = new RequirementSource
        {
            Id = Guid.NewGuid(),
            ProjectId = named.ProjectId,
            SourceType = RequirementSourceType.FileUpload,
            RawText = text,
            OriginalFileName = fileName,
            CreatedByUserId = _currentUser.UserId,
            CreatedAt = now,
            DocumentGroupId = documentId,
            // Never reused: a withdrawn version keeps its number.
            VersionNumber = versions.Max(SrsVersions.VersionOf) + 1,
            ProcessingStatus = SrsVersionStatus.Uploaded,
            ProcessingStatusChangedByUserId = _currentUser.UserId,
            ProcessingStatusChangedAt = now
        };
        _db.RequirementSources.Add(version);

        try
        {
            if (original is null || !_originalOptions.Enabled)
            {
                await SaveAsync(cancellationToken);
            }
            else
            {
                var file = new RequirementSourceFile
                {
                    RequirementSourceId = version.Id,
                    StorageKey = OriginalDocumentKeys.NewKey(),
                    Format = original.Format,
                    Length = original.Content.Length,
                    Sha256 = sha!,
                    PageLineStartsJson = original.PageLineStarts is null ? null : JsonSerializer.Serialize(original.PageLineStarts),
                    CreatedAt = now
                };
                _db.RequirementSourceFiles.Add(file);

                // The file is stored first and removed again when the save fails (OriginalDocumentIntake), so a
                // failed upload leaves neither a version without its file nor a file without its version.
                await OriginalDocumentIntake.StoreThenCommitAsync(
                    _originals, file.StorageKey, original.Content, () => SaveAsync(cancellationToken), _logger, cancellationToken);
            }
        }
        catch (DbUpdateException ex) when (ArtifactPersistence.IsUniqueViolationOn(ex, SrsVersionIndexes.VersionNumber)
                                           || ArtifactPersistence.IsUniqueViolationOn(ex, SrsVersionIndexes.OnePending))
        {
            ArtifactPersistence.Undo(_db);
            throw new ConflictException(
                "Another version of this document was uploaded at the same time. Nothing was uploaded; refresh to see it.");
        }
        catch
        {
            ArtifactPersistence.Undo(_db);
            throw;
        }

        _logger.LogInformation(
            "SRS version {Version} ({VersionId}) of document {DocumentId} uploaded by {UserId}.",
            version.VersionNumber, version.Id, documentId, _currentUser.UserId);
        return (await BuildAsync(documentId, cancellationToken))!;
    }

    public async Task<SrsDocumentVersionsResponse?> WithdrawAsync(Guid versionId, string? reason, CancellationToken cancellationToken = default)
    {
        var version = await FindAsync(versionId, cancellationToken, tracked: true);
        if (version is null)
        {
            return null;
        }

        if (!SrsVersions.IsLaterVersion(version))
        {
            throw new ConflictException("Version 1 of a document is its baseline and cannot be withdrawn.");
        }

        if (version.ProcessingStatus is not (SrsVersionStatus.Uploaded or SrsVersionStatus.Failed))
        {
            throw new ConflictException(version.ProcessingStatus switch
            {
                SrsVersionStatus.Processing => "This version is being processed and cannot be withdrawn now.",
                SrsVersionStatus.Withdrawn => "This version was already withdrawn.",
                _ => "A processed version is part of the document's history and cannot be withdrawn."
            });
        }

        var note = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (note is { Length: > MaxReasonLength })
        {
            throw new RequestValidationException($"The reason is limited to {MaxReasonLength} characters.");
        }

        version.ProcessingStatus = SrsVersionStatus.Withdrawn;
        version.ProcessingError = note;
        version.ProcessingStatusChangedByUserId = _currentUser.UserId;
        version.ProcessingStatusChangedAt = DateTime.UtcNow;

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // ProcessingStatus is a concurrency token: processing started, or someone else withdrew it, meanwhile.
            ArtifactPersistence.Undo(_db);
            throw new ConflictException("This version changed while you were withdrawing it. Refresh and try again.");
        }

        _logger.LogInformation("SRS version {VersionId} withdrawn by {UserId}.", version.Id, _currentUser.UserId);
        return await BuildAsync(SrsVersions.DocumentIdOf(version), cancellationToken);
    }

    // The source, after membership (null when not a member - not told apart from a missing source) and the
    // raw-source rule (S2): version history names files and serves their text, as the source itself does.
    private async Task<RequirementSource?> FindAsync(Guid id, CancellationToken cancellationToken, bool tracked = false)
    {
        var query = tracked ? _db.RequirementSources : _db.RequirementSources.AsNoTracking();
        var source = await query.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (source is null || !await _projectAccess.IsMemberAsync(source.ProjectId, cancellationToken))
        {
            return null;
        }

        if (!_currentUser.CanReadRawSources())
        {
            throw new UnauthorizedAccessException("SRS documents and their versions are not available to your role; use the approved requirements.");
        }

        return source;
    }

    private async Task SaveAsync(CancellationToken cancellationToken) => await _db.SaveChangesAsync(cancellationToken);

    private async Task<List<RequirementSource>> LoadVersionsAsync(Guid documentId, CancellationToken cancellationToken) =>
        (await _db.RequirementSources.AsNoTracking()
            .Where(s => s.Id == documentId || s.DocumentGroupId == documentId)
            .ToListAsync(cancellationToken))
        .OrderBy(SrsVersions.VersionOf)
        .ToList();

    private async Task<Dictionary<Guid, RequirementSourceFile>> LoadFilesAsync(List<RequirementSource> versions, CancellationToken cancellationToken)
    {
        var ids = versions.Select(v => v.Id).ToList();
        return await _db.RequirementSourceFiles.AsNoTracking()
            .Where(f => ids.Contains(f.RequirementSourceId))
            .ToDictionaryAsync(f => f.RequirementSourceId, cancellationToken);
    }

    private async Task<SrsDocumentVersionsResponse?> BuildAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var versions = await LoadVersionsAsync(documentId, cancellationToken);
        var first = versions.FirstOrDefault(v => v.Id == documentId);
        if (first is null)
        {
            return null;
        }

        var files = await LoadFilesAsync(versions, cancellationToken);
        var reviews = await LoadReviewsAsync(versions, cancellationToken);

        // Latest compared: the latest version whose comparison completed. Active baseline: the latest of those whose
        // review is complete. Both version 1 until then; a comparison alone never moves the baseline.
        var latest = versions.LastOrDefault(v => v.ProcessingStatus == SrsVersionStatus.Processed) ?? first;
        var baseline = versions.LastOrDefault(v => v.ProcessingStatus == SrsVersionStatus.Processed
                                                   && reviews.TryGetValue(v.Id, out var review) && review.Complete) ?? first;
        var pending = versions.FirstOrDefault(SrsVersions.IsPending);

        // Phase 4: what must be decided before the version waiting to be compared can be (none when nothing waits).
        var waiting = versions.LastOrDefault(v => v.ProcessingStatus is SrsVersionStatus.Uploaded or SrsVersionStatus.Failed);
        var blockers = waiting is null
            ? []
            : await SrsComparisonGate.BlockersAsync(_db, documentId, SrsVersions.VersionOf(waiting), cancellationToken);

        return new SrsDocumentVersionsResponse(
            documentId,
            first.ProjectId,
            versions.Last(v => v.ProcessingStatus != SrsVersionStatus.Withdrawn).OriginalFileName ?? first.OriginalFileName,
            latest.Id,
            SrsVersions.VersionOf(latest),
            baseline.Id,
            SrsVersions.VersionOf(baseline),
            pending?.Id,
            versions.Select(v =>
            {
                files.TryGetValue(v.Id, out var file);
                return new SrsVersionResponse(
                    v.Id, SrsVersions.VersionOf(v), v.OriginalFileName, v.SourceType, file?.Format, file?.Length, file?.Sha256,
                    v.RawText.Length, v.CreatedByUserId, v.CreatedAt, v.ProcessingStatus, v.ProcessingError,
                    v.ProcessingStatusChangedByUserId, v.ProcessingStatusChangedAt, v.Id == latest.Id, v.Id == baseline.Id,
                    reviews.GetValueOrDefault(v.Id));
            }).ToList(),
            blockers);
    }

    // The review summary of each compared version (SrsChangeReviewRules.Summarize).
    private async Task<Dictionary<Guid, SrsReviewSummary>> LoadReviewsAsync(List<RequirementSource> versions, CancellationToken cancellationToken)
    {
        var ids = versions.Where(v => v.ProcessingStatus == SrsVersionStatus.Processed).Select(v => v.Id).ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var changes = await _db.SrsRequirementChanges.AsNoTracking().Where(c => ids.Contains(c.VersionSourceId)).ToListAsync(cancellationToken);
        var changeIds = changes.Select(c => c.Id).ToList();
        var last = (await _db.SrsChangeDecisions.AsNoTracking().Where(d => changeIds.Contains(d.ChangeId))
                .Select(d => new { d.ChangeId, d.DecidedAt, d.Decision }).ToListAsync(cancellationToken))
            .GroupBy(d => d.ChangeId)
            .ToDictionary(g => g.Key, g => g.OrderBy(d => d.DecidedAt).Last().Decision);
        var results = await SrsChangeReviewRules.LoadResultsAsync(_db, changes.Select(c => c.ResultArtifactId).OfType<Guid>(), cancellationToken);

        return changes.GroupBy(c => c.VersionSourceId).ToDictionary(g => g.Key, g => SrsChangeReviewRules.Summarize(g.Select(c => (c,
            SrsChangeReviewRules.Outcome(c, c.ResultArtifactId is { } rid ? results.GetValueOrDefault(rid) : null,
                last.TryGetValue(c.Id, out var d) ? d : null))).ToList()));
    }
}
