using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Common;
using AiReap.Application.Lifecycle;
using AiReap.Application.RequirementSources;
using AiReap.Application.Traceability;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using AiReap.Tests.SrsEval;
using Xunit;

namespace AiReap.Tests;

// ADR-004 phase 3 - the Retired artifact status, audited across the places that decide what is "active": a retired
// requirement is out of every active scope (as a rejected one is), its links and history stay, nothing new is linked to it,
// and no human status change reaches or leaves it. Offline: InMemoryAiReapDb, no AI call. The full retirement workflow
// (proposal, reviewer approval, separation of duties) is SrsChangeReviewTests.
[Trait("Category", "SrsVersions")]
public class RetiredStatusTests
{
    private readonly InMemoryAiReapDb _db = new();
    private readonly Guid _projectId = Guid.NewGuid();

    private Artifact Add(ArtifactType type, string code, ArtifactStatus status = ArtifactStatus.Approved)
    {
        var artifact = new Artifact
        {
            Id = Guid.NewGuid(), ProjectId = _projectId, ArtifactType = type, Code = code, Title = code, Status = status,
            Origin = ArtifactOrigin.Ai, DataJson = "{}", CurrentVersion = 1, CreatedByUserId = "u", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        _db.Artifacts.Add(artifact);
        return artifact;
    }

    private void Link(Artifact from, Artifact to, RelationshipType type) => _db.ArtifactRelationships.Add(new ArtifactRelationship
    {
        Id = Guid.NewGuid(), SourceArtifactId = from.Id, TargetArtifactId = to.Id, RelationshipType = type, CreatedAt = DateTime.UtcNow
    });

    private TraceabilityService Traceability() => new(_db, new AllowAllProjectAccess(), new OfflineCurrentUser());

    [Fact]
    public void Retired_is_inactive_final_and_reached_by_no_human_transition()
    {
        Assert.Equal(7, (int)ArtifactStatus.Retired); // stored as int: appended, existing values unchanged
        Assert.True(ArtifactStatusTransitions.IsInactive(ArtifactStatus.Retired));
        Assert.True(ArtifactStatusTransitions.IsInactive(ArtifactStatus.Rejected));
        Assert.False(ArtifactStatusTransitions.IsApprovedOrLater(ArtifactStatus.Retired));
        Assert.Empty(ArtifactStatusTransitions.AllowedHumanTargets(ArtifactStatus.Retired));
        Assert.False(ArtifactStatusTransitions.CanRetire(ArtifactStatus.Retired));
        Assert.False(ArtifactStatusTransitions.CanRetire(ArtifactStatus.Rejected));
        foreach (var status in Enum.GetValues<ArtifactStatus>().Where(s => !ArtifactStatusTransitions.IsInactive(s)))
        {
            Assert.True(ArtifactStatusTransitions.CanRetire(status));
            Assert.False(ArtifactStatusTransitions.CanHumanTransition(status, ArtifactStatus.Retired));
            Assert.False(ArtifactStatusTransitions.CanSystemPromote(ArtifactStatus.Retired, status));
        }
    }

    [Fact]
    public async Task A_retired_requirement_keeps_its_matrix_row_and_links_marked_retired_and_nothing_new_is_linked_to_it()
    {
        var live = Add(ArtifactType.FunctionalRequirement, "FR-001");
        var retired = Add(ArtifactType.FunctionalRequirement, "FR-002", ArtifactStatus.Retired);
        var story = Add(ArtifactType.UserStory, "US-001");
        Link(story, retired, RelationshipType.DerivedFrom);
        var orphan = Add(ArtifactType.UserStory, "US-002");

        var matrix = await Traceability().GetMatrixAsync(_projectId);

        Assert.False(Assert.Single(matrix, r => r.FunctionalRequirementId == live.Id).Retired);
        var row = Assert.Single(matrix, r => r.FunctionalRequirementId == retired.Id);
        Assert.True(row.Retired);
        Assert.Equal("US-001", Assert.Single(row.UserStories).Code); // its trace is history, kept
        // Work traced only to a retired requirement is reported as a gap (as for a rejected one): it needs a person's attention.
        var orphans = (await Traceability().GetGapsAsync(_projectId)).Orphans.Select(o => o.Code).ToList();
        Assert.Contains("US-001", orphans);
        Assert.DoesNotContain("FR-002", orphans);
        Assert.Single(InMemoryAiReapDb.Rows(_db.ArtifactRelationships)); // kept
        Assert.Contains("retired", (await Assert.ThrowsAsync<ConflictException>(() => Traceability().LinkToRequirementAsync(orphan.Id, retired.Id))).Message);
        var retiredStory = Add(ArtifactType.UserStory, "US-003", ArtifactStatus.Retired);
        Assert.Contains("retired", (await Assert.ThrowsAsync<ConflictException>(() => Traceability().LinkToRequirementAsync(retiredStory.Id, live.Id))).Message);
    }

    [Fact]
    public void A_retired_requirement_is_never_a_generation_input()
    {
        Assert.False(GenerationInputs.IsEligible(Add(ArtifactType.FunctionalRequirement, "FR-003", ArtifactStatus.Retired)));
        Assert.True(GenerationInputs.IsEligible(Add(ArtifactType.FunctionalRequirement, "FR-004")));
    }

    [Fact]
    public void The_comparison_never_matches_or_removes_a_retired_requirement()
    {
        static BaselineRequirement Existing(string code, string id, ArtifactStatus status) =>
            new(Guid.NewGuid(), code, ArtifactType.FunctionalRequirement, status, id, [id], code, "The planner shall export the weekly route report.",
                null, InDocument: true, SrsStated: true);

        var retired = Existing("FR-010", "GUI-RP-09", ArtifactStatus.Retired);
        var stated = new ComparedStagedItem(Guid.NewGuid(), StagedRequirementKind.Functional, "GUI-RP-09", "Export", "The planner shall export the weekly route report.");

        // Stated again in a later version: a new requirement to review, never silently the retired one.
        Assert.Equal(RequirementChangeKind.New, Assert.Single(SrsRequirementComparer.Compare([stated], [retired])).Kind);
        // Absent from a later version: not "removed" again.
        Assert.Empty(SrsRequirementComparer.Compare([], [retired]));
    }

    private sealed class NoRoles : IUserRoleDirectory
    {
        public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetActiveUserRolesAsync(IReadOnlyCollection<string> userIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>(new Dictionary<string, IReadOnlyList<string>>());

        public Task<IReadOnlyList<string>> GetActiveUsersInRoleAsync(string role, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    [Fact]
    public async Task Lifecycle_gates_count_a_retired_requirement_as_neither_pending_nor_approved()
    {
        _db.Projects.Add(new Project { Id = _projectId, Name = "P", CreatedByUserId = "u" });
        Add(ArtifactType.FunctionalRequirement, "FR-005");
        Add(ArtifactType.FunctionalRequirement, "FR-006", ArtifactStatus.Retired);

        var evidence = await new LifecycleEvidenceService(_db, new NoRoles(), new OfflineCurrentUser()).GetAsync(_projectId);

        // The approval check is over active requirements only: the retired one is not "still needing approval".
        var check = evidence.SelectMany(s => s.Checks).First(c => c.Detail.Contains("functional requirements"));
        Assert.True(check.Passed, check.Detail);
        Assert.Contains("All 1 functional requirements approved", check.Detail);
    }
}
