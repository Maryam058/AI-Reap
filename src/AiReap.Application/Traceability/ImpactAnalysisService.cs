using AiReap.Application.Common;
using AiReap.Application.Persistence;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace AiReap.Application.Traceability;

public class ImpactAnalysisService : IImpactAnalysisService
{
    private const int MaxHops = 3;

    private readonly IAiReapDbContext _db;
    private readonly IProjectAccessService _projectAccess;
    private readonly ICurrentUser _currentUser;

    public ImpactAnalysisService(IAiReapDbContext db, IProjectAccessService projectAccess, ICurrentUser currentUser)
    {
        _db = db;
        _projectAccess = projectAccess;
        _currentUser = currentUser;
    }

    public async Task<ImpactAnalysisResult?> AnalyzeAsync(Guid artifactId, CancellationToken cancellationToken = default)
    {
        var artifact = await _db.Artifacts.FirstOrDefaultAsync(a => a.Id == artifactId, cancellationToken);
        if (artifact is null)
        {
            return null;
        }

        await _projectAccess.EnsureMemberAsync(artifact.ProjectId, cancellationToken);
        if (!_currentUser.CanSee(artifact))
        {
            return null;
        }

        // The walk itself spans every artifact (notices must reach all of them); only what is reported is filtered.
        var found = (await WalkDownstreamAsync(artifact, cancellationToken)).Where(x => _currentUser.CanSee(x.Artifact)).ToList();

        ImpactedArtifact ToImpacted(Impact x) => new(
            x.Artifact.Id, x.Artifact.Code, x.Artifact.Title, x.Artifact.ArtifactType.ToString(), x.Artifact.Status.ToString(),
            x.Edge.ToString(), x.Path);

        var approvedOrLater = found.Where(x => ArtifactStatusTransitions.IsApprovedOrLater(x.Artifact.Status)).Select(ToImpacted).ToList();
        var other = found.Where(x => !ArtifactStatusTransitions.IsApprovedOrLater(x.Artifact.Status)).Select(ToImpacted).ToList();

        return new ImpactAnalysisResult(artifact.Id, artifact.Code, artifact.Title, approvedOrLater, other);
    }

    // §22 — called when approved content changes. Flags every downstream artifact with an open
    // notice (replacing any still-open notice from an earlier change of the same source, so one
    // artifact never accumulates duplicates). Nothing downstream is modified.
    //
    // Only stages the notices in the context; it does not save. The caller saves them in the
    // same SaveChangesAsync as the change and its new version, so an edit is never committed without
    // its notices (or notices without the edit). Call it after the new version number is assigned.
    public async Task<int> StageNoticesForChangeAsync(Artifact changed, CancellationToken cancellationToken = default)
    {
        var found = await WalkDownstreamAsync(changed, cancellationToken);
        if (found.Count == 0)
        {
            return 0;
        }

        var affectedIds = found.Select(f => f.Artifact.Id).ToList();
        var stillOpen = await _db.ArtifactImpactNotices
            .Where(n => n.SourceArtifactId == changed.Id && n.AcknowledgedAt == null && affectedIds.Contains(n.AffectedArtifactId))
            .ToListAsync(cancellationToken);

        var now = DateTime.UtcNow;
        foreach (var old in stillOpen)
        {
            // Superseded by the newer change; recorded as acknowledged by the system, not deleted.
            old.AcknowledgedAt = now;
            old.AcknowledgedByUserId = _currentUser.UserId;
            old.AcknowledgementNote = $"Superseded by v{changed.CurrentVersion} of {changed.Code}.";
        }

        foreach (var impact in found)
        {
            _db.ArtifactImpactNotices.Add(new ArtifactImpactNotice
            {
                Id = Guid.NewGuid(),
                ProjectId = changed.ProjectId,
                SourceArtifactId = changed.Id,
                SourceVersion = changed.CurrentVersion,
                AffectedArtifactId = impact.Artifact.Id,
                Path = impact.Path.Length <= 1000 ? impact.Path : impact.Path[..1000],
                CreatedByUserId = _currentUser.UserId,
                CreatedAt = now
            });
        }

        return found.Count;
    }

    public async Task<IReadOnlyList<ImpactNoticeResponse>> GetNoticesForProjectAsync(Guid projectId, bool includeAcknowledged, CancellationToken cancellationToken = default)
    {
        var query = _db.ArtifactImpactNotices.Where(n => n.ProjectId == projectId);
        if (!includeAcknowledged)
        {
            query = query.Where(n => n.AcknowledgedAt == null);
        }

        return await ToResponsesAsync(query, cancellationToken);
    }

    public async Task<IReadOnlyList<ImpactNoticeResponse>> GetNoticesForArtifactAsync(Guid artifactId, CancellationToken cancellationToken = default)
    {
        var artifact = await _db.Artifacts.FirstOrDefaultAsync(a => a.Id == artifactId, cancellationToken);
        if (artifact is null)
        {
            return [];
        }

        await _projectAccess.EnsureMemberAsync(artifact.ProjectId, cancellationToken);
        if (!_currentUser.CanSee(artifact))
        {
            return [];
        }

        return await ToResponsesAsync(_db.ArtifactImpactNotices.Where(n => n.AffectedArtifactId == artifactId), cancellationToken);
    }

    public async Task<ImpactNoticeResponse?> AcknowledgeAsync(Guid noticeId, string? note, CancellationToken cancellationToken = default)
    {
        var notice = await _db.ArtifactImpactNotices.FirstOrDefaultAsync(n => n.Id == noticeId, cancellationToken);
        if (notice is null)
        {
            return null;
        }

        await _projectAccess.EnsureMemberAsync(notice.ProjectId, cancellationToken);
        if (!await _db.Artifacts.VisibleTo(_currentUser).AnyAsync(a => a.Id == notice.AffectedArtifactId, cancellationToken))
        {
            return null;
        }

        if (notice.AcknowledgedAt is null)
        {
            notice.AcknowledgedAt = DateTime.UtcNow;
            notice.AcknowledgedByUserId = _currentUser.UserId;
            notice.AcknowledgementNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
            await _db.SaveChangesAsync(cancellationToken);
        }

        return (await ToResponsesAsync(_db.ArtifactImpactNotices.Where(n => n.Id == noticeId), cancellationToken)).Single();
    }

    // Notices are listed by their affected artifact's visibility. The source is still named even when
    // a Developer can't open it: a notice exists because approved content was edited (which puts the
    // source back UnderReview), and the Developer owning the approved downstream task needs to know
    // which artifact changed - only its code and title, never its content.
    private async Task<IReadOnlyList<ImpactNoticeResponse>> ToResponsesAsync(IQueryable<ArtifactImpactNotice> notices, CancellationToken cancellationToken)
    {
        return await notices
            .OrderByDescending(n => n.CreatedAt)
            .Join(_db.Artifacts, n => n.SourceArtifactId, a => a.Id, (n, source) => new { n, source })
            .Join(_db.Artifacts.VisibleTo(_currentUser), x => x.n.AffectedArtifactId, a => a.Id, (x, affected) => new ImpactNoticeResponse(
                x.n.Id, x.n.SourceArtifactId, x.source.Code, x.source.Title, x.n.SourceVersion,
                x.n.AffectedArtifactId, affected.Code, affected.Title, affected.ArtifactType, affected.Status,
                x.n.Path, x.n.CreatedByUserId, x.n.CreatedAt, x.n.AcknowledgedByUserId, x.n.AcknowledgedAt, x.n.AcknowledgementNote))
            .ToListAsync(cancellationToken);
    }

    private sealed record Impact(Artifact Artifact, RelationshipType Edge, string Path);

    // The notices and the on-demand view keep their 3-hop walk (ImpactGraph.Walk, unchanged behaviour).
    private async Task<List<Impact>> WalkDownstreamAsync(Artifact root, CancellationToken cancellationToken)
    {
        var graph = await ImpactGraph.LoadAsync(_db, root.ProjectId, cancellationToken);
        return graph.Walk(root.Id, MaxHops).Select(s => new Impact(s.Artifact, s.Edge, s.Path)).ToList();
    }

    // ADR-004 phase 4 - the same directed walk for several roots over one graph load, deeper than the notices walk, with
    // each step's hop count and the artifact it was reached through. Read-only: nothing is staged or saved.
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<ImpactStep>>> TraceDownstreamAsync(
        Guid projectId, IReadOnlyCollection<Guid> rootIds, int maxHops, CancellationToken cancellationToken = default)
    {
        var graph = await ImpactGraph.LoadAsync(_db, projectId, cancellationToken);
        return rootIds.Distinct().ToDictionary(id => id, id => graph.Walk(id, maxHops));
    }
}
