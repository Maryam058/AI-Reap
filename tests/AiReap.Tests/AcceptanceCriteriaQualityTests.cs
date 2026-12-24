using System.Text.Json;
using AiReap.Application.Ai;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Application.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AiReap.Tests;

// AcceptanceCriteriaGeneration-v3 (bulk "Generate missing acceptance criteria"): the prompt asks for the fewest
// criteria that verify the requirement (no positive/negative/boundary quota), carries each linked FR's
// description and source IDs and the criteria the SRS already states for it, overlapping criteria are dropped
// before saving, and onlyIfMissing leaves a story that already has criteria alone. Unit-level: the real
// UserStoryService over InMemoryAiReapDb with a scripted AI - no SQL Server, no AI provider.
public class AcceptanceCriteriaQualityTests
{
    // ---- prompt ------------------------------------------------------------------------------------

    [Fact]
    public async Task The_system_prompt_asks_for_the_fewest_criteria_and_sets_no_quota_of_kinds()
    {
        var w = new World();
        var story = w.Story("US-001");
        w.Link(story, w.Fr("FR-001", "Save schedule", "Save schedule is disabled until a nurse is picked.", "GUI-RP-04"));
        var ai = new RecordingAi();

        await Assert.ThrowsAsync<PromptCaptured>(() => w.Stories(ai).GenerateAcceptanceCriteriaAsync(story.Id));

        var system = Assert.Single(ai.Calls).System;
        var text = System.Text.RegularExpressions.Regex.Replace(system, @"\s+", " ");
        Assert.DoesNotContain("covering positive,", text);
        Assert.DoesNotContain("negative, and boundary cases", text);
        Assert.Contains("write the fewest criteria that together verify that behaviour", text);
        Assert.Contains("There is no target count", text);
        Assert.Contains("A simple requirement usually needs one or two criteria", text);
        Assert.Contains("never split one condition into several", text);
        Assert.Contains("Do not add one just for symmetry", text);
        Assert.Contains("no business rules or values they do not state", text);
        Assert.Contains("no generic statements", text);
        Assert.Contains("one observable outcome a tester can check", text);
        Assert.Contains("do not repeat or reword them", text);
        Assert.Contains("there is no quota for any kind", text);
        // The development stub routes on this key, and must not match an earlier stage's key.
        Assert.Contains("\"acceptanceCriteria\"", system);
        Assert.DoesNotContain("functionalRequirements", system);
        Assert.DoesNotContain("userStories", system);
    }

    [Fact]
    public async Task Each_linked_requirement_carries_its_stated_description_and_source_ids()
    {
        var w = new World();
        var story = w.Story("US-001");
        w.Link(story, w.Fr("FR-001", "Save schedule", "Save schedule is disabled until a nurse is picked.", "GUI-RP-04"));
        var ai = new RecordingAi();

        await Assert.ThrowsAsync<PromptCaptured>(() => w.Stories(ai).GenerateAcceptanceCriteriaAsync(story.Id));

        var user = Assert.Single(ai.Calls).User;
        Assert.Contains("- FR-001: Save schedule\n  Description: Save schedule is disabled until a nurse is picked.\n  Source IDs: GUI-RP-04\n  Actor: ", user);
        Assert.DoesNotContain(FunctionalRequirementContext.StatedHeading, user); // no stated criterion covers it
    }

    [Fact]
    public async Task Stated_criteria_covering_a_linked_requirement_are_listed_and_others_are_not()
    {
        var w = new World();
        var story = w.Story("US-001");
        w.Link(story, w.Fr("FR-001", "Save schedule", "Save schedule is disabled until a nurse is picked.", "GUI-RP-04"));
        w.Stated("RAC-002", "Save schedule is disabled until a nurse is picked; once saved, a success message shows the schedule number.", ["GUI-RP-04"]);
        w.Stated("RAC-001", "Opening the app shows the Visit Scheduler.", ["GUI-SH-01"]); // covers another FR
        w.Stated("RAC-003", "REJECTEDSTATED wording.", ["GUI-RP-04"], ArtifactStatus.Rejected);
        var ai = new RecordingAi();

        await Assert.ThrowsAsync<PromptCaptured>(() => w.Stories(ai).GenerateAcceptanceCriteriaAsync(story.Id));

        var user = Assert.Single(ai.Calls).User;
        Assert.EndsWith(
            "\n\n" + FunctionalRequirementContext.StatedHeading + "\n" +
            "- RAC-002: Save schedule is disabled until a nurse is picked; once saved, a success message shows the schedule number. (covers GUI-RP-04)\n",
            user);
        Assert.DoesNotContain("RAC-001", user);
        Assert.DoesNotContain("REJECTEDSTATED", user);
    }

    // ---- response rules ----------------------------------------------------------------------------

    [Fact]
    public async Task With_stated_criteria_an_empty_answer_is_accepted_and_saves_no_criterion()
    {
        var w = new World();
        var story = w.Story("US-001");
        w.Link(story, w.Fr("FR-001", "Legend toggle", "Legend click hides and shows a nurse.", "GUI-MP-03"));
        w.Stated("RAC-007", "Legend click hides and shows a nurse with no page reload.", ["GUI-MP-03"]);
        var ai = new RecordingAi("""{"acceptanceCriteria":[]}""");

        var created = await w.Stories(ai).GenerateAcceptanceCriteriaAsync(story.Id);

        Assert.Empty(created!);
        Assert.Empty(w.Criteria());
    }

    [Fact]
    public async Task Without_stated_criteria_an_empty_answer_is_still_refused()
    {
        var w = new World();
        var story = w.Story("US-001");
        w.Link(story, w.Fr("FR-001", "Legend toggle", "Legend click hides and shows a nurse.", "GUI-MP-03"));
        // The empty answer, then the repair request (captured): the empty answer was not accepted.
        var ai = new RecordingAi("""{"acceptanceCriteria":[]}""");

        await Assert.ThrowsAnyAsync<Exception>(() => w.Stories(ai).GenerateAcceptanceCriteriaAsync(story.Id));

        Assert.Empty(w.Criteria());
    }

    [Fact]
    public async Task A_plain_statement_without_given_or_when_is_saved()
    {
        var w = new World();
        var story = w.Story("US-001");
        w.Link(story, w.Fr("FR-001", "Paging", "The Patients tab shows 15 rows per page.", "GUI-PG-01"));
        var ai = new RecordingAi(
            """{"acceptanceCriteria":[{"title":"Fifteen rows per page","given":"","when":null,"then":"The Patients tab shows at most 15 patients per page.","kind":"positive"}]}""");

        var created = await w.Stories(ai).GenerateAcceptanceCriteriaAsync(story.Id);

        var saved = Assert.Single(created!);
        var payload = JsonSerializer.Deserialize<AcceptanceCriterionPayload>(Assert.Single(w.Criteria()).DataJson)!;
        Assert.Equal("Fifteen rows per page", saved.Title);
        Assert.Equal(string.Empty, payload.Given);
        Assert.Equal(string.Empty, payload.When);
        Assert.Equal("The Patients tab shows at most 15 patients per page.", payload.Then);
    }

    [Fact]
    public async Task Reworded_duplicates_and_restated_source_criteria_are_dropped_and_distinct_ones_kept()
    {
        var w = new World();
        var story = w.Story("US-001");
        w.Link(story, w.Fr("FR-001", "Save schedule", "Save schedule is disabled until a nurse is picked; then it saves.", "GUI-RP-04"));
        w.Link(story, w.Fr("FR-002", "Export", "Routes export as CSV, GPX, KML and GeoJSON.", "GUI-RP-05"));
        w.Stated("RAC-011", "CSV, GPX, KML and GeoJSON download.", ["GUI-RP-05"]);
        var ai = new RecordingAi("""
            {"acceptanceCriteria":[
              {"title":"Save disabled without a nurse","given":"no nurse is picked","when":"the coordinator views the Save schedule button","then":"the Save schedule button is disabled","kind":"negative"},
              {"title":"Save button disabled when no nurse selected","given":"the planner is open","when":"the coordinator views the Save schedule button","then":"the Save schedule button is shown disabled","kind":"negative"},
              {"title":"Save enabled after picking a nurse","given":"a nurse is picked","when":"the coordinator clicks Save schedule","then":"a success message shows the schedule number","kind":"positive"},
              {"title":"Exports download","given":"a planned route","when":"the coordinator exports","then":"CSV, GPX, KML and GeoJSON files download","kind":"positive"}
            ]}
            """);

        var created = await w.Stories(ai).GenerateAcceptanceCriteriaAsync(story.Id);

        Assert.Equal(["Save disabled without a nurse", "Save enabled after picking a nurse"], created!.Select(c => c.Title).ToArray());
        Assert.Equal(2, ((GeneratedArtifacts)created).SkippedDuplicates);
        Assert.Equal(2, w.Criteria().Count);
    }

    [Fact]
    public async Task The_template_version_recorded_is_v3()
    {
        var w = new World();
        var story = w.Story("US-001");
        w.Link(story, w.Fr("FR-001", "Paging", "The Patients tab shows 15 rows per page.", "GUI-PG-01"));
        var ai = new RecordingAi(OneCriterion("Fifteen rows per page"));

        await w.Stories(ai).GenerateAcceptanceCriteriaAsync(story.Id);

        var execution = Assert.Single(InMemoryAiReapDb.Rows(w.Db.AIExecutions));
        Assert.Equal("AcceptanceCriteriaGeneration-v3", execution.PromptTemplateVersion);
    }

    // ---- existing criteria -------------------------------------------------------------------------

    [Fact]
    public async Task Only_if_missing_leaves_a_story_with_criteria_alone_without_calling_the_ai()
    {
        var w = new World();
        var story = w.Story("US-001");
        w.Link(story, w.Fr("FR-001", "Paging", "The Patients tab shows 15 rows per page.", "GUI-PG-01"));
        var existing = w.Criterion(story, "AC-001", "Existing criterion", ArtifactStatus.Approved);
        var before = (existing.Title, existing.DataJson, existing.Status, existing.CurrentVersion);
        var ai = new RecordingAi(OneCriterion("Would be new"));

        var created = await w.Stories(ai).GenerateAcceptanceCriteriaAsync(story.Id, onlyIfMissing: true);

        Assert.Empty(created!);
        Assert.Empty(ai.Calls);
        Assert.Equal(0, w.Db.SaveCount);
        Assert.Equal(before, (existing.Title, existing.DataJson, existing.Status, existing.CurrentVersion));
        Assert.Single(w.Criteria());
    }

    [Fact]
    public async Task Only_if_missing_generates_for_a_story_without_criteria_and_a_retry_adds_nothing()
    {
        var w = new World();
        var story = w.Story("US-001");
        w.Link(story, w.Fr("FR-001", "Paging", "The Patients tab shows 15 rows per page.", "GUI-PG-01"));
        var ai = new RecordingAi(OneCriterion("Fifteen rows per page"), OneCriterion("A second set"));

        var first = await w.Stories(ai).GenerateAcceptanceCriteriaAsync(story.Id, onlyIfMissing: true);
        var retry = await w.Stories(ai).GenerateAcceptanceCriteriaAsync(story.Id, onlyIfMissing: true);

        Assert.Single(first!);
        Assert.Empty(retry!);
        Assert.Single(ai.Calls); // the retry made no AI call
        Assert.Single(w.Criteria());
    }

    [Fact]
    public async Task A_direct_request_keeps_existing_criteria_unchanged_and_skips_a_repeat()
    {
        var w = new World();
        var story = w.Story("US-001");
        w.Link(story, w.Fr("FR-001", "Paging", "The Patients tab shows 15 rows per page.", "GUI-PG-01"));
        var existing = w.Criterion(story, "AC-001", "Fifteen rows per page", ArtifactStatus.Approved,
            then: "The Patients tab shows at most 15 patients per page.");
        var before = (existing.Title, existing.DataJson, existing.Status);
        var ai = new RecordingAi(
            """{"acceptanceCriteria":[{"title":"Rows per page","given":"","when":"","then":"The Patients tab shows at most 15 patients on each page.","kind":"positive"}]}""");

        var created = await w.Stories(ai).GenerateAcceptanceCriteriaAsync(story.Id);

        Assert.Empty(created!); // a reworded repeat of the existing criterion
        Assert.Equal(before, (existing.Title, existing.DataJson, existing.Status));
        Assert.Single(w.Criteria());
    }

    // ---- overlap heuristic -------------------------------------------------------------------------

    private static AcceptanceCriteriaOverlap.Criterion C(string when, string then) => new("t", when, then);

    [Fact]
    public void Criteria_that_differ_in_their_decisive_word_are_both_kept()
    {
        var keep = AcceptanceCriteriaOverlap.Distinct(
            [
                C("all patients are scheduled", "Fill gaps is disabled"),
                C("at least one patient is unscheduled", "Fill gaps is enabled and the Alerts tab shows the count"),
                C("the coordinator selects Route Planner in the top navigation", "the Route Planner screen opens"),
                C("the coordinator selects Visit Scheduler in the top navigation", "the Visit Scheduler screen opens"),
            ], [], []);

        Assert.Equal(new[] { 0, 1, 2, 3 }, keep.Order());
    }

    [Fact]
    public void A_restatement_with_synonyms_is_dropped()
    {
        var keep = AcceptanceCriteriaOverlap.Distinct(
            [
                C("the coordinator deletes a visit", "the visit is removed from the nurse's itinerary"),
                C("the coordinator removes a visit", "the visit is deleted from the nurse itinerary"),
            ], [], []);

        Assert.Equal(new[] { 0 }, keep);
    }

    [Fact]
    public void A_candidate_whose_words_a_stated_criterion_already_has_is_dropped_but_not_the_reverse()
    {
        var stated = new[] { "Focusing a nurse from the list, legend or map zooms to that route and dims the others; Show all restores them." };

        var keep = AcceptanceCriteriaOverlap.Distinct(
            [
                C("the coordinator focuses a nurse from the legend", "the map zooms to that route and dims the others"),
                C("the coordinator focuses a nurse", "the itinerary panel lists that nurse's visits in arrival order with travel times"),
            ], [], stated);

        Assert.Equal(new[] { 1 }, keep);
    }

    // ---- fixture -----------------------------------------------------------------------------------

    private static string OneCriterion(string title) =>
        $$"""{"acceptanceCriteria":[{"title":"{{title}}","given":"the Patients tab","when":"it opens","then":"{{title}} holds","kind":"positive"}]}""";

    private sealed class World
    {
        public InMemoryAiReapDb Db { get; } = new();
        private RequirementSource Source { get; }
        private ICurrentUser User { get; } = new TestCurrentUser("ba-user", "BusinessAnalyst");

        public World()
        {
            Source = new RequirementSource { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid(), RawText = "Nurse visit scheduling." };
            Db.RequirementSources.Add(Source);
        }

        private Artifact Add(ArtifactType type, string code, ArtifactStatus status, string title, string dataJson)
        {
            var artifact = new Artifact
            {
                Id = Guid.NewGuid(), ProjectId = Source.ProjectId, RequirementSourceId = Source.Id,
                ArtifactType = type, Code = code, Title = title, Status = status, DataJson = dataJson, CurrentVersion = 1
            };
            Db.Artifacts.Add(artifact);
            return artifact;
        }

        public Artifact Fr(string code, string title, string description, string sourceId) =>
            Add(ArtifactType.FunctionalRequirement, code, ArtifactStatus.Approved, title, JsonSerializer.Serialize(new FunctionalRequirementPayload
            {
                Actor = "Coordinator", Description = description, SourceIds = [sourceId], EvidenceCheck = RequirementEvidence.CheckVersion,
                EvidenceStatus = "verified"
            }));

        public Artifact Story(string code) =>
            Add(ArtifactType.UserStory, code, ArtifactStatus.Approved, "Plan the day",
                JsonSerializer.Serialize(new UserStoryPayload { Persona = "Coordinator", ValueStatement = "Plan visits" }));

        public Artifact Stated(string code, string description, string[] covers, ArtifactStatus status = ArtifactStatus.Approved) =>
            Add(ArtifactType.RequirementAcceptanceCriterion, code, status, code, JsonSerializer.Serialize(new RequirementAcceptanceCriterionPayload
            {
                Description = description, CoversSourceIds = covers.ToList(), Provenance = "srs"
            }));

        public Artifact Criterion(Artifact story, string code, string title, ArtifactStatus status, string then = "it holds")
        {
            var ac = Add(ArtifactType.AcceptanceCriterion, code, status, title,
                JsonSerializer.Serialize(new AcceptanceCriterionPayload { Given = "", When = "", Then = then }));
            Link(ac, story);
            return ac;
        }

        public void Link(Artifact from, Artifact to) => Db.ArtifactRelationships.Add(new ArtifactRelationship
        {
            Id = Guid.NewGuid(), SourceArtifactId = from.Id, TargetArtifactId = to.Id, RelationshipType = RelationshipType.DerivedFrom,
            SourceArtifact = from, TargetArtifact = to
        });

        public List<Artifact> Criteria() =>
            InMemoryAiReapDb.Rows(Db.Artifacts).Where(a => a.ArtifactType == ArtifactType.AcceptanceCriterion).ToList();

        public UserStoryService Stories(IAiChatClient ai) => new(ai, Db, User, new AllowAllAccess(), NullLogger<UserStoryService>.Instance);
    }

    private sealed class RecordingAi(params string[] responses) : IAiChatClient
    {
        public List<(string System, string User)> Calls { get; } = new();
        public string ModelName => "scripted-test-model";

        public Task<string> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default)
        {
            Calls.Add((systemPrompt, userPrompt));
            return Calls.Count <= responses.Length ? Task.FromResult(responses[Calls.Count - 1]) : throw new PromptCaptured();
        }
    }

    private sealed class PromptCaptured : Exception;

    private sealed class AllowAllAccess : IProjectAccessService
    {
        public Task<bool> IsMemberAsync(Guid projectId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task EnsureMemberAsync(Guid projectId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
