using AiReap.Application.Artifacts;

namespace AiReap.Application.Ai.Pipeline;

// §12/§13 — user stories derived from a requirement source's functional requirements,
// and acceptance criteria derived from a specific user story. Both link back through
// ArtifactRelationship(DerivedFrom) for traceability (§21).
public interface IUserStoryService
{
    Task<IReadOnlyList<ArtifactResponse>> GenerateStoriesAsync(Guid requirementSourceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ArtifactResponse>?> GenerateAcceptanceCriteriaAsync(Guid userStoryArtifactId, CancellationToken cancellationToken = default);

    // Bulk generation: with onlyIfMissing, a story that already has acceptance criteria is left alone (no AI
    // call, an empty result), so a retried or overlapping bulk run never adds a second set.
    Task<IReadOnlyList<ArtifactResponse>?> GenerateAcceptanceCriteriaAsync(Guid userStoryArtifactId, bool onlyIfMissing, CancellationToken cancellationToken = default);

    // ADR-004 phase 4 incremental generation: user stories for ONE functional requirement (new or revised in an SRS version),
    // each linked to it. A requirement that already has a story (not rejected or retired) is left alone: no AI call, an
    // empty result, so a retried or repeated request never adds a second set. Null when the id is not an FR.
    Task<IReadOnlyList<ArtifactResponse>?> GenerateStoriesForRequirementAsync(Guid functionalRequirementId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This user story service does not generate stories for a single requirement.");
}
