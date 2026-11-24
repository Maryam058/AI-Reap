using System.Text.RegularExpressions;

namespace AiReap.Application.Ai;

// Requirement identifiers written in a requirement source ("FR-012", "REQ-3.2.1", "TA-FR-01"),
// found by a fixed pattern - never by AI - so requirements generated from the source can cite the
// IDs they come from and those citations can be checked against the text. A heuristic: IDs in
// other formats are simply not recognised (and so cannot be cited or linked). Order of first
// appearance is kept; comparison is case-insensitive.
public static partial class SrsIdExtractor
{
    public static IReadOnlyList<string> Extract(string text)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new List<string>();
        foreach (Match m in RequirementId().Matches(text))
        {
            if (seen.Add(m.Value))
            {
                ids.Add(m.Value);
            }
        }

        return ids;
    }

    // The section heading (SourceChunker.IsSectionHeading) each ID first appears under; IDs before
    // the first heading are absent. A line holding nothing but IDs ("FR-PDE-01", a table cell of a Word
    // table read one cell per line) is not a heading, although it has no lower-case letters.
    public static IReadOnlyDictionary<string, string> SectionsById(string text)
    {
        var sections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? current = null;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (SourceChunker.IsSectionHeading(line) && !IsIdOnlyLine(line))
            {
                current = line.Trim();
            }

            if (current is null)
            {
                continue;
            }

            foreach (Match m in RequirementId().Matches(line))
            {
                sections.TryAdd(m.Value, current);
            }
        }

        return sections;
    }

    // Every ID written in the text, in order, with ranges expanded: "VS-10–VS-13" (en or em dash, or a
    // hyphen with spaces around it) yields VS-10 and VS-13 as Explicit and VS-11, VS-12 as not. A range
    // expands only between IDs of one family (the ID without its trailing number) whose numbers are
    // plain integers rising by at most MaxRangeSpan; numbers keep the first ID's zero padding.
    // Anything else is listed as written. Repeats are kept.
    public const int MaxRangeSpan = 200;

    public static IReadOnlyList<(string Id, bool Explicit)> References(string text)
    {
        var refs = new List<(string, bool)>();
        var matches = RequirementId().Matches(text ?? string.Empty);
        for (var i = 0; i < matches.Count; i++)
        {
            var from = matches[i];
            refs.Add((from.Value, true));
            if (i + 1 >= matches.Count)
            {
                continue;
            }

            var to = matches[i + 1];
            var between = text![(from.Index + from.Length)..to.Index];
            if (!RangeSeparator().IsMatch(between)
                || !TrySplitNumber(from.Value, out var family, out var first, out var width)
                || !TrySplitNumber(to.Value, out var toFamily, out var last, out _)
                || !family.Equals(toFamily, StringComparison.OrdinalIgnoreCase)
                || last <= first || last - first > MaxRangeSpan)
            {
                continue;
            }

            for (var n = first + 1; n < last; n++)
            {
                refs.Add(($"{family}-{n.ToString().PadLeft(width, '0')}", false));
            }
        }

        return refs;
    }

    // "TA-FR-07" -> ("TA-FR", 7, width 2). False for a dotted number ("REQ-3.2.1").
    public static bool TrySplitNumber(string id, out string family, out int number, out int width)
    {
        family = string.Empty;
        number = 0;
        width = 0;
        var dash = id.LastIndexOf('-');
        if (dash <= 0 || !int.TryParse(id[(dash + 1)..], out number) || id[(dash + 1)..].Contains('.'))
        {
            return false;
        }

        family = id[..dash];
        width = id.Length - dash - 1;
        return true;
    }

    // A line of nothing but requirement IDs and list separators ("FR-PDE-01", "BR-PDE-02, BR-PDE-04",
    // "VS-10–VS-13"): a table cell, never a section heading.
    public static bool IsIdOnlyLine(string? line)
    {
        var trimmed = (line ?? string.Empty).Trim();
        if (trimmed.Length == 0 || !RequirementId().IsMatch(trimmed))
        {
            return false;
        }

        return IdsOnlyRest().IsMatch(RequirementId().Replace(trimmed, " "));
    }

    [GeneratedRegex(@"^[\s,;/|–—\-]*$")]
    private static partial Regex IdsOnlyRest();

    // An ID's family: the ID without its trailing number ("TA-FR-07" -> "TA-FR", "REQ-3.2.1" -> "REQ").
    public static string Family(string id) => TrailingNumber().Replace(id, string.Empty);

    // Letters/digits prefix (starting with a capital), optional further "-PART" segments, then a
    // number with optional ".n" levels: FR-012, REQ-3.2.1, TA-FR-01, NFR-7.
    [GeneratedRegex(@"\b[A-Z][A-Z0-9]{1,9}(?:-[A-Z0-9]{1,10})*-\d{1,5}(?:\.\d{1,4})*\b")]
    private static partial Regex RequirementId();

    // Only a dash between two IDs: "VS-10–VS-13", "VS-10 — VS-13", "VS-10 - VS-13".
    [GeneratedRegex(@"^\s*(?:[–—]|\s-\s)\s*$")]
    private static partial Regex RangeSeparator();

    [GeneratedRegex(@"-\d{1,5}(?:\.\d{1,4})*$")]
    private static partial Regex TrailingNumber();
}

// The source IDs a response may cite: InPart, those in the text the model was given (a requirement's
// own sourceIds); InSource, those anywhere in the source (its dependsOnSourceIds may point to a
// requirement in another part).
public sealed record SourceIdScope(IReadOnlySet<string> InPart, IReadOnlySet<string> InSource)
{
    public static SourceIdScope For(string partText, string sourceText) => new(
        SrsIdExtractor.Extract(partText).ToHashSet(StringComparer.OrdinalIgnoreCase),
        SrsIdExtractor.Extract(sourceText).ToHashSet(StringComparer.OrdinalIgnoreCase));
}
