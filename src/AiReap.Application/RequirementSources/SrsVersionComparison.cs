using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;

namespace AiReap.Application.RequirementSources;

// ---- extraction into staging (implemented by RequirementGenerationService: same prompt and checks as extraction) ----

public interface ISrsVersionExtractor
{
    Task<StagedExtraction> ExtractForStagingAsync(RequirementSource version, CancellationToken cancellationToken = default);
}

public sealed record StagedExtractionItem(
    StagedRequirementKind Kind, string StagingKey, string? OriginalId, string Title, string? OriginalText, string? OriginalPriority,
    string? Category, string? SourceSection, string PayloadJson, string? EvidenceStatus, string? ExtrasJson);

// What one extraction of a version produced, and what it left out on purpose (counts, for the comparison summary).
public sealed record StagedExtraction(
    IReadOnlyList<StagedExtractionItem> Items, string RawResponse, string Model, string PromptTemplateVersion,
    int NotStated, int IgnoredSuggestions, int RepeatedInDocument, int AcceptanceNotSaved, int ListedAsRequirementsMovedToCriteria)
{
    // Items the version lists as proposed and not built: never staged (so never a "New" change).
    public int ProposedInSource { get; init; }
}

public static class SrsStaging
{
    // "GUI-SH-01", "gui sh 01", "GUI–SH–01" (en dash) and "GUI‐SH‐01" are one ID.
    public static string NormalizeId(string id) =>
        Regex.Replace(id.Trim().ToUpperInvariant().Replace('–', '-').Replace('—', '-').Replace('‐', '-').Replace('‑', '-'), @"\s+", "-");

    public static string IdKey(string id) => "id:" + NormalizeId(id);

    public static string TextKey(StagedRequirementKind kind, string normalizedWords) =>
        $"text:{(int)kind}:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedWords)))[..32].ToLowerInvariant();
}

// ---- comparison (pure, deterministic) -----------------------------------------------------------------------------

// A staged item of the later version, as compared.
public sealed record ComparedStagedItem(Guid Id, StagedRequirementKind Kind, string? OriginalId, string Title, string? Text);

// An existing project requirement (FR, NFR or requirement-level AC; never an AI suggestion), as compared.
// InDocument: it was extracted from an earlier version of the same document (so its absence from the later version is a
// removal). SrsStated: it comes from what a source states (Provenance "srs"), not an accepted suggestion or clarification.
public sealed record BaselineRequirement(
    Guid ArtifactId, string Code, ArtifactType Type, ArtifactStatus Status, string? OriginalId, IReadOnlyList<string> SourceIds,
    string Title, string? OriginalText, string? Description, bool InDocument, bool SrsStated);

public sealed record ComparedChange(
    RequirementChangeKind Kind, ComparedStagedItem? Staged, BaselineRequirement? Existing, string MatchBasis, double? Confidence,
    bool IdChanged, bool Reworded, string Explanation, IReadOnlyList<(BaselineRequirement Candidate, double Similarity)> Candidates);

// Classifies every requirement of a later version against the project's existing requirements, and every existing
// requirement of the same document the later version no longer states (ADR-004, phase 2).
//
//   1. Source ID first. Same ID (normalised), compatible kind:
//        same words                                   -> Unchanged
//        a few words differ, nothing material         -> Unchanged, Reworded (shown to the reviewer)
//        material difference (numbers, must/should,
//        negation, 3+ words changed, 2+ words only
//        added or only removed, low similarity)       -> Modified
//        the existing one has no recorded source words -> Uncertain (nothing reliable to compare)
//   2. Then wording, for what is left (no ID, or an ID the project does not have), within the same kind:
//        the same words (similarity >= SameWording,
//        nothing material)                            -> Unchanged (IdChanged when both have different IDs: a
//                                                        renumbering, suggested only - a person confirms it)
//        similar (>= SimilarWording)                  -> Uncertain, with the candidates; never merged, never new
//        otherwise                                    -> New
//   3. Existing SRS-stated requirements of this document that nothing matched or claimed -> Removed. Rejected ones,
//      accepted suggestions and requirements of other documents are never "removed" by this document.
// Each existing requirement is matched at most once. An existing requirement offered as a candidate of an Uncertain item
// is not also reported as Removed: the person deciding the Uncertain item decides it.
public static class SrsRequirementComparer
{
    public const double RewordedSimilarity = 0.85;
    public const double SameWording = 0.92;
    public const double SimilarWording = 0.5;
    public const int MaxCandidates = 3;
    private const int MaterialWordChanges = 3;
    private const int ScopeWordChanges = 2;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "of", "to", "and", "or", "in", "on", "for", "be", "is", "are", "with", "by", "as", "at", "it", "its",
        "that", "this", "each", "from", "into", "their", "then", "than"
    };

    private static readonly HashSet<string> Strong = new(StringComparer.Ordinal) { "shall", "must", "will", "required" };
    private static readonly HashSet<string> Weak = new(StringComparer.Ordinal) { "should", "may", "can", "could", "optional", "optionally" };
    private static readonly HashSet<string> Negations = new(StringComparer.Ordinal) { "not", "no", "never", "cannot", "without", "none" };

    public static IReadOnlyList<ComparedChange> Compare(IReadOnlyList<ComparedStagedItem> staged, IReadOnlyList<BaselineRequirement> baseline)
    {
        var changes = new List<ComparedChange>();
        var matched = new HashSet<Guid>();
        var claimed = new HashSet<Guid>();
        var unmatchedStaged = new List<ComparedStagedItem>();

        // 1. Source ID.
        foreach (var item in staged)
        {
            var byId = item.OriginalId is { } id
                ? baseline.Where(b => !matched.Contains(b.ArtifactId) && HasId(b, id) && !ArtifactStatusTransitions.IsInactive(b.Status)).ToList()
                : [];
            if (byId.Count == 0 && item.OriginalId is { } rid)
            {
                // A rejected requirement with that ID still is that requirement: never extracted again as new. A RETIRED one
                // is not (ADR-004 phase 3): the document states it again, so it is a new requirement to review - never
                // silently "unchanged" against a requirement that is no longer part of the project.
                byId = baseline.Where(b => !matched.Contains(b.ArtifactId) && HasId(b, rid) && b.Status != ArtifactStatus.Retired).ToList();
            }

            var existing = byId
                .OrderByDescending(b => Compatible(item.Kind, b.Type))
                .ThenByDescending(b => Similarity(TextOf(item), TextOf(b)))
                .FirstOrDefault();
            if (existing is null)
            {
                unmatchedStaged.Add(item);
                continue;
            }

            matched.Add(existing.ArtifactId);
            changes.Add(ById(item, existing));
        }

        // 2. Wording, within the same kind; best pairs first.
        var pool = baseline.Where(b => !matched.Contains(b.ArtifactId) && !ArtifactStatusTransitions.IsInactive(b.Status)).ToList();
        var scored = unmatchedStaged
            .SelectMany(s => pool.Where(b => Compatible(s.Kind, b.Type)).Select(b => (Staged: s, Existing: b, Sim: Similarity(TextOf(s), TextOf(b)))))
            .Where(x => x.Sim >= SimilarWording)
            .OrderByDescending(x => x.Sim)
            .ToList();
        var decided = new HashSet<Guid>();
        foreach (var (s, b, sim) in scored)
        {
            if (decided.Contains(s.Id) || matched.Contains(b.ArtifactId)) continue;
            var material = Differences(TextOf(b), TextOf(s));
            if (sim >= SameWording && material.Count == 0 && TextOf(b) is { Length: > 0 })
            {
                matched.Add(b.ArtifactId);
                decided.Add(s.Id);
                var idChanged = s.OriginalId is not null && b.OriginalId is not null && SrsStaging.NormalizeId(s.OriginalId) != SrsStaging.NormalizeId(b.OriginalId);
                changes.Add(new ComparedChange(RequirementChangeKind.Unchanged, s, b, "wording", Math.Round(sim, 3), idChanged, false,
                    idChanged
                        ? $"Same wording as {b.Code} ({b.OriginalId}), now under {s.OriginalId}. The ID appears to have changed; confirm the mapping."
                        : $"Same wording as {b.Code}{(b.OriginalId is null ? " (which has no source ID)" : $" ({b.OriginalId})")}.",
                    []));
            }
        }

        foreach (var s in unmatchedStaged.Where(s => !decided.Contains(s.Id)))
        {
            var candidates = pool
                .Where(b => !matched.Contains(b.ArtifactId) && Compatible(s.Kind, b.Type))
                .Select(b => (Candidate: b, Similarity: Math.Round(Similarity(TextOf(s), TextOf(b)), 3)))
                .Where(x => x.Similarity >= SimilarWording)
                .OrderByDescending(x => x.Similarity)
                .Take(MaxCandidates)
                .ToList();
            if (candidates.Count == 0)
            {
                var retired = s.OriginalId is { } sid
                    ? baseline.FirstOrDefault(b => b.Status == ArtifactStatus.Retired && HasId(b, sid))
                    : null;
                changes.Add(new ComparedChange(RequirementChangeKind.New, s, null, "none", null, false, false,
                    retired is not null
                        ? $"{retired.Code} had the ID {s.OriginalId} but is retired; the document states it again, so it is reviewed as a new requirement."
                        : s.OriginalId is null
                            ? "No existing requirement has this ID or similar wording."
                            : $"No existing requirement has the ID {s.OriginalId} or similar wording.",
                    []));
                continue;
            }

            foreach (var c in candidates) claimed.Add(c.Candidate.ArtifactId);
            var best = candidates[0];
            changes.Add(new ComparedChange(RequirementChangeKind.Uncertain, s, null, "wording", best.Similarity, false, false,
                $"Partly matches {string.Join(", ", candidates.Select(c => $"{c.Candidate.Code} ({c.Similarity:P0})"))}" +
                (s.OriginalId is null ? "" : $"; the ID {s.OriginalId} is not in the project") +
                ". It may be a changed or a new requirement - a person decides.",
                candidates));
        }

        // 3. Removed.
        foreach (var b in baseline.Where(b => b.InDocument && b.SrsStated && !ArtifactStatusTransitions.IsInactive(b.Status)
                                              && !matched.Contains(b.ArtifactId) && !claimed.Contains(b.ArtifactId)))
        {
            changes.Add(new ComparedChange(RequirementChangeKind.Removed, null, b, "none", null, false, false,
                $"{b.Code}{(b.OriginalId is null ? "" : $" ({b.OriginalId})")} was in the earlier version of this document and is not in this one.",
                []));
        }

        return changes;
    }

    private static ComparedChange ById(ComparedStagedItem item, BaselineRequirement existing)
    {
        var previous = TextOf(existing);
        var latest = TextOf(item);
        var kindNote = Compatible(item.Kind, existing.Type) ? "" : $" It is now listed as {KindName(item.Kind)} (was {TypeName(existing.Type)}).";
        if (string.IsNullOrWhiteSpace(existing.OriginalText))
        {
            return new ComparedChange(RequirementChangeKind.Uncertain, item, existing, "id", null, false, false,
                $"Same ID as {existing.Code}, but {existing.Code} has no recorded source wording to compare with.{kindNote}",
                [(existing, Math.Round(Similarity(latest, previous), 3))]);
        }

        if (Normalize(previous) == Normalize(latest) && kindNote.Length == 0)
        {
            return new ComparedChange(RequirementChangeKind.Unchanged, item, existing, "id", 1.0, false, false,
                $"Same ID ({item.OriginalId}) and the same wording as {existing.Code}.", []);
        }

        var sim = Math.Round(Similarity(latest, previous), 3);
        var differences = Differences(previous, latest);
        if (differences.Count == 0 && sim >= RewordedSimilarity && kindNote.Length == 0)
        {
            return new ComparedChange(RequirementChangeKind.Unchanged, item, existing, "id", sim, false, true,
                $"Same ID ({item.OriginalId}); the wording changed slightly ({WordChanges(previous, latest)}) with no change in numbers, " +
                "obligation or negation, so it is treated as the same requirement.", []);
        }

        return new ComparedChange(RequirementChangeKind.Modified, item, existing, "id", sim, false, false,
            $"Same ID ({item.OriginalId}) as {existing.Code}, changed: " +
            string.Join("; ", differences.DefaultIfEmpty($"wording ({WordChanges(previous, latest)})")) + "." + kindNote, []);
    }

    private static bool HasId(BaselineRequirement b, string id)
    {
        var wanted = SrsStaging.NormalizeId(id);
        return (b.OriginalId is { } o && SrsStaging.NormalizeId(o) == wanted)
               || (b.OriginalId is null && b.SourceIds.Any(s => SrsStaging.NormalizeId(s) == wanted));
    }

    public static bool Compatible(StagedRequirementKind kind, ArtifactType type) => (kind, type) switch
    {
        (StagedRequirementKind.Functional, ArtifactType.FunctionalRequirement) => true,
        (StagedRequirementKind.NonFunctional, ArtifactType.NonFunctionalRequirement) => true,
        (StagedRequirementKind.AcceptanceCriterion, ArtifactType.RequirementAcceptanceCriterion) => true,
        _ => false
    };

    private static string KindName(StagedRequirementKind kind) => kind switch
    {
        StagedRequirementKind.Functional => "a functional requirement",
        StagedRequirementKind.NonFunctional => "a non-functional requirement",
        _ => "an acceptance criterion"
    };

    private static string TypeName(ArtifactType type) => type switch
    {
        ArtifactType.FunctionalRequirement => "a functional requirement",
        ArtifactType.NonFunctionalRequirement => "a non-functional requirement",
        _ => "an acceptance criterion"
    };

    public static string TextOf(ComparedStagedItem item) => item.Text ?? item.Title;

    public static string TextOf(BaselineRequirement b) => b.OriginalText ?? b.Description ?? b.Title;

    public static string Normalize(string? text) =>
        Regex.Replace((text ?? string.Empty).ToLowerInvariant().Replace('–', '-').Replace('—', '-'), @"[^\p{L}\p{N}\-]+", " ").Trim();

    private static List<string> Words(string? text) =>
        Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();

    private static HashSet<string> Terms(string? text) =>
        Words(text).Where(w => !StopWords.Contains(w)).ToHashSet(StringComparer.Ordinal);

    // Dice coefficient over content terms (0..1).
    public static double Similarity(string? a, string? b)
    {
        var x = Terms(a);
        var y = Terms(b);
        if (x.Count == 0 && y.Count == 0) return 1;
        if (x.Count == 0 || y.Count == 0) return 0;
        return 2.0 * x.Count(y.Contains) / (x.Count + y.Count);
    }

    private static readonly Regex Number = new(@"\d+(?:[.,]\d+)?", RegexOptions.Compiled);

    // What makes two wordings of a requirement say different things: numbers, obligation, negation, or several words.
    public static List<string> Differences(string? previous, string? latest)
    {
        var result = new List<string>();
        var before = Number.Matches(previous ?? "").Select(m => m.Value).ToList();
        var after = Number.Matches(latest ?? "").Select(m => m.Value).ToList();
        if (!before.OrderBy(n => n).SequenceEqual(after.OrderBy(n => n)))
        {
            result.Add($"numbers {Show(before)} → {Show(after)}");
        }

        var w0 = Words(previous).ToHashSet(StringComparer.Ordinal);
        var w1 = Words(latest).ToHashSet(StringComparer.Ordinal);
        string Obligation(HashSet<string> w) => w.Overlaps(Strong) ? "must" : w.Overlaps(Weak) ? "may" : "none";
        if (Obligation(w0) != Obligation(w1))
        {
            result.Add($"obligation {Obligation(w0)} → {Obligation(w1)}");
        }

        if (Words(previous).Count(Negations.Contains) != Words(latest).Count(Negations.Contains))
        {
            result.Add("negation changed");
        }

        // Several content words changed, or words were only added (or only removed): the scope changed. A one-for-one
        // swap ("list" -> "show") is a rewording; "places the patient first" -> "... first and alerts the nurse" is not.
        var t0 = Terms(previous);
        var t1 = Terms(latest);
        var added = t1.Except(t0).ToList();
        var removed = t0.Except(t1).ToList();
        if (added.Count + removed.Count >= MaterialWordChanges
            || (added.Count >= ScopeWordChanges && removed.Count == 0)
            || (removed.Count >= ScopeWordChanges && added.Count == 0))
        {
            result.Add(WordChanges(previous, latest));
        }

        return result;
    }

    private static string Show(List<string> numbers) => numbers.Count == 0 ? "none" : string.Join(", ", numbers);

    private static string WordChanges(string? previous, string? latest)
    {
        var t0 = Terms(previous);
        var t1 = Terms(latest);
        var added = t1.Except(t0).Take(8).ToList();
        var removed = t0.Except(t1).Take(8).ToList();
        var parts = new List<string>();
        if (added.Count > 0) parts.Add("added " + string.Join(", ", added.Select(w => $"\"{w}\"")));
        if (removed.Count > 0) parts.Add("removed " + string.Join(", ", removed.Select(w => $"\"{w}\"")));
        return parts.Count == 0 ? "punctuation or word order only" : string.Join("; ", parts);
    }
}
