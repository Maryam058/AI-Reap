using System.Text.Json;
using System.Text.Json.Nodes;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts;
using AiReap.Application.Artifacts.Payloads;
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

public interface ISrsChangeReviewService
{
    // Records one decision on one change of a compared version and applies its effect, all in one save (ADR-004 phase 3).
    // Null when the version or change does not exist or is in a project the caller is not a member of (not told apart).
    // 409 when the change is not open for that decision, was decided at the same moment, or the requirement it affects
    // changed since the comparison. A repeated request (same RequestId) is answered with the decision it already made.
    Task<SrsChangeDecisionResult?> DecideAsync(Guid versionId, Guid changeId, SrsChangeDecisionRequest request, CancellationToken cancellationToken = default);
}

public record SrsChangeDecisionRequest(
    SrsChangeDecisionKind Decision, string? Comment, Guid RequestId,
    SrsChangeResolution Resolution = SrsChangeResolution.Default, Guid? CandidateArtifactId = null);

// Replayed: the request had already been decided (same RequestId); nothing was decided again.
public record SrsChangeDecisionResult(bool Replayed, SrsChangeDecisionResponse Decision, SrsComparisonResponse Comparison);

// SRS version review (ADR-004 phase 3). A Business Analyst decides each change a comparison found; the effect of an
// accepted change goes through the project's existing workflow - it never approves anything:
//   New (or an Uncertain item taken as new)  -> a Draft requirement authored by the deciding BA; approved as any draft is.
//   Modified (or an Uncertain item matched to the candidate the BA names)
//                                            -> a new version of that requirement (option A): an approved one goes to
//                                               UnderReview while ApprovedVersion keeps the approved content; a reviewer
//                                               other than the deciding BA approves it (ArtifactService), and a rejection
//                                               of it restores the approved content (never demotes the requirement).
//   Unchanged with an ID change              -> the new source ID recorded (provenance only, as an NFR target
//                                               confirmation: status and approval kept).
//   Removed                                  -> a retirement PROPOSAL; a reviewer who is neither the proposer nor the
//                                               requirement's author approves it (the artifact becomes Retired, history and
//                                               links kept, downstream flagged by impact notices) or rejects it.
// Reject and RequestModification change no artifact. Uncertain items are never matched without the BA naming the
// candidate. Nothing downstream is generated or regenerated.
//
// Safety: every decision is a row (who, acting role, when, comment, version) saved in the SAME save as its effect and the
// change's new review status. ReviewStatus is a concurrency token and every artifact written is token-checked
// (CurrentVersion / RowVersion), so of two decisions made at the same moment one wins and the other changes nothing
// (409). A decision is also refused when the requirement it affects changed since the comparison. RequestId is unique:
// a retried request finds its decision instead of deciding twice.
public class SrsChangeReviewService : ISrsChangeReviewService
{
    public const int MaxCommentLength = 2000;

    private readonly IAiReapDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly IImpactAnalysisService _impact;
    private readonly ISrsVersionProcessingService _comparisons;
    private readonly ILogger<SrsChangeReviewService> _logger;

    public SrsChangeReviewService(
        IAiReapDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess, IImpactAnalysisService impact,
        ISrsVersionProcessingService comparisons, ILogger<SrsChangeReviewService>? logger = null)
    {
        _db = db;
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _impact = impact;
        _comparisons = comparisons;
        _logger = logger ?? NullLogger<SrsChangeReviewService>.Instance;
    }

    public async Task<SrsChangeDecisionResult?> DecideAsync(
        Guid versionId, Guid changeId, SrsChangeDecisionRequest request, CancellationToken cancellationToken = default)
    {
        Validate(request);

        var version = await _db.RequirementSources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == versionId, cancellationToken);
        if (version is null || !await _projectAccess.IsMemberAsync(version.ProjectId, cancellationToken))
        {
            return null;
        }

        if (!_currentUser.CanReadRawSources())
        {
            throw new UnauthorizedAccessException("SRS version reviews are not available to your role; use the approved requirements.");
        }

        EnsureRole(request.Decision);

        if (!SrsVersions.IsLaterVersion(version) || version.ProcessingStatus != SrsVersionStatus.Processed)
        {
            throw new ConflictException("Only the changes of a compared later version are reviewed.");
        }

        // A request already decided (also one recorded before idempotency records existed): answered with its decision.
        if (await ReplayAsync(versionId, changeId, request, cancellationToken) is { } replay)
        {
            return replay;
        }

        // Phase 5: claim the request id in the database before anything else (IdempotencyStore). Of identical requests sent at
        // once - or retried, or handled by another API instance - one does the work; the others wait for its stored outcome and
        // receive the same decision (or the same refusal), never a misleading 409.
        var store = new IdempotencyStore(_db);
        var key = request.RequestId.ToString("N");
        var hash = IdempotencyStore.Hash(versionId, changeId, request.Decision, request.Resolution, request.CandidateArtifactId, _currentUser.UserId);
        var claim = await store.ClaimAsync(version.ProjectId, IdempotencyScope, key, hash, _currentUser.UserId, ClaimLease, ReusedRequestMessage, cancellationToken);
        if (claim.State != IdempotencyClaimState.Acquired)
        {
            var settled = claim.State == IdempotencyClaimState.Completed
                ? claim.Record
                : await store.WaitAsync(IdempotencyScope, key, DuplicateWait, cancellationToken);
            if (settled?.Status == IdempotencyStatus.Completed)
            {
                return await ReplayAsync(versionId, changeId, request, cancellationToken)
                       ?? throw new ConflictException("The decision this request made could not be read back. Refresh to see it.");
            }

            if (settled?.Status == IdempotencyStatus.Failed)
            {
                throw IdempotencyStore.ToException(settled);
            }

            throw new ConflictException("The same request is still being processed. Wait a moment and refresh; it is never decided twice.");
        }

        try
        {
            var result = await DecideClaimedAsync(version, changeId, request, store, claim.Record, cancellationToken);
            if (result is null)
            {
                await store.FailAsync(claim.Record, new ConflictException("This change does not exist in this version."));
            }

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var outcome = ex is DbUpdateConcurrencyException
                ? new ConflictException(
                    "This change was decided, or the requirement it affects was edited, at the same moment. Nothing was saved; refresh and review it again.")
                : ex;
            await store.FailAsync(claim.Record, outcome);
            if (ReferenceEquals(outcome, ex)) throw;
            throw outcome;
        }
    }

    public const string IdempotencyScope = "srs-change-decision";
    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DuplicateWait = TimeSpan.FromSeconds(30);
    private const string ReusedRequestMessage = "This request id was already used for a different decision. Nothing was saved.";

    // The work of a claimed request: the decision, its effect, the change's new status and the completed claim, in ONE save.
    private async Task<SrsChangeDecisionResult?> DecideClaimedAsync(
        RequirementSource version, Guid changeId, SrsChangeDecisionRequest request, IdempotencyStore store, IdempotencyRecord claim,
        CancellationToken cancellationToken)
    {
        var change = await _db.SrsRequirementChanges.FirstOrDefaultAsync(c => c.Id == changeId && c.VersionSourceId == version.Id, cancellationToken);
        if (change is null)
        {
            return null;
        }

        EnsureAllowed(change, request);
        var staged = change.StagedRequirementId is { } stagedId
            ? await _db.SrsStagedRequirements.AsNoTracking().FirstOrDefaultAsync(s => s.Id == stagedId, cancellationToken)
            : null;

        SrsChangeDecision decision = null!;
        await ArtifactPersistence.SaveAsync(_db, async ct =>
        {
            decision = await ApplyAsync(version, change, staged, request, ct);
            store.Complete(claim, decision.Id.ToString());
        }, cancellationToken);

        _logger.LogInformation(
            "SRS change {ChangeId} of version {VersionId}: {Decision} by {UserId} ({Role}) -> {Status}{Result}.",
            change.Id, version.Id, request.Decision, _currentUser.UserId, decision.ReviewerRole, decision.ToStatus,
            decision.ResultArtifactCode is null ? string.Empty : $" ({decision.ResultArtifactCode} v{decision.ResultVersion})");
        var comparison = (await _comparisons.GetComparisonAsync(version.Id, cancellationToken))!;
        return new SrsChangeDecisionResult(false, SrsChangeDecisionResponse.From(decision), comparison);
    }

    private static void Validate(SrsChangeDecisionRequest request)
    {
        if (request.RequestId == Guid.Empty)
        {
            throw new RequestValidationException("A request id is required, so that a repeated request is not decided twice.");
        }

        if (!Enum.IsDefined(request.Decision) || request.Decision == SrsChangeDecisionKind.Supersede)
        {
            throw new RequestValidationException("Unknown decision.");
        }

        if (!Enum.IsDefined(request.Resolution))
        {
            throw new RequestValidationException("Unknown resolution.");
        }

        if (request.Comment is { Length: > MaxCommentLength })
        {
            throw new RequestValidationException($"The comment is limited to {MaxCommentLength} characters.");
        }

        if (request.Decision is SrsChangeDecisionKind.Reject or SrsChangeDecisionKind.RequestModification or SrsChangeDecisionKind.RejectRetirement
            && string.IsNullOrWhiteSpace(request.Comment))
        {
            throw new RequestValidationException(request.Decision == SrsChangeDecisionKind.RequestModification
                ? "Say what needs to change: a comment is required to request a modification."
                : "A reason is required to reject a change.");
        }
    }

    // The BA decides changes; the retirement step is a review decision (Reviewer, BA or Administrator - not the proposer).
    private void EnsureRole(SrsChangeDecisionKind decision)
    {
        var allowed = decision is SrsChangeDecisionKind.ApproveRetirement or SrsChangeDecisionKind.RejectRetirement
            ? SrsChangeReviewRules.RetirementReviewerRoles
            : SrsChangeReviewRules.DeciderRoles;
        if (!allowed.Any(_currentUser.IsInRole))
        {
            throw new UnauthorizedAccessException(decision is SrsChangeDecisionKind.ApproveRetirement or SrsChangeDecisionKind.RejectRetirement
                ? "Only a Reviewer, Business Analyst or Administrator can decide a retirement."
                : "Only a Business Analyst or Administrator can decide SRS version changes.");
        }
    }

    private static void EnsureAllowed(SrsRequirementChange change, SrsChangeDecisionRequest request)
    {
        if (!SrsChangeReviewRules.RequiresDecision(change.Kind, change.IdChanged))
        {
            throw new ConflictException("This requirement is unchanged in the new version; it needs no decision.");
        }

        var allowed = SrsChangeReviewRules.AllowedDecisions(change.Kind, change.ReviewStatus);
        if (!allowed.Contains(request.Decision))
        {
            throw new ConflictException(change.ReviewStatus switch
            {
                ChangeReviewStatus.Accepted => "This change was already accepted. Refresh to see the decision.",
                ChangeReviewStatus.Rejected => "This change was already rejected. Refresh to see the decision.",
                ChangeReviewStatus.Superseded => "A later version of the document was compared since; this change is closed. Review that version's changes instead.",
                ChangeReviewStatus.RetirementProposed => "The retirement of this requirement was proposed and now waits for a reviewer to approve or reject it.",
                _ when request.Decision is SrsChangeDecisionKind.ApproveRetirement or SrsChangeDecisionKind.RejectRetirement =>
                    "No retirement was proposed for this change.",
                _ => $"This change cannot be decided that way now. Allowed: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}."
            });
        }

        var uncertainAccept = change.Kind == RequirementChangeKind.Uncertain && request.Decision == SrsChangeDecisionKind.Accept;
        if (uncertainAccept && request.Resolution == SrsChangeResolution.Default)
        {
            throw new RequestValidationException(
                "An uncertain match is never merged by itself: say whether it is one of the candidates (and which) or a new requirement.");
        }

        if (!uncertainAccept && request.Resolution != SrsChangeResolution.Default)
        {
            throw new RequestValidationException("Only an uncertain match is resolved by naming a candidate or taking it as new.");
        }

        if (uncertainAccept && request.Resolution == SrsChangeResolution.MatchCandidate && request.CandidateArtifactId is null)
        {
            throw new RequestValidationException("Name the candidate this requirement is.");
        }

        if (request.CandidateArtifactId is not null && request.Resolution != SrsChangeResolution.MatchCandidate)
        {
            throw new RequestValidationException("A candidate is named only when the requirement is matched to it.");
        }
    }

    private async Task<SrsChangeDecisionResult?> ReplayAsync(Guid versionId, Guid changeId, SrsChangeDecisionRequest request, CancellationToken cancellationToken)
    {
        var earlier = await _db.SrsChangeDecisions.AsNoTracking().FirstOrDefaultAsync(d => d.RequestId == request.RequestId, cancellationToken);
        if (earlier is null)
        {
            return null;
        }

        if (earlier.ChangeId != changeId || earlier.VersionSourceId != versionId || earlier.Decision != request.Decision
            || earlier.ReviewerUserId != _currentUser.UserId)
        {
            throw new ConflictException("This request id was already used for a different decision. Nothing was saved.");
        }

        var comparison = (await _comparisons.GetComparisonAsync(versionId, cancellationToken))!;
        return new SrsChangeDecisionResult(true, SrsChangeDecisionResponse.From(earlier), comparison);
    }

    private async Task<SrsChangeDecision> ApplyAsync(
        RequirementSource version, SrsRequirementChange change, SrsStagedRequirement? staged, SrsChangeDecisionRequest request, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var from = change.ReviewStatus;
        var comment = string.IsNullOrWhiteSpace(request.Comment) ? null : request.Comment.Trim();
        ChangeReviewStatus to;
        Artifact? result = null;

        switch (request.Decision)
        {
            case SrsChangeDecisionKind.Accept when change.Kind == RequirementChangeKind.Removed:
                result = await ProposeRetirementAsync(change, ct);
                to = ChangeReviewStatus.RetirementProposed;
                break;
            case SrsChangeDecisionKind.Accept:
                result = await AcceptAsync(version, change, Need(staged), request, comment, now, ct);
                to = ChangeReviewStatus.Accepted;
                break;
            case SrsChangeDecisionKind.ApproveRetirement:
                result = await RetireAsync(version, change, comment, now, ct);
                to = ChangeReviewStatus.Accepted;
                break;
            case SrsChangeDecisionKind.RejectRetirement:
                EnsureNotProposerOrAuthor(change, await FindArtifactAsync(change.ResultArtifactId ?? change.ExistingArtifactId, ct));
                to = ChangeReviewStatus.Rejected;
                break;
            case SrsChangeDecisionKind.Reject:
                to = ChangeReviewStatus.Rejected;
                break;
            case SrsChangeDecisionKind.RequestModification:
                to = ChangeReviewStatus.ModificationRequested;
                break;
            default:
                throw new RequestValidationException("Unknown decision.");
        }

        var decision = new SrsChangeDecision
        {
            Id = Guid.NewGuid(),
            ChangeId = change.Id,
            VersionSourceId = version.Id,
            ProjectId = version.ProjectId,
            VersionNumber = SrsVersions.VersionOf(version),
            Decision = request.Decision,
            Resolution = request.Resolution,
            CandidateArtifactId = request.CandidateArtifactId,
            FromStatus = from,
            ToStatus = to,
            ReviewerUserId = _currentUser.UserId,
            ReviewerRole = SrsChangeReviewRules.ActingRole(_currentUser, request.Decision),
            DecidedAt = now,
            Comment = comment,
            ResultArtifactId = result?.Id ?? (request.Decision == SrsChangeDecisionKind.RejectRetirement ? change.ResultArtifactId : null),
            ResultArtifactCode = result?.Code ?? (request.Decision == SrsChangeDecisionKind.RejectRetirement ? change.ResultArtifactCode : null),
            ResultVersion = result?.CurrentVersion ?? (request.Decision == SrsChangeDecisionKind.RejectRetirement ? change.ResultVersion : null),
            RequestId = request.RequestId
        };
        _db.SrsChangeDecisions.Add(decision);

        // The change's own status moves under its token, in the same save as the decision and its effect.
        change.ReviewStatus = to;
        change.DecidedByUserId = _currentUser.UserId;
        change.DecidedAt = now;
        if (result is not null)
        {
            change.ResultArtifactId = result.Id;
            change.ResultArtifactCode = result.Code;
            change.ResultVersion = result.CurrentVersion;
        }

        return decision;
    }

    private static SrsStagedRequirement Need(SrsStagedRequirement? staged) =>
        staged ?? throw new ConflictException("The extracted requirement of this change is missing, so it cannot be accepted. Compare the version again.");

    private async Task<Artifact> AcceptAsync(
        RequirementSource version, SrsRequirementChange change, SrsStagedRequirement staged, SrsChangeDecisionRequest request, string? comment,
        DateTime now, CancellationToken ct)
    {
        switch (change.Kind)
        {
            case RequirementChangeKind.New:
            case RequirementChangeKind.Uncertain when request.Resolution == SrsChangeResolution.AddAsNew:
                return await CreateRequirementAsync(version, change, staged, comment, now, ct);

            case RequirementChangeKind.Uncertain:
            {
                var candidates = SrsChangeReviewRules.Candidates(change.CandidatesJson);
                var candidate = candidates.FirstOrDefault(c => c.ArtifactId == request.CandidateArtifactId)
                                ?? throw new RequestValidationException("That requirement is not one of this item's candidates.");
                var target = await LiveTargetAsync(candidate.ArtifactId, candidate.Version, staged, change, ct);
                return await ReviseAsync(version, change, staged, target, comment, now, ct);
            }

            case RequirementChangeKind.Modified:
            {
                var target = await LiveTargetAsync(change.ExistingArtifactId, change.ExistingArtifactVersion, staged, change, ct);
                return await ReviseAsync(version, change, staged, target, comment, now, ct);
            }

            case RequirementChangeKind.Unchanged:
            {
                var target = await LiveTargetAsync(change.ExistingArtifactId, change.ExistingArtifactVersion, staged, change, ct);
                return ConfirmNewId(version, change, staged, target, comment, now);
            }

            default:
                throw new ConflictException("This change cannot be accepted.");
        }
    }

    // New: a Draft requirement authored by the deciding BA (so the author rule keeps them from approving it), listed under
    // the document (its version-1 source, where the workspace shows it) while its passage and evidence point at the version
    // that states it. Never a second requirement for an ID or words the project already has.
    private async Task<Artifact> CreateRequirementAsync(
        RequirementSource version, SrsRequirementChange change, SrsStagedRequirement staged, string? comment, DateTime now, CancellationToken ct)
    {
        var type = SrsChangeReviewRules.ArtifactTypeOf(staged.Kind);
        var live = await _db.Artifacts
            .Where(a => a.ProjectId == version.ProjectId && a.ArtifactType == type && !ArtifactStatusTransitions.InactiveStatuses.Contains(a.Status))
            .Select(a => new { a.Code, a.DataJson })
            .ToListAsync(ct);
        foreach (var existing in live)
        {
            var (originalId, originalText) = SrsChangeReviewRules.OriginalOf(existing.DataJson);
            var sameId = staged.OriginalId is not null && originalId is not null
                         && SrsStaging.NormalizeId(originalId) == SrsStaging.NormalizeId(staged.OriginalId);
            var sameWords = staged.OriginalId is null && staged.OriginalText is not null && originalText is not null
                            && SrsVersions.NormalizedText(originalText).Equals(SrsVersions.NormalizedText(staged.OriginalText), StringComparison.OrdinalIgnoreCase);
            if (sameId || sameWords)
            {
                throw new ConflictException(
                    $"{existing.Code} already states {(sameId ? staged.OriginalId : "these words")}; a second requirement is not created. Compare the version again to see it matched.");
            }
        }

        var documentId = SrsVersions.DocumentIdOf(version);
        var code = (await ArtifactCodeGenerator.ReserveCodesAsync(_db, version.ProjectId, type, 1, ct))[0];
        var data = SrsChangeReviewRules.WithVersionProvenance(JsonNode.Parse(staged.PayloadJson) as JsonObject ?? new JsonObject(), version, change);
        var extras = SrsChangeReviewRules.ExtrasOf(staged.ExtrasJson);
        var artifact = new Artifact
        {
            Id = Guid.NewGuid(),
            ProjectId = version.ProjectId,
            ArtifactType = type,
            Code = code,
            Title = staged.Title,
            Priority = type == ArtifactType.FunctionalRequirement
                ? Enum.TryParse<ArtifactPriority>(extras.Priority, ignoreCase: true, out var priority) ? priority : ArtifactPriority.Medium
                : null,
            Status = ArtifactStatus.Draft,
            Origin = ArtifactOrigin.Ai,
            RequirementSourceId = documentId,
            DataJson = data.ToJsonString(),
            CurrentVersion = 1,
            CreatedByUserId = _currentUser.UserId,
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.Artifacts.Add(artifact);
        _db.ArtifactVersions.Add(Snapshot(artifact, now,
            $"Added from SRS version {SrsVersions.VersionOf(version)}{Id(staged.OriginalId)}: change accepted{Comment(comment)}", ArtifactOrigin.Ai));

        if (SrsChangeReviewRules.FingerprintOf(type, staged) is { } fingerprint)
        {
            var existing = await ArtifactFingerprints.ExistingAsync(_db, documentId, [type], ct);
            if (!existing.Contains((type, fingerprint)))
            {
                _db.ArtifactFingerprints.Add(ArtifactFingerprints.Record(artifact, fingerprint, now));
            }
        }

        // FR -DerivedFrom-> BO, for the recorded objectives the document version names (as accepting a suggestion does).
        if (type == ArtifactType.FunctionalRequirement && extras.ObjectiveCodes.Count > 0)
        {
            var codes = extras.ObjectiveCodes;
            var objectives = await _db.Artifacts
                .Where(a => a.ProjectId == version.ProjectId && a.ArtifactType == ArtifactType.BusinessObjective && codes.Contains(a.Code)
                            && !ArtifactStatusTransitions.InactiveStatuses.Contains(a.Status))
                .ToListAsync(ct);
            GenerationSupport.LinkToRelated(_db, artifact, objectives, RelationshipType.DerivedFrom, now);
        }

        return artifact;
    }

    // The existing requirement a change affects, tracked for the update: in the project, of the staged item's kind, still
    // active, and unchanged since the comparison (or since the candidate was offered).
    private async Task<Artifact> LiveTargetAsync(Guid? artifactId, int? comparedVersion, SrsStagedRequirement staged, SrsRequirementChange change, CancellationToken ct)
    {
        var target = await FindArtifactAsync(artifactId, ct);
        if (target is null || target.ProjectId != change.ProjectId)
        {
            throw new ConflictException("The requirement this change affects no longer exists. Compare the version again.");
        }

        if (target.ArtifactType != SrsChangeReviewRules.ArtifactTypeOf(staged.Kind))
        {
            throw new RequestValidationException($"{target.Code} is not the same kind of requirement as this item.");
        }

        if (ArtifactStatusTransitions.IsInactive(target.Status))
        {
            throw new ConflictException($"{target.Code} is {(target.Status == ArtifactStatus.Retired ? "retired" : "rejected")}; this change cannot be applied to it.");
        }

        if (comparedVersion is { } seen && seen != target.CurrentVersion)
        {
            throw new ConflictException(
                $"{target.Code} changed since the comparison (v{seen} then, v{target.CurrentVersion} now), so this change may no longer describe it. Nothing was saved; compare the version again.");
        }

        var claimed = await _db.SrsRequirementChanges.AsNoTracking()
            .AnyAsync(c => c.VersionSourceId == change.VersionSourceId && c.Id != change.Id && c.ResultArtifactId == target.Id
                           && c.ReviewStatus == ChangeReviewStatus.Accepted, ct);
        if (claimed)
        {
            throw new ConflictException($"Another change of this version was already applied to {target.Code}. Nothing was saved.");
        }

        return target;
    }

    // Option A: a new version of the requirement with the version's statement. An approved requirement goes to UnderReview
    // and keeps ApprovedVersion (the approved content stays identified and is restored if the revision is rejected);
    // downstream work is flagged by impact notices, never changed.
    private async Task<Artifact> ReviseAsync(
        RequirementSource version, SrsRequirementChange change, SrsStagedRequirement staged, Artifact target, string? comment, DateTime now, CancellationToken ct)
    {
        var previous = JsonNode.Parse(string.IsNullOrWhiteSpace(target.DataJson) ? "{}" : target.DataJson) as JsonObject ?? new JsonObject();
        var revised = SrsChangeReviewRules.Merge(previous, JsonNode.Parse(staged.PayloadJson) as JsonObject ?? new JsonObject());
        target.DataJson = SrsChangeReviewRules.WithVersionProvenance(revised, version, change).ToJsonString();
        target.Title = staged.Title;

        var wasApproved = ArtifactStatusTransitions.IsApprovedOrLater(target.Status);
        if (wasApproved)
        {
            target.Status = ArtifactStatus.UnderReview;
        }

        var reason = $"Revised from SRS version {SrsVersions.VersionOf(version)}{Id(staged.OriginalId)}: change accepted{Comment(comment)}"
                     + (wasApproved ? $"; approved v{target.ApprovedVersion} stays the approved version until a reviewer approves this one" : string.Empty);
        AddVersion(target, now, reason, ArtifactOrigin.Ai);

        if (wasApproved)
        {
            await _impact.StageNoticesForChangeAsync(target, ct);
        }

        return target;
    }

    // An ID change confirmed: the requirement now cites the version's ID (and passage). Its content, status and approval
    // are unchanged - provenance, recorded as a version like an NFR target confirmation.
    private Artifact ConfirmNewId(
        RequirementSource version, SrsRequirementChange change, SrsStagedRequirement staged, Artifact target, string? comment, DateTime now)
    {
        var data = JsonNode.Parse(string.IsNullOrWhiteSpace(target.DataJson) ? "{}" : target.DataJson) as JsonObject ?? new JsonObject();
        var stagedData = JsonNode.Parse(staged.PayloadJson) as JsonObject ?? new JsonObject();
        SrsChangeReviewRules.ReplaceId(data, change.PreviousOriginalId, staged.OriginalId, SrsChangeReviewRules.Lookup(stagedData, "OriginalPassage"));
        target.DataJson = SrsChangeReviewRules.WithVersionProvenance(data, version, change).ToJsonString();
        AddVersion(target, now,
            $"Source ID changed from {change.PreviousOriginalId ?? "none"} to {staged.OriginalId ?? "none"} in SRS version {SrsVersions.VersionOf(version)}: confirmed{Comment(comment)}; content, status and approval unchanged",
            ArtifactOrigin.Human);
        return target;
    }

    // Removed, step 1: only proposed. The artifact is not touched; the version it had is recorded so the reviewer decides on
    // the requirement as it was proposed.
    private async Task<Artifact> ProposeRetirementAsync(SrsRequirementChange change, CancellationToken ct)
    {
        var target = await FindArtifactAsync(change.ExistingArtifactId, ct);
        if (target is null || target.ProjectId != change.ProjectId)
        {
            throw new ConflictException("The requirement this change affects no longer exists. Compare the version again.");
        }

        if (!ArtifactStatusTransitions.CanRetire(target.Status))
        {
            throw new ConflictException($"{target.Code} is already {(target.Status == ArtifactStatus.Retired ? "retired" : "rejected")}.");
        }

        if (change.ExistingArtifactVersion is { } seen && seen != target.CurrentVersion)
        {
            throw new ConflictException(
                $"{target.Code} changed since the comparison (v{seen} then, v{target.CurrentVersion} now). Nothing was saved; compare the version again.");
        }

        return target;
    }

    // Removed, step 2: a reviewer who is neither the proposer nor the requirement's author approves it. The artifact becomes
    // Retired in a new version (history kept, approval history kept, links kept), and everything downstream is flagged.
    private async Task<Artifact> RetireAsync(RequirementSource version, SrsRequirementChange change, string? comment, DateTime now, CancellationToken ct)
    {
        var target = await FindArtifactAsync(change.ResultArtifactId ?? change.ExistingArtifactId, ct);
        if (target is null || target.ProjectId != change.ProjectId)
        {
            throw new ConflictException("The requirement this change affects no longer exists. Nothing was saved.");
        }

        EnsureNotProposerOrAuthor(change, target);
        if (!ArtifactStatusTransitions.CanRetire(target.Status))
        {
            throw new ConflictException($"{target.Code} is already {(target.Status == ArtifactStatus.Retired ? "retired" : "rejected")}.");
        }

        if (change.ResultVersion is { } proposed && proposed != target.CurrentVersion)
        {
            throw new ConflictException(
                $"{target.Code} changed since its retirement was proposed (v{proposed} then, v{target.CurrentVersion} now). Nothing was saved; reject this retirement and compare the version again.");
        }

        var was = target.Status;
        target.Status = ArtifactStatus.Retired;
        AddVersion(target, now,
            $"Retired: removed in SRS version {SrsVersions.VersionOf(version)}; retirement approved (was {was}){Comment(comment)}", ArtifactOrigin.Human);
        _db.ArtifactReviews.Add(new ArtifactReview
        {
            Id = Guid.NewGuid(),
            ArtifactId = target.Id,
            ReviewerUserId = _currentUser.UserId,
            ReviewerRole = SrsChangeReviewRules.ActingRole(_currentUser, SrsChangeDecisionKind.ApproveRetirement),
            Decision = ReviewDecision.CommentOnly,
            Comment = $"Retirement approved: removed in SRS version {SrsVersions.VersionOf(version)}.{(comment is null ? string.Empty : " " + comment)}",
            ReviewedAt = now,
            VersionNumber = target.CurrentVersion
        });
        await _impact.StageNoticesForChangeAsync(target, ct);
        return target;
    }

    private void EnsureNotProposerOrAuthor(SrsRequirementChange change, Artifact? target)
    {
        if (change.DecidedByUserId == _currentUser.UserId)
        {
            throw new UnauthorizedAccessException("You proposed this retirement; another Reviewer, Business Analyst or Administrator must decide it.");
        }

        if (target is not null && target.CreatedByUserId == _currentUser.UserId)
        {
            throw new UnauthorizedAccessException($"You are the author of {target.Code}; another Reviewer, Business Analyst or Administrator must decide its retirement.");
        }
    }

    private async Task<Artifact?> FindArtifactAsync(Guid? id, CancellationToken ct) =>
        id is { } artifactId ? await _db.Artifacts.FirstOrDefaultAsync(a => a.Id == artifactId, ct) : null;

    private void AddVersion(Artifact artifact, DateTime now, string reason, ArtifactOrigin origin)
    {
        artifact.CurrentVersion += 1;
        artifact.UpdatedByUserId = _currentUser.UserId;
        artifact.UpdatedAt = now;
        _db.ArtifactVersions.Add(Snapshot(artifact, now, reason, origin));
    }

    private ArtifactVersion Snapshot(Artifact artifact, DateTime now, string reason, ArtifactOrigin origin) => new()
    {
        Id = Guid.NewGuid(),
        ArtifactId = artifact.Id,
        VersionNumber = artifact.CurrentVersion,
        DataSnapshotJson = artifact.DataJson,
        Title = artifact.Title,
        Priority = artifact.Priority,
        Status = artifact.Status,
        ChangedByUserId = _currentUser.UserId,
        ChangedAt = now,
        Reason = reason.Length <= 1000 ? reason : reason[..1000],
        Origin = origin
    };

    private static string Id(string? originalId) => originalId is null ? string.Empty : $" ({originalId})";

    private static string Comment(string? comment) => comment is null ? string.Empty : $" - \"{(comment.Length <= 300 ? comment : comment[..300] + "…")}\"";
}

public record SrsChangeDecisionResponse(
    Guid Id, Guid ChangeId, int VersionNumber, SrsChangeDecisionKind Decision, SrsChangeResolution Resolution, Guid? CandidateArtifactId,
    ChangeReviewStatus FromStatus, ChangeReviewStatus ToStatus, string ReviewerUserId, string ReviewerRole, DateTime DecidedAt, string? Comment,
    Guid? ResultArtifactId, string? ResultArtifactCode, int? ResultVersion)
{
    public static SrsChangeDecisionResponse From(SrsChangeDecision d) => new(
        d.Id, d.ChangeId, d.VersionNumber, d.Decision, d.Resolution, d.CandidateArtifactId, d.FromStatus, d.ToStatus, d.ReviewerUserId,
        d.ReviewerRole, d.DecidedAt, d.Comment, d.ResultArtifactId, d.ResultArtifactCode, d.ResultVersion);
}
