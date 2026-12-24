using AiReap.Application.Ai.Pipeline;
using AiReap.Domain.Enums;

namespace AiReap.Application.Ai;

// One counting rule for "present in the SRS / extracted / not extracted", shared by the extraction status of a
// source (ExtractionStatusService) and the extraction summary of a later SRS version (SrsVersionProcessingService),
// so the two never disagree:
//   Present    the requirement IDs the source defines, by kind (SourceRequirementInventory);
//   Extracted  those present IDs that something extracted OF THE SAME KIND stands for: an FR ID only by a functional
//              requirement, an NFR ID only by a non-functional requirement, an acceptance-criterion ID only by an
//              SRS acceptance criterion (a saved requirement's OriginalId / SourceIds, or a staged item's ID). So
//              "Extracted" is never larger than "Present" for a kind, ten artifacts citing one ID count once, and an
//              FR whose SourceIds list AC-1 does not make AC-1 extracted;
//   Missing    present IDs that nothing extracted of their own kind stands for, in source order;
//   Referenced the missing IDs that artifacts of another kind cite (an FR listing AC IDs it relates to): shown
//              apart, with the citing artifacts, never counted as extracted;
//   Other      IDs the source defines that are not FR / NFR / acceptance criteria (business rules, use cases): listed,
//              never counted as requirements and never silently dropped.
// Items extracted without a source ID, and items the source proposes but has not built, are counted apart by the caller.
public static class SourceIdCounting
{
    // Something extracted: the inventory kind it is (KindOf), its code, and the source IDs it stands for.
    public sealed record Citation(string Kind, string Code, IReadOnlyList<string> Ids);

    // A present ID not extracted as its own kind but cited by artifacts of another kind (codes in code order).
    public sealed record Reference(string Id, string Kind, IReadOnlyList<string> CitedBy);

    public sealed record Result(
        ExtractionKindCounts Present,
        ExtractionKindCounts Extracted,
        IReadOnlyList<string> MissingIds,
        IReadOnlyList<string> OtherIds)
    {
        public IReadOnlyList<Reference> ReferencedIds { get; init; } = [];

        // Per present ID: the first (by code) artifact of the ID's own kind that stands for it.
        public IReadOnlyDictionary<string, string> CodeById { get; init; } = new Dictionary<string, string>();
    }

    // The inventory kind of an extracted artifact type; null for every other type (never counted).
    public static string? KindOf(ArtifactType type) => type switch
    {
        ArtifactType.FunctionalRequirement => SourceRequirementInventory.Functional,
        ArtifactType.NonFunctionalRequirement => SourceRequirementInventory.NonFunctional,
        ArtifactType.RequirementAcceptanceCriterion => SourceRequirementInventory.AcceptanceCriterion,
        _ => null
    };

    public static string KindOf(StagedRequirementKind kind) => kind switch
    {
        StagedRequirementKind.NonFunctional => SourceRequirementInventory.NonFunctional,
        StagedRequirementKind.AcceptanceCriterion => SourceRequirementInventory.AcceptanceCriterion,
        _ => SourceRequirementInventory.Functional
    };

    public static Result Count(SourceRequirementInventory inventory, IEnumerable<Citation> citations, Func<string, string>? normalize = null)
    {
        normalize ??= id => id.Trim();
        var ordered = citations.OrderBy(c => c.Code, StringComparer.Ordinal).ToList();
        var ownKind = new Dictionary<(string Kind, string Id), string>(KeyComparer);
        var anyKind = new Dictionary<string, List<(string Kind, string Code)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var citation in ordered)
        {
            foreach (var id in citation.Ids.Where(i => !string.IsNullOrWhiteSpace(i)).Select(normalize).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ownKind.TryAdd((citation.Kind, id), citation.Code);
                if (!anyKind.TryGetValue(id, out var list))
                {
                    anyKind[id] = list = [];
                }

                list.Add((citation.Kind, citation.Code));
            }
        }

        var codes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in inventory.Items.Where(i => i.Kind != SourceRequirementInventory.Other))
        {
            if (ownKind.TryGetValue((item.Kind, normalize(item.Id)), out var code))
            {
                codes.TryAdd(item.Id, code);
            }
        }

        var result = Count(inventory, codes.ContainsKey);
        var referenced = inventory.Items
            .Where(i => i.Kind != SourceRequirementInventory.Other && !codes.ContainsKey(i.Id))
            .Select(i => (Item: i, Others: anyKind.GetValueOrDefault(normalize(i.Id))))
            .Where(x => x.Others is { Count: > 0 })
            .Select(x => new Reference(x.Item.Id, x.Item.Kind,
                x.Others!.Where(o => o.Kind != x.Item.Kind).Select(o => o.Code).Distinct(StringComparer.Ordinal).ToList()))
            .Where(r => r.CitedBy.Count > 0)
            .ToList();
        return result with { ReferencedIds = referenced, CodeById = codes };
    }

    // isExtracted(id, kind): something extracted of that kind stands for the ID.
    public static Result Count(SourceRequirementInventory inventory, Func<string, string, bool> isExtracted) =>
        Count(inventory, id => isExtracted(id, inventory.KindOf(id) ?? SourceRequirementInventory.Other));

    private static Result Count(SourceRequirementInventory inventory, Func<string, bool> isExtracted)
    {
        var stated = inventory.Items.Where(i => i.Kind != SourceRequirementInventory.Other).ToList();
        var extracted = stated.Where(i => isExtracted(i.Id)).ToList();
        int Of(IEnumerable<SourceRequirementInventory.Item> items, string kind) => items.Count(i => i.Kind == kind);
        return new Result(
            new ExtractionKindCounts(inventory.FunctionalCount, inventory.NonFunctionalCount, inventory.AcceptanceCriterionCount),
            new ExtractionKindCounts(
                Of(extracted, SourceRequirementInventory.Functional),
                Of(extracted, SourceRequirementInventory.NonFunctional),
                Of(extracted, SourceRequirementInventory.AcceptanceCriterion)),
            stated.Where(i => !isExtracted(i.Id)).Select(i => i.Id).ToList(),
            inventory.IdsOf(SourceRequirementInventory.Other));
    }

    private static readonly IEqualityComparer<(string Kind, string Id)> KeyComparer = new KindIdComparer();

    private sealed class KindIdComparer : IEqualityComparer<(string Kind, string Id)>
    {
        public bool Equals((string Kind, string Id) x, (string Kind, string Id) y) =>
            string.Equals(x.Kind, y.Kind, StringComparison.Ordinal) && string.Equals(x.Id, y.Id, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Kind, string Id) obj) =>
            HashCode.Combine(obj.Kind, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Id));
    }
}
