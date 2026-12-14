using System.Text.Json.Serialization;

namespace AiReap.Application.Artifacts.Payloads;

// ArtifactType.RequirementAcceptanceCriterion — an acceptance criterion at the requirement level:
//   Provenance "srs"                  stated in the requirement source and extracted as written
//                                     (RequirementGeneration-v6): OriginalId ("AC-04"), OriginalText (verbatim),
//                                     Covers (the Covers cell as written, "GUI-VS-01–03, 14") and
//                                     CoversSourceIds (those IDs expanded, only IDs the source defines);
//                                     A Given / When / Then table row imported without AI (StatedCriteriaTableImport)
//                                     also carries Given, When and Then, each cell word for word (content, like
//                                     Description: editable, every edit versioned);
//   Provenance "accepted_suggestion"  an AI-suggested criterion a person accepted (SuggestedFromId/Code).
// Never a user-story criterion (ArtifactType.AcceptanceCriterion, Given/When/Then), and never an FR/NFR.
// Provenance, the Original* fields, Covers and CoversSourceIds are server-owned (RequirementProvenanceFields).
public class RequirementAcceptanceCriterionPayload
{
    // The criterion; for an extracted one, its source words.
    public string? Description { get; set; }

    // The source ID it is (OriginalId), so source-ID coverage counts it (SourceIdCoverage).
    public List<string> SourceIds { get; set; } = new();

    public List<string> CoversSourceIds { get; set; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Covers { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceSection { get; set; }

    public string? RequirementOrigin { get; set; }
    public List<EvidenceQuotePayload> Evidence { get; set; } = new();
    public string? EvidenceStatus { get; set; }
    public string? EvidenceCheck { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provenance { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalText { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SourceReferencePayload? OriginalPassage { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SuggestedFromId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SuggestedFromCode { get; set; }

    // A criterion the source writes as a Given / When / Then table row (StatedCriteriaTableImport): each cell word
    // for word as the source writes it. Absent for a criterion stated in one sentence.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Given { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? When { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Then { get; set; }
}
