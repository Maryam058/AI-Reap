using System.Text.Json;
using AiReap.Application.Ai;
using AiReap.Application.Ai.Pipeline;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using AiReap.Tests.SrsEval;
using Xunit;

namespace AiReap.Tests;

// Count investigation 2026-12-09 (Triage Assessment). The SRS states AC-TA acceptance criteria; the project has no SRS
// acceptance-criterion artifact, but 100 of its older FRs (and 3 NFRs) list AC-TA IDs in SourceIds next to their
// FR-TA ID. "Extracted" used to accept a citation from an artifact of any type, so 124 of 125 AC-TA IDs read as
// extracted. Rule now (SourceIdCounting): an SRS ID is extracted only by an artifact of its own kind; IDs cited only
// by other kinds are listed apart as referenced. Shapes as stored live: PascalCase payload, no OriginalId, no
// Provenance. Two projects in one database, so neither project's artifacts can count for the other.
// Offline: InMemoryAiReapDb - no AI, no SQL, no network.
public class CrossKindIdCountingTests
{
    private const string TriageSrs =
        "3. Functional requirements\n" +
        "FR-TA-001 The nurse shall record the triage category.\n" +
        "FR-TA-002 The system shall save a draft assessment.\n" +
        "FR-TA-003 The system shall show the assessment history.\n" +
        "4. Non-functional requirements\n" +
        "NFR-TA-SEC-01 Assessments are visible to clinical roles only.\n" +
        "NFR-TA-PERF-01 Saving an assessment takes under two seconds.\n" +
        "5. Acceptance criteria\n" +
        "AC-TA-001 The triage category is saved with the assessment.\n" +
        "AC-TA-002 Save Draft is visible to every role.\n" +
        "AC-TA-003 History lists assessments newest first.\n" +
        "AC-TA-004 Only clinical roles open an assessment.\n";

    private const string OtherSrs =
        "3. Functional requirements\n" +
        "FR-1 The planner shall list today's visits.\n" +
        "6. Acceptance criteria\n" +
        "AC-1 Today's visits are listed in time order.\n";

    private sealed class World
    {
        public InMemoryAiReapDb Db { get; } = new();

        public RequirementSource AddSource(string name, string text)
        {
            var project = new Project { Id = Guid.NewGuid(), Name = name, CreatedByUserId = "offline-user" };
            var source = new RequirementSource
            {
                Id = Guid.NewGuid(), ProjectId = project.Id, SourceType = RequirementSourceType.FileUpload, RawText = text,
                OriginalFileName = name + " SRS.pdf", CreatedByUserId = "offline-user"
            };
            Db.Projects.Add(project);
            Db.RequirementSources.Add(source);
            return source;
        }

        public void Add(RequirementSource source, ArtifactType type, string code, object payload, ArtifactStatus status = ArtifactStatus.Draft) =>
            Db.Artifacts.Add(new Artifact
            {
                Id = Guid.NewGuid(), ProjectId = source.ProjectId, RequirementSourceId = source.Id, ArtifactType = type, Code = code, Title = code,
                Status = status, Origin = ArtifactOrigin.Ai, DataJson = JsonSerializer.Serialize(payload), CurrentVersion = 1,
                CreatedByUserId = "offline-user", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });

        public async Task<ExtractionStatus> StatusAsync(RequirementSource source) =>
            (await new ExtractionStatusService(Db, new AllowAllProjectAccess()).GetAsync(source.Id))!;
    }

    // Legacy shape, as stored for Triage Assessment: PascalCase, SourceIds only.
    private static object Legacy(params string[] sourceIds) => new { Description = "Legacy requirement", SourceIds = sourceIds };

    private static (World World, RequirementSource Triage, RequirementSource Other) Scenario()
    {
        var w = new World();
        var triage = w.AddSource("Triage Assessment Module", TriageSrs);
        var other = w.AddSource("Nurse Route Management", OtherSrs);

        // Triage: FRs and an NFR that cite AC IDs next to their own ID; one FR that cites only an AC ID; no AC artifact.
        w.Add(triage, ArtifactType.FunctionalRequirement, "FR-001", Legacy("FR-TA-001", "AC-TA-001"));
        w.Add(triage, ArtifactType.FunctionalRequirement, "FR-002", Legacy("FR-TA-002", "AC-TA-002"));
        w.Add(triage, ArtifactType.FunctionalRequirement, "FR-003", Legacy("AC-TA-003"));
        w.Add(triage, ArtifactType.FunctionalRequirement, "FR-004", Legacy("FR-TA-001", "AC-TA-002"));
        w.Add(triage, ArtifactType.NonFunctionalRequirement, "NFR-001", Legacy("NFR-TA-SEC-01", "AC-TA-004"));

        // The other project: a real SRS acceptance criterion, and an FR that also cites Triage's AC-TA-003.
        w.Add(other, ArtifactType.FunctionalRequirement, "FR-001", Legacy("FR-1", "AC-TA-003"));
        w.Add(other, ArtifactType.RequirementAcceptanceCriterion, "SAC-001", new { OriginalId = "AC-1", Provenance = "srs", Description = "Listed in time order" });
        return (w, triage, other);
    }

    [Fact]
    public async Task References_from_FR_and_NFR_artifacts_never_count_as_extracted_acceptance_criteria()
    {
        var (w, triage, _) = Scenario();

        var status = await w.StatusAsync(triage);

        Assert.Equal(new ExtractionKindCounts(3, 2, 4), status.Present);
        Assert.Equal(new ExtractionKindCounts(2, 1, 0), status.Extracted); // FR-TA-001, FR-TA-002, NFR-TA-SEC-01; no AC
        Assert.Equal(["FR-TA-003", "NFR-TA-PERF-01", "AC-TA-001", "AC-TA-002", "AC-TA-003", "AC-TA-004"], status.MissingIds);
        Assert.All(status.Ids.Where(i => i.Kind == SourceRequirementInventory.AcceptanceCriterion), i =>
        {
            Assert.False(i.Extracted);
            Assert.Null(i.ArtifactCode);
        });
    }

    [Fact]
    public async Task Acceptance_criterion_ids_cited_by_other_kinds_are_listed_apart_as_referenced_with_the_citing_artifacts()
    {
        var (w, triage, _) = Scenario();

        var status = await w.StatusAsync(triage);

        Assert.Equal(["AC-TA-001", "AC-TA-002", "AC-TA-003", "AC-TA-004"], status.ReferencedIds.Select(r => r.Id));
        Assert.All(status.ReferencedIds, r => Assert.Equal(SourceRequirementInventory.AcceptanceCriterion, r.Kind));
        Assert.Equal(["FR-002", "FR-004"], status.ReferencedIds.Single(r => r.Id == "AC-TA-002").CitedBy);
        Assert.Equal(["NFR-001"], status.ReferencedIds.Single(r => r.Id == "AC-TA-004").CitedBy);
        // Only Triage's own FR-003: the other project's FR citing AC-TA-003 is not this source's artifact.
        Assert.Equal(["FR-003"], status.ReferencedIds.Single(r => r.Id == "AC-TA-003").CitedBy);
        Assert.Equal(["FR-002", "FR-004"], status.Ids.Single(i => i.Id == "AC-TA-002").ReferencedBy);
        // Every referenced ID is still missing; an ID nobody cites (FR-TA-003) is missing and not referenced.
        Assert.All(status.ReferencedIds, r => Assert.Contains(r.Id, status.MissingIds));
        Assert.DoesNotContain(status.ReferencedIds, r => r.Id == "FR-TA-003");
    }

    [Fact]
    public async Task An_srs_acceptance_criterion_artifact_counts_and_only_for_its_own_project()
    {
        var (w, triage, other) = Scenario();

        var otherStatus = await w.StatusAsync(other);
        var triageStatus = await w.StatusAsync(triage);

        Assert.Equal(new ExtractionKindCounts(1, 0, 1), otherStatus.Extracted);
        Assert.Equal("SAC-001", otherStatus.Ids.Single(i => i.Id == "AC-1").ArtifactCode);
        Assert.Empty(otherStatus.MissingIds);
        Assert.Empty(otherStatus.ReferencedIds); // AC-TA-003 is not defined in this SRS
        Assert.Equal(0, triageStatus.Extracted.AcceptanceCriteria);
    }

    [Fact]
    public async Task Adding_an_acceptance_criterion_artifact_with_the_source_id_makes_it_extracted_and_no_longer_referenced()
    {
        var (w, triage, _) = Scenario();
        w.Add(triage, ArtifactType.RequirementAcceptanceCriterion, "SAC-001", new { OriginalId = "AC-TA-002", Provenance = "srs", Description = "Save Draft visible" });

        var status = await w.StatusAsync(triage);

        Assert.Equal(new ExtractionKindCounts(2, 1, 1), status.Extracted);
        Assert.Equal("SAC-001", status.Ids.Single(i => i.Id == "AC-TA-002").ArtifactCode);
        Assert.DoesNotContain("AC-TA-002", status.MissingIds);
        Assert.DoesNotContain(status.ReferencedIds, r => r.Id == "AC-TA-002");
    }

    [Fact]
    public async Task A_rejected_acceptance_criterion_artifact_does_not_count_as_extracted()
    {
        var (w, triage, _) = Scenario();
        w.Add(triage, ArtifactType.RequirementAcceptanceCriterion, "SAC-001", new { OriginalId = "AC-TA-001", Provenance = "srs" }, ArtifactStatus.Rejected);

        var status = await w.StatusAsync(triage);

        Assert.Equal(0, status.Extracted.AcceptanceCriteria);
        Assert.Contains("AC-TA-001", status.MissingIds);
    }

    [Fact]
    public async Task Without_an_srs_id_still_means_citing_no_srs_id_at_all()
    {
        var (w, triage, _) = Scenario();
        w.Add(triage, ArtifactType.FunctionalRequirement, "FR-005", Legacy());

        var status = await w.StatusAsync(triage);

        // FR-005 cites nothing; FR-003 cites AC-TA-003, an SRS ID (listed under referenced), so it is not "without an ID".
        Assert.Equal(new ExtractionKindCounts(1, 0, 0), status.ExtractedWithoutId);
    }

    [Fact]
    public void Shared_rule_matches_an_id_only_to_its_own_kind()
    {
        var inventory = new SourceRequirementInventory([
            new("FR-1", SourceRequirementInventory.Functional, null), new("NFR-1", SourceRequirementInventory.NonFunctional, null),
            new("AC-1", SourceRequirementInventory.AcceptanceCriterion, null), new("BR-1", SourceRequirementInventory.Other, null)]);

        var counts = SourceIdCounting.Count(inventory, [
            new SourceIdCounting.Citation(SourceRequirementInventory.Functional, "FR-002", ["FR-1", "AC-1", "NFR-1", "BR-1"]),
            new SourceIdCounting.Citation(SourceRequirementInventory.NonFunctional, "NFR-001", ["AC-1"])]);

        Assert.Equal(new ExtractionKindCounts(1, 0, 0), counts.Extracted);
        Assert.Equal(["NFR-1", "AC-1"], counts.MissingIds);
        Assert.Equal(["FR-002"], counts.ReferencedIds.Single(r => r.Id == "NFR-1").CitedBy);
        Assert.Equal(["FR-002", "NFR-001"], counts.ReferencedIds.Single(r => r.Id == "AC-1").CitedBy);
        Assert.Equal(["BR-1"], counts.OtherIds);
        Assert.Equal("FR-002", counts.CodeById["FR-1"]);
    }

    [Fact]
    public void Staged_items_of_a_later_version_count_only_for_their_own_kind()
    {
        var inventory = new SourceRequirementInventory([
            new("FR-1", SourceRequirementInventory.Functional, null), new("AC-1", SourceRequirementInventory.AcceptanceCriterion, null)]);

        var counts = SourceIdCounting.Count(inventory, [
            new SourceIdCounting.Citation(SourceIdCounting.KindOf(StagedRequirementKind.Functional), "FR-1", ["FR-1"]),
            new SourceIdCounting.Citation(SourceIdCounting.KindOf(StagedRequirementKind.Functional), "AC-1", ["AC-1"])]);

        Assert.Equal(new ExtractionKindCounts(1, 0, 0), counts.Extracted);
        Assert.Equal(["AC-1"], counts.MissingIds);
    }
}
