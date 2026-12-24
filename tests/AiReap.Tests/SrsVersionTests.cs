using AiReap.Application.Agents;
using AiReap.Application.Ai;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Common;
using AiReap.Application.Files;
using AiReap.Application.RequirementSources;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using AiReap.Tests.SrsEval;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AiReap.Tests;

// SRS version management (phase 1), offline: InMemoryAiReapDb, an in-memory original store, no SQL Server, no AI.
//
// Version 1 is the real stored Nurse Route SRS text (Fixtures/NurseRoute/nurse-route.srs.txt). "V2" here is a
// FIXTURE made from that text in this file (one requirement reworded, one section added) - it is NOT the real
// extended SRS, which was not available; nothing here validates extraction from the real V2.
//
// The database-enforced rules (unique version numbers, one pending version per document, the check constraint and
// the self-referencing foreign key) cannot be enforced by the in-memory db; SrsVersionSqlTests covers them on SQL
// Server, and SrsVersionModelTests checks they are in the model the migration creates.
[Trait("Category", "SrsVersions")]
public class SrsVersionTests
{
    private static readonly string V1Text =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "NurseRoute", "nurse-route.srs.txt")).Replace("\r\n", "\n");

    // FIXTURE V2 - derived from V1, not the real extended SRS.
    private static readonly string V2FixtureText = V1Text.Replace("map-\nfirst Nurse Visit Scheduling tool", "map-\nfirst Nurse Visit Scheduling and Route Optimisation tool")
        + "\n3.9 Route optimisation (FIXTURE)\nRO-01 The Route Planner shall propose the shortest visiting order for a nurse's day. M\n";

    private static readonly byte[] V1Pdf = "%PDF-1.7 nurse route v1"u8.ToArray();
    private static readonly byte[] V2Pdf = "%PDF-1.7 nurse route v2 fixture"u8.ToArray();
    private static readonly byte[] V3Pdf = "%PDF-1.7 nurse route v3 fixture"u8.ToArray();

    private static readonly Guid ProjectId = Guid.NewGuid(), OtherProjectId = Guid.NewGuid();

    private sealed class User(string id, params string[] roles) : ICurrentUser
    {
        public string UserId => id;
        public bool IsInRole(string role) => roles.Contains(role);
    }

    private sealed class MemberOf(params Guid[] projects) : IProjectAccessService
    {
        public Task<bool> IsMemberAsync(Guid projectId, CancellationToken cancellationToken = default) => Task.FromResult(projects.Contains(projectId));

        public Task EnsureMemberAsync(Guid projectId, CancellationToken cancellationToken = default) =>
            projects.Contains(projectId) ? Task.CompletedTask : throw new ProjectAccessDeniedException(projectId);
    }

    private sealed class MemoryStore : IOriginalDocumentStore
    {
        public Dictionary<string, byte[]> Files { get; } = new();

        public Task SaveAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
        {
            Files.Add(key, content.ToArray());
            return Task.CompletedTask;
        }

        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Files.TryGetValue(key, out var b) ? b.ToArray() : null);

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            Files.Remove(key);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListKeysWrittenBeforeAsync(DateTime cutoffUtc, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(Files.Keys.ToList());

        public Task<bool> IsOwnedByAsync(string owner, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private readonly InMemoryAiReapDb _db = new();
    private readonly MemoryStore _store = new();
    private readonly RequirementSource _v1;
    private readonly RequirementSourceFile _v1File;
    private readonly Artifact _v1Requirement;

    public SrsVersionTests()
    {
        _db.Projects.Add(new Project { Id = ProjectId, Name = "Nurse Visit Scheduler & Route Planner", CreatedByUserId = "ba-1" });

        // Version 1 exactly as an ordinary upload stores it: no version columns at all.
        _v1 = new RequirementSource
        {
            Id = Guid.NewGuid(), ProjectId = ProjectId, SourceType = RequirementSourceType.FileUpload, RawText = V1Text,
            OriginalFileName = "SRS  Nurse Visit Scheduler & Route Planner.pdf", CreatedByUserId = "ba-1", CreatedAt = new DateTime(2026, 11, 24, 10, 18, 27, DateTimeKind.Utc)
        };
        _db.RequirementSources.Add(_v1);
        _v1File = new RequirementSourceFile
        {
            RequirementSourceId = _v1.Id, StorageKey = OriginalDocumentKeys.NewKey(), Format = OriginalDocumentFormats.Pdf, Length = V1Pdf.Length,
            Sha256 = OriginalDocumentFormats.Sha256(V1Pdf), PageLineStartsJson = "[0,40]", CreatedAt = _v1.CreatedAt
        };
        _db.RequirementSourceFiles.Add(_v1File);
        _store.Files[_v1File.StorageKey] = V1Pdf;

        // An approved requirement extracted from V1, to show uploading a version leaves artifacts alone.
        _v1Requirement = new Artifact
        {
            Id = Guid.NewGuid(), ProjectId = ProjectId, ArtifactType = ArtifactType.FunctionalRequirement, Code = "FR-001", Title = "Top toolbar",
            Status = ArtifactStatus.Approved, ApprovedVersion = 1, CurrentVersion = 1, RequirementSourceId = _v1.Id, DataJson = "{\"OriginalId\":\"GUI-SH-01\"}",
            CreatedByUserId = "ai", CreatedAt = _v1.CreatedAt, UpdatedAt = _v1.CreatedAt
        };
        _db.Artifacts.Add(_v1Requirement);
    }

    private SrsVersionService Service(string role = Roles.BusinessAnalyst, string userId = "ba-2", bool originals = true, params Guid[] memberOf) =>
        new(_db, new User(userId, role), new MemberOf(memberOf.Length == 0 ? [ProjectId] : memberOf), _store,
            new OriginalDocumentOptions { Enabled = originals }, NullLogger<SrsVersionService>.Instance);

    private static OriginalDocumentUpload Pdf(byte[] bytes) => new(bytes, OriginalDocumentFormats.Pdf, [0, 40]);

    private Task<SrsDocumentVersionsResponse> UploadV2Async(SrsVersionService? service = null) =>
        (service ?? Service()).UploadVersionAsync(_v1.Id, "SRS Nurse Route v2 (fixture).pdf", V2FixtureText, Pdf(V2Pdf));

    private List<RequirementSource> Sources => InMemoryAiReapDb.Rows(_db.RequirementSources);

    private static string Snapshot(RequirementSource s) =>
        string.Join("|", s.Id, s.ProjectId, s.SourceType, s.RawText.GetHashCode(), s.OriginalFileName, s.CreatedByUserId, s.CreatedAt.Ticks,
            s.DocumentGroupId, s.VersionNumber, s.ProcessingStatus, s.ProcessingError, s.ProcessingStatusChangedByUserId, s.ProcessingStatusChangedAt);

    // ---- upload ---------------------------------------------------------------------------------

    [Fact]
    public async Task Uploading_v2_adds_version_2_to_the_existing_document_and_leaves_v1_untouched()
    {
        var v1Before = Snapshot(_v1);
        var v1FileBefore = (_v1File.StorageKey, _v1File.Sha256, _v1File.Length, _v1File.PageLineStartsJson);
        var requirementBefore = (_v1Requirement.Status, _v1Requirement.CurrentVersion, _v1Requirement.ApprovedVersion, _v1Requirement.DataJson, _v1Requirement.RequirementSourceId);

        var document = await UploadV2Async();

        // Same project, same document: version 2 points at version 1.
        Assert.Equal(_v1.Id, document.DocumentId);
        Assert.Equal(ProjectId, document.ProjectId);
        Assert.Equal([1, 2], document.Versions.Select(v => v.VersionNumber));
        var v2 = Sources.Single(s => s.Id != _v1.Id);
        Assert.Equal(ProjectId, v2.ProjectId);
        Assert.Equal(_v1.Id, v2.DocumentGroupId);
        Assert.Equal(2, v2.VersionNumber);
        Assert.Equal(SrsVersionStatus.Uploaded, v2.ProcessingStatus);
        Assert.Equal("ba-2", v2.CreatedByUserId);
        Assert.Equal(V2FixtureText, v2.RawText);

        // V1 - its row, its file row, its stored bytes, and what was extracted from it - is unchanged.
        Assert.Equal(v1Before, Snapshot(_v1));
        Assert.Equal(v1FileBefore, (_v1File.StorageKey, _v1File.Sha256, _v1File.Length, _v1File.PageLineStartsJson));
        Assert.Equal(V1Pdf, _store.Files[_v1File.StorageKey]);
        Assert.Equal(requirementBefore, (_v1Requirement.Status, _v1Requirement.CurrentVersion, _v1Requirement.ApprovedVersion, _v1Requirement.DataJson, _v1Requirement.RequirementSourceId));
        Assert.Single(InMemoryAiReapDb.Rows(_db.Artifacts)); // uploading a version creates no artifact
        Assert.Single(InMemoryAiReapDb.Rows(_db.Projects));  // and no project

        // V2's own original is kept under a new key with its hash, as any upload.
        var v2File = InMemoryAiReapDb.Rows(_db.RequirementSourceFiles).Single(f => f.RequirementSourceId == v2.Id);
        Assert.NotEqual(_v1File.StorageKey, v2File.StorageKey);
        Assert.Equal(OriginalDocumentFormats.Sha256(V2Pdf), v2File.Sha256);
        Assert.Equal(V2Pdf, _store.Files[v2File.StorageKey]);
        Assert.Equal(1, _db.SaveCount); // version row and file row in one save
    }

    [Fact]
    public async Task A_new_version_is_the_latest_compared_only_once_compared_and_never_the_baseline_by_comparison_alone()
    {
        var document = await UploadV2Async();

        Assert.Equal((_v1.Id, 1), (document.LatestComparedVersionId, document.LatestComparedVersionNumber));
        Assert.Equal((_v1.Id, 1), (document.ActiveBaselineVersionId, document.ActiveBaselineVersionNumber));
        var v2 = document.Versions.Single(v => v.VersionNumber == 2);
        Assert.Equal(v2.SourceId, document.PendingVersionId);
        Assert.False(v2.IsLatestCompared);
        Assert.False(v2.IsActiveBaseline);
        Assert.True(document.Versions.Single(v => v.VersionNumber == 1).IsActiveBaseline);
        Assert.Null(document.Versions.Single(v => v.VersionNumber == 1).Status); // the baseline has no processing status

        // Compared, with a change still waiting for the BA: V2 is the latest compared version, V1 stays the active baseline.
        Sources.Single(s => s.Id == v2.SourceId).ProcessingStatus = SrsVersionStatus.Processed;
        _db.SrsRequirementChanges.Add(new SrsRequirementChange
        {
            Id = Guid.NewGuid(), VersionSourceId = v2.SourceId, ProjectId = _v1.ProjectId, Kind = RequirementChangeKind.New,
            ReviewStatus = ChangeReviewStatus.Pending, Explanation = "new"
        });
        var after = (await Service().GetVersionsAsync(_v1.Id))!;
        Assert.Equal((v2.SourceId, 2), (after.LatestComparedVersionId, after.LatestComparedVersionNumber));
        Assert.Equal((_v1.Id, 1), (after.ActiveBaselineVersionId, after.ActiveBaselineVersionNumber));
        Assert.Null(after.PendingVersionId);
        var review = after.Versions[1].Review!;
        Assert.Equal((1, 0, 1, false), (review.Required, review.Decided, review.Open, review.Complete));

        // A failed V3 is never the latest compared version either.
        await Service().UploadVersionAsync(_v1.Id, "v3.pdf", V2FixtureText + "\nRO-02 More.", Pdf(V3Pdf));
        Sources.Single(s => s.VersionNumber == 3).ProcessingStatus = SrsVersionStatus.Failed;
        Assert.Equal(2, (await Service().GetVersionsAsync(_v1.Id))!.LatestComparedVersionNumber);
    }

    [Fact]
    public async Task The_history_lists_every_version_with_file_uploader_date_and_status()
    {
        await UploadV2Async();

        var document = (await Service(Roles.Reviewer, "reviewer-1").GetVersionsAsync(_v1.Id))!;

        var v1 = document.Versions[0];
        Assert.Equal((1, "SRS  Nurse Visit Scheduler & Route Planner.pdf", "pdf", (long?)V1Pdf.Length, _v1File.Sha256, "ba-1", _v1.CreatedAt),
            (v1.VersionNumber, v1.FileName, v1.OriginalFormat, v1.OriginalLength, v1.Sha256, v1.CreatedByUserId, v1.CreatedAt));
        var v2 = document.Versions[1];
        Assert.Equal((2, "SRS Nurse Route v2 (fixture).pdf", "pdf", "ba-2", SrsVersionStatus.Uploaded, V2FixtureText.Length),
            (v2.VersionNumber, v2.FileName, v2.OriginalFormat, v2.CreatedByUserId, v2.Status, v2.TextLength));
        Assert.Equal("SRS Nurse Route v2 (fixture).pdf", document.DocumentName);
    }

    [Fact]
    public async Task Any_version_of_a_document_names_the_whole_document()
    {
        var document = await UploadV2Async();
        var v2Id = document.Versions[1].SourceId;

        var viaV2 = (await Service().GetVersionsAsync(v2Id))!;

        Assert.Equal(_v1.Id, viaV2.DocumentId);
        Assert.Equal(document.Versions.Select(v => v.SourceId), viaV2.Versions.Select(v => v.SourceId));
    }

    [Fact]
    public async Task Previous_versions_stay_readable_and_downloadable_through_the_source_endpoints()
    {
        var document = await UploadV2Async();
        var sources = new RequirementSourceService(_db, new User("qa-1", Roles.QA), new MemberOf(ProjectId), _store, new OriginalDocumentOptions { Enabled = true });

        var v1Original = await sources.GetOriginalAsync(_v1.Id);
        var v2Original = await sources.GetOriginalAsync(document.Versions[1].SourceId);
        var v1Source = (await sources.GetByIdAsync(_v1.Id))!;
        var v2Source = (await sources.GetByIdAsync(document.Versions[1].SourceId))!;

        Assert.Equal(OriginalDocumentStatus.Found, v1Original.Status);
        Assert.Equal(V1Pdf, v1Original.Content);
        Assert.Equal(OriginalDocumentStatus.Found, v2Original.Status);
        Assert.Equal(V2Pdf, v2Original.Content);
        Assert.Equal((V1Text, 1, (Guid?)_v1.Id, (SrsVersionStatus?)null), (v1Source.RawText, v1Source.VersionNumber, v1Source.DocumentId, v1Source.VersionStatus));
        Assert.Equal((V2FixtureText, 2, (Guid?)_v1.Id, (SrsVersionStatus?)SrsVersionStatus.Uploaded), (v2Source.RawText, v2Source.VersionNumber, v2Source.DocumentId, v2Source.VersionStatus));
        Assert.Equal(new[] { 0, 40 }, v2Source.OriginalDocument!.PageLineStarts);
    }

    [Fact]
    public async Task The_project_source_list_tells_versions_apart_even_for_a_restricted_role()
    {
        await UploadV2Async();

        var full = await new RequirementSourceService(_db, new User("ba-1", Roles.BusinessAnalyst), new MemberOf(ProjectId), _store, new OriginalDocumentOptions())
            .GetForProjectAsync(ProjectId);
        var restricted = await new RequirementSourceService(_db, new User("dev-1", Roles.Developer), new MemberOf(ProjectId), _store, new OriginalDocumentOptions())
            .GetForProjectAsync(ProjectId);

        foreach (var list in new[] { full, restricted })
        {
            Assert.Equal(1, list.Single(s => s.Id == _v1.Id).VersionNumber);
            var v2 = list.Single(s => s.Id != _v1.Id);
            Assert.Equal((2, (Guid?)_v1.Id, (SrsVersionStatus?)SrsVersionStatus.Uploaded), (v2.VersionNumber, v2.DocumentId, v2.VersionStatus));
        }

        Assert.All(restricted, s => Assert.Equal(string.Empty, s.RawText)); // S2 unchanged
    }

    [Fact]
    public async Task A_text_upload_is_a_version_too_with_no_original_file()
    {
        var document = await Service().UploadVersionAsync(_v1.Id, "srs-v2.txt", V2FixtureText, original: null);

        var v2 = document.Versions[1];
        Assert.Equal((2, (string?)null, (string?)null), (v2.VersionNumber, v2.OriginalFormat, v2.Sha256));
        Assert.Single(InMemoryAiReapDb.Rows(_db.RequirementSourceFiles)); // still only V1's
    }

    [Fact]
    public async Task With_originals_switched_off_only_the_versions_text_is_kept()
    {
        await UploadV2Async(Service(originals: false));

        Assert.Single(InMemoryAiReapDb.Rows(_db.RequirementSourceFiles));
        Assert.Single(_store.Files);
    }

    [Fact]
    public async Task A_failed_save_leaves_no_stored_file_for_the_new_version()
    {
        _db.FailNextSave = new DbUpdateException("simulated");

        await Assert.ThrowsAsync<DbUpdateException>(() => UploadV2Async());

        Assert.Equal([_v1File.StorageKey], _store.Files.Keys);
    }

    // ---- duplicate detection ----------------------------------------------------------------------

    [Fact]
    public async Task Uploading_the_v1_file_again_is_refused_as_a_duplicate_and_saves_nothing()
    {
        var refused = await Assert.ThrowsAsync<DuplicateSrsVersionException>(() =>
            Service().UploadVersionAsync(_v1.Id, "copy.pdf", V1Text, Pdf(V1Pdf)));

        Assert.Equal((1, true), (refused.ExistingVersion, refused.SameFile));
        Assert.Contains("identical to version 1", refused.Message);
        Assert.Single(Sources);
        Assert.Single(_store.Files);
        Assert.Equal(0, _db.SaveCount);
    }

    [Fact]
    public async Task A_different_file_with_the_same_text_is_a_duplicate_too()
    {
        // Re-exported PDF: different bytes, the same text apart from white space and line endings.
        var sameText = V1Text.Replace("\n", "\r\n  ");

        var refused = await Assert.ThrowsAsync<DuplicateSrsVersionException>(() =>
            Service().UploadVersionAsync(_v1.Id, "re-export.pdf", sameText, Pdf("%PDF-1.7 re-exported"u8.ToArray())));

        Assert.Equal((1, false), (refused.ExistingVersion, refused.SameFile));
        Assert.Single(Sources);
    }

    [Fact]
    public async Task A_later_version_is_checked_too_not_only_version_1()
    {
        var document = await UploadV2Async();
        Sources.Single(s => s.VersionNumber == 2).ProcessingStatus = SrsVersionStatus.Processed;

        var refused = await Assert.ThrowsAsync<DuplicateSrsVersionException>(() =>
            Service().UploadVersionAsync(document.Versions[1].SourceId, "again.pdf", V2FixtureText, Pdf(V2Pdf)));

        Assert.Equal(2, refused.ExistingVersion);
    }

    [Fact]
    public async Task A_withdrawn_version_may_be_uploaded_again_and_its_number_is_not_reused()
    {
        var document = await UploadV2Async();
        await Service().WithdrawAsync(document.Versions[1].SourceId, "Wrong file");

        var again = await UploadV2Async();

        Assert.Equal([1, 2, 3], again.Versions.Select(v => v.VersionNumber));
        Assert.Equal([null, SrsVersionStatus.Withdrawn, SrsVersionStatus.Uploaded], again.Versions.Select(v => v.Status));
    }

    // ---- one pending version at a time ---------------------------------------------------------------

    [Fact]
    public async Task Another_version_cannot_be_uploaded_while_one_waits_to_be_processed()
    {
        await UploadV2Async();

        var refused = await Assert.ThrowsAsync<ConflictException>(() =>
            Service().UploadVersionAsync(_v1.Id, "v3.pdf", V2FixtureText + "\nmore", Pdf(V3Pdf)));

        Assert.Contains("Version 2 of this document is still waiting to be processed", refused.Message);
        Assert.Equal(2, Sources.Count);
    }

    [Fact]
    public async Task While_v2_is_processing_no_upload_is_accepted_and_it_cannot_be_withdrawn()
    {
        var document = await UploadV2Async();
        Sources.Single(s => s.VersionNumber == 2).ProcessingStatus = SrsVersionStatus.Processing;

        await Assert.ThrowsAsync<ConflictException>(() => Service().UploadVersionAsync(_v1.Id, "v3.pdf", "different", Pdf(V3Pdf)));
        var withdraw = await Assert.ThrowsAsync<ConflictException>(() => Service().WithdrawAsync(document.Versions[1].SourceId, null));
        Assert.Contains("being processed", withdraw.Message);
    }

    // ---- withdrawal -------------------------------------------------------------------------------

    [Fact]
    public async Task Withdrawing_keeps_the_version_and_records_who_when_and_why()
    {
        var document = await UploadV2Async();
        var v2Id = document.Versions[1].SourceId;

        var after = (await Service(userId: "ba-3").WithdrawAsync(v2Id, "  Uploaded the wrong draft  "))!;

        var v2 = after.Versions[1];
        Assert.Equal((SrsVersionStatus.Withdrawn, "Uploaded the wrong draft", "ba-3"), (v2.Status!.Value, v2.StatusNote, v2.StatusChangedByUserId));
        Assert.NotNull(v2.StatusChangedAt);
        Assert.Null(after.PendingVersionId);
        Assert.Equal(_v1.Id, after.LatestComparedVersionId);
        Assert.Equal(_v1.Id, after.ActiveBaselineVersionId);
        Assert.Equal(2, Sources.Count); // kept, never deleted
        Assert.Contains(InMemoryAiReapDb.Rows(_db.RequirementSourceFiles), f => f.RequirementSourceId == v2Id); // and its file
    }

    [Fact]
    public async Task A_failed_version_may_be_withdrawn()
    {
        var document = await UploadV2Async();
        Sources.Single(s => s.VersionNumber == 2).ProcessingStatus = SrsVersionStatus.Failed;

        var after = (await Service().WithdrawAsync(document.Versions[1].SourceId, null))!;

        Assert.Equal(SrsVersionStatus.Withdrawn, after.Versions[1].Status);
    }

    [Fact]
    public async Task Version_1_a_processed_version_and_a_withdrawn_one_cannot_be_withdrawn()
    {
        var document = await UploadV2Async();
        var v2 = Sources.Single(s => s.VersionNumber == 2);

        Assert.Contains("baseline", (await Assert.ThrowsAsync<ConflictException>(() => Service().WithdrawAsync(_v1.Id, null))).Message);

        v2.ProcessingStatus = SrsVersionStatus.Processed;
        Assert.Contains("history", (await Assert.ThrowsAsync<ConflictException>(() => Service().WithdrawAsync(v2.Id, null))).Message);

        v2.ProcessingStatus = SrsVersionStatus.Withdrawn;
        Assert.Contains("already withdrawn", (await Assert.ThrowsAsync<ConflictException>(() => Service().WithdrawAsync(v2.Id, null))).Message);
        Assert.Null(_v1.ProcessingStatus);
    }

    [Fact]
    public async Task A_withdrawal_that_lost_a_race_is_a_conflict()
    {
        var document = await UploadV2Async();
        _db.FailNextSave = new DbUpdateConcurrencyException("processing started meanwhile");

        var refused = await Assert.ThrowsAsync<ConflictException>(() => Service().WithdrawAsync(document.Versions[1].SourceId, null));

        Assert.Contains("changed while you were withdrawing", refused.Message);
    }

    [Fact]
    public async Task A_too_long_withdrawal_reason_is_refused()
    {
        var document = await UploadV2Async();

        await Assert.ThrowsAsync<RequestValidationException>(() => Service().WithdrawAsync(document.Versions[1].SourceId, new string('x', 1001)));
        Assert.Equal(SrsVersionStatus.Uploaded, Sources.Single(s => s.VersionNumber == 2).ProcessingStatus);
    }

    // ---- access ---------------------------------------------------------------------------------

    [Fact]
    public async Task Another_projects_document_is_reported_like_a_missing_one()
    {
        var outsider = Service(memberOf: OtherProjectId);

        Assert.Null(await outsider.GetVersionsAsync(_v1.Id));
        Assert.Null(await outsider.GetVersionsAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => UploadV2Async(outsider));
        Assert.Null(await outsider.WithdrawAsync(_v1.Id, null));
        Assert.Single(Sources);
    }

    [Fact]
    public async Task A_role_that_may_not_read_raw_sources_is_refused_the_history()
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Service(Roles.Developer, "dev-1").GetVersionsAsync(_v1.Id));
    }

    [Fact]
    public async Task An_empty_text_is_refused()
    {
        await Assert.ThrowsAsync<RequestValidationException>(() => Service().UploadVersionAsync(_v1.Id, "blank.pdf", "  \n ", Pdf(V2Pdf)));
        Assert.Single(Sources);
    }

    // ---- a later version is never processed as a separate source ---------------------------------------

    private RequirementSource AddLaterVersion()
    {
        var v2 = new RequirementSource
        {
            Id = Guid.NewGuid(), ProjectId = ProjectId, SourceType = RequirementSourceType.FileUpload, RawText = V2FixtureText,
            OriginalFileName = "v2.pdf", CreatedByUserId = "ba-2", CreatedAt = DateTime.UtcNow,
            DocumentGroupId = _v1.Id, VersionNumber = 2, ProcessingStatus = SrsVersionStatus.Uploaded
        };
        _db.Artifacts.Add(new Artifact
        {
            Id = Guid.NewGuid(), ProjectId = ProjectId, ArtifactType = ArtifactType.FunctionalRequirement, Code = "FR-099", Title = "On V2",
            Status = ArtifactStatus.Approved, RequirementSourceId = v2.Id, DataJson = "{\"Actor\":\"Nurse\"}", CreatedByUserId = "ai"
        });
        _db.RequirementSources.Add(v2);
        return v2;
    }

    public static TheoryData<string> WholeSourceOperations() =>
        ["analysis", "extraction", "additional", "stories", "rules", "quality", "design", "entities", "apis", "tasks", "agents"];

    [Theory]
    [MemberData(nameof(WholeSourceOperations))]
    public async Task Every_whole_source_ai_operation_refuses_a_later_version_before_any_ai_call(string operation)
    {
        var v2 = AddLaterVersion();
        var ai = new ScriptedAiChatClient(); // throws on any call
        var user = new OfflineCurrentUser();
        var access = new AllowAllProjectAccess();
        var artifactsBefore = InMemoryAiReapDb.Rows(_db.Artifacts).Count;

        Func<Task> run = operation switch
        {
            "analysis" => () => new RequirementAnalysisService(ai, _db, user, access, new NoDocumentsRetriever(), new BatchModeOff(),
                NullLogger<RequirementAnalysisService>.Instance).AnalyzeAsync(v2.Id, regenerate: true),
            "extraction" => () => new RequirementGenerationService(ai, _db, user, access, new NoDocumentsRetriever(), new BatchModeOff(),
                NullLogger<RequirementGenerationService>.Instance).GenerateAsync(v2.Id),
            "additional" => () => new RequirementGenerationService(ai, _db, user, access, new NoDocumentsRetriever(), new BatchModeOff(),
                NullLogger<RequirementGenerationService>.Instance).GenerateAdditionalAsync(v2.Id),
            "stories" => () => new UserStoryService(ai, _db, user, access, NullLogger<UserStoryService>.Instance).GenerateStoriesAsync(v2.Id),
            "rules" => () => new BusinessRuleService(ai, _db, user, access, NullLogger<BusinessRuleService>.Instance).GenerateAsync(v2.Id),
            "quality" => () => new RequirementQualityService(ai, _db, user, access, NullLogger<RequirementQualityService>.Instance).AnalyzeAsync(v2.Id),
            "design" => () => new SolutionDesignService(ai, _db, user, access, NullLogger<SolutionDesignService>.Instance).GenerateWithOutcomeAsync(v2.Id),
            "entities" => () => new DatabaseDesignService(ai, _db, user, access, NullLogger<DatabaseDesignService>.Instance).GenerateAsync(v2.Id),
            "apis" => () => new ApiDesignService(ai, _db, user, access, NullLogger<ApiDesignService>.Instance).GenerateAsync(v2.Id),
            "tasks" => () => new ImplementationPlanningService(ai, _db, user, access, NullLogger<ImplementationPlanningService>.Instance).GenerateAsync(v2.Id),
            "agents" => () => new AgentOrchestrator(_db, user, access, []).StartAsync(v2.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        var refused = await Assert.ThrowsAsync<ConflictException>(run);

        Assert.Equal(SrsVersions.LaterVersionMessage, refused.Message);
        Assert.Empty(ai.Prompts);
        Assert.Equal(artifactsBefore, InMemoryAiReapDb.Rows(_db.Artifacts).Count);
        Assert.Equal(0, _db.SaveCount);
    }

    // Batched (ai-runs) start, with batch mode ON so the version guard - not "batch mode is disabled" - is what answers.
    private sealed class BatchOn : IAiBatchSettings
    {
        public int MaxBatchedRunParts => 80;
    }

    // Reached only after every refusal check passed: proves the guard let version 1 through.
    private sealed class RouteReached : Exception;

    private sealed class RouteInspectorThatMustNotBeReached : IAiRouteInspector
    {
        public AiReap.Application.Ai.AiRouteSnapshot Inspect() => throw new RouteReached();
    }

    private AiChunkRunService BatchRuns(ScriptedAiChatClient ai)
    {
        var user = new OfflineCurrentUser();
        var access = new AllowAllProjectAccess();
        IChunkRunOperation[] operations =
        [
            new RequirementAnalysisService(ai, _db, user, access, new NoDocumentsRetriever(), new BatchOn(), NullLogger<RequirementAnalysisService>.Instance),
            new RequirementGenerationService(ai, _db, user, access, new NoDocumentsRetriever(), new BatchOn(), NullLogger<RequirementGenerationService>.Instance),
        ];
        return new AiChunkRunService(_db, access, user, new BatchOn(), new RouteInspectorThatMustNotBeReached(), operations, NullLogger<AiChunkRunService>.Instance);
    }

    [Theory]
    [InlineData(AiChunkRunOperation.Analyze)]
    [InlineData(AiChunkRunOperation.Generate)]
    public async Task A_batched_run_cannot_be_started_on_a_later_version_and_makes_no_ai_call(AiChunkRunOperation operation)
    {
        var v2 = AddLaterVersion();
        var ai = new ScriptedAiChatClient();

        var refused = await Assert.ThrowsAsync<ConflictException>(() => BatchRuns(ai).StartAsync(v2.Id, operation));

        Assert.Equal(SrsVersions.LaterVersionMessage, refused.Message);
        Assert.Empty(ai.Prompts);
        Assert.Empty(InMemoryAiReapDb.Rows(_db.AiChunkRuns));
        Assert.Equal(0, _db.SaveCount);

        // Control: version 1 passes the guard and reaches route planning (stopped there by the test inspector).
        await Assert.ThrowsAsync<RouteReached>(() => BatchRuns(ai).StartAsync(_v1.Id, operation));
        Assert.Empty(ai.Prompts);
    }

    [Fact]
    public async Task Version_1_is_still_processed_as_before()
    {
        AddLaterVersion();
        var ai = new ScriptedAiChatClient(); // the guard passes; the first AI call then hits the empty script

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new UserStoryService(ai, _db, new OfflineCurrentUser(), new AllowAllProjectAccess(), NullLogger<UserStoryService>.Instance).GenerateStoriesAsync(_v1.Id));

        Assert.Single(ai.Prompts); // reached the AI: version 1 was not refused
    }

    [Fact]
    public async Task Extraction_never_starts_by_itself_for_a_later_version()
    {
        var v2 = AddLaterVersion();
        // The analysis-done signal the auto-start depends on, as for any analysed source.
        _db.AIExecutions.Add(new AIExecution
        {
            Id = Guid.NewGuid(), ProjectId = ProjectId, OperationType = "RequirementAnalysis", InputReference = v2.Id.ToString(),
            UserId = "ba-2", Timestamp = DateTime.UtcNow, Model = "m", PromptTemplateVersion = "v"
        });
        foreach (var fr in InMemoryAiReapDb.Rows(_db.Artifacts).Where(a => a.RequirementSourceId == v2.Id).ToList())
        {
            InMemoryAiReapDb.Rows(_db.Artifacts).Remove(fr); // nothing extracted for V2
        }

        var status = (await new ExtractionStatusService(_db, new AllowAllProjectAccess()).GetAsync(v2.Id))!;

        Assert.False(status.AutoExtract);

        // Control: the same text as an ordinary (version-1) source in the same state still starts by itself.
        var ordinary = new RequirementSource
        {
            Id = Guid.NewGuid(), ProjectId = ProjectId, SourceType = RequirementSourceType.FileUpload, RawText = V2FixtureText,
            CreatedByUserId = "ba-2", CreatedAt = DateTime.UtcNow
        };
        _db.RequirementSources.Add(ordinary);
        _db.AIExecutions.Add(new AIExecution
        {
            Id = Guid.NewGuid(), ProjectId = ProjectId, OperationType = "RequirementAnalysis", InputReference = ordinary.Id.ToString(),
            UserId = "ba-2", Timestamp = DateTime.UtcNow, Model = "m", PromptTemplateVersion = "v"
        });
        Assert.True((await new ExtractionStatusService(_db, new AllowAllProjectAccess()).GetAsync(ordinary.Id))!.AutoExtract);
    }
}
