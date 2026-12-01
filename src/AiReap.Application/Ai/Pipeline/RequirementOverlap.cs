namespace AiReap.Application.Ai.Pipeline;

// How far one requirement's wording covers another's - deterministic, no AI call (no embeddings, no
// provider). Used to keep AI-suggested requirements from repeating what the source already requires
// (RequirementGenerationService) and from repeating an earlier suggestion.
//
// Texts are reduced to content terms by ClarificationCandidateValidator.Terms (stop words dropped,
// suffixes stripped, a fixed synonym table: "remove" ~ "delete", "sign in" ~ "log in", ...), minus the
// boilerplate every requirement shares ("the system shall allow the user to ..."). Two measures:
//   similarity   Jaccard of the two term sets;
//   containment  the share of the candidate's terms that the existing requirement also has - a short
//                suggestion whose every word is in a longer requirement adds nothing to it.
// Covered: similarity >= CoveredSimilarity, or containment >= CoveredContainment with at least
// MinTerms candidate terms. Partial: similarity >= PartialSimilarity or containment >= PartialContainment.
//
// A heuristic over words, not meaning: two requirements that say the same thing in entirely different
// words are not recognised, and two that differ in one decisive word ("PDF" against "CSV") count as
// partial, never covered, because that word stays outside the shared terms.
public static class RequirementOverlap
{
    public const double CoveredSimilarity = 0.6;
    public const double CoveredContainment = 0.8;
    public const double PartialSimilarity = 0.3;
    public const double PartialContainment = 0.5;
    public const int MinTerms = 3;

    public enum Level { None, Partial, Covered }

    private static readonly HashSet<string> Boilerplate = ClarificationCandidateValidator.Terms(
        "system systems application app shall must should will may user users allow allows able ability " +
        "provide provides support supports ensure ensures enable enables requirement requirements feature " +
        "features functionality capability capabilities");

    public static HashSet<string> Terms(params string?[] texts)
    {
        var terms = ClarificationCandidateValidator.Terms(Canonical(string.Join(". ", texts.Where(t => !string.IsNullOrWhiteSpace(t)))));
        terms.ExceptWith(Boilerplate);
        return terms;
    }

    // Verbs and phrases requirements use interchangeably, written one way before comparing, so "users can
    // view their bookings" and "the system shall display the user's bookings" share their action word. Only
    // near-synonyms in requirement wording; words that differ in a way that matters ("export" / "print",
    // "approve" / "review") are left apart.
    private static readonly (System.Text.RegularExpressions.Regex Pattern, string Word)[] Synonyms =
    [
        (Word(@"display(?:s|ed|ing)?|show(?:s|n|ed|ing)?|view(?:s|ed|ing)?|present(?:s|ed|ing)?|see(?:s|ing)?"), "show"),
        (Word(@"remov(?:e|es|ed|ing|al)|delet(?:e|es|ed|ing|ion)|eras(?:e|es|ed|ing)|purg(?:e|es|ed|ing)"), "delete"),
        (Word(@"modif(?:y|ies|ied|ying|ication)|edit(?:s|ed|ing)?|updat(?:e|es|ed|ing)|amend(?:s|ed|ing|ment)?|chang(?:e|es|ed|ing)"), "edit"),
        (Word(@"creat(?:e|es|ed|ing|ion)|add(?:s|ed|ing)?"), "create"),
        (Word(@"log\s*-?\s*in(?:s)?|sign\s*-?\s*in(?:s)?|authenticat(?:e|es|ed|ing|ion)"), "login"),
        (Word(@"log\s*-?\s*out|sign\s*-?\s*out"), "logout"),
        (Word(@"notif(?:y|ies|ied|ying|ication|ications)|alert(?:s|ed|ing)?|remind(?:s|ed|ing|er|ers)?"), "notify"),
        (Word(@"e-?mail(?:s|ed|ing)?"), "email"),
        (Word(@"search(?:es|ed|ing)?|find(?:s|ing)?|look\s*-?\s*up(?:s)?"), "search"),
        (Word(@"prevent(?:s|ed|ing)?|block(?:s|ed|ing)?|disallow(?:s|ed|ing)?|forbid(?:s|den|ding)?"), "prevent"),
        (Word(@"encrypt(?:s|ed|ing|ion)?"), "encrypt"),
        (Word(@"fast(?:er|est)?|quick(?:ly|er|est)?|rapid(?:ly)?|prompt(?:ly)?|responsive"), "fast"),
    ];

    private static System.Text.RegularExpressions.Regex Word(string alternatives) =>
        new($@"(?<![\p{{L}}\p{{N}}])(?:{alternatives})(?![\p{{L}}\p{{N}}])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string Canonical(string text)
    {
        foreach (var (pattern, word) in Synonyms)
        {
            text = pattern.Replace(text, word);
        }

        return text;
    }

    public static double Similarity(IReadOnlySet<string> a, IReadOnlySet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var shared = a.Count(b.Contains);
        return shared / (double)(a.Count + b.Count - shared);
    }

    public static double Containment(IReadOnlySet<string> candidate, IReadOnlySet<string> existing) =>
        candidate.Count == 0 ? 0 : candidate.Count(existing.Contains) / (double)candidate.Count;

    // How far `existing` covers `candidate`, and the score that decided it (the larger of the two measures).
    public static (Level Level, double Score) Compare(IReadOnlySet<string> candidate, IReadOnlySet<string> existing)
    {
        var similarity = Similarity(candidate, existing);
        var containment = Containment(candidate, existing);
        var score = Math.Round(Math.Max(similarity, containment), 2);
        if (similarity >= CoveredSimilarity || (containment >= CoveredContainment && candidate.Count >= MinTerms))
        {
            return (Level.Covered, score);
        }

        return similarity >= PartialSimilarity || (containment >= PartialContainment && candidate.Count >= MinTerms)
            ? (Level.Partial, score)
            : (Level.None, score);
    }

    // The same requirement written twice: either one covers the other.
    public static bool SameRequirement(IReadOnlySet<string> a, IReadOnlySet<string> b) =>
        Compare(a, b).Level == Level.Covered || Compare(b, a).Level == Level.Covered;
}
