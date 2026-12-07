using System.Text.Json;
using System.Text.Json.Nodes;
using AiReap.Application.Ai;
using AiReap.Application.Artifacts;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Application.Common;
using AiReap.Application.Persistence;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace AiReap.Application.RequirementSources;

public static class SrsChangeDecisionIndexes
{
    public const string RequestId = "IX_SrsChangeDecisions_RequestId";
}

// What the SRS version review (ADR-004 phase 3) needs everywhere: which changes need a decision, which decisions are
// allowed in which status, who may make them, where an accepted change stands in the normal approval workflow, and
// when a version's review is complete. No database call except the two separation-of-duties checks.
public static class SrsChangeReviewRules
{
    public static readonly IReadOnlyList<string> DeciderRoles = [Roles.BusinessAnalyst, Roles.Administrator];
    public static readonly IReadOnlyList<string> RetirementReviewerRoles = [Roles.Reviewer, Roles.BusinessAnalyst, Roles.Administrator];

    // Still waiting for someone: the BA (Pending, ModificationRequested) or a reviewer (RetirementProposed).
    public static readonly IReadOnlyList<ChangeReviewStatus> OpenStatuses =
        [ChangeReviewStatus.Pending, ChangeReviewStatus.ModificationRequested, ChangeReviewStatus.RetirementProposed];

    // New, Modified, Removed and Uncertain always; Unchanged only when it is flagged for confirmation (an ID change).
    public static bool RequiresDecision(RequirementChangeKind kind, bool idChanged) =>
        kind != RequirementChangeKind.Unchanged || idChanged;

    public static ChangeReviewStatus InitialStatus(RequirementChangeKind kind, bool idChanged) =>
        RequiresDecision(kind, idChanged) ? ChangeReviewStatus.Pending : ChangeReviewStatus.NotRequired;

    public static IReadOnlyList<SrsChangeDecisionKind> AllowedDecisions(RequirementChangeKind kind, ChangeReviewStatus status) => status switch
    {
        ChangeReviewStatus.Pending => [SrsChangeDecisionKind.Accept, SrsChangeDecisionKind.Reject, SrsChangeDecisionKind.RequestModification],
        ChangeReviewStatus.ModificationRequested => [SrsChangeDecisionKind.Accept, SrsChangeDecisionKind.Reject],
        ChangeReviewStatus.RetirementProposed when kind == RequirementChangeKind.Removed =>
            [SrsChangeDecisionKind.ApproveRetirement, SrsChangeDecisionKind.RejectRetirement],
        _ => []
    };

    public static string ActingRole(ICurrentUser user, SrsChangeDecisionKind decision)
    {
        var preference = decision is SrsChangeDecisionKind.ApproveRetirement or SrsChangeDecisionKind.RejectRetirement
            ? RetirementReviewerRoles
            : DeciderRoles;
        return preference.FirstOrDefault(user.IsInRole) ?? string.Empty;
    }

    public static ArtifactType ArtifactTypeOf(StagedRequirementKind kind) => kind switch
    {
        StagedRequirementKind.Functional => ArtifactType.FunctionalRequirement,
        StagedRequirementKind.NonFunctional => ArtifactType.NonFunctionalRequirement,
        _ => ArtifactType.RequirementAcceptanceCriterion
    };

    // Option A separation of duties: whether this user accepted the SRS change that proposed a version of the artifact
    // that is not approved yet (after ApprovedVersion, up to the current one). Such a user may not approve it.
    public static Task<bool> ProposedCurrentVersionAsync(IAiReapDbContext db, Artifact artifact, string userId, CancellationToken cancellationToken)
    {
        var approved = artifact.ApprovedVersion ?? 0;
        var current = artifact.CurrentVersion;
        var id = artifact.Id;
        return db.SrsChangeDecisions.AsNoTracking().AnyAsync(d =>
            d.ResultArtifactId == id && d.ReviewerUserId == userId && d.Decision == SrsChangeDecisionKind.Accept
            && d.ToStatus == ChangeReviewStatus.Accepted && d.ResultVersion > approved && d.ResultVersion <= current, cancellationToken);
    }

    // Whether an accepted SRS change proposed a version of the artifact after its approved one (by anyone): a reviewer's
    // rejection then restores the approved content instead of rejecting the requirement (ArtifactService).
    public static Task<bool> ProposedUnapprovedRevisionAsync(IAiReapDbContext db, Artifact artifact, CancellationToken cancellationToken)
    {
        var approved = artifact.ApprovedVersion ?? int.MaxValue;
        var current = artifact.CurrentVersion;
        var id = artifact.Id;
        return db.SrsChangeDecisions.AsNoTracking().AnyAsync(d =>
            d.ResultArtifactId == id && d.Decision == SrsChangeDecisionKind.Accept && d.ToStatus == ChangeReviewStatus.Accepted
            && d.ResultVersion > approved && d.ResultVersion <= current, cancellationToken);
    }

    // Where a change stands, in one word for the screen:
    //   notRequired, open, modificationRequested, superseded, rejected (by the BA)
    //   awaitingApproval   - accepted; the draft / revision / retirement waits for a reviewer
    //   approved           - accepted, and its draft or revision was approved
    //   applied            - accepted ID change (no approval step)
    //   retired            - retirement approved
    //   rejectedByReviewer - accepted, then the reviewer rejected the draft, revision or retirement
    //   resultMissing      - accepted, but the artifact it produced no longer exists
    public static string Outcome(SrsRequirementChange change, ResultArtifact? result, SrsChangeDecisionKind? lastDecision)
    {
        switch (change.ReviewStatus)
        {
            case ChangeReviewStatus.NotRequired: return "notRequired";
            case ChangeReviewStatus.Pending: return "open";
            case ChangeReviewStatus.ModificationRequested: return "modificationRequested";
            case ChangeReviewStatus.Superseded: return "superseded";
            case ChangeReviewStatus.RetirementProposed: return "awaitingApproval";
            case ChangeReviewStatus.Rejected: return lastDecision == SrsChangeDecisionKind.RejectRetirement ? "rejectedByReviewer" : "rejected";
        }

        if (change.Kind == RequirementChangeKind.Removed) return "retired";
        if (result is null) return "resultMissing";
        if (change.Kind == RequirementChangeKind.Unchanged) return "applied";
        var resultVersion = change.ResultVersion ?? 1;
        if (result.ApprovedVersion is { } approved && approved >= resultVersion) return "approved";
        if (result.Status == ArtifactStatus.Retired) return "retired";
        if (result.Status == ArtifactStatus.Rejected || result.RejectedVersions.Any(v => v >= resultVersion)) return "rejectedByReviewer";
        return "awaitingApproval";
    }

    // Whether an outcome still waits for someone (the BA or a reviewer).
    public static bool Waiting(string outcome) => outcome is "open" or "modificationRequested" or "awaitingApproval";

    // A version's review is complete when every change that needs a decision was decided, none was closed unreviewed
    // (superseded), and nothing accepted still waits for a reviewer. Only then may it become the active baseline.
    public static SrsReviewSummary Summarize(IReadOnlyList<(SrsRequirementChange Change, string Outcome)> changes)
    {
        var required = changes.Where(c => RequiresDecision(c.Change.Kind, c.Change.IdChanged)).ToList();
        var open = required.Count(c => c.Outcome is "open" or "modificationRequested");
        var awaiting = required.Count(c => c.Outcome == "awaitingApproval");
        var superseded = required.Count(c => c.Outcome == "superseded");
        return new SrsReviewSummary(
            required.Count,
            required.Count(c => c.Change.ReviewStatus is ChangeReviewStatus.Accepted or ChangeReviewStatus.Rejected or ChangeReviewStatus.RetirementProposed),
            open, awaiting, superseded,
            required.Count(c => c.Change.ReviewStatus == ChangeReviewStatus.Accepted),
            required.Count(c => c.Change.ReviewStatus == ChangeReviewStatus.Rejected),
            open == 0 && awaiting == 0 && superseded == 0);
    }

    // The artifact facts Outcome needs, read once per comparison.
    public sealed record ResultArtifact(Guid Id, ArtifactStatus Status, int CurrentVersion, int? ApprovedVersion, IReadOnlyList<int> RejectedVersions);

    public static async Task<Dictionary<Guid, ResultArtifact>> LoadResultsAsync(IAiReapDbContext db, IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        var list = ids.Distinct().ToList();
        if (list.Count == 0) return [];
        var artifacts = await db.Artifacts.AsNoTracking().Where(a => list.Contains(a.Id))
            .Select(a => new { a.Id, a.Status, a.CurrentVersion, a.ApprovedVersion }).ToListAsync(cancellationToken);
        var rejected = (await db.ArtifactReviews.AsNoTracking()
                .Where(r => list.Contains(r.ArtifactId) && r.Decision == ReviewDecision.Rejected)
                .Select(r => new { r.ArtifactId, r.VersionNumber }).ToListAsync(cancellationToken))
            .ToLookup(r => r.ArtifactId, r => r.VersionNumber);
        return artifacts.ToDictionary(a => a.Id, a => new ResultArtifact(a.Id, a.Status, a.CurrentVersion, a.ApprovedVersion,
            rejected[a.Id].Where(v => v is not null).Select(v => v!.Value).ToList()));
    }

    // ---- staged payloads ----

    public sealed record Candidate(Guid ArtifactId, string Code, string? OriginalId, double Similarity, int? Version);

    public static IReadOnlyList<Candidate> Candidates(string? json)
    {
        if (json is null) return [];
        try
        {
            return JsonSerializer.Deserialize<List<Candidate>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static (string? Priority, IReadOnlyList<string> ObjectiveCodes) ExtrasOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, []);
        try
        {
            var node = JsonNode.Parse(json) as JsonObject;
            var priority = Lookup(node, "priority")?.GetValue<string?>();
            var codes = Lookup(node, "businessObjectiveCodes") is JsonArray array
                ? array.Select(c => c?.GetValue<string>()).OfType<string>().Where(c => c.Length > 0).ToList()
                : [];
            return (priority, codes);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return (null, []);
        }
    }

    public static (string? OriginalId, string? OriginalText) OriginalOf(string dataJson)
    {
        try
        {
            var node = JsonNode.Parse(string.IsNullOrWhiteSpace(dataJson) ? "{}" : dataJson) as JsonObject;
            return (Text(Lookup(node, "OriginalId")), Text(Lookup(node, "OriginalText")));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    public static string? FingerprintOf(ArtifactType type, SrsStagedRequirement staged)
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        try
        {
            switch (type)
            {
                case ArtifactType.FunctionalRequirement:
                {
                    var fr = JsonSerializer.Deserialize<FunctionalRequirementPayload>(staged.PayloadJson, options);
                    return fr is null ? null : ArtifactFingerprints.ForFunctional(fr.Actor, staged.Title, fr.Preconditions, fr.Inputs, fr.Processing, fr.ExpectedResult);
                }
                case ArtifactType.NonFunctionalRequirement:
                {
                    var nfr = JsonSerializer.Deserialize<NonFunctionalRequirementPayload>(staged.PayloadJson, options);
                    return nfr is null ? null : ArtifactFingerprints.ForNonFunctional(nfr.Category, staged.Title, nfr.Description, nfr.TargetValue);
                }
                default:
                    return staged.OriginalText is null
                        ? null
                        : ArtifactFingerprints.ForRequirementAcceptanceCriterion(staged.OriginalId, AiResultMerge.Key(staged.OriginalText));
            }
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The version's payload over the requirement's current one: everything the version states replaces what was there;
    // keys only the requirement has (anything recorded after extraction) are kept.
    public static JsonObject Merge(JsonObject previous, JsonObject staged)
    {
        var result = (JsonObject)staged.DeepClone();
        foreach (var (key, value) in previous)
        {
            if (Lookup(result, key) is null && !result.Any(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)))
            {
                result[key] = value?.DeepClone();
            }
        }

        return result;
    }

    // Which SRS version change a requirement's current content came from (server-owned, kept on edit).
    public const string VersionProvenanceKey = "SrsVersionChange";

    public static JsonObject WithVersionProvenance(JsonObject data, RequirementSource version, SrsRequirementChange change)
    {
        Remove(data, VersionProvenanceKey);
        data[VersionProvenanceKey] = new JsonObject
        {
            ["DocumentId"] = SrsVersions.DocumentIdOf(version).ToString(),
            ["VersionSourceId"] = version.Id.ToString(),
            ["VersionNumber"] = SrsVersions.VersionOf(version),
            ["ChangeId"] = change.Id.ToString()
        };
        return data;
    }

    // An ID change: OriginalId becomes the new ID, the old one is replaced in SourceIds, and the passage is the version's.
    public static void ReplaceId(JsonObject data, string? oldId, string? newId, JsonNode? passage)
    {
        if (newId is null) return;
        Set(data, "OriginalId", JsonValue.Create(newId));
        var ids = (Lookup(data, "SourceIds") as JsonArray)?.Select(n => Text(n)).OfType<string>().ToList() ?? [];
        var kept = ids.Where(id => oldId is null || SrsStaging.NormalizeId(id) != SrsStaging.NormalizeId(oldId)).ToList();
        if (!kept.Any(id => SrsStaging.NormalizeId(id) == SrsStaging.NormalizeId(newId))) kept.Insert(0, newId);
        Set(data, "SourceIds", new JsonArray(kept.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()));
        if (passage is not null) Set(data, "OriginalPassage", passage.DeepClone());
    }

    public static JsonNode? Lookup(JsonObject? obj, string key) =>
        obj?.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

    private static void Set(JsonObject obj, string key, JsonNode? value)
    {
        var actual = obj.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Key ?? key;
        obj[actual] = value;
    }

    private static void Remove(JsonObject obj, string key)
    {
        foreach (var actual in obj.Where(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList())
        {
            obj.Remove(actual);
        }
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}

// Required: changes that need a decision. Decided: of those, decided by the BA (Accepted, Rejected, or a retirement
// proposed). Open: waiting for the BA. AwaitingApproval: accepted, waiting for a reviewer (incl. a proposed
// retirement). Complete: nothing waits and nothing was superseded.
public record SrsReviewSummary(int Required, int Decided, int Open, int AwaitingApproval, int Superseded, int Accepted, int Rejected, bool Complete);
