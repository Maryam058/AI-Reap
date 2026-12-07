using System.Text.Json;
using System.Text.Json.Nodes;
using AiReap.Domain.Enums;

namespace AiReap.Application.Artifacts;

// RequirementGeneration-v5 — where a saved FR/NFR came from, kept with it for traceability:
//   Provenance         "srs"                 extracted from a requirement the source states
//                      "clarification"       stated in an answered clarification question
//                      "accepted_suggestion" an AI suggestion a person accepted (SuggestedFromId/Code)
//   OriginalId         the source's own identifier for it ("FR-PDE-07"), as written there
//   OriginalText       the source's own words for it, verbatim (a passage of the stored source)
//   OriginalPriority   the priority exactly as the source writes it ("Must", "P1")
//   OriginalPassage    where that text is in the source, for opening the source viewer at it
//
// Server-owned: a human edit can change the requirement's content but never where it came from, so
// whatever the client sends for these keys is replaced by the previous version's values. OriginalText
// and OriginalPassage are source text, withheld from callers who may not read raw sources
// (RequirementEvidenceFields.RedactForRestrictedCaller). Stored keys may be PascalCase (generation) or
// camelCase (edits); lookups ignore case.
public static class RequirementProvenanceFields
{
    public const string Srs = "srs", Clarification = "clarification", AcceptedSuggestion = "accepted_suggestion";

    // v6 adds OriginalCategory (NFR) and, for requirement-level acceptance criteria, Covers / CoversSourceIds. ADR-004
    // phase 3 adds SrsVersionChange: the SRS version change the current content was taken from.
    private static readonly string[] Keys =
    [
        "Provenance", "OriginalId", "OriginalText", "OriginalPriority", "OriginalPassage", "SuggestedFromId", "SuggestedFromCode",
        "OriginalCategory", "Covers", "CoversSourceIds", "SrsVersionChange"
    ];

    public static readonly IReadOnlyList<string> SourceTextKeys = ["OriginalText", "OriginalPassage"];

    public static bool Applies(ArtifactType type) =>
        type is ArtifactType.FunctionalRequirement or ArtifactType.NonFunctionalRequirement or ArtifactType.RequirementAcceptanceCriterion;

    // Whether this edit touches provenance at all: the previous version has some, or the client sent some.
    public static bool Involved(string previousJson, JsonObject edited) =>
        Keys.Any(k => Lookup(ParseObject(previousJson), k) is not null || Lookup(edited, k) is not null);

    // The edited payload with the provenance keys as they were. Mutates and returns it.
    public static JsonObject KeepOnEdit(string previousJson, JsonObject edited)
    {
        var previous = ParseObject(previousJson);
        foreach (var key in Keys)
        {
            Remove(edited, key);
            if (Lookup(previous, key) is { } value) edited[ActualKey(previous, key)] = value.DeepClone();
        }

        return edited;
    }

    // A payload as an AI prompt should see it (quality, conflict detection embed DataJson): without the
    // provenance keys, which are bookkeeping for people (and the source passage), so those prompts are the
    // size they were before v5. Anything that is not a JSON object is returned unchanged.
    public static string WithoutProvenance(string dataJson)
    {
        JsonObject? payload;
        try
        {
            payload = JsonNode.Parse(dataJson) as JsonObject;
        }
        catch (JsonException)
        {
            return dataJson;
        }

        if (payload is null || !Keys.Any(k => Lookup(payload, k) is not null))
        {
            return dataJson;
        }

        foreach (var key in Keys)
        {
            Remove(payload, key);
        }

        return payload.ToJsonString();
    }

    // Removes the source-text keys; true if any was present.
    internal static bool RemoveSourceText(JsonObject payload)
    {
        var removed = false;
        foreach (var key in SourceTextKeys)
        {
            if (Lookup(payload, key) is null) continue;
            Remove(payload, key);
            removed = true;
        }

        return removed;
    }

    private static JsonObject ParseObject(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private static string ActualKey(JsonObject payload, string key) =>
        payload.First(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Key;

    private static void Remove(JsonObject payload, string key)
    {
        foreach (var k in payload.Select(kv => kv.Key).Where(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            payload.Remove(k);
        }
    }

    private static JsonNode? Lookup(JsonObject payload, string key) =>
        payload.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;
}
