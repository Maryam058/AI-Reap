using System.Text.Json;
using System.Text.Json.Nodes;
using AiReap.Application.Ai;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Application.Traceability;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using AiReap.Tests.SrsEval;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AiReap.Tests;

// Nurse Route Management SRS v2.0 (Fixtures/NurseRouteManagement: the source text exactly as AI-REAP stored it from
// the uploaded PDF). The SRS states 65 FRs (FR-DASH/AUTO/MAN/CAL/OPS/NUR/PAT) and 13 NFRs, plus 18 items in §10
// "Needed for production" that it says are "proposed and not built". The PDF text prints page text before tables, so
// FR-PAT-1..9 sit under "7. Business rules", a wrapped row tail reads "section 7.", and page counters ("14 / 15")
// separate pages. Count investigation 2026-12-08 (Phase 2): classification, headings, passages, proposed items and
// the shared counting rule. Offline: InMemoryAiReapDb and a scripted model response - no AI, no SQL, no network.
public class NurseRouteManagementCountTests
{
    private static readonly string Srs =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "NurseRouteManagement", "nurse-route-management.srs.txt")).Replace("\r\n", "\n");

    private static readonly JsonSerializerOptions Read = new() { PropertyNameCaseInsensitive = true };

    private static IEnumerable<string> Range(string family, int from, int to) => Enumerable.Range(from, to - from + 1).Select(n => $"{family}-{n}");

    private static readonly string[] FrIds =
        Range("FR-DASH", 1, 10).Concat(Range("FR-AUTO", 1, 9)).Concat(Range("FR-MAN", 1, 5)).Concat(Range("FR-CAL", 1, 4))
            .Concat(Range("FR-OPS", 1, 13)).Concat(Range("FR-NUR", 1, 15)).Concat(Range("FR-PAT", 1, 9)).ToArray();

    // ---- 1. classification: an explicit FR- / NFR- / AC- prefix decides ------------------------------------

    [Fact]
    public void Inventory_counts_65_functional_and_13_non_functional_ids_including_FR_PAT_under_the_business_rules_heading()
    {
        var inventory = SourceRequirementInventory.Build(Srs);

        Assert.Equal(65, inventory.FunctionalCount);
        Assert.Equal(13, inventory.NonFunctionalCount);
        Assert.Equal(0, inventory.AcceptanceCriterionCount);
        Assert.Empty(inventory.IdsOf(SourceRequirementInventory.Other));
        Assert.Equal(FrIds.Order(StringComparer.Ordinal), inventory.IdsOf(SourceRequirementInventory.Functional).Order(StringComparer.Ordinal));
        Assert.All(Range("FR-PAT", 1, 9), id => Assert.Equal(SourceRequirementInventory.Functional, inventory.KindOf(id)));
    }

    [Theory]
    [InlineData("FR-PAT", SourceRequirementInventory.Functional)]
    [InlineData("NFR-SEC", SourceRequirementInventory.NonFunctional)]
    [InlineData("AC-TA", SourceRequirementInventory.AcceptanceCriterion)]
    [InlineData("NFR-TA-SEC", SourceRequirementInventory.NonFunctional)]
    [InlineData("GUI-FR", SourceRequirementInventory.Functional)]
    [InlineData("FR-ACC", SourceRequirementInventory.Functional)] // first explicit part wins; "ACC" is not one
    [InlineData("TA-AC-NFR", SourceRequirementInventory.AcceptanceCriterion)]
    [InlineData("GUI-NF", null)]
    [InlineData("REQ", null)]
    [InlineData("UAT", null)]
    [InlineData("BR", null)]
    public void Only_FR_NFR_and_AC_family_parts_are_explicit_kinds(string family, string? kind) =>
        Assert.Equal(kind, SourceRequirementInventory.ExplicitKindOfFamily(family));

    [Fact]
    public void An_explicit_prefix_beats_the_heading_but_weak_prefixes_still_follow_the_heading()
    {
        var text = string.Join('\n',
            "3. Functional requirements",
            "AC-TA-01 The triage form shows the score.",
            "AC-TA-02 The triage form shows the band.",
            "5. Non-functional requirements",
            "REQ-1 Pages load within two seconds.",
            "REQ-2 Data is encrypted at rest.",
            "7. Business rules",
            "FR-X-1 Let the user sign in.",
            "BR-1 A nurse works at most ten hours.");

        var inventory = SourceRequirementInventory.Build(text);

        Assert.Equal(SourceRequirementInventory.AcceptanceCriterion, inventory.KindOf("AC-TA-01"));
        Assert.Equal(SourceRequirementInventory.NonFunctional, inventory.KindOf("REQ-1"));
        Assert.Equal(SourceRequirementInventory.Functional, inventory.KindOf("FR-X-1"));
        Assert.Equal(SourceRequirementInventory.Other, inventory.KindOf("BR-1"));
        Assert.Equal(["BR-1"], inventory.IdsOf(SourceRequirementInventory.Other));
    }

    // ---- 2. headings ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData("section 7.")]
    [InlineData("part or all of a day")]
    [InlineData("14 / 15")]
    [InlineData("3/15")]
    [InlineData("Page 3 of 15")]
    [InlineData("Section 7.")]
    [InlineData("ID The system shall")]
    public void Pdf_fragments_are_not_section_headings(string line) => Assert.False(SourceChunker.IsSectionHeading(line));

    [Theory]
    [InlineData("Section 7 Reports")]
    [InlineData("Appendix A")]
    [InlineData("PART II")]
    [InlineData("3.2 Auto Assignment")]
    [InlineData("4. Field Ops module")]
    [InlineData("10. Limitations and production requirements")]
    [InlineData("7. Business rules")]
    [InlineData("2 \"Quoted\" heading")]
    public void Real_headings_still_are(string line) => Assert.True(SourceChunker.IsSectionHeading(line));

    [Theory]
    [InlineData("ID The system shall", true)]
    [InlineData("ID Area Requirement", true)]
    [InlineData("# Check Covers", true)]
    [InlineData("Req ID Priority Text", true)]
    [InlineData("ID", false)]
    [InlineData("ID cards are scanned at the door.", false)]
    [InlineData("FR-DASH-1 Let the user choose a speciality", false)]
    public void Table_header_rows_are_recognised(string line, bool header) => Assert.Equal(header, SourceChunker.IsColumnHeaderRow(line));

    [Fact]
    public void Section_labels_no_longer_come_from_page_counters_or_sentence_tails()
    {
        var sections = SrsIdExtractor.SectionsById(Srs).Values.Distinct().ToList();

        Assert.DoesNotContain(sections, s => s.Contains(" / 15") || s == "section 7." || s == "part or all of a day");
    }

    // ---- 3. passages and original text ---------------------------------------------------------------------

    [Theory]
    [InlineData("FR-DASH-10")]
    [InlineData("FR-AUTO-9")]
    [InlineData("FR-MAN-5")]
    [InlineData("FR-NUR-6")]
    public void A_passage_ends_before_the_next_tables_header_row(string id)
    {
        var index = SourceEvidenceIndex.Build(Srs);
        var passage = Srs[index.DefinitionsOf(id)[0].Start..index.DefinitionsOf(id)[0].End];

        Assert.DoesNotContain("ID The system shall", passage);
    }

    [Fact]
    public void A_page_counter_is_dropped_from_original_text_but_does_not_cut_a_row_that_continues_on_the_next_page()
    {
        var text = "3. Requirements\nID The system shall\nFR-A-1 Show the plan for the selected\n4 / 15\nday only.\nFR-A-2 Print it.\n";
        var extraction = new RequirementExtraction(Guid.NewGuid(), text);

        var original = extraction.Resolve("FR-A-1", ["FR-A-1"], null, null,
            [new EvidenceQuotePayload { From = "srs", Quote = "Show the plan for the selected", SourceId = "FR-A-1" }]);

        Assert.Equal(("FR-A-1", "Show the plan for the selected day only."), (original.Id, original.Text));
    }

    [Fact]
    public void A_header_phrase_before_the_row_text_is_dropped_and_the_source_spelling_kept()
    {
        var extraction = new RequirementExtraction(Guid.NewGuid(), Srs);
        var text = "The system shall let the user pick a date and filter the appointment pool by speciality or service, without narrowing the eligible nurses.";

        var original = extraction.Resolve("FR-AUTO-1", ["FR-AUTO-1"], text, null,
            [new EvidenceQuotePayload { From = "srs", Quote = "filter the appointment pool by speciality or service", SourceId = "FR-AUTO-1" }]);

        Assert.Equal("FR-AUTO-1", original.Id);
        Assert.Equal("Let the user pick a date and filter the appointment pool by speciality or service, without narrowing the eligible nurses.", original.Text);
        Assert.Equal("3.2 Auto Assignment", original.Passage!.Heading);
    }

    [Fact]
    public void A_text_cut_mid_sentence_is_completed_from_the_requirements_own_passage()
    {
        var extraction = new RequirementExtraction(Guid.NewGuid(), Srs);

        var original = extraction.Resolve("FR-MAN-2", ["FR-MAN-2"], "Show a live pass or fail result for each rule in", null);

        Assert.Equal("FR-MAN-2", original.Id);
        Assert.Equal("Show a live pass or fail result for each rule in section 7.", original.Text);
    }

    [Fact]
    public void A_whole_sentence_is_not_extended_and_a_hyphen_wrapped_word_still_resolves()
    {
        var extraction = new RequirementExtraction(Guid.NewGuid(), Srs);

        var cal2 = extraction.Resolve("FR-CAL-2", ["FR-CAL-2"], "Show a weekly table.", null);
        Assert.Equal(("FR-CAL-2", "Show a weekly table."), (cal2.Id, cal2.Text));

        var dash10 = extraction.Resolve("FR-DASH-10", ["FR-DASH-10"], null, null,
            [new EvidenceQuotePayload { From = "srs", Quote = "Pick up visits confirmed elsewhere", SourceId = "FR-DASH-10" }]);
        Assert.Equal("Pick up visits confirmed elsewhere without a manual reload.", dash10.Text);
    }

    // ---- 4. proposed and not built -------------------------------------------------------------------------

    [Theory]
    [InlineData("Real accounts, secret credentials, reset and session expiry", true)]   // page 14, the 18th item
    [InlineData("Office screen that reports it and lists the affected visits", true)]  // page 15
    [InlineData("Screens refresh about every 1.5 seconds when something changes.", false)] // prose, section 6
    public void Only_id_less_items_in_the_section_the_srs_marks_proposed_are_proposed(string text, bool proposed)
    {
        var extraction = new RequirementExtraction(Guid.NewGuid(), Srs);
        var original = extraction.Resolve(null, [], text, null);

        Assert.NotNull(original.Passage);
        Assert.Null(original.Id);
        Assert.Equal(proposed, extraction.IsProposed(original));
    }

    [Fact]
    public void An_item_with_its_own_id_is_never_proposed_and_a_source_without_ids_has_no_proposed_items()
    {
        var extraction = new RequirementExtraction(Guid.NewGuid(), Srs);
        Assert.False(extraction.IsProposed(extraction.Resolve("NFR-PERF-1", ["NFR-PERF-1"], "Bulk planning of 40 requests for 20 nurses takes under 1 second", null)));

        var plain = "1. Scope\nThe app plans routes.\n2. Limitations\nThe items below are proposed and not built.\nOffline handling for field nurses.";
        var noIds = new RequirementExtraction(Guid.NewGuid(), plain);
        Assert.False(noIds.IsProposed(noIds.Resolve(null, [], "Offline handling for field nurses.", null)));
    }

    // ---- 5. extraction end to end: proposed items are saved apart -------------------------------------------

    private sealed class World
    {
        public InMemoryAiReapDb Db { get; } = new();
        public RequirementSource Source { get; private set; } = null!;

        public static World Create(string text)
        {
            var w = new World();
            var project = new Project { Id = Guid.NewGuid(), Name = "Nurse Route Management", CreatedByUserId = "phase0-offline-user" };
            w.Source = new RequirementSource
            {
                Id = Guid.NewGuid(), ProjectId = project.Id, SourceType = RequirementSourceType.FileUpload, RawText = text,
                OriginalFileName = "Nurse Route Management SRS v2.0.pdf", CreatedByUserId = "phase0-offline-user"
            };
            w.Db.Projects.Add(project);
            w.Db.RequirementSources.Add(w.Source);
            return w;
        }

        public Task<GenerateRequirementsResult> GenerateAsync(string response) =>
            new RequirementGenerationService(new ScriptedAiChatClient(response), Db, new OfflineCurrentUser(), new AllowAllProjectAccess(),
                new NoDocumentsRetriever(), new BatchModeOff(), NullLogger<RequirementGenerationService>.Instance).GenerateAsync(Source.Id);

        public Task<ExtractionStatus?> StatusAsync() => new ExtractionStatusService(Db, new AllowAllProjectAccess()).GetAsync(Source.Id);

        public List<Artifact> Of(ArtifactType type) =>
            InMemoryAiReapDb.Rows(Db.Artifacts).Where(a => a.ArtifactType == type).OrderBy(a => a.Code, StringComparer.Ordinal).ToList();

        public Artifact Add(ArtifactType type, string code, object payload, ArtifactStatus status = ArtifactStatus.AiGenerated)
        {
            var artifact = new Artifact
            {
                Id = Guid.NewGuid(), ProjectId = Source.ProjectId, RequirementSourceId = Source.Id, ArtifactType = type, Code = code, Title = code,
                Status = status, Origin = ArtifactOrigin.Ai, DataJson = JsonSerializer.Serialize(payload), CurrentVersion = 1,
                CreatedByUserId = "phase0-offline-user", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            };
            Db.Artifacts.Add(artifact);
            return artifact;
        }
    }

    private static JsonObject Fr(string? id, string text, string? quote = null) => new()
    {
        ["title"] = text.Length > 40 ? text[..40] : text, ["actor"] = "Office user", ["priority"] = "Medium", ["originalId"] = id, ["originalText"] = text,
        ["description"] = text, ["expectedResult"] = text, ["sourceIds"] = id is null ? new JsonArray() : new JsonArray(id), ["requirementOrigin"] = "explicit",
        ["evidence"] = new JsonArray(new JsonObject { ["from"] = "srs", ["quote"] = quote ?? text, ["sourceId"] = id })
    };

    private static JsonObject Nfr(string? id, string text, string category) => new()
    {
        ["title"] = text.Length > 40 ? text[..40] : text, ["category"] = category, ["originalId"] = id, ["originalText"] = text, ["description"] = text,
        ["sourceIds"] = id is null ? new JsonArray() : new JsonArray(id), ["requirementOrigin"] = "explicit",
        ["evidence"] = new JsonArray(new JsonObject { ["from"] = "srs", ["quote"] = text, ["sourceId"] = id })
    };

    private static readonly string Response = new JsonObject
    {
        ["functionalRequirements"] = new JsonArray(
            Fr("FR-DASH-10", "Pick up visits confirmed elsewhere without a manual reload."),
            Fr("FR-AUTO-1", "The system shall let the user pick a date and filter the appointment pool by speciality or service, without narrowing the eligible nurses.",
                "filter the appointment pool by speciality or service"),
            Fr("FR-MAN-2", "Show a live pass or fail result for each rule in", "Show a live pass or fail result for each rule"),
            Fr("FR-PAT-1", "Sign a patient in with patient reference and 4-digit PIN, with the same attempt limit as nurses."),
            Fr(null, "Office screen that reports it and lists the affected visits"),
            Fr(null, "Screens refresh about every 1.5 seconds when something changes.")),
        ["nonFunctionalRequirements"] = new JsonArray(
            Nfr("NFR-SEC-1", "Office passwords are PBKDF2-SHA256 hashes, with failed attempts throttled.", "Security"),
            Nfr(null, "Real accounts, secret credentials, reset and session expiry", "Security")),
        ["statedAcceptanceCriteria"] = new JsonArray(),
        ["suggestedRequirements"] = new JsonArray()
    }.ToJsonString();

    private static FunctionalRequirementPayload FrOf(Artifact a) => JsonSerializer.Deserialize<FunctionalRequirementPayload>(a.DataJson, Read)!;
    private static SuggestedRequirementPayload SugOf(Artifact a) => JsonSerializer.Deserialize<SuggestedRequirementPayload>(a.DataJson, Read)!;

    [Fact]
    public async Task Proposed_items_are_saved_as_proposed_in_the_srs_never_as_requirements_and_never_twice()
    {
        var w = World.Create(Srs);
        var result = await w.GenerateAsync(Response);

        var frs = w.Of(ArtifactType.FunctionalRequirement).Select(FrOf).ToList();
        Assert.Equal(5, frs.Count); // 4 with IDs + the prose statement without one
        var byId = frs.Where(f => f.OriginalId is not null).ToDictionary(f => f.OriginalId!);
        Assert.Equal("Let the user pick a date and filter the appointment pool by speciality or service, without narrowing the eligible nurses.", byId["FR-AUTO-1"].OriginalText);
        Assert.Equal("Show a live pass or fail result for each rule in section 7.", byId["FR-MAN-2"].OriginalText);
        // Known limit (PDF reading order, kept out of this phase): the PDF text prints "7. Business rules" above the FR-PAT
        // table, so the heading found from the text is that one. Its kind is still functional (explicit FR- prefix).
        Assert.Equal("7. Business rules", byId["FR-PAT-1"].OriginalPassage!.Heading);
        Assert.Contains(frs, f => f.OriginalId is null && f.OriginalText == "Screens refresh about every 1.5 seconds when something changes.");
        Assert.Single(w.Of(ArtifactType.NonFunctionalRequirement));

        var proposed = w.Of(ArtifactType.SuggestedRequirement);
        Assert.Equal(2, proposed.Count);
        Assert.Equal(2, result.ProposedInSource.Count);
        Assert.All(proposed, a =>
        {
            var p = SugOf(a);
            Assert.True(p.IsProposedInSource);
            Assert.Equal(SuggestedRequirementPayload.SrsProposedProvenance, p.Provenance);
            Assert.Equal("10. Limitations and production requirements", p.SourceSection);
            Assert.Equal(p.SourceSection, p.OriginalPassage!.Heading);
            Assert.Equal(RequirementEvidence.Verified, p.EvidenceStatus);
            Assert.Empty(p.RelatedSourceIds);
            Assert.Equal(ArtifactStatus.AiGenerated, a.Status);
        });
        var security = proposed.Select(SugOf).Single(p => p.RequirementType == SuggestedRequirementPayload.NonFunctional);
        Assert.Equal(("Real accounts, secret credentials, reset and session expiry", "Security"), (security.OriginalText, security.Category));
        // Fingerprinted like any extracted item, so a retry finds them.
        Assert.Equal(2, InMemoryAiReapDb.Rows(w.Db.ArtifactFingerprints).Count(f => f.ArtifactType == ArtifactType.SuggestedRequirement));

        // A second run of the same response saves nothing new.
        var again = await w.GenerateAsync(Response);
        Assert.Empty(again.ProposedInSource);
        Assert.Equal(2, w.Of(ArtifactType.SuggestedRequirement).Count);
        Assert.Equal(5, w.Of(ArtifactType.FunctionalRequirement).Count);
    }

    [Fact]
    public async Task Status_counts_ids_not_artifacts_and_keeps_proposed_items_out_of_ai_suggestions()
    {
        var w = World.Create(Srs);
        await w.GenerateAsync(Response);

        var status = (await w.StatusAsync())!;

        Assert.Equal(new ExtractionKindCounts(65, 13, 0), status.Present);
        Assert.Equal(new ExtractionKindCounts(4, 1, 0), status.Extracted);
        Assert.Equal(new ExtractionKindCounts(1, 0, 0), status.ExtractedWithoutId);
        Assert.Equal(new ExtractionProposedCounts(1, 1, 2), status.Proposed);
        Assert.Equal(73, status.MissingIds.Count);
        Assert.Equal(0, status.OtherIds);
        Assert.Empty(status.OtherIdList);
        Assert.Equal(0, status.Suggestions.Pending);
        Assert.Equal(0, status.NeedsClarification.UnclearRequirementSuggestions);
        Assert.Equal(new ExtractionKindCounts(0, 0, 0), status.AdditionalGeneration.Generated);
        Assert.NotEqual(AdditionalGenerationStatus.Completed, status.AdditionalGeneration.State);
    }

    // The live project as Phase 1B leaves it: 65 FR + 13 NFR by ID, 18 proposed items (11 FR, 7 NFR incl. SUG-018).
    [Fact]
    public async Task The_corrected_project_reads_65_13_0_present_and_extracted_with_the_proposed_items_apart()
    {
        var w = World.Create(Srs);
        var inventory = SourceRequirementInventory.Build(Srs);
        var n = 0;
        foreach (var id in inventory.IdsOf(SourceRequirementInventory.Functional))
            w.Add(ArtifactType.FunctionalRequirement, $"FR-{++n:000}", new FunctionalRequirementPayload { OriginalId = id, SourceIds = [id], Provenance = "srs" });
        n = 0;
        foreach (var id in inventory.IdsOf(SourceRequirementInventory.NonFunctional))
            w.Add(ArtifactType.NonFunctionalRequirement, $"NFR-{++n:000}", new NonFunctionalRequirementPayload { OriginalId = id, SourceIds = [id], Provenance = "srs", Category = "Security" });
        for (var i = 1; i <= 18; i++)
            w.Add(ArtifactType.SuggestedRequirement, $"SUG-{i:000}", new SuggestedRequirementPayload
            {
                RequirementType = i <= 11 ? SuggestedRequirementPayload.Functional : SuggestedRequirementPayload.NonFunctional,
                GapType = SuggestedRequirementPayload.ProposedInSource, Provenance = SuggestedRequirementPayload.SrsProposedProvenance,
                OriginalText = $"Proposed item {i}", Reason = "The SRS lists this as proposed and not built."
            });

        var status = (await w.StatusAsync())!;

        Assert.Equal(new ExtractionKindCounts(65, 13, 0), status.Present);
        Assert.Equal(new ExtractionKindCounts(65, 13, 0), status.Extracted);
        Assert.Equal(new ExtractionKindCounts(0, 0, 0), status.ExtractedWithoutId);
        Assert.Empty(status.MissingIds);
        Assert.Equal(new ExtractionProposedCounts(11, 7, 18), status.Proposed);
        Assert.Equal(0, status.Suggestions.Pending);
        Assert.NotEqual(AdditionalGenerationStatus.Completed, status.AdditionalGeneration.State);
    }

    // The live project before Phase 1B: the 17 proposed items are still FR/NFR without an ID.
    [Fact]
    public async Task Before_the_proposed_items_are_moved_they_count_as_extracted_without_an_srs_id()
    {
        var w = World.Create(Srs);
        var inventory = SourceRequirementInventory.Build(Srs);
        var n = 0;
        foreach (var id in inventory.IdsOf(SourceRequirementInventory.Functional))
            w.Add(ArtifactType.FunctionalRequirement, $"FR-{++n:000}", new FunctionalRequirementPayload { OriginalId = id, SourceIds = [id], Provenance = "srs" });
        for (var i = 0; i < 11; i++)
            w.Add(ArtifactType.FunctionalRequirement, $"FR-{++n:000}", new FunctionalRequirementPayload { Provenance = "srs", OriginalText = $"Proposed {i}" });

        var status = (await w.StatusAsync())!;

        Assert.Equal(new ExtractionKindCounts(65, 0, 0), status.Extracted);
        Assert.Equal(new ExtractionKindCounts(11, 0, 0), status.ExtractedWithoutId);
        Assert.Equal(13, status.MissingIds.Count); // the NFRs in this test
    }

    [Fact]
    public void Shared_counting_never_counts_an_id_twice_and_lists_other_ids()
    {
        var inventory = new SourceRequirementInventory([
            new("FR-1", SourceRequirementInventory.Functional, null), new("FR-2", SourceRequirementInventory.Functional, null),
            new("NFR-1", SourceRequirementInventory.NonFunctional, null), new("BR-1", SourceRequirementInventory.Other, null)]);

        var counts = SourceIdCounting.Count(inventory, (id, _) => id is "FR-1" or "BR-1");

        Assert.Equal(new ExtractionKindCounts(2, 1, 0), counts.Present);
        Assert.Equal(new ExtractionKindCounts(1, 0, 0), counts.Extracted);
        Assert.Equal(["FR-2", "NFR-1"], counts.MissingIds);
        Assert.Equal(["BR-1"], counts.OtherIds);
    }

    // ---- 6. decisions keep a proposed item's record -------------------------------------------------------

    private static SuggestedRequirementPayload ProposedPayload(string type = SuggestedRequirementPayload.NonFunctional) => new()
    {
        RequirementType = type, Description = "Real accounts, secret credentials, reset and session expiry", Category = "Security",
        Reason = "The SRS lists this as proposed and not built (10. Limitations and production requirements).",
        GapType = SuggestedRequirementPayload.ProposedInSource, Provenance = SuggestedRequirementPayload.SrsProposedProvenance,
        OriginalText = "Real accounts, secret credentials, reset and session expiry", SourceSection = "10. Limitations and production requirements",
        OriginalPassage = new SourceReferencePayload { Label = "Source passage", Heading = "10. Limitations and production requirements", Line = 405, EndLine = 407 },
        CurrentState = "PINs are derived from the ID and listed on the preview page",
        MovedFrom = new MovedFromPayload { Code = "NFR-019", ArtifactType = "NonFunctionalRequirement", Version = 1 },
        Evidence = [new EvidenceQuotePayload { From = "srs", Quote = "Real accounts, secret credentials, reset and session expiry", Status = "verified" }],
        EvidenceStatus = "verified"
    };

    private static string WithExtraField(SuggestedRequirementPayload payload)
    {
        var node = JsonSerializer.SerializeToNode(payload)!.AsObject();
        node["LegacyField"] = "kept";
        return node.ToJsonString();
    }

    [Fact]
    public async Task Rejecting_a_proposed_item_keeps_its_source_words_passage_today_and_history_fields()
    {
        var w = World.Create(Srs);
        var item = w.Add(ArtifactType.SuggestedRequirement, "SUG-018", ProposedPayload());
        item.DataJson = WithExtraField(ProposedPayload());

        await new SuggestedRequirementService(w.Db, new OfflineCurrentUser(), new AllowAllProjectAccess())
            .RejectAsync(item.Id, new RejectSuggestionRequest("Out of scope for this release", item.CurrentVersion));

        var stored = InMemoryAiReapDb.Rows(w.Db.Artifacts).Single(a => a.Id == item.Id);
        var p = SugOf(stored);
        Assert.Equal(ArtifactStatus.Rejected, stored.Status);
        Assert.Equal("Real accounts, secret credentials, reset and session expiry", p.OriginalText);
        Assert.Equal(405, p.OriginalPassage!.Line);
        Assert.Equal("PINs are derived from the ID and listed on the preview page", p.CurrentState);
        Assert.Equal(("NFR-019", 1), (p.MovedFrom!.Code, p.MovedFrom.Version));
        Assert.Equal(SuggestedRequirementPayload.ProposedInSource, p.GapType);
        Assert.Equal("kept", JsonNode.Parse(stored.DataJson)!["LegacyField"]!.GetValue<string>());
        Assert.Equal("Out of scope for this release", p.DecisionReason);
    }

    [Fact]
    public async Task Accepting_a_proposed_item_creates_a_draft_requirement_with_the_srs_words_and_a_proposed_note()
    {
        var w = World.Create(Srs);
        var item = w.Add(ArtifactType.SuggestedRequirement, "SUG-018", ProposedPayload());

        var result = (await new SuggestedRequirementService(w.Db, new OfflineCurrentUser(), new AllowAllProjectAccess())
            .AcceptAsync(item.Id, new AcceptSuggestionRequest(item.CurrentVersion)))!;

        var nfr = InMemoryAiReapDb.Rows(w.Db.Artifacts).Single(a => a.Id == result.Requirement.Id);
        var payload = JsonSerializer.Deserialize<NonFunctionalRequirementPayload>(nfr.DataJson, Read)!;
        Assert.Equal(ArtifactStatus.Draft, nfr.Status);
        Assert.Equal(RequirementProvenanceFields.AcceptedSuggestion, payload.Provenance);
        Assert.Equal("Real accounts, secret credentials, reset and session expiry", payload.OriginalText);
        Assert.Equal("10. Limitations and production requirements", payload.SourceSection);
        Assert.StartsWith("Proposed in the SRS (10. Limitations and production requirements) and not built", payload.DerivationNote);
        var kept = SugOf(InMemoryAiReapDb.Rows(w.Db.Artifacts).Single(a => a.Id == item.Id));
        Assert.Equal("PINs are derived from the ID and listed on the preview page", kept.CurrentState);
        Assert.NotNull(kept.MovedFrom);
    }

    [Fact]
    public void An_ai_suggestion_serialises_exactly_as_before()
    {
        var json = JsonSerializer.Serialize(new SuggestedRequirementPayload { Reason = "r" });
        foreach (var field in new[] { "Provenance", "OriginalText", "OriginalPassage", "SourceSection", "CurrentState", "MovedFrom" })
            Assert.DoesNotContain($"\"{field}\"", json);
    }

    // ---- 7. objectives list only requirements ---------------------------------------------------------------

    [Fact]
    public async Task A_proposed_item_that_kept_its_objective_link_is_not_listed_under_the_objective()
    {
        var w = World.Create(Srs);
        var objective = w.Add(ArtifactType.BusinessObjective, "BO-001", new { });
        var fr = w.Add(ArtifactType.FunctionalRequirement, "FR-001", new FunctionalRequirementPayload { OriginalId = "FR-DASH-1" });
        var moved = w.Add(ArtifactType.SuggestedRequirement, "SUG-001", ProposedPayload(SuggestedRequirementPayload.Functional));
        foreach (var source in new[] { fr, moved })
            w.Db.ArtifactRelationships.Add(new ArtifactRelationship
            {
                Id = Guid.NewGuid(), SourceArtifactId = source.Id, TargetArtifactId = objective.Id, RelationshipType = RelationshipType.DerivedFrom,
                CreatedAt = DateTime.UtcNow
            });

        var objectives = await new TraceabilityService(w.Db, new AllowAllProjectAccess(), new OfflineCurrentUser()).GetBusinessObjectivesAsync(w.Source.ProjectId);

        Assert.Equal(["FR-001"], objectives.Single().Requirements.Select(r => r.Code));
        Assert.Equal(2, InMemoryAiReapDb.Rows(w.Db.ArtifactRelationships).Count()); // the link itself is kept
    }
}
