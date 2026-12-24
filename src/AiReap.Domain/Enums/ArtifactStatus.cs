namespace AiReap.Domain.Enums;

// §24 human-in-the-loop approval workflow, shared by every artifact type.
public enum ArtifactStatus
{
    AiGenerated,
    Draft,
    UnderReview,
    Approved,
    Rejected,
    Implemented,
    Verified,

    // ADR-004 phase 3: no longer a requirement of the project (removed from a later SRS version, retirement
    // approved by a reviewer). Kept with its full history and trace links; excluded from every active scope like
    // Rejected, but never reopened by a status change. Set only by the retirement workflow (SrsChangeReviewService).
    Retired
}
