using System.Text.Json;
using AiReap.Application.Ai;
using AiReap.Application.Artifacts;
using AiReap.Application.Common;
using AiReap.Application.Persistence;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiReap.Application.RequirementSources;

public interface ISrsVersionProcessingService
{
    // Extracts the later version into staging and compares it with the project's requirements (ADR-004). 409 when the
    // version cannot be claimed (already processing, processed, withdrawn, or claimed at the same moment).
    Task<SrsComparisonResponse> ProcessAsync(Guid versionId, CancellationToken cancellationToken = default);

    // The stored comparison (read-only, no AI). Null when the version does not exist or is in another project.
    Task<SrsComparisonResponse?> GetComparisonAsync(Guid versionId, CancellationToken cancellationToken = default);
}

// Phase 2 of SRS versions: extraction into staging, then comparison - never a change to an artifact.
//
// Concurrency (ADR-004 §Concurrency requirements):
//   1. Claim before working: Uploaded / Failed (or Processing whose lease expired) -> Processing is saved under the
//      ProcessingStatus concurrency token BEFORE the AI call.
//   2. A lost claim is "not mine": 409, nothing else is done, no retry.
//   3. Status writes always go through the tracked, token-checked row.
//   4. Withdrawal refuses Processing (SrsVersionService).
//   5. Finish from Processing only: staged items, changes, the audit row and Processed are ONE save; a failure saves
//      Failed (token-checked) and no staging at all.
//   6. An abandoned claim (process died) is recovered after ProcessingLease by the next claim, through the same token.
//   7. One pending version per document (index) + the single-winner claim: one processing per document.
// Retry safety: a version is processed successfully at most once (Processed cannot be claimed), staging is written only
// with Processed, and the unique indexes (one staged row per key, one change per staged item and per artifact) make a
// duplicate impossible even if a save were repeated.
public class SrsVersionProcessingService : ISrsVersionProcessingService
{
    public static readonly TimeSpan ProcessingLease = TimeSpan.FromMinutes(30);
    private const int MaxErrorLength = 1000;

    private readonly IAiReapDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly ISrsVersionExtractor _extractor;
    private readonly ILogger<SrsVersionProcessingService> _logger;
    private readonly Func<DateTime> _now;

    public SrsVersionProcessingService(
        IAiReapDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess, ISrsVersionExtractor extractor,
        ILogger<SrsVersionProcessingService>? logger = null, Func<DateTime>? now = null)
    {
        _db = db;
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _extractor = extractor;
        _logger = logger ?? NullLogger<SrsVersionProcessingService>.Instance;
        _now = now ?? (() => DateTime.UtcNow);
    }

    public async Task<SrsComparisonResponse> ProcessAsync(Guid versionId, CancellationToken cancellationToken = default)
    {
        var version = await FindAsync(versionId, tracked: true, cancellationToken) ?? throw new KeyNotFoundException($"RequirementSource {versionId} not found.");
        if (!SrsVersions.IsLaterVersion(version))
        {
            throw new ConflictException("Version 1 of a document is its baseline; it is analysed and extracted as usual, not compared.");
        }

        var now = _now();
        var abandoned = version.ProcessingStatus == SrsVersionStatus.Processing
                        && version.ProcessingStatusChangedAt is { } since && since < now - ProcessingLease;
        if (version.ProcessingStatus is not (SrsVersionStatus.Uploaded or SrsVersionStatus.Failed) && !abandoned)
        {
            throw new ConflictException(version.ProcessingStatus switch
            {
                SrsVersionStatus.Processing => "This version is already being compared. Wait for it to finish, then refresh.",
                SrsVersionStatus.Processed => "This version has already been compared. Its comparison is kept and is not run again.",
                SrsVersionStatus.Withdrawn => "This version was withdrawn and is not compared. Upload the document again as a new version to compare it.",
                _ => "This version cannot be compared now."
            });
        }

        // Phase 4 (decision 3): not while an earlier version of the document still has unresolved BA or reviewer decisions, and
        // not when a later version was compared already. Refused before the claim: nothing extracted, no AI call, nothing saved.
        await SrsComparisonGate.EnsureCanCompareAsync(_db, version, cancellationToken);

        // 1-2. Claim, under the token, before any work; a lost claim is answered 409 and never retried.
        version.ProcessingStatus = SrsVersionStatus.Processing;
        version.ProcessingError = null;
        version.ProcessingStatusChangedByUserId = _currentUser.UserId;
        version.ProcessingStatusChangedAt = now;
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            ArtifactPersistence.Undo(_db);
            throw new ConflictException(
                "This version was withdrawn, or another request started comparing it, at the same moment. Nothing was done; refresh to see its status.");
        }

        _logger.LogInformation("SRS version {VersionId} claimed for comparison by {UserId}.", version.Id, _currentUser.UserId);

        var staged = new List<SrsStagedRequirement>();
        var changes = new List<SrsRequirementChange>();
        AIExecution? audit = null;
        var added = false;
        try
        {
            var extraction = await _extractor.ExtractForStagingAsync(version, cancellationToken);
            var baseline = await LoadBaselineAsync(version, cancellationToken);
            var at = _now();

            staged = extraction.Items.Select(i => new SrsStagedRequirement
            {
                Id = Guid.NewGuid(), VersionSourceId = version.Id, ProjectId = version.ProjectId, Kind = i.Kind, StagingKey = i.StagingKey,
                OriginalId = i.OriginalId, Title = Truncate(i.Title, 300), OriginalText = i.OriginalText, OriginalPriority = i.OriginalPriority,
                Category = i.Category, SourceSection = i.SourceSection is null ? null : Truncate(i.SourceSection, 500), PayloadJson = i.PayloadJson,
                EvidenceStatus = i.EvidenceStatus, ExtrasJson = i.ExtrasJson, CreatedAt = at
            }).ToList();

            var compared = SrsRequirementComparer.Compare(
                staged.Select(s => new ComparedStagedItem(s.Id, s.Kind, s.OriginalId, s.Title, s.OriginalText)).ToList(), baseline);

            // Phase 3: the version each affected requirement had when compared, so a decision is refused if it changed since.
            var involved = compared.Select(c => c.Existing?.ArtifactId).OfType<Guid>()
                .Concat(compared.SelectMany(c => c.Candidates.Select(x => x.Candidate.ArtifactId))).Distinct().ToList();
            var versions = await _db.Artifacts.AsNoTracking().Where(a => involved.Contains(a.Id))
                .Select(a => new { a.Id, a.CurrentVersion }).ToDictionaryAsync(a => a.Id, a => a.CurrentVersion, cancellationToken);
            changes = compared.Select(c => new SrsRequirementChange
            {
                Id = Guid.NewGuid(), VersionSourceId = version.Id, ProjectId = version.ProjectId, Kind = c.Kind,
                StagedRequirementId = c.Staged?.Id,
                // An Uncertain item names its candidates only: no artifact is "matched" until a person decides.
                ExistingArtifactId = c.Kind == RequirementChangeKind.Uncertain ? null : c.Existing?.ArtifactId,
                ExistingCode = c.Kind == RequirementChangeKind.Uncertain ? null : c.Existing?.Code,
                ExistingArtifactVersion = c.Kind == RequirementChangeKind.Uncertain || c.Existing is null
                    ? null
                    : versions.TryGetValue(c.Existing.ArtifactId, out var seen) ? seen : null,
                MatchBasis = c.MatchBasis, Confidence = c.Confidence, IdChanged = c.IdChanged, Reworded = c.Reworded,
                PreviousOriginalId = c.Existing?.OriginalId, LatestOriginalId = c.Staged?.OriginalId,
                PreviousText = c.Existing is null ? null : SrsRequirementComparer.TextOf(c.Existing),
                LatestText = c.Staged is null ? null : SrsRequirementComparer.TextOf(c.Staged),
                Explanation = Truncate(c.Explanation, 2000),
                CandidatesJson = c.Candidates.Count == 0 ? null : JsonSerializer.Serialize(c.Candidates.Select(x => new
                {
                    artifactId = x.Candidate.ArtifactId, code = x.Candidate.Code, originalId = x.Candidate.OriginalId, similarity = x.Similarity,
                    version = versions.TryGetValue(x.Candidate.ArtifactId, out var cv) ? cv : (int?)null
                })),
                // Unchanged needs no decision unless flagged for confirmation (an ID change); everything else waits for the BA.
                ReviewStatus = SrsChangeReviewRules.InitialStatus(c.Kind, c.IdChanged), CreatedAt = at
            }).ToList();

            // Phase 4 (decision 3): earlier versions' review items are never closed automatically. The gate above refused
            // this comparison while any of them was unresolved, so there is nothing open to supersede here.

            audit = new AIExecution
            {
                Id = Guid.NewGuid(), ProjectId = version.ProjectId, OperationType = "SrsVersionExtraction", UserId = _currentUser.UserId,
                Timestamp = at, Model = extraction.Model, PromptTemplateVersion = extraction.PromptTemplateVersion,
                InputReference = version.Id.ToString(), OutputJson = extraction.RawResponse
            };

            _db.SrsStagedRequirements.AddRange(staged);
            _db.SrsRequirementChanges.AddRange(changes);
            _db.AIExecutions.Add(audit);
            added = true;

            // 5. Finish from Processing (the token holds the claimed value) in the same save as everything above.
            version.ProcessingStatus = SrsVersionStatus.Processed;
            version.ProcessingStatusChangedAt = at;
            version.ProcessingSummaryJson = JsonSerializer.Serialize(new ProcessingSummary(
                extraction.NotStated, extraction.IgnoredSuggestions, extraction.RepeatedInDocument, extraction.AcceptanceNotSaved,
                extraction.ListedAsRequirementsMovedToCriteria, extraction.Model, extraction.PromptTemplateVersion));
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            // Nothing of this attempt stays: rows added to the context are taken out again (removing an Added row
            // detaches it). Rows never added are left alone - removing them would attach them as deletions.
            if (added)
            {
                _db.SrsStagedRequirements.RemoveRange(staged);
                _db.SrsRequirementChanges.RemoveRange(changes);
                _db.AIExecutions.Remove(audit!);
            }

            version.ProcessingSummaryJson = null;

            if (ex is DbUpdateConcurrencyException)
            {
                // The claim was taken over (an expired lease recovered by another request): that request owns the version now.
                ArtifactPersistence.Undo(_db);
                throw new ConflictException("Another request took over comparing this version. Nothing from this attempt was saved; refresh to see its status.");
            }

            await MarkFailedAsync(version, ex);
            throw;
        }

        _logger.LogInformation(
            "SRS version {VersionId} compared: {Staged} staged items, {Changes} changes.", version.Id, staged.Count, changes.Count);
        return (await GetComparisonAsync(version.Id, cancellationToken))!;
    }

    private async Task MarkFailedAsync(RequirementSource version, Exception error)
    {
        version.ProcessingStatus = SrsVersionStatus.Failed;
        version.ProcessingError = Truncate(error is OperationCanceledException
            ? "The comparison was cancelled before it finished. Nothing was saved."
            : $"The comparison did not finish: {error.Message} Nothing was saved; it can be run again.", MaxErrorLength);
        version.ProcessingStatusChangedAt = _now();
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception saveError)
        {
            // Left Processing: the lease lets the next claim recover it (ADR-004 rule 6).
            _logger.LogWarning(saveError, "SRS version {VersionId}: could not record the failed comparison.", version.Id);
            ArtifactPersistence.Undo(_db);
        }

        _logger.LogWarning(error, "SRS version {VersionId}: comparison failed.", version.Id);
    }

    public async Task<SrsComparisonResponse?> GetComparisonAsync(Guid versionId, CancellationToken cancellationToken = default)
    {
        var version = await FindAsync(versionId, tracked: false, cancellationToken);
        if (version is null)
        {
            return null;
        }

        var staged = await _db.SrsStagedRequirements.AsNoTracking().Where(s => s.VersionSourceId == versionId).ToListAsync(cancellationToken);
        var changes = await _db.SrsRequirementChanges.AsNoTracking().Where(c => c.VersionSourceId == versionId).ToListAsync(cancellationToken);
        var stagedById = staged.ToDictionary(s => s.Id);
        var artifactIds = changes.Where(c => c.ExistingArtifactId is not null).Select(c => c.ExistingArtifactId!.Value).ToList();
        var statuses = await _db.Artifacts.AsNoTracking().Where(a => artifactIds.Contains(a.Id))
            .Select(a => new { a.Id, a.Status }).ToDictionaryAsync(a => a.Id, a => a.Status, cancellationToken);

        // Phase 3: decisions (oldest first) and where each accepted change stands in the normal approval workflow.
        var changeIds = changes.Select(c => c.Id).ToList();
        var decisions = (await _db.SrsChangeDecisions.AsNoTracking().Where(d => changeIds.Contains(d.ChangeId)).ToListAsync(cancellationToken))
            .OrderBy(d => d.DecidedAt).ToLookup(d => d.ChangeId);
        var results = await SrsChangeReviewRules.LoadResultsAsync(
            _db, changes.Select(c => c.ResultArtifactId).OfType<Guid>(), cancellationToken);
        var outcomes = changes.ToDictionary(c => c.Id, c => SrsChangeReviewRules.Outcome(
            c, c.ResultArtifactId is { } rid ? results.GetValueOrDefault(rid) : null, decisions[c.Id].LastOrDefault()?.Decision));

        // Requirement IDs the document itself defines that were not extracted: shown, never silently dropped.
        var inventory = SourceRequirementInventory.Build(version.RawText);
        // Same rule as the extraction status of a source (SourceIdCounting): an ID counts only for a staged item of its kind.
        var counting = SourceIdCounting.Count(inventory,
            staged.Where(s => s.OriginalId is not null)
                .Select(s => new SourceIdCounting.Citation(SourceIdCounting.KindOf(s.Kind), s.OriginalId!, [s.OriginalId!])),
            SrsStaging.NormalizeId);
        var stated = inventory.Items.Where(i => i.Kind != SourceRequirementInventory.Other).ToList();
        var missing = version.ProcessingStatus == SrsVersionStatus.Processed ? counting.MissingIds : [];
        var summary = version.ProcessingSummaryJson is null ? null : JsonSerializer.Deserialize<ProcessingSummary>(version.ProcessingSummaryJson);

        static int Order(RequirementChangeKind kind) => kind switch
        {
            RequirementChangeKind.Uncertain => 0,
            RequirementChangeKind.Modified => 1,
            RequirementChangeKind.New => 2,
            RequirementChangeKind.Removed => 3,
            _ => 4
        };

        var rows = changes
            .OrderBy(c => Order(c.Kind))
            .ThenBy(c => c.LatestOriginalId ?? c.PreviousOriginalId ?? c.ExistingCode, StringComparer.OrdinalIgnoreCase)
            .Select(c =>
            {
                var item = c.StagedRequirementId is { } sid ? stagedById.GetValueOrDefault(sid) : null;
                return new SrsChangeResponse(
                    c.Id, c.Kind, item?.Kind, c.LatestOriginalId, c.PreviousOriginalId, item?.Title, c.LatestText, c.PreviousText,
                    c.ExistingArtifactId, c.ExistingCode, c.ExistingArtifactId is { } aid && statuses.TryGetValue(aid, out var st) ? st : null,
                    c.MatchBasis, c.Confidence, c.IdChanged, c.Reworded, c.Explanation, item?.SourceSection, item?.EvidenceStatus,
                    Candidates(c.CandidatesJson), c.ReviewStatus,
                    SrsChangeReviewRules.RequiresDecision(c.Kind, c.IdChanged),
                    SrsChangeReviewRules.AllowedDecisions(c.Kind, c.ReviewStatus),
                    outcomes[c.Id], c.ExistingArtifactVersion,
                    c.ResultArtifactId, c.ResultArtifactCode, c.ResultVersion,
                    c.ResultArtifactId is { } resultId && results.TryGetValue(resultId, out var r) ? r.Status : null,
                    decisions[c.Id].Select(SrsChangeDecisionResponse.From).ToList());
            })
            .ToList();

        return new SrsComparisonResponse(
            version.Id, SrsVersions.VersionOf(version), SrsVersions.DocumentIdOf(version), version.ProcessingStatus, version.ProcessingError,
            version.ProcessingStatus == SrsVersionStatus.Processed ? version.ProcessingStatusChangedAt : null,
            new SrsComparisonSummary(
                changes.Count(c => c.Kind == RequirementChangeKind.New), changes.Count(c => c.Kind == RequirementChangeKind.Modified),
                changes.Count(c => c.Kind == RequirementChangeKind.Unchanged), changes.Count(c => c.Kind == RequirementChangeKind.Removed),
                changes.Count(c => c.Kind == RequirementChangeKind.Uncertain), changes.Count(c => c.IdChanged), changes.Count(c => c.Reworded)),
            new SrsExtractionSummary(
                staged.Count(s => s.Kind == StagedRequirementKind.Functional), staged.Count(s => s.Kind == StagedRequirementKind.NonFunctional),
                staged.Count(s => s.Kind == StagedRequirementKind.AcceptanceCriterion), stated.Count, missing,
                summary?.NotStated ?? 0, summary?.IgnoredSuggestions ?? 0, summary?.Repeated ?? 0, summary?.Model, summary?.PromptTemplateVersion),
            rows,
            SrsChangeReviewRules.Summarize(changes.Select(c => (c, outcomes[c.Id])).ToList()));
    }

    private static IReadOnlyList<SrsCandidateResponse> Candidates(string? json)
    {
        if (json is null) return [];
        try
        {
            return JsonSerializer.Deserialize<List<SrsCandidateResponse>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // Every existing requirement of the project - FRs, NFRs and requirement-level acceptance criteria, from any source, in
    // any status - with what the comparison needs. AI suggestions (SuggestedRequirement) are never part of it.
    private async Task<List<BaselineRequirement>> LoadBaselineAsync(RequirementSource version, CancellationToken cancellationToken)
    {
        var documentId = SrsVersions.DocumentIdOf(version);
        var documentSources = await _db.RequirementSources.AsNoTracking()
            .Where(s => s.ProjectId == version.ProjectId && (s.Id == documentId || s.DocumentGroupId == documentId) && s.Id != version.Id)
            .Select(s => s.Id).ToListAsync(cancellationToken);
        var types = new[] { ArtifactType.FunctionalRequirement, ArtifactType.NonFunctionalRequirement, ArtifactType.RequirementAcceptanceCriterion };
        var artifacts = await _db.Artifacts.AsNoTracking()
            .Where(a => a.ProjectId == version.ProjectId && types.Contains(a.ArtifactType))
            .ToListAsync(cancellationToken);

        return artifacts.Select(a =>
        {
            using var doc = Parse(a.DataJson);
            var root = doc?.RootElement;
            var provenance = Text(root, "Provenance");
            return new BaselineRequirement(
                a.Id, a.Code, a.ArtifactType, a.Status, Text(root, "OriginalId"), Strings(root, "SourceIds"), a.Title,
                Text(root, "OriginalText"), Text(root, "Description"),
                a.RequirementSourceId is { } sid && documentSources.Contains(sid),
                string.Equals(provenance, RequirementProvenanceFields.Srs, StringComparison.OrdinalIgnoreCase));
        }).ToList();
    }

    private static JsonDocument? Parse(string json)
    {
        try
        {
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Payload keys may be PascalCase (generation) or camelCase (edits): looked up ignoring case.
    private static JsonElement? Property(JsonElement? root, string name)
    {
        if (root is not { ValueKind: JsonValueKind.Object } obj) return null;
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        }

        return null;
    }

    private static string? Text(JsonElement? root, string name) =>
        Property(root, name) is { ValueKind: JsonValueKind.String } v && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;

    private static IReadOnlyList<string> Strings(JsonElement? root, string name) =>
        Property(root, name) is { ValueKind: JsonValueKind.Array } v
            ? v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
            : [];

    // Membership (else null, not told apart from a missing source) and the raw-source rule (S2).
    private async Task<RequirementSource?> FindAsync(Guid id, bool tracked, CancellationToken cancellationToken)
    {
        var query = tracked ? _db.RequirementSources : _db.RequirementSources.AsNoTracking();
        var source = await query.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (source is null || !await _projectAccess.IsMemberAsync(source.ProjectId, cancellationToken))
        {
            return null;
        }

        if (!_currentUser.CanReadRawSources())
        {
            throw new UnauthorizedAccessException("SRS version comparisons are not available to your role; use the approved requirements.");
        }

        return source;
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

    private sealed record ProcessingSummary(
        int NotStated, int IgnoredSuggestions, int Repeated, int AcceptanceNotSaved, int MovedToCriteria, string? Model, string? PromptTemplateVersion);
}

public record SrsComparisonResponse(
    Guid VersionId, int VersionNumber, Guid DocumentId, SrsVersionStatus? Status, string? StatusNote, DateTime? ComparedAt,
    SrsComparisonSummary Summary, SrsExtractionSummary Extraction, IReadOnlyList<SrsChangeResponse> Changes, SrsReviewSummary Review);

public record SrsComparisonSummary(int New, int Modified, int Unchanged, int Removed, int Uncertain, int IdChanged, int Reworded);

// What was extracted from the version, and what the document states that was not extracted (MissingIds).
public record SrsExtractionSummary(
    int Functional, int NonFunctional, int AcceptanceCriteria, int StatedIdsInDocument, IReadOnlyList<string> MissingIds,
    int NotStated, int IgnoredSuggestions, int Repeated, string? Model, string? PromptTemplateVersion);

public record SrsChangeResponse(
    Guid Id, RequirementChangeKind Kind, StagedRequirementKind? ItemKind, string? LatestOriginalId, string? PreviousOriginalId,
    string? Title, string? LatestText, string? PreviousText, Guid? ExistingArtifactId, string? ExistingCode, ArtifactStatus? ExistingStatus,
    string MatchBasis, double? Confidence, bool IdChanged, bool Reworded, string Explanation, string? SourceSection, string? EvidenceStatus,
    IReadOnlyList<SrsCandidateResponse> Candidates, ChangeReviewStatus ReviewStatus,
    // Phase 3 review: whether the change needs a decision, the decisions open to it now, where it stands (Outcome, see
    // SrsChangeReviewRules.Outcome), the artifact an accepted change produced and its status, and every decision made.
    bool DecisionRequired, IReadOnlyList<SrsChangeDecisionKind> AllowedDecisions, string Outcome, int? ExistingArtifactVersion,
    Guid? ResultArtifactId, string? ResultArtifactCode, int? ResultVersion, ArtifactStatus? ResultStatus,
    IReadOnlyList<SrsChangeDecisionResponse> Decisions);

public record SrsCandidateResponse(Guid ArtifactId, string Code, string? OriginalId, double Similarity, int? Version = null);
