using System.Text.Json;
using System.Text.Json.Nodes;
using AiReap.Application.Ai;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Application.Common;
using AiReap.Application.Traceability;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using AiReap.Tests.SrsEval;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AiReap.Tests;

// RequirementGeneration-v5 — extract the requirements the source states first (one per stated
// requirement, with its own ID, verbatim words, priority and passage), keep anything the AI infers apart
// as SuggestedRequirement artifacts, never duplicate on a re-run, and add a suggestion to the project's
// requirements only when a person accepts it (as a draft, never approved). Offline: the REAL generation,
// suggestion and artifact services over InMemoryAiReapDb, with scripted AI responses - no AI provider,
// no SQL Server, no network.
public class RequirementExtractionTests
{
    // A DOCX requirement table as extracted: one cell per line (ID, priority, statement, related rule).
    private const string DocxTableSrs =
        "1. Introduction\n" +
        "This document specifies the Patient Dashboard.\n" +
        "6. Functional Requirements\n" +
        "ID\nPriority\nRequirement\nRelated Business Rule(s)\n" +
        "FR-PDE-01\nMust\nThe system shall display a Patient Dashboard screen presenting enrolments in a paginated grid.\nBR-PDE-01\n" +
        "FR-PDE-02\nShould\nThe system shall allow an authorized user to export the dashboard grid as a PDF file.\n—\n" +
        "14. Non-Functional Requirements\n" +
        "ID\nRequirement\n" +
        "NFR-SEC-01\nInternal numeric record identifiers shall not be exposed to the client.\n";

    // A PDF requirement table as extracted: ID and statement on one line, wrapped, with a page footer.
    private const string PdfTableSrs =
        "3. Functional requirements — Visit Scheduler\n" +
        "ID Requirement\n" +
        "VS-01 The system shall generate mock data on demand:\n" +
        "2–12 nurses based at hospitals and 4–60 patients at\n" +
        "Page 3 of 13\n" +
        "known locations (default 6 and 24).\n" +
        "VS-02 Each nurse shall have a name, base location, shift\n" +
        "start and end, skills and an on-duty flag.\n" +
        "11. Non-functional requirements\n" +
        "ID Area Requirement\n" +
        "NFR-01 Performance Auto-plan for 12 nurses and 60 patients shall finish in under 2 s on the server.\n";

    // No identifiers and no FR/NFR sections: requirements live in paragraphs.
    private const string ParagraphSrs =
        "Overview\n" +
        "The clinic wants a simple booking tool. Patients must be able to book an appointment online. " +
        "Reception staff shall be able to cancel any booking. The tool will run in modern browsers.\n";

    // Two stated requirements that contradict each other.
    private const string ConflictingSrs =
        "2. Requirements\n" +
        "REQ-1 Users shall be logged out after 15 minutes of inactivity.\n" +
        "REQ-2 Users shall stay signed in for the whole working day without logging in again.\n";

    // ---- harness ---------------------------------------------------------------------------

    private sealed class World
    {
        public InMemoryAiReapDb Db { get; } = new();
        public RequirementSource Source { get; private set; } = null!;

        public static World With(string sourceText)
        {
            var w = new World();
            var project = new Project { Id = Guid.NewGuid(), Name = "Extraction", CreatedByUserId = "phase0-offline-user" };
            w.Source = new RequirementSource
            {
                Id = Guid.NewGuid(), ProjectId = project.Id, SourceType = RequirementSourceType.Paste, RawText = sourceText,
                CreatedByUserId = "phase0-offline-user"
            };
            w.Db.Projects.Add(project);
            w.Db.RequirementSources.Add(w.Source);
            return w;
        }

        // Extraction only (v7: it never generates).
        public Task<GenerateRequirementsResult> GenerateAsync(string response) =>
            new RequirementGenerationService(new ScriptedAiChatClient(response), Db, new OfflineCurrentUser(), new AllowAllProjectAccess(),
                    new NoDocumentsRetriever(), new BatchModeOff(), NullLogger<RequirementGenerationService>.Instance)
                .GenerateAsync(Source.Id);

        // The whole workflow: extraction with the response's requirement lists, then - the person said yes -
        // additional-requirements generation with its suggestedRequirements, as one result for the assertions.
        public Task<GenerateRequirementsResult> ExtractAndGenerateAsync(string response, IEmbeddingClient? embeddings = null) =>
            RunWorkflowAsync(this, response, embeddings);

        public SuggestedRequirementService Suggestions(ICurrentUser? user = null) =>
            new(Db, user ?? new User("ba-2", Roles.BusinessAnalyst), new AllowAllProjectAccess());

        public ArtifactService Artifacts(ICurrentUser? user = null) =>
            new(Db, user ?? new OfflineCurrentUser(), new AllowAllProjectAccess(), new NoImpact());

        public List<Artifact> Of(ArtifactType type) =>
            InMemoryAiReapDb.Rows(Db.Artifacts).Where(a => a.ArtifactType == type).OrderBy(a => a.Code, StringComparer.Ordinal).ToList();
    }

    private sealed record User(string UserId, params string[] Roles) : ICurrentUser
    {
        public bool IsInRole(string role) => Roles.Contains(role);
    }

    private sealed class NoImpact : IImpactAnalysisService
    {
        public Task<ImpactAnalysisResult?> AnalyzeAsync(Guid artifactId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> StageNoticesForChangeAsync(Artifact changed, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<IReadOnlyList<ImpactNoticeResponse>> GetNoticesForProjectAsync(Guid projectId, bool includeAcknowledged, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ImpactNoticeResponse>> GetNoticesForArtifactAsync(Guid artifactId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ImpactNoticeResponse?> AcknowledgeAsync(Guid noticeId, string? note, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static readonly JsonSerializerOptions Read = new() { PropertyNameCaseInsensitive = true };

    private static RequirementGenerationService Service(World w, string response, IEmbeddingClient? embeddings = null) =>
        new(new ScriptedAiChatClient(response), w.Db, new OfflineCurrentUser(), new AllowAllProjectAccess(),
            new NoDocumentsRetriever(), new BatchModeOff(), NullLogger<RequirementGenerationService>.Instance, embeddings);

    // Only the suggestions of a scripted response, as the additional-requirements call returns them.
    private static string SuggestionsOnly(string response) =>
        new JsonObject { ["suggestedRequirements"] = JsonNode.Parse(response)!["suggestedRequirements"]?.DeepClone() ?? new JsonArray() }.ToJsonString();

    private static async Task<GenerateRequirementsResult> RunWorkflowAsync(World w, string response, IEmbeddingClient? embeddings)
    {
        var extracted = await Service(w, response, embeddings).GenerateAsync(w.Source.Id);
        Assert.Empty(extracted.SuggestedRequirements); // extraction never generates
        var additional = await Service(w, SuggestionsOnly(response), embeddings).GenerateAdditionalAsync(w.Source.Id);
        return extracted with
        {
            SuggestedRequirements = additional.SuggestedRequirements,
            SkippedSuggestions = additional.SkippedSuggestions,
            CoveredSuggestions = additional.CoveredSuggestions,
            SuggestionComparison = additional.SuggestionComparison
        };
    }

    private static FunctionalRequirementPayload Fr(Artifact a) => JsonSerializer.Deserialize<FunctionalRequirementPayload>(a.DataJson, Read)!;
    private static NonFunctionalRequirementPayload Nfr(Artifact a) => JsonSerializer.Deserialize<NonFunctionalRequirementPayload>(a.DataJson, Read)!;
    private static SuggestedRequirementPayload Sug(Artifact a) => JsonSerializer.Deserialize<SuggestedRequirementPayload>(a.DataJson, Read)!;

    private static JsonArray Strings(params string[] values) => new(values.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());

    private static JsonObject Quote(string from, string quote, string? sourceId = null, string? reference = null) =>
        new() { ["from"] = from, ["quote"] = quote, ["sourceId"] = sourceId, ["ref"] = reference };

    private static JsonObject FrItem(
        string title, string? originalId, string? originalText, string origin = "explicit", string? originalPriority = null,
        string expectedResult = "Done", string actor = "User", JsonArray? evidence = null, string? note = null) => new()
    {
        ["title"] = title, ["actor"] = actor, ["priority"] = "High",
        ["originalId"] = originalId, ["originalText"] = originalText, ["originalPriority"] = originalPriority,
        ["description"] = originalText ?? title,
        ["preconditions"] = null, ["inputs"] = null, ["processing"] = null, ["expectedResult"] = expectedResult,
        ["dependencies"] = new JsonArray(), ["businessObjectiveCodes"] = new JsonArray(), ["sourceReferences"] = new JsonArray(),
        ["sourceIds"] = originalId is null ? new JsonArray() : Strings(originalId), ["dependsOnSourceIds"] = new JsonArray(),
        ["requirementOrigin"] = origin, ["derivationNote"] = note, ["assumedClarifications"] = new JsonArray(),
        ["evidence"] = evidence ?? (originalText is null ? new JsonArray() : new JsonArray(Quote("srs", originalText, originalId)))
    };

    private static JsonObject NfrItem(string title, string category, string? originalId, string? originalText, string origin = "explicit", string? target = null) => new()
    {
        ["title"] = title, ["category"] = category, ["originalId"] = originalId, ["originalText"] = originalText,
        ["description"] = originalText ?? title, ["targetValue"] = target, ["targetOrigin"] = target is null ? null : "proposed",
        ["sourceIds"] = originalId is null ? new JsonArray() : Strings(originalId),
        ["requirementOrigin"] = origin, ["derivationNote"] = origin == "explicit" ? null : "Because",
        ["evidence"] = originalText is null ? new JsonArray() : new JsonArray(Quote("srs", originalText, originalId))
    };

    private static JsonObject Suggestion(
        string title, string type, string reason, string gapType = "missing_capability", string? description = null,
        string? category = null, JsonArray? related = null, JsonArray? evidence = null, string? target = null) => new()
    {
        ["type"] = type, ["title"] = title, ["description"] = description ?? title, ["actor"] = type == "Functional" ? "User" : null,
        ["expectedResult"] = null, ["category"] = category, ["targetValue"] = target, ["reason"] = reason, ["gapType"] = gapType,
        ["relatedSourceIds"] = related ?? new JsonArray(), ["businessObjectiveCodes"] = new JsonArray(),
        ["requirementOrigin"] = "derived", ["assumedClarifications"] = new JsonArray(), ["evidence"] = evidence ?? new JsonArray()
    };

    private static string Response(JsonArray frs, JsonArray? nfrs = null, JsonArray? suggestions = null) => new JsonObject
    {
        ["functionalRequirements"] = frs, ["nonFunctionalRequirements"] = nfrs ?? new JsonArray(), ["suggestedRequirements"] = suggestions ?? new JsonArray()
    }.ToJsonString();

    private const string Fr1 = "The system shall display a Patient Dashboard screen presenting enrolments in a paginated grid.";
    private const string Fr2 = "The system shall allow an authorized user to export the dashboard grid as a PDF file.";
    private const string Nfr1 = "Internal numeric record identifiers shall not be exposed to the client.";

    private static string DocxResponse(JsonArray? suggestions = null, string fr1Title = "Patient dashboard grid", string fr2Title = "Export grid as PDF") => Response(
        [FrItem(fr1Title, "FR-PDE-01", Fr1, originalPriority: "Must"), FrItem(fr2Title, "FR-PDE-02", Fr2, originalPriority: "Should")],
        [NfrItem("Hide internal identifiers", "Security", "NFR-SEC-01", Nfr1)],
        suggestions);

    // ---- 1. clearly defined FRs and NFRs (table) -----------------------------------------------

    [Fact]
    public async Task Each_stated_requirement_is_extracted_once_with_its_source_ID_words_priority_and_passage()
    {
        var w = World.With(DocxTableSrs);

        var result = await w.GenerateAsync(DocxResponse());

        var frs = w.Of(ArtifactType.FunctionalRequirement);
        Assert.Equal(2, frs.Count);
        var first = Fr(frs[0]);
        Assert.Equal(("FR-PDE-01", Fr1, "Must", RequirementProvenanceFields.Srs), (first.OriginalId, first.OriginalText, first.OriginalPriority, first.Provenance));
        Assert.Contains("FR-PDE-01", first.SourceIds);
        // The real heading above the table, not the lone ID cell the heading detector also matches.
        Assert.Equal("6. Functional Requirements", first.OriginalPassage!.Heading);
        Assert.Equal("6. Functional Requirements", first.SourceSection);
        Assert.Equal("verified", first.EvidenceStatus);

        // The passage points at the statement's line in the stored source, for the source viewer.
        var lines = DocxTableSrs.Split('\n');
        Assert.NotNull(first.OriginalPassage);
        Assert.Equal(Fr1, lines[first.OriginalPassage!.Line]);
        Assert.Equal(w.Source.Id, first.OriginalPassage.SourceId);
        Assert.Equal("FR-PDE-01", first.OriginalPassage.Label);

        var nfr = Nfr(Assert.Single(w.Of(ArtifactType.NonFunctionalRequirement)));
        Assert.Equal(("NFR-SEC-01", Nfr1), (nfr.OriginalId, nfr.OriginalText));

        // Every defined FR/NFR ID is covered; the business rule ID BR-PDE-01 is not a requirement and was not extracted.
        Assert.DoesNotContain(frs, a => Fr(a).SourceIds.Contains("BR-PDE-01"));
        Assert.Empty(result.SuggestedRequirements);
        Assert.Equal("RequirementGeneration-v7", InMemoryAiReapDb.Rows(w.Db.AIExecutions).Select(e => e.PromptTemplateVersion).Distinct().Single());
    }

    [Fact]
    public async Task The_v7_prompt_only_extracts_and_the_additional_prompt_only_suggests()
    {
        var w = World.With(DocxTableSrs);
        var ai = new ScriptedAiChatClient(DocxResponse());
        await new RequirementGenerationService(ai, w.Db, new OfflineCurrentUser(), new AllowAllProjectAccess(), new NoDocumentsRetriever(),
            new BatchModeOff(), NullLogger<RequirementGenerationService>.Instance).GenerateAsync(w.Source.Id);

        var system = Assert.Single(ai.Prompts).System;
        Assert.Contains("EXTRACT the requirements it states. Do not suggest or add any.", system);
        Assert.Contains("split, merge or repeat one", string.Join(' ', system.Split((char[])['\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries)));
        Assert.DoesNotContain("suggestedRequirements", system);
        Assert.DoesNotContain("SUGGEST", system);
        Assert.Contains("\"statedAcceptanceCriteria\"", system);
        Assert.DoesNotContain("acceptanceCriteria", system); // the user-story stage's routing key (StubAiChatClient)

        var additional = RequirementGenerationService.AdditionalSystemPrompt;
        Assert.Contains("\"suggestedRequirements\"", additional);
        Assert.Contains("Never repeat or paraphrase a listed item or an earlier suggestion", additional);
        Assert.Contains("never invent business rules", additional);
        Assert.DoesNotContain("functionalRequirements", additional); // StubAiChatClient routes on it
        Assert.DoesNotContain("acceptanceCriteria", additional);
    }

    // ---- 2. requirements in PDF tables and paragraphs -------------------------------------------

    [Fact]
    public async Task A_paraphrased_original_text_is_replaced_by_the_source_passage_and_an_unwritten_priority_is_dropped()
    {
        var w = World.With(PdfTableSrs);

        await w.GenerateAsync(Response(
            [
                FrItem("Generate mock data", "VS-01", "The system generates demo nurses and patients.", originalPriority: "Must",
                    evidence: new JsonArray(Quote("srs", "The system shall generate mock data on demand", "VS-01"))),
                FrItem("Nurse profile", "VS-02", "Each nurse shall have a name, base location, shift start and end, skills and an on-duty flag.")
            ],
            [NfrItem("Auto-plan speed", "Performance", "NFR-01", "Auto-plan for 12 nurses and 60 patients shall finish in under 2 s on the server.")]));

        var frs = w.Of(ArtifactType.FunctionalRequirement).Select(Fr).ToList();
        // Not the model's paraphrase: the source's own words, wrapped lines joined, page footer and ID removed.
        Assert.Equal("The system shall generate mock data on demand: 2–12 nurses based at hospitals and 4–60 patients at known locations (default 6 and 24).",
            frs[0].OriginalText);
        Assert.Null(frs[0].OriginalPriority); // "Must" is not written for VS-01
        // A verbatim originalText across a line wrap is kept as given (spacing normalised).
        Assert.Equal("Each nurse shall have a name, base location, shift start and end, skills and an on-duty flag.", frs[1].OriginalText);
        Assert.Equal("NFR-01", Nfr(Assert.Single(w.Of(ArtifactType.NonFunctionalRequirement))).OriginalId);
    }

    [Fact]
    public async Task Requirements_in_paragraphs_without_IDs_are_extracted_by_their_verbatim_words()
    {
        var w = World.With(ParagraphSrs);

        await w.GenerateAsync(Response(
        [
            FrItem("Book online", null, "Patients must be able to book an appointment online.", actor: "Patient"),
            FrItem("Cancel booking", null, "Reception staff shall be able to cancel any booking.", actor: "Reception staff")
        ]));

        var frs = w.Of(ArtifactType.FunctionalRequirement).Select(Fr).ToList();
        Assert.Equal(2, frs.Count);
        Assert.All(frs, f => Assert.Null(f.OriginalId));
        Assert.Equal("Patients must be able to book an appointment online.", frs[0].OriginalText);
        Assert.Equal(1, frs[0].OriginalPassage!.Line); // the paragraph's line
    }

    [Fact]
    public async Task A_paragraph_requirement_is_not_extracted_again_on_a_re_run_but_a_short_fragment_does_not_swallow_another()
    {
        var w = World.With(ParagraphSrs);
        await w.GenerateAsync(Response([FrItem("Book online", null, "Patients must be able to book an appointment online.", actor: "Patient")]));

        var again = await w.GenerateAsync(Response(
        [
            FrItem("Online appointment booking", null, "Patients must be able to book an appointment online.", actor: "Patient", expectedResult: "Booked"),
            FrItem("Browser support", null, "modern browsers", actor: "Patient"),
            FrItem("Run in browsers", null, "The tool will run in modern browsers.", actor: "Patient")
        ]));

        Assert.Equal(1, again.SkippedDuplicates); // the booking statement, already extracted
        Assert.Equal(2, again.FunctionalRequirements.Count); // a two-word fragment does not hide the full statement
    }

    [Fact]
    public async Task A_model_original_text_that_is_not_in_the_source_is_never_stored()
    {
        var w = World.With(ParagraphSrs);

        await w.GenerateAsync(Response([FrItem("Book online", null, "Patients can book, reschedule and pay online.", actor: "Patient")]));

        var fr = Fr(Assert.Single(w.Of(ArtifactType.FunctionalRequirement)));
        Assert.Null(fr.OriginalText);
        Assert.Null(fr.OriginalPassage);
        Assert.Equal("unverified", fr.EvidenceStatus); // the existing evidence check still flags it
    }

    // ---- 3. no duplicates on a re-run --------------------------------------------------------------

    [Fact]
    public async Task A_second_run_with_reworded_output_adds_no_requirement_and_no_suggestion_again()
    {
        var w = World.With(DocxTableSrs);
        var suggestion = Suggestion("Audit trail of dashboard exports", "Functional", "Exports of patient data are not audited.");
        await w.ExtractAndGenerateAsync(DocxResponse(new JsonArray(suggestion.DeepClone())));

        var again = await w.ExtractAndGenerateAsync(DocxResponse(
            new JsonArray(Suggestion("Audit dashboard exports", "Functional", "Exports should leave an audit trail.",
                description: "Audit trail of dashboard exports")),
            fr1Title: "Show the enrolment dashboard", fr2Title: "PDF export of the grid"));

        Assert.Empty(again.FunctionalRequirements);
        Assert.Empty(again.NonFunctionalRequirements);
        Assert.Equal(3, again.SkippedDuplicates);
        Assert.Empty(again.SuggestedRequirements);
        Assert.Equal(1, again.SkippedSuggestions);
        Assert.Equal(2, w.Of(ArtifactType.FunctionalRequirement).Count);
        Assert.Single(w.Of(ArtifactType.SuggestedRequirement));
    }

    [Fact]
    public async Task The_same_requirement_listed_twice_in_one_response_is_saved_once()
    {
        var w = World.With(DocxTableSrs);

        var result = await w.GenerateAsync(Response(
        [
            FrItem("Dashboard grid", "FR-PDE-01", Fr1),
            FrItem("Paginated enrolment grid", "FR-PDE-01", Fr1, expectedResult: "Grid is paginated"),
            FrItem("Export grid as PDF", "FR-PDE-02", Fr2)
        ]));

        Assert.Equal(2, w.Of(ArtifactType.FunctionalRequirement).Count);
        Assert.Equal(1, result.SkippedDuplicates);
    }

    [Fact]
    public async Task Requirements_saved_before_v5_that_cite_an_ID_keep_it_from_being_extracted_again()
    {
        var w = World.With(DocxTableSrs);
        w.Db.Artifacts.Add(new Artifact
        {
            Id = Guid.NewGuid(), ProjectId = w.Source.ProjectId, RequirementSourceId = w.Source.Id, ArtifactType = ArtifactType.FunctionalRequirement,
            Code = "FR-001", Title = "Old grid requirement", Status = ArtifactStatus.AiGenerated, Origin = ArtifactOrigin.Ai, CurrentVersion = 1,
            DataJson = JsonSerializer.Serialize(new FunctionalRequirementPayload { Actor = "User", SourceIds = ["FR-PDE-01"] }), CreatedByUserId = "x"
        });

        var result = await w.GenerateAsync(DocxResponse());

        Assert.Equal(["FR-PDE-02"], result.FunctionalRequirements.Select(r => r.Data.GetProperty("originalId").GetString()));
    }

    // ---- 4. inferences are suggestions, never requirements -----------------------------------------

    [Fact]
    public async Task Assumed_and_inferred_items_listed_as_requirements_are_not_saved_and_extraction_generates_nothing()
    {
        var w = World.With(DocxTableSrs);

        var result = await w.GenerateAsync(Response(
        [
            FrItem("Dashboard grid", "FR-PDE-01", Fr1),
            FrItem("Bulk delete enrolments", null, null, origin: "assumed", note: "Not stated; assumed useful."),
            FrItem("Remember grid sort order", null, null, origin: "derived")
        ], suggestions: new JsonArray(Suggestion("Audit exports", "Functional", "Not audited."))));

        Assert.Single(w.Of(ArtifactType.FunctionalRequirement)); // only the stated one is a requirement
        Assert.Empty(w.Of(ArtifactType.SuggestedRequirement)); // v7: nothing is generated without the person asking
        Assert.Empty(result.SuggestedRequirements);
        Assert.Equal(2, result.NotStatedItems);

        // Nothing downstream sees them: coverage counts FR/NFR only.
        Assert.Equal(SourceIdCoverage.Incomplete, result.SourceIdCoverage!.Status);
    }

    [Fact]
    public async Task A_derived_requirement_backed_by_an_answered_clarification_stays_a_requirement()
    {
        var w = World.With(DocxTableSrs);
        w.Db.Artifacts.Add(new Artifact
        {
            Id = Guid.NewGuid(), ProjectId = w.Source.ProjectId, RequirementSourceId = w.Source.Id, ArtifactType = ArtifactType.ClarificationQuestion,
            Code = "CQ-001", Title = "Export audience", Status = ArtifactStatus.AiGenerated, Origin = ArtifactOrigin.Ai, CurrentVersion = 1, CreatedByUserId = "x",
            DataJson = JsonSerializer.Serialize(new ClarificationQuestionPayload
            {
                Question = "Who may export?", ClarificationStatus = "Answered", Answer = "Only practice managers may export the dashboard grid."
            })
        });

        await w.GenerateAsync(Response(
        [
            FrItem("Restrict export to practice managers", null, null, origin: "derived",
                evidence: new JsonArray(Quote("clarification", "Only practice managers may export the dashboard grid", reference: "CQ-001")))
        ]));

        var fr = Fr(Assert.Single(w.Of(ArtifactType.FunctionalRequirement)));
        Assert.Equal(RequirementProvenanceFields.Clarification, fr.Provenance);
        Assert.Empty(w.Of(ArtifactType.SuggestedRequirement));
    }

    // ---- 5. suggestions that duplicate a requirement are not offered ---------------------------------

    [Fact]
    public async Task A_suggestion_an_extracted_requirement_covers_is_kept_apart_as_already_covered_and_a_quality_gap_is_an_ordinary_suggestion()
    {
        var w = World.With(DocxTableSrs);

        var result = await w.ExtractAndGenerateAsync(DocxResponse(new JsonArray(
            Suggestion("Export dashboard grid to PDF", "Functional", "Users need a PDF export.",
                description: "An authorized user can export the dashboard grid as a PDF file."),
            Suggestion("Define a measurable export time", "NonFunctional", "FR-PDE-02 gives no time limit, so it cannot be tested.",
                gapType: "untestable", category: "Performance", related: Strings("FR-PDE-02"),
                description: "Export the dashboard grid as a PDF file within 5 seconds.", target: "5 s",
                evidence: new JsonArray(Quote("srs", "export the dashboard grid as a PDF file", "FR-PDE-02"))),
            Suggestion("Service availability target", "NonFunctional", "No availability is specified for the dashboard.",
                gapType: "nfr_gap", category: "availability", description: "The dashboard is available 99.5% of working hours."))));

        var saved = w.Of(ArtifactType.SuggestedRequirement);
        Assert.Equal(["Export dashboard grid to PDF", "Define a measurable export time", "Service availability target"], saved.Select(s => s.Title));
        Assert.Equal((0, 1), (result.SkippedSuggestions, result.CoveredSuggestions));
        Assert.Equal("wording", result.SuggestionComparison); // no embedding client in this test

        // The covered one is kept for review, never added or approved: it says what covers it and how.
        var covered = Sug(saved[0]);
        Assert.Equal(ArtifactStatus.AiGenerated, saved[0].Status);
        var by = Assert.Single(covered.CoveredBy);
        Assert.Equal((w.Of(ArtifactType.FunctionalRequirement)[1].Code, "FR-PDE-02", "wording"), (by.Code, by.SourceId, by.Basis));
        Assert.Equal("wording", covered.CoverageBasis);
        Assert.Equal(2, w.Of(ArtifactType.FunctionalRequirement).Count);

        var untestable = Sug(saved[1]);
        Assert.Empty(untestable.CoveredBy);
        Assert.Equal(("untestable", "NonFunctional", "Performance"), (untestable.GapType, untestable.RequirementType, untestable.Category));
        Assert.Equal(["FR-PDE-02"], untestable.RelatedSourceIds);
        var overlap = untestable.Overlaps.First();
        Assert.Equal(("FR-PDE-02", w.Of(ArtifactType.FunctionalRequirement)[1].Code), (overlap.SourceId, overlap.Code));
        Assert.Equal("verified", untestable.EvidenceStatus); // what the source does say is checked like any quote
        Assert.Equal("Availability", Sug(saved[2]).Category); // category normalised to the vocabulary
    }

    [Fact]
    public async Task A_rejected_suggestion_is_not_offered_again()
    {
        var w = World.With(DocxTableSrs);
        await w.ExtractAndGenerateAsync(DocxResponse(new JsonArray(Suggestion("Session timeout", "NonFunctional", "No timeout is stated.", category: "Security",
            description: "Sessions end after 20 minutes of inactivity."))));
        var suggestion = Assert.Single(w.Of(ArtifactType.SuggestedRequirement));
        await w.Suggestions().RejectAsync(suggestion.Id, new RejectSuggestionRequest("Handled by the identity provider", suggestion.CurrentVersion));

        var again = await w.ExtractAndGenerateAsync(DocxResponse(new JsonArray(Suggestion("Inactivity timeout", "NonFunctional", "Sessions should time out.",
            category: "Security", description: "Sessions end after 20 minutes of inactivity."))));

        Assert.Empty(again.SuggestedRequirements);
        Assert.Equal(1, again.SkippedSuggestions);
    }

    // ---- 6. partially defined / no explicit requirements / ambiguous and conflicting ----------------

    [Fact]
    public async Task A_source_that_states_no_functional_requirement_yields_only_suggestions_and_no_requirements()
    {
        var w = World.With("Vision\nWe want to reduce missed appointments across our clinics.\n");

        var result = await w.ExtractAndGenerateAsync(Response([], suggestions: new JsonArray(
            Suggestion("Appointment reminders", "Functional", "The vision to reduce missed appointments implies reminders.", gapType: "objective_implied",
                evidence: new JsonArray(Quote("srs", "We want to reduce missed appointments across our clinics"))))));

        Assert.Empty(w.Of(ArtifactType.FunctionalRequirement));
        var suggestion = Sug(Assert.Single(w.Of(ArtifactType.SuggestedRequirement)));
        Assert.Equal(("objective_implied", "verified"), (suggestion.GapType, suggestion.EvidenceStatus));
        Assert.Single(result.SuggestedRequirements);
    }

    [Fact]
    public async Task Partially_defined_requirements_are_extracted_as_written_and_their_gaps_suggested()
    {
        var w = World.With(PdfTableSrs);

        await w.ExtractAndGenerateAsync(Response(
            [FrItem("Nurse profile", "VS-02", "Each nurse shall have a name, base location, shift start and end, skills and an on-duty flag.")],
            suggestions: new JsonArray(Suggestion("Validate shift times", "Functional", "VS-02 does not say what happens when a shift ends before it starts.",
                gapType: "incomplete", related: Strings("VS-02", "VS-99"),
                description: "Reject a nurse whose shift end is before the shift start."))));

        var suggestion = Sug(Assert.Single(w.Of(ArtifactType.SuggestedRequirement)));
        Assert.Equal(["VS-02"], suggestion.RelatedSourceIds); // VS-99 is not in the source: dropped, not invented
    }

    [Fact]
    public async Task Conflicting_requirements_are_both_extracted_and_a_resolution_is_suggested_without_being_dropped()
    {
        var w = World.With(ConflictingSrs);

        await w.ExtractAndGenerateAsync(Response(
            [
                FrItem("Inactivity logout", "REQ-1", "Users shall be logged out after 15 minutes of inactivity."),
                FrItem("All-day session", "REQ-2", "Users shall stay signed in for the whole working day without logging in again.")
            ],
            suggestions: new JsonArray(Suggestion("Resolve session length conflict", "Functional", "REQ-1 and REQ-2 contradict each other.",
                gapType: "conflicting", related: Strings("REQ-1", "REQ-2"),
                description: "Users shall be logged out after 15 minutes of inactivity unless they stay signed in for the working day."))));

        Assert.Equal(["REQ-1", "REQ-2"], w.Of(ArtifactType.FunctionalRequirement).Select(a => Fr(a).OriginalId));
        var suggestion = Sug(Assert.Single(w.Of(ArtifactType.SuggestedRequirement)));
        Assert.Equal("conflicting", suggestion.GapType);
        Assert.NotEmpty(suggestion.Overlaps);
    }

    [Fact]
    public async Task A_malformed_suggestion_list_never_fails_the_extraction()
    {
        var w = World.With(DocxTableSrs);
        var response = JsonNode.Parse(DocxResponse())!.AsObject();
        response["suggestedRequirements"] = "none";

        var result = await w.GenerateAsync(response.ToJsonString());

        Assert.Equal(2, result.FunctionalRequirements.Count);
        Assert.Empty(result.SuggestedRequirements);
    }

    // ---- 7. human approval: accept, reject, edit ------------------------------------------------------

    [Fact]
    public async Task Accepting_a_suggestion_adds_a_draft_requirement_authored_by_the_accepter_and_never_approves_it()
    {
        var w = World.With(DocxTableSrs);
        await w.ExtractAndGenerateAsync(DocxResponse(new JsonArray(Suggestion("Audit dashboard exports", "Functional", "Exports of patient data are not audited.",
            description: "Every export of the dashboard grid is recorded in the audit log.",
            evidence: new JsonArray(Quote("srs", "export the dashboard grid as a PDF file", "FR-PDE-02"), Quote("srs", "words that are nowhere in the source at all"))))));
        var suggestion = Assert.Single(w.Of(ArtifactType.SuggestedRequirement));
        var accepter = new User("ba-2", Roles.BusinessAnalyst);

        var accepted = await w.Suggestions(accepter).AcceptAsync(suggestion.Id, new AcceptSuggestionRequest(suggestion.CurrentVersion));

        var fr = w.Of(ArtifactType.FunctionalRequirement).Single(a => a.Id == accepted!.Requirement.Id);
        Assert.Equal((ArtifactStatus.Draft, "ba-2", "FR-003"), (fr.Status, fr.CreatedByUserId, fr.Code));
        var payload = Fr(fr);
        Assert.Equal((RequirementProvenanceFields.AcceptedSuggestion, suggestion.Code, "derived"), (payload.Provenance, payload.SuggestedFromCode, payload.RequirementOrigin));
        Assert.Equal("Exports of patient data are not audited.", payload.DerivationNote);
        Assert.Equal("Every export of the dashboard grid is recorded in the audit log.", payload.Description);
        Assert.Single(payload.Evidence); // only the verified quote is carried over
        Assert.Equal("verified", payload.EvidenceStatus);
        Assert.Null(payload.OriginalId); // it is not a requirement of the source

        var decided = w.Of(ArtifactType.SuggestedRequirement).Single();
        Assert.Equal((ArtifactStatus.Approved, "accepted", fr.Code), (decided.Status, Sug(decided).Decision, Sug(decided).AcceptedArtifactCode));
        Assert.Equal(2, decided.CurrentVersion);

        // Not approved, and its accepter (= author) cannot approve it.
        Assert.NotEqual(ArtifactStatus.Approved, fr.Status);
        await Assert.ThrowsAsync<ConflictException>(() => w.Suggestions(accepter).AcceptAsync(suggestion.Id, new AcceptSuggestionRequest()));
        await Assert.ThrowsAsync<ConflictException>(() => w.Suggestions(accepter).RejectAsync(suggestion.Id, new RejectSuggestionRequest("late")));
    }

    [Fact]
    public async Task A_suggestion_cannot_be_approved_through_the_status_endpoint_and_rejecting_needs_a_reason()
    {
        var w = World.With(DocxTableSrs);
        await w.ExtractAndGenerateAsync(DocxResponse(new JsonArray(Suggestion("Session timeout", "NonFunctional", "No timeout.", category: "Security"))));
        var suggestion = Assert.Single(w.Of(ArtifactType.SuggestedRequirement));

        await Assert.ThrowsAsync<ConflictException>(() => w.Artifacts(new User("rev", Roles.Reviewer))
            .UpdateStatusAsync(suggestion.Id, new UpdateArtifactStatusRequest(ArtifactStatus.Approved, "ok", suggestion.CurrentVersion)));
        await Assert.ThrowsAsync<RequestValidationException>(() => w.Suggestions().RejectAsync(suggestion.Id, new RejectSuggestionRequest(" ")));
        Assert.Equal(ArtifactStatus.AiGenerated, w.Of(ArtifactType.SuggestedRequirement).Single().Status);
    }

    [Fact]
    public async Task Editing_a_suggestion_changes_only_its_content_and_an_NFR_suggestion_needs_a_category_to_be_accepted()
    {
        var w = World.With(DocxTableSrs);
        await w.ExtractAndGenerateAsync(DocxResponse(new JsonArray(Suggestion("Session timeout", "NonFunctional", "No timeout is stated.", category: "weird"))));
        var suggestion = Assert.Single(w.Of(ArtifactType.SuggestedRequirement));
        Assert.Null(Sug(suggestion).Category);
        await Assert.ThrowsAsync<RequestValidationException>(() => w.Suggestions().AcceptAsync(suggestion.Id, new AcceptSuggestionRequest()));

        var edited = JsonNode.Parse(suggestion.DataJson)!.AsObject();
        edited["category"] = "Security";
        edited["Reason"] = "Forged reason";
        edited["Decision"] = "accepted";
        await w.Artifacts().UpdateAsync(suggestion.Id, new UpdateArtifactRequest(null, null, JsonDocument.Parse(edited.ToJsonString()).RootElement, null));

        var after = Sug(w.Of(ArtifactType.SuggestedRequirement).Single());
        Assert.Equal(("Security", "No timeout is stated.", null), (after.Category, after.Reason, after.Decision));

        var accepted = await w.Suggestions().AcceptAsync(suggestion.Id, new AcceptSuggestionRequest());
        var nfr = Nfr(w.Of(ArtifactType.NonFunctionalRequirement).Single(a => a.Id == accepted!.Requirement.Id));
        Assert.Equal("Security", nfr.Category);
    }

    [Fact]
    public async Task An_edit_never_changes_where_an_extracted_requirement_came_from()
    {
        var w = World.With(DocxTableSrs);
        await w.GenerateAsync(DocxResponse());
        var fr = w.Of(ArtifactType.FunctionalRequirement)[0];

        var edited = JsonNode.Parse(fr.DataJson)!.AsObject();
        edited["Description"] = "Show enrolments in a paginated grid.";
        edited["OriginalId"] = "FR-PDE-99";
        edited["originalText"] = "Something else entirely.";
        await w.Artifacts().UpdateAsync(fr.Id, new UpdateArtifactRequest(null, null, JsonDocument.Parse(edited.ToJsonString()).RootElement, null));

        var after = Fr(w.Of(ArtifactType.FunctionalRequirement)[0]);
        Assert.Equal(("Show enrolments in a paginated grid.", "FR-PDE-01", Fr1), (after.Description, after.OriginalId, after.OriginalText));
    }

    [Fact]
    public void A_developer_never_sees_a_pending_suggestion_or_the_source_wording_of_a_requirement()
    {
        var developer = new User("dev", Roles.Developer);
        Assert.False(developer.CanSee(ArtifactType.SuggestedRequirement, ArtifactStatus.AiGenerated));

        var redacted = JsonNode.Parse(RequirementEvidenceFields.RedactForRestrictedCaller(JsonSerializer.Serialize(new FunctionalRequirementPayload
        {
            Actor = "User", OriginalId = "FR-1", OriginalText = "secret source words", OriginalPassage = new SourceReferencePayload { Line = 3 }
        })))!.AsObject();
        Assert.Equal("FR-1", redacted["OriginalId"]!.GetValue<string>());
        Assert.False(redacted.ContainsKey("OriginalText"));
        Assert.False(redacted.ContainsKey("OriginalPassage"));
    }

    // ---- meaning-based duplicates (embeddings; a fake provider - no live calls) ---------------------------

    // Maps each text to a vector by the concept words it contains, so two texts with no words in common
    // can still mean the same thing - as a real embedding model would place them.
    private sealed class ConceptEmbeddings(params (string Concept, string[] Words)[] concepts) : IEmbeddingClient
    {
        public string ModelName => "fake-concept-embedding";
        public List<string> Embedded { get; } = [];
        public bool Fail { get; init; }

        public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default)
        {
            if (Fail) throw new HttpRequestException("429 Too Many Requests");
            lock (Embedded) Embedded.Add(text);
            var lower = text.ToLowerInvariant();
            var vector = concepts.Select(c => c.Words.Any(lower.Contains) ? 1f : 0f).Append(0.05f).ToArray();
            return Task.FromResult(vector);
        }
    }

    private static ConceptEmbeddings Concepts(bool fail = false) => new(
        ("grid", ["dashboard grid", "list of enrolments", "enrolment list"]),
        ("pdf", ["pdf", "printable document"]),
        ("download", ["export", "download", "save a copy"]),
        ("audit", ["audit", "who did what"]))
    { Fail = fail };

    private static Task<GenerateRequirementsResult> GenerateWithAsync(World w, string response, IEmbeddingClient embeddings) =>
        RunWorkflowAsync(w, response, embeddings);

    private static JsonArray Paraphrase() => new(Suggestion("Save a printable document of the enrolment list", "Functional",
        "Users may need an offline copy.", description: "A user can save a copy of the enrolment list as a printable document."));

    [Fact]
    public async Task A_suggestion_that_means_the_same_as_a_requirement_in_other_words_is_found_covered_by_meaning()
    {
        var w = World.With(DocxTableSrs);
        var embeddings = Concepts();

        var result = await GenerateWithAsync(w, DocxResponse(Paraphrase()), embeddings);

        var suggestion = Sug(Assert.Single(w.Of(ArtifactType.SuggestedRequirement)));
        var by = Assert.Single(suggestion.CoveredBy);
        Assert.Equal(("FR-PDE-02", "meaning"), (by.SourceId, by.Basis));
        Assert.Equal("meaning", suggestion.CoverageBasis);
        Assert.True(by.Similarity >= SemanticSimilarity.CoveredCosine);
        Assert.Equal(1, result.CoveredSuggestions);
        Assert.Equal("wording and meaning (fake-concept-embedding)", result.SuggestionComparison);
        Assert.InRange(embeddings.Embedded.Count, 2, SemanticSimilarity.MaxTexts);
    }

    [Fact]
    public async Task Without_embeddings_the_same_paraphrase_is_an_ordinary_suggestion()
    {
        var w = World.With(DocxTableSrs);

        var result = await w.ExtractAndGenerateAsync(DocxResponse(Paraphrase()));

        Assert.Empty(Sug(Assert.Single(w.Of(ArtifactType.SuggestedRequirement))).CoveredBy);
        Assert.Equal(0, result.CoveredSuggestions);
    }

    [Fact]
    public async Task An_embedding_provider_failure_never_fails_generation_it_falls_back_to_wording()
    {
        var w = World.With(DocxTableSrs);

        var result = await GenerateWithAsync(w, DocxResponse(Paraphrase()), Concepts(fail: true));

        Assert.Equal(2, result.FunctionalRequirements.Count);
        Assert.Single(result.SuggestedRequirements);
        Assert.Equal("wording", result.SuggestionComparison);
    }

    [Fact]
    public async Task The_offline_stub_embedding_is_never_used_for_meaning()
    {
        var w = World.With(DocxTableSrs);

        var result = await GenerateWithAsync(w, DocxResponse(Paraphrase()), new AiReap.Infrastructure.Ai.StubEmbeddingClient());

        Assert.Equal("wording", result.SuggestionComparison);
    }

    [Fact]
    public async Task A_meaning_repeat_of_an_earlier_suggestion_is_not_offered_again()
    {
        var w = World.With(DocxTableSrs);
        await GenerateWithAsync(w, DocxResponse(new JsonArray(Suggestion("Audit dashboard exports", "Functional", "Not audited.",
            description: "Every export of the dashboard grid is recorded in the audit log."))), Concepts());

        var again = await GenerateWithAsync(w, DocxResponse(new JsonArray(Suggestion("Record who did what on the grid", "Functional", "Accountability.",
            description: "Keep a trail of who did what when the dashboard grid is downloaded."))), Concepts());

        Assert.Empty(again.SuggestedRequirements);
        Assert.Equal(1, again.SkippedSuggestions);
    }

    [Theory]
    [InlineData("Users can view their enrolments", "The system shall display the user's enrolments.")]
    [InlineData("Remove a draft enrolment", "The system shall allow an authorized user to delete a draft enrolment.")]
    [InlineData("Sign in with a password", "Users shall log in with a password.")]
    public void Common_requirement_synonyms_count_as_the_same_words(string suggestion, string requirement)
    {
        Assert.Equal(RequirementOverlap.Level.Covered,
            RequirementOverlap.Compare(RequirementOverlap.Terms(suggestion), RequirementOverlap.Terms(requirement)).Level);
    }

    // ---- Word tables: the requirement's own cell -------------------------------------------------------

    private const string LegacyTableSrs =
        "14. Non-Functional Requirements\n" +
        "14.1 Security\n" +
        "ID\nRequirement\nEvidence / Reference\n" +
        "NFR-SEC-01\nThe dashboard search query construction should be reviewed for parameterization.\n§17, Recommendation 8\n" +
        "NFR-SEC-02\nInternal numeric record identifiers shall not be exposed to the client.\n§12, §18.10 (Data Entity Glossary)\n";

    private const string PipedTableSrs =
        "6. Functional Requirements\n" +
        "ID | Priority | Requirement | Related Business Rule(s)\n" +
        "FR-PDE-01 | Must | The system shall display a Patient Dashboard screen presenting enrolments in a paginated grid. | BR-PDE-01\n" +
        "FR-PDE-02 | Could | The system shall allow an authorized user to export the dashboard grid as a PDF file. | —\n";

    // The model names the ID and quotes part of it, but its originalText is a paraphrase: the server must
    // take the source's own words - the requirement cell only.
    private static JsonObject Paraphrased(string id, string quote, string? category = null) => category is null
        ? FrItem($"Requirement {id}", id, "A paraphrase the source does not contain.", evidence: new JsonArray(Quote("srs", quote, id)))
        : new JsonObject
        {
            ["title"] = $"Requirement {id}", ["category"] = category, ["originalId"] = id, ["originalText"] = "A paraphrase the source does not contain.",
            ["description"] = "x", ["sourceIds"] = Strings(id), ["requirementOrigin"] = "explicit", ["evidence"] = new JsonArray(Quote("srs", quote, id))
        };

    [Fact]
    public async Task A_word_table_read_one_cell_per_line_gives_the_requirement_cell_without_the_trailing_reference_cell()
    {
        var w = World.With(LegacyTableSrs);

        await w.GenerateAsync(Response([], new JsonArray(
            Paraphrased("NFR-SEC-01", "search query construction should be reviewed", "Security"),
            Paraphrased("NFR-SEC-02", "identifiers shall not be exposed to the client", "Security")),
            new JsonArray(Suggestion("Placeholder", "Functional", "keeps the response valid"))));

        var nfrs = w.Of(ArtifactType.NonFunctionalRequirement).Select(Nfr).ToList();
        Assert.Equal("The dashboard search query construction should be reviewed for parameterization.", nfrs[0].OriginalText);
        Assert.Equal("Internal numeric record identifiers shall not be exposed to the client.", nfrs[1].OriginalText);
        Assert.Equal("14.1 Security", nfrs[1].OriginalPassage!.Heading);
        Assert.Equal("14.1 Security", nfrs[1].SourceSection);
    }

    [Fact]
    public async Task A_word_table_row_with_pipes_gives_the_requirement_cell_and_the_priority_column()
    {
        var w = World.With(PipedTableSrs);

        await w.GenerateAsync(Response(
        [
            Paraphrased("FR-PDE-01", "presenting enrolments in a paginated grid"),
            Paraphrased("FR-PDE-02", "export the dashboard grid as a PDF file")
        ]));

        var frs = w.Of(ArtifactType.FunctionalRequirement).Select(Fr).ToList();
        Assert.Equal("The system shall display a Patient Dashboard screen presenting enrolments in a paginated grid.", frs[0].OriginalText);
        Assert.Equal(("Must", "Could"), (frs[0].OriginalPriority, frs[1].OriginalPriority)); // from the Priority column
        Assert.Equal("The system shall allow an authorized user to export the dashboard grid as a PDF file.", frs[1].OriginalText);
    }

    [Fact]
    public void A_line_holding_only_IDs_is_never_a_section_heading_for_requirement_sections()
    {
        var sections = SrsIdExtractor.SectionsById(DocxTableSrs);
        Assert.Equal("6. Functional Requirements", sections["FR-PDE-01"]);
        Assert.Equal("6. Functional Requirements", sections["BR-PDE-01"]);
        Assert.Equal("14. Non-Functional Requirements", sections["NFR-SEC-01"]);
        Assert.True(SrsIdExtractor.IsIdOnlyLine("BR-PDE-02, BR-PDE-04"));
        Assert.False(SrsIdExtractor.IsIdOnlyLine("FR-001 LOGIN"));
        Assert.False(SrsIdExtractor.IsIdOnlyLine("SECURITY"));
        // v6 — the general heading rule agrees: a line of nothing but IDs (a table cell, a Covers cell such as
        // "GUI-SH-01–03") is never a section heading anywhere (chunker, clarifications, rules, upload text).
        Assert.False(SourceChunker.IsSectionHeading("FR-PDE-01"));
    }

    // ---- NFR category before acceptance ----------------------------------------------------------------

    [Fact]
    public async Task An_NFR_suggestion_without_a_category_is_accepted_with_the_category_chosen_at_acceptance()
    {
        var w = World.With(DocxTableSrs);
        await w.ExtractAndGenerateAsync(DocxResponse(new JsonArray(Suggestion("Session timeout", "NonFunctional", "No timeout is stated.", category: "weird"))));
        var suggestion = Assert.Single(w.Of(ArtifactType.SuggestedRequirement));

        var none = await Assert.ThrowsAsync<RequestValidationException>(() => w.Suggestions().AcceptAsync(suggestion.Id, new AcceptSuggestionRequest()));
        Assert.Contains("Choose a category", none.Message);
        await Assert.ThrowsAsync<RequestValidationException>(() => w.Suggestions().AcceptAsync(suggestion.Id, new AcceptSuggestionRequest(Category: "Speed")));

        var accepted = await w.Suggestions().AcceptAsync(suggestion.Id, new AcceptSuggestionRequest(suggestion.CurrentVersion, Category: "security"));

        Assert.Equal("Security", Nfr(w.Of(ArtifactType.NonFunctionalRequirement).Single(a => a.Id == accepted!.Requirement.Id)).Category);
        Assert.Equal("Security", Sug(w.Of(ArtifactType.SuggestedRequirement).Single()).Category);
    }

    [Fact]
    public async Task A_category_is_refused_for_a_functional_suggestion()
    {
        var w = World.With(DocxTableSrs);
        await w.ExtractAndGenerateAsync(DocxResponse(new JsonArray(Suggestion("Bulk release", "Functional", "Only single release exists."))));
        var suggestion = Assert.Single(w.Of(ArtifactType.SuggestedRequirement));

        await Assert.ThrowsAsync<RequestValidationException>(() => w.Suggestions().AcceptAsync(suggestion.Id, new AcceptSuggestionRequest(Category: "Security")));
    }

    // ---- overlap heuristic ----------------------------------------------------------------------------

    [Theory]
    [InlineData("Export the grid as PDF", "The system shall allow users to export the dashboard grid as a PDF file.", RequirementOverlap.Level.Covered)]
    [InlineData("Export the grid as CSV", "The system shall allow users to export the dashboard grid as a PDF file.", RequirementOverlap.Level.Partial)]
    [InlineData("Encrypt patient data at rest", "All patient data shall be encrypted at rest and in transit.", RequirementOverlap.Level.Covered)]
    [InlineData("Send appointment reminders by SMS", "The system shall allow users to export the dashboard grid as a PDF file.", RequirementOverlap.Level.None)]
    public void Overlap_is_judged_on_content_words_not_boilerplate(string suggestion, string requirement, RequirementOverlap.Level expected)
    {
        Assert.Equal(expected, RequirementOverlap.Compare(RequirementOverlap.Terms(suggestion), RequirementOverlap.Terms(requirement)).Level);
    }
}
