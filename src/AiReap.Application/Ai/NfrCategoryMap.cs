namespace AiReap.Application.Ai;

// RequirementGeneration-v6 — an SRS writes its own NFR categories ("Privacy", "Reliability",
// "Accessibility", "Deployability", "Consistency"); the app files every NFR under one of
// AiVocabulary.NfrCategories. Normalize gives that category for a source word (case-insensitive, an
// exact vocabulary word first, then common quality-attribute names), or null when the word is unknown.
// The source word itself is kept apart (NonFunctionalRequirementPayload.OriginalCategory), so the
// normalization never loses what the document says.
public static class NfrCategoryMap
{
    private static readonly Dictionary<string, string> Synonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        // Performance
        ["efficiency"] = "Performance", ["performance efficiency"] = "Performance", ["responsiveness"] = "Performance",
        ["latency"] = "Performance", ["speed"] = "Performance", ["throughput"] = "Performance", ["response time"] = "Performance",
        // Security
        ["privacy and security"] = "Security", ["confidentiality"] = "Security", ["integrity"] = "Security",
        ["authentication"] = "Security", ["authorization"] = "Security", ["authorisation"] = "Security", ["safety"] = "Security",
        ["access control"] = "Security",
        // Availability
        ["reliability"] = "Availability", ["fault tolerance"] = "Availability", ["recoverability"] = "Availability",
        ["resilience"] = "Availability", ["robustness"] = "Availability", ["uptime"] = "Availability", ["continuity"] = "Availability",
        ["disaster recovery"] = "Availability", ["backup"] = "Availability",
        // Scalability
        ["capacity"] = "Scalability", ["elasticity"] = "Scalability", ["volume"] = "Scalability",
        // Usability
        ["accessibility"] = "Usability", ["consistency"] = "Usability", ["learnability"] = "Usability", ["ux"] = "Usability",
        ["user experience"] = "Usability", ["look and feel"] = "Usability", ["ergonomics"] = "Usability", ["localisation"] = "Usability",
        ["localization"] = "Usability", ["internationalisation"] = "Usability", ["internationalization"] = "Usability",
        // Maintainability
        ["deployability"] = "Maintainability", ["portability"] = "Maintainability", ["modifiability"] = "Maintainability",
        ["extensibility"] = "Maintainability", ["testability"] = "Maintainability", ["supportability"] = "Maintainability",
        ["compatibility"] = "Maintainability", ["interoperability"] = "Maintainability", ["installability"] = "Maintainability",
        ["configurability"] = "Maintainability", ["reusability"] = "Maintainability", ["modularity"] = "Maintainability",
        // Compliance
        ["privacy"] = "Compliance", ["data protection"] = "Compliance", ["legal"] = "Compliance", ["regulatory"] = "Compliance",
        ["regulation"] = "Compliance", ["gdpr"] = "Compliance", ["hipaa"] = "Compliance", ["standards"] = "Compliance",
        ["retention"] = "Compliance", ["data retention"] = "Compliance",
        // Observability
        ["auditability"] = "Observability", ["audit"] = "Observability", ["logging"] = "Observability", ["monitoring"] = "Observability",
        ["traceability"] = "Observability", ["telemetry"] = "Observability", ["diagnostics"] = "Observability"
    };

    public static string? Normalize(string? category)
    {
        var word = category?.Trim().TrimEnd('.', ':').Trim();
        if (string.IsNullOrEmpty(word)) return null;
        var exact = AiVocabulary.NfrCategories.FirstOrDefault(c => c.Equals(word, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;
        if (Synonyms.TryGetValue(word, out var mapped)) return mapped;
        // "Security / Privacy", "Usability (accessibility)": the first part that maps.
        foreach (var part in word.Split(['/', '&', ',', '(', ')', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var inner = AiVocabulary.NfrCategories.FirstOrDefault(c => c.Equals(part, StringComparison.OrdinalIgnoreCase))
                        ?? Synonyms.GetValueOrDefault(part);
            if (inner is not null) return inner;
        }

        return null;
    }
}
