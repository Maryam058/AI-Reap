namespace AiReap.Application.Ai.Pipeline;

// §9/§10 — generates FunctionalRequirement and NonFunctionalRequirement artifacts from a
// requirement source plus whatever clarification questions have been answered so far.
public interface IRequirementGenerationService
{
    Task<GenerateRequirementsResult> GenerateAsync(Guid requirementSourceId, CancellationToken cancellationToken = default);
}

// Additional-requirements workflow — after extraction, on a person's decision: generate missing requirements
// (saved as SuggestedRequirement, never as requirements; extraction is never repeated), or record that they
// chose to continue with the extracted requirements only (nothing is generated). Both refuse (409) before
// extraction has finished or while it, or a generation, is running.
public interface IAdditionalRequirementService
{
    Task<GenerateAdditionalRequirementsResult> GenerateAdditionalAsync(Guid requirementSourceId, CancellationToken cancellationToken = default);

    Task DeclineAdditionalAsync(Guid requirementSourceId, CancellationToken cancellationToken = default);
}
