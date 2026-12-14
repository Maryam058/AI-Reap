using System.Text.Json;
using System.Text.Json.Nodes;
using AiReap.Api.Controllers;
using AiReap.Api.ErrorHandling;
using AiReap.Application.Ai;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Application.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using AiReap.Tests.SrsEval;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AiReap.Tests;

// Requirement-level generation (Analysis card "Generate User Story / Acceptance Criteria", the bulk acceptance-criteria
// run and the SRS V2 step-by-step generation all call these two service methods) under simultaneous requests, plus the
// refusals of POST api/artifacts/{id}/generate-user-stories.
//
// The race: a request checks "still missing?", then waits seconds for the AI; a second request (another tab, a
// teammate) passes the same check meanwhile. Reproduced deterministically: the first request's AI call is held, the
// second runs to the end and saves, then the first is released. Its save re-checks under the generation lock
// (ArtifactPersistence.SaveAsync with GenerationLocks) and must save nothing. The two AI responses are worded
// differently, so the fingerprint de-duplication cannot hide a missing lock. Offline: InMemoryAiReapDb, no AI provider,
// no SQL Server (the SQL Server half of the lock: GenerationLockSqlTests).
public class RequirementGenerationConcurrencyTests
{
    private readonly InMemoryAiReapDb _db = new();
    private readonly Project _project = new() { Id = Guid.NewGuid(), Name = "Concurrency synthetic project", CreatedByUserId = "phase0-offline-user" };
    private readonly RequirementSource _source;
    private readonly Artifact _fr;

    public RequirementGenerationConcurrencyTests()
    {
        _source = new RequirementSource
        {
            Id = Guid.NewGuid(), ProjectId = _project.Id, SourceType = RequirementSourceType.Paste,
            RawText = "FR-001 The receptionist books a consultation room for a patient.", CreatedByUserId = "phase0-offline-user"
        };
        _db.Projects.Add(_project);
        _db.RequirementSources.Add(_source);
        _fr = Add(ArtifactType.FunctionalRequirement, "FR-001", "Book a consultation room",
            JsonSerializer.Serialize(new FunctionalRequirementPayload { Actor = "Receptionist", ExpectedResult = "The room is booked" }));
    }

    // ---- fixture ------------------------------------------------------------------------------------------------

    private Artifact Add(ArtifactType type, string code, string title, string dataJson, ArtifactStatus status = ArtifactStatus.AiGenerated)
    {
        var artifact = new Artifact
        {
            Id = Guid.NewGuid(), ProjectId = _project.Id, ArtifactType = type, Code = code, Title = title, Status = status,
            Origin = ArtifactOrigin.Ai, RequirementSourceId = _source.Id, DataJson = dataJson, CurrentVersion = 1,
            CreatedByUserId = "phase0-offline-user", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        _db.Artifacts.Add(artifact);
        return artifact;
    }

    private Artifact AddStory(string code, ArtifactStatus status = ArtifactStatus.AiGenerated)
    {
        var story = Add(ArtifactType.UserStory, code, $"Story {code}",
            JsonSerializer.Serialize(new UserStoryPayload { Persona = "Receptionist", ValueStatement = "so that rooms are not double booked" }), status);
        Link(story, _fr);
        return story;
    }

    private void Link(Artifact child, Artifact parent) => _db.ArtifactRelationships.Add(new ArtifactRelationship
    {
        Id = Guid.NewGuid(), SourceArtifactId = child.Id, TargetArtifactId = parent.Id, RelationshipType = RelationshipType.DerivedFrom, CreatedAt = DateTime.UtcNow
    });

    private List<Artifact> ChildrenOf(Artifact parent, ArtifactType type)
    {
        var ids = InMemoryAiReapDb.Rows(_db.ArtifactRelationships)
            .Where(r => r.TargetArtifactId == parent.Id && r.RelationshipType == RelationshipType.DerivedFrom)
            .Select(r => r.SourceArtifactId).ToHashSet();
        return InMemoryAiReapDb.Rows(_db.Artifacts).Where(a => ids.Contains(a.Id) && a.ArtifactType == type).ToList();
    }

    private List<AIExecution> Executions(string operation) => InMemoryAiReapDb.Rows(_db.AIExecutions).Where(e => e.OperationType == operation).ToList();

    private UserStoryService Stories(IAiChatClient ai, IProjectAccessService? access = null) =>
        new(ai, _db, new OfflineCurrentUser(), access ?? new AllowAllProjectAccess(), NullLogger<UserStoryService>.Instance);

    private static string StoryJson(string title) => new JsonObject
    {
        ["userStories"] = new JsonArray(new JsonObject
        {
            ["title"] = title, ["persona"] = "Receptionist", ["valueStatement"] = $"so that {title.ToLowerInvariant()}", ["priority"] = "High",
            ["relatedRequirementCodes"] = new JsonArray("FR-001")
        })
    }.ToJsonString();

    // A whole-source response: each story with the requirement codes it cites.
    private static string SourceStoriesJson(params (string Title, string[] Codes)[] stories) => new JsonObject
    {
        ["userStories"] = new JsonArray(stories.Select(s => (JsonNode)new JsonObject
        {
            ["title"] = s.Title, ["persona"] = "Receptionist", ["valueStatement"] = $"so that {s.Title.ToLowerInvariant()}", ["priority"] = "High",
            ["relatedRequirementCodes"] = new JsonArray(s.Codes.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray())
        }).ToArray())
    }.ToJsonString();

    private Artifact AddSecondRequirement() => Add(ArtifactType.FunctionalRequirement, "FR-002", "Prevent overlapping bookings",
        JsonSerializer.Serialize(new FunctionalRequirementPayload { Actor = "Receptionist", ExpectedResult = "Overlaps are refused" }));

    private static string CriteriaJson(string then) => new JsonObject
    {
        ["acceptanceCriteria"] = new JsonArray(new JsonObject
        {
            ["title"] = then, ["given"] = "a free room", ["when"] = "the receptionist books it", ["then"] = then, ["kind"] = "positive"
        })
    }.ToJsonString();

    // The first AI call waits until the test releases it; later calls answer at once. Call n answers responses[n-1].
    private sealed class HeldFirstCallAi(params string[] responses) : IAiChatClient
    {
        private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public string ModelName => "held-offline";
        public int Calls => _calls;
        public Task FirstCallArrived => _arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        public void Release() => _release.TrySetResult();

        public async Task<string> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default)
        {
            var n = Interlocked.Increment(ref _calls);
            if (n == 1)
            {
                _arrived.TrySetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }

            return responses[n - 1];
        }
    }

    private sealed class NotAMember : IProjectAccessService
    {
        public Task<bool> IsMemberAsync(Guid projectId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task EnsureMemberAsync(Guid projectId, CancellationToken cancellationToken = default) => throw new ProjectAccessDeniedException(projectId);
    }

    // ---- simultaneous requests ------------------------------------------------------------------------------------

    [Fact]
    public async Task Two_simultaneous_story_requests_for_one_requirement_save_one_set_and_the_later_save_adds_nothing()
    {
        var ai = new HeldFirstCallAi(StoryJson("Book a room for a patient"), StoryJson("Reserve a consultation room"));

        var tab1 = Stories(ai).GenerateStoriesForRequirementAsync(_fr.Id);   // passes the check, then waits on the AI
        await ai.FirstCallArrived;
        var tab2 = await Stories(ai).GenerateStoriesForRequirementAsync(_fr.Id);   // the same check passes: nothing saved yet
        ai.Release();
        var tab1Result = await tab1;

        var story = Assert.Single(ChildrenOf(_fr, ArtifactType.UserStory));       // one set, linked to the requirement
        Assert.Equal(story.Id, Assert.Single(tab2!).Id);
        Assert.Empty(tab1Result!);                                                // the later save found it and added nothing
        Assert.Equal("Reserve a consultation room", story.Title);                 // tab 2's response (AI call 2), saved first
        Assert.Equal(2, ai.Calls);
        // Both AI calls are recorded; only one produced an artifact.
        Assert.Equal(new Guid?[] { story.Id, null }.Order(), Executions("UserStoryGeneration").Select(e => e.ProducedArtifactId).Order());
        Assert.False(GenerationLocks.IsInUse(GenerationLocks.UserStoriesFor(_fr.Id)));
    }

    [Fact]
    public async Task Two_simultaneous_criteria_requests_for_one_story_save_one_set_whether_card_bulk_or_V2_step()
    {
        // The card, the bulk run and the SRS V2 step all send GenerateAcceptanceCriteriaAsync(story, onlyIfMissing: true).
        var story = AddStory("US-001");
        var ai = new HeldFirstCallAi(CriteriaJson("The room shows as booked"), CriteriaJson("The booking is confirmed on screen"));

        var card = Stories(ai).GenerateAcceptanceCriteriaAsync(story.Id, onlyIfMissing: true);
        await ai.FirstCallArrived;
        var bulk = await Stories(ai).GenerateAcceptanceCriteriaAsync(story.Id, onlyIfMissing: true);
        ai.Release();
        var cardResult = await card;

        var criterion = Assert.Single(ChildrenOf(story, ArtifactType.AcceptanceCriterion));
        Assert.Equal(criterion.Id, Assert.Single(bulk!).Id);
        Assert.Empty(cardResult!);
        Assert.Equal(2, ai.Calls);
        Assert.Equal(new Guid?[] { criterion.Id, null }.Order(), Executions("AcceptanceCriteriaGeneration").Select(e => e.ProducedArtifactId).Order());
        Assert.False(GenerationLocks.IsInUse(GenerationLocks.AcceptanceCriteriaFor(story.Id)));
    }

    // ---- source-level "Generate user stories" beside requirement-level "Generate User Story" -------------------------

    [Fact]
    public async Task A_card_story_saved_during_a_whole_source_run_gets_no_second_story_and_requirements_still_missing_are_generated_for()
    {
        var fr2 = AddSecondRequirement();
        var ai = new HeldFirstCallAi(
            SourceStoriesJson(("Book a room at the desk", ["FR-001"]), ("Refuse an overlapping booking", ["FR-002"]), ("Book without overlaps", ["FR-001", "FR-002"])),
            StoryJson("Reserve a consultation room"));

        var wholeSource = Stories(ai).GenerateStoriesAsync(_source.Id);       // tab 1: no story anywhere yet; waits on the AI
        await ai.FirstCallArrived;
        var card = await Stories(ai).GenerateStoriesForRequirementAsync(_fr.Id);  // tab 2: FR-001's card saves its story
        ai.Release();
        var wholeSourceResult = await wholeSource;

        // FR-001 keeps exactly the card's story.
        var fr1Story = Assert.Single(ChildrenOf(_fr, ArtifactType.UserStory));
        Assert.Equal(Assert.Single(card!).Id, fr1Story.Id);
        // FR-002 genuinely needed stories: both stories citing it are saved, the shared one linked to FR-002 only.
        Assert.Equal(["Book without overlaps", "Refuse an overlapping booking"], ChildrenOf(fr2, ArtifactType.UserStory).Select(s => s.Title).Order());
        Assert.Equal(2, wholeSourceResult.Count);
        Assert.Equal(1, ((GeneratedArtifacts)wholeSourceResult).SkippedDuplicates);      // the FR-001-only story
        Assert.DoesNotContain(InMemoryAiReapDb.Rows(_db.Artifacts), a => a.Title == "Book a room at the desk");
        Assert.False(GenerationLocks.IsInUse(GenerationLocks.UserStoriesFor(_fr.Id)));
        Assert.False(GenerationLocks.IsInUse(GenerationLocks.UserStoriesFor(fr2.Id)));
    }

    [Fact]
    public async Task A_whole_source_run_saved_during_a_card_request_leaves_the_card_saving_nothing()
    {
        AddSecondRequirement();
        var ai = new HeldFirstCallAi(StoryJson("Reserve a consultation room"),
            SourceStoriesJson(("Book a room at the desk", ["FR-001"]), ("Refuse an overlapping booking", ["FR-002"])));

        var card = Stories(ai).GenerateStoriesForRequirementAsync(_fr.Id);
        await ai.FirstCallArrived;
        await Stories(ai).GenerateStoriesAsync(_source.Id);
        ai.Release();

        Assert.Empty((await card)!);
        Assert.Equal("Book a room at the desk", Assert.Single(ChildrenOf(_fr, ArtifactType.UserStory)).Title);
    }

    [Fact]
    public async Task Two_whole_source_runs_at_once_from_two_tabs_save_one_set_of_stories()
    {
        var fr2 = AddSecondRequirement();
        var ai = new HeldFirstCallAi(
            SourceStoriesJson(("Book a room at the desk", ["FR-001"]), ("Refuse an overlapping booking", ["FR-002"])),
            SourceStoriesJson(("Reserve a consultation room", ["FR-001"]), ("Block double bookings", ["FR-002"])));

        var tab1 = Stories(ai).GenerateStoriesAsync(_source.Id);
        await ai.FirstCallArrived;
        var tab2 = await Stories(ai).GenerateStoriesAsync(_source.Id);
        ai.Release();
        var tab1Result = await tab1;

        Assert.Equal(2, tab2.Count);
        Assert.Empty(tab1Result);
        Assert.Single(ChildrenOf(_fr, ArtifactType.UserStory));
        Assert.Single(ChildrenOf(fr2, ArtifactType.UserStory));
    }

    [Fact]
    public async Task Generate_again_on_the_whole_source_still_adds_stories_for_requirements_that_already_had_one()
    {
        // Intentional regeneration (after "Generate again?"): requirements with a story at the start are generated for as before.
        var fr2 = AddSecondRequirement();
        var existing = AddStory("US-001", ArtifactStatus.Approved);
        var ai = new ScriptedAiChatClient(SourceStoriesJson(("Book a room at the desk", ["FR-001"]), ("Refuse an overlapping booking", ["FR-002"])));

        var result = await Stories(ai).GenerateStoriesAsync(_source.Id);

        Assert.Equal(2, result.Count);
        Assert.Equal(2, ChildrenOf(_fr, ArtifactType.UserStory).Count);
        Assert.Single(ChildrenOf(fr2, ArtifactType.UserStory));
        Assert.Equal((ArtifactStatus.Approved, 1), (existing.Status, existing.CurrentVersion));   // untouched
    }

    [Fact]
    public async Task Lock_sets_taken_in_parallel_in_any_order_never_deadlock_and_exclude_each_other_on_shared_names()
    {
        var a = GenerationLocks.UserStoriesFor(Guid.NewGuid());
        var b = GenerationLocks.UserStoriesFor(Guid.NewGuid());
        var c = GenerationLocks.UserStoriesFor(Guid.NewGuid());
        var inside = 0;
        var maxInside = 0;
        async Task Save(string[] names) => await ArtifactPersistence.SaveAsync(new InMemoryAiReapDb(), names, async ct =>
        {
            InterlockedMax(ref maxInside, Interlocked.Increment(ref inside));
            await Task.Delay(5, ct);
            Interlocked.Decrement(ref inside);
        }, CancellationToken.None);

        // Every set shares `b`, listed in different orders: all must finish, one at a time.
        string[][] sets = [[a, b], [b, a], [c, b, a], [b, c], [a, c, b]];
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => Save(sets[i % sets.Length])))).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, maxInside);
        Assert.False(GenerationLocks.IsInUse(a) || GenerationLocks.IsInUse(b) || GenerationLocks.IsInUse(c));
    }

    [Fact]
    public async Task Many_parallel_saves_under_one_lock_never_overlap_and_different_targets_do_not_wait_for_each_other()
    {
        var resource = GenerationLocks.AcceptanceCriteriaFor(Guid.NewGuid());
        var inside = 0;
        var maxInside = 0;
        async Task Save() => await ArtifactPersistence.SaveAsync(new InMemoryAiReapDb(), resource, async ct =>
        {
            var now = Interlocked.Increment(ref inside);
            InterlockedMax(ref maxInside, now);
            await Task.Delay(15, ct);
            Interlocked.Decrement(ref inside);
        }, CancellationToken.None);

        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(Save)));
        Assert.Equal(1, maxInside);
        Assert.False(GenerationLocks.IsInUse(resource));

        // Another target's lock is independent: held here, a save for a different story still completes.
        using (await GenerationLocks.EnterAsync(resource, CancellationToken.None))
        {
            var other = ArtifactPersistence.SaveAsync(new InMemoryAiReapDb(), GenerationLocks.AcceptanceCriteriaFor(Guid.NewGuid()), _ => Task.CompletedTask, CancellationToken.None);
            await other.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    [Fact]
    public async Task A_failed_save_releases_the_lock_and_the_next_save_proceeds()
    {
        var resource = GenerationLocks.UserStoriesFor(Guid.NewGuid());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ArtifactPersistence.SaveAsync(new InMemoryAiReapDb(), resource, _ => throw new InvalidOperationException("prepare failed"), CancellationToken.None));
        Assert.False(GenerationLocks.IsInUse(resource));

        var db = new InMemoryAiReapDb { FailNextSave = new DbUpdateExceptionStandIn() };
        await Assert.ThrowsAsync<DbUpdateExceptionStandIn>(() => ArtifactPersistence.SaveAsync(db, resource, _ => Task.CompletedTask, CancellationToken.None));
        Assert.False(GenerationLocks.IsInUse(resource));

        var ran = false;
        await ArtifactPersistence.SaveAsync(new InMemoryAiReapDb(), resource, _ => { ran = true; return Task.CompletedTask; }, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(ran);
    }

    private sealed class DbUpdateExceptionStandIn() : Exception("save failed");

    [Fact]
    public async Task A_save_without_a_lock_name_is_unchanged_and_takes_no_lock()
    {
        var resource = GenerationLocks.UserStoriesFor(Guid.NewGuid());
        using (await GenerationLocks.EnterAsync(resource, CancellationToken.None))
        {
            // Every other generator saves without a name: it never waits for a generation lock.
            await ArtifactPersistence.SaveAsync(new InMemoryAiReapDb(), _ => Task.CompletedTask, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    // ---- refusals and the only-rejected-stories case -------------------------------------------------------------

    private static async Task<int> StatusOf(Exception refusal)
    {
        var services = new ServiceCollection();
        services.AddOptions();
        services.AddLogging();
        services.AddProblemDetails();
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Request.Path = "/api/artifacts/x/generate-user-stories";
        context.Response.Body = new MemoryStream();

        // In Program.cs order: project access first, then the application exceptions.
        IExceptionHandler[] handlers = [new ProjectAccessDeniedExceptionHandler(), new ApplicationExceptionHandler(NullLogger<ApplicationExceptionHandler>.Instance)];
        foreach (var handler in handlers)
        {
            if (await handler.TryHandleAsync(context, refusal, CancellationToken.None))
            {
                return context.Response.StatusCode;
            }
        }

        throw new InvalidOperationException($"No handler mapped {refusal.GetType().Name}.");
    }

    private ArtifactsController Controller(IUserStoryService stories) => new(null!, stories, null!, null!, null!)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };

    [Theory]
    [InlineData(ArtifactStatus.Rejected)]
    [InlineData(ArtifactStatus.Retired)]
    public async Task A_rejected_or_retired_requirement_is_refused_with_409_before_any_AI_call(ArtifactStatus status)
    {
        _fr.Status = status;
        var noAi = new ScriptedAiChatClient();   // throws on any call

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => Controller(Stories(noAi)).GenerateUserStoriesForRequirement(_fr.Id, default));

        Assert.Equal(StatusCodes.Status409Conflict, await StatusOf(refusal));
        Assert.Empty(noAi.Prompts);
        Assert.Empty(ChildrenOf(_fr, ArtifactType.UserStory));
    }

    [Fact]
    public async Task A_non_member_gets_403_for_stories_and_criteria_with_no_AI_call_and_nothing_saved()
    {
        var story = AddStory("US-001");
        var noAi = new ScriptedAiChatClient();
        var before = InMemoryAiReapDb.Rows(_db.Artifacts).Count;

        var storyRefusal = await Assert.ThrowsAsync<ProjectAccessDeniedException>(() =>
            Controller(Stories(noAi, new NotAMember())).GenerateUserStoriesForRequirement(_fr.Id, default));
        var criteriaRefusal = await Assert.ThrowsAsync<ProjectAccessDeniedException>(() =>
            Controller(Stories(noAi, new NotAMember())).GenerateAcceptanceCriteria(story.Id, default, onlyIfMissing: true));

        Assert.Equal(StatusCodes.Status403Forbidden, await StatusOf(storyRefusal));
        Assert.Equal(StatusCodes.Status403Forbidden, await StatusOf(criteriaRefusal));
        Assert.Empty(noAi.Prompts);
        Assert.Equal(before, InMemoryAiReapDb.Rows(_db.Artifacts).Count);
    }

    [Fact]
    public async Task A_requirement_whose_stories_are_all_rejected_or_retired_gets_a_new_story_and_the_old_ones_are_untouched()
    {
        var rejected = AddStory("US-001", ArtifactStatus.Rejected);
        var retired = AddStory("US-002", ArtifactStatus.Retired);
        var ai = new ScriptedAiChatClient(StoryJson("Book a room for a patient"));

        var result = Assert.IsType<OkObjectResult>(await Controller(Stories(ai)).GenerateUserStoriesForRequirement(_fr.Id, default));

        var created = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<ArtifactResponse>>(result.Value));
        var stories = ChildrenOf(_fr, ArtifactType.UserStory);
        Assert.Equal(3, stories.Count);
        var fresh = Assert.Single(stories, s => s.Id == created.Id);
        Assert.Equal((ArtifactStatus.AiGenerated, 1), (fresh.Status, fresh.CurrentVersion));
        Assert.Equal((ArtifactStatus.Rejected, 1), (rejected.Status, rejected.CurrentVersion));
        Assert.Equal((ArtifactStatus.Retired, 1), (retired.Status, retired.CurrentVersion));
        Assert.Single(ai.Prompts);
    }

    [Fact]
    public async Task A_requirement_with_a_live_story_gets_no_AI_call_and_an_empty_result()
    {
        AddStory("US-001", ArtifactStatus.Approved);
        var noAi = new ScriptedAiChatClient();

        var result = Assert.IsType<OkObjectResult>(await Controller(Stories(noAi)).GenerateUserStoriesForRequirement(_fr.Id, default));

        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<ArtifactResponse>>(result.Value));
        Assert.Empty(noAi.Prompts);
        Assert.Single(ChildrenOf(_fr, ArtifactType.UserStory));
    }
}
