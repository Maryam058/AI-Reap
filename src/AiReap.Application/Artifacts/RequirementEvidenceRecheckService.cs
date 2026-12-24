using System.Text.Json;
using System.Text.Json.Nodes;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Application.Common;
using AiReap.Application.Persistence;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace AiReap.Application.Artifacts;

public sealed record RecheckedQuote(string Before, string After);

public sealed record RecheckedRequirement(
    Guid Id,
    string Code,
    string EvidenceStatusBefore,
    string EvidenceStatusAfter,
    IReadOnlyList<RecheckedQuote> Quotes,
    IReadOnlyList<string> UnsupportedNumbersBefore,
    IReadOnlyList<string> UnsupportedNumbersAfter,
    // The version written when applied; null in a preview.
    int? NewVersion);

public sealed record RequirementEvidenceRecheckResponse(bool Applied, int Checked, IReadOnlyList<RecheckedRequirement> Changed);

public interface IRequirementEvidenceRecheckService
{
    Task<RequirementEvidenceRecheckResponse> RecheckAsync(Guid projectId, bool apply, CancellationToken cancellationToken = default);
}

// One-off repair for requirements extracted before RequirementEvidence.ExpandShortQuotes existed: an
// extracted FR/NFR whose only evidence problem is a quote too short to check, although its stored
// originalText is the source's own words. Deterministic - no AI call. Only unverified FR/NFRs that are
// not approved (or later) are looked at, and only their too-short "srs" quotes can change; everything
// else in the record stays as it was. A preview (apply = false) writes nothing. Applied, each changed
// requirement gets a new version (its history shows the reason) and keeps its status; the
// re-check changes no rule, status, permission or lifecycle gate.
public sealed class RequirementEvidenceRecheckService : IRequirementEvidenceRecheckService
{
    public const string VersionReason =
        "Evidence re-checked: a cited quote too short to check was replaced by the sentence of the requirement's source text that contains it.";

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly IAiReapDbContext _db;
    private readonly ICurrentUser _currentUser;

    public RequirementEvidenceRecheckService(IAiReapDbContext db, ICurrentUser currentUser)
    {
        _db = db;
        _currentUser = currentUser;
    }

    public async Task<RequirementEvidenceRecheckResponse> RecheckAsync(Guid projectId, bool apply, CancellationToken cancellationToken = default)
    {
        var candidates = await _db.Artifacts
            .Where(a => a.ProjectId == projectId
                        && (a.ArtifactType == ArtifactType.FunctionalRequirement || a.ArtifactType == ArtifactType.NonFunctionalRequirement)
                        && !ArtifactStatusTransitions.ApprovedOrLaterStatuses.Contains(a.Status)
                        && a.RequirementSourceId != null)
            .ToListAsync(cancellationToken);
        var unverified = candidates.Where(a => Text(Parse(a.DataJson), "EvidenceStatus") == RequirementEvidence.Unverified).ToList();

        var sourceIds = unverified.Select(a => a.RequirementSourceId!.Value).Distinct().ToList();
        var sources = await _db.RequirementSources
            .Where(s => sourceIds.Contains(s.Id))
            .Select(s => new { s.Id, s.RawText })
            .ToListAsync(cancellationToken);
        var checkers = sources.ToDictionary(s => s.Id, s => RequirementEvidence.Create(s.RawText));

        var changed = new List<RecheckedRequirement>();
        foreach (var artifact in unverified)
        {
            if (!checkers.TryGetValue(artifact.RequirementSourceId!.Value, out var checker)) continue;
            var outcome = Recheck(artifact, checker);
            if (outcome is null) continue;

            int? newVersion = null;
            if (apply)
            {
                artifact.DataJson = outcome.Value.DataJson;
                AddNewVersion(artifact);
                newVersion = artifact.CurrentVersion;
            }

            changed.Add(outcome.Value.Report with { NewVersion = newVersion });
        }

        if (apply && changed.Count > 0)
        {
            await ArtifactConcurrency.SaveAsync(_db, cancellationToken);
        }

        return new RequirementEvidenceRecheckResponse(apply, unverified.Count, changed);
    }

    // The re-checked record and what changed, or null when nothing would.
    internal static (string DataJson, RecheckedRequirement Report)? Recheck(Artifact artifact, RequirementEvidence checker)
    {
        var payload = Parse(artifact.DataJson);
        if (string.IsNullOrWhiteSpace(Text(payload, "EvidenceCheck"))) return null; // made before evidence checks
        var evidenceKey = KeyOf(payload, "Evidence");
        if (evidenceKey is null || payload[evidenceKey] is not JsonArray evidenceNode) return null;

        var quotes = evidenceNode.Deserialize<List<EvidenceQuotePayload>>(ReadOptions) ?? [];
        var (status, expanded) = checker.ExpandShortQuotes(quotes, Text(payload, "OriginalText"), Text(payload, "OriginalId"));
        var replaced = Enumerable.Range(0, quotes.Count).Where(i => !ReferenceEquals(quotes[i], expanded[i])).ToList();
        if (replaced.Count == 0) return null;

        // Only the replaced quotes are rewritten; the others keep their stored JSON exactly.
        foreach (var i in replaced)
        {
            evidenceNode[i] = JsonSerializer.SerializeToNode(expanded[i]);
        }

        var statusBefore = Text(payload, "EvidenceStatus") ?? RequirementEvidence.Unverified;
        payload[KeyOf(payload, "EvidenceStatus") ?? "EvidenceStatus"] = status;

        var isFunctional = artifact.ArtifactType == ArtifactType.FunctionalRequirement;
        var claim = isFunctional
            ? RequirementEvidence.FunctionalClaim(Text(payload, "Preconditions"), Text(payload, "Inputs"), Text(payload, "Processing"), Text(payload, "ExpectedResult"))
            : RequirementEvidence.NonFunctionalClaim(Text(payload, "Description"), Text(payload, "TargetValue"));
        var numbersKey = KeyOf(payload, "UnsupportedNumbers") ?? "UnsupportedNumbers";
        var numbersBefore = (payload[numbersKey] as JsonArray)?.Select(n => n?.ToString() ?? string.Empty).ToList() ?? [];
        var numbersAfter = RequirementEvidence.UnsupportedNumbers(claim, expanded);
        payload[numbersKey] = new JsonArray(numbersAfter.Select(n => (JsonNode)n).ToArray());

        if (!isFunctional)
        {
            var support = RequirementEvidence.TargetSupportFor(Text(payload, "TargetOrigin"), Text(payload, "TargetValue"), expanded);
            var supportKey = KeyOf(payload, "TargetSupport");
            if (support is not null || supportKey is not null) payload[supportKey ?? "TargetSupport"] = support;
        }

        var report = new RecheckedRequirement(
            artifact.Id, artifact.Code, statusBefore, status,
            replaced.Select(i => new RecheckedQuote(quotes[i].Quote, expanded[i].Quote)).ToList(),
            numbersBefore, numbersAfter, null);
        return (payload.ToJsonString(), report);
    }

    private void AddNewVersion(Artifact artifact)
    {
        artifact.CurrentVersion += 1;
        artifact.UpdatedByUserId = _currentUser.UserId;
        artifact.UpdatedAt = DateTime.UtcNow;
        _db.ArtifactVersions.Add(new ArtifactVersion
        {
            Id = Guid.NewGuid(),
            ArtifactId = artifact.Id,
            VersionNumber = artifact.CurrentVersion,
            DataSnapshotJson = artifact.DataJson,
            Title = artifact.Title,
            Priority = artifact.Priority,
            Status = artifact.Status,
            ChangedByUserId = _currentUser.UserId,
            ChangedAt = DateTime.UtcNow,
            Reason = VersionReason,
            Origin = ArtifactOrigin.Human
        });
    }

    private static JsonObject Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private static string? KeyOf(JsonObject payload, string key) =>
        payload.Select(kv => kv.Key).FirstOrDefault(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));

    private static string? Text(JsonObject payload, string key) =>
        KeyOf(payload, key) is { } k && payload[k] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
