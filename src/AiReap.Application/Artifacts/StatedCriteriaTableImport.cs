using System.Text.Json;
using System.Text.RegularExpressions;
using AiReap.Application.Ai;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts.Payloads;

namespace AiReap.Application.Artifacts;

// The acceptance criteria a requirement source states in a Given / When / Then table, read without AI, as the
// requirement-level acceptance criteria (ArtifactType.RequirementAcceptanceCriterion, Provenance "srs") extraction
// would save for them - for a source whose criteria were never extracted as criteria (Triage Assessment: its only
// extraction, RequirementGeneration-v4, predates v6). A plan only: it reads the source text and returns what to
// create; it never writes. Deterministic: the same text gives the same plan.
//
// The table is a Word table read one cell per line, as DocumentTextExtractor stores it:
//   header   five lines "AC ID" | "Given" | "When" | "Then" | <trace column: "Related FR/BR", "Covers", ...>
//            (the trace column is optional; the first cell names an ID column). A header may repeat under each
//            numbered sub-heading ("17.1 Screen Load and Navigation") of one top-level section;
//   rows     a line holding only an acceptance-criterion ID the source defines (SourceRequirementInventory), then
//            one line per cell. A row the source marks "not a criterion" (a numbering note) is read and skipped.
// For each row:
//   Given / When / Then  each cell word for word (trimmed), never reworded;
//   OriginalText         the three cells as written, one per line; Description the same (as extraction does);
//   Covers               the trace cell as written (section references and defect IDs stay only here);
//   CoversSourceIds      the IDs written in the trace cell ("FR-TA-001", "NFR-TA-CFG-01/02" -> -01 and -02,
//                        ranges expanded) that the source defines as functional or non-functional requirements -
//                        exact IDs only, never the criterion's own, never another criterion;
//   SourceSection        the numbered sub-heading above the row, as written; OriginalPassage its line range;
//   Evidence             up to two quotes from the row (the Then cell, else When+Then, else the whole row; then the
//                        Given cell, else Given+When), checked against the source by RequirementEvidence;
//   Title                the Then cell (its first 12 words);
//   Fingerprint          ArtifactFingerprints.ForRequirementAcceptanceCriterion, as extraction records it.
// A criterion is planned once per source ID, ever: an ID a saved criterion of the source already has (OriginalId, in
// any status) or a fingerprint already recorded is reported as already saved, never planned again - the same rule
// extraction applies, so a later extraction never duplicates an imported criterion either.
public static partial class StatedCriteriaTableImport
{
    public const string VersionReason = "Acceptance criterion imported from the SRS acceptance-criteria table, word for word, without AI";

    public sealed record Row(
        string Id, string Given, string When, string Then, string? Trace, string? Section, string? SectionNumber,
        int IdLine, int EndLine, bool NotACriterion);

    public sealed record Planned(
        string Id, string Title, string Fingerprint, string DataJson, RequirementAcceptanceCriterionPayload Payload, Row Row,
        IReadOnlyList<string> UnresolvedReferences);

    public sealed record Plan(
        IReadOnlyList<Planned> Items,
        IReadOnlyList<string> NotCriteria,
        IReadOnlyList<string> AlreadySaved,
        IReadOnlyList<string> Problems);

    public const int TitleWords = 12;

    // The rows of every Given / When / Then table in the text, in source order (numbering notes included, marked).
    // Lines are 0-based, EndLine exclusive (SourceReferencePayload). problems: anything that does not read as a row.
    public static IReadOnlyList<Row> ParseRows(string sourceText, SourceRequirementInventory inventory, List<string> problems)
    {
        var lines = Lines(sourceText);
        var criteria = inventory.Items
            .Where(i => i.Kind == SourceRequirementInventory.AcceptanceCriterion || i.NotACriterion)
            .ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
        var rows = new List<Row>();
        int? cells = null;          // cells after the ID: 4 with a trace column, 3 without; null outside a table
        string? tableTop = null;    // the top-level section number the table sits in ("17")
        string? section = null, sectionNumber = null;

        var n = 0;
        while (n < lines.Length)
        {
            var line = lines[n].Trim();
            if (line.Length == 0)
            {
                n++;
                continue;
            }

            if (HeaderAt(lines, n) is { } header)
            {
                cells = header.Cells;
                tableTop ??= sectionNumber?.Split('.')[0];
                n = header.Next;
                continue;
            }

            if (Numbered().Match(line) is { Success: true } numbered && !criteria.ContainsKey(line))
            {
                var number = numbered.Groups["num"].Value;
                var top = number.Split('.')[0];
                if (cells is not null && tableTop is not null && top != tableTop)
                {
                    cells = null; // a new top-level section ends the table
                }

                section = line;
                sectionNumber = number;
                n++;
                continue;
            }

            if (cells is { } count && criteria.TryGetValue(line, out var item))
            {
                var values = new List<string>();
                var k = n + 1;
                while (values.Count < count && k < lines.Length)
                {
                    var cell = lines[k].Trim();
                    k++;
                    if (cell.Length == 0) continue;
                    if (criteria.ContainsKey(cell) || HeaderAt(lines, k - 1) is not null)
                    {
                        k--;
                        break;
                    }

                    values.Add(cell);
                }

                if (values.Count < count)
                {
                    problems.Add($"{item.Id}: {values.Count} of {count} cells before the next row - not read");
                    n = Math.Max(k, n + 1);
                    continue;
                }

                // The line after the last cell starts the next row, a heading, a header or a blank: else an extra cell.
                var after = k;
                while (after < lines.Length && lines[after].Trim().Length == 0) after++;
                if (after < lines.Length)
                {
                    var next = lines[after].Trim();
                    if (!criteria.ContainsKey(next) && HeaderAt(lines, after) is null && !Numbered().IsMatch(next) && !item.NotACriterion)
                    {
                        problems.Add($"{item.Id}: more than {count} cells (\"{Clip(next)}\" follows) - not read");
                        n = k;
                        continue;
                    }
                }

                rows.Add(new Row(item.Id, values[0], values[1], values[2], count > 3 ? values[3] : null, section, sectionNumber,
                    n, k, item.NotACriterion));
                n = k;
                continue;
            }

            n++;
        }

        return rows;
    }

    // savedCriterionIds: OriginalIds of the criteria already saved for the source (any status); savedFingerprints: the
    // fingerprints recorded for them.
    public static Plan Build(Guid sourceId, string? sourceText, IEnumerable<string> savedCriterionIds, IEnumerable<string> savedFingerprints)
    {
        var text = sourceText ?? string.Empty;
        var problems = new List<string>();
        var inventory = SourceRequirementInventory.Build(text);
        var rows = ParseRows(text, inventory, problems);
        if (rows.Count == 0)
        {
            problems.Add("No Given / When / Then acceptance-criteria table found");
        }

        var requirementIds = inventory.Items
            .Where(i => i.Kind is SourceRequirementInventory.Functional or SourceRequirementInventory.NonFunctional)
            .GroupBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        var savedIds = savedCriterionIds.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var savedPrints = savedFingerprints.ToHashSet(StringComparer.Ordinal);
        var evidence = RequirementEvidence.Create(text);

        var items = new List<Planned>();
        var already = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.Where(r => !r.NotACriterion).OrderBy(r => r.Id, IdOrder.Instance))
        {
            if (!seen.Add(row.Id))
            {
                problems.Add($"{row.Id}: stated in more than one table row - only the first is planned");
                continue;
            }

            var originalText = string.Join('\n', row.Given, row.When, row.Then);
            var fingerprint = ArtifactFingerprints.ForRequirementAcceptanceCriterion(row.Id, AiResultMerge.Key(originalText));
            if (savedIds.Contains(row.Id) || savedPrints.Contains(fingerprint))
            {
                already.Add(row.Id);
                continue;
            }

            var (covers, unresolved) = CoversOf(row, requirementIds);
            var (status, quotes) = evidence.Assess(Quotes(row));
            if (status != RequirementEvidence.Verified)
            {
                problems.Add($"{row.Id}: evidence {status} ({string.Join(", ", quotes.Select(q => q.Reason ?? q.Status))})");
            }

            var payload = new RequirementAcceptanceCriterionPayload
            {
                Description = originalText,
                SourceIds = [row.Id],
                CoversSourceIds = covers,
                Covers = row.Trace,
                SourceSection = row.Section,
                RequirementOrigin = "explicit",
                Evidence = quotes,
                EvidenceStatus = status,
                EvidenceCheck = RequirementEvidence.CheckVersion,
                Provenance = RequirementProvenanceFields.Srs,
                OriginalId = row.Id,
                OriginalText = originalText,
                OriginalPassage = new SourceReferencePayload
                {
                    Label = row.Id,
                    Start = 0,
                    SourceId = sourceId,
                    SectionNumber = row.SectionNumber,
                    Heading = row.Section,
                    Line = row.IdLine,
                    EndLine = row.EndLine,
                    Anchor = $"L{row.IdLine}",
                    Excerpt = Excerpt(originalText),
                    ExcerptIsQuote = true
                },
                Given = row.Given,
                When = row.When,
                Then = row.Then
            };
            items.Add(new Planned(row.Id, Title(row.Then), fingerprint, JsonSerializer.Serialize(payload), payload, row, unresolved));
        }

        // Every acceptance-criterion ID the source defines is either planned, already saved, or reported.
        var accounted = items.Select(i => i.Id).Concat(already).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var id in inventory.IdsOf(SourceRequirementInventory.AcceptanceCriterion).Where(id => !accounted.Contains(id)))
        {
            problems.Add($"{id}: defined in the source but not found as a Given / When / Then table row - not planned");
        }

        return new Plan(items, inventory.NotCriterionIds, already, problems);
    }

    // The trace cell's IDs that the source defines as FR / NFR (exact, in the order written), and the parts of the cell
    // that name none of them (section references, defect IDs, "n/a") - those stay only in Covers.
    private static (List<string> Covers, List<string> Unresolved) CoversOf(Row row, IReadOnlyDictionary<string, string> requirementIds)
    {
        var covers = new List<string>();
        var unresolved = new List<string>();
        if (string.IsNullOrWhiteSpace(row.Trace)) return (covers, unresolved);

        foreach (var part in row.Trace.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var ids = WrittenIds(part)
                .Select(id => requirementIds.GetValueOrDefault(id))
                .OfType<string>()
                .Where(id => !id.Equals(row.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (ids.Count == 0) unresolved.Add(part);
            foreach (var id in ids.Where(id => !covers.Contains(id, StringComparer.OrdinalIgnoreCase))) covers.Add(id);
        }

        return (covers, unresolved);
    }

    // IDs written in a trace cell: SrsIdExtractor.References (ranges and "-01–03" / ", 14" shorthand), plus the
    // slash shorthand "NFR-TA-CFG-01/02" (-01 and -02, keeping the padding). A defect ID such as "D-TA-006" is not a
    // requirement ID of the source, so it never resolves.
    public static IReadOnlyList<string> WrittenIds(string cell)
    {
        var ids = SrsIdExtractor.References(cell).Select(r => r.Id).ToList();
        foreach (Match m in SlashShorthand().Matches(cell))
        {
            var family = m.Groups["family"].Value;
            var width = m.Groups["n"].Value.Length;
            foreach (var more in m.Groups["more"].Value.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                ids.Add($"{family}-{more.PadLeft(width, '0')}");
            }
        }

        return ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // Up to two quotes of 4-40 words (RequirementEvidence limits), each word for word from the row's own cells.
    private static List<EvidenceQuotePayload> Quotes(Row row)
    {
        var quotes = new List<EvidenceQuotePayload>();
        string? Pick(params string[][] spans) =>
            spans.Select(s => string.Join(' ', s)).Select(Limit).FirstOrDefault(q => Words(q) >= SourceEvidence.MinQuoteWords);

        var first = Pick([row.Then], [row.When, row.Then], [row.Given, row.When, row.Then]);
        if (first is not null) quotes.Add(new EvidenceQuotePayload { From = RequirementEvidence.FromSrs, Quote = first, SourceId = row.Id });
        var givenUsed = first is not null && Words(row.When) + Words(row.Then) < SourceEvidence.MinQuoteWords;
        var second = givenUsed ? null : Pick([row.Given], [row.Given, row.When]);
        if (second is not null) quotes.Add(new EvidenceQuotePayload { From = RequirementEvidence.FromSrs, Quote = second, SourceId = row.Id });
        return quotes;
    }

    // At most RequirementEvidence.MaxQuoteWords words: the leading words of the cell, unchanged.
    private static string Limit(string quote)
    {
        var tokens = quote.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var take = tokens.Length;
        while (take > 1 && Words(string.Join(' ', tokens.Take(take))) > RequirementEvidence.MaxQuoteWords) take--;
        return string.Join(' ', tokens.Take(take));
    }

    private static int Words(string text) => SourceEvidence.Tokenize(text).Count(t => t.IsWord);

    private static string Title(string then)
    {
        var words = then.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var title = string.Join(' ', words.Take(TitleWords)) + (words.Length > TitleWords ? "…" : string.Empty);
        return title.Length <= 300 ? title : title[..300];
    }

    private static string Excerpt(string text)
    {
        var collapsed = Regex.Replace(text, @"\s+", " ").Trim();
        return collapsed.Length <= 300 ? collapsed : collapsed[..300].TrimEnd() + "…";
    }

    private static string Clip(string text) => text.Length <= 60 ? text : text[..60] + "…";

    // The source's lines as SourceReferencePayload counts them (split on \r\n, \r or \n).
    private static string[] Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private sealed record Header(int Cells, int Next);

    // A table header starting at line n: an ID column, Given, When, Then (each its own non-empty line), and an optional
    // trace column. Next: the line after the header.
    private static Header? HeaderAt(string[] lines, int n)
    {
        var found = new List<(string Text, int Line)>();
        for (var k = n; k < lines.Length && found.Count < 5; k++)
        {
            var cell = lines[k].Trim();
            if (cell.Length > 0) found.Add((cell, k));
        }

        if (found.Count < 4 || !IdColumn().IsMatch(found[0].Text)
            || !found[1].Text.Equals("Given", StringComparison.OrdinalIgnoreCase)
            || !found[2].Text.Equals("When", StringComparison.OrdinalIgnoreCase)
            || !found[3].Text.Equals("Then", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return found.Count == 5 && TraceColumn().IsMatch(found[4].Text)
            ? new Header(4, found[4].Line + 1)
            : new Header(3, found[3].Line + 1);
    }

    // "AC-TA-001" < "AC-TA-002" < "AC-TA-050a" < "AC-TA-050b" < "AC-TA-052": by family, number, then letter.
    private sealed class IdOrder : IComparer<string>
    {
        public static readonly IdOrder Instance = new();

        public int Compare(string? x, string? y)
        {
            var a = Key(x ?? string.Empty);
            var b = Key(y ?? string.Empty);
            var c = string.Compare(a.Family, b.Family, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
            c = a.Number.CompareTo(b.Number);
            return c != 0 ? c : string.Compare(a.Letter, b.Letter, StringComparison.Ordinal);
        }

        private static (string Family, int Number, string Letter) Key(string id)
        {
            var m = TrailingNumber().Match(id);
            return m.Success
                ? (id[..m.Index], int.Parse(m.Groups["n"].Value), m.Groups["letter"].Value)
                : (id, 0, string.Empty);
        }
    }

    [GeneratedRegex(@"^(?:(?:AC|acceptance\s+criteri(?:on|a))\s+)?ID$", RegexOptions.IgnoreCase)]
    private static partial Regex IdColumn();

    [GeneratedRegex(@"^(?:related|covers?|verifies|traces?(?:\s+to)?|satisfies|validates|requirements?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TraceColumn();

    [GeneratedRegex(@"^(?<num>\d+(?:\.\d+)*)\.?\s+\S")]
    private static partial Regex Numbered();

    [GeneratedRegex(@"(?<family>\b[A-Z][A-Z0-9]{1,9}(?:-[A-Z0-9]{1,10})*)-(?<n>\d{1,5})(?<more>(?:/\d{1,5})+)\b")]
    private static partial Regex SlashShorthand();

    [GeneratedRegex(@"-(?<n>\d{1,5})(?<letter>[a-z]?)$")]
    private static partial Regex TrailingNumber();
}
