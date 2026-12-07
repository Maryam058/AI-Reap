using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Common;
using AiReap.Application.Persistence;
using AiReap.Application.Traceability;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiReap.Application.RequirementSources;

public interface ISrsIncrementalGenerationService
{
    // What incremental generation would create for a compared version, and why - and what it leaves alone. Read-only, no AI.
    // Null when the version does not exist or is in a project the caller is not a member of.
    Task<SrsIncrementalPlan?> PreviewAsync(Guid versionId, CancellationToken cancellationToken = default);

    // Runs ONE step of the previewed plan, after explicit confirmation. The step is planned again from the current state
    // first: a step already done is answered "alreadyDone" without an AI call; a step whose requirement changed since the
    // preview (token) or is no longer eligible is refused (409).
    Task<SrsIncrementalStepResult?> ExecuteStepAsync(Guid versionId, SrsIncrementalStepRequest request, CancellationToken cancellationToken = default);
}

// RequestId: the client's id for this run of the step (idempotency). A repeat with the same id returns the original result
// without an AI call. Optional for older clients: the step key and token then stand in for it.
public record SrsIncrementalStepRequest(string StepKey, string StepToken, bool Confirmed, Guid? RequestId = null);

// Incremental generation after an SRS version review (ADR-004 phase 4, decision 5).
//
// Which requirements: only those an accepted change of this version produced AND a reviewer approved - a new requirement
// whose draft was approved, or a modified one whose revision was approved (Uncertain items count once the BA matched them or
// added them as new). Everything else is listed with the reason it is not generated for: waiting for the BA, waiting for a
// reviewer, rejected by either, edited since approval, retired. Removed, retired and unchanged requirements are never
// generated for.
//
// What: only what is missing, or what a modification demonstrably affects -
//   user stories          - for an FR with no story (not rejected / retired) derived from it;
//   acceptance criteria   - for each such FR's stories that have no criteria (including the stories the previous step created);
//   test cases            - for an FR/NFR with no test case; for a modified one, when no test case was created since its
//                           revision was accepted (its existing tests verify the earlier wording: they stay as they are,
//                           flagged by the impact notices, for a person to update or retire).
// Existing artifacts are never regenerated, changed or approved. Design specifications, APIs, data entities, business rules
// and tasks are produced for the whole document by their own stage generators; incremental generation does not create
// them, and lists the ones a modification affects as left for review.
//
// How: the preview is the plan; each step carries a token over the requirement's version and approved version.
// The client runs the steps it confirmed one by one; each request plans again from the current state, so a retry after a
// partial failure does only what is still missing, and a repeated request finds its step done (no AI call, no duplicate).
// Phase 5 - database-backed, safe across API instances (IdempotencyStore): each request claims its request id (a repeat of a
// completed request returns the ORIGINAL result, no AI call), and each step claims a lock row while it runs (a second run of
// the same step anywhere is refused until the first ends). The generators' own fingerprints stop identical output on top. Everything generated is AI Generated
// (awaiting review) and goes through the normal approval workflow.
public class SrsIncrementalGenerationService : ISrsIncrementalGenerationService
{
    public const string StepStories = "UserStories";
    public const string StepCriteria = "AcceptanceCriteria";
    public const string StepTests = "TestCases";

    public const string RequestScope = "srs-incremental-step-request";
    public const string LockScope = "srs-incremental-step-lock";
    private static readonly TimeSpan StepLease = TimeSpan.FromMinutes(15);

    private readonly IAiReapDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly IUserStoryService _stories;
    private readonly ITestGenerationService _tests;
    private readonly ILogger<SrsIncrementalGenerationService> _logger;

    public SrsIncrementalGenerationService(
        IAiReapDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess, IUserStoryService stories,
        ITestGenerationService tests, ILogger<SrsIncrementalGenerationService>? logger = null)
    {
        _db = db;
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _stories = stories;
        _tests = tests;
        _logger = logger ?? NullLogger<SrsIncrementalGenerationService>.Instance;
    }

    public async Task<SrsIncrementalPlan?> PreviewAsync(Guid versionId, CancellationToken cancellationToken = default)
    {
        var version = await FindAsync(versionId, cancellationToken);
        return version is null ? null : await BuildAsync(version, cancellationToken);
    }

    public async Task<SrsIncrementalStepResult?> ExecuteStepAsync(
        Guid versionId, SrsIncrementalStepRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.StepKey) || string.IsNullOrWhiteSpace(request.StepToken))
        {
            throw new RequestValidationException("Name the previewed step to run (its key and token).");
        }

        if (!request.Confirmed)
        {
            throw new RequestValidationException("Nothing was generated: generation runs only after you confirm the previewed plan.");
        }

        var version = await FindAsync(versionId, cancellationToken);
        if (version is null)
        {
            return null;
        }

        if (!SrsChangeReviewRules.DeciderRoles.Any(_currentUser.IsInRole))
        {
            throw new UnauthorizedAccessException("Only a Business Analyst or Administrator can run incremental generation.");
        }

        // Phase 5: the request's idempotency claim, in the database. A completed request is answered with its ORIGINAL result
        // (what it created), with no AI call and nothing generated again - on any API instance.
        var store = new IdempotencyStore(_db);
        var requestKey = request.RequestId is { } rid ? rid.ToString("N") : $"{versionId:N}:{request.StepKey}:{request.StepToken}";
        var requestHash = IdempotencyStore.Hash(versionId, request.StepKey, request.StepToken, _currentUser.UserId);
        var claim = await store.ClaimAsync(version.ProjectId, RequestScope, requestKey, requestHash, _currentUser.UserId, StepLease,
            "This request id was already used for a different generation step. Nothing was generated.", cancellationToken);
        if (claim.State != IdempotencyClaimState.Acquired)
        {
            var settled = claim.State == IdempotencyClaimState.Completed
                ? claim.Record
                : await store.WaitAsync(RequestScope, requestKey, TimeSpan.FromSeconds(5), cancellationToken);
            if (settled?.Status == IdempotencyStatus.Completed)
            {
                return Replay(settled, await BuildAsync(version, cancellationToken));
            }

            if (settled?.Status == IdempotencyStatus.Failed)
            {
                throw IdempotencyStore.ToException(settled);
            }

            throw new ConflictException("This step is already running. Wait for it to finish, then preview the plan again; nothing is generated twice.");
        }

        try
        {
            var outcome = await ExecuteClaimedAsync(version, request, store, claim.Record, cancellationToken);
            return outcome;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.FailAsync(claim.Record, ex);
            throw;
        }
    }

    private static SrsIncrementalStepResult Replay(IdempotencyRecord record, SrsIncrementalPlan plan)
    {
        var stored = JsonSerializer.Deserialize<StoredStepResult>(record.ResultJson ?? "{}") ?? new StoredStepResult("alreadyDone", [], 0, string.Empty);
        return new SrsIncrementalStepResult(record.Key, stored.Outcome, stored.CreatedCodes, stored.SkippedDuplicates,
            stored.Message, plan, Replayed: true);
    }

    private sealed record StoredStepResult(string Outcome, IReadOnlyList<string> CreatedCodes, int SkippedDuplicates, string Message);

    private async Task<SrsIncrementalStepResult> ExecuteClaimedAsync(
        RequirementSource version, SrsIncrementalStepRequest request, IdempotencyStore store, IdempotencyRecord claim, CancellationToken cancellationToken)
    {
        var versionId = version.Id;
        var plan = await BuildAsync(version, cancellationToken);
        var step = plan.Steps.FirstOrDefault(s => s.Key == request.StepKey);
        if (step is null)
        {
            // Not in the plan any more: done already (a retry, a repeated request, or another user ran it), or its
            // requirement is no longer eligible - told apart, so a refusal is never reported as success.
            var requirementId = RequirementIdOf(request.StepKey);
            if (requirementId is not null && plan.Excluded.FirstOrDefault(x => x.ArtifactId == requirementId) is { } excluded)
            {
                throw new ConflictException($"Nothing was generated: {excluded.Code ?? excluded.Label} is no longer eligible. {excluded.Reason}");
            }

            if (requirementId is null || plan.Eligible.All(r => r.ArtifactId != requirementId))
            {
                throw new ConflictException("Nothing was generated: this step is not part of this version's plan. Preview the plan again.");
            }

            const string doneMessage = "Nothing to do: this step is already complete. Nothing was generated again.";
            await store.CompleteAsync(claim, JsonSerializer.Serialize(new StoredStepResult("alreadyDone", [], 0, doneMessage)), cancellationToken);
            return new SrsIncrementalStepResult(request.StepKey, "alreadyDone", [], 0, doneMessage, plan);
        }

        if (!string.Equals(step.Token, request.StepToken, StringComparison.Ordinal))
        {
            throw new ConflictException(
                $"Nothing was generated: {step.RequirementCode} or its downstream artifacts changed since the preview. Preview the plan again and confirm it.");
        }

        // One run of this step at a time, across requests and API instances: a database lock row (released when the step ends;
        // a crashed holder's lease expires). A second run of the step is refused while the first runs.
        var lockKey = $"{versionId:N}:{step.Key}";
        var stepLock = await store.ClaimAsync(version.ProjectId, LockScope, lockKey, IdempotencyStore.Hash(LockScope, lockKey), _currentUser.UserId,
            StepLease, "Step lock key reused.", cancellationToken, lockOnly: true);
        if (stepLock.State != IdempotencyClaimState.Acquired)
        {
            throw new ConflictException("This step is already running (started by another request). Wait for it to finish, then preview the plan again; nothing is generated twice.");
        }

        var created = new List<string>();
        var skipped = 0;
        try
        {
            switch (step.Kind)
            {
                case StepStories:
                {
                    var result = await _stories.GenerateStoriesForRequirementAsync(step.RequirementArtifactId, cancellationToken) ?? [];
                    created.AddRange(result.Select(a => a.Code));
                    skipped += Skipped(result);
                    break;
                }
                case StepCriteria:
                {
                    // The stories without criteria NOW (the previous step's stories included); each call is "only if missing",
                    // so a story completed by an earlier attempt of a retry is skipped without an AI call.
                    foreach (var storyId in await StoriesWithoutCriteriaAsync(step.RequirementArtifactId, cancellationToken))
                    {
                        var result = await _stories.GenerateAcceptanceCriteriaAsync(storyId, onlyIfMissing: true, cancellationToken) ?? [];
                        created.AddRange(result.Select(a => a.Code));
                        skipped += Skipped(result);
                    }

                    break;
                }
                case StepTests:
                {
                    var result = await _tests.GenerateAsync(step.RequirementArtifactId, cancellationToken) ?? [];
                    created.AddRange(result.Select(a => a.Code));
                    skipped += Skipped(result);
                    break;
                }
                default:
                    throw new ConflictException("Unknown step.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Released as failed: what was saved stays, and a retry generates only what is still missing.
            await store.FailAsync(stepLock.Record, ex);
            throw;
        }

        _logger.LogInformation(
            "SRS version {VersionId} incremental generation: {Step} for {Requirement} by {UserId}: {Created} created, {Skipped} duplicates skipped.",
            versionId, step.Kind, step.RequirementCode, _currentUser.UserId, created.Count, skipped);

        var message = created.Count == 0
            ? "Nothing new was created (the generator returned only what already exists)."
            : $"Created {created.Count}: {string.Join(", ", created)}. They are AI Generated and wait for review; nothing was approved.";
        var outcomeName = created.Count == 0 ? "nothingCreated" : "created";
        // The request's original result and the released lock, saved together.
        store.Complete(stepLock.Record, null);
        await store.CompleteAsync(claim, JsonSerializer.Serialize(new StoredStepResult(outcomeName, created, skipped, message)), cancellationToken);
        return new SrsIncrementalStepResult(step.Key, outcomeName, created, skipped, message, await BuildAsync(version, cancellationToken));
    }

    private static int Skipped(IReadOnlyList<Artifacts.ArtifactResponse> result) =>
        result is Artifacts.GeneratedArtifacts generated ? generated.SkippedDuplicates : 0;

    // ---- planning --------------------------------------------------------------------------------------------------

    private async Task<SrsIncrementalPlan> BuildAsync(RequirementSource version, CancellationToken cancellationToken)
    {
        var number = SrsVersions.VersionOf(version);
        var changes = await _db.SrsRequirementChanges.AsNoTracking().Where(c => c.VersionSourceId == version.Id).ToListAsync(cancellationToken);
        var changeIds = changes.Select(c => c.Id).ToList();
        var decisions = (await _db.SrsChangeDecisions.AsNoTracking().Where(d => changeIds.Contains(d.ChangeId)).ToListAsync(cancellationToken))
            .OrderBy(d => d.DecidedAt).ToLookup(d => d.ChangeId);
        var resultIds = changes.Select(c => c.ResultArtifactId).OfType<Guid>().Distinct().ToList();
        var results = await SrsChangeReviewRules.LoadResultsAsync(_db, resultIds, cancellationToken);
        var resultArtifacts = await _db.Artifacts.AsNoTracking().Where(a => resultIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, cancellationToken);

        var eligible = new List<(SrsIncrementalRequirement Requirement, Artifact Artifact, DateTime AcceptedAt)>();
        var excluded = new List<SrsIncrementalExclusion>();
        var notForGeneration = 0;

        foreach (var change in changes.OrderBy(c => c.LatestOriginalId ?? c.ExistingCode, StringComparer.OrdinalIgnoreCase))
        {
            if (change.Kind is RequirementChangeKind.Removed or RequirementChangeKind.Unchanged)
            {
                notForGeneration++;
                continue;
            }

            var label = change.LatestOriginalId ?? change.PreviousOriginalId ?? change.ExistingCode ?? "Requirement without an ID";
            var accept = decisions[change.Id].LastOrDefault(d => d.Decision == SrsChangeDecisionKind.Accept && d.ToStatus == ChangeReviewStatus.Accepted);
            var category = change.Kind switch
            {
                RequirementChangeKind.New => "new",
                RequirementChangeKind.Modified => "modified",
                _ when accept?.Resolution == SrsChangeResolution.MatchCandidate => "modified",
                _ when accept?.Resolution == SrsChangeResolution.AddAsNew => "new",
                _ => "uncertain"
            };
            var artifact = change.ResultArtifactId is { } rid ? resultArtifacts.GetValueOrDefault(rid) : null;
            var outcome = SrsChangeReviewRules.Outcome(change, change.ResultArtifactId is { } id ? results.GetValueOrDefault(id) : null,
                decisions[change.Id].LastOrDefault()?.Decision);

            void Exclude(string reason) => excluded.Add(new SrsIncrementalExclusion(
                change.Id, label, artifact?.Id ?? change.ExistingArtifactId, artifact?.Code ?? change.ExistingCode, category, outcome, reason));

            var reason = outcome switch
            {
                "open" => "Waiting for a Business Analyst decision. Nothing is generated for an unresolved change.",
                "modificationRequested" => "A modification was requested; waiting for the Business Analyst. Nothing is generated for an unresolved change.",
                "rejected" => "Rejected by the Business Analyst. Nothing is generated for a rejected change.",
                "superseded" => "Closed without a decision. Nothing is generated for it.",
                "resultMissing" => "The requirement this change produced no longer exists.",
                "awaitingApproval" => $"Waiting for a reviewer to approve {Describe(change, artifact)}. Generation waits for that approval.",
                "rejectedByReviewer" => $"The reviewer rejected {Describe(change, artifact)}. Nothing is generated for a rejected change.",
                "retired" => "Retired. Nothing is generated for a retired requirement.",
                _ => null
            };
            if (reason is not null || artifact is null || accept is null)
            {
                Exclude(reason ?? "Not approved. Nothing is generated for it.");
                continue;
            }

            // Approved - and still as approved: an edit since puts it back under review, and generation waits for that.
            if (!ArtifactStatusTransitions.IsApprovedOrLater(artifact.Status) || artifact.ApprovedVersion != artifact.CurrentVersion)
            {
                Exclude($"{artifact.Code} was edited after its approval (now v{artifact.CurrentVersion}, {artifact.Status}). Generation waits until the current version is approved.");
                continue;
            }

            if (artifact.ArtifactType == ArtifactType.RequirementAcceptanceCriterion)
            {
                Exclude($"{artifact.Code} is an acceptance criterion stated by the SRS: a requirement in its own right, from which nothing is generated.");
                continue;
            }

            eligible.Add((new SrsIncrementalRequirement(change.Id, artifact.Id, artifact.Code, label, artifact.ArtifactType.ToString(), category,
                artifact.ApprovedVersion ?? artifact.CurrentVersion), artifact, accept.DecidedAt));
        }

        var steps = new List<SrsIncrementalStep>();
        var untouched = new List<SrsIncrementalUntouched>();
        if (eligible.Count > 0)
        {
            var graph = await ImpactGraph.LoadAsync(_db, version.ProjectId, cancellationToken);
            foreach (var (requirement, artifact, acceptedAt) in eligible)
            {
                Plan(graph, requirement, artifact, acceptedAt, number, steps, untouched);
            }
        }

        return new SrsIncrementalPlan(
            version.Id, number, eligible.Select(e => e.Requirement).ToList(), excluded, steps,
            untouched.GroupBy(u => (u.ArtifactId, u.RequirementCode)).Select(g => g.First()).ToList(), notForGeneration,
            "AI Generated (awaiting review)",
            [
                "Nothing is approved automatically: every generated artifact is AI Generated and goes through the normal review and approval.",
                "Existing artifacts are never regenerated or changed. Those a modified requirement affects stay as they are, flagged by impact notices, for a person to review.",
                "Design specifications, APIs, data entities, business rules and tasks are generated for the whole document by their own stage generators; incremental generation does not create them."
            ]);
    }

    private void Plan(ImpactGraph graph, SrsIncrementalRequirement requirement, Artifact artifact, DateTime acceptedAt, int versionNumber,
        List<SrsIncrementalStep> steps, List<SrsIncrementalUntouched> untouched)
    {
        bool Active(Artifact a) => a.Status is not (ArtifactStatus.Rejected or ArtifactStatus.Retired);
        var rels = graph.Relationships;
        var all = graph.Artifacts;
        var stories = rels.Where(r => r.TargetArtifactId == artifact.Id && r.RelationshipType == RelationshipType.DerivedFrom)
            .Select(r => all.GetValueOrDefault(r.SourceArtifactId)).OfType<Artifact>()
            .Where(a => a.ArtifactType == ArtifactType.UserStory && Active(a)).DistinctBy(a => a.Id).OrderBy(a => a.Code).ToList();
        var tests = rels.Where(r => r.SourceArtifactId == artifact.Id && r.RelationshipType == RelationshipType.TestedBy)
            .Select(r => all.GetValueOrDefault(r.TargetArtifactId)).OfType<Artifact>()
            .Where(a => a.ArtifactType == ArtifactType.TestCase && Active(a)).DistinctBy(a => a.Id).OrderBy(a => a.Code).ToList();
        var modified = requirement.Category == "modified";
        var what = modified ? $"was modified in version {versionNumber} (v{artifact.CurrentVersion} approved)" : $"is new in version {versionNumber}";

        void Add(string kind, string key, IReadOnlyList<Artifact> targets, bool dependsOnEarlier, string description, string reason, int aiCalls) =>
            steps.Add(new SrsIncrementalStep(
                key, Token(key, artifact), kind, "create", artifact.Id, artifact.Code, requirement.Category,
                targets.Select(t => t.Id).ToList(), targets.Select(t => t.Code).ToList(), description, reason, dependsOnEarlier, aiCalls));

        if (artifact.ArtifactType == ArtifactType.FunctionalRequirement)
        {
            if (stories.Count == 0)
            {
                Add(StepStories, $"stories:{artifact.Id:N}", [], false,
                    $"Generate user stories for {artifact.Code}", $"{artifact.Code} {what} and has no user story.", 1);
                Add(StepCriteria, $"criteria:{artifact.Id:N}", [], true,
                    $"Generate acceptance criteria for the stories created for {artifact.Code}",
                    "A new story has no acceptance criteria. Runs after the stories are created; one AI call per story.", 1);
            }
            else
            {
                var hasCriteria = rels.Where(r => r.RelationshipType == RelationshipType.DerivedFrom
                                                  && all.GetValueOrDefault(r.SourceArtifactId)?.ArtifactType == ArtifactType.AcceptanceCriterion)
                    .Select(r => r.TargetArtifactId).ToHashSet();
                var missing = stories.Where(s => !hasCriteria.Contains(s.Id)).ToList();
                if (missing.Count > 0)
                {
                    Add(StepCriteria, $"criteria:{artifact.Id:N}", missing, false,
                        $"Generate acceptance criteria for {string.Join(", ", missing.Select(s => s.Code))}",
                        $"{artifact.Code} {what}; {(missing.Count == 1 ? "this story has" : "these stories have")} no acceptance criteria.", missing.Count);
                }
            }
        }

        if (artifact.ArtifactType is ArtifactType.FunctionalRequirement or ArtifactType.NonFunctionalRequirement)
        {
            if (tests.Count == 0)
            {
                Add(StepTests, $"tests:{artifact.Id:N}:v{artifact.CurrentVersion}", [], false,
                    $"Generate test cases for {artifact.Code}", $"{artifact.Code} {what} and has no test case.", 1);
            }
            else if (modified && tests.All(t => t.CreatedAt < acceptedAt))
            {
                Add(StepTests, $"tests:{artifact.Id:N}:v{artifact.CurrentVersion}", tests, false,
                    $"Generate test cases for revision v{artifact.CurrentVersion} of {artifact.Code}",
                    $"{artifact.Code} {what}. " + (tests.Count == 1
                        ? $"Its existing test case {tests[0].Code} verifies the earlier wording; it stays as it is, flagged for review, and new test cases cover the revision."
                        : $"Its {tests.Count} existing test cases ({string.Join(", ", tests.Select(t => t.Code))}) verify the earlier wording; they stay as they are, flagged for review, and new test cases cover the revision."), 1);
            }
        }

        // What a modification affects and is NOT regenerated: every existing downstream artifact, left for review.
        if (modified)
        {
            foreach (var step in graph.Walk(artifact.Id, SrsVersionImpactService.MaxHops).Where(s => Active(s.Artifact) && _currentUser.CanSee(s.Artifact)))
            {
                var a = step.Artifact;
                var reason = a.ArtifactType switch
                {
                    ArtifactType.TestCase => "Verifies the earlier wording. Left as it is (flagged for review); not regenerated.",
                    ArtifactType.DesignArtifact or ArtifactType.ApiSpecification or ArtifactType.DataEntity or ArtifactType.BusinessRule
                        or ArtifactType.ImplementationTask => "Generated for the whole document by its stage generator. Left as it is (flagged for review); not regenerated incrementally.",
                    _ => "Already exists. Left as it is (flagged for review); not regenerated."
                };
                untouched.Add(new SrsIncrementalUntouched(a.Id, a.Code, a.ArtifactType.ToString(), a.Status.ToString(), artifact.Code, step.Path, reason));
            }
        }
    }

    // The story ids of the requirement that have no acceptance criterion now (any status counts as having one, as for the
    // generator's own "only if missing"), in code order.
    private async Task<List<Guid>> StoriesWithoutCriteriaAsync(Guid requirementId, CancellationToken cancellationToken)
    {
        var storyIds = await _db.ArtifactRelationships
            .Where(r => r.TargetArtifactId == requirementId && r.RelationshipType == RelationshipType.DerivedFrom)
            .Select(r => r.SourceArtifactId).ToListAsync(cancellationToken);
        var stories = await _db.Artifacts
            .Where(a => storyIds.Contains(a.Id) && a.ArtifactType == ArtifactType.UserStory
                        && a.Status != ArtifactStatus.Rejected && a.Status != ArtifactStatus.Retired)
            .Select(a => new { a.Id, a.Code }).ToListAsync(cancellationToken);
        var ids = stories.Select(s => s.Id).ToList();
        var children = await _db.ArtifactRelationships
            .Where(r => ids.Contains(r.TargetArtifactId) && r.RelationshipType == RelationshipType.DerivedFrom)
            .Select(r => new { r.TargetArtifactId, r.SourceArtifactId }).ToListAsync(cancellationToken);
        var childIds = children.Select(c => c.SourceArtifactId).ToList();
        var criteria = (await _db.Artifacts.Where(a => childIds.Contains(a.Id) && a.ArtifactType == ArtifactType.AcceptanceCriterion)
            .Select(a => a.Id).ToListAsync(cancellationToken)).ToHashSet();
        var withCriteria = children.Where(c => criteria.Contains(c.SourceArtifactId)).Select(c => c.TargetArtifactId).ToHashSet();
        return stories.Where(s => !withCriteria.Contains(s.Id)).OrderBy(s => s.Code, StringComparer.Ordinal).Select(s => s.Id).ToList();
    }

    private static string Describe(SrsRequirementChange change, Artifact? artifact) =>
        change.ResultVersion is 1 or null
            ? $"the draft {artifact?.Code ?? change.ResultArtifactCode}"
            : $"revision v{change.ResultVersion} of {artifact?.Code ?? change.ResultArtifactCode}";

    // Binds a confirmation to what was previewed: the step and the requirement's current and approved version. Not the targets:
    // the criteria step's stories are created by the step before it, and every step re-reads what is missing when it runs.
    private static string Token(string key, Artifact requirement)
    {
        var text = $"{key}|{requirement.CurrentVersion}|{requirement.ApprovedVersion}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..20];
    }

    private static Guid? RequirementIdOf(string key)
    {
        var parts = key.Split(':');
        return parts.Length >= 2 && Guid.TryParseExact(parts[1], "N", out var id) ? id : null;
    }

    private async Task<RequirementSource?> FindAsync(Guid versionId, CancellationToken cancellationToken)
    {
        var version = await _db.RequirementSources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == versionId, cancellationToken);
        if (version is null || !await _projectAccess.IsMemberAsync(version.ProjectId, cancellationToken))
        {
            return null;
        }

        if (!_currentUser.CanReadRawSources())
        {
            throw new UnauthorizedAccessException("SRS version generation plans are not available to your role; use the approved requirements.");
        }

        if (!SrsVersions.IsLaterVersion(version) || version.ProcessingStatus != SrsVersionStatus.Processed)
        {
            throw new ConflictException("Incremental generation is planned for a compared later version of an SRS document. Compare the version first.");
        }

        return version;
    }
}

// The preview: eligible requirements, excluded ones with the reason, the steps (in order), the existing artifacts a
// modification affects that are left unchanged, how many changes are never generated for (removed, unchanged), the status
// generated artifacts get, and fixed notes.
public record SrsIncrementalPlan(
    Guid VersionId, int VersionNumber, IReadOnlyList<SrsIncrementalRequirement> Eligible, IReadOnlyList<SrsIncrementalExclusion> Excluded,
    IReadOnlyList<SrsIncrementalStep> Steps, IReadOnlyList<SrsIncrementalUntouched> LeftUnchanged, int NotForGeneration,
    string ResultStatus, IReadOnlyList<string> Notes);

public record SrsIncrementalRequirement(Guid ChangeId, Guid ArtifactId, string Code, string Label, string ArtifactType, string Category, int ApprovedVersion);

public record SrsIncrementalExclusion(Guid ChangeId, string Label, Guid? ArtifactId, string? Code, string Category, string Outcome, string Reason);

// Kind: UserStories | AcceptanceCriteria | TestCases. TargetIds: the stories (criteria) or the existing tests (a modified
// requirement's tests, kept). DependsOnEarlierStep: runs on what the previous step creates. AiCalls: an estimate.
public record SrsIncrementalStep(
    string Key, string Token, string Kind, string Action, Guid RequirementArtifactId, string RequirementCode, string RequirementCategory,
    IReadOnlyList<Guid> TargetIds, IReadOnlyList<string> TargetCodes, string Description, string Reason, bool DependsOnEarlierStep, int AiCalls);

public record SrsIncrementalUntouched(Guid ArtifactId, string Code, string ArtifactType, string Status, string RequirementCode, string Path, string Reason);

// Outcome: created | nothingCreated | alreadyDone. Plan: the plan as it is now (the step gone once complete).
// Replayed: a repeat of a request that already completed - its original result, nothing generated again.
public record SrsIncrementalStepResult(
    string StepKey, string Outcome, IReadOnlyList<string> CreatedCodes, int SkippedDuplicates, string Message, SrsIncrementalPlan Plan,
    bool Replayed = false);
