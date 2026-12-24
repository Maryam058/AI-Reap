using System.Text.Json;
using System.Text.Json.Nodes;
using AiReap.Application.Ai;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Application.Common;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using AiReap.Tests.SrsEval;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AiReap.Tests;

// RequirementGeneration-v6/v7 against the real Nurse Visit Scheduler & Route Planner SRS (Fixtures/NurseRoute:
// the source text exactly as AI-REAP stored it from the uploaded PDF). The SRS states 43 FRs (GUI-SH/VS/MP/
// RP/PG), 14 NFRs (GUI-NF-01..14) and 13 acceptance criteria (AC-01..13). The scripted model response
// (nurse-route.v6-response.json) lists each of them once, verbatim, plus four suggestions. Offline: the REAL
// generation, suggestion and status services over InMemoryAiReapDb - no AI provider, no SQL, no network.
public class NurseRouteExtractionTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "NurseRoute", name)).Replace("\r\n", "\n");

    private static readonly string Srs = Fixture("nurse-route.srs.txt");
    private static readonly string Response = Fixture("nurse-route.v6-response.json");

    private static IEnumerable<string> Range(string family, int from, int to) =>
        Enumerable.Range(from, to - from + 1).Select(n => $"{family}-{n:00}");

    private static readonly string[] FrIds =
        Range("GUI-SH", 1, 7).Concat(Range("GUI-VS", 1, 15)).Concat(Range("GUI-MP", 1, 8)).Concat(Range("GUI-RP", 1, 10)).Concat(Range("GUI-PG", 1, 3)).ToArray();

    private static readonly string[] NfrIds = Range("GUI-NF", 1, 14).ToArray();
    private static readonly string[] AcIds = Range("AC", 1, 13).ToArray();

    // ---- harness ---------------------------------------------------------------------------

    private sealed class World
    {
        public InMemoryAiReapDb Db { get; } = new();
        public RequirementSource Source { get; private set; } = null!;

        public static World Create(string text)
        {
            var w = new World();
            var project = new Project { Id = Guid.NewGuid(), Name = "Nurse Visit Scheduler & Route Planner", CreatedByUserId = "phase0-offline-user" };
            w.Source = new RequirementSource
            {
                Id = Guid.NewGuid(), ProjectId = project.Id, SourceType = RequirementSourceType.FileUpload, RawText = text,
                OriginalFileName = "SRS  Nurse Visit Scheduler & Route Planner.pdf", CreatedByUserId = "phase0-offline-user"
            };
            w.Db.Projects.Add(project);
            w.Db.RequirementSources.Add(w.Source);
            return w;
        }

        public RequirementGenerationService Generator(IAiChatClient client) =>
            new(client, Db, new OfflineCurrentUser(), new AllowAllProjectAccess(), new NoDocumentsRetriever(), new BatchModeOff(),
                NullLogger<RequirementGenerationService>.Instance);

        public Task<GenerateRequirementsResult> GenerateAsync(string response) => Generator(new ScriptedAiChatClient(response)).GenerateAsync(Source.Id);

        // The person said yes: additional requirements from the scripted suggestions (no extraction call).
        public Task<GenerateAdditionalRequirementsResult> GenerateAdditionalAsync(string response) =>
            Generator(new ScriptedAiChatClient(response)).GenerateAdditionalAsync(Source.Id);

        public Task<ExtractionStatus?> StatusAsync() => new ExtractionStatusService(Db, new AllowAllProjectAccess()).GetAsync(Source.Id);

        // The analysis is recorded as done (what the workspace has before extraction starts by itself).
        public void MarkAnalysed() => Db.AIExecutions.Add(new AIExecution
        {
            Id = Guid.NewGuid(), ProjectId = Source.ProjectId, OperationType = "RequirementAnalysisRecord", UserId = "phase0-offline-user",
            Timestamp = DateTime.UtcNow, Model = "deterministic-validation", PromptTemplateVersion = "RequirementAnalysis-v7", InputReference = Source.Id.ToString()
        });

        public List<Artifact> Of(ArtifactType type) =>
            InMemoryAiReapDb.Rows(Db.Artifacts).Where(a => a.ArtifactType == type).OrderBy(a => a.Code, StringComparer.Ordinal).ToList();
    }

    private static readonly JsonSerializerOptions Read = new() { PropertyNameCaseInsensitive = true };
    private static FunctionalRequirementPayload Fr(Artifact a) => JsonSerializer.Deserialize<FunctionalRequirementPayload>(a.DataJson, Read)!;
    private static NonFunctionalRequirementPayload Nfr(Artifact a) => JsonSerializer.Deserialize<NonFunctionalRequirementPayload>(a.DataJson, Read)!;
    private static RequirementAcceptanceCriterionPayload Ac(Artifact a) => JsonSerializer.Deserialize<RequirementAcceptanceCriterionPayload>(a.DataJson, Read)!;
    private static SuggestedRequirementPayload Sug(Artifact a) => JsonSerializer.Deserialize<SuggestedRequirementPayload>(a.DataJson, Read)!;

    private static JsonObject ResponseJson() => JsonNode.Parse(Response)!.AsObject();

    // The fixture's four suggestions, as the separate additional-requirements call returns them (v7).
    private static readonly string Suggestions =
        new JsonObject { ["suggestedRequirements"] = JsonNode.Parse(Response)!["suggestedRequirements"]!.DeepClone() }.ToJsonString();

    private sealed class FailingAiChatClient : IAiChatClient
    {
        public string ModelName => "failing-offline";
        public Task<string> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default) =>
            throw new AiProviderException(AiFailureKind.Unavailable, "offline", "The AI provider is unavailable (simulated).");
    }

    // ---- what the SRS states (deterministic) -----------------------------------------------

    [Fact]
    public void Inventory_finds_43_functional_14_non_functional_and_13_acceptance_criteria_in_the_srs()
    {
        var inventory = SourceRequirementInventory.Build(Srs);

        Assert.Equal(FrIds, inventory.IdsOf(SourceRequirementInventory.Functional));
        Assert.Equal(NfrIds, inventory.IdsOf(SourceRequirementInventory.NonFunctional));
        Assert.Equal(AcIds, inventory.IdsOf(SourceRequirementInventory.AcceptanceCriterion));
        Assert.Equal(70, inventory.Items.Count);
        // GUI-NF-11..14 are printed under "6. Acceptance criteria" in the PDF text, but belong to the NFR table.
        Assert.Equal("6. Acceptance criteria", inventory.Items.Single(i => i.Id == "GUI-NF-12").Section);
    }

    [Fact]
    public void Pdf_layout_lines_are_not_section_headings()
    {
        Assert.False(SourceChunker.IsSectionHeading("760 px high, with the map on the right. With Side"));
        Assert.False(SourceChunker.IsSectionHeading("15 rows a page; side panel 720–760 px with its own"));
        Assert.False(SourceChunker.IsSectionHeading("GUI-SH-01–03"));
        Assert.False(SourceChunker.IsSectionHeading("GUI-VS-01–03, 14"));
        Assert.False(SourceChunker.IsSectionHeading("GUI-VS-07, GUI-MP-03–04"));
        Assert.False(SourceChunker.IsSectionHeading("GUI-SH-04 Each screen shall have a Style popover with:"));
        Assert.False(SourceChunker.IsSectionHeading("# Check Covers"));

        Assert.True(SourceChunker.IsSectionHeading("3.4 Route Planner"));
        Assert.True(SourceChunker.IsSectionHeading("6. Acceptance criteria"));
        Assert.True(SourceChunker.IsSectionHeading("## 3.2 Overview"));
        Assert.True(SourceChunker.IsSectionHeading("FUNCTIONAL REQUIREMENTS"));
        Assert.True(SourceChunker.IsSectionHeading("Functional requirements:"));
    }

    [Fact]
    public void Covers_shorthand_expands_to_the_ids_of_the_same_family()
    {
        Assert.True(SrsIdExtractor.IsIdOnlyLine("GUI-SH-01–03"));
        Assert.True(SrsIdExtractor.IsIdOnlyLine("GUI-RP-04, 06"));
        Assert.False(SrsIdExtractor.IsIdOnlyLine("GUI-SH-01 The app shall open"));

        Assert.Equal(["GUI-SH-01", "GUI-SH-02", "GUI-SH-03"], SrsIdExtractor.References("GUI-SH-01–03").Select(r => r.Id));
        Assert.Equal(["GUI-VS-01", "GUI-VS-02", "GUI-VS-03", "GUI-VS-14"], SrsIdExtractor.References("GUI-VS-01–03, 14").Select(r => r.Id));
        Assert.Equal(["GUI-RP-04", "GUI-RP-06"], SrsIdExtractor.References("GUI-RP-04, 06").Select(r => r.Id));
        Assert.Equal(["VS-10", "VS-11", "VS-12", "VS-13"], SrsIdExtractor.References("VS-10–VS-13").Select(r => r.Id));
    }

    // ---- extraction ------------------------------------------------------------------------

    [Fact]
    public async Task Every_stated_requirement_and_acceptance_criterion_is_extracted_once_with_its_own_id_and_words()
    {
        var w = World.Create(Srs);
        var result = await w.GenerateAsync(Response);

        var frs = w.Of(ArtifactType.FunctionalRequirement);
        var nfrs = w.Of(ArtifactType.NonFunctionalRequirement);
        var acs = w.Of(ArtifactType.RequirementAcceptanceCriterion);

        Assert.Equal(43, frs.Count);
        Assert.Equal(14, nfrs.Count);
        Assert.Equal(13, acs.Count);
        Assert.Equal(FrIds.Order(), frs.Select(a => Fr(a).OriginalId!).Order());
        Assert.Equal(NfrIds.Order(), nfrs.Select(a => Nfr(a).OriginalId!).Order());
        Assert.Equal(AcIds.Order(), acs.Select(a => Ac(a).OriginalId!).Order());
        Assert.Empty(w.Of(ArtifactType.AcceptanceCriterion)); // no user-story criteria are made by extraction

        // Verbatim: every saved original text is exactly the model's statement, and that statement is in the source.
        var stated = ResponseJson();
        var statedText = new[] { "functionalRequirements", "nonFunctionalRequirements", "statedAcceptanceCriteria" }
            .SelectMany(k => stated[k]!.AsArray())
            .ToDictionary(i => i!["originalId"]!.GetValue<string>(), i => i!["originalText"]!.GetValue<string>());
        var normalizedSource = SourceEvidence.Normalize(Srs);
        foreach (var (id, text) in frs.Select(a => (Fr(a).OriginalId!, Fr(a).OriginalText!))
                     .Concat(nfrs.Select(a => (Nfr(a).OriginalId!, Nfr(a).OriginalText!)))
                     .Concat(acs.Select(a => (Ac(a).OriginalId!, Ac(a).OriginalText!))))
        {
            Assert.Equal(statedText[id], text);
            Assert.Contains(SourceEvidence.Normalize(text), normalizedSource);
        }

        // Priorities as written (M = must, S = should).
        Assert.All(frs, a => Assert.Equal(Fr(a).OriginalId is "GUI-VS-13" or "GUI-VS-14" ? "S" : "M", Fr(a).OriginalPriority));

        // Every one of the 70 source IDs is covered directly; none is missing.
        Assert.Equal(SourceIdCoverage.Complete, result.SourceIdCoverage!.Status);
        Assert.Equal(70, result.SourceIdCoverage.DefinedCount);
        Assert.Empty(result.SourceIdCoverage.Uncovered);
        Assert.Equal(13, result.AcceptanceCriteria.Count);
        Assert.Equal(0, result.AcceptanceCriteriaListedAsRequirements);
        Assert.Equal(0, result.UnsavedAcceptanceCriteria);
        Assert.Equal("RequirementGeneration-v7", InMemoryAiReapDb.Rows(w.Db.AIExecutions).Select(e => e.PromptTemplateVersion).Distinct().Single());
    }

    // The API's response fields, in order (SourceIdCoverageIntegrationTests pins the same list over HTTP):
    // the v5 fields unchanged, the v6 acceptance-criteria fields added before the suggestions.
    [Fact]
    public async Task The_generation_response_keeps_every_earlier_field_and_adds_the_acceptance_criteria_fields()
    {
        var w = World.Create(Srs);
        var result = await w.GenerateAsync(Response);

        var json = JsonNode.Parse(JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)))!.AsObject();
        Assert.Equal(
            ["functionalRequirements", "nonFunctionalRequirements", "skippedDuplicates", "sourceIdCoverage", "completeness",
             "acceptanceCriteria", "skippedAcceptanceCriteria", "unsavedAcceptanceCriteria", "acceptanceCriteriaListedAsRequirements",
             "proposedInSource", "suggestedRequirements", "skippedSuggestions", "coveredSuggestions", "suggestionComparison", "notStatedItems"],
            json.Select(kv => kv.Key));
        Assert.Empty(json["suggestedRequirements"]!.AsArray()); // v7: extraction never generates
        Assert.Equal(13, json["acceptanceCriteria"]!.AsArray().Count);
    }

    [Fact]
    public async Task Source_nfr_categories_are_kept_next_to_the_normalised_category()
    {
        var w = World.Create(Srs);
        await w.GenerateAsync(Response);

        var byId = w.Of(ArtifactType.NonFunctionalRequirement).Select(Nfr).ToDictionary(p => p.OriginalId!);
        Assert.Equal(("Maintainability", "Deployability"), (byId["GUI-NF-10"].Category, byId["GUI-NF-10"].OriginalCategory));
        Assert.Equal(("Usability", "Consistency"), (byId["GUI-NF-11"].Category, byId["GUI-NF-11"].OriginalCategory));
        Assert.Equal(("Usability", "Accessibility"), (byId["GUI-NF-12"].Category, byId["GUI-NF-12"].OriginalCategory));
        // The model echoed the source's own word in category: filed under the normalised one, the word kept.
        Assert.Equal(("Availability", "Reliability"), (byId["GUI-NF-13"].Category, byId["GUI-NF-13"].OriginalCategory));
        Assert.Equal(("Compliance", "Privacy"), (byId["GUI-NF-14"].Category, byId["GUI-NF-14"].OriginalCategory));
        Assert.Equal(("Security", (string?)null), (byId["GUI-NF-07"].Category, byId["GUI-NF-07"].OriginalCategory));
        Assert.All(byId.Values, p => Assert.Contains(p.Category, AiVocabulary.NfrCategories));
    }

    [Fact]
    public async Task Passages_and_sections_point_at_the_right_place_in_the_pdf_text()
    {
        var w = World.Create(Srs);
        await w.GenerateAsync(Response);

        var frs = w.Of(ArtifactType.FunctionalRequirement).Select(Fr).ToDictionary(p => p.OriginalId!);

        // GUI-RP-02 wraps over "760 px high, ..." - once read as a heading, which cut its passage short.
        var rp02 = frs["GUI-RP-02"];
        Assert.StartsWith("The panel shall be on the left at the chosen width, 760 px high", rp02.OriginalText);
        Assert.Equal("3.4 Route Planner", rp02.OriginalPassage!.Heading);
        Assert.True(rp02.OriginalPassage.EndLine > rp02.OriginalPassage.Line + 1);
        Assert.Equal("3.4 Route Planner", frs["GUI-RP-03"].OriginalPassage!.Heading);

        var acs = w.Of(ArtifactType.RequirementAcceptanceCriterion).Select(Ac).ToDictionary(p => p.OriginalId!);
        Assert.All(acs.Values, ac => Assert.Equal("6. Acceptance criteria", ac.OriginalPassage!.Heading));
        Assert.All(acs.Values, ac => Assert.Equal(RequirementProvenanceFields.Srs, ac.Provenance));

        // Covers: as written, and expanded to the IDs the source defines.
        Assert.Equal("GUI-SH-01–03", acs["AC-01"].Covers);
        Assert.Equal(["GUI-SH-01", "GUI-SH-02", "GUI-SH-03"], acs["AC-01"].CoversSourceIds);
        Assert.Equal(["GUI-VS-01", "GUI-VS-02", "GUI-VS-03", "GUI-VS-14"], acs["AC-04"].CoversSourceIds);
        Assert.Equal(["GUI-RP-04", "GUI-RP-06"], acs["AC-10"].CoversSourceIds);
        Assert.Equal(["GUI-SH-07", "GUI-NF-13"], acs["AC-13"].CoversSourceIds);
    }

    [Fact]
    public async Task Suggestions_stay_apart_and_a_restated_requirement_is_marked_already_covered()
    {
        var w = World.Create(Srs);
        await w.GenerateAsync(Response);
        Assert.Empty(w.Of(ArtifactType.SuggestedRequirement)); // the fixture's suggestions are ignored by extraction
        var result = await w.GenerateAdditionalAsync(Suggestions);

        var suggestions = w.Of(ArtifactType.SuggestedRequirement);
        Assert.Equal(4, suggestions.Count);
        Assert.Equal(4, result.SuggestedRequirements.Count);

        var byTitle = suggestions.ToDictionary(s => s.Title, Sug);
        var ac = byTitle["Save error keeps the route on screen"];
        Assert.Equal(SuggestedRequirementPayload.AcceptanceCriterion, ac.RequirementType);
        Assert.Equal("missing_acceptance", ac.GapType);
        Assert.Equal(["GUI-RP-10"], ac.RelatedSourceIds);

        var restated = byTitle["Fill gaps disabled when every patient is scheduled"];
        Assert.Contains(restated.CoveredBy, c => c.SourceId == "GUI-VS-02");

        // Nothing suggested is counted as extracted: still 43 / 14 / 13.
        Assert.Equal(43, w.Of(ArtifactType.FunctionalRequirement).Count);
        Assert.Equal(14, w.Of(ArtifactType.NonFunctionalRequirement).Count);
        Assert.Equal(13, w.Of(ArtifactType.RequirementAcceptanceCriterion).Count);
    }

    [Fact]
    public async Task Accepting_a_suggested_acceptance_criterion_adds_a_draft_criterion_marked_as_accepted_suggestion()
    {
        var w = World.Create(Srs);
        await w.GenerateAsync(Response);
        await w.GenerateAdditionalAsync(Suggestions);
        var suggestion = w.Of(ArtifactType.SuggestedRequirement).Single(s => s.Title == "Save error keeps the route on screen");

        var accepted = await new SuggestedRequirementService(w.Db, new OfflineCurrentUser(), new AllowAllProjectAccess())
            .AcceptAsync(suggestion.Id, new AcceptSuggestionRequest());

        Assert.NotNull(accepted);
        Assert.Equal(ArtifactType.RequirementAcceptanceCriterion, accepted!.Requirement.ArtifactType);
        var created = w.Of(ArtifactType.RequirementAcceptanceCriterion).Single(a => a.Id == accepted.Requirement.Id);
        Assert.Equal(ArtifactStatus.Draft, created.Status);
        Assert.Null(created.Priority);
        var payload = Ac(created);
        Assert.Equal(RequirementProvenanceFields.AcceptedSuggestion, payload.Provenance);
        Assert.Null(payload.OriginalId);
        Assert.Equal(["GUI-RP-10"], payload.CoversSourceIds);
        Assert.Equal(14, w.Of(ArtifactType.RequirementAcceptanceCriterion).Count);
        Assert.Equal(13, (await w.StatusAsync())!.Extracted.AcceptanceCriteria); // accepted suggestions are not "extracted"
    }

    [Fact]
    public async Task A_retry_or_re_run_extracts_nothing_twice()
    {
        var w = World.Create(Srs);
        await w.GenerateAsync(Response);
        var second = await w.GenerateAsync(Response);

        Assert.Empty(second.FunctionalRequirements);
        Assert.Empty(second.NonFunctionalRequirements);
        Assert.Empty(second.AcceptanceCriteria);
        Assert.Equal(13, second.SkippedAcceptanceCriteria);
        Assert.Equal(57, second.SkippedDuplicates);
        Assert.Equal(43, w.Of(ArtifactType.FunctionalRequirement).Count);
        Assert.Equal(14, w.Of(ArtifactType.NonFunctionalRequirement).Count);
        Assert.Equal(13, w.Of(ArtifactType.RequirementAcceptanceCriterion).Count);
        Assert.Empty(w.Of(ArtifactType.SuggestedRequirement)); // v7: extraction never generates
    }

    [Fact]
    public async Task Approved_and_reviewed_records_are_never_overwritten_by_a_re_run()
    {
        var w = World.Create(Srs);
        await w.GenerateAsync(Response);
        var ac = w.Of(ArtifactType.RequirementAcceptanceCriterion).First();
        var fr = w.Of(ArtifactType.FunctionalRequirement).First();
        ac.Status = ArtifactStatus.Approved;
        fr.Status = ArtifactStatus.Rejected;
        var (acJson, frJson) = (ac.DataJson, fr.DataJson);

        await w.GenerateAsync(Response);

        Assert.Equal((ArtifactStatus.Approved, acJson), (ac.Status, ac.DataJson));
        Assert.Equal((ArtifactStatus.Rejected, frJson), (fr.Status, fr.DataJson));
        Assert.Equal(43, w.Of(ArtifactType.FunctionalRequirement).Count); // a rejected one is not extracted again
    }

    [Fact]
    public async Task An_acceptance_criterion_listed_as_a_requirement_is_saved_as_a_criterion_and_a_requirement_listed_as_one_is_not()
    {
        var response = ResponseJson();
        var frsJson = response["functionalRequirements"]!.AsArray();
        var acsJson = response["statedAcceptanceCriteria"]!.AsArray();
        var nfrsJson = response["nonFunctionalRequirements"]!.AsArray();

        // The model lists AC-04 as an FR (and not as a criterion), and GUI-NF-11 - printed under
        // "6. Acceptance criteria" - as a criterion instead of an NFR.
        var ac04 = acsJson.Single(a => a!["originalId"]!.GetValue<string>() == "AC-04")!;
        acsJson.Remove(ac04);
        frsJson.Add(new JsonObject
        {
            ["title"] = "Auto-plan re-plans the day", ["actor"] = "Scheduling coordinator", ["priority"] = "High",
            ["originalId"] = "AC-04", ["originalText"] = ac04["originalText"]!.GetValue<string>(), ["originalPriority"] = null,
            ["description"] = ac04["originalText"]!.GetValue<string>(), ["expectedResult"] = "Done",
            ["dependencies"] = new JsonArray(), ["businessObjectiveCodes"] = new JsonArray(), ["sourceReferences"] = new JsonArray(),
            ["sourceIds"] = new JsonArray("AC-04"), ["dependsOnSourceIds"] = new JsonArray(), ["requirementOrigin"] = "explicit",
            ["assumedClarifications"] = new JsonArray(), ["evidence"] = ac04["evidence"]!.DeepClone()
        });
        var nf11 = nfrsJson.Single(n => n!["originalId"]!.GetValue<string>() == "GUI-NF-11")!;
        nfrsJson.Remove(nf11);
        acsJson.Add(new JsonObject
        {
            ["title"] = "Consistency", ["originalId"] = "GUI-NF-11", ["originalText"] = nf11["originalText"]!.GetValue<string>(),
            ["covers"] = null, ["coversSourceIds"] = new JsonArray(), ["evidence"] = nf11["evidence"]!.DeepClone()
        });

        var w = World.Create(Srs);
        var result = await w.GenerateAsync(response.ToJsonString());

        Assert.DoesNotContain(w.Of(ArtifactType.FunctionalRequirement), a => Fr(a).OriginalId == "AC-04");
        var acs = w.Of(ArtifactType.RequirementAcceptanceCriterion).Select(Ac).ToList();
        Assert.Contains(acs, a => a.OriginalId == "AC-04");
        Assert.DoesNotContain(acs, a => a.OriginalId == "GUI-NF-11");
        Assert.Equal(1, result.AcceptanceCriteriaListedAsRequirements);
        Assert.Equal(1, result.UnsavedAcceptanceCriteria);

        var status = (await w.StatusAsync())!;
        Assert.Equal(["GUI-NF-11"], status.MissingIds);
        Assert.Equal(new ExtractionKindCounts(43, 13, 13), status.Extracted);
    }

    // ---- automatic start, status, failure and retry -----------------------------------------

    [Fact]
    public async Task Status_asks_for_automatic_extraction_only_after_analysis_and_only_once()
    {
        var w = World.Create(Srs);
        var fresh = (await w.StatusAsync())!;
        Assert.Equal(ExtractionStatus.NotStarted, fresh.State);
        Assert.False(fresh.AutoExtract); // not analysed yet
        Assert.Equal(new ExtractionKindCounts(43, 14, 13), fresh.Present);
        Assert.Equal(70, fresh.MissingIds.Count);

        w.MarkAnalysed();
        Assert.True((await w.StatusAsync())!.AutoExtract);

        await w.GenerateAsync(Response);
        var done = (await w.StatusAsync())!;
        Assert.Equal(ExtractionStatus.Completed, done.State);
        Assert.False(done.AutoExtract);
        Assert.Equal("RequirementGeneration-v7", done.PromptTemplateVersion);
        Assert.Equal(new ExtractionKindCounts(43, 14, 13), done.Extracted);
        Assert.Empty(done.MissingIds);
        Assert.All(done.Ids, i => Assert.True(i.Extracted));
        Assert.Equal(0, done.Suggestions.Pending); // nothing generated until the person asks
        Assert.Equal(AdditionalGenerationStatus.AwaitingDecision, done.AdditionalGeneration.State);

        await w.GenerateAdditionalAsync(Suggestions);
        var generated = (await w.StatusAsync())!;
        Assert.Equal(AdditionalGenerationStatus.Completed, generated.AdditionalGeneration.State);
        Assert.Equal(new ExtractionKindCounts(43, 14, 13), generated.Extracted); // generated items are never "extracted"
        Assert.Equal(3, generated.Suggestions.Pending);
        Assert.Equal(1, generated.Suggestions.AlreadyCovered);
        Assert.Equal(1, generated.Suggestions.PendingAcceptanceCriteria);
        Assert.Equal(1, generated.NeedsClarification.UnclearRequirementSuggestions);
    }

    [Fact]
    public async Task A_failed_extraction_saves_nothing_and_can_be_retried()
    {
        var w = World.Create(Srs);
        w.MarkAnalysed();

        await Assert.ThrowsAnyAsync<Exception>(() => w.Generator(new FailingAiChatClient()).GenerateAsync(w.Source.Id));

        Assert.Empty(w.Of(ArtifactType.FunctionalRequirement));
        Assert.Empty(w.Of(ArtifactType.RequirementAcceptanceCriterion));
        var afterFailure = (await w.StatusAsync())!;
        Assert.Equal(ExtractionStatus.NotStarted, afterFailure.State);
        Assert.True(afterFailure.AutoExtract);
        Assert.False(RequirementGenerationService.IsRunning(w.Source.Id));

        await w.GenerateAsync(Response);
        Assert.Equal(70, w.Of(ArtifactType.FunctionalRequirement).Count + w.Of(ArtifactType.NonFunctionalRequirement).Count
                         + w.Of(ArtifactType.RequirementAcceptanceCriterion).Count);
    }

    private sealed class GatedAiChatClient(string response) : IAiChatClient
    {
        public TaskCompletionSource Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ModelName => "gated-offline";

        public async Task<string> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default)
        {
            Called.TrySetResult();
            await Release.Task;
            return response;
        }
    }

    [Fact]
    public async Task A_second_extraction_of_the_same_source_while_one_runs_is_refused()
    {
        var w = World.Create(Srs);
        var gated = new GatedAiChatClient(Response);
        var first = w.Generator(gated).GenerateAsync(w.Source.Id);
        await gated.Called.Task;

        Assert.True(RequirementGenerationService.IsRunning(w.Source.Id));
        Assert.Equal(ExtractionStatus.Running, (await w.StatusAsync())!.State);
        await Assert.ThrowsAsync<ConflictException>(() => w.Generator(new ScriptedAiChatClient()).GenerateAsync(w.Source.Id));

        gated.Release.SetResult();
        await first;
        Assert.False(RequirementGenerationService.IsRunning(w.Source.Id));
        Assert.Equal(43, w.Of(ArtifactType.FunctionalRequirement).Count);
    }

    [Fact]
    public async Task A_project_extracted_before_v6_is_left_as_it_is_and_not_extracted_again_automatically()
    {
        var w = World.Create(Srs);
        w.MarkAnalysed();
        w.Db.Artifacts.Add(new Artifact
        {
            Id = Guid.NewGuid(), ProjectId = w.Source.ProjectId, RequirementSourceId = w.Source.Id, ArtifactType = ArtifactType.FunctionalRequirement,
            Code = "FR-001", Title = "Open the app", Status = ArtifactStatus.Approved, Origin = ArtifactOrigin.Ai, CurrentVersion = 1,
            DataJson = JsonSerializer.Serialize(new FunctionalRequirementPayload { Actor = "User", SourceIds = ["GUI-SH-01"] }),
            CreatedByUserId = "someone", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });

        var status = (await w.StatusAsync())!;
        Assert.Equal(ExtractionStatus.Completed, status.State);
        Assert.False(status.AutoExtract);
        Assert.Equal(1, status.Extracted.Functional);
        Assert.Contains("GUI-SH-02", status.MissingIds);
        Assert.DoesNotContain("GUI-SH-01", status.MissingIds);
    }
}
