using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AiReap.Application.Persistence;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace AiReap.Application.Ai;

// P0-4 — which requirement IDs written in a requirement source no saved requirement cites, so a
// requirement the model skipped is visible instead of silently missing. Deterministic; no AI call.
//
// IDs are those SrsIdExtractor finds (its pattern is unchanged), classified by POSITION, never by
// prefix - there is no list of excluded names:
//   defined         the ID starts a line, after an optional bullet, list number, "|" (a table's first
//                   cell) or bracket - the rule SourceEvidenceIndex uses for an ID's passage. Only
//                   defined IDs are expected to be covered.
//   mentioned only  the ID is never defined, only written inside text ("hashed with SHA-256",
//                   "see FR-003"). Listed separately and never counted as missing or covered.
// An ID is covered when a saved FR or NFR of the source that is not Rejected cites it in sourceIds
// (dependsOnSourceIds does not count). IDs cited only by rejected requirements are uncovered, and
// listed again in CoveredOnlyByRejected. A source with no defined ID is NotApplicable: coverage can
// not be checked, which is never reported as complete. IDs compare case-insensitively and are
// listed in source order, as written in the source.
//
// Limits: an ID defined in another layout (a "## FR-001" heading, "Requirement FR-001: ...") is
// reported mentioned-only; a standards table whose first column is "ISO-27001" reports it defined.
//
// Traceability rows. Acceptance criteria and test tables often hold no requirement of their own but
// state, in the source, which requirements they verify ("AC-02 | Click Auto-plan | ... | VS-10–VS-13").
// Requirements are generated from the requirements, not from such rows, so a row is never expected to
// be cited directly. A defined ID that no requirement cites is covered through its row (and listed in
// CoveredByTrace with the IDs it traces to) only when ALL of these hold - otherwise it stays uncovered:
//   - its row comes after a table header that names a trace column (TraceHeader: "Covers", "Verifies",
//     "Traces to", "Satisfies", "Validates", "Requirements covered"), in the same section (a section
//     heading that is not itself such a header ends it);
//   - its row (the definition line up to the next defined ID or section heading; a line of nothing
//     but IDs is the row's wrapped trace cell, unless it starts with an ID of the row's own family)
//     references at least one other ID; ranges ("VS-10–VS-13") expand to the defined IDs between
//     their ends;
//   - every ID the row writes explicitly is defined in the source and of another family than the row
//     ("AC-01" may trace to VS-01, not to AC-02), so a stray mention never becomes a trace;
//   - every ID it traces to is itself cited by a requirement that is not Rejected.
// The trace column is recognised by header wording, so it is found only in English-headed tables.
public sealed partial record SourceIdCoverage(
    string Status,
    int DefinedCount,
    IReadOnlyList<string> Covered,
    IReadOnlyList<string> Uncovered,
    IReadOnlyList<string> CoveredOnlyByRejected,
    IReadOnlyList<string> MentionedOnly,
    IReadOnlyList<SourceIdTrace> CoveredByTrace)
{
    public const string NotApplicable = "not_applicable";
    public const string Complete = "complete";
    public const string Incomplete = "incomplete";

    // The source's IDs, in order of first appearance: those defined somewhere, and those only mentioned.
    public static (IReadOnlyList<string> Defined, IReadOnlyList<string> MentionedOnly) Classify(string? sourceText)
    {
        // An ID a line wrap split ("GUI-" / "MP-10") is read whole (SrsIdExtractor.JoinWrappedIds).
        var text = SrsIdExtractor.JoinWrappedIds(sourceText);
        var all = SrsIdExtractor.Extract(text);
        if (all.Count == 0)
        {
            return ([], []);
        }

        var defined = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var rest = line[LinePrefix().Match(line).Length..];
            var id = SrsIdExtractor.Extract(line).Where(i => StartsWithId(rest, i)).MaxBy(i => i.Length);
            if (id is not null)
            {
                defined.Add(id);
            }
        }

        return (all.Where(defined.Contains).ToList(), all.Where(i => !defined.Contains(i)).ToList());
    }

    // requirements: each saved FR/NFR's sourceIds and whether it is Rejected.
    // An ID the source itself says is not a criterion (SourceRequirementInventory.NotCriterionIds: a numbering note in a
    // criteria table) is not expected to be covered: it is left out of Defined / Uncovered and listed in NotCriteria.
    public static SourceIdCoverage Compute(string? sourceText, IEnumerable<(IEnumerable<string> SourceIds, bool Rejected)> requirements)
    {
        var (allDefined, mentionedOnly) = Classify(sourceText);
        var notCriteria = allDefined.Count == 0 ? [] : SourceRequirementInventory.Build(sourceText).NotCriterionIds;
        var defined = allDefined.Where(id => !notCriteria.Contains(id, StringComparer.OrdinalIgnoreCase)).ToList();
        var cited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var citedByRejected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sourceIds, rejected) in requirements)
        {
            foreach (var id in sourceIds.Where(s => !string.IsNullOrWhiteSpace(s)))
            {
                (rejected ? citedByRejected : cited).Add(id.Trim());
            }
        }

        var traces = Traces(sourceText, defined);
        var coveredByTrace = defined
            .Where(id => !cited.Contains(id) && traces.TryGetValue(id, out var to) && to.All(cited.Contains))
            .Select(id => new SourceIdTrace(id, traces[id]))
            .ToList();
        var tracedIds = coveredByTrace.Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var covered = defined.Where(id => cited.Contains(id) || tracedIds.Contains(id)).ToList();
        var uncovered = defined.Where(id => !cited.Contains(id) && !tracedIds.Contains(id)).ToList();
        var status = defined.Count == 0 ? NotApplicable : uncovered.Count == 0 ? Complete : Incomplete;
        return new SourceIdCoverage(status, defined.Count, covered, uncovered, uncovered.Where(citedByRejected.Contains).ToList(), mentionedOnly, coveredByTrace)
        {
            NotCriteria = notCriteria
        };
    }

    // Defined IDs the source says are not criteria; never covered, uncovered or counted in DefinedCount.
    public IReadOnlyList<string> NotCriteria { get; init; } = [];

    // The traceability rows of the source (see the header comment): row ID -> the defined IDs it
    // traces to, in the order written. Rows that fail a rule are absent.
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Traces(string? sourceText, IReadOnlyCollection<string>? definedIds = null)
    {
        var text = SrsIdExtractor.JoinWrappedIds(sourceText);
        var defined = (definedIds ?? Classify(text).Defined).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var traces = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        if (defined.Count == 0)
        {
            return traces;
        }

        var underTraceHeader = false;
        string? rowId = null;
        var rowRefs = new List<(string Id, bool Explicit)>();

        void CloseRow()
        {
            if (rowId is not null && !traces.ContainsKey(rowId))
            {
                var family = SrsIdExtractor.Family(rowId);
                var refs = rowRefs.Where(r => !r.Id.Equals(rowId, StringComparison.OrdinalIgnoreCase)).ToList();
                var valid = refs.Count > 0
                            && refs.Where(r => r.Explicit).All(r => defined.Contains(r.Id))
                            && refs.All(r => !SrsIdExtractor.Family(r.Id).Equals(family, StringComparison.OrdinalIgnoreCase));
                var to = refs.Where(r => defined.Contains(r.Id)).Select(r => r.Id)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (valid && to.Count > 0)
                {
                    traces[rowId] = to;
                }
            }

            rowId = null;
            rowRefs.Clear();
        }

        foreach (var line in text.Split('\n'))
        {
            var rest = line[LinePrefix().Match(line).Length..];
            var lineIds = SrsIdExtractor.Extract(line);
            var definedHere = lineIds.Where(i => defined.Contains(i) && StartsWithId(rest, i)).MaxBy(i => i.Length);
            if (rowId is not null && lineIds.Count > 0 && IsIdsOnly(line)
                && !SrsIdExtractor.Family(lineIds[0]).Equals(SrsIdExtractor.Family(rowId), StringComparison.OrdinalIgnoreCase))
            {
                // The trace cell wrapped onto its own line ("VS-10–VS-13", "UI-08"): part of the row, not
                // a new one - unless it starts with an ID of the row's own family ("AC-02", the next row).
                rowRefs.AddRange(SrsIdExtractor.References(line));
                continue;
            }

            if (definedHere is not null)
            {
                CloseRow();
                if (underTraceHeader)
                {
                    rowId = definedHere;
                    rowRefs.AddRange(SrsIdExtractor.References(rest[definedHere.Length..]));
                }

                continue;
            }

            if (lineIds.Count == 0 && TraceHeader().IsMatch(line))
            {
                CloseRow();
                underTraceHeader = true;
                continue;
            }

            if (SourceChunker.IsSectionHeading(line))
            {
                CloseRow();
                underTraceHeader = false;
                continue;
            }

            if (rowId is not null)
            {
                rowRefs.AddRange(SrsIdExtractor.References(line));
            }
        }

        CloseRow();
        return traces;
    }

    // The coverage of a source by the FRs, NFRs and (v6) requirement-level acceptance criteria saved for it
    // now, as stored (generated or edited). An extracted criterion cites its own source ID.
    public static async Task<SourceIdCoverage> ForSourceAsync(IAiReapDbContext db, RequirementSource source, CancellationToken cancellationToken)
    {
        var requirements = await db.Artifacts.AsNoTracking()
            .Where(a => a.RequirementSourceId == source.Id
                        && (a.ArtifactType == ArtifactType.FunctionalRequirement || a.ArtifactType == ArtifactType.NonFunctionalRequirement
                            || a.ArtifactType == ArtifactType.RequirementAcceptanceCriterion))
            .Select(a => new { a.Status, a.DataJson })
            .ToListAsync(cancellationToken);
        return Compute(source.RawText, requirements.Select(r => (SourceIdsOf(r.DataJson), r.Status == ArtifactStatus.Rejected)));
    }

    // A payload's sourceIds, whatever the key's case (generation stores PascalCase, edits camelCase);
    // anything that is not an array of strings cites nothing.
    private static IEnumerable<string> SourceIdsOf(string dataJson)
    {
        JsonNode? payload;
        try
        {
            payload = JsonNode.Parse(dataJson);
        }
        catch (JsonException)
        {
            return [];
        }

        var ids = (payload as JsonObject)?.FirstOrDefault(kv => kv.Key.Equals("SourceIds", StringComparison.OrdinalIgnoreCase)).Value;
        return ids is JsonArray array
            ? array.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList()
            : [];
    }

    // The ID is the whole first token of the line, not the start of a longer one ("FR-1" in "FR-12").
    private static bool StartsWithId(string rest, string id) =>
        rest.StartsWith(id, StringComparison.OrdinalIgnoreCase)
        && (rest.Length == id.Length || !(char.IsLetterOrDigit(rest[id.Length]) || rest[id.Length] == '-'));

    // Optional indentation, bullets, "|" table separators or an opening bracket, then an optional list
    // number ("1.", "2)", "3.2.1") - the same prefix SourceEvidenceIndex recognises.
    [GeneratedRegex(@"^[\s\-*•·▪◦|\[(]*(?:\d+(?:\.\d+)*[.)]?\s+)?")]
    private static partial Regex LinePrefix();

    // Nothing but IDs and list or range separators: "VS-10–VS-13", "VS-30, VS-13", "| FR-001 |", and the
    // same-family shorthand of a Covers cell ("GUI-SH-01–03", "GUI-VS-01–03, 14").
    // Also when the line ends with the first half of an ID a wrap split that could not be joined ("GUI-VS-01–03, 14, GUI-"):
    // still the wrapped cell, never a new row of its first ID.
    private static bool IsIdsOnly(string line) => SrsIdExtractor.IsIdOnlyLineAllowingWrap(line);

    // A table header with a trace column: the column name is a whole "|" cell or ends the line
    // ("# Scenario Expected result Covers", "| ID | Verifies | Notes |"), so prose such as "this
    // document covers booking" is not a header.
    [GeneratedRegex(@"(?:^|\||\s)(?:covers|verifies|validates|satisfies|traces\s+to|traced\s+to|requirements?\s+covered)\s*(?:\|.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex TraceHeader();
}

// A defined source ID that no requirement cites, covered because every ID its row in the source
// traces to ("Covers: VS-10–VS-13") is cited by a requirement that is not Rejected.
public sealed record SourceIdTrace(string Id, IReadOnlyList<string> TracesTo);
