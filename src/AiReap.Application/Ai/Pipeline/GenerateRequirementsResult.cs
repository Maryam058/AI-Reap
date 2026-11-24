using AiReap.Application.Artifacts;

namespace AiReap.Application.Ai.Pipeline;

public record GenerateRequirementsResult(
    IReadOnlyList<ArtifactResponse> FunctionalRequirements,
    IReadOnlyList<ArtifactResponse> NonFunctionalRequirements,
    // Generated requirements not saved because the same requirement already exists for this source
    // (ArtifactFingerprints, or - v5 - its source ID or source words already extracted): a retry or a
    // re-run never duplicates.
    int SkippedDuplicates = 0,
    // P0-4 — the source's requirement IDs no saved, non-rejected requirement cites, counted after
    // this save (so including requirements saved earlier). Also GET .../source-id-coverage.
    SourceIdCoverage? SourceIdCoverage = null,
    // P0-7 — whole or split, clarifications, models, and the evidence counts of the requirements this
    // run created. Response-only; coverage stays in SourceIdCoverage.
    RequirementCompleteness? Completeness = null)
{
    // v5 — AI-suggested requirements this run saved, apart from the requirements above
    // (ArtifactType.SuggestedRequirement): none of them is a requirement until a person accepts it.
    public IReadOnlyList<ArtifactResponse> SuggestedRequirements { get; init; } = [];

    // Suggestions not saved: already suggested before (in any status, so a rejected one is not offered
    // again), or over the per-run limits.
    public int SkippedSuggestions { get; init; }

    // Of SuggestedRequirements, how many an existing requirement already covers (saved, shown apart).
    public int CoveredSuggestions { get; init; }

    // How suggestions were compared with the requirements: "wording", or "wording and meaning (<model>)".
    public string? SuggestionComparison { get; init; }
}
