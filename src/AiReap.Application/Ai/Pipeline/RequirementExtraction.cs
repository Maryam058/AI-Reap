using System.Text;
using System.Text.RegularExpressions;
using AiReap.Application.Artifacts;
using AiReap.Application.Artifacts.Payloads;

namespace AiReap.Application.Ai.Pipeline;

// RequirementGeneration-v5 — what the server establishes, without AI, about a requirement the model
// says it extracted from the source: its identifier, its own words, its priority and where they are.
// Nothing the model claims is stored unchecked:
//
//   OriginalId        the model's originalId when the source writes that identifier (spelled as the
//                     source spells it); else the first of its sourceIds the source DEFINES (the ID
//                     starts a line - SourceIdCoverage.Classify); else none. Either way only when the
//                     requirement's originalText or one of its "srs" quotes is verified inside that ID's
//                     own passage - citing an ID does not make a requirement that ID.
//   OriginalText      the model's originalText when it is verbatim in the source - inside the ID's own
//                     passage when there is an ID (SourceEvidenceIndex); otherwise the text of the passage
//                     that defines the ID, with the ID itself and page-footer lines removed, whitespace
//                     collapsed, cut at MaxOriginalChars; otherwise none. So it is always the source's
//                     words, never the model's.
//   OriginalPriority  the model's originalPriority only when that word is written in the requirement's
//                     own text or passage.
//   OriginalPassage   the line range of that text in the source, with its section heading, for the
//                     source viewer.
//
// Routing (SuggestionGap): an item the model put in the requirement lists but classified "assumed", or
// "derived" without a verified quote from an answered clarification, states nothing the source or a
// stakeholder said - it is saved as a suggestion instead (gap type "assumption" / "derived"), so an
// inference is never presented as a requirement of the source.
public sealed partial class RequirementExtraction
{
    public const int MaxOriginalChars = 1200;

    private readonly string _text;
    private readonly Guid _sourceId;
    private readonly SourceEvidenceIndex _index;
    private readonly Lazy<SourceReferenceIndex> _references;
    private readonly Dictionary<string, string> _written;
    private readonly HashSet<string> _defined;
    private readonly int[] _lineStarts;

    public RequirementExtraction(Guid sourceId, string? sourceText)
    {
        _sourceId = sourceId;
        _text = sourceText ?? string.Empty;
        _index = SourceEvidenceIndex.Build(_text);
        _references = new Lazy<SourceReferenceIndex>(() => SourceReferenceIndex.Build(sourceId, _text));
        _written = SrsIdExtractor.Extract(_text).GroupBy(i => i, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        _defined = SourceIdCoverage.Classify(_text).Defined.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _lineStarts = LineStarts(_text);
    }

    public sealed record Original(string? Id, string? Text, string? Priority, SourceReferencePayload? Passage);

    // The identifier as the source writes it, or null when the source does not write it.
    public string? Written(string? id) =>
        !string.IsNullOrWhiteSpace(id) && _written.TryGetValue(id.Trim(), out var written) ? written : null;

    public IReadOnlyCollection<string> WrittenIds => _written.Values;

    public Original Resolve(
        string? modelId, IEnumerable<string> sourceIds, string? modelText, string? modelPriority, IEnumerable<EvidenceQuotePayload>? evidence = null)
    {
        // An ID is the requirement's own only when its words are in that ID's passage: the originalText, or
        // one of its "srs" quotes, verifies there. A requirement that merely cites an ID (a note elsewhere
        // saying "as described in FR-001") is not FR-001, so it gets neither FR-001's identity nor its words.
        var srsQuotes = (evidence ?? [])
            .Where(q => string.Equals(q.From?.Trim(), RequirementEvidence.FromSrs, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(q.Quote))
            .Select(q => q.Quote)
            .ToList();

        var originalModelText = modelText;
        // A table whose header reads "ID | The system shall" leaves the model writing "The system shall let
        // the user ..." where the row says "Let the user ...": the header phrase is not in the row, so the
        // text is checked again without it. What is stored is still the source's own words (located below).
        if (!string.IsNullOrWhiteSpace(modelText) && _index.Check(modelText).Status != EvidenceStatus.Verified
            && HeaderPhrase().Match(modelText.TrimStart()) is { Success: true } phrase
            && modelText.TrimStart()[phrase.Length..] is { Length: > 0 } rest
            && _index.Check(rest).Status == EvidenceStatus.Verified)
        {
            modelText = rest;
            srsQuotes.Add(rest);
        }
        bool Supports(string candidate) =>
            (!string.IsNullOrWhiteSpace(modelText) && _index.Check(modelText, candidate).Status == EvidenceStatus.Verified)
            || srsQuotes.Any(q => _index.Check(q, candidate).Status == EvidenceStatus.Verified);
        var id = new[] { Written(modelId) }
            .Concat(sourceIds.Select(Written).Where(s => s is not null && _defined.Contains(s)))
            .OfType<string>()
            .FirstOrDefault(Supports);

        string? text = null;
        (int Start, int End)? range = null;
        (int Start, int End)? Place(string quote)
        {
            var definitions = id is null ? [] : _index.DefinitionsOf(id);
            var places = _index.Locate(quote);
            return places.Cast<(int Start, int End)?>()
                       .FirstOrDefault(p => definitions.Any(d => p!.Value.Start >= d.Start && p.Value.End <= d.End))
                   ?? places.Cast<(int Start, int End)?>().FirstOrDefault();
        }

        if (!string.IsNullOrWhiteSpace(modelText) && _index.Check(modelText, id).Status == EvidenceStatus.Verified)
        {
            text = Collapse(modelText);
            range = Place(modelText);
            if (!ReferenceEquals(modelText, originalModelText) && range is { } located)
            {
                // The text found without the header phrase: store the source's spelling of it (with the punctuation
                // that closes it - the located range covers words only).
                var end = located.End;
                while (end < _text.Length && _text[end] is '.' or '!' or '?' or ';' or ')' or '"' or '\'' or '”' or '’') end++;
                range = located = (located.Start, end);
                text = Collapse(_text[located.Start..located.End]);
            }

            // A text that stops mid-sentence where the requirement's own passage goes on ("... for each rule
            // in" when the row ends "... for each rule in section 7.") is completed to the end of that sentence
            // from the passage, so the stored statement is whole.
            if (id is not null && !SentenceEnds().IsMatch(text) && _index.DefinitionsOf(id) is [var own, ..])
            {
                var passage = PassageText(_text[own.Start..own.End], id);
                if (passage.Length > text.Length && passage.StartsWith(text, StringComparison.Ordinal) && passage[text.Length] == ' ')
                {
                    var close = NextSentenceClose().Match(passage, text.Length);
                    var completed = close.Success ? passage[..(close.Index + close.Length)].TrimEnd() : passage;
                    if (!completed.EndsWith('…') && Place(completed) is { } whole)
                    {
                        text = completed;
                        range = whole;
                    }
                }
            }
        }
        var row = id is not null && _index.DefinitionsOf(id) is [var first, ..] ? TableRow(id, first.Start) : null;
        if (text is null && row?.Requirement is { } cell)
        {
            // A table row: the requirement's own cell, not the cells after it (related rules, references).
            text = Truncate(Collapse(cell.Text));
            range = (cell.Start, cell.End);
        }
        else if (text is null && id is not null && _index.DefinitionsOf(id) is [var definition, ..])
        {
            text = PassageText(_text[definition.Start..definition.End], id);
            range = definition;
        }

        // The priority may sit in its own table cell, so it is looked for in the whole passage that defines
        // the ID (a DOCX table row is one cell per line), as well as in the text found. With none given by
        // the model, a "Priority" column of the requirement's table row is the source's own priority.
        var priorityScopes = (id is null ? [] : _index.DefinitionsOf(id)).Select(d => _text[d.Start..d.End]).ToList();
        if (range is { } r) priorityScopes.Add(_text[r.Start..r.End]);
        else if (text is not null) priorityScopes.Add(text);
        var priority = !string.IsNullOrWhiteSpace(modelPriority) && priorityScopes.Any(s => ContainsWord(s, modelPriority.Trim()))
            ? modelPriority.Trim()
            : row?.Priority;

        return new Original(id, string.IsNullOrWhiteSpace(text) ? null : text, priority,
            range is { } at && text is not null ? Passage(id, text, at.Start, at.End) : null);
    }

    // Whether a resolved item is one the source proposes but does not have: it has no requirement ID of its own,
    // the source does define requirement IDs, and its passage sits in a section that the source itself says is
    // proposed / not built ("The items in the right column are proposed and not built", "Needed for production").
    // Such an item is not a requirement of the source - it is kept as "Proposed in the SRS (not built)"
    // (SuggestedRequirement, gap type proposed_in_source), never as an FR/NFR. An item without an ID anywhere
    // else (a prose requirement) is unchanged.
    public bool IsProposed(Original original)
    {
        if (original.Id is not null || original.Passage?.Line is not int line || _defined.Count == 0) return false;
        return ProposedSectionAt(line) is not null;
    }

    // The heading of the section holding a line when that section (its heading and the text from it down to the
    // line) says its items are proposed / not built; else null.
    public string? ProposedSectionAt(int line)
    {
        if (line < 0 || line >= _lineStarts.Length) return null;
        var sb = new StringBuilder();
        for (var k = line; k >= 0; k--)
        {
            var text = LineText(k).Trim();
            sb.Insert(0, text + "\n");
            if (k < line && SourceChunker.IsSectionHeading(text) && !StartsWithId(text) && !SourceChunker.IsColumnHeaderRow(text))
            {
                return ProposedCue().IsMatch(sb.ToString()) ? text : null;
            }
        }

        return null;
    }

    // The gap type a listed requirement is moved to suggestions under, or null when it stays a requirement.
    public static string? SuggestionGap(string? requirementOrigin, IEnumerable<EvidenceQuotePayload> checkedQuotes) =>
        requirementOrigin?.Trim().ToLowerInvariant() switch
        {
            "assumed" => "assumption",
            "derived" when !checkedQuotes.Any(q => RequirementEvidence.IsVerified(q)
                                                 && string.Equals(q.From?.Trim(), RequirementEvidence.FromClarification, StringComparison.OrdinalIgnoreCase))
                => "derived",
            _ => null
        };

    // "srs" when the source states it, "clarification" when an answered question does.
    public static string ProvenanceOf(string? requirementOrigin) =>
        requirementOrigin?.Trim().ToLowerInvariant() == "derived" ? RequirementProvenanceFields.Clarification : RequirementProvenanceFields.Srs;

    private SourceReferencePayload Passage(string? id, string text, int start, int end)
    {
        var line = LineOf(start);
        var endLine = Math.Max(line + 1, LineOf(Math.Max(start, end - 1)) + 1);
        // A table cell holding only an ID ("FR-PDE-01" on its own line in a DOCX table) looks like a heading
        // to the section index; the section of a requirement is the real heading above it.
        var section = _references.Value.Sections.LastOrDefault(s => !s.TableOfContents && s.Line <= line && !StartsWithId(s.HeadingLine));
        return new SourceReferencePayload
        {
            Label = id ?? "Source passage",
            Start = 0,
            SourceId = _sourceId,
            SectionNumber = section?.Number,
            Heading = section?.HeadingLine.Trim(),
            Line = line,
            EndLine = endLine,
            Anchor = $"L{line}",
            Excerpt = text.Length <= 300 ? text : text[..300].TrimEnd() + "…",
            ExcerptIsQuote = true
        };
    }

    // ---- table rows ------------------------------------------------------------------------------------

    // One cell of a table row: its text and character range in the source.
    private sealed record Cell(string Text, int Start, int End);

    private sealed record Row(Cell? Requirement, string? Priority);

    // Column names read as the requirement's statement, and as its priority.
    [GeneratedRegex(@"^(?:(?:functional\s+|non-?functional\s+)?requirements?(?:\s+(?:text|statement|description))?|description|statement|requirement\s+details?|details|text)$", RegexOptions.IgnoreCase)]
    private static partial Regex RequirementHeader();

    [GeneratedRegex(@"^(?:priority|moscow|importance)(?:\s*\(.*\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex PriorityHeader();

    // The first header cell of a table read one cell per line: "ID", "Req ID", "Requirement ID", "#", "No.".
    [GeneratedRegex(@"^(?:id|req\.?\s*id|requirement\s+id|ref\.?|no\.?|#)$", RegexOptions.IgnoreCase)]
    private static partial Regex IdHeader();

    public const int MaxTableColumns = 8;
    private const int MaxPriorityLength = 25;

    // The requirement's table row, when its ID starts one: either a row written on one line with " | "
    // between cells (the Word extractor today), or a row read one cell per line after a header block of
    // the same width (Word sources uploaded earlier). Cells are named by the table's header row; without a
    // header the requirement is the longest prose cell. Null when the layout is not recognised for certain -
    // then the whole passage is used, as before.
    private Row? TableRow(string id, int definitionStart)
    {
        var index = LineOf(definitionStart);
        var line = LineText(index);
        return line.Contains(" | ") ? PipedRow(id, index, line) : CellPerLineRow(id, index);
    }

    private Row? PipedRow(string id, int index, string line)
    {
        var cells = PipedCells(_lineStarts[index], line);
        var idCell = cells.FindIndex(c => c.Text.StartsWith(id, StringComparison.OrdinalIgnoreCase));
        if (idCell < 0 || cells.Count < 2 || cells.Count > MaxTableColumns) return null;

        List<string>? header = null;
        for (var k = index - 1; k >= 0 && k >= index - 400; k--)
        {
            var candidate = LineText(k);
            if (!candidate.Contains(" | ")) continue;
            var names = candidate.Split('|').Select(c => c.Trim()).ToList();
            if (names.Count == cells.Count && !names.Any(n => SrsIdExtractor.Extract(n).Count > 0))
            {
                header = names;
                break;
            }
        }

        return Named(cells, idCell, header);
    }

    private Row? CellPerLineRow(string id, int index)
    {
        // The header block: an "ID" line, then the other column names, up to the table's first row.
        for (var h = index - 1; h >= 0 && h >= index - 2000; h--)
        {
            if (!IdHeader().IsMatch(LineText(h).Trim())) continue;
            var firstRow = h + 1;
            while (firstRow < _lineStarts.Length && firstRow - h <= MaxTableColumns && !StartsWithId(LineText(firstRow))) firstRow++;
            var width = firstRow - h;
            if (width < 2 || width > MaxTableColumns || firstRow > index) return null;
            var header = Enumerable.Range(h, width).Select(k => LineText(k).Trim()).ToList();
            if (header.Any(n => n.Length == 0 || n.Length > 60)) return null;

            // Every row from the first to this one starts with an ID of the same family, `width` lines apart.
            if ((index - firstRow) % width != 0 || index + width > _lineStarts.Length) return null;
            var family = SrsIdExtractor.Family(id);
            for (var start = firstRow; start <= index; start += width)
            {
                var head = SrsIdExtractor.Extract(LineText(start)).FirstOrDefault();
                if (head is null || !StartsWithId(LineText(start)) || !SrsIdExtractor.Family(head).Equals(family, StringComparison.OrdinalIgnoreCase)) return null;
            }

            // And the row ends where the next row (or the end of the table) begins.
            var after = index + width;
            if (after < _lineStarts.Length && SrsIdExtractor.Extract(LineText(after)).FirstOrDefault() is { } next
                && StartsWithId(LineText(after)) && !SrsIdExtractor.Family(next).Equals(family, StringComparison.OrdinalIgnoreCase)
                && !SourceChunker.IsSectionHeading(LineText(after)))
            {
                return null;
            }

            var cells = Enumerable.Range(index, width).Select(k => new Cell(LineText(k).Trim(), _lineStarts[k], _lineStarts[k] + LineText(k).Length)).ToList();
            return Named(cells, 0, header);
        }

        return null;
    }

    private static Row Named(List<Cell> cells, int idCell, List<string>? header)
    {
        Cell? requirement = null;
        string? priority = null;
        if (header is not null)
        {
            var r = header.FindIndex(n => RequirementHeader().IsMatch(n));
            if (r >= 0 && r != idCell && cells[r].Text.Length > 0) requirement = cells[r];
            var p = header.FindIndex(n => PriorityHeader().IsMatch(n));
            if (p >= 0 && p != idCell && cells[p].Text.Length is > 0 and <= MaxPriorityLength) priority = cells[p].Text;
        }

        // No header naming it: the longest cell of prose (three words or more) that is not the ID.
        requirement ??= cells.Where((c, i) => i != idCell && !SrsIdExtractor.IsIdOnlyLine(c.Text) && c.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 3)
            .MaxBy(c => c.Text.Length);
        return new Row(requirement, priority);
    }

    // The cells of a " | " row with their character ranges (the ID cell's leading text included).
    private static List<Cell> PipedCells(int lineStart, string line)
    {
        var cells = new List<Cell>();
        var position = 0;
        foreach (var raw in line.Split('|'))
        {
            var lead = raw.Length - raw.TrimStart().Length;
            var text = raw.Trim();
            cells.Add(new Cell(text, lineStart + position + lead, lineStart + position + lead + text.Length));
            position += raw.Length + 1;
        }

        return cells;
    }

    private string LineText(int index)
    {
        var start = _lineStarts[index];
        var end = index + 1 < _lineStarts.Length ? _lineStarts[index + 1] : _text.Length;
        return _text[start..end].TrimEnd('\r', '\n');
    }

    private static string Truncate(string text)
    {
        if (text.Length <= MaxOriginalChars) return text;
        var cut = text.LastIndexOf(' ', MaxOriginalChars);
        return text[..(cut > MaxOriginalChars / 2 ? cut : MaxOriginalChars)].TrimEnd() + "…";
    }

    private static bool StartsWithId(string line)
    {
        var trimmed = line.TrimStart();
        return SrsIdExtractor.Extract(trimmed).Any(id => trimmed.StartsWith(id, StringComparison.OrdinalIgnoreCase));
    }

    private int LineOf(int position)
    {
        var index = Array.BinarySearch(_lineStarts, position);
        return index >= 0 ? index : ~index - 1;
    }

    private static int[] LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' || (text[i] == '\r' && (i + 1 >= text.Length || text[i + 1] != '\n'))) starts.Add(i + 1);
        }

        return starts.ToArray();
    }

    // A definition passage as plain text: the leading ID (and any separator after it) dropped, page
    // footers ("Page 3 of 13") dropped, whitespace collapsed, at most MaxOriginalChars at a word boundary.
    private static string PassageText(string passage, string id)
    {
        var lines = passage.Replace("\r\n", "\n").Split('\n')
            .Where(l => !PageFooter().IsMatch(l) && !SourceChunker.IsPageCounter(l))
            .ToList();
        var text = Collapse(string.Join(' ', lines));
        var at = text.IndexOf(id, StringComparison.OrdinalIgnoreCase);
        if (at >= 0 && at <= 12)
        {
            text = LeadingSeparator().Replace(text[(at + id.Length)..], string.Empty);
        }

        if (text.Length > MaxOriginalChars)
        {
            var cut = text.LastIndexOf(' ', MaxOriginalChars);
            text = text[..(cut > MaxOriginalChars / 2 ? cut : MaxOriginalChars)].TrimEnd() + "…";
        }

        return text.Trim();
    }

    private static string Collapse(string text)
    {
        var sb = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text.Trim())
        {
            if (char.IsWhiteSpace(c) || c == '|')
            {
                space = true;
                continue;
            }

            if (space && sb.Length > 0) sb.Append(' ');
            space = false;
            sb.Append(c);
        }

        return sb.ToString();
    }

    private static bool ContainsWord(string text, string word) =>
        Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(word)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase);

    [GeneratedRegex(@"^\s*Page\s+\d+\s+of\s+\d+\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PageFooter();

    // What a source writes over items it has not built: "proposed and not built", "not yet implemented",
    // "Needed for production", "planned for a future release". Plain "proposed" is not enough ("never shows
    // proposed visits" describes a feature).
    [GeneratedRegex(@"proposed\s+(?:and|but)\s+not\s+(?:yet\s+)?(?:built|implemented)|\bnot\s+yet\s+(?:built|implemented)\b|needed\s+for\s+production|planned\s+for\s+(?:a\s+)?(?:future|later)\s+(?:release|phase|version)", RegexOptions.IgnoreCase)]
    private static partial Regex ProposedCue();

    // "The system shall ", "The system must ", "System shall ": a column header phrase, not row text.
    [GeneratedRegex(@"^(?:the\s+)?system\s+(?:shall|must|should|will)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderPhrase();

    // A text that already ends a sentence, and the next sentence end in a passage ("1.5 seconds" is not one).
    [GeneratedRegex(@"[.!?][""'”’)\]]*$")]
    private static partial Regex SentenceEnds();

    [GeneratedRegex(@"[.!?][""'”’)\]]*(?=\s|$)")]
    private static partial Regex NextSentenceClose();

    [GeneratedRegex(@"^[\s:.\-–—|)\]]+")]
    private static partial Regex LeadingSeparator();
}
