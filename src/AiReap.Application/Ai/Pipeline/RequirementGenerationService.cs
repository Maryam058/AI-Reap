using System.Text.Json;
using System.Text.Json.Serialization;
using AiReap.Application.Artifacts;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Application.Common;
using AiReap.Application.Knowledge;
using AiReap.Application.Persistence;
using AiReap.Application.Traceability;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AiReap.Application.Ai.Pipeline;

public class RequirementGenerationService : IRequirementGenerationService, IChunkRunOperation
{
    internal const string PromptTemplateVersion = "RequirementGeneration-v5";

    // The most suggestions one run saves (after duplicates and covered ones are dropped).
    internal const int MaxSuggestions = 25;

    // The system prompt, the context headings and DocumentContext are shared with the dry-run AI
    // plan (AiPlanService) and batched runs (AiChunkRunService), so they plan and send the prompt a
    // normal run sends. v3 = v2 plus sourceIds / dependsOnSourceIds; nothing was removed. v4 (P0-2)
    // = v3 plus requirementOrigin, derivationNote, assumedClarifications, evidence and targetOrigin,
    // with clarifications listed by code; assumptionStatus is no longer asked for (the server always
    // decided it - PersistAsync). v5 = extraction first: the requirement lists hold only requirements
    // the text (or an answered clarification) states, one item per stated requirement with its own
    // identifier, verbatim wording and priority (originalId, originalText, originalPriority,
    // description); anything the model infers goes into a separate suggestedRequirements list with a
    // reason and gap type, which the server saves apart as SuggestedRequirement artifacts.
    internal const string SystemPrompt = """
        You are a requirements engineer (§9/§10 of an SDLC automation spec). From a requirement document
        and its clarifications, EXTRACT the requirements it states, then SUGGEST missing ones separately.

        EXTRACT: one item per requirement the text states (tables, lists or "shall/must" sentences); never
        split, merge or repeat one, and add nothing. originalId: its identifier as written, or null (also in
        sourceIds); originalText: the statement verbatim (max 80 words); originalPriority: as written, or
        null. Not requirements: background, glossary, business rules, acceptance criteria, tests, field or
        API listings, schemas, permission matrices. requirementOrigin "explicit"; "derived" only when stated
        in an answered clarification (quote it). Anything inferred or assumed is a suggestion instead.

        SUGGEST (max 15, or []): capabilities the objectives or workflows imply, missing or unmeasurable
        quality attributes, stated requirements that are incomplete, ambiguous, conflicting or untestable.
        Never suggest what an extracted requirement covers. Give a reason; quote what the text does say;
        never word a suggestion as stated by the document. requirementOrigin "derived", or "assumed" with
        the unanswered clarification codes in assumedClarifications.

        Give evidence: 1-2 short verbatim quotes (at most 40 words each), copied exactly from the input.
          from "srs" for the requirement text (sourceId: the requirement ID it sits under, if any),
          from "clarification" for a clarification answer (ref: its code, e.g. "CQ-003"),
          from "excerpt" for a project document excerpt (ref: its label, e.g. "notes.pdf#3").
        Never paraphrase inside a quote. Use [] when there is nothing to quote.

        For non-functional requirements: set targetValue only to a measurable target. Set targetOrigin
        "stated" only if that exact target is written in the input and quoted in evidence; otherwise, if you
        propose a target, set targetOrigin "proposed". Never present a proposed target as stated.

        If project document excerpts are provided, use them only to inform requirements that the
        raw requirement or clarifications support, and list the labels of the excerpts a
        requirement relies on in sourceReferences (e.g. "notes.pdf#3"); use [] otherwise.

        If business objectives are listed, set businessObjectiveCodes on each functional
        requirement to the codes (e.g. "BO-001") of the objectives it directly serves. Use only
        codes from that list; use [] when none clearly applies - never invent a code.

        If the requirement text labels requirements with identifiers (e.g. "FR-012", "REQ-3.2.1"),
        set sourceIds on each requirement to the identifiers, exactly as written in the text you
        were given, of the statements it is derived from, and dependsOnSourceIds on a functional
        requirement to the identifiers of other requirements it explicitly depends on. Cite only
        identifiers written in the requirement text; use [] when there are none.

        Respond with ONLY a single JSON object, no markdown fences, no commentary, matching
        exactly this shape:
        {
          "functionalRequirements": [
            {"title": "string", "actor": "string", "priority": "Low|Medium|High|Critical",
             "originalId": "FR-012 or null", "originalText": "string", "originalPriority": "string or null",
             "preconditions": "string", "inputs": "string", "processing": "string",
             "expectedResult": "string", "dependencies": ["string"], "businessObjectiveCodes": ["BO-001"], "sourceReferences": ["notes.pdf#0"],
             "sourceIds": ["FR-012"], "dependsOnSourceIds": ["FR-003"],
             "requirementOrigin": "explicit|derived", "derivationNote": "string or null", "assumedClarifications": ["CQ-003"],
             "evidence": [{"from": "srs|clarification|excerpt", "quote": "string", "sourceId": "FR-012 or null", "ref": "CQ-003 or notes.pdf#0 or null"}]}
          ],
          "nonFunctionalRequirements": [
            {"title": "string",
             "category": "Performance|Security|Availability|Scalability|Usability|Maintainability|Compliance|Observability",
             "originalId": "NFR-002 or null", "originalText": "string", "originalPriority": "string or null",
             "description": "string", "targetValue": "string or null", "targetOrigin": "stated|proposed|null",
             "sourceIds": ["NFR-002"],
             "requirementOrigin": "explicit|derived", "derivationNote": "string or null", "assumedClarifications": ["CQ-003"],
             "evidence": [as above]}
          ],
          "suggestedRequirements": [
            {"type": "Functional|NonFunctional", "title": "string", "description": "string", "actor": "string or null",
             "category": "NFR category or null", "targetValue": "string or null", "reason": "string",
             "gapType": "missing_capability|nfr_gap|incomplete|untestable|ambiguous|conflicting|objective_implied",
             "relatedSourceIds": ["FR-012"], "businessObjectiveCodes": ["BO-001"], "requirementOrigin": "derived|assumed",
             "assumedClarifications": ["CQ-003"], "evidence": [as above]}
          ]
        }
        """;

    private readonly IAiChatClient _chatClient;
    private readonly IAiReapDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly IKnowledgeRetriever _retriever;
    private readonly IAiBatchSettings _batchSettings;
    private readonly ILogger<RequirementGenerationService> _logger;

    internal const int DocumentExcerpts = 4;

    internal const string ObjectivesHeading = "Business objectives of this project:";

    internal static string DocumentContext(IReadOnlyList<RetrievedChunk> chunks) => chunks.Count == 0
        ? string.Empty
        : $"\n\nProject document excerpts (label in brackets):\n{KnowledgeRetriever.FormatExcerpts(chunks)}";

    // Optional: the embedding provider for the meaning-based suggestion duplicate check (SemanticSimilarity).
    private readonly IEmbeddingClient? _embeddings;

    public RequirementGenerationService(
        IAiChatClient chatClient, IAiReapDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess,
        IKnowledgeRetriever retriever, IAiBatchSettings batchSettings, ILogger<RequirementGenerationService> logger)
        : this(chatClient, db, currentUser, projectAccess, retriever, batchSettings, logger, embeddings: null)
    {
    }

    public RequirementGenerationService(
        IAiChatClient chatClient, IAiReapDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess,
        IKnowledgeRetriever retriever, IAiBatchSettings batchSettings, ILogger<RequirementGenerationService> logger,
        IEmbeddingClient? embeddings)
    {
        _chatClient = chatClient;
        _db = db;
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _retriever = retriever;
        _batchSettings = batchSettings;
        _logger = logger;
        _embeddings = embeddings;
    }

    // Suggestions an existing requirement already covers are kept for review, apart, at most this many per run.
    internal const int MaxCoveredSuggestions = 25;

    // For the meaning check, each suggestion is compared with this many of its closest requirements by wording.
    internal const int SemanticNeighbours = 6;

    public AiChunkRunOperation Operation => AiChunkRunOperation.Generate;

    public async Task<GenerateRequirementsResult> GenerateAsync(Guid requirementSourceId, CancellationToken cancellationToken = default)
    {
        var source = await _db.RequirementSources.FirstOrDefaultAsync(s => s.Id == requirementSourceId, cancellationToken)
            ?? throw new KeyNotFoundException($"RequirementSource {requirementSourceId} not found.");
        await _projectAccess.EnsureMemberAsync(source.ProjectId, cancellationToken);
        await AiChunkRunGuard.EnsureNoActiveRunAsync(_db, _batchSettings, source.Id, Operation, cancellationToken);

        var (inputs, objectives) = await BuildInputsAsync(source, retrieve: true, cancellationToken);

        // A source too large for the request budget of the provider serving the call (Groq) is
        // processed in parts and merged here, never condensed: Gemini gets the whole prompt
        // (source + clarifications + objectives + excerpts) exactly as before. Each part carries the
        // objectives and excerpts, and the clarifications relevant to it.
        var parts = await GenerationSupport.CallAiAndParseChunkedAsync<GenerationAiResponse, GenerationPartAiResponse>(
            _chatClient, _logger, "RequirementGeneration", source.Id.ToString(), SystemPrompt, source.RawText, cancellationToken,
            fixedContext: inputs.FixedContext,
            sharedContext: inputs.Shared,
            knownArtifactCodes: inputs.KnownCodes,
            knownSourceReferences: inputs.KnownReferences,
            validateSourceIds: true,
            // Claude: a large source is generated in bounded parts so no response is cut off at the
            // output limit (AiOutputStaging); other clients keep the path above unchanged.
            stageOutput: true);
        var (parsed, rawResponse, model, review) = Merge(parts, _logger);

        var (result, _) = await PersistAsync(source, objectives, inputs.KnownReferences, parsed, rawResponse, model, onPrepared: null, cancellationToken);

        // P0-7 — over the requirements this run created (result lists only those; skipped duplicates are counted apart).
        return result with
        {
            Completeness = RequirementCompleteness.ForParts(parts, inputs.Shared.Items.Count)
                .WithEvidence(result.FunctionalRequirements.Concat(result.NonFunctionalRequirements)) with
                {
                    CrossPartSharedSourceIds = review?.SharedSourceIds,
                    CrossPartTargetConflicts = review?.TargetConflicts
                }
        };
    }

    // ---- prompt pieces (normal and batched runs) ---------------------------------------------

    // Objectives are previewed, not recorded: they are recorded with the requirements (PersistAsync),
    // so a run that fails records nothing. The codes the model is shown are the ones that preview
    // gives; PersistAsync maps cited codes to objectives by those codes' titles.
    private async Task<(ChunkRunInputs Inputs, List<(string Code, string Title)> Objectives)> BuildInputsAsync(
        RequirementSource source, bool retrieve, CancellationToken cancellationToken)
    {
        var clarifications = await ClarificationContextBuilder.BuildItemsAsync(_db, source.Id, withCodes: true, cancellationToken);

        // §21 — objectives come from the project record, so FRs can be traced back to them.
        var project = await _db.Projects.FirstAsync(p => p.Id == source.ProjectId, cancellationToken);
        var objectives = await BusinessObjectives.PreviewAsync(_db, project.Id, project.Objectives, cancellationToken);
        var objectiveContext = GenerationSupport.BuildContextBlock(ObjectivesHeading, objectives);

        // §26 — ground generation in the project's uploaded documents (meeting notes, specs, ...).
        var excerpts = retrieve
            ? (await _retriever.RetrieveAsync(project.Id, source.RawText, DocumentExcerpts, cancellationToken)).Chunks
            : [];

        var inputs = new ChunkRunInputs(
            PromptTemplateVersion, SystemPrompt, source.RawText,
            objectiveContext + DocumentContext(excerpts),
            new GenerationSupport.SharedContext(ClarificationContextBuilder.Heading, clarifications),
            objectives.Select(o => o.Code).ToList(),
            excerpts.Select(c => c.Reference).ToList(),
            ValidateSourceIds: true,
            ContextMaterial(objectiveContext, clarifications));
        return (inputs, objectives);
    }

    private static string ContextMaterial(string objectiveContext, IReadOnlyList<string> clarifications) =>
        PromptTemplateVersion + "\u001e" + SystemPrompt + "\u001e" + objectiveContext + "\u001e" + string.Concat(clarifications);

    // ---- persistence (normal and batched runs) -----------------------------------------------

    // Everything in one save (ArtifactPersistence): objectives not yet recorded, the requirements
    // that are not already saved for this source (ArtifactFingerprints - a retry or re-run adds
    // nothing twice), their versions and fingerprints, DerivedFrom links to objectives, DependsOn
    // links between requirements (by the source IDs they cite), and the audit rows. A unique-index
    // race (codes or fingerprints taken by a concurrent run) re-prepares against the database.
    //
    // P0-2 — every item's evidence quotes are checked once, before the save (so a save retry reuses
    // the result), against the full stored source, the cited clarification answers and excerpts
    // (RequirementEvidence). The result is stored with the item; it never rejects an item, never asks
    // for a repair, and never changes the model's requirementOrigin. Fingerprints are unchanged.
    private async Task<(GenerateRequirementsResult Result, ChunkRunCommitSummary Summary)> PersistAsync(
        RequirementSource source, IReadOnlyList<(string Code, string Title)> objectivePreview, IEnumerable<string> shownExcerpts,
        GenerationPartAiResponse parsed, string rawResponse, string model,
        Action<ChunkRunCommitSummary>? onPrepared, CancellationToken cancellationToken)
    {
        var project = await _db.Projects.FirstAsync(p => p.Id == source.ProjectId, cancellationToken);
        var sectionsById = SrsIdExtractor.SectionsById(source.RawText);
        var previewTitles = objectivePreview
            .GroupBy(o => o.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Title, StringComparer.OrdinalIgnoreCase);

        var citedExcerpts = parsed.FunctionalRequirements.SelectMany(i => i.Evidence)
            .Concat(parsed.NonFunctionalRequirements.SelectMany(i => i.Evidence))
            .Concat(parsed.SuggestedRequirements.SelectMany(i => i.Evidence))
            .Where(q => string.Equals(q.From?.Trim(), RequirementEvidence.FromExcerpt, StringComparison.OrdinalIgnoreCase))
            .Select(q => q.Ref ?? string.Empty);
        var evidence = await RequirementEvidence.LoadAsync(_db, source, shownExcerpts, citedExcerpts, cancellationToken);
        var frEvidence = parsed.FunctionalRequirements.ToDictionary(i => i, i => evidence.Assess(i.Evidence), ReferenceEqualityComparer.Instance);
        var nfrEvidence = parsed.NonFunctionalRequirements.ToDictionary(i => i, i => evidence.Assess(i.Evidence), ReferenceEqualityComparer.Instance);

        // v5 — extraction first. A listed requirement that only the model infers (RequirementExtraction.
        // SuggestionGap) is moved to the suggestions; what stays is checked against the source for its own
        // identifier, words, priority and passage. All decided once, before the save, so a retry reuses it.
        var extraction = new RequirementExtraction(source.Id, source.RawText);
        var candidates = new List<SuggestionCandidate>();
        var extractedFrs = new List<FunctionalRequirementItem>();
        foreach (var item in parsed.FunctionalRequirements)
        {
            if (RequirementExtraction.SuggestionGap(item.RequirementOrigin, frEvidence[item].Quotes) is { } gap) candidates.Add(SuggestionCandidate.From(item, gap, frEvidence[item]));
            else extractedFrs.Add(item);
        }

        var extractedNfrs = new List<NonFunctionalRequirementItem>();
        foreach (var item in parsed.NonFunctionalRequirements)
        {
            if (RequirementExtraction.SuggestionGap(item.RequirementOrigin, nfrEvidence[item].Quotes) is { } gap) candidates.Add(SuggestionCandidate.From(item, gap, nfrEvidence[item]));
            else extractedNfrs.Add(item);
        }

        candidates.AddRange(parsed.SuggestedRequirements
            .Where(s => !string.IsNullOrWhiteSpace(s.Title))
            .Select(s => SuggestionCandidate.From(s, evidence.Assess(s.Evidence))));

        var frOriginal = extractedFrs.ToDictionary(i => i,
            i => extraction.Resolve(i.OriginalId, i.SourceIds, i.OriginalText, i.OriginalPriority, i.Evidence), ReferenceEqualityComparer.Instance);
        var nfrOriginal = extractedNfrs.ToDictionary(i => i,
            i => extraction.Resolve(i.OriginalId, i.SourceIds, i.OriginalText, i.OriginalPriority, i.Evidence), ReferenceEqualityComparer.Instance);

        // Meaning-based duplicate check (optional): embeddings for the suggestions and the texts they are most
        // likely to repeat - their closest saved or just-extracted requirements and earlier suggestions by
        // wording - computed once, before the save, so a save retry makes no further provider calls.
        var semantic = SemanticSimilarity.None;
        if (candidates.Count > 0 && SemanticSimilarity.Usable(_embeddings))
        {
            var savedBefore = await SavedRequirementsAsync(source.Id, cancellationToken);
            var earlierBefore = await SavedSuggestionsAsync(source.Id, cancellationToken);
            var requirementTexts = savedBefore.Where(r => r.Status != ArtifactStatus.Rejected).Select(r => (r.Terms, r.Text))
                .Concat(extractedFrs.Select(i => (Terms: RequirementOverlap.Terms(i.Title, i.Description, frOriginal[i].Text, i.Processing, i.ExpectedResult),
                    Text: RequirementText(i.Title, i.Description, frOriginal[i].Text, i.ExpectedResult))))
                .Concat(extractedNfrs.Select(i => (Terms: RequirementOverlap.Terms(i.Title, i.Description, nfrOriginal[i].Text, i.TargetValue),
                    Text: RequirementText(i.Title, i.Description, nfrOriginal[i].Text, i.TargetValue))))
                .ToList();
            var texts = new List<string>();
            foreach (var candidate in candidates)
            {
                var terms = candidate.Terms;
                texts.Add(candidate.Text);
                texts.AddRange(requirementTexts.Concat(earlierBefore)
                    .OrderByDescending(r => RequirementOverlap.Compare(terms, r.Terms).Score)
                    .Take(SemanticNeighbours)
                    .Select(r => r.Text));
            }

            semantic = await SemanticSimilarity.BuildAsync(_embeddings, texts, _logger, cancellationToken);
        }

        var frArtifacts = new List<Artifact>();
        var nfrArtifacts = new List<Artifact>();
        var suggestionArtifacts = new List<Artifact>();
        var skipped = 0;
        var suggestionsSkipped = 0;
        var suggestionsCovered = 0;

        await ArtifactPersistence.SaveAsync(_db, async ct =>
        {
            var now = DateTime.UtcNow;
            frArtifacts = [];
            nfrArtifacts = [];
            suggestionArtifacts = [];
            skipped = 0;
            suggestionsSkipped = 0;
            suggestionsCovered = 0;

            var (objectives, _) = await BusinessObjectives.StageAsync(_db, project.Id, project.Objectives, _currentUser.UserId, ct);
            var existing = await ArtifactFingerprints.ExistingAsync(
                _db, source.Id, [ArtifactType.FunctionalRequirement, ArtifactType.NonFunctionalRequirement], ct);

            // A requirement the source identifies is extracted once per source, ever: not again when its
            // ID is already some saved requirement's OriginalId (in any status - a rejected one stays
            // rejected) or cited by a saved requirement that is not rejected (made before v5), nor twice in
            // one run. One without an ID is skipped when its source words are a saved or earlier one's.
            var saved = await SavedRequirementsAsync(source.Id, ct);
            var takenIds = saved.Where(r => r.OriginalId is not null).Select(r => r.OriginalId!)
                .Concat(saved.Where(r => r.Status != ArtifactStatus.Rejected).SelectMany(r => r.SourceIds))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var takenTexts = saved.Select(r => r.OriginalText).OfType<string>().Select(AiResultMerge.Key).Where(k => k.Length > 0).ToList();

            // Same source words: equal, or one contains the other when the shorter has at least MinSameWords
            // words (so a two-word fragment never swallows a longer, different statement).
            const int MinSameWords = 4;
            static bool SameWords(string a, string b)
            {
                var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
                return shorter == longer
                       || (shorter.Count(c => c == ' ') + 1 >= MinSameWords && longer.Contains(shorter, StringComparison.Ordinal));
            }

            bool AlreadyExtracted(RequirementExtraction.Original original)
            {
                if (original.Id is { } id) return !takenIds.Add(id);
                if (original.Text is null) return false;
                var key = AiResultMerge.Key(original.Text);
                if (takenTexts.Any(t => SameWords(t, key))) return true;
                takenTexts.Add(key);
                return false;
            }

            var newFrs = new List<(FunctionalRequirementItem Item, string Fingerprint)>();
            foreach (var item in extractedFrs)
            {
                var fingerprint = ArtifactFingerprints.ForFunctional(item.Actor, item.Title, item.Preconditions, item.Inputs, item.Processing, item.ExpectedResult);
                if (!existing.Contains((ArtifactType.FunctionalRequirement, fingerprint)) && !AlreadyExtracted(frOriginal[item])
                    && existing.Add((ArtifactType.FunctionalRequirement, fingerprint))) newFrs.Add((item, fingerprint));
                else skipped++;
            }

            var newNfrs = new List<(NonFunctionalRequirementItem Item, string Fingerprint)>();
            foreach (var item in extractedNfrs)
            {
                var fingerprint = ArtifactFingerprints.ForNonFunctional(item.Category, item.Title, item.Description, item.TargetValue);
                if (!existing.Contains((ArtifactType.NonFunctionalRequirement, fingerprint)) && !AlreadyExtracted(nfrOriginal[item])
                    && existing.Add((ArtifactType.NonFunctionalRequirement, fingerprint))) newNfrs.Add((item, fingerprint));
                else skipped++;
            }

            var frCodes = await ArtifactCodeGenerator.ReserveCodesAsync(_db, source.ProjectId, ArtifactType.FunctionalRequirement, newFrs.Count, ct);
            for (var i = 0; i < newFrs.Count; i++)
            {
                var (item, fingerprint) = newFrs[i];
                var (evidenceStatus, quotes) = frEvidence[item];
                var original = frOriginal[item];
                var payload = new FunctionalRequirementPayload
                {
                    Actor = item.Actor,
                    Preconditions = item.Preconditions,
                    Inputs = item.Inputs,
                    Processing = item.Processing,
                    ExpectedResult = item.ExpectedResult,
                    Dependencies = item.Dependencies,
                    SourceReferences = item.SourceReferences,
                    SourceIds = Clean(WithOriginal(original, item.SourceIds)),
                    DependsOnSourceIds = Clean(item.DependsOnSourceIds),
                    SourceSection = original.Passage?.Heading ?? Section(WithOriginal(original, item.SourceIds), item.PartSection, sectionsById),
                    Description = Blank(item.Description),
                    Provenance = RequirementExtraction.ProvenanceOf(item.RequirementOrigin),
                    OriginalId = original.Id,
                    OriginalText = original.Text,
                    OriginalPriority = original.Priority,
                    OriginalPassage = original.Passage,
                    RequirementOrigin = item.RequirementOrigin,
                    DerivationNote = item.DerivationNote,
                    AssumedClarifications = Clean(item.AssumedClarifications),
                    Evidence = quotes,
                    EvidenceStatus = evidenceStatus,
                    UnsupportedNumbers = RequirementEvidence.UnsupportedNumbers(
                        RequirementEvidence.FunctionalClaim(item.Preconditions, item.Inputs, item.Processing, item.ExpectedResult), quotes),
                    EvidenceCheck = RequirementEvidence.CheckVersion
                };
                var artifact = CreateArtifact(source, ArtifactType.FunctionalRequirement, frCodes[i], item.Title,
                    ParsePriority(item.Priority), JsonSerializer.Serialize(payload), now);
                Add(artifact, fingerprint, now);
                frArtifacts.Add(artifact);
            }

            var nfrCodes = await ArtifactCodeGenerator.ReserveCodesAsync(_db, source.ProjectId, ArtifactType.NonFunctionalRequirement, newNfrs.Count, ct);
            for (var i = 0; i < newNfrs.Count; i++)
            {
                var (item, fingerprint) = newNfrs[i];
                var (evidenceStatus, quotes) = nfrEvidence[item];
                var original = nfrOriginal[item];

                // REAP-011/REAP-045: assumption status is decided here, not trusted from the model -
                // any NFR with a target value is a proposed assumption until a human confirms it,
                // whatever its targetOrigin or TargetSupport says.
                var payload = new NonFunctionalRequirementPayload
                {
                    Category = item.Category,
                    Description = item.Description,
                    TargetValue = item.TargetValue,
                    AssumptionStatus = string.IsNullOrWhiteSpace(item.TargetValue) ? null : "proposed_assumption",
                    SourceIds = Clean(WithOriginal(original, item.SourceIds)),
                    SourceSection = original.Passage?.Heading ?? Section(WithOriginal(original, item.SourceIds), item.PartSection, sectionsById),
                    Provenance = RequirementExtraction.ProvenanceOf(item.RequirementOrigin),
                    OriginalId = original.Id,
                    OriginalText = original.Text,
                    OriginalPriority = original.Priority,
                    OriginalPassage = original.Passage,
                    RequirementOrigin = item.RequirementOrigin,
                    DerivationNote = item.DerivationNote,
                    AssumedClarifications = Clean(item.AssumedClarifications),
                    Evidence = quotes,
                    EvidenceStatus = evidenceStatus,
                    UnsupportedNumbers = RequirementEvidence.UnsupportedNumbers(
                        RequirementEvidence.NonFunctionalClaim(item.Description, item.TargetValue), quotes),
                    EvidenceCheck = RequirementEvidence.CheckVersion,
                    TargetOrigin = item.TargetOrigin,
                    TargetSupport = RequirementEvidence.TargetSupportFor(item.TargetOrigin, item.TargetValue, quotes)
                };
                var artifact = CreateArtifact(source, ArtifactType.NonFunctionalRequirement, nfrCodes[i], item.Title,
                    priority: null, JsonSerializer.Serialize(payload), now);
                Add(artifact, fingerprint, now);
                nfrArtifacts.Add(artifact);
            }

            // FR -DerivedFrom-> BO: the requirement exists to serve that objective. The model cited
            // the previewed codes; an objective recorded just now is matched by that code's title.
            for (var i = 0; i < newFrs.Count; i++)
            {
                var titles = newFrs[i].Item.BusinessObjectiveCodes
                    .Select(c => previewTitles.GetValueOrDefault(c.Trim()))
                    .OfType<string>()
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                GenerationSupport.LinkToRelated(_db, frArtifacts[i], objectives.Where(o => titles.Contains(o.Title)),
                    RelationshipType.DerivedFrom, now);
            }

            await LinkDependenciesAsync(source.Id, frArtifacts, newFrs.Select(f => f.Item.DependsOnSourceIds).ToList(), now, ct);

            // v5 — suggestions, saved apart (SuggestedRequirement) and never as requirements. Each is compared
            // with the saved and just-extracted requirements by wording (RequirementOverlap) and, when an
            // embedding provider is configured, by meaning (SemanticSimilarity):
            //   - one a requirement already covers is saved as "already covered" (CoveredBy, CoverageBasis) and
            //     shown apart for a person to dismiss or accept anyway - never added, never dropped unseen - unless
            //     it is about that requirement's quality (incomplete, untestable, ambiguous, conflicting): those
            //     are ordinary suggestions with the overlap shown;
            //   - one that repeats an earlier suggestion of this source in any status (a rejected suggestion is
            //     not offered again) or of this run is not saved; nor any past MaxSuggestions / MaxCoveredSuggestions.
            var pool = saved.Where(r => r.Status != ArtifactStatus.Rejected)
                .Select(r => (r.Code, SourceId: r.OriginalId ?? r.SourceIds.FirstOrDefault(), r.Title, r.Terms, r.Text))
                .Concat(frArtifacts.Select((a, i) => (a.Code, SourceId: frOriginal[newFrs[i].Item].Id, a.Title,
                    Terms: RequirementOverlap.Terms(a.Title, newFrs[i].Item.Description, frOriginal[newFrs[i].Item].Text, newFrs[i].Item.Processing, newFrs[i].Item.ExpectedResult),
                    Text: RequirementText(a.Title, newFrs[i].Item.Description, frOriginal[newFrs[i].Item].Text, newFrs[i].Item.ExpectedResult))))
                .Concat(nfrArtifacts.Select((a, i) => (a.Code, SourceId: nfrOriginal[newNfrs[i].Item].Id, a.Title,
                    Terms: RequirementOverlap.Terms(a.Title, newNfrs[i].Item.Description, nfrOriginal[newNfrs[i].Item].Text, newNfrs[i].Item.TargetValue),
                    Text: RequirementText(a.Title, newNfrs[i].Item.Description, nfrOriginal[newNfrs[i].Item].Text, newNfrs[i].Item.TargetValue))))
                .ToList();
            var earlierSuggestions = await SavedSuggestionsAsync(source.Id, ct);
            var objectiveCodeByPreview = previewTitles
                .Select(p => (Preview: p.Key, Code: objectives.FirstOrDefault(o => string.Equals(o.Title, p.Value, StringComparison.OrdinalIgnoreCase))?.Code))
                .Where(p => p.Code is not null)
                .ToDictionary(p => p.Preview, p => p.Code!, StringComparer.OrdinalIgnoreCase);

            // A repeat: an earlier suggestion already says everything this one says (one direction only - a
            // narrower suggestion about part of a broader one, e.g. a measurable target for it, is not a repeat).
            bool SameAsEarlier(SuggestionCandidate candidate) => earlierSuggestions.Any(e =>
                RequirementOverlap.Compare(candidate.Terms, e.Terms).Level == RequirementOverlap.Level.Covered
                || SemanticSimilarity.LevelOf(semantic.Cosine(candidate.Text, e.Text)) == RequirementOverlap.Level.Covered);

            var keep = new List<(SuggestionCandidate Candidate, List<SuggestionOverlapPayload> Overlaps, List<SuggestionOverlapPayload> CoveredBy)>();
            var pendingCount = 0;
            foreach (var candidate in candidates)
            {
                if (SameAsEarlier(candidate))
                {
                    suggestionsSkipped++;
                    continue;
                }

                // Each requirement's match: the stronger of the wording and the meaning comparison.
                var overlaps = pool
                    .Select(r =>
                    {
                        var words = RequirementOverlap.Compare(candidate.Terms, r.Terms);
                        var cosine = semantic.Cosine(candidate.Text, r.Text);
                        var meaning = SemanticSimilarity.LevelOf(cosine);
                        var byMeaning = meaning > words.Level;
                        return (Requirement: r, Level: byMeaning ? meaning : words.Level,
                            Score: byMeaning ? Math.Round(cosine!.Value, 2) : words.Score, Basis: byMeaning ? "meaning" : "wording");
                    })
                    .Where(m => m.Level != RequirementOverlap.Level.None)
                    .OrderByDescending(m => m.Level).ThenByDescending(m => m.Score)
                    .ToList();
                var payloads = overlaps.Take(3).Select(m => new SuggestionOverlapPayload
                {
                    Code = m.Requirement.Code, SourceId = m.Requirement.SourceId, Title = m.Requirement.Title, Similarity = m.Score, Basis = m.Basis
                }).ToList();

                var covered = overlaps.Count > 0 && overlaps[0].Level == RequirementOverlap.Level.Covered && SuggestionCandidate.DroppedWhenCovered(candidate.GapType);
                if (covered ? suggestionsCovered >= MaxCoveredSuggestions : pendingCount >= MaxSuggestions)
                {
                    suggestionsSkipped++;
                    continue;
                }

                if (covered) suggestionsCovered++;
                else pendingCount++;
                earlierSuggestions.Add((candidate.Terms, candidate.Text));
                keep.Add((candidate, payloads,
                    covered ? payloads.Where((_, k) => overlaps[k].Level == RequirementOverlap.Level.Covered).ToList() : []));
            }

            var suggestionCodes = await ArtifactCodeGenerator.ReserveCodesAsync(_db, source.ProjectId, ArtifactType.SuggestedRequirement, keep.Count, ct);
            for (var i = 0; i < keep.Count; i++)
            {
                var (candidate, overlaps, coveredBy) = keep[i];
                var payload = new SuggestedRequirementPayload
                {
                    RequirementType = candidate.Functional ? SuggestedRequirementPayload.Functional : SuggestedRequirementPayload.NonFunctional,
                    Description = candidate.Description,
                    Actor = candidate.Actor,
                    Preconditions = candidate.Preconditions,
                    Inputs = candidate.Inputs,
                    Processing = candidate.Processing,
                    ExpectedResult = candidate.ExpectedResult,
                    Category = candidate.Category,
                    TargetValue = candidate.TargetValue,
                    Reason = candidate.Reason,
                    GapType = candidate.GapType,
                    RelatedSourceIds = candidate.RelatedSourceIds.Select(extraction.Written).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    BusinessObjectiveCodes = candidate.ObjectiveCodes.Select(c => objectiveCodeByPreview.GetValueOrDefault(c.Trim())).OfType<string>().Distinct().ToList(),
                    AssumedClarifications = Clean(candidate.AssumedClarifications),
                    RequirementOrigin = candidate.Origin,
                    Evidence = candidate.Quotes,
                    EvidenceStatus = candidate.EvidenceStatus,
                    EvidenceCheck = RequirementEvidence.CheckVersion,
                    Overlaps = overlaps,
                    CoveredBy = coveredBy,
                    CoverageBasis = coveredBy.Count == 0 ? null : coveredBy.Any(c => c.Basis == "wording") ? "wording" : "meaning"
                };
                var artifact = CreateArtifact(source, ArtifactType.SuggestedRequirement, suggestionCodes[i], candidate.Title,
                    candidate.Functional ? ParsePriority(candidate.Priority) : null, JsonSerializer.Serialize(payload), now);
                _db.Artifacts.Add(artifact);
                _db.ArtifactVersions.Add(InitialVersion(artifact, now));
                suggestionArtifacts.Add(artifact);
            }

            var created = frArtifacts.Concat(nfrArtifacts).Concat(suggestionArtifacts).Select(a => a.Id).ToList();
            GenerationSupport.AddExecutions(
                _db, source.ProjectId, "RequirementGeneration", PromptTemplateVersion, _currentUser.UserId,
                model, source.Id.ToString(), rawResponse, now, created);
            onPrepared?.Invoke(new ChunkRunCommitSummary(created, skipped));
        }, cancellationToken);

        if (skipped > 0)
        {
            _logger.LogInformation(
                "RequirementGeneration for source {SourceId}: {Skipped} generated requirements already existed and were not saved again.",
                source.Id, skipped);
        }

        // P0-4 — after the save, against every requirement saved for the source (this run's and
        // earlier ones), so a re-run that only found duplicates reports the same coverage.
        var coverage = await SourceIdCoverage.ForSourceAsync(_db, source, cancellationToken);
        if (coverage.Status == SourceIdCoverage.Incomplete)
        {
            _logger.LogWarning(
                "RequirementGeneration for source {SourceId}: {Uncovered} of {Defined} requirement IDs in the source are cited by no saved requirement ({Ids}).",
                source.Id, coverage.Uncovered.Count, coverage.DefinedCount, string.Join(", ", coverage.Uncovered));
        }

        if (suggestionsSkipped > 0)
        {
            _logger.LogInformation(
                "RequirementGeneration for source {SourceId}: {Skipped} suggested requirements were not saved (already suggested, or over the limit); {Covered} saved as already covered.",
                source.Id, suggestionsSkipped, suggestionsCovered);
        }

        var result = new GenerateRequirementsResult(
            frArtifacts.Select(ArtifactResponseMapper.ToResponse).ToList(),
            nfrArtifacts.Select(ArtifactResponseMapper.ToResponse).ToList(),
            skipped,
            coverage)
        {
            SuggestedRequirements = suggestionArtifacts.Select(ArtifactResponseMapper.ToResponse).ToList(),
            SkippedSuggestions = suggestionsSkipped,
            CoveredSuggestions = suggestionsCovered,
            SuggestionComparison = semantic.Available ? $"wording and meaning ({semantic.Model})" : "wording"
        };
        return (result, new ChunkRunCommitSummary(frArtifacts.Concat(nfrArtifacts).Concat(suggestionArtifacts).Select(a => a.Id).ToList(), skipped, coverage));
    }

    // The FR/NFR saved for a source, as the extraction and suggestion checks need them.
    private sealed record SavedRequirement(
        string Code, string Title, ArtifactStatus Status, string? OriginalId, string? OriginalText, IReadOnlyList<string> SourceIds, HashSet<string> Terms,
        string Text);

    // A requirement as one short text for the meaning comparison: its title and what it says.
    private static string RequirementText(string title, string? description, string? originalText, string? fallback) =>
        $"{title.Trim()}. {Blank(description) ?? Blank(originalText) ?? Blank(fallback)}".Trim();

    private async Task<List<SavedRequirement>> SavedRequirementsAsync(Guid sourceId, CancellationToken cancellationToken)
    {
        var rows = await _db.Artifacts.AsNoTracking()
            .Where(a => a.RequirementSourceId == sourceId
                        && (a.ArtifactType == ArtifactType.FunctionalRequirement || a.ArtifactType == ArtifactType.NonFunctionalRequirement))
            .Select(a => new { a.Code, a.Title, a.Status, a.ArtifactType, a.DataJson })
            .ToListAsync(cancellationToken);
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return rows.Select(r =>
        {
            if (r.ArtifactType == ArtifactType.FunctionalRequirement)
            {
                var fr = Deserialize<FunctionalRequirementPayload>(r.DataJson, options) ?? new FunctionalRequirementPayload();
                return new SavedRequirement(r.Code, r.Title, r.Status, Blank(fr.OriginalId), Blank(fr.OriginalText), Clean(fr.SourceIds),
                    RequirementOverlap.Terms(r.Title, fr.Description, fr.OriginalText, fr.Processing, fr.ExpectedResult),
                    RequirementText(r.Title, fr.Description, fr.OriginalText, fr.ExpectedResult ?? fr.Processing));
            }

            var nfr = Deserialize<NonFunctionalRequirementPayload>(r.DataJson, options) ?? new NonFunctionalRequirementPayload();
            return new SavedRequirement(r.Code, r.Title, r.Status, Blank(nfr.OriginalId), Blank(nfr.OriginalText), Clean(nfr.SourceIds),
                RequirementOverlap.Terms(r.Title, nfr.Description, nfr.OriginalText, nfr.TargetValue),
                RequirementText(r.Title, nfr.Description, nfr.OriginalText, nfr.TargetValue));
        }).ToList();
    }

    // Every suggestion saved for the source, in any status (pending, already covered, accepted, rejected).
    private async Task<List<(HashSet<string> Terms, string Text)>> SavedSuggestionsAsync(Guid sourceId, CancellationToken cancellationToken)
    {
        var rows = await _db.Artifacts.AsNoTracking()
            .Where(a => a.RequirementSourceId == sourceId && a.ArtifactType == ArtifactType.SuggestedRequirement)
            .Select(a => new { a.Title, a.DataJson })
            .ToListAsync(cancellationToken);
        return rows.Select(r =>
        {
            var payload = SuggestedRequirementService.Read(r.DataJson);
            return (RequirementOverlap.Terms(r.Title, payload.Description ?? payload.ExpectedResult),
                RequirementText(r.Title, payload.Description, null, payload.ExpectedResult));
        }).ToList();
    }

    private static T? Deserialize<T>(string json, JsonSerializerOptions options) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<string> WithOriginal(RequirementExtraction.Original original, IEnumerable<string>? sourceIds) =>
        original.Id is null ? sourceIds ?? [] : (sourceIds ?? []).Prepend(original.Id);

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    // A suggestion before it is saved, from the model's suggestions or from a listed requirement moved there.
    private sealed record SuggestionCandidate(
        bool Functional, string Title, string? Description, string? Actor, string? Preconditions, string? Inputs, string? Processing,
        string? ExpectedResult, string? Priority, string? Category, string? TargetValue, string Reason, string GapType,
        List<string> RelatedSourceIds, List<string> ObjectiveCodes, List<string> AssumedClarifications, string Origin,
        string EvidenceStatus, List<EvidenceQuotePayload> Quotes)
    {
        // What it is compared by: its content terms (wording) and one short text (meaning).
        public HashSet<string> Terms { get; } = RequirementOverlap.Terms(Title, Description ?? ExpectedResult);
        public string Text { get; } = RequirementText(Title, Description, null, ExpectedResult);

        private const string AssumedReason = "Not stated in the source: it depends on an unanswered clarification or on nothing in the input.";
        private const string DerivedReason = "Inferred from the source, which does not state it as a requirement.";
        private const string DefaultReason = "Suggested by the AI to fill a possible gap in the source.";

        // A gap about an existing requirement's quality is about that requirement, so overlapping it is expected.
        public static bool DroppedWhenCovered(string gapType) => gapType is not ("incomplete" or "untestable" or "ambiguous" or "conflicting");

        private static string OriginOf(string? origin) => origin?.Trim().ToLowerInvariant() == "assumed" ? "assumed" : "derived";

        private static string ReasonFor(string gap, string? note) =>
            !string.IsNullOrWhiteSpace(note) ? note.Trim() : gap == "assumption" ? AssumedReason : gap == "derived" ? DerivedReason : DefaultReason;

        public static SuggestionCandidate From(FunctionalRequirementItem item, string gap, (string Status, List<EvidenceQuotePayload> Quotes) evidence) => new(
            true, item.Title.Trim(), Blank(item.Description) ?? Blank(item.ExpectedResult), Blank(item.Actor), item.Preconditions, item.Inputs, item.Processing,
            item.ExpectedResult, item.Priority, null, null, ReasonFor(gap, item.DerivationNote), gap,
            item.SourceIds.ToList(), item.BusinessObjectiveCodes.ToList(), item.AssumedClarifications.ToList(), OriginOf(item.RequirementOrigin),
            evidence.Status, evidence.Quotes);

        public static SuggestionCandidate From(NonFunctionalRequirementItem item, string gap, (string Status, List<EvidenceQuotePayload> Quotes) evidence) => new(
            false, item.Title.Trim(), Blank(item.Description), null, null, null, null,
            null, null, item.Category, Blank(item.TargetValue), ReasonFor(gap, item.DerivationNote), gap,
            item.SourceIds.ToList(), [], item.AssumedClarifications.ToList(), OriginOf(item.RequirementOrigin),
            evidence.Status, evidence.Quotes);

        public static SuggestionCandidate From(SuggestedRequirementItem item, (string Status, List<EvidenceQuotePayload> Quotes) evidence)
        {
            var gap = (item.GapType ?? string.Empty).Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
            if (!SuggestedRequirementPayload.GapTypes.Contains(gap) || gap is "derived" or "assumption") gap = "missing_capability";
            var category = item.IsFunctional ? null : AiVocabulary.NfrCategories.FirstOrDefault(c => c.Equals(item.Category?.Trim(), StringComparison.OrdinalIgnoreCase));
            return new SuggestionCandidate(
                item.IsFunctional, item.Title!.Trim(), Blank(item.Description), Blank(item.Actor), Blank(item.Preconditions), Blank(item.Inputs), Blank(item.Processing),
                Blank(item.ExpectedResult), item.Priority, category, Blank(item.TargetValue), ReasonFor(gap, item.Reason), gap,
                item.RelatedSourceIds.ToList(), item.BusinessObjectiveCodes.ToList(), item.AssumedClarifications.ToList(), OriginOf(item.RequirementOrigin),
                evidence.Status, evidence.Quotes);
        }
    }

    private void Add(Artifact artifact, string fingerprint, DateTime now)
    {
        _db.Artifacts.Add(artifact);
        _db.ArtifactVersions.Add(InitialVersion(artifact, now));
        _db.ArtifactFingerprints.Add(ArtifactFingerprints.Record(artifact, fingerprint, now));
    }

    // FR -DependsOn-> FR, for every source ID a new requirement depends on: to the new requirements
    // and the requirements already saved for this source that cite that ID. Never to itself; at
    // most one link per pair.
    private async Task LinkDependenciesAsync(
        Guid sourceId, IReadOnlyList<Artifact> newFrs, IReadOnlyList<List<string>> dependsOn, DateTime now, CancellationToken cancellationToken)
    {
        if (dependsOn.All(d => d.Count == 0))
        {
            return;
        }

        var byId = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);
        void Index(Guid artifactId, IEnumerable<string> ids)
        {
            foreach (var id in ids)
            {
                if (!byId.TryGetValue(id.Trim(), out var set)) byId[id.Trim()] = set = [];
                set.Add(artifactId);
            }
        }

        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var saved = await _db.Artifacts.AsNoTracking()
            .Where(a => a.RequirementSourceId == sourceId && a.ArtifactType == ArtifactType.FunctionalRequirement)
            .Select(a => new { a.Id, a.DataJson })
            .ToListAsync(cancellationToken);
        foreach (var artifact in saved)
        {
            var payload = JsonSerializer.Deserialize<FunctionalRequirementPayload>(artifact.DataJson, options);
            Index(artifact.Id, payload?.SourceIds ?? []);
        }

        foreach (var artifact in newFrs)
        {
            var payload = JsonSerializer.Deserialize<FunctionalRequirementPayload>(artifact.DataJson, options);
            Index(artifact.Id, payload?.SourceIds ?? []);
        }

        for (var i = 0; i < newFrs.Count; i++)
        {
            var targets = dependsOn[i]
                .SelectMany(id => byId.GetValueOrDefault(id.Trim()) ?? [])
                .Where(t => t != newFrs[i].Id)
                .Distinct();
            foreach (var target in targets)
            {
                _db.ArtifactRelationships.Add(new ArtifactRelationship
                {
                    Id = Guid.NewGuid(),
                    SourceArtifactId = newFrs[i].Id,
                    TargetArtifactId = target,
                    RelationshipType = RelationshipType.DependsOn,
                    CreatedAt = now
                });
            }
        }
    }

    private static List<string> Clean(IEnumerable<string>? ids) =>
        (ids ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // The section of the first cited source ID; else the section the part started under.
    private static string? Section(IEnumerable<string>? sourceIds, string? partSection, IReadOnlyDictionary<string, string> sectionsById)
    {
        foreach (var id in sourceIds ?? [])
        {
            if (sectionsById.TryGetValue(id.Trim(), out var section)) return Truncate(section);
        }

        return partSection is null ? null : Truncate(partSection);
    }

    private static string Truncate(string text) => text.Length <= 200 ? text : text[..200];

    // ---- batched runs (IChunkRunOperation) ---------------------------------------------------

    public async Task<ChunkRunInputs> BuildRunInputsAsync(RequirementSource source, CancellationToken cancellationToken) =>
        (await BuildInputsAsync(source, retrieve: true, cancellationToken)).Inputs;

    public async Task<string> ContextMaterialAsync(RequirementSource source, CancellationToken cancellationToken) =>
        (await BuildInputsAsync(source, retrieve: false, cancellationToken)).Inputs.ContextMaterial;

    public async Task<ChunkRunPartResult> SendPartAsync(ChunkRunPartRequest request, CancellationToken cancellationToken)
    {
        var frozen = request.Frozen;
        var scope = frozen.ValidateSourceIds
            ? new SourceIdScope(request.PartSourceIds.ToHashSet(StringComparer.OrdinalIgnoreCase), frozen.SourceIds.ToHashSet(StringComparer.OrdinalIgnoreCase))
            : null;
        var (raw, parsed) = await GenerationSupport.CallPlannedPartAsync<GenerationAiResponse, GenerationPartAiResponse>(
            _chatClient, _logger, "RequirementGeneration", $"{request.RequirementSourceId}#run-{frozen.RunId}",
            frozen.SystemPrompt, request.Prompt, request.Number, request.Count, request.Delay,
            frozen.KnownCodes, frozen.KnownReferences, scope, cancellationToken);
        return new ChunkRunPartResult(raw, JsonSerializer.Serialize(parsed), _chatClient.ModelName);
    }

    public async Task<ChunkRunCommitSummary> CommitAsync(
        RequirementSource source, ChunkRunFrozen frozen, IReadOnlyList<ChunkRunPartOutput> parts,
        Action<ChunkRunCommitSummary> onPrepared, CancellationToken cancellationToken)
    {
        var aiParts = parts.Select(p => new GenerationSupport.AiPart<GenerationPartAiResponse>(
                p.Number, p.Count, p.RawResponse,
                JsonSerializer.Deserialize<GenerationPartAiResponse>(p.ParsedJson) ?? new GenerationPartAiResponse(),
                p.Model, p.Section))
            .ToList();
        var (parsed, rawResponse, model, _) = Merge(aiParts, _logger);

        // The caller checked the objectives are unchanged since Start, so this preview gives the
        // codes the parts were shown.
        var project = await _db.Projects.AsNoTracking().FirstAsync(p => p.Id == source.ProjectId, cancellationToken);
        var objectives = await BusinessObjectives.PreviewAsync(_db, project.Id, project.Objectives, cancellationToken);
        var (_, summary) = await PersistAsync(source, objectives, frozen.KnownReferences, parsed, rawResponse, model, onPrepared, cancellationToken);
        return summary;
    }

    private Artifact CreateArtifact(
        RequirementSource source, ArtifactType type, string code, string title,
        ArtifactPriority? priority, string dataJson, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        ProjectId = source.ProjectId,
        ArtifactType = type,
        Code = code,
        Title = title,
        Priority = priority,
        Status = ArtifactStatus.AiGenerated,
        Origin = ArtifactOrigin.Ai,
        RequirementSourceId = source.Id,
        DataJson = dataJson,
        CurrentVersion = 1,
        CreatedByUserId = _currentUser.UserId,
        CreatedAt = now,
        UpdatedAt = now
    };

    private ArtifactVersion InitialVersion(Artifact artifact, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        ArtifactId = artifact.Id,
        VersionNumber = 1,
        DataSnapshotJson = artifact.DataJson,
        Title = artifact.Title,
        Priority = artifact.Priority,
        Status = artifact.Status,
        ChangedByUserId = _currentUser.UserId,
        ChangedAt = now,
        Reason = "AI requirement generation",
        Origin = ArtifactOrigin.Ai
    };

    private static ArtifactPriority ParsePriority(string? priority) =>
        Enum.TryParse<ArtifactPriority>(priority, ignoreCase: true, out var result) ? result : ArtifactPriority.Medium;

    // Parts are merged in source order. Neighbouring parts often restate the same requirement: an
    // FR whose actor, title, preconditions, inputs, processing and expected result all match an
    // earlier one after normalization (an NFR: category, title, description and target value) is
    // merged into it - its objective codes, excerpt references, dependencies and source IDs are
    // added to the first - and the count is logged. Requirements that differ in any of those fields
    // are all kept, even with the same title. The audit keeps every part's raw response and the
    // model(s) that served them. A single whole-source response is returned as it is.
    //
    // Cross-part review (CrossPartReview): after that merge, requirements from different parts that cite
    // the same source ID, and NFRs from different parts with the same category and title but different
    // targets, are reported - never merged or dropped, since only a reviewer can tell a restatement from
    // a conflict. The later conflict-detection stage still sees every requirement together.
    private sealed record CrossPartReview(IReadOnlyList<string> SharedSourceIds, int TargetConflicts);

    private static (GenerationPartAiResponse Parsed, string RawResponse, string Model, CrossPartReview? Review) Merge(
        IReadOnlyList<GenerationSupport.AiPart<GenerationPartAiResponse>> parts, ILogger logger)
    {
        foreach (var part in parts)
        {
            part.Parsed.FunctionalRequirements.ForEach(i => i.PartSection = part.Section);
            part.Parsed.NonFunctionalRequirements.ForEach(i => i.PartSection = part.Section);
        }

        if (parts.Count == 1)
        {
            return (parts[0].Parsed, parts[0].RawResponse, parts[0].Model, null);
        }

        var merged = new GenerationPartAiResponse();
        var partsOf = new Dictionary<object, HashSet<int>>(ReferenceEqualityComparer.Instance);
        var frByKey = new Dictionary<string, FunctionalRequirementItem>(StringComparer.Ordinal);
        var nfrByKey = new Dictionary<string, NonFunctionalRequirementItem>(StringComparer.Ordinal);
        var duplicates = 0;

        foreach (var (item, partNumber) in parts.SelectMany(p => p.Parsed.FunctionalRequirements.Select(i => (i, p.Number))))
        {
            var key = ContentKey(item.Actor, item.Title, item.Preconditions, item.Inputs, item.Processing, item.ExpectedResult);
            if (frByKey.TryGetValue(key, out var first))
            {
                partsOf[first].Add(partNumber);
                first.BusinessObjectiveCodes = Union(first.BusinessObjectiveCodes, item.BusinessObjectiveCodes);
                first.SourceReferences = Union(first.SourceReferences, item.SourceReferences);
                first.Dependencies = Union(first.Dependencies, item.Dependencies);
                first.SourceIds = Union(first.SourceIds, item.SourceIds);
                first.DependsOnSourceIds = Union(first.DependsOnSourceIds, item.DependsOnSourceIds);
                first.AssumedClarifications = Union(first.AssumedClarifications, item.AssumedClarifications);
                first.Evidence = UnionEvidence(first.Evidence, item.Evidence);
                duplicates++;
                continue;
            }

            frByKey[key] = item;
            partsOf[item] = [partNumber];
            merged.FunctionalRequirements.Add(item);
        }

        foreach (var (item, partNumber) in parts.SelectMany(p => p.Parsed.NonFunctionalRequirements.Select(i => (i, p.Number))))
        {
            var key = ContentKey(item.Category, item.Title, item.Description, item.TargetValue);
            if (nfrByKey.TryGetValue(key, out var first))
            {
                partsOf[first].Add(partNumber);
                first.SourceIds = Union(first.SourceIds, item.SourceIds);
                first.AssumedClarifications = Union(first.AssumedClarifications, item.AssumedClarifications);
                first.Evidence = UnionEvidence(first.Evidence, item.Evidence);
                duplicates++;
                continue;
            }

            nfrByKey[key] = item;
            partsOf[item] = [partNumber];
            merged.NonFunctionalRequirements.Add(item);
        }

        // v5 — suggestions from every part, in part order; duplicates between parts are dropped when saved
        // (PersistAsync), against the requirements of all parts.
        merged.SuggestedRequirements.AddRange(parts.SelectMany(p => p.Parsed.SuggestedRequirements));

        if (merged.FunctionalRequirements.Count == 0 && !merged.SuggestedRequirements.Any(s => s.IsFunctional && !string.IsNullOrWhiteSpace(s.Title)))
        {
            const string empty = "No functional requirements were produced from any part of the requirement source.";
            throw new AiOutputValidationException(empty, [empty], repairable: false);
        }

        logger.LogInformation(
            "RequirementGeneration merged {Parts} parts: {Frs} functional and {Nfrs} non-functional requirements; {Duplicates} duplicates merged.",
            parts.Count, merged.FunctionalRequirements.Count, merged.NonFunctionalRequirements.Count, duplicates);

        var review = Review(merged, partsOf);
        if (review.SharedSourceIds.Count > 0 || review.TargetConflicts > 0)
        {
            logger.LogWarning(
                "RequirementGeneration cross-part review: source IDs cited from more than one part by different requirements: {Ids}; " +
                "NFR target conflicts between parts: {Conflicts}. Nothing was merged or dropped; review these requirements.",
                string.Join(", ", review.SharedSourceIds), review.TargetConflicts);
        }

        var rawResponse = JsonSerializer.Serialize(new
        {
            parts = parts.Select(p => new { part = p.Number, of = p.Count, model = p.Model, response = p.RawResponse })
        });
        var model = string.Join(" + ", parts.Select(p => p.Model).Distinct());
        return (merged, rawResponse, model, review);
    }

    private static CrossPartReview Review(GenerationPartAiResponse merged, IReadOnlyDictionary<object, HashSet<int>> partsOf)
    {
        var citing = new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);
        void Cite(object item, IEnumerable<string> ids)
        {
            foreach (var id in Clean(ids))
            {
                if (!citing.TryGetValue(id, out var list)) citing[id] = list = [];
                list.Add(item);
            }
        }

        merged.FunctionalRequirements.ForEach(i => Cite(i, i.SourceIds));
        merged.NonFunctionalRequirements.ForEach(i => Cite(i, i.SourceIds));
        var shared = citing
            .Where(c => c.Value.Count > 1 && c.Value.SelectMany(i => partsOf[i]).Distinct().Count() > 1)
            .Select(c => c.Key)
            .ToList();

        var conflicts = merged.NonFunctionalRequirements
            .Where(n => !string.IsNullOrWhiteSpace(n.TargetValue))
            .GroupBy(n => ContentKey(n.Category, n.Title))
            .Count(g => g.Select(n => AiResultMerge.Key(n.TargetValue!)).Distinct().Count() > 1
                && g.SelectMany(n => partsOf[n]).Distinct().Count() > 1);
        return new CrossPartReview(shared, conflicts);
    }

    // Each field normalized on its own (AiResultMerge.Key) and kept apart, so two requirements are
    // one only when every content field matches - never because their titles do.
    private static string ContentKey(params string?[] fields) =>
        string.Join("\u001f", fields.Select(f => AiResultMerge.Key(f ?? string.Empty)));

    private static List<string> Union(List<string> first, List<string> other) =>
        first.Concat(other).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // Both parts' quotes, in document order, without repeats (same source, quote, ID and reference).
    // The first occurrence's requirementOrigin, derivationNote and targetOrigin are kept as they are.
    private static List<EvidenceQuotePayload> UnionEvidence(List<EvidenceQuotePayload> first, List<EvidenceQuotePayload> other) =>
        first.Concat(other)
            .DistinctBy(q => string.Join("\u001f",
                q.From?.Trim().ToLowerInvariant(), SourceEvidence.Normalize(q.Quote), q.SourceId?.Trim().ToUpperInvariant(), q.Ref?.Trim().ToUpperInvariant()))
            .ToList();

    // One part of a split source: it may legitimately state no functional requirement (background
    // prose, a glossary), so "at least one" is judged on the merged result instead (Merge).
    private class GenerationPartAiResponse : IValidatableAiResponse, IStagedPartResponse
    {
        protected virtual int MinFunctionalRequirements => 0;

        [JsonIgnore]
        public int ItemCount => FunctionalRequirements.Count + NonFunctionalRequirements.Count;

        [JsonIgnore]
        public IReadOnlyList<StagedCoverageClaim> CoverageClaims =>
            FunctionalRequirements.Select(f => Claim(f.SourceIds, f.Evidence))
                .Concat(NonFunctionalRequirements.Select(n => Claim(n.SourceIds, n.Evidence)))
                .ToList();

        private static StagedCoverageClaim Claim(List<string> sourceIds, List<EvidenceQuotePayload> evidence) => new(
            sourceIds.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList(),
            evidence.Where(q => string.Equals(q.From?.Trim(), RequirementEvidence.FromSrs, StringComparison.OrdinalIgnoreCase))
                .Select(q => q.Quote).Where(q => !string.IsNullOrWhiteSpace(q)).ToList());

        public List<FunctionalRequirementItem> FunctionalRequirements { get; set; } = new();
        public List<NonFunctionalRequirementItem> NonFunctionalRequirements { get; set; } = new();

        // v5 — kept apart from the requirements throughout (PersistAsync). Absent from v4 responses.
        [JsonConverter(typeof(LenientListConverter<SuggestedRequirementItem>))]
        public List<SuggestedRequirementItem> SuggestedRequirements { get; set; } = new();

        public void Validate(AiResponseValidator v)
        {
            // A document that states no functional requirement may still yield suggested ones: the
            // whole-source minimum is then met by a functional suggestion (never saved as a requirement).
            var minFunctional = SuggestedRequirements.Any(s => s.IsFunctional && !string.IsNullOrWhiteSpace(s.Title)) ? 0 : MinFunctionalRequirements;
            v.Items(FunctionalRequirements, "functionalRequirements", (item, path) =>
            {
                v.Required(item.Title, $"{path}.title");
                v.MaxLength(item.Title, 300, $"{path}.title");
                v.Required(item.Actor, $"{path}.actor");
                v.OneOf(item.Priority, $"{path}.priority", AiVocabulary.Priorities, optional: true);
                v.CodesExist(item.BusinessObjectiveCodes, $"{path}.businessObjectiveCodes");
                v.SourceReferencesExist(item.SourceReferences, $"{path}.sourceReferences");
                v.SourceIdsExist(item.SourceIds, $"{path}.sourceIds");
                v.SourceIdsExist(item.DependsOnSourceIds, $"{path}.dependsOnSourceIds", anywhereInSource: true);
            }, minItems: minFunctional);
            v.Items(NonFunctionalRequirements, "nonFunctionalRequirements", (item, path) =>
            {
                v.Required(item.Title, $"{path}.title");
                v.MaxLength(item.Title, 300, $"{path}.title");
                v.OneOf(item.Category, $"{path}.category", AiVocabulary.NfrCategories);
                v.SourceIdsExist(item.SourceIds, $"{path}.sourceIds");
            });

            // Suggestions are read leniently - an ID, code or category the source does not have is
            // dropped when saved, never a reason to repair the whole response - but each needs a title.
            v.Items(SuggestedRequirements, "suggestedRequirements", (item, path) =>
            {
                v.Required(item.Title, $"{path}.title");
                v.MaxLength(item.Title, 300, $"{path}.title");
            });
        }
    }

    // A response for the whole source must produce at least one functional requirement.
    private class GenerationAiResponse : GenerationPartAiResponse
    {
        protected override int MinFunctionalRequirements => 1;
    }

    private class FunctionalRequirementItem
    {
        public string Title { get; set; } = string.Empty;
        public string Actor { get; set; } = string.Empty;
        public string? Priority { get; set; }
        public string? Preconditions { get; set; }
        public string? Inputs { get; set; }
        public string? Processing { get; set; }
        public string? ExpectedResult { get; set; }
        public List<string> Dependencies { get; set; } = new();
        public List<string> BusinessObjectiveCodes { get; set; } = new();
        public List<string> SourceReferences { get; set; } = new();
        public List<string> SourceIds { get; set; } = new();
        public List<string> DependsOnSourceIds { get; set; } = new();

        // P0-2 — read leniently (RequirementEvidence): never a reason to reject or repair a response.
        [JsonConverter(typeof(LenientStringConverter))]
        public string? RequirementOrigin { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? DerivationNote { get; set; }

        [JsonConverter(typeof(LenientStringListConverter))]
        public List<string> AssumedClarifications { get; set; } = new();

        [JsonConverter(typeof(LenientEvidenceListConverter))]
        public List<EvidenceQuotePayload> Evidence { get; set; } = new();

        // v5 — the requirement as the document states it (RequirementExtraction checks them).
        [JsonConverter(typeof(LenientStringConverter))]
        public string? OriginalId { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? OriginalText { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? OriginalPriority { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? Description { get; set; }

        // The section the part it came from started under; not part of the AI response.
        [JsonIgnore]
        public string? PartSection { get; set; }
    }

    private class NonFunctionalRequirementItem
    {
        public string Title { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string? Description { get; set; }
        public string? TargetValue { get; set; }
        public List<string> SourceIds { get; set; } = new();

        [JsonConverter(typeof(LenientStringConverter))]
        public string? TargetOrigin { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? RequirementOrigin { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? DerivationNote { get; set; }

        [JsonConverter(typeof(LenientStringListConverter))]
        public List<string> AssumedClarifications { get; set; } = new();

        [JsonConverter(typeof(LenientEvidenceListConverter))]
        public List<EvidenceQuotePayload> Evidence { get; set; } = new();

        [JsonConverter(typeof(LenientStringConverter))]
        public string? OriginalId { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? OriginalText { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? OriginalPriority { get; set; }

        [JsonIgnore]
        public string? PartSection { get; set; }
    }

    // v5 — a requirement the model proposes for a gap. Every field is read leniently.
    private class SuggestedRequirementItem
    {
        [JsonConverter(typeof(LenientStringConverter))]
        public string? Type { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? Title { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? Description { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? Actor { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? Preconditions { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? Inputs { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? Processing { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? ExpectedResult { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? Priority { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? Category { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? TargetValue { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? Reason { get; set; }

        [JsonConverter(typeof(LenientStringConverter))]
        public string? GapType { get; set; }

        [JsonConverter(typeof(LenientStringListConverter))]
        public List<string> RelatedSourceIds { get; set; } = new();

        [JsonConverter(typeof(LenientStringListConverter))]
        public List<string> BusinessObjectiveCodes { get; set; } = new();

        [JsonConverter(typeof(LenientStringConverter))]
        public string? RequirementOrigin { get; set; }

        [JsonConverter(typeof(LenientStringListConverter))]
        public List<string> AssumedClarifications { get; set; } = new();

        [JsonConverter(typeof(LenientEvidenceListConverter))]
        public List<EvidenceQuotePayload> Evidence { get; set; } = new();

        [JsonIgnore]
        public bool IsFunctional => !(Type ?? string.Empty).Replace("-", string.Empty).Replace(" ", string.Empty)
            .StartsWith("non", StringComparison.OrdinalIgnoreCase) && !string.Equals(Type?.Trim(), "nfr", StringComparison.OrdinalIgnoreCase);
    }
}
