using AiReap.Application.RequirementSources;
using System.Text.Json;
using AiReap.Application.Artifacts;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Application.Common;
using AiReap.Application.Persistence;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AiReap.Application.Ai.Pipeline;

public class UserStoryService : IUserStoryService
{
    private const string StoryPromptTemplateVersion = "UserStoryGeneration-v3";

    // ADR-004 phase 4: v3's system prompt unchanged; the user prompt names one requirement (its code, title, source IDs and
    // the words the source states it in) instead of the whole source, and every story is linked to that requirement.
    private const string IncrementalStoryPromptTemplateVersion = "UserStoryGeneration-v3-incremental-v1";
    // UserStoryGeneration-v3 (A4b Phase 4) = UserStoryGeneration-v2 plus each listed FR's source IDs (BuildFunctionalRequirementBlock)
    // and the rule that raw-text IDs are document IDs, not citation codes; an FR without source IDs keeps its line.

    // v2 (A4b Phase 3) = v1 plus the story's eligible linked FRs (FunctionalRequirementContext) and the
    // rule against invented or unconfirmed numerical limits; a story without one keeps v1's user prompt.
    // v3 (bulk generation) = v2 with the "positive, negative, and boundary" quota replaced by "the fewest criteria
    // that verify the requirement" rules, each linked FR's description and source IDs, the criteria the source
    // already states for those FRs (not to be repeated), and an optional given/when for a plain statement.
    // Overlapping criteria in a response are dropped before saving (AcceptanceCriteriaOverlap).
    private const string AcceptanceCriteriaPromptTemplateVersion = "AcceptanceCriteriaGeneration-v3";

    private const string StorySystemPrompt = """
        You are a requirements engineer (§12 of an SDLC automation spec). Given a raw
        requirement, its clarifications, and the functional requirements already derived from
        it, write user stories. Reference the functional requirement(s) each story realizes by
        their code (e.g. "FR-001") in relatedRequirementCodes - only use codes that were given
        to you, never invent one.
        When functional requirements are listed, every story must cite at least one of
        them - the one(s) it actually serves; never cite an unrelated code just to fill the
        field. When none are listed, leave relatedRequirementCodes empty.
        Cite a requirement only by its stored code - the code on the left of a line in the
        functional requirements list. Identifiers written in the raw requirement text (such as
        "FR-012") are document IDs, not citation codes: one can look like, or even equal, a listed
        code yet name a different requirement. Where a listed line shows "(source IDs: ...)", those
        are the document IDs that requirement came from - cite it by the stored code on the left.
        Never invent a code or cite an unrelated one.

        Respond with ONLY a single JSON object, no markdown fences, no commentary:
        {
          "userStories": [
            {"title": "string", "persona": "string", "valueStatement": "string",
             "priority": "Low|Medium|High|Critical", "relatedRequirementCodes": ["FR-001"]}
          ]
        }
        """;

    private const string AcceptanceCriteriaSystemPrompt = """
        You are a QA-minded requirements engineer (§13 of an SDLC automation spec). Given a
        user story, write the acceptance criteria a tester needs to verify it - no more.

        First understand what the story and its linked functional requirements actually require:
        their purpose, the expected behaviour, and any stated constraint. Then write the fewest
        criteria that together verify that behaviour.
        - There is no target count. A simple requirement usually needs one or two criteria; write
          more only for genuinely different behaviours or outcomes the requirement states.
        - One criterion per distinct behaviour. Cover related fields, values or conditions of the
          same behaviour together in one criterion; never split one condition into several, and
          never write the same condition twice in other words.
        - Add a negative or boundary criterion only when the requirement states that behaviour
          (an error, a refusal, a limit, a disabled state). Do not add one just for symmetry.
        - Every criterion must trace to the story or a linked requirement. No unrelated scenarios,
          no business rules or values they do not state, no implementation details, and no generic
          statements ("the feature works correctly", "the page loads quickly").
        - Each criterion states one observable outcome a tester can check: specific and unambiguous.
        - Criteria listed as already stated by the requirement source are saved already: do not
          repeat or reword them. Write criteria only for behaviour they leave unverified; if they
          already verify everything, return an empty "acceptanceCriteria" list.

        When linked functional requirements are listed, base the criteria on them. They are linked
        to the story for traceability; a link is not evidence from the requirement source.
        Never invent a numerical limit (an amount, duration, size or count): use one only if it is
        written in the story or a linked functional requirement. A number listed under "Numbers not
        found in verified quotes" is unconfirmed - do not state it as a confirmed rule; say the value
        is to be confirmed. For a boundary case with no stated limit, describe the boundary in words.

        Use Given/When/Then where it reads naturally. For a criterion that is clearer as one plain
        statement, leave "given" and "when" empty and put the statement in "then". "kind" is
        positive, negative or boundary - whichever fits; there is no quota for any kind.

        Respond with ONLY a single JSON object, no markdown fences, no commentary:
        {
          "acceptanceCriteria": [
            {"title": "string", "given": "string or empty", "when": "string or empty", "then": "string",
             "kind": "positive|negative|boundary"}
          ]
        }
        """;

    private readonly IAiChatClient _chatClient;
    private readonly IAiReapDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly ILogger<UserStoryService> _logger;

    public UserStoryService(
        IAiChatClient chatClient, IAiReapDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess,
        ILogger<UserStoryService> logger)
    {
        _chatClient = chatClient;
        _db = db;
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ArtifactResponse>> GenerateStoriesAsync(Guid requirementSourceId, CancellationToken cancellationToken = default)
    {
        var source = await _db.RequirementSources.FirstOrDefaultAsync(s => s.Id == requirementSourceId, cancellationToken)
            ?? throw new KeyNotFoundException($"RequirementSource {requirementSourceId} not found.");
        await _projectAccess.EnsureMemberAsync(source.ProjectId, cancellationToken);
        SrsVersions.EnsureWholeSourceProcessingAllowed(source);
        await GenerationInputs.EnsureNotAllRejectedAsync(_db, requirementSourceId, "generate user stories from", cancellationToken);

        var functionalRequirements = await GenerationSupport.LoadGenerationInputsAsync(
            _db, requirementSourceId, ArtifactType.FunctionalRequirement, cancellationToken);

        var context = await ClarificationContextBuilder.BuildAsync(_db, requirementSourceId, cancellationToken);
        var frContext = GenerationSupport.BuildFunctionalRequirementBlock(functionalRequirements);

        var userPrompt = source.RawText + context + frContext;

        var (rawResponse, parsed) = await GenerationSupport.CallAiAndParseLosslessAsync<StoryAiResponse>(
            _chatClient, _logger, "UserStoryGeneration", source.Id.ToString(), StorySystemPrompt, userPrompt, cancellationToken,
            knownArtifactCodes: functionalRequirements.Select(fr => fr.Code));

        // G2 — one save (ArtifactPersistence) of the stories not already saved for this source
        // (ArtifactFingerprints): a re-run with the same output adds nothing, and existing stories are
        // never changed. A unique-index race re-prepares against the database.
        var storyArtifacts = new List<Artifact>();
        var skipped = 0;
        await ArtifactPersistence.SaveAsync(_db, async ct =>
            (storyArtifacts, skipped) = await PrepareStoriesAsync(source, parsed, functionalRequirements, rawResponse, ct), cancellationToken);

        LogSkipped("UserStoryGeneration", source.Id, storyArtifacts.Count, skipped);
        return new GeneratedArtifacts(storyArtifacts.Select(ArtifactResponseMapper.ToResponse).ToList(), skipped);
    }

    public async Task<IReadOnlyList<ArtifactResponse>?> GenerateStoriesForRequirementAsync(
        Guid functionalRequirementId, CancellationToken cancellationToken = default)
    {
        var fr = await _db.Artifacts.FirstOrDefaultAsync(a => a.Id == functionalRequirementId, cancellationToken);
        if (fr is null || fr.ArtifactType != ArtifactType.FunctionalRequirement)
        {
            return null;
        }

        await _projectAccess.EnsureMemberAsync(fr.ProjectId, cancellationToken);
        if (!GenerationInputs.IsEligible(fr))
        {
            throw new ConflictException($"{fr.Code} is {fr.Status.ToString().ToLowerInvariant()}, so user stories are not generated for it.");
        }

        var source = fr.RequirementSourceId is { } sourceId
            ? await _db.RequirementSources.FirstOrDefaultAsync(s => s.Id == sourceId, cancellationToken)
            : null;
        if (source is null)
        {
            throw new ConflictException($"{fr.Code} has no requirement source, so its stories cannot be traced to a document.");
        }

        SrsVersions.EnsureWholeSourceProcessingAllowed(source);

        // Only if missing: checked again here (the caller planned it moments ago), before any AI call.
        if (await HasStoryAsync(fr.Id, cancellationToken))
        {
            _logger.LogInformation("UserStoryGeneration for {Input}: skipped, the requirement already has a user story.", fr.Id);
            return new GeneratedArtifacts([], 0);
        }

        var stated = FunctionalRequirementContext.Read(fr);
        var context = await ClarificationContextBuilder.BuildAsync(_db, source.Id, cancellationToken);
        var userPrompt =
            "Write user stories only for the one functional requirement listed below. Every story must cite it.\n" +
            (string.IsNullOrWhiteSpace(stated.OriginalText) ? string.Empty : $"\nThe requirement as the source states it:\n{stated.OriginalText}\n") +
            context + GenerationSupport.BuildFunctionalRequirementBlock([fr]);

        var (rawResponse, parsed) = await GenerationSupport.CallAiAndParseLosslessAsync<StoryAiResponse>(
            _chatClient, _logger, "UserStoryGeneration", fr.Id.ToString(), StorySystemPrompt, userPrompt, cancellationToken,
            knownArtifactCodes: [fr.Code]);

        var storyArtifacts = new List<Artifact>();
        var skipped = 0;
        await ArtifactPersistence.SaveAsync(_db, async ct =>
            (storyArtifacts, skipped) = await PrepareStoriesAsync(source, parsed, [fr], rawResponse, ct, onlyFor: fr), cancellationToken);

        LogSkipped("UserStoryGeneration", fr.Id, storyArtifacts.Count, skipped);
        return new GeneratedArtifacts(storyArtifacts.Select(ArtifactResponseMapper.ToResponse).ToList(), skipped);
    }

    // A user story (not rejected or retired) derived from the requirement.
    private async Task<bool> HasStoryAsync(Guid functionalRequirementId, CancellationToken cancellationToken)
    {
        var children = await _db.ArtifactRelationships
            .Where(r => r.TargetArtifactId == functionalRequirementId && r.RelationshipType == RelationshipType.DerivedFrom)
            .Select(r => r.SourceArtifactId)
            .ToListAsync(cancellationToken);
        return await _db.Artifacts.AnyAsync(a => children.Contains(a.Id) && a.ArtifactType == ArtifactType.UserStory
                                                 && a.Status != ArtifactStatus.Rejected && a.Status != ArtifactStatus.Retired, cancellationToken);
    }

    // The stories of the response not already saved for the source, added to the context with their
    // versions, fingerprints, links and audit rows - not saved here. onlyFor (incremental generation): every story is
    // linked to that one requirement, whatever it cited.
    private async Task<(List<Artifact> Created, int Skipped)> PrepareStoriesAsync(
        RequirementSource source, StoryAiResponse parsed, IReadOnlyList<Artifact> functionalRequirements, string rawResponse,
        CancellationToken cancellationToken, Artifact? onlyFor = null)
    {
        var now = DateTime.UtcNow;
        var existing = await ArtifactFingerprints.ExistingAsync(_db, source.Id, [ArtifactType.UserStory], cancellationToken);
        var fresh = ArtifactFingerprints.Fresh(parsed.UserStories, ArtifactType.UserStory,
            s => ArtifactFingerprints.ForUserStory(s.Persona, s.Title, s.ValueStatement), existing, out var skipped);
        var codes = await ArtifactCodeGenerator.ReserveCodesAsync(
            _db, source.ProjectId, ArtifactType.UserStory, fresh.Count, cancellationToken);

        var storyArtifacts = new List<Artifact>();
        var relationships = new List<ArtifactRelationship>();

        for (var i = 0; i < fresh.Count; i++)
        {
            var item = fresh[i].Item;
            var payload = new UserStoryPayload { Persona = item.Persona, ValueStatement = item.ValueStatement };

            var artifact = new Artifact
            {
                Id = Guid.NewGuid(),
                ProjectId = source.ProjectId,
                ArtifactType = ArtifactType.UserStory,
                Code = codes[i],
                Title = item.Title,
                Priority = Enum.TryParse<ArtifactPriority>(item.Priority, true, out var priority) ? priority : ArtifactPriority.Medium,
                Status = ArtifactStatus.AiGenerated,
                Origin = ArtifactOrigin.Ai,
                RequirementSourceId = source.Id,
                DataJson = JsonSerializer.Serialize(payload),
                CurrentVersion = 1,
                CreatedByUserId = _currentUser.UserId,
                CreatedAt = now,
                UpdatedAt = now
            };

            _db.Artifacts.Add(artifact);
            _db.ArtifactVersions.Add(new ArtifactVersion
            {
                Id = Guid.NewGuid(),
                ArtifactId = artifact.Id,
                VersionNumber = 1,
                DataSnapshotJson = artifact.DataJson,
                Title = artifact.Title,
                Priority = artifact.Priority,
                Status = artifact.Status,
                ChangedByUserId = _currentUser.UserId,
                ChangedAt = now,
                Reason = "AI user story generation",
                Origin = ArtifactOrigin.Ai
            });
            _db.ArtifactFingerprints.Add(ArtifactFingerprints.Record(artifact, fresh[i].Fingerprint, now));

            foreach (var relatedFr in onlyFor is not null ? [onlyFor] : GenerationSupport.ResolveCited(item.RelatedRequirementCodes, functionalRequirements))
            {
                relationships.Add(new ArtifactRelationship
                {
                    Id = Guid.NewGuid(),
                    SourceArtifactId = artifact.Id,
                    TargetArtifactId = relatedFr.Id,
                    RelationshipType = RelationshipType.DerivedFrom,
                    CreatedAt = now
                });
            }

            storyArtifacts.Add(artifact);
        }

        foreach (var relationship in relationships)
        {
            _db.ArtifactRelationships.Add(relationship);
        }

        GenerationSupport.AddExecutions(
            _db, source.ProjectId, "UserStoryGeneration", onlyFor is null ? StoryPromptTemplateVersion : IncrementalStoryPromptTemplateVersion,
            _currentUser.UserId, _chatClient.ModelName, onlyFor?.Id.ToString() ?? source.Id.ToString(), rawResponse, now,
            storyArtifacts.Select(a => a.Id).ToList());

        return (storyArtifacts, skipped);
    }

    private void LogSkipped(string operation, Guid input, int created, int skipped)
    {
        if (skipped > 0)
        {
            _logger.LogInformation(
                "{Operation} for {Input}: {Created} created, {Skipped} already existed and were not saved again.",
                operation, input, created, skipped);
        }
    }

    public Task<IReadOnlyList<ArtifactResponse>?> GenerateAcceptanceCriteriaAsync(Guid userStoryArtifactId, CancellationToken cancellationToken = default) =>
        GenerateAcceptanceCriteriaAsync(userStoryArtifactId, onlyIfMissing: false, cancellationToken);

    // onlyIfMissing (bulk generation): a story that already has an acceptance criterion - saved by another
    // request since the caller planned its run, or by an earlier attempt of a retry - is left alone: no AI
    // call, nothing saved, an empty result. Existing criteria are never changed either way.
    public async Task<IReadOnlyList<ArtifactResponse>?> GenerateAcceptanceCriteriaAsync(
        Guid userStoryArtifactId, bool onlyIfMissing, CancellationToken cancellationToken = default)
    {
        var story = await _db.Artifacts.FirstOrDefaultAsync(a => a.Id == userStoryArtifactId, cancellationToken);
        if (story is null || story.ArtifactType != ArtifactType.UserStory)
        {
            return null;
        }

        await _projectAccess.EnsureMemberAsync(story.ProjectId, cancellationToken);
        var linkedFrs = (await GenerationInputs.LinkedFunctionalRequirementsAsync(_db, [story.Id], cancellationToken))[story.Id].ToList();
        GenerationInputs.EnsureAcceptanceCriteriaTarget(story, linkedFrs);

        var existingCriteria = await ExistingCriteriaAsync(story.Id, cancellationToken);
        if (onlyIfMissing && existingCriteria.Count > 0)
        {
            _logger.LogInformation(
                "AcceptanceCriteriaGeneration for {Input}: skipped, the story already has {Count} acceptance criteria.",
                story.Id, existingCriteria.Count);
            return new GeneratedArtifacts([], 0);
        }

        var payload = JsonSerializer.Deserialize<UserStoryPayload>(
            story.DataJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new UserStoryPayload();

        // A4b Phase 3 — the eligible linked FRs follow the story, never a rejected one; with none, the
        // prompt is exactly v1's. Sent whole or refused before sending (CallAiAndParseLosslessAsync).
        // v3 — then the criteria the source already states for those FRs, so they are not written again.
        var eligibleFrs = linkedFrs.Where(GenerationInputs.IsEligible).ToList();
        var stated = await StatedCriteriaAsync(story.ProjectId, eligibleFrs, cancellationToken);
        var userPrompt =
            $"Title: {story.Title}\nPersona: {payload.Persona}\nValue: {payload.ValueStatement}" +
            FunctionalRequirementContext.LinkedBlock(eligibleFrs) +
            FunctionalRequirementContext.StatedCriteriaBlock(stated);

        var (rawResponse, parsed) = stated.Count > 0
            ? await CallCriteriaAsync<AcceptanceCriteriaAfterStatedAiResponse>(story, userPrompt, cancellationToken)
            : await CallCriteriaAsync<AcceptanceCriteriaAiResponse>(story, userPrompt, cancellationToken);

        // G2 — one save of the criteria not already saved for this story (ArtifactFingerprints, scoped
        // to the story: the same wording under another story is a different criterion). Existing
        // criteria are never changed.
        var acArtifacts = new List<Artifact>();
        var skipped = 0;
        await ArtifactPersistence.SaveAsync(_db, async ct =>
            (acArtifacts, skipped) = await PrepareCriteriaAsync(story, parsed, rawResponse, existingCriteria, stated, ct), cancellationToken);

        LogSkipped("AcceptanceCriteriaGeneration", story.Id, acArtifacts.Count, skipped);
        return new GeneratedArtifacts(acArtifacts.Select(ArtifactResponseMapper.ToResponse).ToList(), skipped);
    }

    private async Task<(string RawResponse, AcceptanceCriteriaAiResponse Parsed)> CallCriteriaAsync<T>(
        Artifact story, string userPrompt, CancellationToken cancellationToken) where T : AcceptanceCriteriaAiResponse
    {
        var (raw, parsed) = await GenerationSupport.CallAiAndParseLosslessAsync<T>(
            _chatClient, _logger, "AcceptanceCriteriaGeneration", story.Id.ToString(), AcceptanceCriteriaSystemPrompt, userPrompt, cancellationToken);
        return (raw, parsed);
    }

    // The story's saved acceptance criteria (DerivedFrom the story), any status.
    private async Task<List<Artifact>> ExistingCriteriaAsync(Guid storyId, CancellationToken cancellationToken)
    {
        var children = await _db.ArtifactRelationships
            .Where(r => r.TargetArtifactId == storyId && r.RelationshipType == RelationshipType.DerivedFrom)
            .Select(r => r.SourceArtifactId)
            .ToListAsync(cancellationToken);
        return await _db.Artifacts
            .Where(a => children.Contains(a.Id) && a.ArtifactType == ArtifactType.AcceptanceCriterion)
            .ToListAsync(cancellationToken);
    }

    // Requirement-level criteria (stated in the SRS, or accepted from a suggestion) that are not rejected and
    // whose Covers IDs include a source ID of one of the FRs, in code order.
    private async Task<List<Artifact>> StatedCriteriaAsync(Guid projectId, IReadOnlyCollection<Artifact> frs, CancellationToken cancellationToken)
    {
        var frSourceIds = frs
            .SelectMany(fr => FunctionalRequirementContext.Read(fr).SourceIds)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (frSourceIds.Count == 0)
        {
            return [];
        }

        var candidates = await _db.Artifacts
            .Where(a => a.ProjectId == projectId && a.ArtifactType == ArtifactType.RequirementAcceptanceCriterion && a.Status != ArtifactStatus.Rejected && a.Status != ArtifactStatus.Retired)
            .ToListAsync(cancellationToken);
        return candidates
            .Where(a => FunctionalRequirementContext.ReadStated(a).CoversSourceIds.Any(id => frSourceIds.Contains(id.Trim())))
            .OrderBy(a => a.Code, StringComparer.Ordinal)
            .ToList();
    }

    // The criteria of the response not already saved for the story, added to the context with their
    // versions, fingerprints, links and audit rows - not saved here. v3 — a criterion that overlaps an
    // earlier one of the response, one the story already has, or one the source states is dropped
    // (AcceptanceCriteriaOverlap) and counted as skipped.
    private async Task<(List<Artifact> Created, int Skipped)> PrepareCriteriaAsync(
        Artifact story, AcceptanceCriteriaAiResponse parsed, string rawResponse,
        IReadOnlyCollection<Artifact> existingCriteria, IReadOnlyCollection<Artifact> stated, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var children = existingCriteria.Select(a => a.Id).ToList();
        var existing = await ArtifactFingerprints.ExistingForParentAsync(
            _db, story.RequirementSourceId, ArtifactType.AcceptanceCriterion, story.Id, children, cancellationToken);
        var exactFresh = ArtifactFingerprints.Fresh(parsed.AcceptanceCriteria, ArtifactType.AcceptanceCriterion,
            c => ArtifactFingerprints.ForAcceptanceCriterion(story.Id, c.Given ?? "", c.When ?? "", c.Then), existing, out var skipped);

        var keep = AcceptanceCriteriaOverlap.Distinct(
            exactFresh.Select(f => new AcceptanceCriteriaOverlap.Criterion(f.Item.Title, f.Item.When, f.Item.Then)).ToList(),
            existingCriteria.Select(ExistingCriterion).ToList(),
            stated.Select(s => FunctionalRequirementContext.ReadStated(s).Description ?? s.Title).ToList());
        var fresh = exactFresh.Where((_, i) => keep.Contains(i)).ToList();
        if (fresh.Count < exactFresh.Count)
        {
            _logger.LogInformation(
                "AcceptanceCriteriaGeneration for {Input}: {Dropped} criteria overlapped another criterion and were not saved.",
                story.Id, exactFresh.Count - fresh.Count);
        }

        skipped += exactFresh.Count - fresh.Count;
        var codes = await ArtifactCodeGenerator.ReserveCodesAsync(
            _db, story.ProjectId, ArtifactType.AcceptanceCriterion, fresh.Count, cancellationToken);

        var acArtifacts = new List<Artifact>();

        for (var i = 0; i < fresh.Count; i++)
        {
            var item = fresh[i].Item;
            var acPayload = new AcceptanceCriterionPayload
            {
                Given = item.Given ?? string.Empty,
                When = item.When ?? string.Empty,
                Then = item.Then,
                Kind = item.Kind
            };

            var artifact = new Artifact
            {
                Id = Guid.NewGuid(),
                ProjectId = story.ProjectId,
                ArtifactType = ArtifactType.AcceptanceCriterion,
                Code = codes[i],
                Title = item.Title,
                Status = ArtifactStatus.AiGenerated,
                Origin = ArtifactOrigin.Ai,
                RequirementSourceId = story.RequirementSourceId,
                DataJson = JsonSerializer.Serialize(acPayload),
                CurrentVersion = 1,
                CreatedByUserId = _currentUser.UserId,
                CreatedAt = now,
                UpdatedAt = now
            };

            _db.Artifacts.Add(artifact);
            _db.ArtifactVersions.Add(new ArtifactVersion
            {
                Id = Guid.NewGuid(),
                ArtifactId = artifact.Id,
                VersionNumber = 1,
                DataSnapshotJson = artifact.DataJson,
                Title = artifact.Title,
                Priority = artifact.Priority,
                Status = artifact.Status,
                ChangedByUserId = _currentUser.UserId,
                ChangedAt = now,
                Reason = "AI acceptance criteria generation",
                Origin = ArtifactOrigin.Ai
            });
            if (ArtifactFingerprints.TryRecord(artifact, fresh[i].Fingerprint, now) is { } fingerprint)
            {
                _db.ArtifactFingerprints.Add(fingerprint);
            }

            _db.ArtifactRelationships.Add(new ArtifactRelationship
            {
                Id = Guid.NewGuid(),
                SourceArtifactId = artifact.Id,
                TargetArtifactId = story.Id,
                RelationshipType = RelationshipType.DerivedFrom,
                CreatedAt = now
            });

            acArtifacts.Add(artifact);
        }

        GenerationSupport.AddExecutions(
            _db, story.ProjectId, "AcceptanceCriteriaGeneration", AcceptanceCriteriaPromptTemplateVersion, _currentUser.UserId,
            _chatClient.ModelName, story.Id.ToString(), rawResponse, now,
            acArtifacts.Select(a => a.Id).ToList());

        return (acArtifacts, skipped);
    }

    private static AcceptanceCriteriaOverlap.Criterion ExistingCriterion(Artifact criterion)
    {
        var p = JsonSerializer.Deserialize<AcceptanceCriterionPayload>(
            criterion.DataJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new AcceptanceCriterionPayload();
        return new AcceptanceCriteriaOverlap.Criterion(criterion.Title, p.When, p.Then);
    }

    private class StoryAiResponse : IValidatableAiResponse
    {
        public List<UserStoryItem> UserStories { get; set; } = new();

        public void Validate(AiResponseValidator v) =>
            v.Items(UserStories, "userStories", (item, path) =>
            {
                v.Required(item.Title, $"{path}.title");
                v.MaxLength(item.Title, 300, $"{path}.title");
                v.Required(item.Persona, $"{path}.persona");
                v.Required(item.ValueStatement, $"{path}.valueStatement");
                v.OneOf(item.Priority, $"{path}.priority", AiVocabulary.Priorities, optional: true);
                v.CodesExist(item.RelatedRequirementCodes, $"{path}.relatedRequirementCodes");
                v.CodesRequired(item.RelatedRequirementCodes, $"{path}.relatedRequirementCodes");
            }, minItems: 1);
    }

    private class UserStoryItem
    {
        public string Title { get; set; } = string.Empty;
        public string Persona { get; set; } = string.Empty;
        public string ValueStatement { get; set; } = string.Empty;
        public string? Priority { get; set; }
        public List<string> RelatedRequirementCodes { get; set; } = new();
    }

    // v3 — "given" and "when" may be empty (a criterion written as one plain statement in "then").
    private class AcceptanceCriteriaAiResponse : IValidatableAiResponse
    {
        public List<AcceptanceCriterionItem> AcceptanceCriteria { get; set; } = new();

        protected virtual int MinItems => 1;

        public void Validate(AiResponseValidator v) =>
            v.Items(AcceptanceCriteria, "acceptanceCriteria", (item, path) =>
            {
                v.Required(item.Title, $"{path}.title");
                v.MaxLength(item.Title, 300, $"{path}.title");
                v.Required(item.Then, $"{path}.then");
                v.OneOf(item.Kind, $"{path}.kind", AiVocabulary.AcceptanceCriterionKinds);
            }, minItems: MinItems);
    }

    // When the prompt listed criteria the source already states, "they already verify everything" is a valid
    // answer: an empty list, which saves nothing.
    private sealed class AcceptanceCriteriaAfterStatedAiResponse : AcceptanceCriteriaAiResponse
    {
        protected override int MinItems => 0;
    }

    private class AcceptanceCriterionItem
    {
        public string Title { get; set; } = string.Empty;
        public string? Given { get; set; } = string.Empty;
        public string? When { get; set; } = string.Empty;
        public string Then { get; set; } = string.Empty;
        public string Kind { get; set; } = "positive";
    }
}
