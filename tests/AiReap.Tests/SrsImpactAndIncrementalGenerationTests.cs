using AiReap.Application.Ai;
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

// ADR-004 phase 4, offline: impact analysis of a compared SRS version, incremental generation, and the rule that a later
// version is not compared while an earlier version's review is unresolved.
//
// SYNTHETIC FIXTURE ONLY - not the real extended SRS (which has not been supplied) and not real project data. V1 is the Nurse
// Route fixture extracted with its scripted v6 response; V2 is the derived fixture (New RO-01, RO-02, GUI-NF-15, AC-14;
// Modified GUI-PG-01, GUI-NF-03, AC-05; Removed GUI-RP-09; Uncertain GUI-VS-16 (candidate GUI-VS-14); ID change
// GUI-MP-03 -> GUI-MP-11; GUI-SH-02 reworded). The downstream artifacts (stories, criteria, tests, rules, design, API, data
// entity, tasks) are added by each test with explicit links. Every AI response is scripted: a client with no response left
// throws, which proves where no AI call is made.
[Trait("Category", "SrsVersions")]
public class SrsImpactAndIncrementalGenerationTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "NurseRoute", name)).Replace("\r\n", "\n");

    private static readonly string V1Response = Fixture("nurse-route.v6-response.json");
    private static readonly string V2Text = Fixture("nurse-route.v2-fixture.srs.txt");
    private static readonly string V2Response = Fixture("nurse-route.v2-fixture.response.json");

    private static string StoryResponse(Artifact fr) =>
        $$"""{"userStories":[{"title":"Plan a visit route","persona":"Nurse","valueStatement":"so that I reach every patient on time","priority":"High","relatedRequirementCodes":["{{fr.Code}}"]}]}""";

    private const string CriteriaResponse =
        """{"acceptanceCriteria":[{"title":"Route shown","given":"a planned day","when":"the nurse opens the route","then":"every visit of the day is shown in order","kind":"positive"}]}""";

    private const string TestResponse =
        """{"testCases":[{"title":"Route lists the day's visits","preconditions":"Visits planned","steps":["Open the route"],"expectedResult":"All visits are listed in order","testKind":"positive"}]}""";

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
    private readonly ICurrentUser _reviewer = new User("rev-1", Roles.Reviewer);
    private readonly MemberOf _access = new(ProjectId);

    public SrsImpactAndIncrementalGenerationTests()
    {
        _db.Projects.Add(new Project { Id = ProjectId, Name = "Nurse Route (synthetic fixture)", CreatedByUserId = "ba-1" });
        _v1 = new RequirementSource
        {
            Id = Guid.NewGuid(), ProjectId = ProjectId, SourceType = RequirementSourceType.FileUpload, RawText = Fixture("nurse-route.srs.txt"),
            OriginalFileName = "SRS Nurse Route (fixture).txt", CreatedByUserId = "ba-1", CreatedAt = DateTime.UtcNow.AddDays(-8)
        };
        _db.RequirementSources.Add(_v1);
    }

    // ---- services ------------------------------------------------------------------------------------------------

    private RequirementGenerationService Generator(string response) =>
        new(new ScriptedAiChatClient(response), _db, new OfflineCurrentUser(), _access, new NoDocumentsRetriever(), new BatchModeOff(),
            NullLogger<RequirementGenerationService>.Instance);

    private SrsVersionProcessingService Processing(IAiChatClient? ai = null) =>
        new(_db, _ba, _access, ai is null ? Generator(V2Response) : new RequirementGenerationService(ai, _db, new OfflineCurrentUser(), _access,
            new NoDocumentsRetriever(), new BatchModeOff(), NullLogger<RequirementGenerationService>.Instance));

    private SrsVersionService Versions() => new(_db, _ba, _access, new NoStore(), new OriginalDocumentOptions { Enabled = false });

    private SrsChangeReviewService Review(ICurrentUser user) =>
        new(_db, user, _access, new ImpactAnalysisService(_db, _access, user), Processing());

    private ArtifactService Artifacts(ICurrentUser user) => new(_db, user, _access, new ImpactAnalysisService(_db, _access, user));

    private SrsVersionImpactService Impact(ICurrentUser? user = null) =>
        new(_db, user ?? _ba, _access, new ImpactAnalysisService(_db, _access, user ?? _ba));

    private SrsIncrementalGenerationService Incremental(ScriptedAiChatClient ai, ICurrentUser? user = null)
    {
        var u = user ?? _ba;
        return new(_db, u, _access,
            new UserStoryService(ai, _db, u, _access, NullLogger<UserStoryService>.Instance),
            new TestGenerationService(ai, _db, u, _access, NullLogger<TestGenerationService>.Instance));
    }

    // ---- fixture ---------------------------------------------------------------------------------------------------

    private async Task<SrsComparisonResponse> ComparedAsync()
    {
        await Generator(V1Response).GenerateAsync(_v1.Id);
        await Versions().UploadVersionAsync(_v1.Id, "SRS Nurse Route V2 (fixture).txt", V2Text, original: null);
        _v2 = Sources.Single(s => s.VersionNumber == 2);
        return await Processing().ProcessAsync(_v2.Id);
    }

    private List<RequirementSource> Sources => InMemoryAiReapDb.Rows(_db.RequirementSources);
    private List<Artifact> AllArtifacts => InMemoryAiReapDb.Rows(_db.Artifacts);
    private List<ArtifactRelationship> Links => InMemoryAiReapDb.Rows(_db.ArtifactRelationships);
    private List<SrsChangeDecision> Decisions => InMemoryAiReapDb.Rows(_db.SrsChangeDecisions);
    private List<SrsRequirementChange> Changes => InMemoryAiReapDb.Rows(_db.SrsRequirementChanges);

    private static SrsChangeResponse ById(SrsComparisonResponse r, string id) =>
        Assert.Single(r.Changes, c => string.Equals(c.LatestOriginalId ?? c.PreviousOriginalId, id, StringComparison.OrdinalIgnoreCase));

    private Artifact ArtifactWithId(string originalId) =>
        AllArtifacts.Single(a => SrsChangeReviewRules.OriginalOf(a.DataJson).OriginalId == originalId && a.ArtifactType != ArtifactType.SuggestedRequirement);

    private static SrsChangeDecisionRequest Decide(SrsChangeDecisionKind kind, string? comment = null,
        SrsChangeResolution resolution = SrsChangeResolution.Default, Guid? candidate = null) =>
        new(kind, comment, Guid.NewGuid(), resolution, candidate);

    private Task<SrsChangeDecisionResult?> DecideAsync(ICurrentUser user, SrsChangeResponse change, SrsChangeDecisionRequest request) =>
        Review(user).DecideAsync(_v2.Id, change.Id, request);

    private static void Approve(Artifact artifact)
    {
        artifact.Status = ArtifactStatus.Approved;
        artifact.ApprovedVersion = artifact.CurrentVersion;
    }

    // Accepts a change and has a reviewer approve what it produced (draft -> under review by the BA -> approved by the reviewer;
    // a revision is already under review). Returns the requirement.
    private async Task<Artifact> AcceptAndApproveAsync(SrsComparisonResponse comparison, string id,
        SrsChangeResolution resolution = SrsChangeResolution.Default, Guid? candidate = null)
    {
        var result = (await DecideAsync(_ba, ById(comparison, id), Decide(SrsChangeDecisionKind.Accept, null, resolution, candidate)))!;
        var artifact = AllArtifacts.Single(a => a.Id == result.Decision.ResultArtifactId);
        if (artifact.Status == ArtifactStatus.Draft)
        {
            await Artifacts(_ba).UpdateStatusAsync(artifact.Id, new UpdateArtifactStatusRequest(ArtifactStatus.UnderReview, null));
        }

        await Artifacts(_reviewer).UpdateStatusAsync(artifact.Id, new UpdateArtifactStatusRequest(ArtifactStatus.Approved, null, artifact.CurrentVersion));
        Assert.Equal(ArtifactStatus.Approved, artifact.Status);
        return artifact;
    }

    private Artifact Add(ArtifactType type, string code, ArtifactStatus status = ArtifactStatus.Approved, string createdBy = "ba-2")
    {
        var artifact = new Artifact
        {
            Id = Guid.NewGuid(), ProjectId = ProjectId, ArtifactType = type, Code = code, Title = $"{code} (synthetic)", Status = status,
            ApprovedVersion = ArtifactStatusTransitions.IsApprovedOrLater(status) ? 1 : null, CurrentVersion = 1, DataJson = "{}",
            RequirementSourceId = _v1.Id, CreatedByUserId = createdBy, CreatedAt = DateTime.UtcNow.AddDays(-5), UpdatedAt = DateTime.UtcNow.AddDays(-5)
        };
        _db.Artifacts.Add(artifact);
        return artifact;
    }

    private void Link(Artifact source, Artifact target, RelationshipType type) =>
        _db.ArtifactRelationships.Add(new ArtifactRelationship
        {
            Id = Guid.NewGuid(), SourceArtifactId = source.Id, TargetArtifactId = target.Id, RelationshipType = type, CreatedAt = DateTime.UtcNow.AddDays(-5)
        });

    // A downstream chain under the modified FR (GUI-PG-01) and the unchanged, reworded FR (GUI-SH-02).
    private sealed record Downstream(
        Artifact Fr, Artifact Story, Artifact Criterion, Artifact Test, Artifact StoryTest, Artifact Rule, Artifact Design, Artifact Api,
        Artifact Entity, Artifact Task, Artifact SharedTask, Artifact Unchanged, Artifact UnchangedStory, Artifact UnchangedTest);

    private Downstream AddDownstream()
    {
        var fr = ArtifactWithId("GUI-PG-01");
        var unchanged = ArtifactWithId("GUI-SH-02");
        var story = Add(ArtifactType.UserStory, "US-901");
        var criterion = Add(ArtifactType.AcceptanceCriterion, "AC-901");
        var test = Add(ArtifactType.TestCase, "TC-901");
        var storyTest = Add(ArtifactType.TestCase, "TC-902");
        var rule = Add(ArtifactType.BusinessRule, "BR-901");
        var design = Add(ArtifactType.DesignArtifact, "DS-901");
        var api = Add(ArtifactType.ApiSpecification, "API-901");
        var entity = Add(ArtifactType.DataEntity, "DE-901");
        var task = Add(ArtifactType.ImplementationTask, "TASK-901");
        var shared = Add(ArtifactType.ImplementationTask, "TASK-902");
        var unchangedStory = Add(ArtifactType.UserStory, "US-950");
        var unchangedTest = Add(ArtifactType.TestCase, "TC-950");

        Link(story, fr, RelationshipType.DerivedFrom);          // direct
        Link(criterion, story, RelationshipType.DerivedFrom);   // indirect (2)
        Link(fr, test, RelationshipType.TestedBy);              // direct
        Link(story, storyTest, RelationshipType.TestedBy);      // indirect (2)
        Link(rule, fr, RelationshipType.LinkedRule);            // direct
        Link(design, fr, RelationshipType.DerivedFrom);         // direct
        Link(api, design, RelationshipType.DerivedFrom);        // indirect (2)
        Link(entity, fr, RelationshipType.DerivedFrom);         // direct
        Link(task, story, RelationshipType.Implements);         // indirect (2)
        Link(shared, fr, RelationshipType.Implements);          // direct - and also implements the unchanged FR
        Link(shared, unchanged, RelationshipType.Implements);
        Link(unchangedStory, unchanged, RelationshipType.DerivedFrom);
        Link(unchanged, unchangedTest, RelationshipType.TestedBy);
        return new Downstream(fr, story, criterion, test, storyTest, rule, design, api, entity, task, shared, unchanged, unchangedStory, unchangedTest);
    }

    private string Snapshot(IEnumerable<Artifact> artifacts) => string.Join("\n", artifacts.OrderBy(a => a.Id).Select(a =>
        $"{a.Id}|{a.Code}|{a.Status}|{a.CurrentVersion}|{a.ApprovedVersion}|{a.Title}|{a.DataJson}|{a.UpdatedAt:O}"));

    private string LinkSnapshot() => string.Join("\n", Links.OrderBy(l => l.Id).Select(l => $"{l.Id}|{l.SourceArtifactId}|{l.RelationshipType}|{l.TargetArtifactId}"));

    // ==== impact analysis ===========================================================================================

    [Fact]
    public async Task Impact_lists_direct_and_indirect_downstream_with_the_path_and_reason_and_changes_nothing()
    {
        await ComparedAsync();
        var d = AddDownstream();
        var before = (Snapshot(AllArtifacts), LinkSnapshot(), InMemoryAiReapDb.Rows(_db.ArtifactImpactNotices).Count, Decisions.Count, Changes.Count);

        var impact = (await Impact().GetImpactAsync(_v2.Id))!;

        var modified = Assert.Single(impact.Requirements, r => r.Label == "GUI-PG-01");
        Assert.Equal(("modified", d.Fr.Id, true, "open"), (modified.Category, modified.ArtifactId!.Value, modified.Effective, modified.Outcome));
        var byCode = modified.Affected.ToDictionary(a => a.Code);
        Assert.Equal(new[] { "AC-901", "API-901", "BR-901", "DE-901", "DS-901", "TASK-901", "TASK-902", "TC-901", "TC-902", "US-901" },
            byCode.Keys.Order(StringComparer.Ordinal).ToArray());

        // Direct: one relationship from the requirement.
        foreach (var code in new[] { "US-901", "TC-901", "BR-901", "DS-901", "DE-901", "TASK-902" })
        {
            Assert.True(byCode[code].Direct, code);
            Assert.Equal(1, byCode[code].Hops);
        }

        // Indirect: through another artifact, with the full path and the artifact it goes through.
        foreach (var code in new[] { "AC-901", "TC-902", "API-901", "TASK-901" })
        {
            Assert.False(byCode[code].Direct, code);
            Assert.Equal(2, byCode[code].Hops);
        }

        Assert.Equal($"AC-901 derived from US-901 derived from {d.Fr.Code}", byCode["AC-901"].Path);
        Assert.Equal($"TC-901 tests {d.Fr.Code}", byCode["TC-901"].Path);
        Assert.Equal($"BR-901 is a rule for {d.Fr.Code}", byCode["BR-901"].Path);
        Assert.Equal($"US-901 derived from {d.Fr.Code}, which is modified in version 2.", byCode["US-901"].Reason);
        Assert.Equal($"AC-901 derived from US-901, which traces to {d.Fr.Code} (modified in version 2) - 2 links away.", byCode["AC-901"].Reason);
        Assert.Equal(("Acceptance criteria", "Design specifications", "APIs", "Data entities", "Tasks", "Tests", "Business rules", "User stories"),
            (byCode["AC-901"].Group, byCode["DS-901"].Group, byCode["API-901"].Group, byCode["DE-901"].Group, byCode["TASK-901"].Group,
                byCode["TC-901"].Group, byCode["BR-901"].Group, byCode["US-901"].Group));

        // Per-type totals cover every kind of downstream work.
        var groups = impact.ByGroup.ToDictionary(g => g.Group);
        Assert.Equal((1, 0), (groups["User stories"].Direct, groups["User stories"].Indirect));
        Assert.Equal((0, 1), (groups["Acceptance criteria"].Direct, groups["Acceptance criteria"].Indirect));
        Assert.Equal((1, 1), (groups["Tests"].Direct, groups["Tests"].Indirect));
        Assert.Equal((1, 1), (groups["Tasks"].Direct, groups["Tasks"].Indirect));
        Assert.True(impact.Summary.TraceLinks >= 10);

        // Read-only: no artifact, link, notice, decision or change written.
        Assert.Equal(before, (Snapshot(AllArtifacts), LinkSnapshot(), InMemoryAiReapDb.Rows(_db.ArtifactImpactNotices).Count, Decisions.Count, Changes.Count));
    }

    [Fact]
    public async Task Unchanged_requirements_downstream_is_counted_as_unaffected_and_never_listed_as_affected()
    {
        await ComparedAsync();
        var d = AddDownstream();

        var impact = (await Impact().GetImpactAsync(_v2.Id))!;

        var unchanged = Assert.Single(impact.Requirements, r => r.Label == "GUI-SH-02");
        Assert.Equal(("unchanged", 3), (unchanged.Category, unchanged.DownstreamCount)); // US-950, TC-950, TASK-902
        Assert.Empty(unchanged.Affected);
        Assert.Contains("reworded, same meaning: the approved wording is kept", unchanged.Explanation);
        var affected = impact.Requirements.Where(r => r.Effective).SelectMany(r => r.Affected).Select(a => a.Id).ToHashSet();
        Assert.DoesNotContain(d.UnchangedStory.Id, affected);
        Assert.DoesNotContain(d.UnchangedTest.Id, affected);
        Assert.Contains(d.SharedTask.Id, affected); // also traces to the modified FR: affected, not "unaffected"
        Assert.Equal(2, impact.Summary.UnaffectedDownstream);
    }

    [Fact]
    public async Task Impact_distinguishes_new_modified_removed_retired_unchanged_and_uncertain_and_leaves_rejected_changes_out_of_the_totals()
    {
        var comparison = await ComparedAsync();
        var removed = ArtifactWithId("GUI-RP-09");
        Approve(removed);
        var removedStory = Add(ArtifactType.UserStory, "US-960");
        Link(removedStory, removed, RelationshipType.DerivedFrom);
        var rejected = ArtifactWithId("GUI-NF-03");
        var rejectedTest = Add(ArtifactType.TestCase, "TC-970");
        Link(rejected, rejectedTest, RelationshipType.TestedBy);

        var first = (await Impact().GetImpactAsync(_v2.Id))!;
        Assert.Equal((4, 3, 1, 0, 1), (first.Summary.New, first.Summary.Modified, first.Summary.Removed, first.Summary.Retired, first.Summary.Uncertain));
        Assert.True(first.Summary.Unchanged > 50);
        Assert.Equal("removed", first.Requirements.Single(r => r.Label == "GUI-RP-09").Category);
        Assert.Contains("removed from version 2 (retirement not yet approved)", first.Requirements.Single(r => r.Label == "GUI-RP-09").Affected.Single().Reason);
        Assert.Contains("Nothing traces to it yet", first.Requirements.Single(r => r.Label == "RO-01").Explanation);
        Assert.Empty(first.Requirements.Single(r => r.Label == "GUI-VS-16").Affected);

        // Retirement approved -> retired; the BA rejects GUI-NF-03 -> listed, no effect, out of the totals;
        // RO-01 accepted -> new, traced from its draft; the uncertain item matched to its candidate -> modified.
        await DecideAsync(_ba, ById(comparison, "GUI-RP-09"), Decide(SrsChangeDecisionKind.Accept, "Out of scope."));
        await DecideAsync(_reviewer, ById(comparison, "GUI-RP-09"), Decide(SrsChangeDecisionKind.ApproveRetirement, "Agreed."));
        await DecideAsync(_ba, ById(comparison, "GUI-NF-03"), Decide(SrsChangeDecisionKind.Reject, "Keep the current target."));
        await DecideAsync(_ba, ById(comparison, "RO-01"), Decide(SrsChangeDecisionKind.Accept));
        var candidate = ById(comparison, "GUI-VS-16").Candidates.First();
        await DecideAsync(_ba, ById(comparison, "GUI-VS-16"), Decide(SrsChangeDecisionKind.Accept, null, SrsChangeResolution.MatchCandidate, candidate.ArtifactId));

        var after = (await Impact().GetImpactAsync(_v2.Id))!;
        var retired = after.Requirements.Single(r => r.Label == "GUI-RP-09");
        Assert.Equal(("retired", "Retired"), (retired.Category, retired.Status));
        Assert.Equal("US-960", Assert.Single(retired.Affected).Code); // links kept: still traced
        var rejectedRow = after.Requirements.Single(r => r.Label == "GUI-NF-03");
        Assert.Equal(("modified", false), (rejectedRow.Category, rejectedRow.Effective));
        Assert.Contains("rejected this change, so it has no effect", rejectedRow.Explanation);
        Assert.DoesNotContain(rejectedTest.Id, after.Requirements.Where(r => r.Effective).SelectMany(r => r.Affected).Select(a => a.Id));
        Assert.NotNull(after.Requirements.Single(r => r.Label == "RO-01").ArtifactId);
        Assert.Equal(("modified", candidate.ArtifactId), (after.Requirements.Single(r => r.Label == "GUI-VS-16").Category,
            after.Requirements.Single(r => r.Label == "GUI-VS-16").ArtifactId!.Value));
        Assert.Equal((1, 0), (after.Summary.Retired, after.Summary.Removed));
    }

    [Fact]
    public async Task Impact_is_for_members_who_may_read_sources_and_for_compared_versions_only()
    {
        await ComparedAsync();
        Assert.Null(await new SrsVersionImpactService(_db, _ba, new MemberOf(Guid.NewGuid()), new ImpactAnalysisService(_db, _access, _ba)).GetImpactAsync(_v2.Id));
        await Assert.ThrowsAsync<ConflictException>(() => Impact().GetImpactAsync(_v1.Id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Impact(new User("dev-1", Roles.Developer)).GetImpactAsync(_v2.Id));
    }

    // ==== incremental generation: the plan ==========================================================================

    [Fact]
    public async Task The_plan_generates_only_for_approved_new_and_modified_requirements_and_says_why_not_for_the_rest()
    {
        var comparison = await ComparedAsync();
        var d = AddDownstream();
        Approve(d.Fr);
        var newFr = await AcceptAndApproveAsync(comparison, "RO-01");                 // new, approved
        await DecideAsync(_ba, ById(comparison, "RO-02"), Decide(SrsChangeDecisionKind.Accept)); // new, waiting for a reviewer
        // New NFR: its target is a proposed assumption the reviewer would confirm first (NFR target gate); here its approval
        // is recorded directly - the plan only reads the approval.
        var nfrDecision = (await DecideAsync(_ba, ById(comparison, "GUI-NF-15"), Decide(SrsChangeDecisionKind.Accept)))!.Decision;
        var newNfr = AllArtifacts.Single(a => a.Id == nfrDecision.ResultArtifactId);
        Approve(newNfr);
        var revised = await AcceptAndApproveAsync(comparison, "GUI-PG-01");           // modified, revision approved
        await DecideAsync(_ba, ById(comparison, "GUI-NF-03"), Decide(SrsChangeDecisionKind.Reject, "No."));
        Approve(ArtifactWithId("AC-05"));
        await DecideAsync(_ba, ById(comparison, "AC-05"), Decide(SrsChangeDecisionKind.Accept));
        await Artifacts(_reviewer).UpdateStatusAsync(ArtifactWithId("AC-05").Id,
            new UpdateArtifactStatusRequest(ArtifactStatus.Rejected, "Not agreed.", ArtifactWithId("AC-05").CurrentVersion));
        var ac14 = await AcceptAndApproveAsync(comparison, "AC-14");                  // SRS-stated AC: never generated from

        var ai = new ScriptedAiChatClient(); // any AI call fails the test
        var plan = (await Incremental(ai).PreviewAsync(_v2.Id))!;
        Assert.Empty(ai.Prompts);

        Assert.Equal(new[] { newFr.Code, newNfr.Code, revised.Code }.Order(StringComparer.Ordinal), plan.Eligible.Select(e => e.Code).Order(StringComparer.Ordinal));
        string Reason(string label) => plan.Excluded.Single(x => x.Label == label).Reason;
        Assert.StartsWith("Waiting for a reviewer to approve the draft", Reason("RO-02"));
        Assert.StartsWith("Rejected by the Business Analyst", Reason("GUI-NF-03"));
        Assert.StartsWith("The reviewer rejected revision", Reason("AC-05"));
        Assert.Contains("acceptance criterion stated by the SRS", plan.Excluded.Single(x => x.Code == ac14.Code).Reason);
        Assert.StartsWith("Waiting for a Business Analyst decision", Reason("GUI-VS-16"));
        Assert.True(plan.NotForGeneration > 50); // removed + unchanged: never generated for

        // New FR: stories, then criteria for them, then tests. New NFR: tests. Modified FR with stories, criteria and tests:
        // only tests for the revision - the rest exists and is left unchanged.
        Assert.Equal(new[] { "UserStories", "AcceptanceCriteria", "TestCases" }, plan.Steps.Where(s => s.RequirementArtifactId == newFr.Id).Select(s => s.Kind));
        Assert.True(plan.Steps.Single(s => s.RequirementArtifactId == newFr.Id && s.Kind == "AcceptanceCriteria").DependsOnEarlierStep);
        Assert.Equal(new[] { "TestCases" }, plan.Steps.Where(s => s.RequirementArtifactId == newNfr.Id).Select(s => s.Kind));
        var revisionTests = Assert.Single(plan.Steps, s => s.RequirementArtifactId == revised.Id);
        Assert.Equal(("TestCases", "modified"), (revisionTests.Kind, revisionTests.RequirementCategory));
        Assert.Equal(new[] { "TC-901" }, revisionTests.TargetCodes);
        Assert.Contains("Its existing test case TC-901 verifies the earlier wording; it stays as it is", revisionTests.Reason);
        var untouched = plan.LeftUnchanged.Where(u => u.RequirementCode == revised.Code).Select(u => u.Code).Order(StringComparer.Ordinal);
        Assert.Equal(new[] { "AC-901", "API-901", "BR-901", "DE-901", "DS-901", "TASK-901", "TASK-902", "TC-901", "TC-902", "US-901" }, untouched);
        Assert.Contains("not regenerated incrementally", plan.LeftUnchanged.Single(u => u.Code == "API-901").Reason);
        Assert.Equal("AI Generated (awaiting review)", plan.ResultStatus);
    }

    [Fact]
    public async Task Nothing_is_generated_for_unresolved_changes()
    {
        var comparison = await ComparedAsync();
        await DecideAsync(_ba, ById(comparison, "RO-01"), Decide(SrsChangeDecisionKind.Accept)); // a draft, not approved

        var plan = (await Incremental(new ScriptedAiChatClient()).PreviewAsync(_v2.Id))!;

        Assert.Empty(plan.Eligible);
        Assert.Empty(plan.Steps);
        Assert.All(plan.Excluded, x => Assert.Matches("^(Waiting|A modification)", x.Reason));
    }

    // ==== incremental generation: running steps ======================================================================

    [Fact]
    public async Task A_step_runs_only_when_confirmed_with_the_previewed_token_by_a_BA_and_creates_AI_generated_artifacts_linked_to_the_requirement()
    {
        var comparison = await ComparedAsync();
        var fr = await AcceptAndApproveAsync(comparison, "RO-01");
        var plan = (await Incremental(new ScriptedAiChatClient()).PreviewAsync(_v2.Id))!;
        var step = plan.Steps.Single(s => s.RequirementArtifactId == fr.Id && s.Kind == "UserStories");

        await Assert.ThrowsAsync<RequestValidationException>(() =>
            Incremental(new ScriptedAiChatClient()).ExecuteStepAsync(_v2.Id, new SrsIncrementalStepRequest(step.Key, step.Token, Confirmed: false)));
        await Assert.ThrowsAsync<ConflictException>(() =>
            Incremental(new ScriptedAiChatClient()).ExecuteStepAsync(_v2.Id, new SrsIncrementalStepRequest(step.Key, "stale-token", true)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Incremental(new ScriptedAiChatClient(), _reviewer).ExecuteStepAsync(_v2.Id, new SrsIncrementalStepRequest(step.Key, step.Token, true)));
        Assert.DoesNotContain(AllArtifacts, a => a.ArtifactType == ArtifactType.UserStory);

        var ai = new ScriptedAiChatClient(StoryResponse(fr));
        var result = (await Incremental(ai).ExecuteStepAsync(_v2.Id, new SrsIncrementalStepRequest(step.Key, step.Token, true)))!;

        Assert.Equal("created", result.Outcome);
        var story = Assert.Single(AllArtifacts, a => a.ArtifactType == ArtifactType.UserStory);
        Assert.Equal((ArtifactStatus.AiGenerated, "ba-1", _v1.Id, (int?)null), (story.Status, story.CreatedByUserId, story.RequirementSourceId, story.ApprovedVersion));
        Assert.Contains(Links, l => l.SourceArtifactId == story.Id && l.TargetArtifactId == fr.Id && l.RelationshipType == RelationshipType.DerivedFrom);
        Assert.Contains(fr.Code, Assert.Single(ai.Prompts).User);                     // one requirement in the prompt...
        Assert.DoesNotContain("GUI-PG-01", ai.Prompts[0].User);                       // ...not the whole document
        Assert.DoesNotContain(result.Plan.Steps, s => s.Key == step.Key);             // done: gone from the plan
        Assert.Contains(result.Plan.Steps, s => s.RequirementArtifactId == fr.Id && s.Kind == "AcceptanceCriteria");
    }

    [Fact]
    public async Task A_repeated_or_retried_step_creates_no_duplicate_and_makes_no_AI_call()
    {
        var comparison = await ComparedAsync();
        var fr = await AcceptAndApproveAsync(comparison, "RO-01");
        var plan = (await Incremental(new ScriptedAiChatClient()).PreviewAsync(_v2.Id))!;
        var stories = plan.Steps.Single(s => s.RequirementArtifactId == fr.Id && s.Kind == "UserStories");
        var tests = plan.Steps.Single(s => s.RequirementArtifactId == fr.Id && s.Kind == "TestCases");

        await Incremental(new ScriptedAiChatClient(StoryResponse(fr))).ExecuteStepAsync(_v2.Id, new SrsIncrementalStepRequest(stories.Key, stories.Token, true));
        await Incremental(new ScriptedAiChatClient(TestResponse)).ExecuteStepAsync(_v2.Id, new SrsIncrementalStepRequest(tests.Key, tests.Token, true));
        var count = AllArtifacts.Count;

        // The same requests again (a double click, a retry after a lost response): the ORIGINAL result (phase 5), no AI call.
        var noAi = new ScriptedAiChatClient();
        var again = (await Incremental(noAi).ExecuteStepAsync(_v2.Id, new SrsIncrementalStepRequest(stories.Key, stories.Token, true)))!;
        var againTests = (await Incremental(noAi).ExecuteStepAsync(_v2.Id, new SrsIncrementalStepRequest(tests.Key, tests.Token, true)))!;
        Assert.Equal(("created", true, "created", true), (again.Outcome, again.Replayed, againTests.Outcome, againTests.Replayed));
        Assert.Single(again.CreatedCodes);

        // A NEW request for a step already done (another click after a fresh preview): "already done", no AI call.
        var fresh = (await Incremental(noAi).ExecuteStepAsync(_v2.Id, new SrsIncrementalStepRequest(stories.Key, stories.Token, true, Guid.NewGuid())))!;
        Assert.Equal(("alreadyDone", false), (fresh.Outcome, fresh.Replayed));
        Assert.Empty(noAi.Prompts);
        Assert.Equal(count, AllArtifacts.Count);

        // Even called directly, the generators' "only if missing" makes no AI call for a requirement that has its story.
        Assert.Empty((await new UserStoryService(noAi, _db, _ba, _access, NullLogger<UserStoryService>.Instance).GenerateStoriesForRequirementAsync(fr.Id))!);
        Assert.Empty(noAi.Prompts);
    }

    // An AI client whose answer waits until the test releases it: a request held in the middle of its AI call.
    private sealed class HeldAi(string response) : IAiChatClient
    {
        private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ModelName => "held-offline";
        public Task Arrived => _arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        public void Release() => _release.TrySetResult();

        public async Task<string> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default)
        {
            _arrived.TrySetResult();
            await _release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return response;
        }
    }

    [Fact]
    public async Task A_V2_step_and_an_Analysis_card_generating_the_same_story_at_once_save_one_story()
    {
        var comparison = await ComparedAsync();
        var fr = await AcceptAndApproveAsync(comparison, "RO-01");
        var plan = (await Incremental(new ScriptedAiChatClient()).PreviewAsync(_v2.Id))!;
        var step = plan.Steps.Single(s => s.RequirementArtifactId == fr.Id && s.Kind == "UserStories");

        // The card's request has checked "missing" and is waiting on the AI, worded differently from the V2 step's.
        var cardAi = new HeldAi(StoryResponse(fr).Replace("Plan a visit route", "See the day's visits on a map"));
        var card = new UserStoryService(cardAi, _db, _ba, _access, NullLogger<UserStoryService>.Instance).GenerateStoriesForRequirementAsync(fr.Id);
        await cardAi.Arrived;

        var v2 = (await Incremental(new ScriptedAiChatClient(StoryResponse(fr))).ExecuteStepAsync(_v2.Id, new SrsIncrementalStepRequest(step.Key, step.Token, true)))!;
        cardAi.Release();
        var cardResult = await card;

        Assert.Equal("created", v2.Outcome);
        Assert.Empty(cardResult!);
        var linked = Links.Where(l => l.TargetArtifactId == fr.Id && l.RelationshipType == RelationshipType.DerivedFrom).Select(l => l.SourceArtifactId).ToHashSet();
        var story = Assert.Single(AllArtifacts, a => linked.Contains(a.Id) && a.ArtifactType == ArtifactType.UserStory);
        Assert.Equal("Plan a visit route", story.Title);
    }

    [Fact]
    public async Task A_partial_failure_keeps_what_was_generated_and_a_retry_generates_only_what_is_still_missing()
    {
        var comparison = await ComparedAsync();
        var fr = await AcceptAndApproveAsync(comparison, "RO-01");
        var first = Add(ArtifactType.UserStory, "US-981");
        var second = Add(ArtifactType.UserStory, "US-982");
        Link(first, fr, RelationshipType.DerivedFrom);
        Link(second, fr, RelationshipType.DerivedFrom);
        var plan = (await Incremental(new ScriptedAiChatClient()).PreviewAsync(_v2.Id))!;
        var step = plan.Steps.Single(s => s.RequirementArtifactId == fr.Id && s.Kind == "AcceptanceCriteria");
        Assert.Equal(new[] { "US-981", "US-982" }, step.TargetCodes);

        // The AI answers for the first story, then fails.
        await Assert.ThrowsAnyAsync<Exception>(() =>
            Incremental(new ScriptedAiChatClient(CriteriaResponse)).ExecuteStepAsync(_v2.Id, new SrsIncrementalStepRequest(step.Key, step.Token, true)));
        int CriteriaOf(Artifact story) => Links.Count(l => l.TargetArtifactId == story.Id && l.RelationshipType == RelationshipType.DerivedFrom
                                                          && AllArtifacts.Single(a => a.Id == l.SourceArtifactId).ArtifactType == ArtifactType.AcceptanceCriterion);
        Assert.Equal((1, 0), (CriteriaOf(first), CriteriaOf(second)));

        var retryPlan = (await Incremental(new ScriptedAiChatClient()).PreviewAsync(_v2.Id))!;
        var retry = retryPlan.Steps.Single(s => s.Key == step.Key);
        Assert.Equal(new[] { "US-982" }, retry.TargetCodes);
        var ai = new ScriptedAiChatClient(CriteriaResponse);
        await Incremental(ai).ExecuteStepAsync(_v2.Id, new SrsIncrementalStepRequest(retry.Key, retry.Token, true));

        Assert.Single(ai.Prompts); // only the story still missing its criteria
        Assert.Equal((1, 1), (CriteriaOf(first), CriteriaOf(second)));
        Assert.DoesNotContain((await Incremental(new ScriptedAiChatClient()).PreviewAsync(_v2.Id))!.Steps, s => s.Key == step.Key);
    }

    [Fact]
    public async Task Generation_never_changes_existing_artifacts_links_or_approvals_and_approves_nothing()
    {
        var comparison = await ComparedAsync();
        var d = AddDownstream();
        Approve(d.Fr);
        var newFr = await AcceptAndApproveAsync(comparison, "RO-01");
        var revised = await AcceptAndApproveAsync(comparison, "GUI-PG-01");
        var existing = AllArtifacts.ToList();
        var before = Snapshot(existing);
        var linksBefore = Links.Select(l => l.Id).ToHashSet();
        var reviewsBefore = InMemoryAiReapDb.Rows(_db.ArtifactReviews).Count;
        var noticesBefore = InMemoryAiReapDb.Rows(_db.ArtifactImpactNotices).Select(n => (n.Id, n.AcknowledgedAt)).ToList();

        var plan = (await Incremental(new ScriptedAiChatClient()).PreviewAsync(_v2.Id))!;
        var calls = 0;
        foreach (var step in plan.Steps)
        {
            var ai = new ScriptedAiChatClient(step.Kind switch { "UserStories" => StoryResponse(newFr), "AcceptanceCriteria" => CriteriaResponse, _ => TestResponse });
            await Incremental(ai).ExecuteStepAsync(_v2.Id, new SrsIncrementalStepRequest(step.Key, step.Token, true));
            calls += ai.Prompts.Count;
        }

        Assert.Equal(4, calls);
        Assert.Equal(before, Snapshot(AllArtifacts.Where(a => existing.Any(e => e.Id == a.Id))));     // nothing existing changed
        Assert.Subset(Links.Select(l => l.Id).ToHashSet(), linksBefore);                               // every link kept
        Assert.Equal(reviewsBefore, InMemoryAiReapDb.Rows(_db.ArtifactReviews).Count);                 // no approval recorded
        Assert.Equal(noticesBefore, InMemoryAiReapDb.Rows(_db.ArtifactImpactNotices).Select(n => (n.Id, n.AcknowledgedAt)).ToList());
        var generated = AllArtifacts.Where(a => existing.All(e => e.Id != a.Id)).ToList();
        Assert.Equal(4, generated.Count); // a story, its criterion, a test for the new FR, a test for the revision
        Assert.All(generated, a => Assert.Equal((ArtifactStatus.AiGenerated, (int?)null), (a.Status, a.ApprovedVersion)));
        Assert.Contains(Links, l => l.SourceArtifactId == revised.Id && l.RelationshipType == RelationshipType.TestedBy && generated.Any(g => g.Id == l.TargetArtifactId));
        Assert.Contains(Links, l => l.SourceArtifactId == revised.Id && l.TargetArtifactId == d.Test.Id); // the old test stays linked
        Assert.Empty((await Incremental(new ScriptedAiChatClient()).PreviewAsync(_v2.Id))!.Steps);   // complete: nothing left

        // Approval separation is unchanged: the BA who accepted the revision still cannot approve a later proposal of it, and
        // the generated story goes through the normal review.
        var story = generated.Single(a => a.ArtifactType == ArtifactType.UserStory);
        Assert.Equal(newFr.Id, Links.Single(l => l.SourceArtifactId == story.Id && l.RelationshipType == RelationshipType.DerivedFrom).TargetArtifactId);
    }

    [Fact]
    public async Task A_requirement_edited_after_its_approval_or_retired_since_the_preview_is_not_generated_for()
    {
        var comparison = await ComparedAsync();
        var fr = await AcceptAndApproveAsync(comparison, "RO-01");
        var plan = (await Incremental(new ScriptedAiChatClient()).PreviewAsync(_v2.Id))!;
        var step = plan.Steps.Single(s => s.RequirementArtifactId == fr.Id && s.Kind == "UserStories");

        // Edited after approval: a new version, back under review (as ArtifactService does for an approved edit).
        fr.CurrentVersion++;
        fr.Status = ArtifactStatus.UnderReview;

        var noAi = new ScriptedAiChatClient();
        var refused = await Assert.ThrowsAsync<ConflictException>(() =>
            Incremental(noAi).ExecuteStepAsync(_v2.Id, new SrsIncrementalStepRequest(step.Key, step.Token, true)));
        Assert.Contains("no longer eligible", refused.Message);
        Assert.Contains("edited after its approval", (await Incremental(noAi).PreviewAsync(_v2.Id))!.Excluded.Single(x => x.ArtifactId == fr.Id).Reason);

        fr.Status = ArtifactStatus.Retired;
        Assert.Empty((await Incremental(noAi).PreviewAsync(_v2.Id))!.Steps.Where(s => s.RequirementArtifactId == fr.Id));
        Assert.Empty(noAi.Prompts);
        Assert.DoesNotContain(AllArtifacts, a => a.ArtifactType == ArtifactType.UserStory);
    }

    // ==== decision 3: a new version during an unresolved review ======================================================

    [Fact]
    public async Task A_new_version_can_be_uploaded_during_review_but_is_not_compared_until_the_earlier_decisions_are_made()
    {
        var comparison = await ComparedAsync();
        await DecideAsync(_ba, ById(comparison, "RO-01"), Decide(SrsChangeDecisionKind.Reject, "No."));
        var decisionsBefore = Decisions.Count;
        var statusesBefore = Changes.Select(c => (c.Id, c.ReviewStatus)).OrderBy(c => c.Id).ToList();

        // Uploading is allowed.
        var document = await Versions().UploadVersionAsync(_v1.Id, "SRS V3 (fixture).txt", V2Text + "\nNote: minor wording.", original: null);
        var v3 = Sources.Single(s => s.VersionNumber == 3);
        Assert.Equal(SrsVersionStatus.Uploaded, v3.ProcessingStatus);
        Assert.Equal(9, document.ComparisonBlockers.Count);
        Assert.All(document.ComparisonBlockers, b => Assert.Equal((2, SrsComparisonGate.WaitingForBusinessAnalyst), (b.VersionNumber, b.WaitingFor)));
        Assert.Contains(document.ComparisonBlockers, b => b.Label == "GUI-RP-09" && b.Action.StartsWith("Accept, reject or request a modification of the removed requirement"));

        // Comparing it is refused before anything is claimed or extracted: no AI call.
        var noAi = new ScriptedAiChatClient();
        var blocked = await Assert.ThrowsAsync<SrsComparisonBlockedException>(() => Processing(noAi).ProcessAsync(v3.Id));
        Assert.Empty(noAi.Prompts);
        Assert.Equal(9, blocked.Blockers.Count);
        Assert.Contains("Version 3 cannot be compared yet", blocked.Message);
        Assert.Contains("version 2: 9 decisions for a Business Analyst", blocked.Message);
        Assert.Contains("never closed automatically", blocked.Message);
        Assert.Equal(SrsVersionStatus.Uploaded, v3.ProcessingStatus);

        // Nothing was superseded or decided by the system.
        Assert.Equal(decisionsBefore, Decisions.Count);
        Assert.Equal(statusesBefore, Changes.Select(c => (c.Id, c.ReviewStatus)).OrderBy(c => c.Id).ToList());
        Assert.DoesNotContain(Changes, c => c.ReviewStatus == ChangeReviewStatus.Superseded);
    }

    [Fact]
    public async Task The_comparison_waits_for_reviewer_approvals_too_and_runs_once_every_earlier_decision_is_made()
    {
        var comparison = await ComparedAsync();
        foreach (var change in comparison.Changes.Where(c => c.DecisionRequired && c.LatestOriginalId != "RO-01"))
        {
            await DecideAsync(_ba, change, Decide(SrsChangeDecisionKind.Reject, "Not taken."));
        }

        var accepted = (await DecideAsync(_ba, ById(comparison, "RO-01"), Decide(SrsChangeDecisionKind.Accept)))!;
        await Versions().UploadVersionAsync(_v1.Id, "SRS V3 (fixture).txt", V2Text + "\nNote: minor wording.", original: null);
        var v3 = Sources.Single(s => s.VersionNumber == 3);

        // Every BA decision made; the draft still waits for a reviewer.
        var blocked = await Assert.ThrowsAsync<SrsComparisonBlockedException>(() => Processing(new ScriptedAiChatClient()).ProcessAsync(v3.Id));
        var blocker = Assert.Single(blocked.Blockers);
        Assert.Equal((SrsComparisonGate.WaitingForReviewer, "awaitingApproval", accepted.Decision.ResultArtifactCode), (blocker.WaitingFor, blocker.Outcome, blocker.ResultCode));
        Assert.StartsWith($"Approve or reject the draft {accepted.Decision.ResultArtifactCode}", blocker.Action);
        Assert.Contains("1 approval for a Reviewer", blocked.Message);

        var draft = AllArtifacts.Single(a => a.Id == accepted.Decision.ResultArtifactId);
        await Artifacts(_ba).UpdateStatusAsync(draft.Id, new UpdateArtifactStatusRequest(ArtifactStatus.UnderReview, null));
        await Artifacts(_reviewer).UpdateStatusAsync(draft.Id, new UpdateArtifactStatusRequest(ArtifactStatus.Approved, null, draft.CurrentVersion));
        Assert.Empty((await Versions().GetVersionsAsync(_v1.Id))!.ComparisonBlockers);

        var v3Comparison = await Processing().ProcessAsync(v3.Id);
        Assert.Equal(SrsVersionStatus.Processed, v3Comparison.Status);
        Assert.DoesNotContain(Changes, c => c.ReviewStatus == ChangeReviewStatus.Superseded);
        var versions = (await Versions().GetVersionsAsync(_v1.Id))!;
        Assert.Equal((3, 2), (versions.LatestComparedVersionNumber, versions.ActiveBaselineVersionNumber)); // V2's review is complete
    }

    [Fact]
    public async Task A_reworded_but_unchanged_requirement_needs_no_decision_and_keeps_its_approved_wording_and_history()
    {
        await Generator(V1Response).GenerateAsync(_v1.Id);
        var reworded = ArtifactWithId("GUI-SH-02");
        Approve(reworded);
        var before = Snapshot([reworded]);
        var versionsBefore = InMemoryAiReapDb.Rows(_db.ArtifactVersions).Count(v => v.ArtifactId == reworded.Id);
        await Versions().UploadVersionAsync(_v1.Id, "SRS Nurse Route V2 (fixture).txt", V2Text, original: null);
        _v2 = Sources.Single(s => s.VersionNumber == 2);

        var comparison = await Processing().ProcessAsync(_v2.Id);

        var change = ById(comparison, "GUI-SH-02");
        Assert.Equal((RequirementChangeKind.Unchanged, true, false, ChangeReviewStatus.NotRequired), (change.Kind, change.Reworded, change.DecisionRequired, change.ReviewStatus));
        Assert.Empty(change.AllowedDecisions);
        Assert.Equal(before, Snapshot([reworded]));
        Assert.Equal(versionsBefore, InMemoryAiReapDb.Rows(_db.ArtifactVersions).Count(v => v.ArtifactId == reworded.Id));
        Assert.Empty((await Incremental(new ScriptedAiChatClient()).PreviewAsync(_v2.Id))!.Steps);
    }
}
