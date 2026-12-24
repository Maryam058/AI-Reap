using AiReap.Application.Persistence;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace AiReap.Application.Traceability;

// One step of a downstream walk: the artifact reached, the relationship it was reached over, the readable path
// ("TC-004 tests US-002 derived from FR-012"), how many hops from the root (1 = direct), the artifact it was reached
// through (the root for a direct step), and whether the walk continued through it (conflict / duplicate pairs are
// reported one hop out, never walked through).
public sealed record ImpactStep(Artifact Artifact, RelationshipType Edge, string Path, int Hops, Guid ViaId, string Verb, bool Traversed);

// The project's traceability graph, loaded once, and the directed downstream walk §22 impact analysis has always used
// (moved here unchanged from ImpactAnalysisService so the notices, the on-demand view and the SRS version impact share
// it). An edge points "downstream" when the neighbour was produced from, implements, tests, or is governed by the
// current artifact:
//   X <-DerivedFrom- Y, X <-Implements- Y, X <-DependsOn- Y, X <-LinkedRule- Y, X -TestedBy-> Y.
// Conflict/duplicate pairs are sideways: reported one hop out, never walked through. Upstream artifacts (e.g. the
// business objective an FR serves) are never reported as "impacted". Breadth-first, so each artifact is reported once,
// on its shortest path.
public sealed class ImpactGraph
{
    private readonly Dictionary<Guid, Artifact> _byId;
    private readonly List<ArtifactRelationship> _relationships;

    private ImpactGraph(Dictionary<Guid, Artifact> byId, List<ArtifactRelationship> relationships)
    {
        _byId = byId;
        _relationships = relationships;
    }

    public IReadOnlyDictionary<Guid, Artifact> Artifacts => _byId;

    public IReadOnlyList<ArtifactRelationship> Relationships => _relationships;

    public static async Task<ImpactGraph> LoadAsync(IAiReapDbContext db, Guid projectId, CancellationToken cancellationToken)
    {
        var allArtifacts = await db.Artifacts.Where(a => a.ProjectId == projectId).ToListAsync(cancellationToken);
        var byId = allArtifacts.ToDictionary(a => a.Id);
        var ids = byId.Keys.ToList();
        var relationships = await db.ArtifactRelationships
            .Where(r => ids.Contains(r.SourceArtifactId) || ids.Contains(r.TargetArtifactId))
            .ToListAsync(cancellationToken);
        return new ImpactGraph(byId, relationships);
    }

    private IEnumerable<(Guid Next, RelationshipType Edge, bool Traverse, string Verb)> Downstream(Guid id)
    {
        foreach (var r in _relationships)
        {
            if (r.TargetArtifactId == id && r.RelationshipType is RelationshipType.DerivedFrom or RelationshipType.Implements
                    or RelationshipType.DependsOn or RelationshipType.LinkedRule)
            {
                yield return (r.SourceArtifactId, r.RelationshipType, true, Verb(r.RelationshipType));
            }
            else if (r.SourceArtifactId == id && r.RelationshipType == RelationshipType.TestedBy)
            {
                yield return (r.TargetArtifactId, r.RelationshipType, true, "tests");
            }
            else if (r.RelationshipType is RelationshipType.ConflictsWith or RelationshipType.DuplicateOf
                     && (r.SourceArtifactId == id || r.TargetArtifactId == id))
            {
                yield return (r.SourceArtifactId == id ? r.TargetArtifactId : r.SourceArtifactId, r.RelationshipType, false,
                    r.RelationshipType == RelationshipType.ConflictsWith ? "conflicts with" : "duplicates");
            }
        }
    }

    public IReadOnlyList<ImpactStep> Walk(Guid rootId, int maxHops)
    {
        if (!_byId.TryGetValue(rootId, out var root))
        {
            return [];
        }

        var visited = new HashSet<Guid> { root.Id };
        var found = new List<ImpactStep>();
        var frontier = new List<(Guid Id, string Path)> { (root.Id, root.Code) };

        for (var hop = 0; hop < maxHops && frontier.Count > 0; hop++)
        {
            var next = new List<(Guid, string)>();
            foreach (var (currentId, currentPath) in frontier)
            {
                foreach (var (otherId, edge, traverse, verb) in Downstream(currentId))
                {
                    if (!visited.Add(otherId) || !_byId.TryGetValue(otherId, out var other))
                    {
                        continue;
                    }

                    var path = $"{other.Code} {verb} {currentPath}";
                    found.Add(new ImpactStep(other, edge, path, hop + 1, currentId, verb, traverse));
                    if (traverse)
                    {
                        next.Add((otherId, path));
                    }
                }
            }

            frontier = next;
        }

        return found;
    }

    public static string Verb(RelationshipType type) => type switch
    {
        RelationshipType.DerivedFrom => "derived from",
        RelationshipType.Implements => "implements",
        RelationshipType.DependsOn => "depends on",
        RelationshipType.LinkedRule => "is a rule for",
        _ => type.ToString()
    };
}
