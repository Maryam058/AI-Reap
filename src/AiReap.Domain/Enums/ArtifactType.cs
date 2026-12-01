namespace AiReap.Domain.Enums;

// See docs/architecture/ADR-002-data-model.md — one Artifact table, discriminated by this enum,
// replaces a separate table per SDLC concept (§29).
public enum ArtifactType
{
    FunctionalRequirement,
    NonFunctionalRequirement,
    BusinessRule,
    UserStory,
    AcceptanceCriterion,
    ClarificationQuestion,
    DesignArtifact,
    ApiSpecification,
    DataEntity,
    ImplementationTask,
    TestCase,
    // §21 — head of the traceability chain; seeded from Project.Objectives. Appended: stored as int.
    BusinessObjective,
    // An FR or NFR the AI proposes to fill a gap in the source (RequirementGeneration-v5). Kept apart
    // from the project's requirements - every FR/NFR query leaves it out - until a person accepts it,
    // which creates a separate FR/NFR artifact (SuggestedRequirementService). Appended: stored as int.
    SuggestedRequirement,
    // An acceptance criterion at the requirement level: one the requirement source states (extracted with
    // its own ID, words and Covers IDs - RequirementGeneration-v6), or an AI-suggested one a person accepted.
    // Kept apart from AcceptanceCriterion, which is a Given/When/Then criterion generated for a user story.
    // Appended: stored as int, so no migration.
    RequirementAcceptanceCriterion
}
