namespace AiReap.Domain.Enums;

// All stored as int; values are fixed.

// What a staged item is, as the document files it.
public enum StagedRequirementKind
{
    Functional = 0,
    NonFunctional = 1,
    AcceptanceCriterion = 2
}

// How a requirement of a later SRS version relates to the project's existing requirements (ADR-004, phase 2).
public enum RequirementChangeKind
{
    // The same requirement (same ID, or the same words): nothing to change.
    Unchanged = 0,

    // The same requirement (same ID) with a meaningful change: a revision to review.
    Modified = 1,

    // Not in the project: a proposal to review.
    New = 2,

    // In an earlier version of this document, not in this one: a retirement to review.
    Removed = 3,

    // Similar to an existing requirement, but not reliably the same: a person decides.
    Uncertain = 4
}

// Where a change stands in the BA review (ADR-004 phase 3). Processing writes Pending, or NotRequired for an Unchanged
// item that needs no confirmation (no ID change). Decisions move it on; Accepted, Rejected and Superseded are final.
//   Pending -> Accepted | Rejected | ModificationRequested | RetirementProposed (Removed only)
//   ModificationRequested -> Accepted | Rejected | RetirementProposed (Removed only)
//   RetirementProposed -> Accepted (retirement approved: the artifact is Retired) | Rejected (the artifact stays)
//   Superseded: kept for stored values only. Since phase 4 a later version is not compared while any change here is open,
//   and open changes are never closed automatically, so nothing writes it.
public enum ChangeReviewStatus
{
    Pending = 0,
    Accepted = 1,
    Rejected = 2,
    ModificationRequested = 3,
    NotRequired = 4,
    Superseded = 5,
    RetirementProposed = 6
}

// One recorded decision on a change (SrsChangeDecision). Never updated or deleted.
public enum SrsChangeDecisionKind
{
    // BA: take the change into the project (New -> a draft requirement; Modified / a matched Uncertain item -> a revision
    // under review; an ID change -> the new ID recorded). For Removed, Accept proposes the retirement (RetirementProposed).
    Accept = 0,
    Reject = 1,
    RequestModification = 2,

    // Reviewer (not the proposer, not the requirement's author): the second step of a retirement.
    ApproveRetirement = 3,
    RejectRetirement = 4,

    // Formerly recorded by the system when a later version was compared while this change was open. Not written since phase 4.
    Supersede = 5
}

// How an accepted Uncertain item is taken in: as the candidate the BA names (a revision of it), or as a new requirement.
public enum SrsChangeResolution
{
    Default = 0,
    MatchCandidate = 1,
    AddAsNew = 2
}
