using System.Text.Json;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;

namespace AiReap.Application.Artifacts;

// Whether a functional requirement is covered by an acceptance criterion the requirement source states
// (ArtifactType.RequirementAcceptanceCriterion: extracted from the SRS, or an accepted AI suggestion).
// A criterion counts when it is neither rejected nor retired and its CoversSourceIds include one of the
// FR's SourceIds (trimmed, case ignored). The same rule as the Analysis "Generate Missing Acceptance
// Criteria" planner (web/src/lib/bulkAcceptanceCriteria.ts, statedCoverage) - keep the two in step. Used by
// the lifecycle exit checks (story chain, fully traced) and by the acceptance-criteria prompt context.
public static class StatedCriteriaCoverage
{
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    // A stated criterion that counts as coverage: the requirement-level type, and not rejected or retired.
    public static bool Counts(Artifact criterion) =>
        criterion.ArtifactType == ArtifactType.RequirementAcceptanceCriterion && !ArtifactStatusTransitions.IsInactive(criterion.Status);

    // The source IDs covered by the criteria that count; other artifacts in the list are ignored.
    public static HashSet<string> CoveredSourceIds(IEnumerable<Artifact> artifacts)
    {
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var criterion in artifacts.Where(Counts))
        {
            foreach (var id in Read<RequirementAcceptanceCriterionPayload>(criterion.DataJson)?.CoversSourceIds ?? [])
            {
                if (!string.IsNullOrWhiteSpace(id)) covered.Add(id.Trim());
            }
        }

        return covered;
    }

    // The FR's own source IDs (FunctionalRequirementPayload.SourceIds), trimmed, blanks left out.
    public static IReadOnlyList<string> SourceIdsOf(Artifact functionalRequirement) =>
        (Read<FunctionalRequirementPayload>(functionalRequirement.DataJson)?.SourceIds ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .ToList();

    // True when one of the FR's source IDs is in `coveredSourceIds` (from CoveredSourceIds).
    public static bool Covers(Artifact functionalRequirement, IReadOnlySet<string> coveredSourceIds) =>
        coveredSourceIds.Count > 0 && SourceIdsOf(functionalRequirement).Any(coveredSourceIds.Contains);

    // True when a criterion that counts, among `statedCriteria`, covers one of the FR's source IDs.
    public static bool Covers(Artifact functionalRequirement, IEnumerable<Artifact> statedCriteria) =>
        Covers(functionalRequirement, CoveredSourceIds(statedCriteria));

    // A payload that cannot be read covers nothing (and is never an error for the caller).
    private static T? Read<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, ReadOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
