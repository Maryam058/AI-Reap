using System.Text.Json;
using AiReap.Application.Artifacts;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Application.Common;
using AiReap.Application.Persistence;
using AiReap.Domain.Common;
using AiReap.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace AiReap.Application.Ai.Pipeline;

// v6 — one read-only view of what extraction found for a requirement source, so a person sees at once:
//   Present        what the SRS itself states (SourceRequirementInventory: FR / NFR / AC by ID, no AI);
//   Extracted      the present IDs that were extracted (an FR, NFR or requirement-level acceptance criterion saved
//                  with provenance "srs" or "clarification" stands for them), by kind - SourceIdCounting - and
//                  per source ID whether it was extracted; ExtractedWithoutId: such artifacts that stand for no
//                  present ID (all of them when the source has no IDs), by artifact type;
//   MissingIds     source IDs nothing extracted of their own kind cites; ReferencedIds: those of them artifacts of another
//                  kind cite (an FR listing AC IDs) - shown apart, never extracted; OtherIdList: IDs that are not
//                  FR/NFR/AC (listed, not counted); NotCriterionIds: acceptance-criterion IDs the source itself says are
//                  not criteria (a numbering note) - never present, missing or extracted (SourceRequirementInventory);
//   Proposed      items the SRS lists as proposed and not built (SuggestedRequirement, proposed_in_source) - never
//                  extracted requirements and never AI suggestions;
//   Suggestions    what the AI suggested to fill gaps, by decision (never part of the extracted counts);
//   NeedsClarification  open clarification questions, and pending suggestions about unclear requirements.
// State: not_started (no extraction recorded), running (in this process or as a batched run), completed.
// AutoExtract: the analysis is done, extraction never ran and nothing is saved for the source yet - the
// workspace then starts extraction by itself, once. No AI call, no write.
// GapAnalysis (after extraction): the deterministic gap findings (RequirementGapAnalysis); none = the extracted
// requirements are ready for review. AdditionalGeneration: where the person is in the additional-requirements
// workflow - asked, declined, generating, generated, failed (retry) - and how many suggestions it produced.
public record ExtractionKindCounts(int Functional, int NonFunctional, int AcceptanceCriteria)
{
    public int Total => Functional + NonFunctional + AcceptanceCriteria;
}

// Extracted / ArtifactCode: by an artifact of the ID's own kind. ReferencedBy: codes of artifacts of another kind that
// cite the ID while nothing of its own kind does (an FR listing an AC ID) - a reference, not an extraction.
public record ExtractionIdStatus(string Id, string Kind, string? Section, bool Extracted, string? ArtifactCode)
{
    public IReadOnlyList<string> ReferencedBy { get; init; } = [];

    // The source says this ID is not a criterion (Kind is "other"): shown as such, never missing.
    public bool NotACriterion { get; init; }
}

// A present ID not extracted as its own kind but cited by artifacts of another kind.
public record ExtractionReferencedId(string Id, string Kind, IReadOnlyList<string> CitedBy);

public record ExtractionSuggestionCounts(int Pending, int AlreadyCovered, int Accepted, int Rejected, int PendingFunctional, int PendingNonFunctional, int PendingAcceptanceCriteria);

// Items the SRS proposes but has not built, by type, and how many still await a decision.
public record ExtractionProposedCounts(int Functional, int NonFunctional, int Pending)
{
    public int Total => Functional + NonFunctional;
}

public record ExtractionClarificationCounts(int OpenQuestions, int UnclearRequirementSuggestions)
{
    public int Total => OpenQuestions + UnclearRequirementSuggestions;
}

// State: not_run (extraction has not finished) or completed.
public record GapAnalysisStatus(string State, IReadOnlyList<RequirementGap> Gaps)
{
    public const string NotRun = "not_run", Completed = "completed";
    public bool HasGaps => Gaps.Count > 0;
}

// State, in order of precedence:
//   not_available      extraction has not finished;
//   running            additional requirements are being generated now (this process);
//   completed          generation ran (or suggestions exist from before this workflow - v5/v6 runs);
//   failed             the person said yes but no generation was recorded (it failed or was interrupted): retry;
//   declined           the person chose to continue with the extracted requirements;
//   none_needed        the gap analysis found nothing: the extracted requirements are ready for review;
//   awaiting_decision  gaps were found and the person has not decided yet.
// Generated: every suggestion saved for the source (any decision), by type.
public record AdditionalGenerationStatus(string State, DateTime? LastRunAt, DateTime? DecidedAt, ExtractionKindCounts Generated)
{
    public const string NotAvailable = "not_available", Running = "running", Completed = "completed", Failed = "failed",
        Declined = "declined", NoneNeeded = "none_needed", AwaitingDecision = "awaiting_decision";
}

public record ExtractionStatus(
    string State,
    DateTime? LastRunAt,
    string? PromptTemplateVersion,
    bool AnalysisDone,
    bool AutoExtract,
    ExtractionKindCounts Present,
    ExtractionKindCounts Extracted,
    int OtherIds,
    IReadOnlyList<string> MissingIds,
    IReadOnlyList<ExtractionIdStatus> Ids,
    ExtractionSuggestionCounts Suggestions,
    ExtractionClarificationCounts NeedsClarification)
{
    public GapAnalysisStatus GapAnalysis { get; init; } = new(GapAnalysisStatus.NotRun, []);
    public ExtractionKindCounts ExtractedWithoutId { get; init; } = new(0, 0, 0);
    public ExtractionProposedCounts Proposed { get; init; } = new(0, 0, 0);
    public IReadOnlyList<string> OtherIdList { get; init; } = [];
    // Acceptance-criterion IDs the source says are not criteria (numbering notes): not in OtherIdList, never missing.
    public IReadOnlyList<string> NotCriterionIds { get; init; } = [];
    // Missing IDs (also in MissingIds) that artifacts of another kind cite; never counted as extracted.
    public IReadOnlyList<ExtractionReferencedId> ReferencedIds { get; init; } = [];
    public AdditionalGenerationStatus AdditionalGeneration { get; init; } =
        new(AdditionalGenerationStatus.NotAvailable, null, null, new ExtractionKindCounts(0, 0, 0));

    public const string NotStarted = "not_started", Running = "running", Completed = "completed";
}

public interface IExtractionStatusService
{
    Task<ExtractionStatus?> GetAsync(Guid requirementSourceId, CancellationToken cancellationToken = default);
}

public class ExtractionStatusService : IExtractionStatusService
{
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly IAiReapDbContext _db;
    private readonly IProjectAccessService _projectAccess;

    public ExtractionStatusService(IAiReapDbContext db, IProjectAccessService projectAccess)
    {
        _db = db;
        _projectAccess = projectAccess;
    }

    public async Task<ExtractionStatus?> GetAsync(Guid requirementSourceId, CancellationToken cancellationToken = default)
    {
        var source = await _db.RequirementSources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == requirementSourceId, cancellationToken);
        if (source is null)
        {
            return null;
        }

        await _projectAccess.EnsureMemberAsync(source.ProjectId, cancellationToken);
        var sourceKey = source.Id.ToString();
        var runPrefix = sourceKey + "#";

        var executions = await _db.AIExecutions.AsNoTracking()
            .Where(e => e.ProjectId == source.ProjectId && e.InputReference != null
                        && (e.InputReference == sourceKey || e.InputReference.StartsWith(runPrefix))
                        && (e.OperationType == "RequirementGeneration" || e.OperationType == "RequirementAnalysis" || e.OperationType == "RequirementAnalysisRecord"
                            || e.OperationType == RequirementGenerationService.AdditionalOperationType
                            || e.OperationType == RequirementGenerationService.AdditionalDecisionOperationType))
            .Select(e => new { e.OperationType, e.Timestamp, e.PromptTemplateVersion, e.Accepted })
            .ToListAsync(cancellationToken);
        var lastGeneration = executions.Where(e => e.OperationType == "RequirementGeneration").MaxBy(e => e.Timestamp);

        var artifacts = await _db.Artifacts.AsNoTracking()
            .Where(a => a.RequirementSourceId == source.Id
                        && (a.ArtifactType == ArtifactType.FunctionalRequirement || a.ArtifactType == ArtifactType.NonFunctionalRequirement
                            || a.ArtifactType == ArtifactType.RequirementAcceptanceCriterion || a.ArtifactType == ArtifactType.SuggestedRequirement
                            || a.ArtifactType == ArtifactType.ClarificationQuestion))
            .ToListAsync(cancellationToken);

        var requirements = artifacts.Where(a => a.ArtifactType is ArtifactType.FunctionalRequirement or ArtifactType.NonFunctionalRequirement
            or ArtifactType.RequirementAcceptanceCriterion).ToList();

        // Extracted = saved from the source (or an answered clarification), not an accepted suggestion, not rejected or retired.
        var extracted = requirements
            .Where(a => !ArtifactStatusTransitions.IsInactive(a.Status))
            .Select(a => (Artifact: a, Provenance: Read(a.DataJson)))
            .Where(x => x.Provenance.Provenance != RequirementProvenanceFields.AcceptedSuggestion)
            .ToList();

        // An ID is extracted only by an artifact of its own kind (SourceIdCounting): an FR citing AC IDs is a reference.
        var inventory = SourceRequirementInventory.Build(source.RawText);
        var counts = SourceIdCounting.Count(inventory,
            extracted.Select(x => new SourceIdCounting.Citation(SourceIdCounting.KindOf(x.Artifact.ArtifactType)!, x.Artifact.Code, x.Provenance.Ids)));
        var codeById = counts.CodeById;
        var referencedBy = counts.ReferencedIds.ToDictionary(r => r.Id, r => r.CitedBy, StringComparer.OrdinalIgnoreCase);
        var ids = inventory.Items
            .Select(i => new ExtractionIdStatus(i.Id, i.Kind, i.Section, codeById.ContainsKey(i.Id), codeById.GetValueOrDefault(i.Id))
            {
                ReferencedBy = referencedBy.GetValueOrDefault(i.Id) ?? [],
                NotACriterion = i.NotACriterion
            })
            .ToList();
        var presentIds = inventory.Items.Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var withoutId = extracted.Where(x => !x.Provenance.Ids.Any(presentIds.Contains)).Select(x => x.Artifact.ArtifactType).ToList();

        // Items the SRS proposes (not built) are kept apart: not AI suggestions, so not in Suggestions, not in the
        // additional-requirements workflow and not "needs clarification".
        var allSuggestions = artifacts.Where(a => a.ArtifactType == ArtifactType.SuggestedRequirement)
            .Select(a => (Artifact: a, Payload: SuggestedRequirementService.Read(a.DataJson)))
            .ToList();
        var proposed = allSuggestions.Where(s => s.Payload.IsProposedInSource && s.Artifact.Status != ArtifactStatus.Rejected).ToList();
        var suggestions = allSuggestions.Where(s => !s.Payload.IsProposedInSource).ToList();
        var pending = suggestions.Where(s => s.Artifact.Status == ArtifactStatus.AiGenerated && s.Payload.CoveredBy.Count == 0).ToList();

        var questions = await ClarificationVisibility.FilterAsync(_db,
            artifacts.Where(a => a.ArtifactType == ArtifactType.ClarificationQuestion && !ArtifactStatusTransitions.IsInactive(a.Status)).ToList(), cancellationToken);
        var openQuestions = questions.Count(q =>
        {
            var payload = Deserialize<ClarificationQuestionPayload>(q.DataJson);
            return payload is null || string.Equals(payload.ClarificationStatus, "Open", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(payload.Answer);
        });

        var running = RequirementGenerationService.IsRunning(source.Id)
                      || await _db.AiChunkRuns.AsNoTracking().AnyAsync(r => r.RequirementSourceId == source.Id
                          && r.Operation == AiChunkRunOperation.Generate
                          && (r.Status == AiChunkRunStatus.Running || r.Status == AiChunkRunStatus.Staged), cancellationToken);
        var state = running ? ExtractionStatus.Running
            : lastGeneration is not null || requirements.Count > 0 ? ExtractionStatus.Completed
            : ExtractionStatus.NotStarted;
        var analysisDone = executions.Any(e => e.OperationType is "RequirementAnalysis" or "RequirementAnalysisRecord")
                           || artifacts.Any(a => a.ArtifactType == ArtifactType.ClarificationQuestion);

        // Additional-requirements workflow (after extraction only).
        var gapAnalysis = new GapAnalysisStatus(GapAnalysisStatus.NotRun, []);
        var additional = new AdditionalGenerationStatus(AdditionalGenerationStatus.NotAvailable, null, null, new ExtractionKindCounts(0, 0, 0));
        if (state == ExtractionStatus.Completed)
        {
            var gaps = await RequirementGapAnalysis.ForSourceAsync(_db, source, cancellationToken);
            gapAnalysis = new GapAnalysisStatus(GapAnalysisStatus.Completed, gaps);
            var lastRun = executions.Where(e => e.OperationType == RequirementGenerationService.AdditionalOperationType).MaxBy(e => e.Timestamp);
            var lastDecision = executions.Where(e => e.OperationType == RequirementGenerationService.AdditionalDecisionOperationType).MaxBy(e => e.Timestamp);
            var generated = new ExtractionKindCounts(
                suggestions.Count(x => x.Payload.RequirementType == SuggestedRequirementPayload.Functional),
                suggestions.Count(x => x.Payload.RequirementType == SuggestedRequirementPayload.NonFunctional),
                suggestions.Count(x => x.Payload.RequirementType == SuggestedRequirementPayload.AcceptanceCriterion));
            var additionalState =
                RequirementGenerationService.IsGeneratingAdditional(source.Id) ? AdditionalGenerationStatus.Running
                : lastDecision is { Accepted: true } && (lastRun is null || lastRun.Timestamp < lastDecision.Timestamp) ? AdditionalGenerationStatus.Failed
                : lastRun is not null || (lastDecision is null && suggestions.Count > 0) ? AdditionalGenerationStatus.Completed
                : lastDecision is { Accepted: false } ? AdditionalGenerationStatus.Declined
                : gaps.Count == 0 ? AdditionalGenerationStatus.NoneNeeded
                : AdditionalGenerationStatus.AwaitingDecision;
            additional = new AdditionalGenerationStatus(additionalState, lastRun?.Timestamp, lastDecision?.Timestamp, generated);
        }

        return new ExtractionStatus(
            state,
            lastGeneration?.Timestamp,
            lastGeneration?.PromptTemplateVersion,
            analysisDone,
            // Never for a later SRS version: it is processed by the version workflow, never extracted on its own.
            AutoExtract: analysisDone && state == ExtractionStatus.NotStarted && !string.IsNullOrWhiteSpace(source.RawText)
                && !AiReap.Application.RequirementSources.SrsVersions.IsLaterVersion(source),
            Present: counts.Present,
            Extracted: counts.Extracted,
            OtherIds: counts.OtherIds.Count,
            MissingIds: counts.MissingIds,
            Ids: ids,
            Suggestions: new ExtractionSuggestionCounts(
                pending.Count,
                suggestions.Count(s => s.Artifact.Status == ArtifactStatus.AiGenerated && s.Payload.CoveredBy.Count > 0),
                suggestions.Count(s => s.Artifact.Status == ArtifactStatus.Approved),
                suggestions.Count(s => s.Artifact.Status == ArtifactStatus.Rejected),
                pending.Count(s => s.Payload.RequirementType == SuggestedRequirementPayload.Functional),
                pending.Count(s => s.Payload.RequirementType == SuggestedRequirementPayload.NonFunctional),
                pending.Count(s => s.Payload.RequirementType == SuggestedRequirementPayload.AcceptanceCriterion)),
            NeedsClarification: new ExtractionClarificationCounts(
                openQuestions,
                pending.Count(s => s.Payload.GapType is "ambiguous" or "conflicting" or "incomplete" or "untestable")))
        {
            GapAnalysis = gapAnalysis,
            AdditionalGeneration = additional,
            ExtractedWithoutId = new ExtractionKindCounts(
                withoutId.Count(t => t == ArtifactType.FunctionalRequirement),
                withoutId.Count(t => t == ArtifactType.NonFunctionalRequirement),
                withoutId.Count(t => t == ArtifactType.RequirementAcceptanceCriterion)),
            Proposed = new ExtractionProposedCounts(
                proposed.Count(s => s.Payload.RequirementType != SuggestedRequirementPayload.NonFunctional),
                proposed.Count(s => s.Payload.RequirementType == SuggestedRequirementPayload.NonFunctional),
                proposed.Count(s => s.Artifact.Status == ArtifactStatus.AiGenerated)),
            OtherIdList = counts.OtherIds,
            NotCriterionIds = inventory.NotCriterionIds,
            ReferencedIds = counts.ReferencedIds.Select(r => new ExtractionReferencedId(r.Id, r.Kind, r.CitedBy)).ToList()
        };
    }

    // The provenance and the source IDs an FR / NFR / criterion stands for: its OriginalId and its sourceIds.
    private sealed record Provenanced(string? Provenance, IReadOnlyList<string> Ids);

    private static Provenanced Read(string dataJson)
    {
        var payload = Deserialize<IdsPayload>(dataJson);
        var ids = (payload?.SourceIds ?? []).Prepend(payload?.OriginalId)
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new Provenanced(payload?.Provenance, ids);
    }

    private sealed class IdsPayload
    {
        public string? Provenance { get; set; }
        public string? OriginalId { get; set; }
        public List<string>? SourceIds { get; set; }
    }

    private static T? Deserialize<T>(string json) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, ReadOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
