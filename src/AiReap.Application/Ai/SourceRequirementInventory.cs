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
//   2. an explicit kind prefix in its family: "FR", "NFR" or "AC" as a whole part of the family name
//      ("FR-PAT", "NFR-SEC", "AC-TA"; the first such part decides). The author named the kind, so where a
//      PDF prints the table (FR-PAT-1..9 under "7. Business rules") does not change it;
//   3. the majority kind of its family ("GUI-NF" in "GUI-NF-12"), by the headings its IDs sit under - a
//      PDF can print a table's continuation rows under the next heading (GUI-NF-11..14 under
//      "6. Acceptance criteria"), and the family keeps them with the rest of their table;
//   4. the heading it sits under: its own section, else the top-level numbered section that holds it
//      ("3.2 Visit Scheduler" inside "3. Functional requirements");
//   5. a weaker family hint ("NF", "QR", "UAT", "ACC", "REQ", "F"); otherwise "other". "Other" IDs are
//      still listed (IdsOf(Other)), never silently dropped.
// Not a criterion: an acceptance-criterion ID whose own row says it is no criterion ("AC-TA-050 (Numbering note,
// not an independent criterion: the lettered rows AC-TA-050a through AC-TA-050e below continue ...)") names
// nothing to extract. It is kept apart (NotACriterion, kind "other", NotCriterionIds): never present, extracted,
// missing or "other", and never saved as a criterion by extraction. Only that row's own first cell decides.
public sealed partial record SourceRequirementInventory(IReadOnlyList<SourceRequirementInventory.Item> Items)
{
    public const string Functional = "functional", NonFunctional = "non_functional", AcceptanceCriterion = "acceptance_criterion", Other = "other";

    public sealed record Item(string Id, string Kind, string? Section)
    {
        // The source says this ID is not a criterion (see the header): Kind is Other, and IdsOf(Other) leaves it out.
        public bool NotACriterion { get; init; }
    }

    public int FunctionalCount => Items.Count(i => i.Kind == Functional);
    public int NonFunctionalCount => Items.Count(i => i.Kind == NonFunctional);
    public int AcceptanceCriterionCount => Items.Count(i => i.Kind == AcceptanceCriterion);

    // Items marked NotACriterion are never listed here - not even as Other: NotCriterionIds lists them.
    public IReadOnlyList<string> IdsOf(string kind) => Items.Where(i => i.Kind == kind && !i.NotACriterion).Select(i => i.Id).ToList();

    // IDs the source itself says are not criteria (numbering notes in a criteria table), in source order.
    public IReadOnlyList<string> NotCriterionIds => Items.Where(i => i.NotACriterion).Select(i => i.Id).ToList();

    public bool IsNotACriterion(string? id) =>
        id is not null && Items.Any(i => i.NotACriterion && i.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));

    public string? KindOf(string? id) =>
        id is null ? null : Items.FirstOrDefault(i => i.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase))?.Kind;

    public static SourceRequirementInventory Build(string? sourceText)
    {
        var text = SrsIdExtractor.JoinWrappedIds(sourceText);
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
        var firstCells = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = text.Split('\n');
        string? current = null;
        var topLevel = new Dictionary<string, string>(StringComparer.Ordinal);
        string? currentNumber = null;
        for (var n = 0; n < lines.Length; n++)
        {
            var trimmed = lines[n].Trim();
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
            firstCells[id] = FirstCell(lines, n, rest[id.Length..]);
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
            var family = SrsIdExtractor.Family(id);
            var kind = traces.ContainsKey(id) ? AcceptanceCriterion
                : ExplicitKindOfFamily(family) ?? votes.GetValueOrDefault(family) ?? Heading(id) ?? KindOfFamily(family) ?? Other;
            var notACriterion = kind == AcceptanceCriterion && NotCriterionCue().IsMatch(firstCells.GetValueOrDefault(id) ?? string.Empty);
            return new Item(id, notACriterion ? Other : kind, sections.GetValueOrDefault(id)) { NotACriterion = notACriterion };
        }).ToList();
        return new SourceRequirementInventory(items);
    }

    // The first cell of an ID's row: the rest of its line after the ID, or - a Word table read one cell per line -
    // the next non-empty line (within three lines).
    private static string FirstCell(string[] lines, int at, string restOfLine)
    {
        var rest = restOfLine.Trim().TrimStart('|', ':', '-', '–', '—').Trim();
        if (rest.Length > 0) return rest;
        for (var k = at + 1; k < lines.Length && k <= at + 3; k++)
        {
            var next = lines[k].Trim();
            if (next.Length > 0) return next;
        }

        return string.Empty;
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

    // The kind a family names explicitly: its first part that is exactly "FR", "NFR" or "AC" ("FR-PAT",
    // "NFR-TA-SEC", "AC-TA", "GUI-FR"), or null. Only these three: "F", "REQ", "NF", "QR", "UAT", "ACC" are
    // abbreviations other documents use for other things, so they stay hints below the headings.
    public static string? ExplicitKindOfFamily(string family)
    {
        foreach (var part in family.ToUpperInvariant().Split('-'))
        {
            switch (part)
            {
                case "FR": return Functional;
                case "NFR": return NonFunctional;
                case "AC": return AcceptanceCriterion;
            }
        }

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

    // "(Numbering note, ...", "not an independent criterion", "not a separate acceptance criterion".
    [GeneratedRegex(@"^\W*numbering\s+note\b|\bnot\s+an?\s+(?:independent|separate|standalone|actual)\s+(?:acceptance\s+)?criterion\b", RegexOptions.IgnoreCase)]
    private static partial Regex NotCriterionCue();

    [GeneratedRegex(@"business\s+rules?", RegexOptions.IgnoreCase)]
    private static partial Regex BusinessRuleHeading();

    [GeneratedRegex(@"functional|\bfeatures?\b|\bFRs?\b", RegexOptions.IgnoreCase)]
    private static partial Regex FunctionalHeading();
}
