using System.Text.Json;
using System.Text.RegularExpressions;
using AiReap.Application.Artifacts;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Application.Persistence;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace AiReap.Application.Ai.Pipeline;

// Additional-requirements workflow, step 2 — after extraction, a deterministic look (no AI call, no write) at
// the SRS and everything extracted from it, for gaps worth offering to fill:
//   missing_acceptance  stated functional requirements no stated acceptance criterion covers (its Covers IDs);
//   nfr_gap             core quality areas (security, performance, usability, reliability, accessibility) the
//                       SRS gives reason to expect - it describes users, screens or a running service - but no
//                       extracted NFR covers, by its category, its source category or its words;
//   objective_uncovered project business objectives no extracted functional requirement is linked to.
// No gaps means none of these was found: the workspace then says the extracted requirements are ready for
// review, and nothing is offered. It never decides what to add - that is the AI generation the person may
// ask for (RequirementGenerationService.GenerateAdditionalAsync), which receives these findings.
public sealed record RequirementGap(string Kind, string Title, string Detail, IReadOnlyList<string> RelatedIds);

public static class RequirementGapAnalysis
{
    public const string MissingAcceptance = "missing_acceptance", NfrGap = "nfr_gap", ObjectiveUncovered = "objective_uncovered";

    // An extracted functional requirement as the analysis needs it: the source IDs it stands for (OriginalId
    // first, then its sourceIds); none for one stated without an ID.
    public sealed record FunctionalInput(string Code, IReadOnlyList<string> SourceIds);

    // An extracted (or accepted) NFR: its normalised category, the category the source writes, and its words.
    public sealed record NonFunctionalInput(string? Category, string? OriginalCategory, string Text);

    // A project business objective and whether any functional requirement of this source is linked to it.
    public sealed record ObjectiveInput(string Code, string Title, bool Linked);

    // Quality area -> the NFR categories that cover it, words in an NFR that cover it, and words in the SRS
    // that make it relevant. Usability and accessibility share the Usability category, so accessibility is
    // only covered by its own words or source category.
    private sealed record QualityArea(string Name, string[] Categories, Regex CoveredBy, Regex RelevantWhen);

    private static Regex Words(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex Interactive = Words(@"\b(user|users|screen|page|form|button|browser|web|display|dashboard|ui|interface)\b");

    private static readonly QualityArea[] Areas =
    [
        new("Security", ["Security"],
            Words(@"\b(secur|authori[sz]|authenticat|password|login|log in|sign in|permission|access control|encrypt|escap|xss|injection)"),
            Words(@"\b(user|users|login|log in|sign in|account|role|personal|patient|customer|password|data)\b")),
        new("Performance", ["Performance"],
            Words(@"\b(perform|respon(se|d)|latency|load(s|ing)? (in|within)|within \d|under \d|\d+(\.\d+)?\s?(ms|s|sec|seconds?)\b|throughput|fast)"),
            Interactive),
        new("Usability", ["Usability"],
            Words(@"\b(usab|user[- ]friendly|intuitive|consisten|layout|responsive|readab|look and feel|navigation)"),
            Interactive),
        new("Reliability / availability", ["Availability"],
            Words(@"\b(availab|uptime|reliab|recover|backup|fail(ure|over)?|resilien|offline|error handling|retry)"),
            Words(@"\b(server|service|online|web|api|database|save|saves|saved|store|stored)\b")),
        new("Accessibility", [],
            Words(@"\b(accessib|wcag|screen reader|keyboard|contrast|aria|alt text)"),
            Interactive),
    ];

    public static IReadOnlyList<RequirementGap> Analyze(
        string? sourceText,
        IReadOnlyList<FunctionalInput> functional,
        IReadOnlyList<NonFunctionalInput> nonFunctional,
        IEnumerable<string> coveredByAcceptance,
        IReadOnlyList<ObjectiveInput> objectives)
    {
        var gaps = new List<RequirementGap>();
        var text = sourceText ?? string.Empty;

        // 1. Stated FRs no stated acceptance criterion verifies.
        var covered = coveredByAcceptance.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var uncovered = functional
            .Where(f => !f.SourceIds.Any(covered.Contains))
            .Select(f => f.SourceIds.FirstOrDefault() ?? f.Code)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (uncovered.Count > 0)
        {
            gaps.Add(new RequirementGap(
                MissingAcceptance,
                uncovered.Count == functional.Count
                    ? "No acceptance criteria are stated for the functional requirements"
                    : $"{uncovered.Count} of {functional.Count} functional requirements have no acceptance criterion",
                covered.Count == 0
                    ? "The SRS states no acceptance criteria that cover its functional requirements, so none of them can be verified as written."
                    : "No acceptance criterion in the SRS lists these requirements in its Covers column.",
                uncovered));
        }

        // 2. Quality areas the SRS gives reason to expect that no NFR covers.
        if (text.Length > 0)
        {
            foreach (var area in Areas)
            {
                if (!area.RelevantWhen.IsMatch(text)) continue;
                var isCovered = nonFunctional.Any(n =>
                    (n.Category is { } c && area.Categories.Contains(c, StringComparer.OrdinalIgnoreCase))
                    || (n.OriginalCategory is { } o && (area.CoveredBy.IsMatch(o) || area.Categories.Contains(NfrCategoryMap.Normalize(o) ?? string.Empty, StringComparer.OrdinalIgnoreCase)))
                    || area.CoveredBy.IsMatch(n.Text));
                if (isCovered) continue;
                gaps.Add(new RequirementGap(
                    NfrGap,
                    $"No {area.Name.ToLowerInvariant()} requirement",
                    nonFunctional.Count == 0
                        ? $"The SRS states no non-functional requirements, so nothing says how the system should behave for {area.Name.ToLowerInvariant()}."
                        : $"None of the {nonFunctional.Count} extracted non-functional requirements covers {area.Name.ToLowerInvariant()}.",
                    []));
            }
        }

        // 3. Business objectives no extracted FR is linked to.
        var unlinked = objectives.Where(o => !o.Linked).ToList();
        if (unlinked.Count > 0 && functional.Count > 0)
        {
            gaps.Add(new RequirementGap(
                ObjectiveUncovered,
                unlinked.Count == 1 ? "1 business objective has no linked functional requirement" : $"{unlinked.Count} business objectives have no linked functional requirement",
                string.Join("; ", unlinked.Take(5).Select(o => $"{o.Code} {o.Title}")) + (unlinked.Count > 5 ? "; …" : string.Empty),
                unlinked.Select(o => o.Code).ToList()));
        }

        return gaps;
    }

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    // The analysis over what is saved for the source now (read-only): the stated FRs (not rejected, not added
    // from an accepted suggestion), every NFR that is not rejected, the Covers IDs of every acceptance criterion
    // that is not rejected, and the project's business objectives with whether an FR of this source links to one.
    public static async Task<IReadOnlyList<RequirementGap>> ForSourceAsync(IAiReapDbContext db, RequirementSource source, CancellationToken cancellationToken)
    {
        var rows = await db.Artifacts.AsNoTracking()
            .Where(a => a.RequirementSourceId == source.Id && a.Status != ArtifactStatus.Rejected && a.Status != ArtifactStatus.Retired
                        && (a.ArtifactType == ArtifactType.FunctionalRequirement || a.ArtifactType == ArtifactType.NonFunctionalRequirement
                            || a.ArtifactType == ArtifactType.RequirementAcceptanceCriterion))
            .Select(a => new { a.Id, a.Code, a.Title, a.ArtifactType, a.DataJson })
            .ToListAsync(cancellationToken);

        var functional = new List<FunctionalInput>();
        var frIds = new List<Guid>();
        var nonFunctional = new List<NonFunctionalInput>();
        var covered = new List<string>();
        foreach (var row in rows)
        {
            switch (row.ArtifactType)
            {
                case ArtifactType.FunctionalRequirement:
                    frIds.Add(row.Id);
                    var fr = Read<FunctionalRequirementPayload>(row.DataJson) ?? new FunctionalRequirementPayload();
                    if (fr.Provenance == RequirementProvenanceFields.AcceptedSuggestion) break;
                    functional.Add(new FunctionalInput(row.Code, (fr.SourceIds ?? []).Prepend(fr.OriginalId)
                        .Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
                    break;
                case ArtifactType.NonFunctionalRequirement:
                    var nfr = Read<NonFunctionalRequirementPayload>(row.DataJson) ?? new NonFunctionalRequirementPayload();
                    nonFunctional.Add(new NonFunctionalInput(nfr.Category, nfr.OriginalCategory, $"{row.Title} {nfr.Description} {nfr.OriginalText} {nfr.TargetValue}"));
                    break;
                default:
                    var ac = Read<RequirementAcceptanceCriterionPayload>(row.DataJson) ?? new RequirementAcceptanceCriterionPayload();
                    covered.AddRange(ac.CoversSourceIds ?? []);
                    break;
            }
        }

        var objectiveRows = await db.Artifacts.AsNoTracking()
            .Where(a => a.ProjectId == source.ProjectId && a.ArtifactType == ArtifactType.BusinessObjective && a.Status != ArtifactStatus.Rejected && a.Status != ArtifactStatus.Retired)
            .Select(a => new { a.Id, a.Code, a.Title })
            .ToListAsync(cancellationToken);
        var linked = objectiveRows.Count == 0 || frIds.Count == 0
            ? []
            : (await db.ArtifactRelationships.AsNoTracking()
                .Where(r => r.RelationshipType == RelationshipType.DerivedFrom && frIds.Contains(r.SourceArtifactId))
                .Select(r => r.TargetArtifactId)
                .ToListAsync(cancellationToken)).ToHashSet();
        var objectives = objectiveRows.OrderBy(o => o.Code, StringComparer.Ordinal)
            .Select(o => new ObjectiveInput(o.Code, o.Title, linked.Contains(o.Id)))
            .ToList();

        return Analyze(source.RawText, functional, nonFunctional, covered, objectives);
    }

    private static T? Read<T>(string json) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, ReadOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The findings as plain lines for the generation prompt (codes and IDs only as the SRS writes them).
    public static string PromptLines(IReadOnlyList<RequirementGap> gaps) => gaps.Count == 0
        ? "- None found by the deterministic checks; suggest only what is clearly missing, or nothing."
        : string.Join("\n", gaps.Select(g =>
            $"- {g.Kind}: {g.Title}" + (g.RelatedIds.Count == 0 ? string.Empty : $" ({string.Join(", ", g.RelatedIds.Take(40))}{(g.RelatedIds.Count > 40 ? ", …" : string.Empty)})")));
}
