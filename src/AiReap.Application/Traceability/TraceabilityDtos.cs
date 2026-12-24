namespace AiReap.Application.Traceability;

// §21 — one row per functional requirement, rolling up everything traced to it through the
// ArtifactRelationship graph (Business Objective -> Requirement -> Story -> AC -> Design -> Task
// -> Test). A lighter-weight "matrix" than a full chain reconstruction — sufficient to answer
// "what traces back to FR-001?" without over-building a generic graph query engine.
public record TraceabilityRow(
    Guid FunctionalRequirementId,
    string FunctionalRequirementCode,
    string FunctionalRequirementTitle,
    IReadOnlyList<TraceRef> BusinessObjectives,
    IReadOnlyList<TraceRef> BusinessRules,
    IReadOnlyList<TraceRef> UserStories,
    IReadOnlyList<TraceRef> AcceptanceCriteria,
    IReadOnlyList<TraceRef> DesignArtifacts,
    IReadOnlyList<TraceRef> DataEntities,
    IReadOnlyList<TraceRef> ApiSpecifications,
    IReadOnlyList<TraceRef> ImplementationTasks,
    IReadOnlyList<TraceRef> TestCases,
    // ADR-004 phase 3: a retired requirement keeps its row and links (traceability is history), marked so it is never
    // read as active work.
    bool Retired = false);

public record TraceRef(Guid Id, string Code, string Title);

// §21 — what the FR-row matrix cannot show. An orphan is a downstream artifact with no link to the
// requirement (or story) it should trace to, so it appears in no matrix row; a generator that could not
// resolve any cited requirement code still saves the artifact, and this is where that becomes visible.
// Rejected artifacts are left out. Read-only.
public record TraceabilityGapsResponse(
    IReadOnlyList<TraceabilityOrphan> Orphans,
    IReadOnlyList<TraceRef> UntracedNonFunctionalRequirements,
    int NonFunctionalRequirementCount)
{
    // Each NFR the caller can see (not rejected) with the test cases that verify it (TestedBy), in code
    // order: the matrix has rows for functional requirements only.
    public IReadOnlyList<NfrTestCoverage> NonFunctionalTestCoverage { get; init; } = [];
}

public record LinkToRequirementRequest(Guid TargetArtifactId);

public record NfrTestCoverage(Guid Id, string Code, string Title, string? Category, IReadOnlyList<TraceRef> TestCases);

// MissingLink names the upstream link that is absent, e.g. "functional requirement".
public record TraceabilityOrphan(
    Guid Id, string Code, string Title, Domain.Enums.ArtifactType ArtifactType, Domain.Enums.ArtifactStatus Status, string MissingLink);

// §21 — each objective and the requirements that serve it; an empty list is a coverage gap.
public record BusinessObjectiveResponse(Guid Id, string Code, string Title, IReadOnlyList<TraceRef> Requirements);

public record SetBusinessObjectivesRequest(IReadOnlyList<Guid> BusinessObjectiveIds);

// §22 — advisory only; never mutates anything. Downstream artifacts grouped by whether
// they've already passed review, since those are the ones a change is most disruptive to.
public record ImpactAnalysisResult(
    Guid ArtifactId, string ArtifactCode, string ArtifactTitle,
    IReadOnlyList<ImpactedArtifact> ApprovedOrLaterDownstream,
    IReadOnlyList<ImpactedArtifact> OtherDownstream);

// Path explains how the artifact is reached, e.g. "AC-001 derived from US-001 derived from FR-001".
public record ImpactedArtifact(Guid Id, string Code, string Title, string ArtifactType, string Status, string RelationshipType, string Path = "");

public record ImpactNoticeResponse(
    Guid Id,
    Guid SourceArtifactId, string SourceArtifactCode, string SourceArtifactTitle, int SourceVersion,
    Guid AffectedArtifactId, string AffectedArtifactCode, string AffectedArtifactTitle,
    AiReap.Domain.Enums.ArtifactType AffectedArtifactType, AiReap.Domain.Enums.ArtifactStatus AffectedArtifactStatus,
    string Path, string CreatedByUserId, DateTime CreatedAt,
    string? AcknowledgedByUserId, DateTime? AcknowledgedAt, string? AcknowledgementNote);

public record AcknowledgeImpactNoticeRequest(string? Note);
