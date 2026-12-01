using System.Text.RegularExpressions;

namespace AiReap.Application.Ai;

// What a requirement source already states, found deterministically (no AI): every requirement ID it
// defines (SourceIdCoverage.Classify) with the kind of item that ID names - functional requirement,
// non-functional requirement, acceptance criterion, or something else (business rule, use case, ...).
// It is what extraction is expected to find, and what "present in the SRS" shows next to "extracted".
//
// The kind of an ID comes from, in order:
//   1. a traceability row (an acceptance-criteria table with a Covers/Verifies column, SourceIdCoverage.
//      Traces) - always an acceptance criterion;
//   2. the majority kind of its family ("GUI-NF" in "GUI-NF-12"), by the headings its IDs sit under - a
//      PDF can print a table's continuation rows under the next heading (GUI-NF-11..14 under
//      "6. Acceptance criteria"), and the family keeps them with the rest of their table;
//   3. the heading it sits under: its own section, else the top-level numbered section that holds it
//      ("3.2 Visit Scheduler" inside "3. Functional requirements");
//   4. its family name ("NFR-", "AC-", "FR-"); otherwise "other".
public sealed partial record SourceRequirementInventory(IReadOnlyList<SourceRequirementInventory.Item> Items)
{
    public const string Functional = "functional", NonFunctional = "non_functional", AcceptanceCriterion = "acceptance_criterion", Other = "other";

    public sealed record Item(string Id, string Kind, string? Section);

    public int FunctionalCount => Items.Count(i => i.Kind == Functional);
    public int NonFunctionalCount => Items.Count(i => i.Kind == NonFunctional);
    public int AcceptanceCriterionCount => Items.Count(i => i.Kind == AcceptanceCriterion);

    public IReadOnlyList<string> IdsOf(string kind) => Items.Where(i => i.Kind == kind).Select(i => i.Id).ToList();

    public string? KindOf(string? id) =>
        id is null ? null : Items.FirstOrDefault(i => i.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase))?.Kind;

    public static SourceRequirementInventory Build(string? sourceText)
    {
        var text = (sourceText ?? string.Empty).Replace("\r\n", "\n");
        var defined = SourceIdCoverage.Classify(text).Defined;
        if (defined.Count == 0)
        {
            return new SourceRequirementInventory([]);
        }

        var traces = SourceIdCoverage.Traces(text, defined);
        var definedSet = defined.ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The heading kind and section of each defined ID where it first starts a line.
        var headingKind = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var sections = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string? current = null;
        var topLevel = new Dictionary<string, string>(StringComparer.Ordinal);
        string? currentNumber = null;
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (SourceChunker.IsSectionHeading(trimmed))
            {
                current = trimmed;
                var numbered = Numbered().Match(trimmed);
                currentNumber = numbered.Success ? numbered.Groups["num"].Value : null;
                if (currentNumber is not null && !currentNumber.Contains('.')) topLevel[currentNumber] = trimmed;
                continue;
            }

            var rest = RowPrefix().Replace(trimmed, string.Empty);
            var id = SrsIdExtractor.Extract(rest).FirstOrDefault(i => definedSet.Contains(i) && rest.StartsWith(i, StringComparison.OrdinalIgnoreCase));
            if (id is null || headingKind.ContainsKey(id))
            {
                continue;
            }

            var top = currentNumber is null ? null : topLevel.GetValueOrDefault(currentNumber.Split('.')[0]);
            headingKind[id] = KindOfHeading(current) ?? KindOfHeading(top);
            sections[id] = current;
        }

        string? Heading(string id) => headingKind.GetValueOrDefault(id);

        // Family votes: traceability rows count as acceptance criteria.
        var votes = defined
            .Select(id => (Family: SrsIdExtractor.Family(id), Kind: traces.ContainsKey(id) ? AcceptanceCriterion : Heading(id)))
            .Where(v => v.Kind is not null)
            .GroupBy(v => v.Family, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g =>
            {
                var ranked = g.GroupBy(v => v.Kind!).Select(k => (Kind: k.Key, Count: k.Count())).OrderByDescending(k => k.Count).ToList();
                return ranked.Count > 1 && ranked[0].Count == ranked[1].Count ? null : ranked[0].Kind;
            }, StringComparer.OrdinalIgnoreCase);

        var items = defined.Select(id =>
        {
            var kind = traces.ContainsKey(id) ? AcceptanceCriterion
                : votes.GetValueOrDefault(SrsIdExtractor.Family(id)) ?? Heading(id) ?? KindOfFamily(SrsIdExtractor.Family(id)) ?? Other;
            return new Item(id, kind, sections.GetValueOrDefault(id));
        }).ToList();
        return new SourceRequirementInventory(items);
    }

    // The kind a heading names, or null: "5. Non-functional requirements", "6. Acceptance criteria",
    // "3. Functional requirements"; "Business rules" and anything else name none.
    private static string? KindOfHeading(string? heading)
    {
        if (string.IsNullOrWhiteSpace(heading)) return null;
        if (NonFunctionalHeading().IsMatch(heading)) return NonFunctional;
        if (AcceptanceHeading().IsMatch(heading)) return AcceptanceCriterion;
        if (BusinessRuleHeading().IsMatch(heading)) return Other;
        if (FunctionalHeading().IsMatch(heading)) return Functional;
        return null;
    }

    // The kind a family name suggests ("NFR", "TA-NFR", "AC", "UAT", "FR", "REQ"), or null.
    private static string? KindOfFamily(string family)
    {
        var parts = family.ToUpperInvariant().Split('-');
        if (parts.Any(p => p is "NFR" or "NF" or "QR")) return NonFunctional;
        if (parts.Any(p => p is "AC" or "UAT" or "ACC")) return AcceptanceCriterion;
        if (parts.Any(p => p is "FR" or "REQ" or "F")) return Functional;
        return null;
    }

    // Bullets, "|" table separators or an opening bracket before a row's ID.
    [GeneratedRegex(@"^[\s\-*•·▪◦|\[(]*")]
    private static partial Regex RowPrefix();

    [GeneratedRegex(@"^#{0,6}\s*(?<num>\d+(?:\.\d+)*)\.?\s+\S")]
    private static partial Regex Numbered();

    [GeneratedRegex(@"non[\s\-‑]?functional|quality\s+(?:attribute|requirement)|\bNFRs?\b", RegexOptions.IgnoreCase)]
    private static partial Regex NonFunctionalHeading();

    [GeneratedRegex(@"acceptance", RegexOptions.IgnoreCase)]
    private static partial Regex AcceptanceHeading();

    [GeneratedRegex(@"business\s+rules?", RegexOptions.IgnoreCase)]
    private static partial Regex BusinessRuleHeading();

    [GeneratedRegex(@"functional|\bfeatures?\b|\bFRs?\b", RegexOptions.IgnoreCase)]
    private static partial Regex FunctionalHeading();
}
