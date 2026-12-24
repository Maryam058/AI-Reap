using Xunit;
using AiReap.Application.Artifacts;
using AiReap.Application.Lifecycle;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;

namespace AiReap.Tests;

// Acceptance criteria the SRS states (ArtifactType.RequirementAcceptanceCriterion) count as an FR's acceptance
// criteria in the lifecycle story-chain checks (Analysis "analysis.chain", Testing "testing.fully-traced"),
// by the same rule as the "Generate Missing Acceptance Criteria" planner (web/src/lib/bulkAcceptanceCriteria.ts):
// not rejected or retired, and its CoversSourceIds include one of the FR's SourceIds. The user story stays required.
public class StatedCriteriaCoverageTests
{
    private static readonly Guid SourceId = Guid.NewGuid();

    private static Artifact Make(ArtifactType type, string code, string json = "{}", ArtifactStatus status = ArtifactStatus.Approved) => new()
    {
        Id = Guid.NewGuid(),
        ProjectId = Guid.Empty,
        ArtifactType = type,
        Code = code,
        Title = code,
        Status = status,
        RequirementSourceId = SourceId,
        DataJson = json
    };

    private static Artifact Fr(string code, params string[] sourceIds) =>
        Make(ArtifactType.FunctionalRequirement, code, $"{{\"sourceIds\":[{string.Join(",", sourceIds.Select(i => $"\"{i}\""))}]}}");

    private static Artifact Stated(string code, ArtifactStatus status, params string[] covers) =>
        Make(ArtifactType.RequirementAcceptanceCriterion, code,
            $"{{\"provenance\":\"srs\",\"coversSourceIds\":[{string.Join(",", covers.Select(i => $"\"{i}\""))}]}}", status);

    private static ArtifactRelationship Link(Artifact source, Artifact target, RelationshipType type = RelationshipType.DerivedFrom) =>
        new() { Id = Guid.NewGuid(), SourceArtifactId = source.Id, TargetArtifactId = target.Id, RelationshipType = type };

    // ---- the shared rule ------------------------------------------------------------------------------

    [Fact]
    public void Covers_counts_a_stated_criterion_whose_covers_include_the_frs_source_id()
    {
        var fr = Fr("FR-001", "GUI-SH-01");
        Assert.True(StatedCriteriaCoverage.Covers(fr, [Stated("RAC-001", ArtifactStatus.Approved, "GUI-SH-01", "GUI-SH-02")]));
        // Not yet approved still counts (the planner counts any not-rejected criterion); case and spaces are ignored.
        Assert.True(StatedCriteriaCoverage.Covers(fr, [Stated("RAC-002", ArtifactStatus.Draft, " gui-sh-01 ")]));
    }

    [Theory]
    [InlineData(ArtifactStatus.Rejected)]
    [InlineData(ArtifactStatus.Retired)]
    public void Covers_ignores_rejected_and_retired_stated_criteria(ArtifactStatus status)
    {
        var fr = Fr("FR-001", "GUI-SH-01");
        Assert.False(StatedCriteriaCoverage.Covers(fr, [Stated("RAC-001", status, "GUI-SH-01")]));
        Assert.Empty(StatedCriteriaCoverage.CoveredSourceIds([Stated("RAC-001", status, "GUI-SH-01")]));
    }

    [Fact]
    public void Covers_is_false_for_other_ids_other_types_no_source_ids_or_unreadable_payloads()
    {
        var fr = Fr("FR-001", "GUI-SH-01");
        Assert.False(StatedCriteriaCoverage.Covers(fr, [Stated("RAC-001", ArtifactStatus.Approved, "GUI-SH-02")]));
        // A user-story criterion is never "stated" coverage, whatever its payload says.
        Assert.False(StatedCriteriaCoverage.Covers(fr, [Make(ArtifactType.AcceptanceCriterion, "AC-001", "{\"coversSourceIds\":[\"GUI-SH-01\"]}")]));
        // An FR without source IDs (a derived or accepted-suggestion FR) is never covered this way.
        Assert.False(StatedCriteriaCoverage.Covers(Fr("FR-047"), [Stated("RAC-001", ArtifactStatus.Approved, "GUI-SH-01")]));
        Assert.False(StatedCriteriaCoverage.Covers(fr, [Make(ArtifactType.RequirementAcceptanceCriterion, "RAC-009", "not json")]));
        Assert.False(StatedCriteriaCoverage.Covers(Make(ArtifactType.FunctionalRequirement, "FR-009", "not json"),
            [Stated("RAC-001", ArtifactStatus.Approved, "GUI-SH-01")]));
    }

    // ---- Analysis exit check: every FR has a story and acceptance criteria -----------------------------

    private static CheckEvidence StoryChain(List<Artifact> frs, List<Artifact> stories, List<Artifact> criteria,
        List<Artifact> stated, List<ArtifactRelationship> links) =>
        LifecycleEvidenceService.Chain(ExitCheckKeys.StoryChain, "chain", frs, stories, criteria,
            StatedCriteriaCoverage.CoveredSourceIds(stated), [], [], [], links, full: false, _ => true);

    [Fact]
    public void Analysis_chain_passes_when_an_frs_only_criteria_are_stated_in_the_srs()
    {
        var srsCovered = Fr("FR-001", "GUI-SH-01");
        var storyCovered = Fr("FR-006", "GUI-SH-06");
        var s1 = Make(ArtifactType.UserStory, "US-001");
        var s6 = Make(ArtifactType.UserStory, "US-006");
        var ac = Make(ArtifactType.AcceptanceCriterion, "AC-001");

        var result = StoryChain([srsCovered, storyCovered], [s1, s6], [ac],
            [Stated("RAC-001", ArtifactStatus.Approved, "GUI-SH-01")],
            [Link(s1, srsCovered), Link(s6, storyCovered), Link(ac, s6)]);

        Assert.True(result.Check.Passed, result.Check.Detail);
        Assert.Empty(result.Blockers);
    }

    [Theory]
    [InlineData(ArtifactStatus.Rejected)]
    [InlineData(ArtifactStatus.Retired)]
    public void Analysis_chain_still_reports_no_criteria_when_the_only_stated_criterion_is_rejected_or_retired(ArtifactStatus status)
    {
        var fr = Fr("FR-001", "GUI-SH-01");
        var story = Make(ArtifactType.UserStory, "US-001");

        var result = StoryChain([fr], [story], [], [Stated("RAC-001", status, "GUI-SH-01")], [Link(story, fr)]);

        Assert.False(result.Check.Passed);
        var blocker = Assert.Single(result.Blockers);
        Assert.Equal(BlockerReasons.NoCriteria, blocker.Reason);
        Assert.Contains("FR-001 (no acceptance criteria)", result.Check.Detail);
    }

    [Fact]
    public void Analysis_chain_still_requires_a_user_story_when_the_srs_states_criteria()
    {
        var fr = Fr("FR-001", "GUI-SH-01");

        var result = StoryChain([fr], [], [], [Stated("RAC-001", ArtifactStatus.Approved, "GUI-SH-01")], []);

        Assert.False(result.Check.Passed);
        Assert.Equal(BlockerReasons.NoStory, Assert.Single(result.Blockers).Reason);
        Assert.Contains("FR-001 (no user story)", result.Check.Detail);
    }

    [Fact]
    public void Analysis_chain_reports_no_criteria_when_the_stated_criterion_covers_other_ids()
    {
        var fr = Fr("FR-001", "GUI-SH-01");
        var story = Make(ArtifactType.UserStory, "US-001");

        var result = StoryChain([fr], [story], [], [Stated("RAC-001", ArtifactStatus.Approved, "GUI-SH-02")], [Link(story, fr)]);

        Assert.False(result.Check.Passed);
        Assert.Equal(BlockerReasons.NoCriteria, Assert.Single(result.Blockers).Reason);
    }

    // ---- Testing exit check: every approved FR fully traced -------------------------------------------

    private static (CheckEvidence Result, Artifact Fr) FullyTraced(ArtifactStatus statedStatus)
    {
        var fr = Fr("FR-001", "GUI-SH-01");
        var story = Make(ArtifactType.UserStory, "US-001");
        var design = Make(ArtifactType.DesignArtifact, "DES-001");
        var task = Make(ArtifactType.ImplementationTask, "TASK-001");
        var test = Make(ArtifactType.TestCase, "TC-001");
        var links = new List<ArtifactRelationship>
        {
            Link(story, fr),
            Link(task, fr, RelationshipType.Implements),
            Link(fr, test, RelationshipType.TestedBy)
        };
        var result = LifecycleEvidenceService.Chain(ExitCheckKeys.FullyTraced, "traced", [fr], [story], [],
            StatedCriteriaCoverage.CoveredSourceIds([Stated("RAC-001", statedStatus, "GUI-SH-01")]),
            [design], [task], [test], links, full: true, _ => true);
        return (result, fr);
    }

    [Fact]
    public void Fully_traced_passes_when_the_frs_criteria_are_stated_in_the_srs()
    {
        var (result, _) = FullyTraced(ArtifactStatus.Approved);
        Assert.True(result.Check.Passed, result.Check.Detail);
    }

    [Theory]
    [InlineData(ArtifactStatus.Rejected)]
    [InlineData(ArtifactStatus.Retired)]
    public void Fully_traced_reports_missing_criteria_when_the_stated_criterion_is_rejected_or_retired(ArtifactStatus status)
    {
        var (result, _) = FullyTraced(status);
        Assert.False(result.Check.Passed);
        Assert.Equal(BlockerReasons.TraceGaps, Assert.Single(result.Blockers).Reason);
        Assert.Contains("FR-001 (no acceptance criteria)", result.Check.Detail);
    }
}
