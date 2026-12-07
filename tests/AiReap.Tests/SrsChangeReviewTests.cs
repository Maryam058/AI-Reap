using System.Text.Json.Nodes;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts;
using AiReap.Application.Common;
using AiReap.Application.Files;
using AiReap.Application.RequirementSources;
using AiReap.Application.Traceability;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using AiReap.Tests.SrsEval;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AiReap.Tests;

// SRS version review (ADR-004 phase 3), offline: every decision type on the REAL comparison of the fixture V2 (the real
// extraction with scripted AI responses, staging and comparison over InMemoryAiReapDb), then the normal approval workflow
// (ArtifactService) on what the decisions produced. No AI provider, no SQL Server.
//
// FIXTURE, not the real extended SRS (see SrsVersionProcessingTests): New RO-01, RO-02, GUI-NF-15, AC-14; Modified
// GUI-PG-01 (FR), GUI-NF-03 (NFR), AC-05 (AC); Removed GUI-RP-09; Uncertain GUI-VS-16 (candidate GUI-VS-14); ID change
// GUI-MP-03 -> GUI-MP-11; GUI-SH-02 reworded.
//
// Race and uniqueness behaviour on a real database (two decisions at once, a repeated request id, a decision against an
// edit) is in SrsVersionSqlTests; InMemoryAiReapDb has no transactions or tokens.
[Trait("Category", "SrsVersions")]
public class SrsChangeReviewTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "NurseRoute", name)).Replace("\r\n", "\n");

    private static readonly string V1Response = Fixture("nurse-route.v6-response.json");
    private static readonly string V2Text = Fixture("nurse-route.v2-fixture.srs.txt");
    private static readonly string V2Response = Fixture("nurse-route.v2-fixture.response.json");

    private static readonly Guid ProjectId = Guid.NewGuid();
    private const string Extractor = "phase0-offline-user"; // OfflineCurrentUser: the author of every V1 requirement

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
    private readonly ICurrentUser _ba2 = new User("ba-2", Roles.BusinessAnalyst);
    private readonly ICurrentUser _reviewer = new User("rev-1", Roles.Reviewer);

    public SrsChangeReviewTests()
    {
        _db.Projects.Add(new Project { Id = ProjectId, Name = "Nurse Visit Scheduler & Route Planner", CreatedByUserId = "ba-1" });
        _v1 = new RequirementSource
        {
            Id = Guid.NewGuid(), ProjectId = ProjectId, SourceType = RequirementSourceType.FileUpload, RawText = Fixture("nurse-route.srs.txt"),
            OriginalFileName = "SRS  Nurse Visit Scheduler & Route Planner.pdf", CreatedByUserId = "ba-1", CreatedAt = DateTime.UtcNow.AddDays(-8)
        };
        _db.RequirementSources.Add(_v1);
    }

    private RequirementGenerationService Generator(string response) =>
        new(new ScriptedAiChatClient(response), _db, new OfflineCurrentUser(), new MemberOf(ProjectId), new NoDocumentsRetriever(), new BatchModeOff(),
            NullLogger<RequirementGenerationService>.Instance);

    private SrsVersionProcessingService Processing(ICurrentUser? user = null) =>
        new(_db, user ?? _ba, new MemberOf(ProjectId), Generator(V2Response), NullLogger<SrsVersionProcessingService>.Instance);

    private SrsVersionService Versions(ICurrentUser? user = null) =>
        new(_db, user ?? _ba, new MemberOf(ProjectId), new NoStore(), new OriginalDocumentOptions { Enabled = false });

    private SrsChangeReviewService Review(ICurrentUser user, params Guid[] memberOf)
    {
        var access = new MemberOf(memberOf.Length == 0 ? [ProjectId] : memberOf);
        return new(_db, user, access, new ImpactAnalysisService(_db, access, user), new SrsVersionProcessingService(_db, user, access, Generator(V2Response)));
    }

    private ArtifactService Artifacts(ICurrentUser user)
    {
        var access = new MemberOf(ProjectId);
        return new ArtifactService(_db, user, access, new ImpactAnalysisService(_db, access, user));
    }

    // V1 extracted as usual, the fixture V2 uploaded and compared: the state every test starts from.
    private async Task<SrsComparisonResponse> ComparedAsync()
    {
        await Generator(V1Response).GenerateAsync(_v1.Id);
        await Versions().UploadVersionAsync(_v1.Id, "SRS Nurse Route V2 (fixture).txt", V2Text, original: null);
        _v2 = InMemoryAiReapDb.Rows(_db.RequirementSources).Single(s => s.VersionNumber == 2);
        return await Processing().ProcessAsync(_v2.Id);
    }

    private List<Artifact> AllArtifacts => InMemoryAiReapDb.Rows(_db.Artifacts);
    private List<SrsChangeDecision> Decisions => InMemoryAiReapDb.Rows(_db.SrsChangeDecisions);
    private List<SrsRequirementChange> Changes => InMemoryAiReapDb.Rows(_db.SrsRequirementChanges);
    private List<ArtifactVersion> ArtifactVersions => InMemoryAiReapDb.Rows(_db.ArtifactVersions);

    private static SrsChangeResponse ById(SrsComparisonResponse r, string id) =>
        Assert.Single(r.Changes, c => string.Equals(c.LatestOriginalId ?? c.PreviousOriginalId, id, StringComparison.OrdinalIgnoreCase));

    private Artifact ArtifactWithId(string originalId) =>
        AllArtifacts.Single(a => SrsChangeReviewRules.OriginalOf(a.DataJson).OriginalId == originalId);

    private static SrsChangeDecisionRequest Decide(SrsChangeDecisionKind kind, string? comment = null,
        SrsChangeResolution resolution = SrsChangeResolution.Default, Guid? candidate = null, Guid? requestId = null) =>
        new(kind, comment, requestId ?? Guid.NewGuid(), resolution, candidate);

    private Task<SrsChangeDecisionResult?> DecideAsync(ICurrentUser user, SrsChangeResponse change, SrsChangeDecisionRequest request) =>
        Review(user).DecideAsync(_v2.Id, change.Id, request);

    private void Approve(Artifact artifact)
    {
        artifact.Status = ArtifactStatus.Approved;
        artifact.ApprovedVersion = artifact.CurrentVersion;
    }

    private string Snapshot(params Guid[] except) => string.Join("\n", AllArtifacts.Where(a => !except.Contains(a.Id)).OrderBy(a => a.Id).Select(a =>
        $"{a.Id}|{a.Code}|{a.Status}|{a.CurrentVersion}|{a.ApprovedVersion}|{a.Title}|{a.DataJson}"));

    // ---- what needs a decision ---------------------------------------------------------------------

    [Fact]
    public async Task Only_new_modified_removed_uncertain_and_id_changed_items_need_a_decision_and_comparing_never_moves_the_baseline()
    {
        var comparison = await ComparedAsync();

        var needing = comparison.Changes.Where(c => c.DecisionRequired).Select(c => c.LatestOriginalId ?? c.PreviousOriginalId).Order().ToList();
        Assert.Equal(new[] { "AC-05", "AC-14", "GUI-MP-11", "GUI-NF-03", "GUI-NF-15", "GUI-PG-01", "GUI-RP-09", "GUI-VS-16", "RO-01", "RO-02" }, needing);
        Assert.All(comparison.Changes.Where(c => !c.DecisionRequired), c =>
        {
            Assert.Equal((RequirementChangeKind.Unchanged, ChangeReviewStatus.NotRequired, "notRequired"), (c.Kind, c.ReviewStatus, c.Outcome));
            Assert.Empty(c.AllowedDecisions);
        });
        Assert.False(ById(comparison, "GUI-SH-02").DecisionRequired); // reworded, kept Unchanged: shown, not asked
        Assert.Equal(new[] { SrsChangeDecisionKind.Accept, SrsChangeDecisionKind.Reject, SrsChangeDecisionKind.RequestModification },
            ById(comparison, "RO-01").AllowedDecisions);
        Assert.Equal((10, 0, 10, 0, false), (comparison.Review.Required, comparison.Review.Decided, comparison.Review.Open, comparison.Review.AwaitingApproval, comparison.Review.Complete));

        var versions = (await Versions().GetVersionsAsync(_v1.Id))!;
        Assert.Equal((2, 1), (versions.LatestComparedVersionNumber, versions.ActiveBaselineVersionNumber));
        Assert.Empty(Decisions);
    }

    // ---- New ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Accepting_a_new_requirement_creates_one_draft_by_the_BA_under_the_document_with_the_versions_evidence_and_changes_nothing_else()
    {
        var comparison = await ComparedAsync();
        var before = Snapshot();
        var change = ById(comparison, "RO-01");
        var requestId = Guid.NewGuid();

        var result = (await DecideAsync(_ba, change, Decide(SrsChangeDecisionKind.Accept, "Confirmed with the product owner.", requestId: requestId)))!;

        var created = Assert.Single(AllArtifacts, a => a.Id == result.Decision.ResultArtifactId);
        Assert.Equal((ArtifactType.FunctionalRequirement, ArtifactStatus.Draft, "ba-1", _v1.Id, 1), (created.ArtifactType, created.Status, created.CreatedByUserId, created.RequirementSourceId, created.CurrentVersion));
        Assert.Null(created.ApprovedVersion);
        var data = JsonNode.Parse(created.DataJson)!.AsObject();
        Assert.Equal("RO-01", SrsChangeReviewRules.Lookup(data, "OriginalId")!.GetValue<string>());
        Assert.Equal(_v2.Id.ToString(), SrsChangeReviewRules.Lookup(data, "OriginalPassage")!["SourceId"]!.GetValue<string>()); // evidence points at V2
        Assert.Equal(2, SrsChangeReviewRules.Lookup(data, "SrsVersionChange")!["VersionNumber"]!.GetValue<int>());
        Assert.Contains("Added from SRS version 2 (RO-01)", Assert.Single(ArtifactVersions, v => v.ArtifactId == created.Id).Reason);

        // The audit row: who, acting role, when, comment, which version and change, what it produced.
        var decision = Assert.Single(Decisions);
        Assert.Equal((change.Id, _v2.Id, 2, SrsChangeDecisionKind.Accept, "ba-1", Roles.BusinessAnalyst, "Confirmed with the product owner.", requestId),
            (decision.ChangeId, decision.VersionSourceId, decision.VersionNumber, decision.Decision, decision.ReviewerUserId, decision.ReviewerRole, decision.Comment, decision.RequestId!.Value));
        Assert.Equal((ChangeReviewStatus.Pending, ChangeReviewStatus.Accepted, created.Code, 1), (decision.FromStatus, decision.ToStatus, decision.ResultArtifactCode, decision.ResultVersion));
        Assert.True((DateTime.UtcNow - decision.DecidedAt).TotalMinutes < 1);

        var row = ById(result.Comparison, "RO-01");
        Assert.Equal((ChangeReviewStatus.Accepted, "awaitingApproval", created.Code, ArtifactStatus.Draft), (row.ReviewStatus, row.Outcome, row.ResultArtifactCode, row.ResultStatus!.Value));
        Assert.Single(row.Decisions);
        Assert.Equal(before, Snapshot(created.Id)); // nothing else changed
    }

    [Fact]
    public async Task A_new_requirement_follows_the_draft_workflow_and_its_accepting_BA_cannot_approve_it()
    {
        var comparison = await ComparedAsync();
        var result = (await DecideAsync(_ba, ById(comparison, "RO-02"), Decide(SrsChangeDecisionKind.Accept)))!;
        var created = AllArtifacts.Single(a => a.Id == result.Decision.ResultArtifactId);

        await Artifacts(_ba).UpdateStatusAsync(created.Id, new UpdateArtifactStatusRequest(ArtifactStatus.UnderReview, null));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Artifacts(_ba).UpdateStatusAsync(created.Id, new UpdateArtifactStatusRequest(ArtifactStatus.Approved, null, created.CurrentVersion)));
        await Artifacts(_reviewer).UpdateStatusAsync(created.Id, new UpdateArtifactStatusRequest(ArtifactStatus.Approved, null, created.CurrentVersion));

        Assert.Equal(ArtifactStatus.Approved, created.Status);
        Assert.Equal("approved", ById((await Processing().GetComparisonAsync(_v2.Id))!, "RO-02").Outcome);
    }

    [Fact]
    public async Task A_repeated_request_is_answered_with_its_decision_and_a_second_decision_is_refused()
    {
        var comparison = await ComparedAsync();
        var change = ById(comparison, "GUI-NF-15");
        var request = Decide(SrsChangeDecisionKind.Accept);

        var first = (await DecideAsync(_ba, change, request))!;
        var again = (await DecideAsync(_ba, change, request))!;

        Assert.False(first.Replayed);
        Assert.True(again.Replayed);
        Assert.Equal(first.Decision.Id, again.Decision.Id);
        Assert.Single(Decisions);
        Assert.Single(AllArtifacts, a => SrsChangeReviewRules.OriginalOf(a.DataJson).OriginalId == "GUI-NF-15");

        // A different request on the decided change: refused, nothing added.
        var refused = await Assert.ThrowsAsync<ConflictException>(() => DecideAsync(_ba, change, Decide(SrsChangeDecisionKind.Accept)));
        Assert.Contains("already accepted", refused.Message);
        // The same request id for another decision, or by another user: refused.
        await Assert.ThrowsAsync<ConflictException>(() => DecideAsync(_ba, change, request with { Decision = SrsChangeDecisionKind.Reject, Comment = "x" }));
        await Assert.ThrowsAsync<ConflictException>(() => DecideAsync(_ba2, change, request));
        Assert.Single(Decisions);
    }

    [Fact]
    public async Task A_new_requirement_the_project_already_has_is_never_created_twice()
    {
        var comparison = await ComparedAsync();
        // Someone added RO-01 meanwhile (by hand or another route).
        var existing = AllArtifacts.First(a => a.ArtifactType == ArtifactType.FunctionalRequirement);
        var data = JsonNode.Parse(existing.DataJson)!.AsObject();
        data["OriginalId"] = "RO-01";
        existing.DataJson = data.ToJsonString();
        var count = AllArtifacts.Count;

        var refused = await Assert.ThrowsAsync<ConflictException>(() => DecideAsync(_ba, ById(comparison, "RO-01"), Decide(SrsChangeDecisionKind.Accept)));

        Assert.Contains($"{existing.Code} already states RO-01", refused.Message);
        Assert.Equal(count, AllArtifacts.Count);
        Assert.Empty(Decisions);
        Assert.Equal(ChangeReviewStatus.Pending, Changes.Single(c => c.LatestOriginalId == "RO-01").ReviewStatus);
    }

    // ---- Modified (option A) -------------------------------------------------------------------------

    [Fact]
    public async Task Accepting_a_modification_of_an_approved_requirement_creates_a_revision_under_review_and_keeps_the_approved_version()
    {
        var comparison = await ComparedAsync();
        var target = ArtifactWithId("GUI-PG-01");
        Approve(target);
        var approvedVersion = target.CurrentVersion;
        var approvedData = target.DataJson;
        // Something downstream of it, to be flagged (never changed).
        var story = new Artifact { Id = Guid.NewGuid(), ProjectId = ProjectId, ArtifactType = ArtifactType.UserStory, Code = "US-900", Title = "Story", Status = ArtifactStatus.Approved, DataJson = "{}", CreatedByUserId = "ba-2" };
        _db.Artifacts.Add(story);
        _db.ArtifactRelationships.Add(new ArtifactRelationship { Id = Guid.NewGuid(), SourceArtifactId = story.Id, TargetArtifactId = target.Id, RelationshipType = RelationshipType.DerivedFrom });

        var result = (await DecideAsync(_ba, ById(comparison, "GUI-PG-01"), Decide(SrsChangeDecisionKind.Accept)))!;

        Assert.Equal(target.Id, result.Decision.ResultArtifactId);
        Assert.Equal((ArtifactStatus.UnderReview, approvedVersion, approvedVersion + 1), (target.Status, target.ApprovedVersion, target.CurrentVersion));
        Assert.Contains("15", ById(comparison, "GUI-PG-01").PreviousText); // what it said
        Assert.Contains("25", SrsChangeReviewRules.OriginalOf(target.DataJson).OriginalText); // what V2 says
        // The approved content stays intact in its version.
        Assert.Equal(approvedData, ArtifactVersions.Single(v => v.ArtifactId == target.Id && v.VersionNumber == approvedVersion).DataSnapshotJson);
        Assert.Contains("approved v" + approvedVersion + " stays the approved version", ArtifactVersions.Single(v => v.ArtifactId == target.Id && v.VersionNumber == approvedVersion + 1).Reason);
        // Downstream: flagged, not changed.
        Assert.Contains(InMemoryAiReapDb.Rows(_db.ArtifactImpactNotices), n => n.SourceArtifactId == target.Id && n.AffectedArtifactId == story.Id);
        Assert.Equal((ArtifactStatus.Approved, 1), (story.Status, story.CurrentVersion));
        Assert.Equal("awaitingApproval", ById(result.Comparison, "GUI-PG-01").Outcome);
    }

    [Fact]
    public async Task The_BA_who_accepted_a_revision_cannot_approve_it_a_reviewer_can_and_then_it_is_the_approved_version()
    {
        var comparison = await ComparedAsync();
        var target = ArtifactWithId("GUI-NF-03");
        Approve(target);
        await DecideAsync(_ba, ById(comparison, "GUI-NF-03"), Decide(SrsChangeDecisionKind.Accept));

        var refused = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Artifacts(_ba).UpdateStatusAsync(target.Id, new UpdateArtifactStatusRequest(ArtifactStatus.Approved, null, target.CurrentVersion)));
        Assert.Contains("you accepted the SRS change", refused.Message);
        Assert.Equal(ArtifactStatus.UnderReview, target.Status);

        await Artifacts(_reviewer).UpdateStatusAsync(target.Id, new UpdateArtifactStatusRequest(ArtifactStatus.Approved, null, target.CurrentVersion));

        Assert.Equal((ArtifactStatus.Approved, target.CurrentVersion), (target.Status, target.ApprovedVersion!.Value));
        Assert.Equal("approved", ById((await Processing().GetComparisonAsync(_v2.Id))!, "GUI-NF-03").Outcome);
    }

    [Fact]
    public async Task A_reviewer_rejecting_the_revision_restores_the_approved_content_and_never_demotes_the_requirement()
    {
        var comparison = await ComparedAsync();
        var target = ArtifactWithId("AC-05");
        Approve(target);
        var (approvedVersion, approvedData, approvedTitle) = (target.CurrentVersion, target.DataJson, target.Title);
        await DecideAsync(_ba, ById(comparison, "AC-05"), Decide(SrsChangeDecisionKind.Accept));
        var proposed = target.CurrentVersion;

        await Artifacts(_reviewer).UpdateStatusAsync(target.Id, new UpdateArtifactStatusRequest(ArtifactStatus.Rejected, "Not agreed with the client yet.", proposed));

        Assert.Equal((ArtifactStatus.Approved, approvedVersion, proposed + 1), (target.Status, target.ApprovedVersion, target.CurrentVersion));
        Assert.Equal((approvedData, approvedTitle), (target.DataJson, target.Title));
        var review = Assert.Single(InMemoryAiReapDb.Rows(_db.ArtifactReviews), r => r.ArtifactId == target.Id);
        Assert.Equal((ReviewDecision.Rejected, proposed, "rev-1"), (review.Decision, review.VersionNumber!.Value, review.ReviewerUserId));
        Assert.Contains($"Proposed revision v{proposed} rejected; approved v{approvedVersion} restored", ArtifactVersions.Single(v => v.ArtifactId == target.Id && v.VersionNumber == proposed + 1).Reason);
        Assert.NotNull(ArtifactVersions.Single(v => v.ArtifactId == target.Id && v.VersionNumber == proposed)); // the rejected revision stays in history
        Assert.Equal("rejectedByReviewer", ById((await Processing().GetComparisonAsync(_v2.Id))!, "AC-05").Outcome);
    }

    [Fact]
    public async Task A_change_is_refused_when_its_requirement_was_edited_since_the_comparison()
    {
        var comparison = await ComparedAsync();
        var target = ArtifactWithId("GUI-PG-01");
        target.CurrentVersion += 1; // edited by someone after the comparison
        var data = target.DataJson;

        var refused = await Assert.ThrowsAsync<ConflictException>(() => DecideAsync(_ba, ById(comparison, "GUI-PG-01"), Decide(SrsChangeDecisionKind.Accept)));

        Assert.Contains("changed since the comparison", refused.Message);
        Assert.Equal(data, target.DataJson);
        Assert.Empty(Decisions);
    }

    // ---- Reject / request modification ------------------------------------------------------------

    [Fact]
    public async Task Reject_and_request_modification_need_a_comment_change_no_artifact_and_a_modification_request_can_then_be_decided()
    {
        var comparison = await ComparedAsync();
        var before = Snapshot();
        var change = ById(comparison, "GUI-PG-01");

        await Assert.ThrowsAsync<RequestValidationException>(() => DecideAsync(_ba, change, Decide(SrsChangeDecisionKind.Reject)));
        await Assert.ThrowsAsync<RequestValidationException>(() => DecideAsync(_ba, change, Decide(SrsChangeDecisionKind.RequestModification, "  ")));

        var asked = (await DecideAsync(_ba, change, Decide(SrsChangeDecisionKind.RequestModification, "The 25-visit limit needs confirming.")))!;
        Assert.Equal("modificationRequested", ById(asked.Comparison, "GUI-PG-01").Outcome);
        Assert.Equal(new[] { SrsChangeDecisionKind.Accept, SrsChangeDecisionKind.Reject }, ById(asked.Comparison, "GUI-PG-01").AllowedDecisions);
        await Assert.ThrowsAsync<ConflictException>(() => DecideAsync(_ba, change, Decide(SrsChangeDecisionKind.RequestModification, "again")));

        var rejected = (await DecideAsync(_ba2, change, Decide(SrsChangeDecisionKind.Reject, "The client kept the 15-visit limit.")))!;
        var row = ById(rejected.Comparison, "GUI-PG-01");
        Assert.Equal((ChangeReviewStatus.Rejected, "rejected"), (row.ReviewStatus, row.Outcome));
        Assert.Equal(new[] { SrsChangeDecisionKind.RequestModification, SrsChangeDecisionKind.Reject }, row.Decisions.Select(d => d.Decision));
        Assert.Equal(new[] { "ba-1", "ba-2" }, row.Decisions.Select(d => d.ReviewerUserId));
        Assert.Equal(before, Snapshot()); // no artifact changed by either
    }

    // ---- Removed (retirement) ----------------------------------------------------------------------

    [Fact]
    public async Task A_removal_is_only_proposed_by_the_BA_and_retired_when_a_reviewer_who_is_neither_proposer_nor_author_approves_it()
    {
        var comparison = await ComparedAsync();
        var target = ArtifactWithId("GUI-RP-09");
        Approve(target);
        var version = target.CurrentVersion;
        var change = ById(comparison, "GUI-RP-09");

        var proposed = (await DecideAsync(_ba, change, Decide(SrsChangeDecisionKind.Accept, "Reports moved to phase 2.")))!;
        Assert.Equal((ArtifactStatus.Approved, version), (target.Status, target.CurrentVersion)); // untouched by the proposal
        var row = ById(proposed.Comparison, "GUI-RP-09");
        Assert.Equal((ChangeReviewStatus.RetirementProposed, "awaitingApproval"), (row.ReviewStatus, row.Outcome));
        Assert.Equal(new[] { SrsChangeDecisionKind.ApproveRetirement, SrsChangeDecisionKind.RejectRetirement }, row.AllowedDecisions);

        // The proposer and the requirement's author may not decide it; a Developer may not either.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => DecideAsync(new User("ba-1", Roles.BusinessAnalyst, Roles.Reviewer), change, Decide(SrsChangeDecisionKind.ApproveRetirement)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => DecideAsync(new User(Extractor, Roles.Reviewer), change, Decide(SrsChangeDecisionKind.ApproveRetirement)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => DecideAsync(new User("qa-1", Roles.QA), change, Decide(SrsChangeDecisionKind.ApproveRetirement)));
        Assert.Equal(ArtifactStatus.Approved, target.Status);

        var retired = (await DecideAsync(_reviewer, change, Decide(SrsChangeDecisionKind.ApproveRetirement, "Agreed.")))!;

        Assert.Equal((ArtifactStatus.Retired, version + 1, version), (target.Status, target.CurrentVersion, target.ApprovedVersion!.Value)); // approval history kept
        Assert.Contains("Retired: removed in SRS version 2", ArtifactVersions.Single(v => v.ArtifactId == target.Id && v.VersionNumber == version + 1).Reason);
        Assert.Equal(ArtifactStatus.Retired, ArtifactVersions.Single(v => v.ArtifactId == target.Id && v.VersionNumber == version + 1).Status);
        var review = Assert.Single(InMemoryAiReapDb.Rows(_db.ArtifactReviews), r => r.ArtifactId == target.Id);
        Assert.Equal((ReviewDecision.CommentOnly, "rev-1", Roles.Reviewer), (review.Decision, review.ReviewerUserId, review.ReviewerRole));
        Assert.Equal(("retired", ChangeReviewStatus.Accepted), (ById(retired.Comparison, "GUI-RP-09").Outcome, ById(retired.Comparison, "GUI-RP-09").ReviewStatus));
        Assert.Equal(new[] { ("ba-1", Roles.BusinessAnalyst), ("rev-1", Roles.Reviewer) }, Decisions.OrderBy(d => d.DecidedAt).Select(d => (d.ReviewerUserId, d.ReviewerRole)));
    }

    [Fact]
    public async Task A_retired_requirement_is_history_not_edited_not_reopened_not_an_input_and_its_links_stay()
    {
        var comparison = await ComparedAsync();
        var target = ArtifactWithId("GUI-RP-09");
        var story = new Artifact { Id = Guid.NewGuid(), ProjectId = ProjectId, ArtifactType = ArtifactType.UserStory, Code = "US-901", Title = "Story", Status = ArtifactStatus.Approved, DataJson = "{}", CreatedByUserId = "ba-2" };
        _db.Artifacts.Add(story);
        var link = new ArtifactRelationship { Id = Guid.NewGuid(), SourceArtifactId = story.Id, TargetArtifactId = target.Id, RelationshipType = RelationshipType.DerivedFrom };
        _db.ArtifactRelationships.Add(link);
        await DecideAsync(_ba, ById(comparison, "GUI-RP-09"), Decide(SrsChangeDecisionKind.Accept));
        await DecideAsync(_reviewer, ById(comparison, "GUI-RP-09"), Decide(SrsChangeDecisionKind.ApproveRetirement));
        Assert.Equal(ArtifactStatus.Retired, target.Status);

        await Assert.ThrowsAsync<ConflictException>(() => Artifacts(_ba2).UpdateAsync(target.Id, new UpdateArtifactRequest("New title", null, null, null)));
        foreach (var to in Enum.GetValues<ArtifactStatus>())
        {
            Assert.False(ArtifactStatusTransitions.CanHumanTransition(ArtifactStatus.Retired, to));
            Assert.False(ArtifactStatusTransitions.CanHumanTransition(to, ArtifactStatus.Retired));
        }

        await Assert.ThrowsAsync<InvalidArtifactStatusTransitionException>(() =>
            Artifacts(_reviewer).UpdateStatusAsync(target.Id, new UpdateArtifactStatusRequest(ArtifactStatus.UnderReview, null)));
        Assert.False(GenerationInputs.IsEligible(target));
        Assert.Contains(InMemoryAiReapDb.Rows(_db.ArtifactRelationships), r => r.Id == link.Id); // traceability kept
        Assert.Contains(InMemoryAiReapDb.Rows(_db.ArtifactImpactNotices), n => n.SourceArtifactId == target.Id && n.AffectedArtifactId == story.Id); // downstream flagged
        Assert.Equal(ArtifactStatus.Approved, story.Status); // never changed
        Assert.True(ArtifactVersions.Count(v => v.ArtifactId == target.Id) >= 2); // history kept
    }

    [Fact]
    public async Task A_rejected_retirement_leaves_the_requirement_as_it_was()
    {
        var comparison = await ComparedAsync();
        var target = ArtifactWithId("GUI-RP-09");
        var before = Snapshot();
        await DecideAsync(_ba, ById(comparison, "GUI-RP-09"), Decide(SrsChangeDecisionKind.Accept));

        await Assert.ThrowsAsync<RequestValidationException>(() => DecideAsync(_reviewer, ById(comparison, "GUI-RP-09"), Decide(SrsChangeDecisionKind.RejectRetirement)));
        var result = (await DecideAsync(_reviewer, ById(comparison, "GUI-RP-09"), Decide(SrsChangeDecisionKind.RejectRetirement, "Still needed for audits.")))!;

        Assert.Equal(before, Snapshot());
        Assert.NotEqual(ArtifactStatus.Retired, target.Status);
        Assert.Equal(("rejectedByReviewer", ChangeReviewStatus.Rejected), (ById(result.Comparison, "GUI-RP-09").Outcome, ById(result.Comparison, "GUI-RP-09").ReviewStatus));
    }

    // ---- Uncertain and ID changes --------------------------------------------------------------------

    [Fact]
    public async Task An_uncertain_match_is_never_merged_by_itself_and_is_applied_only_to_the_candidate_the_BA_names()
    {
        var comparison = await ComparedAsync();
        var change = ById(comparison, "GUI-VS-16");
        var candidate = Assert.Single(change.Candidates);
        var other = ArtifactWithId("GUI-PG-01");
        var before = Snapshot(candidate.ArtifactId);

        await Assert.ThrowsAsync<RequestValidationException>(() => DecideAsync(_ba, change, Decide(SrsChangeDecisionKind.Accept)));
        await Assert.ThrowsAsync<RequestValidationException>(() => DecideAsync(_ba, change, Decide(SrsChangeDecisionKind.Accept, resolution: SrsChangeResolution.MatchCandidate)));
        await Assert.ThrowsAsync<RequestValidationException>(() => DecideAsync(_ba, change, Decide(SrsChangeDecisionKind.Accept, resolution: SrsChangeResolution.MatchCandidate, candidate: other.Id)));
        await Assert.ThrowsAsync<RequestValidationException>(() => DecideAsync(_ba, ById(comparison, "RO-01"), Decide(SrsChangeDecisionKind.Accept, resolution: SrsChangeResolution.AddAsNew)));
        Assert.Equal(before, Snapshot(candidate.ArtifactId));
        Assert.Empty(Decisions);

        var result = (await DecideAsync(_ba, change, Decide(SrsChangeDecisionKind.Accept, resolution: SrsChangeResolution.MatchCandidate, candidate: candidate.ArtifactId)))!;

        var target = AllArtifacts.Single(a => a.Id == candidate.ArtifactId);
        Assert.Equal((candidate.ArtifactId, target.CurrentVersion), (result.Decision.ResultArtifactId!.Value, result.Decision.ResultVersion!.Value));
        Assert.Equal((SrsChangeResolution.MatchCandidate, candidate.ArtifactId), (result.Decision.Resolution, result.Decision.CandidateArtifactId!.Value));
        Assert.Equal(before, Snapshot(target.Id));
    }

    [Fact]
    public async Task An_uncertain_item_taken_as_new_is_a_new_draft()
    {
        var comparison = await ComparedAsync();
        var count = AllArtifacts.Count;

        var result = (await DecideAsync(_ba, ById(comparison, "GUI-VS-16"), Decide(SrsChangeDecisionKind.Accept, resolution: SrsChangeResolution.AddAsNew)))!;

        Assert.Equal(count + 1, AllArtifacts.Count);
        Assert.Equal(ArtifactStatus.Draft, AllArtifacts.Single(a => a.Id == result.Decision.ResultArtifactId).Status);
    }

    [Fact]
    public async Task Confirming_an_id_change_records_the_new_id_and_keeps_content_status_and_approval()
    {
        var comparison = await ComparedAsync();
        var target = ArtifactWithId("GUI-MP-03");
        Approve(target);
        var (version, text, title) = (target.CurrentVersion, SrsChangeReviewRules.OriginalOf(target.DataJson).OriginalText, target.Title);

        var result = (await DecideAsync(_ba, ById(comparison, "GUI-MP-11"), Decide(SrsChangeDecisionKind.Accept)))!;

        var (id, after) = SrsChangeReviewRules.OriginalOf(target.DataJson);
        Assert.Equal(("GUI-MP-11", text, title), (id, after, target.Title));
        var sourceIds = SrsChangeReviewRules.Lookup(JsonNode.Parse(target.DataJson)!.AsObject(), "SourceIds")!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains("GUI-MP-11", sourceIds);
        Assert.DoesNotContain("GUI-MP-03", sourceIds);
        Assert.Equal((ArtifactStatus.Approved, version, version + 1), (target.Status, target.ApprovedVersion!.Value, target.CurrentVersion));
        Assert.Equal("applied", ById(result.Comparison, "GUI-MP-11").Outcome);
    }

    // ---- permissions and state ------------------------------------------------------------------------

    [Fact]
    public async Task Only_a_BA_or_administrator_decides_changes_and_non_members_see_nothing()
    {
        var comparison = await ComparedAsync();
        var change = ById(comparison, "RO-01");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => DecideAsync(_reviewer, change, Decide(SrsChangeDecisionKind.Accept)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => DecideAsync(new User("qa-1", Roles.QA), change, Decide(SrsChangeDecisionKind.Reject, "no")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => DecideAsync(new User("dev-1", Roles.Developer), change, Decide(SrsChangeDecisionKind.Accept)));
        Assert.Null(await Review(_ba, Guid.NewGuid()).DecideAsync(_v2.Id, change.Id, Decide(SrsChangeDecisionKind.Accept)));
        Assert.Null(await Review(_ba).DecideAsync(_v2.Id, Guid.NewGuid(), Decide(SrsChangeDecisionKind.Accept)));
        Assert.Empty(Decisions);

        var admin = (await DecideAsync(new User("admin-1", Roles.Administrator), change, Decide(SrsChangeDecisionKind.Reject, "Out of scope.")))!;
        Assert.Equal(Roles.Administrator, admin.Decision.ReviewerRole);
    }

    [Fact]
    public async Task Unchanged_items_unprocessed_versions_and_unknown_requests_are_refused()
    {
        var comparison = await ComparedAsync();

        var unchanged = ById(comparison, "GUI-SH-02");
        Assert.Contains("needs no decision", (await Assert.ThrowsAsync<ConflictException>(() => DecideAsync(_ba, unchanged, Decide(SrsChangeDecisionKind.Accept)))).Message);
        await Assert.ThrowsAsync<RequestValidationException>(() => DecideAsync(_ba, ById(comparison, "RO-01"), Decide(SrsChangeDecisionKind.Supersede)));
        await Assert.ThrowsAsync<RequestValidationException>(() => DecideAsync(_ba, ById(comparison, "RO-01"), Decide(SrsChangeDecisionKind.Accept, requestId: Guid.Empty)));
        await Assert.ThrowsAsync<ConflictException>(() => DecideAsync(_ba, ById(comparison, "RO-01"), Decide(SrsChangeDecisionKind.ApproveRetirement)));
        await Assert.ThrowsAsync<RequestValidationException>(() => DecideAsync(_ba, ById(comparison, "RO-01"), Decide(SrsChangeDecisionKind.Accept, new string('x', 2001))));

        _v2.ProcessingStatus = SrsVersionStatus.Failed;
        await Assert.ThrowsAsync<ConflictException>(() => DecideAsync(_ba, ById(comparison, "RO-01"), Decide(SrsChangeDecisionKind.Accept)));
        Assert.Empty(Decisions);
    }

    // ---- baseline --------------------------------------------------------------------------------------

    [Fact]
    public async Task The_version_becomes_the_active_baseline_only_when_every_change_is_decided_and_nothing_awaits_a_reviewer()
    {
        var comparison = await ComparedAsync();
        // Everything rejected except one new requirement, accepted.
        foreach (var change in comparison.Changes.Where(c => c.DecisionRequired && c.LatestOriginalId != "RO-01"))
        {
            await DecideAsync(_ba, change, Decide(SrsChangeDecisionKind.Reject, "Not taken."));
        }

        var accepted = (await DecideAsync(_ba, ById(comparison, "RO-01"), Decide(SrsChangeDecisionKind.Accept)))!;
        Assert.Equal((10, 10, 0, 1, false), (accepted.Comparison.Review.Required, accepted.Comparison.Review.Decided, accepted.Comparison.Review.Open,
            accepted.Comparison.Review.AwaitingApproval, accepted.Comparison.Review.Complete));
        Assert.Equal(1, (await Versions().GetVersionsAsync(_v1.Id))!.ActiveBaselineVersionNumber); // still V1

        var created = AllArtifacts.Single(a => a.Id == accepted.Decision.ResultArtifactId);
        await Artifacts(_ba).UpdateStatusAsync(created.Id, new UpdateArtifactStatusRequest(ArtifactStatus.UnderReview, null));
        await Artifacts(_reviewer).UpdateStatusAsync(created.Id, new UpdateArtifactStatusRequest(ArtifactStatus.Approved, null, created.CurrentVersion));

        var versions = (await Versions().GetVersionsAsync(_v1.Id))!;
        Assert.Equal((2, 2), (versions.LatestComparedVersionNumber, versions.ActiveBaselineVersionNumber));
        Assert.True(versions.Versions[1].Review!.Complete);
    }

    // Comparing a later version while this one's review is open is refused (ADR-004 phase 4, decision 3): see
    // SrsImpactAndIncrementalGenerationTests. Open changes are never superseded automatically.
}
