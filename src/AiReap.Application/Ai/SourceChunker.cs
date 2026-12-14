using System.Text;
using System.Text.RegularExpressions;

namespace AiReap.Application.Ai;

// Splits a requirement source that is too large for one AI request into parts that each fit
// maxChunkTokens (PromptBudgetReducer's estimate), without losing any of it: every non-blank line
// of the source lands, in order, in exactly one part. Boundaries are chosen from the most logical
// down: a section heading, then a paragraph / blank-line block, then a line (list items, numbered
// requirements), then a sentence, and only for a single sentence larger than a whole part, a word
// boundary. A part never ends on a bare heading, and when a new section starts in the second half
// of a full part, the part is closed before that heading so the section stays together.
public static partial class SourceChunker
{
    public static IReadOnlyList<string> Split(string text, int maxChunkTokens)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChunkTokens, 1);

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim('\n');
        if (Tokens(normalized) <= maxChunkTokens)
        {
            return [normalized];
        }

        var units = new List<Unit>();
        foreach (var block in BlankLines().Split(normalized))
        {
            var trimmed = block.Trim('\n').TrimEnd();
            if (trimmed.Trim().Length == 0)
            {
                continue;
            }

            if (Tokens(trimmed) <= maxChunkTokens)
            {
                var startsSection = IsHeading(trimmed.Split('\n')[0]);
                units.Add(new Unit(trimmed, "\n\n", startsSection, startsSection && !trimmed.Contains('\n')));
                continue;
            }

            AddOversizedBlock(units, trimmed, maxChunkTokens);
        }

        return Pack(units, maxChunkTokens);
    }

    // Separator: what joined this unit to the previous one in the source (dropped at a part start).
    private sealed record Unit(string Text, string Separator, bool StartsSection, bool HeadingOnly);

    private static int Tokens(string text) => PromptBudgetReducer.EstimateTokens(text);

    // Per-unit estimate plus one token for its separator; the sum of per-unit estimates is never
    // below the estimate of the joined text, so a packed part is never over budget.
    private static int Cost(Unit unit) => Tokens(unit.Text) + 1;

    private static void AddOversizedBlock(List<Unit> units, string block, int max)
    {
        var separator = "\n\n";
        foreach (var line in block.Split('\n'))
        {
            if (line.Trim().Length == 0)
            {
                continue;
            }

            if (Tokens(line) <= max)
            {
                var heading = IsHeading(line);
                units.Add(new Unit(line, separator, heading, heading));
            }
            else
            {
                var sentenceSeparator = separator;
                foreach (var sentence in SentenceEnd().Split(line))
                {
                    if (Tokens(sentence) <= max)
                    {
                        units.Add(new Unit(sentence, sentenceSeparator, false, false));
                    }
                    else
                    {
                        foreach (var piece in SplitAtWords(sentence, max))
                        {
                            units.Add(new Unit(piece, sentenceSeparator, false, false));
                            sentenceSeparator = " ";
                        }
                    }

                    sentenceSeparator = " ";
                }
            }

            separator = "\n";
        }
    }

    // Last resort for a single sentence larger than a part: whole words, or fixed slices of a
    // "word" that alone exceeds the budget (every character counts at most one token).
    private static IEnumerable<string> SplitAtWords(string sentence, int max)
    {
        var current = new StringBuilder();
        foreach (var word in sentence.Split(' '))
        {
            var candidate = current.Length == 0 ? word : current + " " + word;
            if (Tokens(candidate) <= max)
            {
                current.Clear().Append(candidate);
                continue;
            }

            if (current.Length > 0)
            {
                yield return current.ToString();
                current.Clear();
            }

            var rest = word;
            while (Tokens(rest) > max)
            {
                yield return rest[..max];
                rest = rest[max..];
            }

            current.Append(rest);
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    private static List<string> Pack(List<Unit> units, int max)
    {
        var parts = new List<string>();
        var current = new List<Unit>();
        var currentCost = 0;

        foreach (var unit in units)
        {
            while (current.Count > 0 && currentCost + Cost(unit) > max)
            {
                var cut = CutIndex(current, max);
                parts.Add(Render(current.GetRange(0, cut)));
                current.RemoveRange(0, cut);
                currentCost = current.Sum(Cost);
            }

            current.Add(unit);
            currentCost += Cost(unit);
        }

        if (current.Count > 0)
        {
            parts.Add(Render(current));
        }

        return parts;
    }

    // Where to close a full part: before the last section heading that starts in its second half,
    // else before a trailing bare heading, else after its last unit. Always >= 1, so packing advances.
    private static int CutIndex(List<Unit> current, int max)
    {
        var prefix = Cost(current[0]);
        var cut = current.Count;
        for (var k = 1; k < current.Count; k++)
        {
            if (current[k].StartsSection && prefix >= max / 2)
            {
                cut = k;
            }

            prefix += Cost(current[k]);
        }

        if (cut == current.Count && current.Count > 1 && current[^1].HeadingOnly)
        {
            cut = current.Count - 1;
        }

        return cut;
    }

    private static string Render(List<Unit> units)
    {
        var sb = new StringBuilder(units[0].Text);
        foreach (var unit in units.Skip(1))
        {
            sb.Append(unit.Separator).Append(unit.Text);
        }

        return sb.ToString();
    }

    // The heading each part sits under: the part's own first line when that is a heading, else
    // the last heading of an earlier part (null before the first heading). Deterministic, so a
    // part's section is the same however often the source is planned.
    public static IReadOnlyList<string?> SectionAnchors(IReadOnlyList<string> parts)
    {
        var anchors = new List<string?>(parts.Count);
        string? current = null;
        foreach (var part in parts)
        {
            var lines = part.Split('\n');
            var first = lines.FirstOrDefault(l => l.Trim().Length > 0)?.Trim();
            anchors.Add(first is not null && IsHeading(first) ? first : current);
            foreach (var line in lines)
            {
                if (IsHeading(line))
                {
                    current = line.Trim();
                }
            }
        }

        return anchors;
    }

    // Whether a line reads as a section heading (the boundaries Split prefers).
    public static bool IsSectionHeading(string line) => IsHeading(line);

    // A page counter a PDF leaves between pages: "14 / 15", "Page 3 of 15".
    public static bool IsPageCounter(string line) => PageCounter().IsMatch(line.Trim());

    // A table's header row read as one line: an ID column name, then up to six column names and no
    // punctuation - "ID The system shall", "ID Area Requirement", "# Check Covers", "Req ID Priority Text".
    // It opens the next table, so it is never part of the requirement row above it.
    public static bool IsColumnHeaderRow(string line) => ColumnHeaderRow().IsMatch(line.Trim());

    private static bool IsHeading(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length is 0 or > 100)
        {
            return false;
        }

        // A PDF table header whose first column is "#" ("# Check Covers") is a row of column names, not a
        // markdown heading: it sits inside its section ("6. Acceptance criteria").
        if (TraceTableHeader().IsMatch(trimmed))
        {
            return false;
        }

        // A page footer a PDF leaves between pages ("14 / 15", "Page 3 of 15") is not a heading.
        if (PageCounter().IsMatch(trimmed))
        {
            return false;
        }

        if (MarkdownHeading().IsMatch(trimmed))
        {
            return true;
        }

        // "Section 7 Reports", "Appendix A", "PART II": a capitalised keyword and a numeral. Not a sentence's
        // wrapped tail ("...each rule in" / "section 7.") nor ordinary words ("part or all of a day").
        if (NamedSection().IsMatch(trimmed))
        {
            return !trimmed.EndsWith('.');
        }

        // A table cell of nothing but requirement IDs ("FR-PDE-01", a Covers cell "GUI-SH-01–03",
        // "GUI-VS-01–03, 14") has no lower-case letters but is not a heading; nor is a requirement row that
        // starts with its ID and ends in a colon ("GUI-SH-04 Each screen shall have a Style popover with:").
        if (SrsIdExtractor.IsIdOnlyLine(trimmed) || (SrsIdExtractor.StartsWithId(trimmed) && trimmed.EndsWith(':')))
        {
            return false;
        }

        // "3.2 Leave approval" - but not a numbered requirement sentence "3. Users must log in.", nor a
        // wrapped line that starts with a measurement ("760 px high, with the map on the right", "15 rows a
        // page"), nor a page counter ("14 / 15"): a heading's title starts with a letter that is not lower-case
        // (a quote or bracket may come first), and section numbers do not reach 100.
        var numbered = NumberedHeading().Match(trimmed);
        if (numbered.Success && !trimmed.EndsWith('.'))
        {
            var title = trimmed[numbered.Groups["title"].Index..].TrimStart('"', '\'', '“', '‘', '(', '[');
            var topLevel = numbered.Groups["num"].Value.Split('.')[0];
            return title.Length > 0 && char.IsLetter(title[0]) && !char.IsLower(title[0])
                && !(topLevel.Length >= 3 && !numbered.Groups["num"].Value.Contains('.'));
        }

        // "LEAVE APPROVAL" or "Functional requirements:"
        var letters = trimmed.Count(char.IsLetter);
        if (letters >= 3 && trimmed.Length <= 80 && !trimmed.Any(char.IsLower))
        {
            return true;
        }

        return trimmed.EndsWith(':') && !trimmed.StartsWith('-') && !trimmed.StartsWith('*');
    }

    [GeneratedRegex(@"\n[ \t]*\n(?:[ \t]*\n)*")]
    private static partial Regex BlankLines();

    [GeneratedRegex(@"(?<=[.!?;])\s+")]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"^#{1,6}\s+\S")]
    private static partial Regex MarkdownHeading();

    // Case-sensitive: "Section", "SECTION", then a number ("7", "3.2"), a Roman numeral or one capital letter.
    [GeneratedRegex(@"^(?:Section|Chapter|Part|Appendix|Module|SECTION|CHAPTER|PART|APPENDIX|MODULE)\s+(?:\d+(?:\.\d+)*|[IVXLC]+|[A-Z])\b")]
    private static partial Regex NamedSection();

    // Case-sensitive "ID" (or "Req ID", "Requirement ID", "No.", "Ref.", "#"), then a capitalised column name
    // and at most five more words, letters only.
    [GeneratedRegex(@"^(?:ID|Req\.?\s?ID|Requirement\s+ID|No\.|Ref\.|#)\s+[A-Z][A-Za-z]*(?:\s+[A-Za-z]+){0,5}$")]
    private static partial Regex ColumnHeaderRow();

    // "14 / 15", "3/15", "Page 3 of 15", "Page 3".
    [GeneratedRegex(@"^(?:\d{1,4}\s*/\s*\d{1,4}|Page\s+\d{1,4}(?:\s*(?:of|/)\s*\d{1,4})?)$", RegexOptions.IgnoreCase)]
    private static partial Regex PageCounter();

    [GeneratedRegex(@"^(?<num>\d+(?:\.\d+)*)\.?\s+(?<title>\S)")]
    private static partial Regex NumberedHeading();

    // "# Check Covers", "# Scenario Expected result Verifies": "#" then column names ending in a trace column.
    [GeneratedRegex(@"^#\s+\S.*\s(?:Covers|Verifies|Validates|Satisfies|Traces to)$")]
    private static partial Regex TraceTableHeader();
}
