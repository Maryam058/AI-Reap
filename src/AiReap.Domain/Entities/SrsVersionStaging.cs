using AiReap.Domain.Enums;

namespace AiReap.Domain.Entities;

// SRS version processing (ADR-004, phase 2): what a later version of an SRS document states, extracted into STAGING.
// Never an Artifact: nothing here is a project requirement until a person reviews the change it belongs to (phase 3).
// Written once, in the same save that marks the version Processed, and never updated by processing: a version is
// processed at most once successfully, so there is nothing to merge or overwrite.
public class SrsStagedRequirement
{
    public Guid Id { get; set; }

    // The later version (a RequirementSource with DocumentGroupId set) this was extracted from, and its project.
    public Guid VersionSourceId { get; set; }
    public Guid ProjectId { get; set; }

    public StagedRequirementKind Kind { get; set; }

    // Unique per version: "id:<ORIGINAL-ID>" or, for an item the document gives no ID, "text:<hash of its words>".
    public string StagingKey { get; set; } = string.Empty;

    // As the document states it: its own ID, verbatim words, priority and category (NFR), and the section it sits in.
    public string? OriginalId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? OriginalText { get; set; }
    public string? OriginalPriority { get; set; }
    public string? Category { get; set; }
    public string? SourceSection { get; set; }

    // The FR / NFR / requirement-level AC payload exactly as extraction would have saved it (provenance, original
    // words and passage, evidence and its checked status), so a reviewed change can later create or revise an artifact
    // from it without extracting again.
    public string PayloadJson { get; set; } = "{}";
    public string? EvidenceStatus { get; set; }

    // Extraction-only extras not in the payload (the model's priority word, objective codes), as JSON.
    public string? ExtrasJson { get; set; }

    public DateTime CreatedAt { get; set; }
}

// One classified difference between a later version and the project's existing requirements. Created by processing;
// reviewed by a Business Analyst in phase 3 (SrsChangeReviewService). Not an approval of anything: an accepted change
// creates a draft requirement or a revision under review, which the normal approval workflow then decides.
public class SrsRequirementChange
{
    public Guid Id { get; set; }
    public Guid VersionSourceId { get; set; }
    public Guid ProjectId { get; set; }

    public RequirementChangeKind Kind { get; set; }

    // The staged item (null for Removed) and the existing artifact it matched (null for New and Uncertain). The artifact
    // is referenced by id and its code is copied: no foreign key, so a change record never blocks deleting a project.
    public Guid? StagedRequirementId { get; set; }
    public Guid? ExistingArtifactId { get; set; }
    public string? ExistingCode { get; set; }

    // How the match was made: "id" (same source ID), "wording" (same words, no or a different ID), or "none".
    public string MatchBasis { get; set; } = "none";
    public double? Confidence { get; set; }

    // The source ID differs between the versions (a renumbering): suggested only, to be confirmed by a person.
    public bool IdChanged { get; set; }

    // Same ID, wording changed without a change in meaning detected (kept Unchanged, shown to the reviewer).
    public bool Reworded { get; set; }

    public string? PreviousOriginalId { get; set; }
    public string? LatestOriginalId { get; set; }
    public string? PreviousText { get; set; }
    public string? LatestText { get; set; }

    // Why it was classified so, in plain words; for Uncertain, the candidate artifacts as JSON ([{id, code, similarity}]).
    public string Explanation { get; set; } = string.Empty;
    public string? CandidatesJson { get; set; }

    // The existing artifact's CurrentVersion when the comparison was made: a decision is refused when the artifact
    // changed since (the comparison no longer describes it). Null for New / Uncertain (candidates carry their own).
    public int? ExistingArtifactVersion { get; set; }

    // A concurrency token (AiReapDbContext): every decision is saved from the status it was made on, so two decisions
    // made at the same moment cannot both succeed.
    public ChangeReviewStatus ReviewStatus { get; set; } = ChangeReviewStatus.Pending;

    // The latest decision (the full history is SrsChangeDecisions) and what it produced: the artifact created, revised or
    // retired, and its version number then. No foreign key, as for ExistingArtifactId.
    public string? DecidedByUserId { get; set; }
    public DateTime? DecidedAt { get; set; }
    public Guid? ResultArtifactId { get; set; }
    public string? ResultArtifactCode { get; set; }
    public int? ResultVersion { get; set; }

    public DateTime CreatedAt { get; set; }
}

// The audit trail of the BA review (ADR-004 phase 3): one row per decision on a change - who (user and acting role),
// when, the comment, which version and comparison it was about, and what it produced. Written in the same save as the
// decision's effect; never updated or deleted (removed only with its version, by cascade, like the change itself).
public class SrsChangeDecision
{
    public Guid Id { get; set; }
    public Guid ChangeId { get; set; }
    public Guid VersionSourceId { get; set; }
    public Guid ProjectId { get; set; }

    // The document version the comparison was of (the change's version), recorded so the row reads on its own.
    public int VersionNumber { get; set; }

    public SrsChangeDecisionKind Decision { get; set; }
    public SrsChangeResolution Resolution { get; set; }
    public Guid? CandidateArtifactId { get; set; }

    // The review status the decision was made on and the one it set.
    public ChangeReviewStatus FromStatus { get; set; }
    public ChangeReviewStatus ToStatus { get; set; }

    public string ReviewerUserId { get; set; } = string.Empty;
    public string ReviewerRole { get; set; } = string.Empty;
    public DateTime DecidedAt { get; set; }
    public string? Comment { get; set; }

    public Guid? ResultArtifactId { get; set; }
    public string? ResultArtifactCode { get; set; }
    public int? ResultVersion { get; set; }

    // The client's id for this request (idempotency): unique, so a repeated request is answered with the decision it
    // already made instead of deciding twice. Null for system rows (Supersede).
    public Guid? RequestId { get; set; }
}
