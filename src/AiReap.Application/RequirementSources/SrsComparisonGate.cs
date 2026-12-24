using AiReap.Application.Common;
using AiReap.Application.Persistence;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace AiReap.Application.RequirementSources;

// One decision that must be made before a later version of the document can be compared (ADR-004 phase 4): a change of
// an earlier compared version still waiting for the Business Analyst (open, modification requested) or for a reviewer
// (an accepted draft or revision not yet approved, a proposed retirement). Label = the requirement's document ID, else
// its code. ResultCode / ResultVersion = what an accepted change produced (the draft or revision waiting for approval).
public record SrsComparisonBlocker(
    Guid VersionId, int VersionNumber, Guid ChangeId, RequirementChangeKind Kind, string Label, string? ExistingCode,
    string Outcome, string WaitingFor, string? ResultCode, int? ResultVersion, string Action);

// 409: the version cannot be compared until the decisions listed are made. Nothing was claimed, extracted or changed.
public sealed class SrsComparisonBlockedException(int versionNumber, IReadOnlyList<SrsComparisonBlocker> blockers)
    : ConflictException(SrsComparisonGate.Explain(versionNumber, blockers))
{
    public int VersionNumber { get; } = versionNumber;
    public IReadOnlyList<SrsComparisonBlocker> Blockers { get; } = blockers;
}

// Decision 3 of phase 4: a new version may be uploaded at any time, but it is not compared while an earlier version of the
// same document still has unresolved BA or reviewer decisions. Open review items are never closed automatically
// (superseded): they stay open until a person decides them, and the comparison waits. Checked before the processing
// claim, so a blocked request extracts nothing, calls no AI and changes nothing.
public static class SrsComparisonGate
{
    public const string WaitingForBusinessAnalyst = "Business Analyst";
    public const string WaitingForReviewer = "Reviewer";

    public static async Task EnsureCanCompareAsync(IAiReapDbContext db, RequirementSource version, CancellationToken cancellationToken)
    {
        var documentId = SrsVersions.DocumentIdOf(version);
        var number = SrsVersions.VersionOf(version);

        // A later version was compared already: comparing this one now would review an out-of-date document against it.
        var later = await db.RequirementSources.AsNoTracking()
            .Where(s => s.DocumentGroupId == documentId && s.VersionNumber > number && s.ProcessingStatus == SrsVersionStatus.Processed)
            .Select(s => s.VersionNumber).ToListAsync(cancellationToken);
        if (later.Count > 0)
        {
            throw new ConflictException(
                $"Version {later.Max()} of this document has already been compared, so version {number} is out of date and is not compared. " +
                "Withdraw it, or upload the latest document as a new version.");
        }

        var blockers = await BlockersAsync(db, documentId, number, cancellationToken);
        if (blockers.Count > 0)
        {
            throw new SrsComparisonBlockedException(number, blockers);
        }
    }

    // The unresolved decisions of every compared version of the document numbered below `beforeVersion`, oldest first.
    public static async Task<IReadOnlyList<SrsComparisonBlocker>> BlockersAsync(
        IAiReapDbContext db, Guid documentId, int beforeVersion, CancellationToken cancellationToken)
    {
        var earlier = await db.RequirementSources.AsNoTracking()
            .Where(s => s.DocumentGroupId == documentId && s.VersionNumber < beforeVersion && s.ProcessingStatus == SrsVersionStatus.Processed)
            .Select(s => new { s.Id, s.VersionNumber }).ToListAsync(cancellationToken);
        if (earlier.Count == 0)
        {
            return [];
        }

        var ids = earlier.Select(e => e.Id).ToList();
        var numbers = earlier.ToDictionary(e => e.Id, e => e.VersionNumber ?? 0);
        var changes = await db.SrsRequirementChanges.AsNoTracking().Where(c => ids.Contains(c.VersionSourceId)).ToListAsync(cancellationToken);
        var changeIds = changes.Select(c => c.Id).ToList();
        var last = (await db.SrsChangeDecisions.AsNoTracking().Where(d => changeIds.Contains(d.ChangeId))
                .Select(d => new { d.ChangeId, d.DecidedAt, d.Decision }).ToListAsync(cancellationToken))
            .GroupBy(d => d.ChangeId)
            .ToDictionary(g => g.Key, g => g.OrderBy(d => d.DecidedAt).Last().Decision);
        var results = await SrsChangeReviewRules.LoadResultsAsync(db, changes.Select(c => c.ResultArtifactId).OfType<Guid>(), cancellationToken);

        return changes
            .Select(c => (Change: c, Outcome: SrsChangeReviewRules.Outcome(
                c, c.ResultArtifactId is { } rid ? results.GetValueOrDefault(rid) : null, last.TryGetValue(c.Id, out var d) ? d : null)))
            .Where(x => SrsChangeReviewRules.RequiresDecision(x.Change.Kind, x.Change.IdChanged) && SrsChangeReviewRules.Waiting(x.Outcome))
            .OrderBy(x => numbers[x.Change.VersionSourceId])
            .ThenBy(x => x.Outcome == "awaitingApproval" ? 1 : 0)
            .ThenBy(x => Label(x.Change), StringComparer.OrdinalIgnoreCase)
            .Select(x => Blocker(x.Change, x.Outcome, numbers[x.Change.VersionSourceId]))
            .ToList();
    }

    private static string Label(SrsRequirementChange change) =>
        change.LatestOriginalId ?? change.PreviousOriginalId ?? change.ExistingCode ?? "a requirement without an ID";

    private static SrsComparisonBlocker Blocker(SrsRequirementChange change, string outcome, int versionNumber)
    {
        var label = Label(change);
        var kind = change.Kind switch
        {
            RequirementChangeKind.New => "new requirement",
            RequirementChangeKind.Modified => "modified requirement",
            RequirementChangeKind.Removed => "removed requirement",
            RequirementChangeKind.Uncertain => "uncertain match",
            _ => "ID change"
        };
        var waitingFor = outcome == "awaitingApproval" ? WaitingForReviewer : WaitingForBusinessAnalyst;
        var action = outcome switch
        {
            "open" => $"Accept, reject or request a modification of the {kind} {label}.",
            "modificationRequested" => $"Accept or reject the {kind} {label} (a modification was requested).",
            _ when change.ReviewStatus == ChangeReviewStatus.RetirementProposed =>
                $"Approve or reject the proposed retirement of {change.ExistingCode ?? label}.",
            // A draft (New, or an Uncertain item added as new) is the result's first version; a revision is a later one.
            _ when change.ResultVersion == 1 =>
                $"Approve or reject the draft {change.ResultArtifactCode ?? label} created for {label}.",
            _ => $"Approve or reject revision v{change.ResultVersion} of {change.ResultArtifactCode ?? change.ExistingCode ?? label}."
        };
        return new SrsComparisonBlocker(
            change.VersionSourceId, versionNumber, change.Id, change.Kind, label, change.ExistingCode, outcome, waitingFor,
            change.ResultArtifactCode, change.ResultVersion, action);
    }

    public static string Explain(int versionNumber, IReadOnlyList<SrsComparisonBlocker> blockers)
    {
        var byVersion = blockers.GroupBy(b => b.VersionNumber).OrderBy(g => g.Key).Select(g =>
        {
            var ba = g.Count(b => b.WaitingFor == WaitingForBusinessAnalyst);
            var reviewer = g.Count(b => b.WaitingFor == WaitingForReviewer);
            var parts = new List<string>();
            if (ba > 0) parts.Add($"{ba} {(ba == 1 ? "decision" : "decisions")} for a Business Analyst");
            if (reviewer > 0) parts.Add($"{reviewer} {(reviewer == 1 ? "approval" : "approvals")} for a Reviewer");
            var examples = string.Join(", ", g.Take(5).Select(b => b.Label)) + (g.Count() > 5 ? ", ..." : string.Empty);
            return $"version {g.Key}: {string.Join(" and ", parts)} ({examples})";
        });
        return $"Version {versionNumber} cannot be compared yet: the review of an earlier version is not finished - " +
               $"{string.Join("; ", byVersion)}. Complete those decisions first. Nothing was compared or changed; " +
               "open review items are never closed automatically.";
    }
}
