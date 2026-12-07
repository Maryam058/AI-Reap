using AiReap.Domain.Enums;

namespace AiReap.Domain.Entities;

// §6 — raw input, retained verbatim forever. Never overwritten by AI-generated content,
// and deliberately not an Artifact: it doesn't go through the approval/versioning workflow.
public class RequirementSource
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public Project? Project { get; set; }

    public RequirementSourceType SourceType { get; set; }
    public string RawText { get; set; } = string.Empty;
    public string? OriginalFileName { get; set; }

    public string CreatedByUserId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }

    // SRS versions (SrsVersionService). A source with DocumentGroupId null is version 1 of its own document -
    // every source uploaded the ordinary way, and every source that existed before versions, so no existing
    // row is changed. A later version (V2, V3, ...) is a new source whose DocumentGroupId is the version-1
    // source's Id, with VersionNumber 2, 3, ... and a ProcessingStatus. Earlier versions are never changed
    // or deleted when a later one is uploaded: each keeps its own text, original file and artifacts.
    public Guid? DocumentGroupId { get; set; }
    public int? VersionNumber { get; set; }
    public SrsVersionStatus? ProcessingStatus { get; set; }
    // Why the status last changed (a processing error, or a withdrawal reason), who changed it (null when the
    // system did), and when.
    public string? ProcessingError { get; set; }
    public string? ProcessingStatusChangedByUserId { get; set; }
    public DateTime? ProcessingStatusChangedAt { get; set; }

    // Written with Processed (SrsVersionProcessingService): what extraction left out on purpose (items not stated,
    // suggestions ignored, repeats), the model and prompt version, as JSON. Null before processing completed.
    public string? ProcessingSummaryJson { get; set; }
}
