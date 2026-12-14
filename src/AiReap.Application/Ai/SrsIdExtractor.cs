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
            var tailEnd = i + 1 < matches.Count ? matches[i + 1].Index : text!.Length;
            AddShorthand(refs, from.Value, text![(from.Index + from.Length)..tailEnd]);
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

    // Shorthand right after an ID for more IDs of its family, as Covers cells write them: "GUI-SH-01–03"
    // (a range to 03: GUI-SH-03 explicit, GUI-SH-02 not), "GUI-VS-01–03, 14" and "GUI-RP-04, 06" (a further
    // number: GUI-VS-14, GUI-RP-06 explicit). A range uses an en/em dash or a hyphen with no space before the
    // number; anything else ends the shorthand.
    private static void AddShorthand(List<(string, bool)> refs, string fromId, string tail)
    {
        var lead = ShorthandTail().Match(tail);
        if (!lead.Success || lead.Length == 0 || !TrySplitNumber(fromId, out var family, out var current, out var width))
        {
            return;
        }

        foreach (Match part in ShorthandPart().Matches(lead.Value))
        {
            var n = int.Parse(part.Groups["n"].Value);
            if (part.Groups["op"].Value != "," && n > current && n - current <= MaxRangeSpan)
            {
                for (var k = current + 1; k < n; k++) refs.Add(($"{family}-{k.ToString().PadLeft(width, '0')}", false));
            }

            refs.Add(($"{family}-{n.ToString().PadLeft(width, '0')}", true));
            current = n;
        }
    }

    [GeneratedRegex(@"^(?:\s*(?:[–—]\s?|-)\d{1,5}\b|\s*,\s*\d{1,5}\b)+")]
    private static partial Regex ShorthandTail();

    [GeneratedRegex(@"(?<op>[–—\-,])\s*(?<n>\d{1,5})")]
    private static partial Regex ShorthandPart();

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
    // "VS-10–VS-13"), including the shorthand a Covers cell uses for more IDs of the same family
    // ("GUI-SH-01–03", "GUI-VS-01–03, 14"): a table cell, never a section heading.
    public static bool IsIdOnlyLine(string? line)
    {
        var trimmed = (line ?? string.Empty).Trim();
        if (trimmed.Length == 0 || !RequirementId().IsMatch(trimmed))
        {
            return false;
        }

        return IdsOnlyRest().IsMatch(RequirementId().Replace(trimmed, " "));
    }

    // As IsIdOnlyLine, also when the line ends with the first half of an ID a line wrap split at a hyphen
    // ("GUI-VS-01–03, 14, GUI-" before "MP-10"): still a wrapped Covers cell, never the start of a row.
    public static bool IsIdOnlyLineAllowingWrap(string? line)
    {
        var trimmed = (line ?? string.Empty).TrimEnd();
        var fragment = WrappedIdStart().Match(trimmed);
        return IsIdOnlyLine(fragment.Success ? trimmed[..fragment.Index] : trimmed);
    }

    // A requirement ID a PDF line wrap split at a hyphen: a line of IDs ending with "GUI-" and the next non-empty line
    // starting with "MP-10". The halves are joined on the first line ("..., GUI-MP-10"; the second line keeps the rest of
    // its text, so line numbers stay) when the joined ID starts a line elsewhere in the text - the document defines it.
    // Otherwise the cell would not read as IDs only (its line could pass for a new row of the ID it starts with) and
    // "MP-10" would pass for an ID the document defines. Returns the text with "\n" line ends.
    public static string JoinWrappedIds(string? text)
    {
        var normalized = (text ?? string.Empty).Replace("\r\n", "\n");
        if (!WrappedIdStartAnyLine().IsMatch(normalized))
        {
            return normalized;
        }

        var lines = normalized.Split('\n');
        var lineStartIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            var rest = line[LineStartPrefix().Match(line).Length..];
            var match = RequirementId().Match(rest);
            if (match.Success && match.Index == 0) lineStartIds.Add(match.Value);
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimEnd();
            var fragment = WrappedIdStart().Match(trimmed);
            if (!fragment.Success || !IsIdOnlyLine(trimmed[..fragment.Index]))
            {
                continue;
            }

            var j = i + 1;
            while (j < lines.Length && j <= i + 2 && lines[j].Trim().Length == 0) j++;
            if (j >= lines.Length || lines[j].Trim().Length == 0)
            {
                continue;
            }

            var next = lines[j];
            var indent = next.Length - next.TrimStart().Length;
            var tail = WrappedIdEnd().Match(next[indent..]);
            var joined = fragment.Value + (tail.Success ? tail.Value : string.Empty);
            if (!tail.Success || !lineStartIds.Contains(joined) || RequirementId().Match(joined) is not { Success: true } whole || whole.Value != joined)
            {
                continue;
            }

            lines[i] = trimmed + tail.Value;
            lines[j] = next[..indent] + next[(indent + tail.Length)..].TrimStart();
        }

        return string.Join('\n', lines);
    }

    // Whether the line (trimmed) starts with a requirement ID that is a whole token ("GUI-SH-04 Each ...").
    public static bool StartsWithId(string? line)
    {
        var trimmed = (line ?? string.Empty).TrimStart();
        var match = RequirementId().Match(trimmed);
        return match.Success && match.Index == 0;
    }

    [GeneratedRegex(@"^(?:[\s,;/|–—\-]|\b\d{1,4}\b)*$")]
    private static partial Regex IdsOnlyRest();

    // The first half of an ID split by a line wrap, ending the line: "GUI-", "TA-FR-" (a whole token, after a space or
    // separator, so a hyphenated word inside prose is never one - the rest of the line must be IDs only as well).
    [GeneratedRegex(@"(?<![A-Za-z0-9\-])[A-Z][A-Z0-9]{1,9}(?:-[A-Z0-9]{1,10})*-$")]
    private static partial Regex WrappedIdStart();

    [GeneratedRegex(@"(?<![A-Za-z0-9\-])[A-Z][A-Z0-9]{1,9}(?:-[A-Z0-9]{1,10})*-[ \t]*$", RegexOptions.Multiline)]
    private static partial Regex WrappedIdStartAnyLine();

    // The second half: "MP-10", "SEC-02", a whole token at the start of the next line.
    [GeneratedRegex(@"^[A-Z0-9]{1,10}(?:-[A-Z0-9]{1,10})*-\d{1,5}(?:\.\d{1,4})*(?![A-Za-z0-9\-])")]
    private static partial Regex WrappedIdEnd();

    // Bullets, "|" table separators, an opening bracket and an optional list number before a line's first ID - the prefix
    // SourceIdCoverage.Classify allows before a defined ID.
    [GeneratedRegex(@"^[\s\-*•·▪◦|\[(]*(?:\d+(?:\.\d+)*[.)]?\s+)?")]
    private static partial Regex LineStartPrefix();

    // An ID's family: the ID without its trailing number ("TA-FR-07" -> "TA-FR", "REQ-3.2.1" -> "REQ", "AC-TA-050a" -> "AC-TA").
    public static string Family(string id) => TrailingNumber().Replace(id, string.Empty);

    // Letters/digits prefix (starting with a capital), optional further "-PART" segments, then a
    // number with optional ".n" levels: FR-012, REQ-3.2.1, TA-FR-01, NFR-7.
    // Acceptance criteria only: one lower-case letter may follow the number ("AC-TA-050a", the lettered rows a
    // criteria table adds between two numbered ones) when the family has a whole "AC" part and no FR/NFR part
    // before it (SourceRequirementInventory.ExplicitKindOfFamily: the kind is AC). "FR-01a", "REQ-3a" or
    // "NFR-AC-2b" are still not IDs, and an upper-case letter never is ("AC-01A").
    [GeneratedRegex(@"\b(?:[A-Z][A-Z0-9]{1,9}(?:-[A-Z0-9]{1,10})*-\d{1,5}(?:\.\d{1,4})*\b|(?<![A-Za-z0-9]-)(?:(?!(?:FR|NFR)-)[A-Z][A-Z0-9]{1,9}-(?:(?!(?:FR|NFR)-)[A-Z0-9]{1,10}-)*)?AC(?:-[A-Z0-9]{1,10})*-\d{1,5}[a-z]\b)")]
    private static partial Regex RequirementId();

    // Only a dash between two IDs: "VS-10–VS-13", "VS-10 — VS-13", "VS-10 - VS-13".
    [GeneratedRegex(@"^\s*(?:[–—]|\s-\s)\s*$")]
    private static partial Regex RangeSeparator();

    // The trailing number, with the letter of a lettered acceptance criterion ("AC-TA-050a" -> family "AC-TA").
    [GeneratedRegex(@"-\d{1,5}(?:\.\d{1,4})*[a-z]?$")]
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
