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
    // v6 — acceptance criteria the source states, extracted by this run (RequirementAcceptanceCriterion):
    // never FR/NFR and never user-story criteria. Skipped: already extracted for this source. Unsaved: listed
    // by the model but not verifiable in the source, or naming an ID the source files as a requirement.
    // ListedAsRequirements: FR/NFR the model listed whose own ID is an acceptance criterion in the source,
    // saved as criteria instead.
    public IReadOnlyList<ArtifactResponse> AcceptanceCriteria { get; init; } = [];
    public int SkippedAcceptanceCriteria { get; init; }
    public int UnsavedAcceptanceCriteria { get; init; }
    public int AcceptanceCriteriaListedAsRequirements { get; init; }

    // Items the source lists as proposed and not built, saved by this run as "Proposed in the SRS (not built)"
    // (SuggestedRequirement, gap type proposed_in_source) - never as FR/NFR, never counted as AI suggestions.
    public IReadOnlyList<ArtifactResponse> ProposedInSource { get; init; } = [];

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

    // v7 — extraction never generates: SuggestedRequirements is always empty for an extraction run. Items the
    // model listed that the source does not state (inferred, or assumed) are not saved; this counts them.
    public int NotStatedItems { get; init; }
}

// Additional-requirements workflow — the result of generating missing requirements on a person's request
// (RequirementGenerationService.GenerateAdditionalAsync): the suggestions saved (SuggestedRequirement, never
// requirements), how many were not saved because they repeat an earlier suggestion or pass the limits, how
// many an extracted requirement already covers (saved apart), and the gap findings the model was given.
public record GenerateAdditionalRequirementsResult(
    IReadOnlyList<ArtifactResponse> SuggestedRequirements,
    int SkippedSuggestions,
    int CoveredSuggestions,
    string SuggestionComparison,
    IReadOnlyList<RequirementGap> Gaps);
