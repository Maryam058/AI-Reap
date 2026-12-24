using System.Text.Json;
using System.Text.Json.Nodes;
using AiReap.Application.Ai;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Application.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using AiReap.Tests.SrsEval;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AiReap.Tests;

// Additional-requirements workflow: (1) extraction of what the SRS states, automatically and without generating
// anything; (2) a deterministic gap analysis; (3) the person is asked; (4) only on "yes" a separate AI call
// generates missing FR / NFR / acceptance criteria, saved apart as SuggestedRequirement. "No" generates nothing;
// a failed generation can be retried without repeating extraction; nothing ever duplicates or overwrites an
// extracted requirement. Offline: the REAL generation and status services over InMemoryAiReapDb with scripted
// AI responses (ScriptedAiChatClient throws on any unexpected call) - no AI provider, no SQL, no network.
public class AdditionalRequirementsWorkflowTests
{
    private const string DashboardSrs =
        "1. Introduction\n" +
        "This document specifies the Patient Dashboard.\n" +
        "6. Functional Requirements\n" +
        "ID\nPriority\nRequirement\nRelated Business Rule(s)\n" +
        "FR-PDE-01\nMust\nThe system shall display a Patient Dashboard screen presenting enrolments in a paginated grid.\nBR-PDE-01\n" +
        "FR-PDE-02\nShould\nThe system shall allow an authorized user to export the dashboard grid as a PDF file.\n—\n" +
        "14. Non-Functional Requirements\n" +
        "ID\nRequirement\n" +
        "NFR-SEC-01\nInternal numeric record identifiers shall not be exposed to the client.\n";

    private const string Fr1 = "The system shall display a Patient Dashboard screen presenting enrolments in a paginated grid.";
    private const string Fr2 = "The system shall allow an authorized user to export the dashboard grid as a PDF file.";
    private const string Nfr1 = "Internal numeric record identifiers shall not be exposed to the client.";

    // A batch converter with one requirement and the criterion that covers it: nothing interactive, no users,
    // no stored data - the gap analysis has nothing to offer.
    private const string CompleteSrs =
        "1. Functional requirements\n" +
        "FR-01 The system shall convert each nightly batch file to the archive format.\n" +
        "2. Acceptance criteria\n" +
        "ID Check Covers\n" +
        "AC-01 A converted batch file opens in the archive tool without errors. FR-01\n";

    // ---- harness ---------------------------------------------------------------------------

    private sealed class World
    {
        public InMemoryAiReapDb Db { get; } = new();
        public RequirementSource Source { get; private set; } = null!;

        public static World With(string text)
        {
            var w = new World();
            var project = new Project { Id = Guid.NewGuid(), Name = "Additional requirements", CreatedByUserId = "phase0-offline-user" };
            w.Source = new RequirementSource
            {
                Id = Guid.NewGuid(), ProjectId = project.Id, SourceType = RequirementSourceType.Paste, RawText = text, CreatedByUserId = "phase0-offline-user"
            };
            w.Db.Projects.Add(project);
            w.Db.RequirementSources.Add(w.Source);
            return w;
        }

        public RequirementGenerationService Service(IAiChatClient client) =>
            new(client, Db, new OfflineCurrentUser(), new AllowAllProjectAccess(), new NoDocumentsRetriever(), new BatchModeOff(),
                NullLogger<RequirementGenerationService>.Instance);

        public async Task<ScriptedAiChatClient> ExtractAsync(string response)
        {
            var ai = new ScriptedAiChatClient(response);
            await Service(ai).GenerateAsync(Source.Id);
            return ai;
        }

        public async Task<(GenerateAdditionalRequirementsResult Result, ScriptedAiChatClient Ai)> GenerateAdditionalAsync(string response)
        {
            var ai = new ScriptedAiChatClient(response);
            return (await Service(ai).GenerateAdditionalAsync(Source.Id), ai);
        }

        // No AI response is scripted: declining must make no AI call.
        public Task DeclineAsync() => Service(new ScriptedAiChatClient()).DeclineAdditionalAsync(Source.Id);

        public async Task<ExtractionStatus> StatusAsync() => (await new ExtractionStatusService(Db, new AllowAllProjectAccess()).GetAsync(Source.Id))!;

        public List<Artifact> Of(ArtifactType type) =>
            InMemoryAiReapDb.Rows(Db.Artifacts).Where(a => a.ArtifactType == type).OrderBy(a => a.Code, StringComparer.Ordinal).ToList();

        public List<AIExecution> Executions(string operation) =>
            InMemoryAiReapDb.Rows(Db.AIExecutions).Where(e => e.OperationType == operation).ToList();

        // Everything extracted, as it is stored: any change to an extracted record shows up here.
        public List<(Guid, ArtifactStatus, int, string)> ExtractedSnapshot() =>
            InMemoryAiReapDb.Rows(Db.Artifacts)
                .Where(a => a.ArtifactType is ArtifactType.FunctionalRequirement or ArtifactType.NonFunctionalRequirement or ArtifactType.RequirementAcceptanceCriterion)
                .OrderBy(a => a.Code, StringComparer.Ordinal)
                .Select(a => (a.Id, a.Status, a.CurrentVersion, a.DataJson))
                .ToList();
    }

    private sealed class FailingAiChatClient : IAiChatClient
    {
        public string ModelName => "failing-offline";
        public Task<string> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default) =>
            throw new AiProviderException(AiFailureKind.Unavailable, "offline", "The AI provider is unavailable (simulated).");
    }

    private static readonly JsonSerializerOptions Read = new() { PropertyNameCaseInsensitive = true };
    private static SuggestedRequirementPayload Sug(Artifact a) => JsonSerializer.Deserialize<SuggestedRequirementPayload>(a.DataJson, Read)!;

    private static JsonArray Strings(params string[] values) => new(values.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());

    private static JsonObject Quote(string quote, string? sourceId) => new() { ["from"] = "srs", ["quote"] = quote, ["sourceId"] = sourceId, ["ref"] = null };

    private static JsonObject FrItem(string title, string id, string text) => new()
    {
        ["title"] = title, ["actor"] = "User", ["priority"] = "High", ["originalId"] = id, ["originalText"] = text, ["originalPriority"] = null,
        ["description"] = text, ["preconditions"] = null, ["inputs"] = null, ["processing"] = null, ["expectedResult"] = "Done",
        ["dependencies"] = new JsonArray(), ["businessObjectiveCodes"] = new JsonArray(), ["sourceReferences"] = new JsonArray(),
        ["sourceIds"] = Strings(id), ["dependsOnSourceIds"] = new JsonArray(), ["requirementOrigin"] = "explicit",
        ["derivationNote"] = null, ["assumedClarifications"] = new JsonArray(), ["evidence"] = new JsonArray(Quote(text, id))
    };

    private static JsonObject NfrItem(string title, string category, string id, string text) => new()
    {
        ["title"] = title, ["category"] = category, ["originalId"] = id, ["originalText"] = text, ["description"] = text,
        ["targetValue"] = null, ["targetOrigin"] = null, ["sourceIds"] = Strings(id), ["requirementOrigin"] = "explicit",
        ["derivationNote"] = null, ["evidence"] = new JsonArray(Quote(text, id))
    };

    private static JsonObject Suggestion(string type, string title, string reason, string gapType, string? description = null,
        string? category = null, JsonArray? related = null) => new()
    {
        ["type"] = type, ["title"] = title, ["description"] = description ?? title, ["actor"] = type == "Functional" ? "User" : null,
        ["category"] = category, ["targetValue"] = null, ["reason"] = reason, ["gapType"] = gapType,
        ["relatedSourceIds"] = related ?? new JsonArray(), ["businessObjectiveCodes"] = new JsonArray(),
        ["requirementOrigin"] = "derived", ["assumedClarifications"] = new JsonArray(), ["evidence"] = new JsonArray()
    };

    // The extraction response: the stated requirements only (what a v7 model returns).
    private static string DashboardExtraction() => new JsonObject
    {
        ["functionalRequirements"] = new JsonArray(FrItem("Patient dashboard grid", "FR-PDE-01", Fr1), FrItem("Export grid as PDF", "FR-PDE-02", Fr2)),
        ["nonFunctionalRequirements"] = new JsonArray(NfrItem("Hide internal identifiers", "Security", "NFR-SEC-01", Nfr1)),
        ["statedAcceptanceCriteria"] = new JsonArray()
    }.ToJsonString();

    private static string Additional(params JsonObject[] suggestions) =>
        new JsonObject { ["suggestedRequirements"] = new JsonArray(suggestions.Select(s => (JsonNode)s).ToArray()) }.ToJsonString();

    private static string ThreeSuggestions() => Additional(
        Suggestion("Functional", "Filter the dashboard grid by clinic", "Clinic users need to narrow the grid to their own clinic.", "missing_capability"),
        Suggestion("NonFunctional", "Dashboard grid loads quickly", "No performance requirement is stated for the grid.", "nfr_gap",
            category: "Performance", description: "The dashboard grid shows its first page within a time the business agrees."),
        Suggestion("AcceptanceCriterion", "Exported PDF matches the grid", "FR-PDE-02 has no acceptance criterion.", "missing_acceptance",
            description: "The exported PDF lists the same rows and columns as the grid on screen.", related: Strings("FR-PDE-02", "FR-PDE-99")));

    // ---- 1. extraction, gap analysis and the question ----------------------------------------

    [Fact]
    public async Task Extraction_makes_one_AI_call_generates_nothing_and_the_status_asks_before_generating()
    {
        var w = World.With(DashboardSrs);

        var ai = await w.ExtractAsync(DashboardExtraction());

        Assert.Single(ai.Prompts); // extraction only: no generation call
        Assert.Equal(2, w.Of(ArtifactType.FunctionalRequirement).Count);
        Assert.Single(w.Of(ArtifactType.NonFunctionalRequirement));
        Assert.Empty(w.Of(ArtifactType.SuggestedRequirement));

        var status = await w.StatusAsync();
        Assert.Equal(ExtractionStatus.Completed, status.State);
        Assert.Equal(new ExtractionKindCounts(2, 1, 0), status.Extracted);
        Assert.Equal(GapAnalysisStatus.Completed, status.GapAnalysis.State);
        Assert.True(status.GapAnalysis.HasGaps);
        var acGap = Assert.Single(status.GapAnalysis.Gaps, g => g.Kind == RequirementGapAnalysis.MissingAcceptance);
        Assert.Equal(["FR-PDE-01", "FR-PDE-02"], acGap.RelatedIds);
        // Security is covered by NFR-SEC-01; the dashboard is a screen, so performance and usability are expected.
        var nfrGaps = status.GapAnalysis.Gaps.Where(g => g.Kind == RequirementGapAnalysis.NfrGap).Select(g => g.Title).ToList();
        Assert.DoesNotContain("No security requirement", nfrGaps);
        Assert.Contains("No performance requirement", nfrGaps);
        Assert.Contains("No accessibility requirement", nfrGaps);
        Assert.Equal(AdditionalGenerationStatus.AwaitingDecision, status.AdditionalGeneration.State);
        Assert.Empty(w.Executions(RequirementGenerationService.AdditionalOperationType));
    }

    [Fact]
    public async Task Before_extraction_there_is_no_gap_analysis_and_nothing_can_be_generated_or_declined()
    {
        var w = World.With(DashboardSrs);

        var status = await w.StatusAsync();
        Assert.Equal(GapAnalysisStatus.NotRun, status.GapAnalysis.State);
        Assert.Equal(AdditionalGenerationStatus.NotAvailable, status.AdditionalGeneration.State);
        await Assert.ThrowsAsync<ConflictException>(() => w.Service(new ScriptedAiChatClient()).GenerateAdditionalAsync(w.Source.Id));
        await Assert.ThrowsAsync<ConflictException>(() => w.DeclineAsync());
        Assert.Empty(InMemoryAiReapDb.Rows(w.Db.AIExecutions));
    }

    // ---- 2. "No" -------------------------------------------------------------------------------

    [Fact]
    public async Task Choosing_No_records_the_decision_and_generates_nothing()
    {
        var w = World.With(DashboardSrs);
        await w.ExtractAsync(DashboardExtraction());
        var before = w.ExtractedSnapshot();

        await w.DeclineAsync(); // the scripted client has no response: any AI call would throw

        Assert.Empty(w.Of(ArtifactType.SuggestedRequirement));
        Assert.Equal(before, w.ExtractedSnapshot());
        var decision = Assert.Single(w.Executions(RequirementGenerationService.AdditionalDecisionOperationType));
        Assert.Equal((false, "user-decision", (Guid?)null), (decision.Accepted, decision.Model, decision.ProducedArtifactId));
        Assert.Contains("\"decline\"", decision.OutputJson);
        Assert.Equal(AdditionalGenerationStatus.Declined, (await w.StatusAsync()).AdditionalGeneration.State);
    }

    // ---- 3. "Yes" ------------------------------------------------------------------------------

    [Fact]
    public async Task Choosing_Yes_generates_FR_NFR_and_AC_suggestions_kept_apart_with_no_source_ID_of_their_own()
    {
        var w = World.With(DashboardSrs);
        await w.ExtractAsync(DashboardExtraction());
        var before = w.ExtractedSnapshot();

        var (result, ai) = await w.GenerateAdditionalAsync(ThreeSuggestions());

        // One call, with the additional prompt: everything extracted is listed so it is not suggested again.
        var (system, user) = Assert.Single(ai.Prompts);
        Assert.Equal(RequirementGenerationService.AdditionalSystemPrompt, system);
        Assert.Contains("Already extracted functional requirements (2) - never suggest these again:", user);
        Assert.Contains("(FR-PDE-02) Export grid as PDF", user);
        Assert.Contains("(NFR-SEC-01) Hide internal identifiers", user);
        Assert.Contains("- missing_acceptance: No acceptance criteria are stated for the functional requirements (FR-PDE-01, FR-PDE-02)", user);
        Assert.Contains(Fr1, user); // the whole document

        var suggestions = w.Of(ArtifactType.SuggestedRequirement);
        Assert.Equal(3, result.SuggestedRequirements.Count);
        Assert.Equal(
            [SuggestedRequirementPayload.Functional, SuggestedRequirementPayload.NonFunctional, SuggestedRequirementPayload.AcceptanceCriterion],
            suggestions.Select(s => Sug(s).RequirementType));
        Assert.All(suggestions, s => Assert.Equal((ArtifactStatus.AiGenerated, ArtifactOrigin.Ai), (s.Status, s.Origin)));
        Assert.All(suggestions, s => Assert.StartsWith("SUG-", s.Code));
        Assert.All(suggestions, s => Assert.False(string.IsNullOrWhiteSpace(Sug(s).Reason)));
        // Never an invented source ID: no OriginalId at all, and only IDs the SRS writes are kept as related.
        Assert.All(suggestions, s => Assert.DoesNotContain("OriginalId", s.DataJson, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["FR-PDE-02"], Sug(suggestions[2]).RelatedSourceIds);

        // Extracted and generated stay apart: the extracted records are untouched and still counted alone.
        Assert.Equal(before, w.ExtractedSnapshot());
        var status = await w.StatusAsync();
        Assert.Equal(new ExtractionKindCounts(2, 1, 0), status.Extracted);
        Assert.Equal(AdditionalGenerationStatus.Completed, status.AdditionalGeneration.State);
        Assert.Equal(new ExtractionKindCounts(1, 1, 1), status.AdditionalGeneration.Generated);
        Assert.Equal(3, w.Executions(RequirementGenerationService.AdditionalOperationType).Count); // one audit row per suggestion
        Assert.True(Assert.Single(w.Executions(RequirementGenerationService.AdditionalDecisionOperationType)).Accepted);
    }

    [Fact]
    public async Task Generating_again_never_duplicates_a_suggestion_and_a_restated_requirement_is_kept_apart_as_covered()
    {
        var w = World.With(DashboardSrs);
        await w.ExtractAsync(DashboardExtraction());
        await w.GenerateAdditionalAsync(ThreeSuggestions());

        var (again, _) = await w.GenerateAdditionalAsync(Additional(
            Suggestion("Functional", "Filter the dashboard grid by clinic", "Same as before.", "missing_capability"),
            Suggestion("Functional", "Export the dashboard grid to PDF", "Users need a PDF.", "missing_capability",
                description: "An authorized user can export the dashboard grid as a PDF file.")));

        Assert.Equal(1, again.SkippedSuggestions); // the repeat of an earlier suggestion
        Assert.Single(again.SuggestedRequirements, s => s.Title == "Export the dashboard grid to PDF");
        var covered = Sug(w.Of(ArtifactType.SuggestedRequirement).Single(a => a.Title == "Export the dashboard grid to PDF"));
        Assert.Equal("FR-PDE-02", Assert.Single(covered.CoveredBy).SourceId); // restates an extracted FR: not a new requirement
        Assert.Equal(1, again.CoveredSuggestions);
        Assert.Equal(4, w.Of(ArtifactType.SuggestedRequirement).Count);
        Assert.Equal(2, w.Of(ArtifactType.FunctionalRequirement).Count);
    }

    // ---- 4. failure and retry ------------------------------------------------------------------

    [Fact]
    public async Task A_failed_generation_is_shown_as_failed_and_a_retry_does_not_repeat_extraction()
    {
        var w = World.With(DashboardSrs);
        await w.ExtractAsync(DashboardExtraction());
        var before = w.ExtractedSnapshot();
        var extractionRows = w.Executions("RequirementGeneration").Count; // one audit row per extracted requirement

        await Assert.ThrowsAnyAsync<Exception>(() => w.Service(new FailingAiChatClient()).GenerateAdditionalAsync(w.Source.Id));

        Assert.Empty(w.Of(ArtifactType.SuggestedRequirement));
        Assert.False(RequirementGenerationService.IsGeneratingAdditional(w.Source.Id));
        Assert.Equal(AdditionalGenerationStatus.Failed, (await w.StatusAsync()).AdditionalGeneration.State);

        var (retry, ai) = await w.GenerateAdditionalAsync(ThreeSuggestions());

        Assert.Equal(RequirementGenerationService.AdditionalSystemPrompt, Assert.Single(ai.Prompts).System); // no extraction call
        Assert.Equal(3, retry.SuggestedRequirements.Count);
        Assert.Equal(extractionRows, w.Executions("RequirementGeneration").Count); // still only the original extraction
        Assert.Equal(before, w.ExtractedSnapshot());
        Assert.Equal(AdditionalGenerationStatus.Completed, (await w.StatusAsync()).AdditionalGeneration.State);
    }

    // ---- 5. nothing missing --------------------------------------------------------------------

    [Fact]
    public async Task A_project_with_no_missing_requirements_says_none_are_needed()
    {
        var w = World.With(CompleteSrs);
        await w.ExtractAsync(new JsonObject
        {
            ["functionalRequirements"] = new JsonArray(FrItem("Convert batch files", "FR-01", "The system shall convert each nightly batch file to the archive format.")),
            ["nonFunctionalRequirements"] = new JsonArray(),
            ["statedAcceptanceCriteria"] = new JsonArray(new JsonObject
            {
                ["title"] = "Converted file opens", ["originalId"] = "AC-01",
                ["originalText"] = "A converted batch file opens in the archive tool without errors.",
                ["covers"] = "FR-01", ["coversSourceIds"] = Strings("FR-01"),
                ["evidence"] = new JsonArray(Quote("A converted batch file opens in the archive tool without errors.", "AC-01"))
            })
        }.ToJsonString());

        var status = await w.StatusAsync();
        Assert.Equal(new ExtractionKindCounts(1, 0, 1), status.Extracted);
        Assert.Equal(GapAnalysisStatus.Completed, status.GapAnalysis.State);
        Assert.Empty(status.GapAnalysis.Gaps);
        Assert.Equal(AdditionalGenerationStatus.NoneNeeded, status.AdditionalGeneration.State);
        Assert.Empty(w.Of(ArtifactType.SuggestedRequirement));
    }

    // ---- 6. sources extracted before this workflow ---------------------------------------------

    [Fact]
    public async Task Suggestions_saved_by_an_earlier_combined_run_count_as_generated_and_the_person_is_not_asked_again()
    {
        var w = World.With(DashboardSrs);
        await w.ExtractAsync(DashboardExtraction());
        w.Db.Artifacts.Add(new Artifact
        {
            Id = Guid.NewGuid(), ProjectId = w.Source.ProjectId, RequirementSourceId = w.Source.Id, ArtifactType = ArtifactType.SuggestedRequirement,
            Code = "SUG-001", Title = "Audit exports", Status = ArtifactStatus.AiGenerated, Origin = ArtifactOrigin.Ai, CurrentVersion = 1, CreatedByUserId = "x",
            DataJson = JsonSerializer.Serialize(new SuggestedRequirementPayload { RequirementType = SuggestedRequirementPayload.Functional, Reason = "v6", GapType = "missing_capability" })
        });

        var status = await w.StatusAsync();

        Assert.Equal(AdditionalGenerationStatus.Completed, status.AdditionalGeneration.State);
        Assert.Equal(new ExtractionKindCounts(1, 0, 0), status.AdditionalGeneration.Generated);
    }

    [Fact]
    public async Task Nurse_Route_extracted_data_stays_intact_through_gap_analysis_and_generation()
    {
        static string Fixture(string name) =>
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "NurseRoute", name)).Replace("\r\n", "\n");
        var response = Fixture("nurse-route.v6-response.json");
        var w = World.With(Fixture("nurse-route.srs.txt"));
        await w.ExtractAsync(response); // the stored live v6 response: its suggestions are ignored by extraction
        var before = w.ExtractedSnapshot();
        Assert.Equal(70, before.Count);
        Assert.Empty(w.Of(ArtifactType.SuggestedRequirement));

        var status = await w.StatusAsync();
        Assert.Equal(new ExtractionKindCounts(43, 14, 13), status.Extracted);
        Assert.Empty(status.MissingIds);
        Assert.Equal(AdditionalGenerationStatus.AwaitingDecision, status.AdditionalGeneration.State);
        // The 13 stated criteria cover some FRs; the rest are offered as missing acceptance criteria.
        var acGap = Assert.Single(status.GapAnalysis.Gaps, g => g.Kind == RequirementGapAnalysis.MissingAcceptance);
        Assert.InRange(acGap.RelatedIds.Count, 1, 42);
        Assert.DoesNotContain("GUI-SH-01", acGap.RelatedIds); // AC-01 covers GUI-SH-01–03
        // GUI-NF-12 (source category "Accessibility") covers accessibility.
        Assert.DoesNotContain(status.GapAnalysis.Gaps, g => g.Title == "No accessibility requirement");

        var suggestions = new JsonObject { ["suggestedRequirements"] = JsonNode.Parse(response)!["suggestedRequirements"]!.DeepClone() }.ToJsonString();
        await w.GenerateAdditionalAsync(suggestions);
        await w.GenerateAdditionalAsync(suggestions); // a second "yes" adds nothing

        Assert.Equal(before, w.ExtractedSnapshot());
        Assert.Equal(4, w.Of(ArtifactType.SuggestedRequirement).Count);
        Assert.Equal(new ExtractionKindCounts(43, 14, 13), (await w.StatusAsync()).Extracted);
    }

    // ---- 7. the gap analysis itself ------------------------------------------------------------

    [Fact]
    public void Gap_analysis_finds_uncovered_requirements_missing_quality_areas_and_unlinked_objectives()
    {
        var gaps = RequirementGapAnalysis.Analyze(
            "Users sign in, see the dashboard screen and save their notes.",
            [new("FR-001", ["FR-1"]), new("FR-002", ["FR-2"]), new("FR-003", [])],
            [new("Security", null, "Passwords are hashed"), new("Usability", "Accessibility", "Meets WCAG 2.1 AA")],
            ["FR-1"],
            [new("BO-001", "Fewer missed visits", Linked: true), new("BO-002", "Lower travel cost", Linked: false)]);

        var ac = Assert.Single(gaps, g => g.Kind == RequirementGapAnalysis.MissingAcceptance);
        Assert.Equal(["FR-2", "FR-003"], ac.RelatedIds); // one without an ID is named by its code
        var areas = gaps.Where(g => g.Kind == RequirementGapAnalysis.NfrGap).Select(g => g.Title).ToList();
        Assert.Equal(["No performance requirement", "No reliability / availability requirement"], areas.Where(a => a.Contains("performance") || a.Contains("reliability")));
        Assert.DoesNotContain("No security requirement", areas);
        Assert.DoesNotContain("No usability requirement", areas);
        Assert.DoesNotContain("No accessibility requirement", areas);
        Assert.Equal(["BO-002"], Assert.Single(gaps, g => g.Kind == RequirementGapAnalysis.ObjectiveUncovered).RelatedIds);
    }

    [Fact]
    public void Quality_areas_the_document_gives_no_reason_to_expect_are_not_reported()
    {
        var gaps = RequirementGapAnalysis.Analyze(
            "The converter turns each nightly batch file into the archive format.",
            [new("FR-001", ["FR-1"])], [], ["FR-1"], []);

        Assert.Empty(gaps);
    }
}
