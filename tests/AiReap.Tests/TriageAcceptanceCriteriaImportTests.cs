using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AiReap.Application.Ai;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Application.RequirementSources;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using AiReap.Tests.SrsEval;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AiReap.Tests;

// Triage Assessment acceptance criteria (2026-12-09). The SRS (Fixtures/TriageAssessment: the source text exactly as
// AI-REAP stored it from TriageAssessment_SRS_Final.docx) states its acceptance criteria in "17. Appendix — Acceptance
// Criteria": a Word table read one cell per line (AC ID | Given | When | Then | Related FR/BR). 124 numbered rows
// AC-TA-001..143 are criteria; AC-TA-050 is a numbering note ("not an independent criterion"); nine lettered rows
// AC-TA-050a..e and 051a..d are criteria too - 133 in all. Covered here:
//   1. lettered AC IDs are recognised, and nothing else changes (other ID formats, the repository's other SRS fixtures);
//   2. a numbering note is "not a criterion": never present, missing or other, never extracted;
//   3. a cell that refers back to a row ("AC-TA-020's success condition") does not take that row's passage;
//   4. StatedCriteriaTableImport plans the 133 criteria word for word, deterministically, once per ID;
//   5. after the import, extraction status counts them, a later extraction and an SRS version comparison never
//      duplicate them. Offline: no AI, no SQL, no network.
public class TriageAcceptanceCriteriaImportTests
{
    private static readonly Guid SourceId = Guid.Parse("aa09dfe5-d683-4921-89ef-c57c25670a7e");

    private static readonly string Srs =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "TriageAssessment", "triage-assessment.srs.txt"));

    private static readonly string[] Lettered =
        ["AC-TA-050a", "AC-TA-050b", "AC-TA-050c", "AC-TA-050d", "AC-TA-050e", "AC-TA-051a", "AC-TA-051b", "AC-TA-051c", "AC-TA-051d"];

    // The ID pattern before letter suffixes (2026-12-09), to prove the change adds lettered AC IDs and nothing else.
    private static readonly Regex LegacyId = new(@"\b[A-Z][A-Z0-9]{1,9}(?:-[A-Z0-9]{1,10})*-\d{1,5}(?:\.\d{1,4})*\b");

    private static readonly JsonSerializerOptions Read = new() { PropertyNameCaseInsensitive = true };

    // ---- 1. lettered acceptance-criterion IDs, and only those ---------------------------------------------------

    [Theory]
    [InlineData("AC-TA-050a")]
    [InlineData("AC-01b")]
    [InlineData("GUI-AC-3c")]
    [InlineData("TA-AC-NFR-12d")]
    public void A_lettered_acceptance_criterion_id_is_one_id(string id)
    {
        Assert.Equal([id], SrsIdExtractor.Extract($"see {id} below"));
        Assert.True(SrsIdExtractor.IsIdOnlyLine(id));
        Assert.True(SrsIdExtractor.StartsWithId($"{id} The tab renders"));
    }

    [Theory]
    [InlineData("FR-01a")]       // not an acceptance criterion
    [InlineData("NFR-SEC-2b")]
    [InlineData("REQ-3a")]
    [InlineData("UAT-4a")]       // a weak hint only, not an explicit AC family
    [InlineData("NFR-AC-2b")]    // the first explicit part (NFR) decides: not AC, and its tail "AC-2b" is not an ID either
    [InlineData("FR-AC-7c")]
    [InlineData("AC-01A")]       // upper-case letter
    [InlineData("AC-01ab")]      // two letters
    public void A_letter_after_any_other_id_is_still_not_an_id(string text)
    {
        Assert.Empty(SrsIdExtractor.Extract(text));
    }

    [Fact]
    public void Lettered_ids_keep_their_family_and_never_expand_as_ranges()
    {
        Assert.Equal("AC-TA", SrsIdExtractor.Family("AC-TA-050a"));
        Assert.Equal("AC-TA", SrsIdExtractor.Family("AC-TA-050"));
        Assert.Equal("AC-TA", StagedPartCoverage.Family("AC-TA-050a"));
        Assert.False(SrsIdExtractor.TrySplitNumber("AC-TA-050a", out _, out _, out _));
        Assert.Equal(["AC-TA-050a", "AC-TA-050e"], SrsIdExtractor.References("AC-TA-050a – AC-TA-050e").Select(r => r.Id));
    }

    [Theory]
    [InlineData("FR-012 REQ-3.2.1 TA-FR-01 NFR-7 GUI-SH-01–03 VS-10–VS-13 AC-04 FR-TA-001, BR-TA-011 NFR-TA-CFG-01/02")]
    public void Other_id_formats_are_found_exactly_as_before(string text)
    {
        Assert.Equal(LegacyId.Matches(text).Select(m => m.Value).Distinct(), SrsIdExtractor.Extract(text));
    }

    // Every SRS fixture in the repository other than Triage: the same IDs, inventory and coverage as the old pattern gives.
    public static TheoryData<string> OtherFixtures() => new()
    {
        "NurseRouteManagement/nurse-route-management.srs.txt",
        "NurseRoute/nurse-route.srs.txt",
        "NurseRoute/nurse-route.v2-fixture.srs.txt",
        "Srs/clinic-booking.srs.md",
        "Srs/vague-request.srs.txt"
    };

    [Theory]
    [MemberData(nameof(OtherFixtures))]
    public void Other_projects_sources_find_the_same_ids_and_no_not_criteria(string fixture)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));
        Assert.Equal(LegacyId.Matches(text).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase), SrsIdExtractor.Extract(text));
        var inventory = SourceRequirementInventory.Build(text);
        Assert.Empty(inventory.NotCriterionIds);
        Assert.DoesNotContain(inventory.Items, i => char.IsLetter(i.Id[^1]));
        Assert.Empty(SourceIdCoverage.Compute(text, []).NotCriteria);
    }

    [Fact]
    public void Nurse_route_management_counts_are_unchanged()
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "NurseRouteManagement", "nurse-route-management.srs.txt"));
        var inventory = SourceRequirementInventory.Build(text);
        Assert.Equal((65, 13, 0), (inventory.FunctionalCount, inventory.NonFunctionalCount, inventory.AcceptanceCriterionCount));
        Assert.Empty(inventory.IdsOf(SourceRequirementInventory.Other));
    }

    // ---- 2. the Triage SRS: 133 criteria, one numbering note ----------------------------------------------------

    [Fact]
    public void Triage_states_133_acceptance_criteria_and_one_numbering_note()
    {
        var inventory = SourceRequirementInventory.Build(Srs);

        Assert.Equal(104, inventory.FunctionalCount);
        Assert.Equal(56, inventory.NonFunctionalCount);
        Assert.Equal(133, inventory.AcceptanceCriterionCount);
        Assert.All(Lettered, id => Assert.Equal(SourceRequirementInventory.AcceptanceCriterion, inventory.KindOf(id)));
        Assert.Equal(["AC-TA-050"], inventory.NotCriterionIds);
        Assert.True(inventory.IsNotACriterion("ac-ta-050"));
        Assert.DoesNotContain("AC-TA-050", inventory.IdsOf(SourceRequirementInventory.Other));
        Assert.DoesNotContain("AC-TA-050", inventory.IdsOf(SourceRequirementInventory.AcceptanceCriterion));
        Assert.Equal(13, inventory.IdsOf(SourceRequirementInventory.Other).Count); // GAP-TA-025, TO-BE-01..13 as before
    }

    [Fact]
    public void A_numbering_note_is_never_missing_extracted_or_uncovered()
    {
        var inventory = SourceRequirementInventory.Build(Srs);
        var counts = SourceIdCounting.Count(inventory, []);
        Assert.DoesNotContain("AC-TA-050", counts.MissingIds);
        Assert.Equal(133, counts.MissingIds.Count(id => id.StartsWith("AC-TA", StringComparison.Ordinal)));
        Assert.DoesNotContain("AC-TA-050", counts.OtherIds);

        var coverage = SourceIdCoverage.Compute(Srs, []);
        Assert.Equal(["AC-TA-050"], coverage.NotCriteria);
        Assert.DoesNotContain("AC-TA-050", coverage.Uncovered);
        Assert.All(Lettered, id => Assert.Contains(id, coverage.Uncovered));
    }

    [Theory]
    [InlineData("AC-X-05\n(Numbering note, not an independent criterion: rows AC-X-05a-c follow.)\n—\n—\n—", true)]
    [InlineData("AC-X-05 Not a separate acceptance criterion; see AC-X-06.", true)]
    [InlineData("AC-X-05\nThe criterion is met when the tab renders\nThe tab loads\nIt shows\nFR-X-1", false)]
    [InlineData("FR-X-9\n(Numbering note, not an independent criterion)", false)] // only acceptance criteria are judged
    public void Only_an_acceptance_criterion_row_that_says_so_is_not_a_criterion(string row, bool notACriterion)
    {
        var text = "6. Acceptance criteria\nAC-X-04\nThe user is signed in\nThe page opens\nThe list shows\nFR-X-1\n" + row + "\nAC-X-06\nNo rows\nThe page opens\nAn empty list shows\nFR-X-1";
        var inventory = SourceRequirementInventory.Build(text);
        var id = row.Split('\n', ' ')[0];
        Assert.Equal(notACriterion, inventory.IsNotACriterion(id));
        Assert.Equal(!notACriterion && id.StartsWith("AC"), inventory.IdsOf(SourceRequirementInventory.AcceptanceCriterion).Contains(id));
    }

    // ---- 3. a cell referring back to a row does not take that row's passage --------------------------------------

    [Fact]
    public void A_possessive_back_reference_does_not_define_the_row_it_names()
    {
        var index = SourceEvidenceIndex.Build(Srs);
        Assert.Equal(EvidenceStatus.Verified,
            index.Check("The referral moves to \"Accepted Triage\" directly; the record is finalized", "AC-TA-020").Status);
        // AC-TA-022's own row starts with "AC-TA-020's success condition": still AC-TA-022's passage.
        Assert.Equal(EvidenceStatus.Verified, index.Check("AC-TA-020's success condition", "AC-TA-022").Status);
        Assert.NotEmpty(index.DefinitionsOf("AC-TA-020"));
    }

    // ---- 4. the import plan ------------------------------------------------------------------------------------

    private static StatedCriteriaTableImport.Plan Plan(IEnumerable<string>? savedIds = null, IEnumerable<string>? savedPrints = null) =>
        StatedCriteriaTableImport.Build(SourceId, Srs, savedIds ?? [], savedPrints ?? []);

    [Fact]
    public void The_plan_has_the_133_criteria_in_id_order_without_the_numbering_note()
    {
        var plan = Plan();

        Assert.Empty(plan.Problems);
        Assert.Empty(plan.AlreadySaved);
        Assert.Equal(["AC-TA-050"], plan.NotCriteria);
        Assert.Equal(133, plan.Items.Count);
        Assert.Equal(133, plan.Items.Select(i => i.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain(plan.Items, i => i.Id == "AC-TA-050");
        Assert.All(Lettered, id => Assert.Contains(plan.Items, i => i.Id == id));
        var ids = plan.Items.Select(i => i.Id).ToList();
        Assert.Equal("AC-TA-001", ids[0]);
        Assert.Equal("AC-TA-143", ids[^1]);
        Assert.Equal(["AC-TA-049", "AC-TA-050a", "AC-TA-050b", "AC-TA-050c", "AC-TA-050d", "AC-TA-050e", "AC-TA-051a"],
            ids.SkipWhile(i => i != "AC-TA-049").Take(7));
        Assert.All(plan.Items, i => Assert.Equal(RequirementEvidence.Verified, i.Payload.EvidenceStatus));
    }

    [Fact]
    public void Given_when_and_then_are_the_source_cells_word_for_word()
    {
        var lines = Srs.Split('\n');
        foreach (var item in Plan().Items)
        {
            var at = Array.FindIndex(lines, l => l.Trim() == item.Id);
            Assert.True(at >= 0, item.Id);
            Assert.Equal(at, item.Payload.OriginalPassage!.Line);
            Assert.Equal(lines[at + 1].Trim(), item.Payload.Given);
            Assert.Equal(lines[at + 2].Trim(), item.Payload.When);
            Assert.Equal(lines[at + 3].Trim(), item.Payload.Then);
            Assert.Equal(lines[at + 4].Trim(), item.Payload.Covers);
            Assert.Equal($"{item.Payload.Given}\n{item.Payload.When}\n{item.Payload.Then}", item.Payload.OriginalText);
            Assert.Equal(item.Payload.OriginalText, item.Payload.Description);
            Assert.Equal([item.Id], item.Payload.SourceIds);
            Assert.Equal(item.Id, item.Payload.OriginalId);
            Assert.Equal(RequirementProvenanceFields.Srs, item.Payload.Provenance);
            Assert.StartsWith("17.", item.Payload.SourceSection);
            Assert.Equal(item.Payload.SourceSection, item.Payload.OriginalPassage.Heading);
            Assert.Equal(at + 5, item.Payload.OriginalPassage.EndLine);
            Assert.Equal(SourceId, item.Payload.OriginalPassage.SourceId);
            Assert.All(item.Payload.Evidence, q => Assert.Equal(item.Id, q.SourceId));
        }
    }

    [Fact]
    public void A_lettered_row_and_its_section()
    {
        var item = Plan().Items.Single(i => i.Id == "AC-TA-050a");
        Assert.Equal("The loss-of-muscle-power checkbox is checked", item.Payload.Given);
        Assert.Equal("The tab renders", item.Payload.When);
        Assert.Equal("The six nerve-root checkboxes become visible; checking any one requires its own paired severity-grade dropdown", item.Payload.Then);
        Assert.Equal(["BR-TA-017"], item.Payload.CoversSourceIds);
        Assert.Equal("17.7 Per-Tab Field and Validation Criteria", item.Payload.SourceSection);
    }

    [Fact]
    public void Covered_ids_are_the_exact_requirement_ids_of_the_trace_cell_and_the_rest_stays_as_written()
    {
        var items = Plan().Items.ToDictionary(i => i.Id);

        Assert.Equal(["FR-TA-001", "BR-TA-011"], items["AC-TA-001"].Payload.CoversSourceIds);
        // "NFR-TA-CFG-01/02": both IDs, each as the source defines it.
        Assert.Equal(["NFR-TA-CFG-01", "NFR-TA-CFG-02"], items["AC-TA-005"].Payload.CoversSourceIds);
        // A section reference covers nothing; it stays in Covers.
        Assert.Empty(items["AC-TA-006"].Payload.CoversSourceIds);
        Assert.Equal("Section 3.2", items["AC-TA-006"].Payload.Covers);
        Assert.Equal(["Section 3.2"], items["AC-TA-006"].UnresolvedReferences);
        // "n/a" covers nothing.
        Assert.Empty(items["AC-TA-002"].Payload.CoversSourceIds);
        // A defect ID (D-TA-...) is never a requirement ID: kept in Covers only.
        var withDefect = items.Values.First(i => i.Payload.Covers!.Contains("D-TA-"));
        Assert.DoesNotContain(withDefect.Payload.CoversSourceIds, id => id.Contains("TA-0") && !id.StartsWith("FR-") && !id.StartsWith("BR-") && !id.StartsWith("NFR-"));
        Assert.Contains(withDefect.UnresolvedReferences, r => r.StartsWith("D-TA-"));

        var inventory = SourceRequirementInventory.Build(Srs);
        Assert.All(items.Values.SelectMany(i => i.Payload.CoversSourceIds), id =>
            Assert.Contains(inventory.KindOf(id), new[] { SourceRequirementInventory.Functional, SourceRequirementInventory.NonFunctional }));
        Assert.Equal(105, items.Values.Count(i => i.Payload.CoversSourceIds.Count > 0)); // cross-checked in the rehearsal mapping
    }

    [Fact]
    public void The_plan_is_deterministic_and_never_plans_an_id_twice()
    {
        var first = Plan();
        var second = Plan();
        Assert.Equal(first.Items.Select(i => (i.Id, i.Title, i.Fingerprint, i.DataJson)), second.Items.Select(i => (i.Id, i.Title, i.Fingerprint, i.DataJson)));

        var again = Plan(first.Items.Select(i => i.Id));
        Assert.Empty(again.Items);
        Assert.Equal(133, again.AlreadySaved.Count);

        var byPrint = Plan(savedPrints: first.Items.Take(10).Select(i => i.Fingerprint));
        Assert.Equal(123, byPrint.Items.Count);
        Assert.Equal(first.Items.Take(10).Select(i => i.Id), byPrint.AlreadySaved);
    }

    [Fact]
    public void A_payload_reads_back_as_a_requirement_level_criterion_with_its_fingerprint()
    {
        foreach (var item in Plan().Items)
        {
            var back = JsonSerializer.Deserialize<RequirementAcceptanceCriterionPayload>(item.DataJson, Read)!;
            Assert.Equal(item.Payload.Given, back.Given);
            Assert.Equal(item.Payload.CoversSourceIds, back.CoversSourceIds);
            Assert.Equal(ArtifactFingerprints.ForRequirementAcceptanceCriterion(item.Id, AiResultMerge.Key(back.OriginalText!)), item.Fingerprint);
            Assert.InRange(item.Title.Length, 1, 300);
        }
    }

    [Fact]
    public void A_table_that_does_not_read_cleanly_is_reported_not_guessed()
    {
        var text = string.Join('\n',
            "6. Acceptance criteria", "6.1 Sign in", "AC ID", "Given", "When", "Then", "Related FR/BR",
            "AC-X-01", "A user", "They sign in", "The home page shows", "FR-X-1",
            "AC-X-02", "A user", "They sign in",                                  // two cells missing
            "AC-X-03", "A user", "They sign out", "The sign-in page shows", "FR-X-2", "An extra cell",
            "3. Functional requirements", "FR-X-1 Sign in.", "FR-X-2 Sign out.");
        var plan = StatedCriteriaTableImport.Build(Guid.NewGuid(), text, [], []);

        Assert.Equal(["AC-X-01"], plan.Items.Select(i => i.Id));
        Assert.Contains(plan.Problems, p => p.StartsWith("AC-X-02:"));
        Assert.Contains(plan.Problems, p => p.StartsWith("AC-X-03:"));
        Assert.Equal(["FR-X-1"], plan.Items[0].Payload.CoversSourceIds);
    }

    // ---- 5. after the import: status, a later extraction, an SRS version comparison ------------------------------

    private sealed class World
    {
        public InMemoryAiReapDb Db { get; } = new();
        public RequirementSource Source { get; private set; } = null!;

        public static World Create(string text, Guid sourceId)
        {
            var w = new World();
            var project = new Project { Id = Guid.NewGuid(), Name = "Triage Assessment Module", CreatedByUserId = "phase0-offline-user" };
            w.Source = new RequirementSource
            {
                Id = sourceId, ProjectId = project.Id, SourceType = RequirementSourceType.FileUpload, RawText = text,
                OriginalFileName = "TriageAssessment_SRS_Final.docx", CreatedByUserId = "phase0-offline-user"
            };
            w.Db.Projects.Add(project);
            w.Db.RequirementSources.Add(w.Source);
            return w;
        }

        // As the import script inserts each planned criterion: artifact v1, version 1, fingerprint.
        public void Import(StatedCriteriaTableImport.Plan plan)
        {
            var now = DateTime.UtcNow;
            var n = InMemoryAiReapDb.Rows(Db.Artifacts).Count(a => a.ArtifactType == ArtifactType.RequirementAcceptanceCriterion);
            foreach (var item in plan.Items)
            {
                var artifact = new Artifact
                {
                    Id = Guid.NewGuid(), ProjectId = Source.ProjectId, RequirementSourceId = Source.Id,
                    ArtifactType = ArtifactType.RequirementAcceptanceCriterion, Code = $"RAC-{++n:D3}", Title = item.Title,
                    Status = ArtifactStatus.AiGenerated, Origin = ArtifactOrigin.Ai, DataJson = item.DataJson, CurrentVersion = 1,
                    CreatedByUserId = "phase0-offline-user", CreatedAt = now, UpdatedAt = now
                };
                Db.Artifacts.Add(artifact);
                Db.ArtifactFingerprints.Add(ArtifactFingerprints.Record(artifact, item.Fingerprint, now));
            }
        }

        // A legacy (v4) FR made from an acceptance-criterion row: cites the AC ID, has no Provenance or OriginalId.
        public Artifact AddLegacyFr(string code, params string[] sourceIds)
        {
            var artifact = new Artifact
            {
                Id = Guid.NewGuid(), ProjectId = Source.ProjectId, RequirementSourceId = Source.Id, ArtifactType = ArtifactType.FunctionalRequirement,
                Code = code, Title = code, Status = ArtifactStatus.AiGenerated, Origin = ArtifactOrigin.Ai,
                DataJson = JsonSerializer.Serialize(new FunctionalRequirementPayload { SourceIds = [.. sourceIds], ExpectedResult = "legacy" }),
                CurrentVersion = 1, CreatedByUserId = "phase0-offline-user", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            };
            Db.Artifacts.Add(artifact);
            return artifact;
        }

        public Task<ExtractionStatus?> StatusAsync() => new ExtractionStatusService(Db, new AllowAllProjectAccess()).GetAsync(Source.Id);

        public Task<GenerateRequirementsResult> ExtractAsync(params string[] responses) =>
            new RequirementGenerationService(new ScriptedAiChatClient(responses), Db, new OfflineCurrentUser(), new AllowAllProjectAccess(),
                new NoDocumentsRetriever(), new BatchModeOff(), NullLogger<RequirementGenerationService>.Instance).GenerateAsync(Source.Id);

        public List<Artifact> Of(ArtifactType type) =>
            InMemoryAiReapDb.Rows(Db.Artifacts).Where(a => a.ArtifactType == type).OrderBy(a => a.Code, StringComparer.Ordinal).ToList();
    }

    [Fact]
    public async Task After_the_import_status_counts_133_extracted_criteria_none_missing_and_one_not_a_criterion()
    {
        var w = World.Create(Srs, SourceId);
        var legacy = w.AddLegacyFr("FR-322", "AC-TA-001", "FR-TA-001", "BR-TA-011");
        var before = await w.StatusAsync();
        Assert.Equal(133, before!.Present.AcceptanceCriteria);
        Assert.Equal(0, before.Extracted.AcceptanceCriteria);
        Assert.Contains(before.ReferencedIds, r => r.Id == "AC-TA-001" && r.CitedBy.SequenceEqual(["FR-322"]));
        Assert.Equal(["AC-TA-050"], before.NotCriterionIds);
        Assert.DoesNotContain("AC-TA-050", before.MissingIds);
        Assert.DoesNotContain("AC-TA-050", before.OtherIdList);
        Assert.True(before.Ids.Single(i => i.Id == "AC-TA-050").NotACriterion);

        w.Import(Plan());
        var after = await w.StatusAsync();

        Assert.Equal(133, after!.Extracted.AcceptanceCriteria);
        Assert.DoesNotContain(after.MissingIds, id => id.StartsWith("AC-TA", StringComparison.Ordinal));
        Assert.DoesNotContain(after.ReferencedIds, r => r.Kind == SourceRequirementInventory.AcceptanceCriterion);
        Assert.Equal(0, after.ExtractedWithoutId.AcceptanceCriteria);
        Assert.Equal(["AC-TA-050"], after.NotCriterionIds);
        Assert.Equal("RAC-001", after.Ids.Single(i => i.Id == "AC-TA-001").ArtifactCode);
        // The legacy FR is untouched, and is now covered by a stated criterion through FR-TA-001 / BR-TA-011.
        Assert.Equal(legacy.DataJson, w.Of(ArtifactType.FunctionalRequirement).Single().DataJson);
        Assert.True(StatedCriteriaCoverage.Covers(legacy, w.Of(ArtifactType.RequirementAcceptanceCriterion)));
    }

    // What a later extraction may answer for the criteria table: every criterion again (with and without its letter),
    // the numbering note as a criterion and as an FR, and a criterion filed as an FR.
    private static string LaterExtractionResponse(IEnumerable<StatedCriteriaTableImport.Planned> items)
    {
        var acs = new JsonArray();
        foreach (var item in items)
        {
            acs.Add(new JsonObject
            {
                ["originalId"] = item.Id, ["originalText"] = item.Payload.Then, ["covers"] = item.Payload.Covers,
                ["evidence"] = new JsonArray(new JsonObject { ["from"] = "srs", ["quote"] = item.Payload.Then, ["sourceId"] = item.Id })
            });
        }

        const string note = "(Numbering note, not an independent criterion: the lettered rows AC-TA-050a through AC-TA-050e below continue this same per-tab series for the remaining Injury/Examination field groups.)";
        acs.Add(new JsonObject
        {
            ["originalId"] = "AC-TA-050", ["originalText"] = note,
            ["evidence"] = new JsonArray(new JsonObject { ["from"] = "srs", ["quote"] = "the lettered rows AC-TA-050a through AC-TA-050e below continue this same per-tab series", ["sourceId"] = "AC-TA-050" })
        });
        JsonObject Fr(string id, string text) => new()
        {
            ["title"] = id, ["originalId"] = id, ["originalText"] = text, ["requirementOrigin"] = "explicit", ["actor"] = "User",
            ["processing"] = text, ["expectedResult"] = text,
            ["evidence"] = new JsonArray(new JsonObject { ["from"] = "srs", ["quote"] = text, ["sourceId"] = id })
        };
        return new JsonObject
        {
            ["functionalRequirements"] = new JsonArray(
                Fr("AC-TA-050", "the lettered rows AC-TA-050a through AC-TA-050e below continue this same per-tab series"),
                Fr("AC-TA-050b", "The Knee-Jerk/Achilles-Reflex pair becomes visible, and at least one becomes required")),
            ["nonFunctionalRequirements"] = new JsonArray(),
            ["statedAcceptanceCriteria"] = acs,
            ["suggestedRequirements"] = new JsonArray()
        }.ToJsonString();
    }

    private static string Empty() => new JsonObject
    {
        ["functionalRequirements"] = new JsonArray(), ["nonFunctionalRequirements"] = new JsonArray(),
        ["statedAcceptanceCriteria"] = new JsonArray(), ["suggestedRequirements"] = new JsonArray()
    }.ToJsonString();

    [Fact]
    public async Task A_later_extraction_never_duplicates_an_imported_criterion_nor_saves_the_numbering_note()
    {
        var w = World.Create(Srs, SourceId);
        var plan = Plan();
        w.Import(plan);
        var artifactsBefore = InMemoryAiReapDb.Rows(w.Db.Artifacts).Select(a => (a.Id, a.DataJson)).ToList();

        // The source is large, so extraction runs in parts: the criteria in the first answer, nothing in the rest.
        var responses = new[] { LaterExtractionResponse(plan.Items) }.Concat(Enumerable.Repeat(Empty(), 60)).ToArray();
        await w.ExtractAsync(responses);

        var criteria = w.Of(ArtifactType.RequirementAcceptanceCriterion);
        Assert.Equal(133, criteria.Count);
        Assert.Equal(artifactsBefore, InMemoryAiReapDb.Rows(w.Db.Artifacts).Where(a => artifactsBefore.Any(b => b.Id == a.Id)).Select(a => (a.Id, a.DataJson)).ToList());
        Assert.DoesNotContain(InMemoryAiReapDb.Rows(w.Db.Artifacts), a =>
            a.DataJson.Contains("\"OriginalId\":\"AC-TA-050\"", StringComparison.Ordinal));
        Assert.Empty(w.Of(ArtifactType.FunctionalRequirement));
    }

    [Fact]
    public void An_srs_version_comparison_matches_every_imported_criterion_by_id_and_never_reports_one_new()
    {
        var plan = Plan();
        var baseline = plan.Items.Select(i => new BaselineRequirement(
                Guid.NewGuid(), i.Id.Replace("AC-TA-", "RAC-"), ArtifactType.RequirementAcceptanceCriterion, ArtifactStatus.AiGenerated,
                i.Id, [i.Id], i.Title, i.Payload.OriginalText, i.Payload.Description, InDocument: true, SrsStated: true))
            .Append(new BaselineRequirement(Guid.NewGuid(), "FR-322", ArtifactType.FunctionalRequirement, ArtifactStatus.AiGenerated,
                null, ["AC-TA-001", "FR-TA-001"], "Render eight-tab triage screen", null, null, InDocument: true, SrsStated: false))
            .ToList();
        // The same document again: each criterion staged as an acceptance criterion with its ID and words.
        var staged = plan.Items.Select(i => new ComparedStagedItem(Guid.NewGuid(), StagedRequirementKind.AcceptanceCriterion, i.Id, i.Title, i.Payload.OriginalText)).ToList();

        var changes = SrsRequirementComparer.Compare(staged, baseline);

        Assert.DoesNotContain(changes, c => c.Kind == RequirementChangeKind.New);
        Assert.DoesNotContain(changes, c => c.Kind == RequirementChangeKind.Removed);
        var byStaged = changes.Where(c => c.Staged is not null).ToList();
        Assert.Equal(133, byStaged.Count);
        Assert.All(byStaged, c => Assert.Equal(c.Staged!.OriginalId, c.Existing!.OriginalId));
        Assert.All(byStaged, c => Assert.Equal(ArtifactType.RequirementAcceptanceCriterion, c.Existing!.Type));
        Assert.All(byStaged, c => Assert.Equal(RequirementChangeKind.Unchanged, c.Kind));
    }
}
