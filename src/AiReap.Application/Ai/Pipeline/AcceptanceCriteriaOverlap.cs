namespace AiReap.Application.Ai.Pipeline;

// AcceptanceCriteriaGeneration-v3 — which generated criteria add something, decided over words with no AI
// call (RequirementOverlap's terms, synonyms and thresholds). A candidate is compared on its action and
// outcome ("when" + "then", or its title when both are empty); "given" is left out because criteria of one
// story share their context, and counting it would make distinct criteria look alike.
//
// A candidate is dropped when:
//   - it states the same condition as an earlier kept candidate of the same response, or as a criterion the
//     story already has: term similarity >= SameSimilarity, or every term of one is in the other (at least
//     RequirementOverlap.MinTerms terms). Stricter than requirement dedup (0.6 / 0.8): criteria of one story
//     share most words, and "opens the Route Planner" / "opens the Visit Scheduler" must stay apart; or
//   - a criterion the requirement source states already covers it (RequirementOverlap.Compare at Covered:
//     a stated criterion is usually a broad sentence, so only that direction counts).
// A heuristic over words, not meaning: two criteria that differ in one decisive word ("disabled" against
// "enabled", "CSV" against "GPX") stay apart, and a duplicate in entirely different words is not caught -
// the prompt rules are the first defence; this only removes what slipped through.
public static class AcceptanceCriteriaOverlap
{
    public sealed record Criterion(string? Title, string? When, string? Then);

    // The indexes of the candidates to keep, in their original order.
    public static IReadOnlySet<int> Distinct(
        IReadOnlyList<Criterion> candidates, IReadOnlyCollection<Criterion> existing, IReadOnlyCollection<string> stated)
    {
        var existingTerms = existing.Select(Terms).Where(t => t.Count > 0).ToList();
        var statedTerms = stated.Select(s => RequirementOverlap.Terms(s)).Where(t => t.Count > 0).ToList();
        var kept = new List<HashSet<string>>();
        var keep = new HashSet<int>();

        for (var i = 0; i < candidates.Count; i++)
        {
            var terms = Terms(candidates[i]);
            if (terms.Count > 0)
            {
                if (kept.Any(k => SameCriterion(terms, k))) continue;
                if (existingTerms.Any(e => SameCriterion(terms, e))) continue;
                if (statedTerms.Any(s => RequirementOverlap.Compare(terms, s).Level == RequirementOverlap.Level.Covered)) continue;
                kept.Add(terms);
            }

            keep.Add(i);
        }

        return keep;
    }

    public const double SameSimilarity = 0.8;

    public static bool SameCriterion(IReadOnlySet<string> a, IReadOnlySet<string> b)
    {
        if (RequirementOverlap.Similarity(a, b) >= SameSimilarity) return true;
        var (smaller, larger) = a.Count <= b.Count ? (a, b) : (b, a);
        return smaller.Count >= RequirementOverlap.MinTerms && RequirementOverlap.Containment(smaller, larger) >= 1.0;
    }

    public static HashSet<string> Terms(Criterion c) =>
        string.IsNullOrWhiteSpace(c.When) && string.IsNullOrWhiteSpace(c.Then)
            ? RequirementOverlap.Terms(c.Title)
            : RequirementOverlap.Terms(c.When, c.Then);
}
