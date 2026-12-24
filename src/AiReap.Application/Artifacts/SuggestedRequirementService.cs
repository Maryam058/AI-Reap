using System.Text.Json;
using System.Text.Json.Nodes;
using AiReap.Application.Ai;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Application.Common;
using AiReap.Application.Persistence;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace AiReap.Application.Artifacts;

// Category: for a non-functional suggestion, the NFR category to accept it under (one of
// AiVocabulary.NfrCategories); it replaces the suggestion's own and is required when the suggestion has none.
public record AcceptSuggestionRequest(int? Version = null, string? Note = null, string? Category = null);

public record RejectSuggestionRequest(string? Reason, int? Version = null);

public record AcceptSuggestionResult(ArtifactResponse Suggestion, ArtifactResponse Requirement);

public interface ISuggestedRequirementService
{
    Task<AcceptSuggestionResult?> AcceptAsync(Guid id, AcceptSuggestionRequest request, CancellationToken cancellationToken = default);
    Task<ArtifactResponse?> RejectAsync(Guid id, RejectSuggestionRequest request, CancellationToken cancellationToken = default);
}

// The human decision on an AI-suggested requirement (ArtifactType.SuggestedRequirement). Nothing a
// suggestion says reaches the project's requirements until a person accepts it here.
//
// Accept creates a NEW FR or NFR from the suggestion's current content (with any edits made to it):
// status Draft - accepting is not approving, so it still goes through review and approval like any
// requirement - authored by the person who accepted it (so, by the separation-of-duties rule in
// ArtifactService, someone else must approve it), Provenance "accepted_suggestion" with a link back to
// the suggestion, origin derived/assumed with the suggestion's reason as its derivation note, and only
// the suggestion's VERIFIED quotes as evidence (an unverified quote would block approval). The
// suggestion itself becomes Approved (= accepted), records who decided and what was created, and is
// read-only from then on. Reject needs a reason, like any rejection; a rejected suggestion is kept, so a
// later generation run does not suggest it again (RequirementGenerationService).
//
// Both are one save under the suggestion's concurrency token: a decision on a version the person did
// not see, or a race with another decision, is refused (409) with nothing written.
public class SuggestedRequirementService : ISuggestedRequirementService
{
    public const string Accepted = "accepted", Rejected = "rejected";

    // Content a person may edit before deciding; everything else in the payload is server-owned.
    private static readonly string[] EditableKeys =
    [
        nameof(SuggestedRequirementPayload.Description), nameof(SuggestedRequirementPayload.Actor),
        nameof(SuggestedRequirementPayload.Preconditions), nameof(SuggestedRequirementPayload.Inputs),
        nameof(SuggestedRequirementPayload.Processing), nameof(SuggestedRequirementPayload.ExpectedResult),
        nameof(SuggestedRequirementPayload.Category), nameof(SuggestedRequirementPayload.TargetValue)
    ];

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly IAiReapDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;

    public SuggestedRequirementService(IAiReapDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess)
    {
        _db = db;
        _currentUser = currentUser;
        _projectAccess = projectAccess;
    }

    public static SuggestedRequirementPayload Read(string dataJson) =>
        JsonSerializer.Deserialize<SuggestedRequirementPayload>(dataJson, ReadOptions) ?? new SuggestedRequirementPayload();

    public static bool IsDecided(Artifact suggestion) => suggestion.Status is ArtifactStatus.Approved or ArtifactStatus.Rejected;

    // An edit of a pending suggestion: the content keys as sent, everything else as it was - a new object;
    // `edited` is not changed. When a key is sent in two spellings ("Category" and "category"), the last
    // one written wins. ArtifactService refuses edits of a decided suggestion before calling this.
    public static JsonObject KeepOnEdit(string previousJson, JsonObject edited)
    {
        var previous = JsonNode.Parse(previousJson) as JsonObject ?? new JsonObject();
        var result = new JsonObject();
        foreach (var (key, value) in previous)
        {
            if (!EditableKeys.Contains(key, StringComparer.OrdinalIgnoreCase)) result[key] = value?.DeepClone();
        }

        foreach (var key in EditableKeys)
        {
            var sent = edited.LastOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            var kept = previous.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            var value = sent.Key is not null ? sent.Value : kept.Value;
            if (value is not null) result[kept.Key ?? key] = value.DeepClone();
        }

        return result;
    }

    public async Task<AcceptSuggestionResult?> AcceptAsync(Guid id, AcceptSuggestionRequest request, CancellationToken cancellationToken = default)
    {
        var suggestion = await LoadPendingAsync(id, request.Version, cancellationToken);
        if (suggestion is null)
        {
            return null;
        }

        var payload = Read(suggestion.DataJson);
        // v6 — a suggested acceptance criterion becomes a RequirementAcceptanceCriterion (no category, no priority).
        var acceptance = string.Equals(payload.RequirementType, SuggestedRequirementPayload.AcceptanceCriterion, StringComparison.OrdinalIgnoreCase);
        var functional = acceptance || !string.Equals(payload.RequirementType, SuggestedRequirementPayload.NonFunctional, StringComparison.OrdinalIgnoreCase);
        static string? Known(string? value) =>
            AiVocabulary.NfrCategories.FirstOrDefault(c => c.Equals(value?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(request.Category) && (functional || Known(request.Category) is null))
        {
            throw new RequestValidationException(functional
                ? $"{suggestion.Code} is a {(acceptance ? "suggested acceptance criterion" : "functional suggestion")}; a category applies only to non-functional ones."
                : $"\"{request.Category.Trim()}\" is not an NFR category. Choose one of: {string.Join(", ", AiVocabulary.NfrCategories)}.");
        }

        var category = functional ? null : Known(request.Category) ?? Known(payload.Category);
        if (!functional && category is null)
        {
            throw new RequestValidationException(
                $"Choose a category for {suggestion.Code} before accepting it ({string.Join(", ", AiVocabulary.NfrCategories)}).");
        }

        // The category it was accepted under is recorded on the suggestion too.
        if (!functional) payload.Category = category;

        var type = acceptance ? ArtifactType.RequirementAcceptanceCriterion
            : functional ? ArtifactType.FunctionalRequirement : ArtifactType.NonFunctionalRequirement;
        var verified = payload.Evidence.Where(RequirementEvidence.IsVerified).ToList();
        var origin = payload.RequirementOrigin?.Trim().ToLowerInvariant() is "assumed" ? "assumed" : "derived";
        // An item the SRS proposes (not built) is not an AI suggestion: its note says where the source proposes it,
        // and the requirement keeps the source's words and passage.
        var proposed = payload.IsProposedInSource;
        var note = Truncate(
            proposed ? $"Proposed in the SRS{(string.IsNullOrWhiteSpace(payload.SourceSection) ? string.Empty : $" ({payload.SourceSection.Trim()})")} and not built; accepted from {suggestion.Code}."
            : string.IsNullOrWhiteSpace(payload.Reason) ? $"Accepted AI suggestion {suggestion.Code}." : payload.Reason.Trim(),
            RequirementOriginEdit.MaxDerivationNoteLength);

        Artifact requirement = null!;
        await ArtifactPersistence.SaveAsync(_db, async ct =>
        {
            var now = DateTime.UtcNow;
            var code = (await ArtifactCodeGenerator.ReserveCodesAsync(_db, suggestion.ProjectId, type, 1, ct))[0];
            string dataJson;
            string fingerprint;
            if (acceptance)
            {
                var criterion = new RequirementAcceptanceCriterionPayload
                {
                    Description = payload.Description ?? payload.ExpectedResult,
                    CoversSourceIds = payload.RelatedSourceIds.ToList(),
                    RequirementOrigin = origin,
                    Evidence = verified,
                    EvidenceStatus = verified.Count > 0 ? RequirementEvidence.Verified : RequirementEvidence.None,
                    EvidenceCheck = RequirementEvidence.CheckVersion,
                    Provenance = RequirementProvenanceFields.AcceptedSuggestion,
                    SuggestedFromId = suggestion.Id,
                    SuggestedFromCode = suggestion.Code
                };
                dataJson = JsonSerializer.Serialize(criterion);
                fingerprint = ArtifactFingerprints.ForRequirementAcceptanceCriterion(null, $"{suggestion.Title}\n{criterion.Description}");
            }
            else if (functional)
            {
                var fr = new FunctionalRequirementPayload
                {
                    Actor = payload.Actor?.Trim() ?? string.Empty,
                    Preconditions = payload.Preconditions,
                    Inputs = payload.Inputs,
                    Processing = payload.Processing,
                    ExpectedResult = payload.ExpectedResult,
                    Description = payload.Description,
                    RequirementOrigin = origin,
                    DerivationNote = note,
                    AssumedClarifications = payload.AssumedClarifications.ToList(),
                    Evidence = verified,
                    EvidenceStatus = verified.Count > 0 ? RequirementEvidence.Verified : RequirementEvidence.None,
                    UnsupportedNumbers = RequirementEvidence.UnsupportedNumbers(
                        RequirementEvidence.FunctionalClaim(payload.Preconditions, payload.Inputs, payload.Processing, payload.ExpectedResult), verified),
                    EvidenceCheck = RequirementEvidence.CheckVersion,
                    Provenance = RequirementProvenanceFields.AcceptedSuggestion,
                    SuggestedFromId = suggestion.Id,
                    SuggestedFromCode = suggestion.Code,
                    SourceSection = proposed ? payload.SourceSection : null,
                    OriginalText = proposed ? payload.OriginalText : null,
                    OriginalPassage = proposed ? payload.OriginalPassage : null
                };
                dataJson = JsonSerializer.Serialize(fr);
                fingerprint = ArtifactFingerprints.ForFunctional(fr.Actor, suggestion.Title, fr.Preconditions, fr.Inputs, fr.Processing, fr.ExpectedResult);
            }
            else
            {
                var target = string.IsNullOrWhiteSpace(payload.TargetValue) ? null : payload.TargetValue.Trim();
                var nfr = new NonFunctionalRequirementPayload
                {
                    Category = category!,
                    Description = payload.Description,
                    TargetValue = target,
                    // REAP-011/045 — a target is a proposal until a human confirms it.
                    AssumptionStatus = target is null ? null : NfrAssumption.Proposed,
                    TargetOrigin = target is null ? null : "proposed",
                    RequirementOrigin = origin,
                    DerivationNote = note,
                    AssumedClarifications = payload.AssumedClarifications.ToList(),
                    Evidence = verified,
                    EvidenceStatus = verified.Count > 0 ? RequirementEvidence.Verified : RequirementEvidence.None,
                    UnsupportedNumbers = RequirementEvidence.UnsupportedNumbers(RequirementEvidence.NonFunctionalClaim(payload.Description, target), verified),
                    EvidenceCheck = RequirementEvidence.CheckVersion,
                    Provenance = RequirementProvenanceFields.AcceptedSuggestion,
                    SuggestedFromId = suggestion.Id,
                    SuggestedFromCode = suggestion.Code,
                    SourceSection = proposed ? payload.SourceSection : null,
                    OriginalText = proposed ? payload.OriginalText : null,
                    OriginalPassage = proposed ? payload.OriginalPassage : null
                };
                dataJson = JsonSerializer.Serialize(nfr);
                fingerprint = ArtifactFingerprints.ForNonFunctional(nfr.Category, suggestion.Title, nfr.Description, nfr.TargetValue);
            }

            requirement = new Artifact
            {
                Id = Guid.NewGuid(),
                ProjectId = suggestion.ProjectId,
                ArtifactType = type,
                Code = code,
                Title = suggestion.Title,
                Priority = functional && !acceptance ? suggestion.Priority ?? ArtifactPriority.Medium : null,
                Status = ArtifactStatus.Draft,
                Origin = ArtifactOrigin.Ai,
                RequirementSourceId = suggestion.RequirementSourceId,
                DataJson = dataJson,
                CurrentVersion = 1,
                CreatedByUserId = _currentUser.UserId,
                CreatedAt = now,
                UpdatedAt = now
            };
            _db.Artifacts.Add(requirement);
            _db.ArtifactVersions.Add(new ArtifactVersion
            {
                Id = Guid.NewGuid(),
                ArtifactId = requirement.Id,
                VersionNumber = 1,
                DataSnapshotJson = requirement.DataJson,
                Title = requirement.Title,
                Priority = requirement.Priority,
                Status = requirement.Status,
                ChangedByUserId = _currentUser.UserId,
                ChangedAt = now,
                Reason = proposed ? $"Accepted SRS-proposed requirement {suggestion.Code}" : $"Accepted AI-suggested requirement {suggestion.Code}",
                Origin = ArtifactOrigin.Ai
            });

            if (requirement.RequirementSourceId is { } sourceId)
            {
                var existing = await ArtifactFingerprints.ExistingAsync(_db, sourceId, [type], ct);
                if (!existing.Contains((type, fingerprint)))
                {
                    _db.ArtifactFingerprints.Add(ArtifactFingerprints.Record(requirement, fingerprint, now));
                }
            }

            // FR -DerivedFrom-> BO for the objectives the suggestion serves (codes kept at generation).
            if (functional && !acceptance && payload.BusinessObjectiveCodes.Count > 0)
            {
                var codes = payload.BusinessObjectiveCodes.ToList();
                var objectives = await _db.Artifacts
                    .Where(a => a.ProjectId == suggestion.ProjectId && a.ArtifactType == ArtifactType.BusinessObjective && codes.Contains(a.Code))
                    .ToListAsync(ct);
                GenerationSupport.LinkToRelated(_db, requirement, objectives, RelationshipType.DerivedFrom, now);
            }

            payload.Decision = Accepted;
            payload.DecisionReason = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
            payload.DecidedByUserId = _currentUser.UserId;
            payload.DecidedAt = now;
            payload.AcceptedArtifactId = requirement.Id;
            payload.AcceptedArtifactCode = requirement.Code;
            Decide(suggestion, payload, ArtifactStatus.Approved, $"Accepted as {requirement.Code}", request.Note, now);
            await MarkExecutionsAsync(suggestion.Id, accepted: true, ct);
        }, cancellationToken).ConfigureAwait(false);

        return new AcceptSuggestionResult(ArtifactResponseMapper.ToResponse(suggestion), ArtifactResponseMapper.ToResponse(requirement));
    }

    public async Task<ArtifactResponse?> RejectAsync(Guid id, RejectSuggestionRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            throw new RequestValidationException("A reason is required to reject a suggested requirement.");
        }

        var suggestion = await LoadPendingAsync(id, request.Version, cancellationToken);
        if (suggestion is null)
        {
            return null;
        }

        var payload = Read(suggestion.DataJson);
        var now = DateTime.UtcNow;
        payload.Decision = Rejected;
        payload.DecisionReason = request.Reason.Trim();
        payload.DecidedByUserId = _currentUser.UserId;
        payload.DecidedAt = now;
        Decide(suggestion, payload, ArtifactStatus.Rejected, "Rejected", request.Reason, now);
        await MarkExecutionsAsync(suggestion.Id, accepted: false, cancellationToken);
        await ArtifactConcurrency.SaveAsync(_db, cancellationToken);
        return ArtifactResponseMapper.ToResponse(suggestion);
    }

    private async Task<Artifact?> LoadPendingAsync(Guid id, int? version, CancellationToken cancellationToken)
    {
        var suggestion = await _db.Artifacts.FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (suggestion is null || suggestion.ArtifactType != ArtifactType.SuggestedRequirement)
        {
            return null;
        }

        await _projectAccess.EnsureMemberAsync(suggestion.ProjectId, cancellationToken);
        if (!_currentUser.CanSee(suggestion))
        {
            return null;
        }

        if (version is { } v && v != suggestion.CurrentVersion)
        {
            throw new ConflictException(
                $"v{v} is not the current version of {suggestion.Code} (v{suggestion.CurrentVersion}). {ArtifactConcurrency.ChangedMessage}");
        }

        if (IsDecided(suggestion))
        {
            var decided = Read(suggestion.DataJson);
            throw new ConflictException(suggestion.Status == ArtifactStatus.Approved
                ? $"{suggestion.Code} was already accepted{(decided.AcceptedArtifactCode is { } code ? $" as {code}" : string.Empty)}."
                : $"{suggestion.Code} was already rejected.");
        }

        return suggestion;
    }

    // The decision is a new version of the suggestion (its history shows it) and a review record.
    private void Decide(Artifact suggestion, SuggestedRequirementPayload payload, ArtifactStatus status, string reason, string? comment, DateTime now)
    {
        suggestion.DataJson = WithDecision(suggestion.DataJson, payload);
        suggestion.Status = status;
        suggestion.CurrentVersion++;
        suggestion.UpdatedAt = now;
        suggestion.UpdatedByUserId = _currentUser.UserId;
        if (status == ArtifactStatus.Approved)
        {
            suggestion.ApprovedVersion = suggestion.CurrentVersion;
        }

        _db.ArtifactVersions.Add(new ArtifactVersion
        {
            Id = Guid.NewGuid(),
            ArtifactId = suggestion.Id,
            VersionNumber = suggestion.CurrentVersion,
            DataSnapshotJson = suggestion.DataJson,
            Title = suggestion.Title,
            Priority = suggestion.Priority,
            Status = status,
            ChangedByUserId = _currentUser.UserId,
            ChangedAt = now,
            Reason = reason,
            Origin = ArtifactOrigin.Human
        });
        _db.ArtifactReviews.Add(new ArtifactReview
        {
            Id = Guid.NewGuid(),
            ArtifactId = suggestion.Id,
            ReviewerUserId = _currentUser.UserId,
            ReviewerRole = _currentUser.IsInRole(Roles.BusinessAnalyst) ? Roles.BusinessAnalyst
                : _currentUser.IsInRole(Roles.Administrator) ? Roles.Administrator
                : Roles.Reviewer,
            Decision = status == ArtifactStatus.Approved ? ReviewDecision.Approved : ReviewDecision.Rejected,
            Comment = string.IsNullOrWhiteSpace(comment) ? reason : comment.Trim(),
            ReviewedAt = now,
            VersionNumber = suggestion.CurrentVersion
        });
    }

    // The payload as decided, over the stored JSON: every field the payload class knows is written from it, and any
    // other stored field (one this version of the class does not have) is kept as it was - a decision never drops
    // part of a suggestion's record (source words, passage, history of a moved item).
    public static string WithDecision(string storedJson, SuggestedRequirementPayload payload)
    {
        var written = JsonSerializer.SerializeToNode(payload)!.AsObject();
        if (JsonNode.Parse(string.IsNullOrWhiteSpace(storedJson) ? "{}" : storedJson) is JsonObject stored)
        {
            foreach (var (key, value) in stored)
            {
                if (!written.Any(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase))) written[key] = value?.DeepClone();
            }
        }

        return written.ToJsonString();
    }

    // §27 — the human decision recorded against the AI execution that produced the suggestion.
    private async Task MarkExecutionsAsync(Guid suggestionId, bool accepted, CancellationToken cancellationToken)
    {
        foreach (var execution in await _db.AIExecutions.Where(e => e.ProducedArtifactId == suggestionId).ToListAsync(cancellationToken))
        {
            execution.Accepted = accepted;
        }
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];
}
