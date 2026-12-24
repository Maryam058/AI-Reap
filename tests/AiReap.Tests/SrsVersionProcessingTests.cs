using System.Text.Json;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Common;
using AiReap.Application.Files;
using AiReap.Application.RequirementSources;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using AiReap.Tests.SrsEval;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AiReap.Tests;

// SRS version processing (ADR-004, phase 2), offline: the REAL extraction (RequirementGenerationService, scripted AI
// responses), staging and comparison over InMemoryAiReapDb. No AI provider, no SQL Server.
//
// FIXTURE, not the real extended SRS: version 1 is the real stored Nurse Route SRS text and its recorded extraction
// response; "V2" is Fixtures/NurseRoute/nurse-route.v2-fixture.* made from them by make-v2-fixture.mjs with a known set
// of edits. The expected classification below is that known answer. Results on the real extended SRS are not measured
// here (it was not available).
//
// The database-enforced parts (unique staging keys, the token on a real connection, cascades) are SrsVersionSqlTests.
[Trait("Category", "SrsVersions")]
public class SrsVersionProcessingTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "NurseRoute", name)).Replace("\r\n", "\n");

    private static readonly string V1Text = Fixture("nurse-route.srs.txt");
    private static readonly string V1Response = Fixture("nurse-route.v6-response.json");
    private static readonly string V2Text = Fixture("nurse-route.v2-fixture.srs.txt");
    private static readonly string V2Response = Fixture("nurse-route.v2-fixture.response.json");

    private static readonly Guid ProjectId = Guid.NewGuid();

    private sealed class User(string id, params string[] roles) : ICurrentUser
    {
        public string UserId => id;
        public bool IsInRole(string role) => roles.Contains(role);
    }

    private sealed class MemberOf(params Guid[] projects) : IProjectAccessService
    {
        public Task<bool> IsMemberAsync(Guid projectId, CancellationToken cancellationToken = default) => Task.FromResult(projects.Contains(projectId));

        public Task EnsureMemberAsync(Guid projectId, CancellationToken cancellationToken = default) =>
            projects.Contains(projectId) ? Task.CompletedTask : throw new ProjectAccessDeniedException(projectId);
    }

    private sealed class NoStore : IOriginalDocumentStore
    {
        public Task SaveAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListKeysWrittenBeforeAsync(DateTime cutoffUtc, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task<bool> IsOwnedByAsync(string owner, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private readonly InMemoryAiReapDb _db = new();
    private readonly RequirementSource _v1;
    private RequirementSource _v2 = null!;
    private readonly ICurrentUser _ba = new User("ba-1", Roles.BusinessAnalyst);

    public SrsVersionProcessingTests()
    {
        _db.Projects.Add(new Project { Id = ProjectId, Name = "Nurse Visit Scheduler & Route Planner", CreatedByUserId = "ba-1" });
        _v1 = new RequirementSource
        {
            Id = Guid.NewGuid(), ProjectId = ProjectId, SourceType = RequirementSourceType.FileUpload, RawText = V1Text,
            OriginalFileName = "SRS  Nurse Visit Scheduler & Route Planner.pdf", CreatedByUserId = "ba-1", CreatedAt = DateTime.UtcNow.AddDays(-8)
        };
        _db.RequirementSources.Add(_v1);
    }

    private RequirementGenerationService Generator(ScriptedAiChatClient ai) =>
        new(ai, _db, new OfflineCurrentUser(), new MemberOf(ProjectId), new NoDocumentsRetriever(), new BatchModeOff(),
            NullLogger<RequirementGenerationService>.Instance);

    // Version 1 extracted the ordinary way: the project's existing requirements (43 FR, 14 NFR, 13 AC by ID).
    private async Task ExtractV1Async() => await Generator(new ScriptedAiChatClient(V1Response)).GenerateAsync(_v1.Id);

    private async Task UploadV2Async(string text = "")
    {
        await new SrsVersionService(_db, _ba, new MemberOf(ProjectId), new NoStore(), new OriginalDocumentOptions { Enabled = false })
            .UploadVersionAsync(_v1.Id, "SRS Nurse Route V2 (fixture).txt", text.Length > 0 ? text : V2Text, original: null);
        _v2 = InMemoryAiReapDb.Rows(_db.RequirementSources).Single(s => s.VersionNumber == 2);
    }

    private SrsVersionProcessingService Processing(ScriptedAiChatClient ai, ICurrentUser? user = null, Func<DateTime>? now = null, params Guid[] memberOf) =>
        new(_db, user ?? _ba, new MemberOf(memberOf.Length == 0 ? [ProjectId] : memberOf), Generator(ai), NullLogger<SrsVersionProcessingService>.Instance, now);

    private List<Artifact> Artifacts => InMemoryAiReapDb.Rows(_db.Artifacts);
    private List<SrsStagedRequirement> Staged => InMemoryAiReapDb.Rows(_db.SrsStagedRequirements);
    private List<SrsRequirementChange> Changes => InMemoryAiReapDb.Rows(_db.SrsRequirementChanges);

    private string ArtifactSnapshot() => string.Join("\n", Artifacts.OrderBy(a => a.Id).Select(a =>
        $"{a.Id}|{a.ArtifactType}|{a.Code}|{a.Status}|{a.CurrentVersion}|{a.ApprovedVersion}|{a.RequirementSourceId}|{a.Title}|{a.DataJson}"))
        + $"\nversions:{InMemoryAiReapDb.Rows(_db.ArtifactVersions).Count}|links:{InMemoryAiReapDb.Rows(_db.ArtifactRelationships).Count}" +
        $"|reviews:{InMemoryAiReapDb.Rows(_db.ArtifactReviews).Count}|fingerprints:{InMemoryAiReapDb.Rows(_db.ArtifactFingerprints).Count}";

    private static SrsChangeResponse ById(SrsComparisonResponse r, string id) =>
        Assert.Single(r.Changes, c => string.Equals(c.LatestOriginalId ?? c.PreviousOriginalId, id, StringComparison.OrdinalIgnoreCase));

    // ---- accuracy on the fixture ------------------------------------------------------------------

    [Fact]
    public async Task Fixture_v2_is_extracted_in_full_and_every_requirement_is_classified_as_the_known_answer()
    {
        await ExtractV1Async();
        Assert.Equal((43, 14, 13), (Artifacts.Count(a => a.ArtifactType == ArtifactType.FunctionalRequirement),
            Artifacts.Count(a => a.ArtifactType == ArtifactType.NonFunctionalRequirement),
            Artifacts.Count(a => a.ArtifactType == ArtifactType.RequirementAcceptanceCriterion)));
        await UploadV2Async();
        var before = ArtifactSnapshot();

        var result = await Processing(new ScriptedAiChatClient(V2Response)).ProcessAsync(_v2.Id);

        // The whole document, not only its new parts: every FR / NFR / AC the V2 text states is staged, once.
        Assert.Equal((44, 15, 14), (result.Extraction.Functional, result.Extraction.NonFunctional, result.Extraction.AcceptanceCriteria));
        Assert.Empty(result.Extraction.MissingIds);
        Assert.Equal(73, result.Extraction.StatedIdsInDocument);
        Assert.Equal(1, result.Extraction.Repeated); // GUI-SH-01 listed twice by the model
        Assert.Equal(4, result.Extraction.IgnoredSuggestions); // suggestions in the response are never staged
        Assert.Equal(73, Staged.Count);
        Assert.Equal(Staged.Count, Staged.Select(s => s.StagingKey).Distinct().Count());

        // The known answer.
        Assert.Equal(new SrsComparisonSummary(New: 4, Modified: 3, Unchanged: 65, Removed: 1, Uncertain: 1, IdChanged: 1, Reworded: 1), result.Summary);
        Assert.Equal((RequirementChangeKind.Unchanged, true, "id"), (ById(result, "GUI-SH-02").Kind, ById(result, "GUI-SH-02").Reworded, ById(result, "GUI-SH-02").MatchBasis));
        foreach (var id in new[] { "GUI-PG-01", "GUI-NF-03", "AC-05" })
        {
            Assert.Equal(RequirementChangeKind.Modified, ById(result, id).Kind);
        }
        Assert.Contains("numbers 15 → 25", ById(result, "GUI-PG-01").Explanation);
        Assert.Contains("added \"alerts\"", ById(result, "AC-05").Explanation);

        var renumbered = ById(result, "GUI-MP-11");
        Assert.Equal((RequirementChangeKind.Unchanged, true, "GUI-MP-03"), (renumbered.Kind, renumbered.IdChanged, renumbered.PreviousOriginalId));
        Assert.Equal(Artifacts.Single(a => a.DataJson.Contains("\"GUI-MP-03\"") && a.ArtifactType == ArtifactType.FunctionalRequirement).Id, renumbered.ExistingArtifactId);

        var removed = Assert.Single(result.Changes, c => c.Kind == RequirementChangeKind.Removed);
        Assert.Equal("GUI-RP-09", removed.PreviousOriginalId);

        var uncertain = ById(result, "GUI-VS-16");
        Assert.Equal(RequirementChangeKind.Uncertain, uncertain.Kind);
        Assert.Null(uncertain.ExistingArtifactId);
        Assert.Equal("GUI-VS-14", Assert.Single(uncertain.Candidates).OriginalId);
        Assert.DoesNotContain(result.Changes, c => c.Kind == RequirementChangeKind.Removed && c.PreviousOriginalId == "GUI-VS-14");

        Assert.Equal(new[] { "AC-14", "GUI-NF-15", "RO-01", "RO-02" },
            result.Changes.Where(c => c.Kind == RequirementChangeKind.New).Select(c => c.LatestOriginalId!).Order(StringComparer.Ordinal));
        Assert.All(result.Changes.Where(c => c.Kind == RequirementChangeKind.Unchanged && !c.IdChanged && !c.Reworded),
            c => Assert.Equal(("id", 1.0), (c.MatchBasis, c.Confidence)));
        // Phase 3: everything that needs a decision waits for the BA; Unchanged needs none unless its ID changed.
        Assert.All(result.Changes, c => Assert.Equal(
            c.Kind != RequirementChangeKind.Unchanged || c.IdChanged ? ChangeReviewStatus.Pending : ChangeReviewStatus.NotRequired, c.ReviewStatus));

        // Nothing in the project changed: no artifact created, edited, versioned, linked or reviewed; V1 untouched.
        Assert.Equal(before, ArtifactSnapshot());
        Assert.Null(_v1.ProcessingStatus);
        Assert.DoesNotContain(Artifacts, a => a.ArtifactType == ArtifactType.SuggestedRequirement);
        Assert.DoesNotContain(Artifacts, a => a.RequirementSourceId == _v2.Id);

        // Status: Processed, with the extraction summary and an audit row for the AI call.
        Assert.Equal(SrsVersionStatus.Processed, _v2.ProcessingStatus);
        Assert.NotNull(result.ComparedAt);
        Assert.Single(InMemoryAiReapDb.Rows(_db.AIExecutions), e => e.OperationType == "SrsVersionExtraction" && e.InputReference == _v2.Id.ToString());
    }

    [Fact]
    public async Task Staged_items_carry_the_same_verified_source_words_and_evidence_as_an_extracted_artifact()
    {
        await ExtractV1Async();
        await UploadV2Async();

        await Processing(new ScriptedAiChatClient(V2Response)).ProcessAsync(_v2.Id);

        var ro1 = Staged.Single(s => s.OriginalId == "RO-01");
        Assert.Equal(StagedRequirementKind.Functional, ro1.Kind);
        Assert.Equal("The Route Planner shall propose the shortest visiting order for the selected nurse's visits.", ro1.OriginalText);
        Assert.Equal("M", ro1.OriginalPriority);
        Assert.Equal("verified", ro1.EvidenceStatus);
        using var payload = JsonDocument.Parse(ro1.PayloadJson);
        Assert.Equal("srs", payload.RootElement.GetProperty("Provenance").GetString());
        Assert.Equal("RO-01", payload.RootElement.GetProperty("OriginalId").GetString());
        Assert.Equal(JsonValueKind.Object, payload.RootElement.GetProperty("OriginalPassage").ValueKind);

        var ac14 = Staged.Single(s => s.OriginalId == "AC-14");
        Assert.Equal(StagedRequirementKind.AcceptanceCriterion, ac14.Kind);
        using var acPayload = JsonDocument.Parse(ac14.PayloadJson);
        Assert.Equal(new[] { "RO-01", "RO-02" }, acPayload.RootElement.GetProperty("CoversSourceIds").EnumerateArray().Select(e => e.GetString()));

        Assert.Equal(StagedRequirementKind.NonFunctional, Staged.Single(s => s.OriginalId == "GUI-NF-15").Kind);
    }

    // ---- claim, failure, retry ------------------------------------------------------------------

    [Fact]
    public async Task A_processed_version_is_never_processed_again_and_a_retry_adds_nothing()
    {
        await ExtractV1Async();
        await UploadV2Async();
        await Processing(new ScriptedAiChatClient(V2Response)).ProcessAsync(_v2.Id);
        var (staged, changes) = (Staged.Count, Changes.Count);

        var ai = new ScriptedAiChatClient(V2Response);
        var refused = await Assert.ThrowsAsync<ConflictException>(() => Processing(ai).ProcessAsync(_v2.Id));

        Assert.Contains("already been compared", refused.Message);
        Assert.Empty(ai.Prompts);
        Assert.Equal((staged, changes), (Staged.Count, Changes.Count));
    }

    [Fact]
    public async Task A_failed_extraction_saves_nothing_records_failed_and_can_be_retried_once()
    {
        await ExtractV1Async();
        await UploadV2Async();
        var before = ArtifactSnapshot();

        // The AI answers with something unusable (twice: the original call and its one repair attempt).
        await Assert.ThrowsAnyAsync<Exception>(() => Processing(new ScriptedAiChatClient("not json", "still not json")).ProcessAsync(_v2.Id));

        Assert.Equal(SrsVersionStatus.Failed, _v2.ProcessingStatus);
        Assert.StartsWith("The comparison did not finish", _v2.ProcessingError);
        Assert.Empty(Staged);
        Assert.Empty(Changes);
        Assert.Equal(before, ArtifactSnapshot());

        // Retry from Failed: staged exactly once.
        var result = await Processing(new ScriptedAiChatClient(V2Response)).ProcessAsync(_v2.Id);
        Assert.Equal(SrsVersionStatus.Processed, _v2.ProcessingStatus);
        Assert.Null(_v2.ProcessingError);
        Assert.Equal(73, Staged.Count);
        Assert.Equal(74, Changes.Count);
        Assert.Equal(74, result.Changes.Count);
    }

    [Fact]
    public async Task A_lost_claim_is_answered_409_without_any_ai_call_or_retry()
    {
        await ExtractV1Async();
        await UploadV2Async();
        var saves = _db.SaveCount;
        _db.FailNextSave = new DbUpdateConcurrencyException("withdrawn or claimed at the same moment");
        var ai = new ScriptedAiChatClient(V2Response, V2Response);

        var refused = await Assert.ThrowsAsync<ConflictException>(() => Processing(ai).ProcessAsync(_v2.Id));

        Assert.Contains("at the same moment", refused.Message);
        Assert.Empty(ai.Prompts);
        Assert.Equal(1, _db.FailedSaveCount); // the claim was tried once, never again
        Assert.Equal(saves, _db.SaveCount);    // and nothing else was saved
        Assert.Empty(Staged);
    }

    [Theory]
    [InlineData(SrsVersionStatus.Processing, "already being compared")]
    [InlineData(SrsVersionStatus.Withdrawn, "withdrawn")]
    public async Task A_version_being_processed_or_withdrawn_cannot_be_claimed(SrsVersionStatus status, string message)
    {
        await ExtractV1Async();
        await UploadV2Async();
        _v2.ProcessingStatus = status;
        _v2.ProcessingStatusChangedAt = DateTime.UtcNow;
        var ai = new ScriptedAiChatClient(V2Response);

        var refused = await Assert.ThrowsAsync<ConflictException>(() => Processing(ai).ProcessAsync(_v2.Id));

        Assert.Contains(message, refused.Message);
        Assert.Empty(ai.Prompts);
        Assert.Equal(status, _v2.ProcessingStatus);
    }

    [Fact]
    public async Task An_abandoned_claim_is_recovered_after_the_lease()
    {
        await ExtractV1Async();
        await UploadV2Async();
        _v2.ProcessingStatus = SrsVersionStatus.Processing;
        _v2.ProcessingStatusChangedAt = DateTime.UtcNow - SrsVersionProcessingService.ProcessingLease - TimeSpan.FromMinutes(1);

        await Processing(new ScriptedAiChatClient(V2Response)).ProcessAsync(_v2.Id);

        Assert.Equal(SrsVersionStatus.Processed, _v2.ProcessingStatus);
    }

    [Fact]
    public async Task Withdrawal_while_processing_is_refused_so_both_cannot_succeed()
    {
        await ExtractV1Async();
        await UploadV2Async();
        _v2.ProcessingStatus = SrsVersionStatus.Processing; // claimed by processing
        _v2.ProcessingStatusChangedAt = DateTime.UtcNow;

        var refused = await Assert.ThrowsAsync<ConflictException>(() =>
            new SrsVersionService(_db, _ba, new MemberOf(ProjectId), new NoStore(), new OriginalDocumentOptions()).WithdrawAsync(_v2.Id, "x"));

        Assert.Contains("being processed", refused.Message);
        Assert.Equal(SrsVersionStatus.Processing, _v2.ProcessingStatus);
    }

    // ---- refusals and access -----------------------------------------------------------------

    [Fact]
    public async Task Version_1_is_never_compared()
    {
        await ExtractV1Async();
        var refused = await Assert.ThrowsAsync<ConflictException>(() => Processing(new ScriptedAiChatClient()).ProcessAsync(_v1.Id));
        Assert.Contains("baseline", refused.Message);
    }

    [Fact]
    public async Task Access_follows_the_raw_source_rules()
    {
        await ExtractV1Async();
        await UploadV2Async();

        await Assert.ThrowsAsync<KeyNotFoundException>(() => Processing(new ScriptedAiChatClient(), memberOf: Guid.NewGuid()).ProcessAsync(_v2.Id));
        Assert.Null(await Processing(new ScriptedAiChatClient(), memberOf: Guid.NewGuid()).GetComparisonAsync(_v2.Id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Processing(new ScriptedAiChatClient(), new User("dev-1", Roles.Developer)).GetComparisonAsync(_v2.Id));
        Assert.Equal(SrsVersionStatus.Uploaded, _v2.ProcessingStatus);
    }

    [Fact]
    public async Task Before_processing_the_comparison_is_empty_and_says_so()
    {
        await ExtractV1Async();
        await UploadV2Async();

        var comparison = (await Processing(new ScriptedAiChatClient()).GetComparisonAsync(_v2.Id))!;

        Assert.Equal(SrsVersionStatus.Uploaded, comparison.Status);
        Assert.Empty(comparison.Changes);
        Assert.Null(comparison.ComparedAt);
        Assert.Empty(comparison.Extraction.MissingIds);
    }

    [Fact]
    public async Task Ids_the_document_states_but_extraction_missed_are_reported_not_silently_dropped()
    {
        await ExtractV1Async();
        await UploadV2Async();
        // The model leaves out RO-02 (as a model might): the comparison names it.
        var response = JsonSerializer.Deserialize<System.Text.Json.Nodes.JsonObject>(V2Response)!;
        var frs = response["functionalRequirements"]!.AsArray();
        frs.Remove(frs.Single(f => f!["originalId"]!.GetValue<string>() == "RO-02"));

        var result = await Processing(new ScriptedAiChatClient(response.ToJsonString())).ProcessAsync(_v2.Id);

        Assert.Equal(new[] { "RO-02" }, result.Extraction.MissingIds);
    }
}
