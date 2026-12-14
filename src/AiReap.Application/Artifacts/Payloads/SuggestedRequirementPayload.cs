using System.Text.Json.Serialization;

namespace AiReap.Application.Artifacts.Payloads;

// ArtifactType.SuggestedRequirement — an FR or NFR the AI proposes because the source appears to leave
// a gap (RequirementGeneration-v5). It is NOT a project requirement: no FR/NFR query sees it, so it never
// feeds coverage, conflicts, stories, design, tasks or tests. A person accepts it (which creates a
// separate FR/NFR in Draft, still to be reviewed and approved as usual) or rejects it
// (SuggestedRequirementService). Artifact.Status: AiGenerated = awaiting a decision, Approved = accepted,
// Rejected = rejected; only that service sets the last two.
//
// Content fields (title, description, FR/NFR fields) are editable until a decision. The rationale
// (Reason, GapType, RelatedSourceIds, BusinessObjectiveCodes, Overlaps), the evidence and the decision
// are server-owned (SuggestedRequirementService.KeepOnEdit).
public class SuggestedRequirementPayload
{
    // v6 — AcceptanceCriterion: a suggested requirement-level acceptance criterion; RelatedSourceIds are the
    // requirements it would verify, and accepting it creates a RequirementAcceptanceCriterion.
    public const string Functional = "Functional", NonFunctional = "NonFunctional", AcceptanceCriterion = "AcceptanceCriterion";

    // Gap kinds (the model's, normalised; anything else is "missing_capability"). "derived" and
    // "assumption" are set by the server for a requirement the model listed as stated but classified as
    // inferred from the source or depending on an unanswered question (RequirementGenerationService).
    public static readonly IReadOnlyList<string> GapTypes =
    [
        "missing_capability", "nfr_gap", "missing_acceptance", "incomplete", "untestable", "ambiguous", "conflicting", "objective_implied",
        "derived", "assumption", ProposedInSource
    ];

    // "Proposed in the SRS (not built)": an item the source itself lists as proposed and not yet built (an SRS
    // "Needed for production" column). Not an AI suggestion: its words are the source's (OriginalText,
    // OriginalPassage), it is set only by the server (extraction, RequirementExtraction.IsProposed, or a data
    // correction that moved a wrongly extracted FR/NFR - MovedFrom), and it is counted and shown apart from AI
    // suggestions. Accepting it still creates a separate FR/NFR in Draft, as for any suggestion.
    public const string ProposedInSource = "proposed_in_source";
    public const string SrsProposedProvenance = "srs_proposed";

    public bool IsProposedInSource => string.Equals(GapType, ProposedInSource, StringComparison.OrdinalIgnoreCase);

    public string RequirementType { get; set; } = Functional;

    // The suggested requirement.
    public string? Description { get; set; }
    public string? Actor { get; set; }
    public string? Preconditions { get; set; }
    public string? Inputs { get; set; }
    public string? Processing { get; set; }
    public string? ExpectedResult { get; set; }
    public string? Category { get; set; }
    public string? TargetValue { get; set; }

    // Why it is suggested - the AI's recommendation, never a statement of the source.
    public string Reason { get; set; } = string.Empty;
    public string GapType { get; set; } = "missing_capability";

    // What supports it: source requirement IDs the gap concerns (only IDs written in the source are
    // kept), the business objectives it serves (only known codes are kept), the clarifications it
    // depends on, and verbatim quotes checked by the server (RequirementEvidence) - the part that the
    // source or a clarification answer actually says.
    public List<string> RelatedSourceIds { get; set; } = new();
    public List<string> BusinessObjectiveCodes { get; set; } = new();
    public List<string> AssumedClarifications { get; set; } = new();
    public string? RequirementOrigin { get; set; }
    public List<EvidenceQuotePayload> Evidence { get; set; } = new();
    public string? EvidenceStatus { get; set; }
    public string? EvidenceCheck { get; set; }

    // Saved requirements that already cover part of it (RequirementOverlap): shown so a reviewer can
    // decide whether it adds anything. A suggestion covered outright is never saved.
    public List<SuggestionOverlapPayload> Overlaps { get; set; } = new();

    // "Already covered": requirements that, at generation, were found to say the same thing - by wording
    // (RequirementOverlap) or by meaning (SemanticSimilarity, CoverageBasis "meaning"). Such a suggestion is
    // kept for review, shown apart; a person may dismiss it (reject) or accept it anyway. Empty otherwise.
    public List<SuggestionOverlapPayload> CoveredBy { get; set; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CoverageBasis { get; set; }

    // The decision: null while pending, else "accepted" | "rejected".
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Decision { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DecisionReason { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DecidedByUserId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? DecidedAt { get; set; }

    // ---- proposed in the source (GapType proposed_in_source); null on AI suggestions ----

    // "srs_proposed" for an item the source proposes.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provenance { get; set; }

    // The source's own words for it, and where they are (line range, section heading), as for an extracted FR/NFR.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalText { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SourceReferencePayload? OriginalPassage { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceSection { get; set; }

    // What the source says exists today, when it states it next to the proposal ("Today" column).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CurrentState { get; set; }

    // Set when a data correction moved an artifact that had been extracted as an FR/NFR: what it was. Its earlier
    // versions stay in its history.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MovedFromPayload? MovedFrom { get; set; }

    // The FR/NFR created when it was accepted.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? AcceptedArtifactId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AcceptedArtifactCode { get; set; }
}

// A saved requirement that covers part of a suggestion: its code, the source ID it was extracted from
// (if any), its title, and how similar the two are (0-1, RequirementOverlap.Similarity).
public class SuggestionOverlapPayload
{
    public string Code { get; set; } = string.Empty;
    public string? SourceId { get; set; }
    public string Title { get; set; } = string.Empty;
    public double Similarity { get; set; }

    // How it was matched: "wording" (shared content words) or "meaning" (embedding cosine).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Basis { get; set; }
}

// What a proposed item was before a data correction moved it: its code, artifact type and version at the time.
public class MovedFromPayload
{
    public string Code { get; set; } = string.Empty;
    public string ArtifactType { get; set; } = string.Empty;
    public int Version { get; set; }
}
