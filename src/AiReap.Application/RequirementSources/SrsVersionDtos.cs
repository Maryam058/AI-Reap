using AiReap.Domain.Enums;

namespace AiReap.Application.RequirementSources;

// One SRS document and its versions, oldest first. DocumentId is the version-1 source.
// Two different things (ADR-004 phase 3):
//   LatestComparedVersionId - the latest version whose comparison completed (Processed); version 1 when there is none.
//   ActiveBaselineVersionId - the version the project's approved requirements stand for: the latest compared version
//                             whose review is complete (every change decided, nothing awaiting a reviewer, nothing
//                             superseded); version 1 until then. Comparing a version never makes it the baseline.
// PendingVersionId: the version waiting to be processed (Uploaded or Processing), if any; while there is one, no further
// version can be uploaded.
// ComparisonBlockers (phase 4): when a version waits to be compared (Uploaded or Failed), the unresolved decisions of earlier
// versions that must be made first (SrsComparisonGate); empty when it can be compared.
public record SrsDocumentVersionsResponse(
    Guid DocumentId,
    Guid ProjectId,
    string? DocumentName,
    Guid LatestComparedVersionId,
    int LatestComparedVersionNumber,
    Guid ActiveBaselineVersionId,
    int ActiveBaselineVersionNumber,
    Guid? PendingVersionId,
    IReadOnlyList<SrsVersionResponse> Versions,
    IReadOnlyList<SrsComparisonBlocker> ComparisonBlockers);

// Status null = version 1 (the baseline, processed by the normal pipeline). Original*: the kept PDF/DOCX, if
// any (a pasted source and a TXT upload have none - their text is the document). Sha256 identifies the file.
public record SrsVersionResponse(
    Guid SourceId,
    int VersionNumber,
    string? FileName,
    RequirementSourceType SourceType,
    string? OriginalFormat,
    long? OriginalLength,
    string? Sha256,
    int TextLength,
    string CreatedByUserId,
    DateTime CreatedAt,
    SrsVersionStatus? Status,
    string? StatusNote,
    string? StatusChangedByUserId,
    DateTime? StatusChangedAt,
    bool IsLatestCompared,
    bool IsActiveBaseline,
    SrsReviewSummary? Review);

public record WithdrawSrsVersionRequest(string? Reason);
