using AiReap.Application.Common;
using AiReap.Application.Persistence;
using AiReap.Application.Traceability;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace AiReap.Application.RequirementSources;

public interface ISrsVersionImpactService
{
    // The downstream impact of a compared version's requirement changes (ADR-004 phase 4). Read-only: no artifact, link,
    // notice or decision is written, and no AI is called. Null when the version does not exist or is in a project the caller
    // is not a member of (not told apart); 409 when it is not a compared later version.
    Task<SrsVersionImpactResponse?> GetImpactAsync(Guid versionId, CancellationToken cancellationToken = default);
}

// Impact analysis of an SRS version (ADR-004 phase 4, decision 4). For every change the comparison found, which existing
// artifacts trace to the requirement it concerns, over the project's traceability relationships, using the same directed
// downstream walk as §22 impact analysis (ImpactAnalysisService / ImpactGraph), deeper (MaxHops) so that criteria under
// stories, tasks under stories and tests under criteria are reached:
//   direct   - one relationship from the requirement (a story derived from it, a test of it, a rule for it, ...)
//   indirect - reached through another artifact (a criterion of a story derived from it, ...), with the path.
// Requirements are put in one of: new, modified, removed (proposed, not yet retired), retired, unchanged, uncertain (not yet
// matched). Unchanged requirements' downstream is counted as unaffected, never listed as affected. Changes the BA or the
// reviewer rejected are listed with their impact, but marked as having no effect and left out of the totals.
// Nothing is modified because it appears here: impact notices are written only by the workflow that changes approved content.
public class SrsVersionImpactService : ISrsVersionImpactService
{
    public const int MaxHops = 6;

    private readonly IAiReapDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly IImpactAnalysisService _impact;

    public SrsVersionImpactService(IAiReapDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess, IImpactAnalysisService impact)
    {
        _db = db;
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _impact = impact;
    }

    public async Task<SrsVersionImpactResponse?> GetImpactAsync(Guid versionId, CancellationToken cancellationToken = default)
    {
        var version = await _db.RequirementSources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == versionId, cancellationToken);
        if (version is null || !await _projectAccess.IsMemberAsync(version.ProjectId, cancellationToken))
        {
            return null;
        }

        if (!_currentUser.CanReadRawSources())
        {
            throw new UnauthorizedAccessException("SRS version impact is not available to your role; use the approved requirements.");
        }

        if (!SrsVersions.IsLaterVersion(version) || version.ProcessingStatus != SrsVersionStatus.Processed)
        {
            throw new ConflictException("Impact is analysed for a compared later version of an SRS document. Compare the version first.");
        }

        var number = SrsVersions.VersionOf(version);
        var changes = await _db.SrsRequirementChanges.AsNoTracking().Where(c => c.VersionSourceId == versionId).ToListAsync(cancellationToken);
        var staged = (await _db.SrsStagedRequirements.AsNoTracking().Where(s => s.VersionSourceId == versionId)
                .Select(s => new { s.Id, s.Title }).ToListAsync(cancellationToken))
            .ToDictionary(s => s.Id, s => s.Title);
        var changeIds = changes.Select(c => c.Id).ToList();
        var decisions = (await _db.SrsChangeDecisions.AsNoTracking().Where(d => changeIds.Contains(d.ChangeId)).ToListAsync(cancellationToken))
            .OrderBy(d => d.DecidedAt).ToLookup(d => d.ChangeId);
        var results = await SrsChangeReviewRules.LoadResultsAsync(_db, changes.Select(c => c.ResultArtifactId).OfType<Guid>(), cancellationToken);

        var entries = changes.Select(c =>
        {
            var lastDecision = decisions[c.Id].LastOrDefault();
            var outcome = SrsChangeReviewRules.Outcome(c, c.ResultArtifactId is { } rid ? results.GetValueOrDefault(rid) : null, lastDecision?.Decision);
            var accept = decisions[c.Id].LastOrDefault(d => d.Decision == SrsChangeDecisionKind.Accept && d.ToStatus == ChangeReviewStatus.Accepted);
            var (category, root) = Classify(c, outcome, accept);
            return (Change: c, Outcome: outcome, Category: category, Root: root);
        }).ToList();

        var roots = entries.Select(e => e.Root).OfType<Guid>().Distinct().ToList();
        var walks = roots.Count == 0
            ? new Dictionary<Guid, IReadOnlyList<ImpactStep>>()
            : await _impact.TraceDownstreamAsync(version.ProjectId, roots, MaxHops, cancellationToken);
        var rootArtifacts = await _db.Artifacts.AsNoTracking().Where(a => roots.Contains(a.Id)).ToDictionaryAsync(a => a.Id, cancellationToken);
        var openNotices = (await _db.ArtifactImpactNotices.AsNoTracking()
                .Where(n => n.ProjectId == version.ProjectId && n.AcknowledgedAt == null && roots.Contains(n.SourceArtifactId))
                .Select(n => new { n.SourceArtifactId, n.AffectedArtifactId }).ToListAsync(cancellationToken))
            .Select(n => (n.SourceArtifactId, n.AffectedArtifactId)).ToHashSet();

        var requirements = new List<SrsImpactRequirement>();
        foreach (var e in entries.OrderBy(e => Order(e.Category)).ThenBy(e => Label(e.Change), StringComparer.OrdinalIgnoreCase))
        {
            var root = e.Root is { } id ? rootArtifacts.GetValueOrDefault(id) : null;
            var steps = root is not null && walks.TryGetValue(root.Id, out var w) ? w.Where(s => _currentUser.CanSee(s.Artifact)).ToList() : [];
            var effective = !Rejected(e.Outcome);
            var listsImpact = e.Category is not ("unchanged" or "uncertain");
            var affected = listsImpact && root is not null
                ? steps.Select(s => Impacted(s, root, e.Category, number, walks[root.Id], openNotices.Contains((root.Id, s.Artifact.Id)))).ToList()
                : [];
            requirements.Add(new SrsImpactRequirement(
                e.Change.Id, e.Category, e.Change.Kind, e.Outcome, effective, Label(e.Change),
                root?.Id, root?.Code ?? e.Change.ExistingCode,
                root?.Title ?? (e.Change.StagedRequirementId is { } sid ? staged.GetValueOrDefault(sid) : null),
                root?.ArtifactType.ToString(), root?.Status.ToString(),
                Explain(e.Change, e.Category, e.Outcome, root, number, steps.Count),
                steps.Count, affected));
        }

        // Totals over the changes that still have (or will have) an effect; each artifact counted once, by its nearest path.
        var counted = requirements.Where(r => r.Effective).SelectMany(r => r.Affected).ToList();
        var unique = counted.GroupBy(a => a.Id).Select(g => g.OrderBy(a => a.Hops).First()).ToList();
        var affectedIds = unique.Select(a => a.Id).ToHashSet();
        var unaffected = entries.Where(e => e.Category == "unchanged" && e.Root is { } r && walks.ContainsKey(r))
            .SelectMany(e => walks[e.Root!.Value].Where(s => _currentUser.CanSee(s.Artifact)).Select(s => s.Artifact.Id))
            .Where(id => !affectedIds.Contains(id)).Distinct().Count();

        var summary = new SrsImpactSummary(
            requirements.Count(r => r.Category == "new"), requirements.Count(r => r.Category == "modified"),
            requirements.Count(r => r.Category == "removed"), requirements.Count(r => r.Category == "retired"),
            requirements.Count(r => r.Category == "unchanged"), requirements.Count(r => r.Category == "uncertain"),
            unique.Count, unique.Count(a => a.Direct), unique.Count(a => !a.Direct), unique.Count(a => a.ApprovedOrLater),
            unaffected, counted.Count, counted.Count(a => a.OpenNotice));

        var byGroup = unique.GroupBy(a => a.Group)
            .Select(g => new SrsImpactGroupCount(g.Key, g.Count(a => a.Direct), g.Count(a => !a.Direct), g.Count(a => a.ApprovedOrLater)))
            .OrderBy(g => GroupOrder(g.Group)).ToList();

        return new SrsVersionImpactResponse(
            version.Id, number, SrsVersions.DocumentIdOf(version), version.ProcessingStatusChangedAt, MaxHops, summary, byGroup, requirements);
    }

    // The category shown for a change, and the existing artifact its impact is traced from (null: nothing to trace yet).
    private static (string Category, Guid? Root) Classify(SrsRequirementChange change, string outcome, SrsChangeDecision? accept) => change.Kind switch
    {
        RequirementChangeKind.New => ("new", change.ResultArtifactId),
        RequirementChangeKind.Modified => ("modified", change.ExistingArtifactId),
        RequirementChangeKind.Removed => (outcome == "retired" ? "retired" : "removed", change.ExistingArtifactId),
        RequirementChangeKind.Unchanged => ("unchanged", change.ExistingArtifactId),
        // Uncertain: only once the BA said what it is - a revision of the named candidate, or a new requirement.
        _ when accept?.Resolution == SrsChangeResolution.MatchCandidate => ("modified", change.ResultArtifactId),
        _ when accept?.Resolution == SrsChangeResolution.AddAsNew => ("new", change.ResultArtifactId),
        _ => ("uncertain", null)
    };

    private static bool Rejected(string outcome) => outcome is "rejected" or "rejectedByReviewer" or "superseded";

    private static SrsImpactedArtifact Impacted(ImpactStep step, Artifact root, string category, int versionNumber,
        IReadOnlyList<ImpactStep> walk, bool openNotice)
    {
        var a = step.Artifact;
        var what = category switch
        {
            "modified" => $"modified in version {versionNumber}",
            "removed" => $"removed from version {versionNumber} (retirement not yet approved)",
            "retired" => $"retired after version {versionNumber}",
            _ => $"new in version {versionNumber}"
        };
        string reason;
        if (!step.Traversed)
        {
            reason = $"{a.Code} {step.Verb} {(step.ViaId == root.Id ? root.Code : walk.First(s => s.Artifact.Id == step.ViaId).Artifact.Code)}, " +
                     $"which traces to {root.Code} ({what}). Shown for review; not followed further.";
        }
        else if (step.Hops == 1)
        {
            reason = $"{a.Code} {step.Verb} {root.Code}, which is {what}.";
        }
        else
        {
            var via = walk.First(s => s.Artifact.Id == step.ViaId).Artifact;
            reason = $"{a.Code} {step.Verb} {via.Code}, which traces to {root.Code} ({what}) - {step.Hops} links away.";
        }

        return new SrsImpactedArtifact(
            a.Id, a.Code, a.Title, a.ArtifactType.ToString(), Group(a.ArtifactType), a.Status.ToString(), step.Hops == 1, step.Hops,
            step.Edge.ToString(), step.Path, reason, ArtifactStatusTransitions.IsApprovedOrLater(a.Status), openNotice);
    }

    private static string Explain(SrsRequirementChange change, string category, string outcome, Artifact? root, int versionNumber, int downstream)
    {
        var label = Label(change);
        var effect = outcome switch
        {
            "rejected" => " The Business Analyst rejected this change, so it has no effect.",
            "rejectedByReviewer" => " The reviewer rejected what this change proposed, so it has no effect.",
            "superseded" => " This change was closed without a decision, so it has no effect.",
            "open" or "modificationRequested" => " Waiting for a Business Analyst decision: nothing has changed yet.",
            "awaitingApproval" => " Accepted; waiting for a reviewer: nothing downstream has changed.",
            _ => string.Empty
        };
        var count = downstream == 1 ? "1 downstream artifact traces" : $"{downstream} downstream artifacts trace";
        return category switch
        {
            "new" when root is null => $"{label} is new in version {versionNumber}. Nothing traces to it yet.{effect}",
            "new" => $"{label} is new in version {versionNumber} ({root.Code}); {count} to it.{effect}",
            "modified" => $"{label} ({root?.Code ?? change.ExistingCode}) is modified in version {versionNumber}; {count} to it and may need review.{effect}",
            "removed" => $"{label} ({change.ExistingCode}) is not in version {versionNumber}; {count} to it.{effect}",
            "retired" => $"{label} ({change.ExistingCode}) was retired: it is not in version {versionNumber}. {count} to it; links and history are kept.",
            "unchanged" => $"{label} ({change.ExistingCode}) is unchanged{(change.Reworded ? " (reworded, same meaning: the approved wording is kept)" : string.Empty)}" +
                           $"{(change.IdChanged ? $", now numbered {change.LatestOriginalId}" : string.Empty)}. Its {downstream} downstream artifacts are not affected.{effect}",
            _ => $"{label} is similar to an existing requirement but not reliably the same. Its impact is shown once the Business Analyst matches it or adds it as new.{effect}"
        };
    }

    private static string Label(SrsRequirementChange change) =>
        change.LatestOriginalId ?? change.PreviousOriginalId ?? change.ExistingCode ?? "Requirement without an ID";

    private static int Order(string category) => category switch
    {
        "modified" => 0, "removed" => 1, "retired" => 2, "new" => 3, "uncertain" => 4, _ => 5
    };

    public static string Group(ArtifactType type) => type switch
    {
        ArtifactType.BusinessRule => "Business rules",
        ArtifactType.UserStory => "User stories",
        ArtifactType.AcceptanceCriterion or ArtifactType.RequirementAcceptanceCriterion => "Acceptance criteria",
        ArtifactType.DesignArtifact => "Design specifications",
        ArtifactType.ApiSpecification => "APIs",
        ArtifactType.DataEntity => "Data entities",
        ArtifactType.ImplementationTask => "Tasks",
        ArtifactType.TestCase => "Tests",
        ArtifactType.FunctionalRequirement or ArtifactType.NonFunctionalRequirement => "Requirements",
        _ => "Other"
    };

    private static int GroupOrder(string group) => group switch
    {
        "Requirements" => 0, "Business rules" => 1, "User stories" => 2, "Acceptance criteria" => 3, "Design specifications" => 4,
        "APIs" => 5, "Data entities" => 6, "Tasks" => 7, "Tests" => 8, _ => 9
    };
}

public record SrsVersionImpactResponse(
    Guid VersionId, int VersionNumber, Guid DocumentId, DateTime? ComparedAt, int MaxHops, SrsImpactSummary Summary,
    IReadOnlyList<SrsImpactGroupCount> ByGroup, IReadOnlyList<SrsImpactRequirement> Requirements);

// Requirement counts per category; AffectedArtifacts = distinct artifacts reached from changes that have an effect (Direct +
// Indirect), ApprovedOrLater of those; UnaffectedDownstream = artifacts tracing only to unchanged requirements;
// TraceLinks = relationships on the reported paths; OpenNotices = of those, artifacts already flagged by an open notice.
public record SrsImpactSummary(
    int New, int Modified, int Removed, int Retired, int Unchanged, int Uncertain,
    int AffectedArtifacts, int Direct, int Indirect, int ApprovedOrLater, int UnaffectedDownstream, int TraceLinks, int OpenNotices);

public record SrsImpactGroupCount(string Group, int Direct, int Indirect, int ApprovedOrLater);

// Effective = false when the change was rejected (by the BA or the reviewer) or closed: listed, but not in the totals.
public record SrsImpactRequirement(
    Guid ChangeId, string Category, RequirementChangeKind ChangeKind, string Outcome, bool Effective, string Label,
    Guid? ArtifactId, string? Code, string? Title, string? ArtifactType, string? Status, string Explanation, int DownstreamCount,
    IReadOnlyList<SrsImpactedArtifact> Affected);

public record SrsImpactedArtifact(
    Guid Id, string Code, string Title, string ArtifactType, string Group, string Status, bool Direct, int Hops, string RelationshipType,
    string Path, string Reason, bool ApprovedOrLater, bool OpenNotice);
